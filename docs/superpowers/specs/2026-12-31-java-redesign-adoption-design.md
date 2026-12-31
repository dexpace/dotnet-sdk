# What the .NET SDK should take from the java-sdk redesign

**Status:** analysis and recommendation, for the lead's decision. No source file is changed by it.
**Written against:** `dotnet-sdk@6134342` and `java-sdk@a3e09f0`. The redesign is `java-sdk@09c543e` (#601), the renames in
`d5a55e4` (#613) and the fixes around them.

## The answer

**Do not port the plugin engine. Take the guarantees it introduced, in .NET form, and fix the defects this comparison exposed.**

Java rebuilt its pipeline because it had two hand-mirrored stacks (sync and async), a cursor that skipped steps when nobody
copied it, and capabilities that could not be installed. This port has none of those: each shipped policy has one body for both
faces, `PipelineRunner` can be run again safely, and every capability is a policy. A plugin object, ordering by string id, a
suspend engine, forks, context propagators and an event bus would solve problems .NET does not have.

What Java got right, and .NET lacks, is a set of runtime-owned promises:

1. A credential never reaches a host the application did not trust, whoever attached it.
2. A deadline bounds the whole call, and a retry gives up when it cannot fit.
3. One extension model, and no process-wide call state.
4. Observing a body never changes the call.

Looking for them turned up five high-severity defects in the current code. Those come first, whatever is decided about the rest.

Nothing is published yet, so every breaking change below is free for consumers today. It is not impossible later:
[`versioning.md`](../../sdk-documentation/versioning.md) lets a `0.y` minor break. It only gets more expensive.

## Defects to fix first

Each was reproduced at least twice. The five in the table are high severity.

| # | Defect | Observed | Fix |
|---|---|---|---|
| 1 | **One user's cookies go out on another user's request.** `SystemNetHttpClient.CreatePrimaryHandler` leaves `UseCookies` at the runtime default, so all callers of one client share a jar. The DI client has it too. | Bob's request carried `Cookie: session=ALICE` | `UseCookies = false`; document the opt-in. One line. |
| 2 | **`Send` hangs forever on a stalled error body.** Retry and error mapping drain a 4xx/5xx body with only the caller's token. | Sync `Send` against a stalled 503, with transport, attempt, overall and per-call timeouts all at or under 1 s: still blocked at 4 s | An absolute time limit on the drain in `ErrorBodyBuffer`. An idle limit is not enough: a body trickling one byte every 200 ms held a call for more than 8 s. |
| 3 | **Undisposed responses are never collected.** `ContextStore` is static and holds up to 10,000 responses strongly. `HttpClient` recovers from a forgotten `Dispose`; this SDK prevents it. A policy that calls `Response.WithBody` leaks even when the caller disposes correctly. | 1,000 undisposed responses: 0 alive through the transport, 1,000 alive through an empty pipeline | Delete the store (package E). Nothing in `src/` reads it. |
| 4 | **A transient 502 can stall a call for an hour.** `X-RateLimit-Reset` is read by default on any retryable status, and GitHub-style APIs send it on every response. | Backoff armed for 56 min 58 s | Remove it from the default pacing headers; keep it configurable. |
| 5 | **A next-page URL from the response body receives the caller's token.** Each page is a new call, so its own URL counts as the trusted origin. | `evil.example.net` got `Authorization: Bearer TOKEN` | Package A. |

Medium and low, each small:

- `UrlRedactor` prints the password in `https:/user:PASSWORD@host/x` (one slash). It reaches logs and exception messages. Java
  fixed this in `2087632` (#569).
- `BasicCredential` rejects an empty password, which key-as-username APIs require.
- The token cache runs a fetch under the first caller's token. With a 300 ms endpoint and 200 ms deadlines, no caller ever
  succeeds. A hung background refresh blocks everyone once the token expires.
- A token passed to a synchronous body read does not cancel a blocked read.
- An attempt timeout is recorded on the span, metric and log as "cancelled by the caller".
- The owned transport never rotates pooled connections; the DI transport does, every 2 minutes.
- In DI, a conflicting policy passes host start, then fails on first use and recommends a method the builder does not have.
- `OverallTimeout` is ignored without an error when `OperationPolicy` is not installed.

## What to adopt

Sizes are relative: S touches a few files, M a subsystem, L several.

### A. A trust boundary the runtime owns (high value, M)

**Gap.** Withholding is per policy. After a cross-origin 302, the other host receives a caller's `X-Api-Key`, any header stamped by a
`PerAttempt` policy, and `Authorization` from any policy that does not derive from `AuthorizationPolicy`. `RedirectPolicy`
documents this as a residual. Nested pipelines and body-carried page links leak as well.

**Shape.** Java anchors trust to the first request of a call. .NET can do better, because `DexpaceClientOptions.BaseAddress` already says
which host the client is for:

- The **client's credential** goes only to the client's origin (`BaseAddress`, or the call's first request when unset) and to `TrustedOrigins`.
- **Headers set on a call** go only to the origin that call was addressed to.

```csharp
var options = new DexpaceClientOptions
{
    BaseAddress = new Uri("https://api.example.com"),
    Secrets = new() { HeaderNames = ["X-Session-Token"], TrustedOrigins = [new Uri("https://eu.api.example.com")] },
};
```

The check sits in `PipelineTerminal`, after every stage, on both faces. Common key headers are secret by default; a policy declares its
own through one member that replaces `WithheldHeaderNames`. A withheld header is logged by name.

**Prototyped** against the core suite, in a scratch copy:

| Route to the other host | Today | Prototype |
|---|---|---|
| Caller's `X-Api-Key`, 302 | leaks | withheld |
| `Authorization` stamped by a plain policy, 302 | leaks | withheld |
| Nested pipeline that holds auth, 302 | leaks | withheld |
| Next URL in the body, `Pageable.Create` | leaks | withheld |
| Next URL in the body, `Pageable.FromFetchers`, `BaseAddress` set | leaks | withheld |
| The same, `BaseAddress` unset | leaks | **still leaks** |
| A secret header nobody declared | leaks | **still leaks** |
| A header the caller deliberately sends to that host | sent | sent |

**Costs to accept.** A policy that re-aims a call at another host (regional failover) loses credentials until that host is trusted, so
`TrustedOrigins` must ship in the same change. `LinkHeader(allowCrossOrigin: true)` is documented to send the credential along and
would have to mean "trusted" or go away. An `https` to `http` next link must be refused, not sent without credentials.

### B. An auth model that can express real APIs (high value, L; type shapes first)

**Gap.** `AuthRequirement` holds one scheme, `AuthScheme` is a closed enum with one `ApiKey`, the credential hook returns one header, and an API
key can only be a header. So two keys on one request, a key in the query string, and signers that set several headers (SigV4, DPoP) cannot
be written. The workaround, a hand-written policy, falls outside the HTTPS and cross-origin guards.

**Shape.** Follow this repository's own `Method` and `Status`, not Java's authenticator registry:

- `AuthScheme` becomes an open `readonly record struct` (`AuthScheme.ApiKey`, `AuthScheme.Of("appKey")`).
- One `AuthRequirement` can hold several schemes that all apply.
- The hook returns the authorized `Request` instead of a header pair, and the runtime re-checks its origin and scheme.
- `ApiKeyCredential.InQuery(key, "api_key")`.
- Once that hook exists, the `Auth` stage accepts only `AuthorizationPolicy`. Doing that first would push signers to an unguarded stage.

A and B rewrite the same abstract members, so design them together. If time is short, land the type shapes now and multi-scheme stamping later.

### C. One policy contract that cannot deadlock (high value, S to M)

**Gap.** `HttpPipelinePolicy.Process` has a default that blocks on `ProcessAsync`. An async-only policy that awaits without `ConfigureAwait(false)`
deadlocks `Send` in a WPF or WinForms host. Even a one-line header stamp needs a class with two overrides.

**Shape.** Make `Process` (and `TokenCredential.GetToken`) abstract, and add the base class Azure.Core users already know, plus two
builder methods:

```csharp
builder.OnRequest(PipelineStage.PerCall, (request, context) => request.WithHeader("X-Tenant", tenantId));

public abstract class HttpPipelineSynchronousPolicy : HttpPipelinePolicy
{
    protected virtual Request OnSendingRequest(Request request, PipelineContext context) => request;
    protected virtual void OnReceivedResponse(Response response, PipelineContext context) { }
}
```

Also release the responses a drive received when that drive **fails**. Today a policy that throws after headers strands the connection;
with a connection cap, the next attempt hangs.

Making a member abstract after publish breaks every implementer, so this is the clearest case for doing it now.

### D. One per-call options type, and deadlines that hold (high value, M)

**Gap.** `RequestOptions.Timeout` is documented as the per-call timeout but bounds one send: 500 ms against a dead server took 2.1 s and three sends.
Retry ignores the deadline: with 1 s left and `Retry-After: 30`, it waits out the second, throws a timeout and discards the 503 it had.
`OperationDescriptor.OperationId` is dropped, so every operation is a span named `GET`. A caller cannot pass a typed value to a policy.

**Shape.**

```csharp
public sealed record RequestOptions
{
    public TimeSpan? OverallTimeout { get; init; }   // the whole call, to the final headers
    public TimeSpan? AttemptTimeout { get; init; }   // one send
    public string? OperationName { get; init; }      // names the operation span; set by generated code
    public RequestOptions WithProperty<T>(PipelinePropertyKey<T> key, T value);
    // MaxRetries, Auth and OperationAuth as today; Timeout and the unread Tags go
}
```

- The pipeline arms the overall deadline itself, so `OperationPolicy` and the `Operation` stage go.
- Retry returns the response it has when the next wait does not fit. `RetryOptions.MaxRetryAfter` (60 s) caps server hints only,
  never a delay the user configured.
- The `Send` overloads taking `DexpaceClientOptions` go. That needs `DexpacePipeline.CreateDefaultBuilder()` and options on `CreateDefault` first.
- A transport called without a pipeline applies the smaller of the two timeouts, with a kit assertion.

### E. Delete what Java deleted (high value, M)

| Remove | Why |
|---|---|
| `Execution/`: the context chain, `ContextStore`, `DexpaceCallContexts` | Causes defect 3. No reader in `src/`. In a prototype without the store's registrations, 7 of 5,684 core tests failed, all asserting on the store. |
| `Recovery/`: dispatcher, chains, `RetryRecovery`, step interfaces | A second extension model and a second retry path. No pipeline or DI path runs it, apart from one one-step chain in `ErrorMappingPolicy`. |
| `PipelineStage.Serde`, with `PipelineContext.Activity` and `WithActivity` | A reserved slot with no policy, below auth. `Activity` is only ever set there. |

That is about 1,600 source lines and 150 of core's 1,370 public API lines. `BoundedMap` stays: the token cache and Digest nonces use it.
Do this before the other packages, so nothing is reworked and then deleted.

### F. Body logging and body reads that leave the call alone (high value, M)

**Gap.** At `Body` level the SDK reads ahead before returning. A response whose body took 1.5 s was handed over at 1,501 ms instead of 13 ms, and
with an attempt timeout a successful call became three sends and a failure. Chunked responses, the ASP.NET Core default for JSON, get no
preview at all. Separately, no setting bounds a stalled successful body: with every timeout at or under 1 s, the read was still blocked at 4 s.

**Shape.** Record the bytes as the caller reads them, for every body, and write one `http.response.body` event at the end or on dispose. It must carry the
attempt's trace ids, because it fires in the caller's context. Add `ReadTimeout` (idle, 100 s by default, off for quiet event streams) to
the transport options and to `RequestOptions`, using `Timeout.InfiniteTimeSpan` for "none" per call.

With it, settle one error classification for spans, metrics and logs: caller cancel, timeout, transport failure, status. Remove the two metrics that
duplicate `System.Net.Http`'s names, and log one line per retry.

### G. The public surface, once (medium value, M, mostly mechanical)

- **Names.** `IHttpClient` reads as an interface over `System.Net.Http.HttpClient` and is not one. Java made the same rename: `IHttpTransport`,
  `IAsyncHttpTransport`, `HttpClientTransport`. Put `Request`, `Response` and `Headers` in one `Dexpace.Sdk.Core.Http` namespace; today
  `Request` lives in a namespace named `Request`, which the Framework Design Guidelines rule out.
- **`EnsureSuccess` returns normally on a 307.** The BCL method of that name throws. Rename to `ThrowIfError`, together with a public
  2xx guard and a no-content handler.
- **`IResponseHandler<T>` has no synchronous member**, so generated sync methods cannot reuse it.
- **Defaults.** Take `SetDatePolicy` out of `CreateDefault`: it overwrites a `Date` the caller signed.
- **DI.** `ConfigurePipeline((sp, builder) => …)`, and composition errors at host start. Today a `RetryPolicy` subclass cannot be installed through DI.
- **`Build` refuses an `HttpPipeline`** as its transport. Passing one by accident turned 3 sends into 9.

Write one compiled, hand-written "generated" client first. It is the cheapest test of this surface before a generator depends on it.

## Useful, and safe to leave for later

- An open-enum JSON converter over `IParsable<T>`, so a new server value does not fail the document. The struct itself is generated code.
- An allocation budget test. `CreateDefault` allocates about 3.5 KB per call over a fake transport. Write the test at today's numbers before A, C and D touch the hot path.
- The token-cache rewrite, as a detached fetch with its own time limit and a pause after failure.
- `TryGetError<T>`, a continuation token on `Page<T>`, response buffering under a chosen cap, a readable `HttpPipeline.ToString()`.
- Conformance-kit cases for stalled bodies and ambient cookies, and later a suite for policy authors.

## What to leave in Java

| Java feature | Why not here |
|---|---|
| `HttpPlugin`, `requiredPlugins`, `minSdkVersion`, install scopes | An extension method on `PipelineBuilder`, a `PackageReference` and a NuGet version range do this, checked at compile and restore time. |
| `Order.before` / `after` by string id | Stage plus insertion order was enough in every case found. |
| One suspend engine | Driving an async engine from a sync caller is sync-over-async in .NET. The `bool async` core is the runtime's own pattern. |
| `Monitor` and typed events | `ActivitySource`, `Meter` and `ILogger` already carry 8 of the 11 events, at no cost when nobody listens. Fill the gaps there. |
| Metrics out of the core | `System.Diagnostics.Metrics` is in the framework. Only the duplicated instruments should go. |
| Splitting tracing from logging | The listener and the log level already switch them separately. |
| `call.fork`, executors, schedulers, context propagators | `Task.WhenAll`, the context's token and `ExecutionContext`. |
| Raw JSON tree | `JsonElement` keeps number literals exactly. |
| Four-state `JsonField` | Deferred: it belongs to a generator that does not exist yet. |
| Push SSE parser, or the BCL `SseParser` | `Stream` is the seam. The BCL parser has no line cap and drops comment-only events. |
| Leak detector | Deferred: with the store gone, the garbage collector reclaims a forgotten response. |

**Where .NET should differ from Java on purpose,** each measured, and worth reporting to java-sdk:

- *Closing the previous response on a second send* breaks hedging and side requests here. Release on failure only.
- *Cancelling a shared token fetch when its last waiter leaves* starves low-rate clients: 0 of 10 calls succeeded, against 9 of 10 with a detached fetch.
- *Stripping secret query parameters by name* would damage a pre-signed redirect that uses the same name. Compare values.
- *Treating an idempotency key as proof that a retry is safe* does not hold here, because `CreateDefault` stamps the key on every `POST`.

## Decisions for the lead

1. **The specification.** This repository vendors the 645-requirement text. Java's is now 664: 119 retired, 138 added and about 200 reworded. Packages A, D, E and F
   depart from vendored MUSTs. *Recommended:* a dated amendment table now, listing only what is adopted, and a full re-vendor once Java separates portable
   requirements from its engine's mechanics. The coverage gate needs a small change first, because it rejects ids that appendix C does not hold. Re-vendoring now means
   about 450 rows to re-read, many about JVM threads. It would also end the byte-identity with the Ruby and Node copies.
2. **Re-sending a `POST` that has no idempotency key.** The default retries any request with a replayable body, as Java does (it records this as a departure from RFC 9110 in its #566). *Recommended:* require
   an author's explicit statement that the API honours the key, for every non-idempotent method.
3. **How much before the first publish.** *Recommended:* the defects and A to E, plus the renames in G. F and the rest of G can follow in a `0.y` minor.
4. **Whether `HttpPipeline` stays a transport.** Java reversed this. *Recommended:* refuse it in `Build` now and decide the interface question with the golden client.

## Order

1. The five high-severity defects except paging, and the small ones. They are independent of every decision above.
2. Decision 1 and the gate change, then E.
3. The allocation budget test.
4. A with B's type shapes, which closes the paging defect.
5. D, then C.
6. F.
7. G, starting with the golden client. The renames go last, alone: about 500 files, and the 213 `file:line` citations in
   [`deviations.md`](../../deviations.md) have to be re-derived once.

## How this was checked, and what was not

Six subsystem studies compared the two codebases by running programs against the Release build. A second, independent pass then tried to refute every item:
it lowered or reshaped 46 of 116. The five high-severity defects, the redactor leak, the gaps in A, D and F and the deadlock in C were then reproduced a third time in one new program,
over real sockets where the transport matters.
The core suite passes on the current tree (5,684 tests, 0 failed, 2 skipped).

Limits:

- The prototypes for A and E are scratch code, not reviewed changes. A's failed 14 core tests: 7 assert on the removed store, 4 on options being passed as one instance to every page,
  and 3 on behaviour A changes deliberately. All 316 `Security` tests passed unchanged.
- B, D and F's shapes were not built. The read-as-you-go logging stream was, in a probe only.
- The allocation figures come from a shared four-core container. The byte counts are stable; the timings are approximate.
- The DNS consequence of never rotating connections follows from documented runtime behaviour and was not reproduced.
- The Java suite was not run.
