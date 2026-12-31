# Phase 13 — Security and Stand-Alone Defects: Design

**Tracking issue:** `#189` (Step 1 of `#188`, `dotnet-sdk@6134342`)
**Delivery:** `docs/work/redesign/phase13/` (phases numbered from 13 so `scripts/ci/requirement-coverage.cs` orders redesign phases after MVP phases 1–12)
**Status:** Built and verified locally across ten small PR branches; none merged, tagged, or published.

## Scope and boundaries

Phase 13 closes the thirteen defects tracked under `#189` (`#184`, `#182`, `#181`, `#149`, `#148`, `#185`, `#186`, `#150`, `#163`, `#159`, `#160`, `#161`, `#175`) plus the two documentation-only items in `#189` (`#187` shared token cache limit on `TokenCredential` and `auth.md`; `#178` false default error-mapping note in `sse.md` and `ServerSentEventStream.cs`).

Out of scope by design:
- None of the five lead rulings in `#188` are settled here.
- `#183` (credential routes requiring the runtime trust boundary) stays in `#194`.
- `#187`'s per-user cache partition stays in `#195`; `#178`'s default pipeline decision stays behind ruling 3.
- Frozen documents (`docs/product-spec/`, `docs/sdk-design-dotnet/`, `docs/styleguide/`, `docs/knowledge/`) are untouched.

## Design decisions (where the issues left choices open or contradicted `6134342`)

### 1. Shared mechanism to end a blocked synchronous read (`#189` step 3, `#148`, `#185`, future `ReadTimeout` in `#197`)

**Decision:** Use `CancellationToken.Register` aborting the transport's own underlying connection stream inside `FirstResponseByteStream` (HTTP/1.x plain and TLS) and `Http2ReadStream` (HTTP/2), bridged across the `Core` ↔ `SystemNet` boundary by a small public interface `Dexpace.Sdk.Core.Http.Response.ICancellableReadStream` (`int Read(Span<byte> buffer, CancellationToken cancellationToken)`).

**Why this replaced the draft `Stream.ReadTimeout` polling idea:**
- `BannedSymbols.txt` bans `Stream.ReadTimeout`/`WriteTimeout` across `src/` (`RS0030`, `IO-40`), and `Seam1ArchitectureTests` forbids `SocketError` in `Dexpace.Sdk.Core`.
- Polling via `SO_RCVTIMEO` adds latency, `setsockopt` syscalls, and cross-OS `SslStream` mid-record timeout-recovery risk, and cannot unblock HTTP/2 (`Http2Connection` reads `PlaintextStream` via background `ReadAsync`, never calling `PlaintextStream.Read`).
- With `CancellationToken.Register` inside `FirstResponseByteStream.Read`:
  - `DisposalAwareStream` implements `ICancellableReadStream` and passes the read's `CancellationToken` on HTTP/1.x via a `[ThreadStatic]` scope (`SyncReadCancellation`) into `FirstResponseByteStream.Read`.
  - When the token fires, `FirstResponseByteStream.AbortInner()` disposes `_inner` (`NetworkStream` for plain HTTP/1.1, `SslStream` for TLS HTTP/1.1) directly — **never** `HttpResponseMessage` — so `SocketsHttpHandler` never drains or returns the connection to the pool (`#181`). Unblocking takes `<1 ms` and surfaces as `OperationCanceledException` carrying the caller's token.
  - On HTTP/2 (`message.Version.Major >= 2`), `DisposalAwareStream` disposes the `Http2ReadStream` on cancellation, sending `RST_STREAM` and keeping the multiplexed HTTP/2 connection healthy for subsequent requests.
  - On a borrowed `HttpClient` or raw caller-supplied `SocketsHttpHandler` (no `FirstResponseByteStream`), `DisposalAwareStream` never disposes the response from another thread; `docs/sdk-documentation/transport.md` states that synchronous reads cannot be bounded over a borrowed `HttpClient`.
  - `HttpResponseMessageBody.OpenRead(ct)` also binds `ct` onto `DisposalAwareStream`, and `Core` wires `ICancellableReadStream` through `StreamCopy`, `BodyMaterializer.ReadAll` (fixing its unchecked 1-byte overflow probe), `LoggingResponseBody.Drain`, `PrefixedReadStream`, `ErrorBodyBuffer.Capture`, and `ResponseBodySerdeExtensions.ReadValue[OrDefault]<T>`.

**TLS and HTTP/2 verification:** Proved empirically with dedicated ephemeral loopback TLS (`SslStream`, stalled both between TLS records and mid-TLS-record) and prior-knowledge HTTP/2 wire tests (`BodyReadCancellationWireTests`, `StalledErrorBodySecurityTests`), verifying prompt cancellation and that the next request on the same client succeeds.

### 2. Error-body drain bound (`#185`)

**Decision:** Bound `ErrorBodyBuffer.Capture` and `ErrorBodyBuffer.CaptureAsync` (serving `RetryEngine`, `RecoveryDispatcher`, `ErrorMappingStep`/`ErrorMappingPolicy`, `Response.EnsureSuccess*`, and `ResponseHandlers.DeserializeOnSuccess`) with an absolute `TimeProvider`-driven timeout (`DefaultDrainTimeout = 5 s`, injectable for deterministic unit tests).

- When the internal drain timeout fires while the caller's token is not cancelled: keep `writer.WrittenSpan.ToArray()`, dispose the original response on the calling flow (never from a timer thread), and return the partial-body `Response` so `HttpResponseException` is still raised.
- When the caller's token is cancelled: dispose quietly and rethrow `OperationCanceledException` carrying the caller's token.
- Genuine non-cancellation `IOException` continues to dispose quietly and propagate unchanged.

### 3. Cookie isolation and handler opt-in (`#182`)

**Decision:** Add `public bool AllowCookies { get; init; }` (default `false`) to `SystemNetHttpClientOptions` (registered in DI's `KeyTable.CodeOnly`), set `UseCookies = options.AllowCookies` in `SystemNetHttpClient.CreatePrimaryHandler`, refuse `UseCookies == true` in `HandlerChain` (checked *after* `AllowAutoRedirect` so existing bare-handler tests retain their `AllowAutoRedirect` error message) unless `AllowCookies` is `true`, and refuse `AllowCookies = true` on a borrowed `HttpClient` whose cookie jar cannot be inspected.

### 4. Authority-less scheme URL redaction (`#184`)

**Decision:** Refine the draft rule so the four permanent `mailto:` `Security` tests (`UrlRedactionDefaultDenyTests`) and relative-path `@` vectors stay intact:
- `UrlRedactor.Redact` / `RedactParsed`: fail closed to `"[malformed url]"` for scheme-prefixed URIs with no authority when `!uri.IsAbsoluteUri` (covering `https:/u:p@h`, `https:u:p@h`, `http:/...`, `ftp:...`) or when `@` precedes `?`/`#` on non-`mailto` schemes (and `mailto:` containing `:` before `@`).
- `UrlRedactor.RedactHeaderValue` / `RedactBySurgery`: mask authority-less scheme credentials in place without ever returning `"[malformed url]"` (`OBS-16`), keeping existing `header-values.json` vectors green.
- `SuccessDeserializingHandler.RedactLocation`: check `UrlRedactor.LeadingSchemeEnd` before `Uri.TryCreate(requestUrl, location, ...)` so same-scheme malformed `Location` values (`https:/user:PASSWORD@h/x`) never resolve into the base URL's path.

### 5. Borrowed `HttpClient` credential headers (`#186`)

**Decision:** Refuse any borrowed `HttpClient` whose `DefaultRequestHeaders` contain `Authorization`, `Proxy-Authorization`, or `Cookie` (case-insensitive `Contains`, catching `TryAddWithoutValidation` without mutating or echoing values) at construction (`ArgumentException`) and guard against post-construction mutation before each send (`InvalidOperationException` on `Execute`, faulted task on `ExecuteAsync`), naming the SDK auth policies.

The draft `DelegatingHandler` mark on `HttpRequestMessage.Options` is deferred to `#194` (Package A) and documented in `transport.md` and `redirect.md`, because `RedirectPolicy` carries no trust-origin signal yet, `PIPE-17` pins `RequestOptions` reference identity across hops, and `LedgerAuditTests` scan N7 forbids new `PipelinePropertyKey` definitions outside `IdempotencyPolicy.cs`.

### 6. Conformance kit additions (`#182`, `#181`, `#148`)

Rules were added to `docs/sdk-documentation/write-a-transport.md` first (Rules 14 and 15), followed by three assertions in `TransportSuite` (43 → 46 assertions), each with a negative control in `tests/Dexpace.Sdk.Conformance.Tests/Controls/` and matching updates to `AssertionCatalogueTests` and `docs/sdk-documentation/conformance.md`:
- `transport-29.no-cookie-jar` (`TRANSPORT-29`, MUST, `Both`)
- `transport-25.dispose-during-read-safe` (`TRANSPORT-25`, MUST, `Both`)
- `transport-7.body-read-cancel` (`TRANSPORT-7`, MUST, `Async` — scoped to `Async` in the kit so `SystemNetSubject`'s bare caller-supplied `SocketsHttpHandler` requires no new permanent waiver against frozen design §11 / `LedgerAuditTests` L8, while `SystemNet.Tests` and `DI.Tests` prove both `Send` and `SendAsync` over plain HTTP/1.1, TLS, and HTTP/2)

### 7. Stand-alone fixes (`#150`, `#163`, `#159`, `#160`, `#161`, `#175`, `#187` docs, `#178` docs)

- `#150`: Default `PooledConnectionLifetime = TimeSpan.FromMinutes(2)` in `CreatePrimaryHandler` and let DI inherit it when unconfigured.
- `#163`: Capture non-fatal, non-`IOException`, non-cancellation exceptions thrown by `RequestBody.WriteTo[Async]` as `ExceptionDispatchInfo` on `RequestBodyContent` and rethrow them in `SystemNetHttpClient.Execute`/`ExecuteAsync` (via `SendFailures.MatchBodyFailure`, cycle-safe `ExceptionFacts.EnumerateCauses`) when caller cancellation and transport deadlines have not fired.
- `#159`: Shared `HttpSemanticConventions.ServerAddressValue(Uri)` strips `[`/`]` when `url.HostNameType == UriHostNameType.IPv6` across `AttemptTelemetry`, `OperationTelemetry`, and `HttpClientMetrics` without punycode-rewriting IDNs.
- `#160`: `TristateConverter<T>.Read` invokes `JsonConverter<T>.Read` directly when `JsonNumberHandling` is `Strict` (both options and `JsonTypeInfo`), preserving JSON paths while keeping `AllowReadingFromString` / `WriteAsString` and contravariant converters working.
- `#161`: `SystemTextJsonSerde` resolves `GetTypeInfo<T>` inside each method's `try` block across all five sync/async methods and wraps `InvalidOperationException` (excluding `ObjectDisposedException`, which `HttpResponseException.GetError[Async]` relies on) into `SerializationException` / `DeserializationException` naming `T`.
- `#175`, `#187`, `#178`: Docs-only fixes on `PipelineRunner`, `TokenCredential`, `auth.md`, `dependency-injection.md`, `sse.md`, and `ServerSentEventStream.cs`.
