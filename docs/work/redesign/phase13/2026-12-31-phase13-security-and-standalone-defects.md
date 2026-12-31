# Phase 13 — Security and Stand-Alone Defects: Implementation Plan

**Tracking issue:** `#189` (Step 1 of `#188`)
**Design:** [`2026-12-31-phase13-security-and-standalone-defects-design.md`](./2026-12-31-phase13-security-and-standalone-defects-design.md)
**Rule:** Every defect starts with a failing reproduction test (red first), fixes every occurrence on both `Send` and `SendAsync`, updates `PublicAPI.Unshipped.txt`, `CHANGELOG.md`, `docs/sdk-documentation/*.md`, and shifted `docs/deviations.md` line citations in the same PR, and passes all `CLAUDE.md` build, test, format, housekeeping, and NativeAOT gates.

## Ordered tasks and small pull requests

1. **Task 13.1 — `#184` (`184-phase-13-url-redactor-authorityless`, base `main`)**
   - Add permanent `Security` tests in `tests/Dexpace.Sdk.Core.Tests/Security/UrlRedactionAuthoritylessTests.cs` covering `Redact(string)`, `Redact(Uri)`, `RedactHeaderValue`, `Request`/`OperationUrlComposer`, and `SuccessDeserializingHandler`; observe failure before editing `src/`.
   - Fix `UrlRedactor.cs` and `SuccessDeserializingHandler.cs`, keeping all existing `mailto:` `Security` tests and `header-values.json` vectors green.
   - Update `docs/sdk-documentation/logging-and-redaction.md`, verify `docs/deviations.md`, and update `CHANGELOG.md`.

2. **Task 13.2 — `#182` (`182-phase-13-disable-cookie-jar`, base `main`)**
   - Add permanent `Security` wire tests on both faces in `SystemNet.Tests` and `DependencyInjection.Tests`; observe `Cookie: session=ALICE` leakage and missing handler rejection before editing `src/`.
   - Add `SystemNetHttpClientOptions.AllowCookies` (default `false`, `PublicAPI.Unshipped.txt`, DI `KeyTable.CodeOnly`), set `UseCookies = options.AllowCookies` in `CreatePrimaryHandler`, and extend `HandlerChain` (checked after `AllowAutoRedirect`).
   - Document Rule 14 in `write-a-transport.md`, then add `transport-29.no-cookie-jar` + negative control + `AssertionCatalogueTests` + `conformance.md`; update `transport.md`, `dependency-injection.md`, `README.md`, `docs/deviations.md`, and `CHANGELOG.md`.

3. **Task 13.3 — `#181` & `#149` (`181-phase-13-disable-response-drain`, base `182-phase-13-disable-cookie-jar`)**
   - Add permanent `Security` wire tests (`DisposeDuringReadSecurityTests`) on both faces (fixed-length & chunked) and `SseDisposeWireTests` (`#149`); observe Bob's response stolen / 2 s drain delay before editing `src/`.
   - Set `MaxResponseDrainSize = 0` in `CreatePrimaryHandler`, cancel per-body async-read CTS before `_message.Dispose()` in `HttpResponseMessageBody`/`DisposalAwareStream`, cache `_closingToken` in `ServerSentEventStream`, and configure `MaxResponseDrainSize = 0` on `SystemNetSubject` handlers.
   - Document Rule 15 in `write-a-transport.md`, then add `transport-25.dispose-during-read-safe` + negative control + `AssertionCatalogueTests` + `conformance.md`; update `transport.md`, `sse.md`, `dependency-injection.md`, `README.md`, `docs/deviations.md`, and `CHANGELOG.md`.

4. **Task 13.4 — Shared sync-read cancellation + `#148` + `#185` (`148-phase-13-sync-read-cancel-and-error-drain`, base `181-phase-13-disable-response-drain`)**
   - Add failing Core unit tests (`CancellableSyncReadTests`, `ErrorBodyDrainSecurityTests`) and SystemNet/DI wire tests (`BodyReadCancellationWireTests`, `StalledErrorBodySecurityTests`, `NamedClientSyncReadCancelWireTests`) across plain HTTP/1.1, ephemeral loopback TLS (`SslStream`, between records and mid-record), and prior-knowledge HTTP/2.
   - Add `ICancellableReadStream` (`PublicAPI.Unshipped.txt`), wire `StreamCopy`, `BodyMaterializer.ReadAll`, `LoggingResponseBody.Drain`, `PrefixedReadStream`, and `ResponseBodySerdeExtensions.ReadValue[OrDefault]<T>`, implement `SyncReadCancellation` + `FirstResponseByteStream.AbortInner()` + HTTP/2 stream abort in `DisposalAwareStream`, and implement `ICancellableReadStream` on `RawSocket`'s `FramedBodyStream`.
   - Add absolute `TimeProvider`-backed drain timeout to `ErrorBodyBuffer` across all five callers, preserving partial bytes on drain timeout while letting caller cancellation win.
   - Expand `write-a-transport.md` Rule 15, add `transport-7.body-read-cancel` + negative control + `AssertionCatalogueTests` + `conformance.md`; update `transport.md`, `bodies.md`, `recovery.md`, `docs/deviations.md`, and `CHANGELOG.md`.

5. **Task 13.5 — `#186` (`186-phase-13-borrowed-client-auth-headers`, base `148-phase-13-sync-read-cancel-and-error-drain`)**
   - Add permanent `Security` tests (`BorrowedClientCredentialHeadersSecurityTests`) for all three borrowed constructors, typed/raw/case-insensitive credential headers, and post-construction mutation on both faces; observe failure before editing `src/`.
   - Refuse `Authorization`, `Proxy-Authorization`, and `Cookie` on borrowed `HttpClient.DefaultRequestHeaders` at construction and before send without echoing values or mutating headers.
   - Update `transport.md`, `redirect.md`, `README.md`, `docs/deviations.md`, and `CHANGELOG.md`.

6. **Task 13.6 — `#150` (`150-phase-13-pooled-connection-lifetime`, base `186-phase-13-borrowed-client-auth-headers`)**
   - Add failing `PrimaryHandlerTests` pinning `PooledConnectionLifetime == TimeSpan.FromMinutes(2)`.
   - Set `PooledConnectionLifetime = TimeSpan.FromMinutes(2)` in `CreatePrimaryHandler` and let DI inherit it when omitted.
   - Update `transport.md`, `dependency-injection.md`, `README.md`, `docs/deviations.md`, and `CHANGELOG.md`.

7. **Task 13.7 — `#163` (`163-phase-13-request-body-exceptions`, base `150-phase-13-pooled-connection-lifetime`)**
   - Add failing `RequestBodyExceptionWireTests` on both faces for replayable/single-use `InvalidOperationException` and `ObjectDisposedException` (1 write, original exception) plus `IOException` / caller-cancel / deadline non-regression.
   - Capture non-I/O, non-cancellation body exceptions on `RequestBodyContent` and rethrow via `SendFailures.MatchBodyFailure` in `SystemNetHttpClient.Execute`/`ExecuteAsync`; correct stale comment in `ResendCapture.cs`.
   - Update `transport.md`, `docs/deviations.md`, and `CHANGELOG.md`.

8. **Task 13.8 — `#159` (`159-phase-13-ipv6-server-address`, base `main`)**
   - Add failing `ServerAddressTests` on both faces for IPv6 (`::1`, full, scoped), IPv4, ASCII DNS, and IDN across operation span, attempt span, and metrics.
   - Add `HttpSemanticConventions.ServerAddressValue(Uri)` and call it from `AttemptTelemetry`, `OperationTelemetry`, and `HttpClientMetrics`.
   - Update `tracing-and-metrics.md`, verify `docs/deviations.md`, and update `CHANGELOG.md`.

9. **Task 13.9 — `#160` & `#161` (`160-phase-13-serde-tristate-and-model-errors`, base `main`)**
   - Add failing `TristateJsonTests` path assertions (`$.size`, `$.items[1]`, `$.map.k`, `$.inner`) and `ModelDefinitionErrorTests` across all five sync/async serde methods plus `ObjectDisposedException` non-regression.
   - Fix `TristateConverter.cs` (direct converter invocation under strict `JsonNumberHandling`) and `SystemTextJsonSerde.cs` (`GetTypeInfo<T>` inside `try`, wrapping `InvalidOperationException` while letting `ObjectDisposedException` propagate).
   - Update `serde.md` and `CHANGELOG.md`.

10. **Task 13.10 — `#175`, `#187` docs, `#178` docs, & Phase 13 records (`175-phase-13-docs-and-limit-notes`, base `main`)**
    - Fix `PipelineRunner` XML summary (`#175`), document shared token cache on `TokenCredential`, `auth.md` (with compiling example), and `dependency-injection.md` (`#187`), and correct `sse.md` and `ServerSentEventStream.cs` (`#178`).
    - File Phase 13 design, plan, and checklist under `docs/work/redesign/phase13/`, update `docs/deviations.md` (`TokenCredential.cs:56`) and `CHANGELOG.md`.

11. **Task 13.11 — Integrated gate verification & PR creation**
    - Verify the combined tree locally across every command in `CLAUDE.md` ("Build & test" + CI scripts: coverage gate + selftest, dependency audit, packaging conformance, release preflight + selftest, requirement coverage `--check` / `--check-section12` + selftest, reproducible pack, NativeAOT smoke, tools solution, `housekeeping fences`, `housekeeping probe`, `scripts/knowledge verify-structure`).
    - Push the ten feature branches and open the ten pull requests without merging, tagging, or publishing.
