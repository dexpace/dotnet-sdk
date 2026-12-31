# What the .NET SDK should take from the java-sdk redesign

**Status:** second version, revised after six independent reviews. For the lead's decision. No source file is changed by it.
**Tracking issue:** #188, with one issue per step.
**Written against:** `dotnet-sdk@6134342` and `java-sdk@a3e09f0`. The redesign is `java-sdk@09c543e` (pull request 601 there) and the commits after it.

## The answer

**Do not port the plugin engine. Take the guarantees it introduced, in .NET form, and fix the defects this comparison exposed.**

Java rebuilt its pipeline because it had two hand-mirrored stacks, a cursor that skipped steps, and capabilities that could not be
installed. This port has none of those. It does share two of Java's other causes: credential handling that depends on which base
class a policy derives from, and more pipeline stages than there are meanings for them.

Four guarantees are worth taking:

1. A credential the SDK holds reaches only hosts the application trusts.
2. A deadline bounds the whole call, including a body the SDK reads itself, and a retry gives up when it cannot fit.
3. There is one extension model and no process-wide call state.
4. Observing a body never changes the call.

Nothing is published, so breaking changes are free today. They stay possible later:
[`versioning.md`](../../sdk-documentation/versioning.md) lets a `0.y` minor break.

## What the reviews changed

Five reviewers approved the direction with changes, and one asked for package A to be reworked. All six agreed on not porting the engine. The first
version was wrong in these places:

- **The trust rule did not hold.** Two reviewers broke it. Package A now has a different rule, built and run against their cases.
- **`AuthScheme` cannot be a struct.** The first version cited `Method` as precedent; `Method` is a `sealed record`, and the design rules a struct out.
  Package B also gave a named scheme nowhere to keep its credential.
- **"Overall" stopped at the headers.** A typed call could still hang on its body.
- **Bounding a synchronous read by disposing the response is harmful.** The next request on the connection can lose its response to the old reader (#181). Package F says what to do instead.
- **The order contradicted itself.** Some "independent" fixes need a specification ruling, and the test client that should shape the API came last.
- **Several numbers were wrong:** the size of package E, the count of ledger citations, and the list of packages that depart from the specification.

## Tracked work

The defects and gaps are filed as #135 to #187. Each names the revision, a reproduction and the observed result. #181 to #187 carry the `security` label and come first.
The lead chose to file those publicly, as #17 and #18 were, because nothing is published.

| Step | Issue | Contains |
|---|---|---|
| 1. Security and stand-alone defects | #189 | #148, #149, #150, #159, #160, #161, #163, #175, **#181**, **#182**, **#184**, **#185**, **#186** |
| 2. The generated client | #190 | |
| 3. The specification | #191 | #141, #147, #162, #174 |
| 4. The allocation budget | #173 | |
| 5. Package E, deletions | #192 | #135 |
| 6. Options on the default pipeline | #193 | |
| 7. Package A, trust boundary | #194 | #164, #180, **#183** |
| 8. Package B, authentication | #195 | #168, **#187** |
| 9. The token fetch | #196 | #144, #145, #146 |
| 10. Package D, options and deadlines | #197 | #138, #139, #140, #142, #143, #165, #166, #176, #177, #179 |
| 11. Package C, policy contract | #198 | #137, #151, #152, #153, #156, #158 |
| 12. Re-sending a `POST` | #199 | |
| 13. Package G, breaking changes | #200 | #154, #155, #157, #167, #169, #172, #178 |
| 14. Package G, renames | #201 | |
| 15. Package F, body logging | #202 | #136 |
| 16. Additive work | #203 | #170, #171 |

## The packages

Sizes are relative: S touches a few files, M a subsystem, L several.

### A. A trust boundary the runtime owns (high value, M)

**The rule.** The client trusts one set of origins: `DexpaceClientOptions.BaseAddress` and `TrustedOrigins`. With no `BaseAddress`, the call's first
request stands in for it.

- The SDK attaches a credential only when both the call's first URL and the URL about to be requested are trusted.
- Any other request carries only headers known to be safe, such as `Accept`, `User-Agent`, `Content-*` and `traceparent`. If it goes to the host the
  caller addressed, it also carries the headers the caller set.

Nobody has to declare a secret name, so there is nothing to forget. Logging already works this way: a header is private unless it is on the allowed list.

The check runs in `PipelineTerminal`, after every stage and on both faces. A withheld header is logged as a warning that does not depend on `HttpLogLevel`.

```csharp
var options = new DexpaceClientOptions
{
    BaseAddress = new Uri("https://api.example.com"),
    TrustedOrigins = [new Uri("https://eu.api.example.com")],
};
```

**Prototype results,** over 16 cases:

- **Right in 13.** These cover redirects, page links in the body, page fetchers, nested pipelines, policies at different stages, regional and failover hosts, chains that
  leave and return, and headers a caller sends on purpose.
- **Still exposed in 3.** A page fetcher when `BaseAddress` is unset; a key in the query string; and a decorator that rebuilds `RequestOptions` between two nested pipelines when neither has a
  `BaseAddress`.
- **Out of reach.** Anything added below the terminal, by the default headers or handlers of the caller's own `HttpClient` (#186).

**Settle before building:**

- `TrustedOrigins` entries are validated and stored as origins: `http` or `https`, no user info, no path, no wildcard. The record needs hand-written equality.
- `CreateDefault` has to accept options in the same change. Today its pipelines cannot have a `BaseAddress`.
- When the call itself, and not a redirect, targets an untrusted host while the client holds a credential, throw before sending and name `TrustedOrigins`.
  The prototype sends without the credential, which ends in an unexplained 401.
- `LinkHeader(allowCrossOrigin: true)` is replaced by `TrustedOrigins`, and an `https` to `http` next link is refused.

### B. An auth model that can express real APIs (high value, L)

Two credentials on one request, a key in the query string and signers that set several headers cannot be written today.

- **Scheme names are open.** A requirement is a list of entries that all apply, each with a scheme name, its scopes and its parameters. The name type is a
  `sealed record`. "Anonymous" is a property of the requirement, not a name somebody could pick.
- **Credentials are found by name.** `AuthCredentials` has one slot per kind; it becomes a map with typed helpers. Configuration gets `Auth:Schemes:<name>:…`.
- **The hook returns the authorized `Request`,** and the runtime checks its origin and scheme again. Entries apply in registration order, with signers last. If any entry has no
  credential, nothing is sent.
- **Then** the `Auth` stage accepts only `AuthorizationPolicy`. Closing it earlier would push signers to an unguarded stage.
- **The token cache takes a partition value** from the call or the credential, so one client can serve several users (#187).
- **A query-string key** follows A, because the runtime has to remember the value it added and remove that value for other hosts.

Write the complete `PublicAPI` diff before approving this package. Land the types and the stamping together: a requirement type whose main feature fails at run time is worse than one added
later.

### C. One policy contract, with no hidden blocking (high value, M)

- `HttpPipelinePolicy.Process` and `TokenCredential.GetToken` become abstract.
- `Send` over a transport with no synchronous face throws `NotSupportedException` and names `AsBlocking`. Without this the same deadlock survives with every policy correct.
- `HttpPipelineSynchronousPolicy` gives simple policies one body for both faces. Both hooks return a value. The first version had `void OnReceivedResponse`, which could never
  replace a response.
- `builder.OnRequest` and `builder.OnResponse` take a lambda, at `PerCall`, `PerHop` and `PerAttempt` only.
- The responses of a failed attempt are released. One that arrives after the failure is released on arrival, and an exception must carry a buffered copy, not a live response.

```csharp
public abstract class HttpPipelineSynchronousPolicy : HttpPipelinePolicy
{
    protected virtual Request OnSendingRequest(Request request, PipelineContext context) => request;
    protected virtual Response OnReceivedResponse(Response response, PipelineContext context) => response;
}
```

A policy that sends again must still dispose the response it replaces. That stays the author's duty, so `PipelineRunner` has to say it.

### D. One per-call options type, and deadlines that hold (high value, L)

| Option | Bounds | Default | Set on |
|---|---|---|---|
| `OverallTimeout` | the call, including the body when the SDK reads it (typed calls, pages) | none | client, call |
| `AttemptTimeout` | one send, to the headers | 100 s, moved here from the transport | client, call |
| `ReadTimeout` | the longest gap between two body reads | 100 s, off for `text/event-stream` | client, call |

One rule for all three: `null` means "use the next level's value", and `Timeout.InfiniteTimeSpan` means "none". The pipeline resolves them once. It gives the transport the
effective attempt value and clears the overall one, because two layers arming the same deadline race. The transport's own `Timeout` applies only without a pipeline.

- **Failures.** One mapping point decides by asking which source fired, not by the exception's type. A caller's cancellation keeps the caller's token.
- **Retry.** The call carries its absolute deadline. When the next wait does not fit, the live response is returned unread. A server hint above `MaxRetryAfter` (60 s) also
  ends the retries; it never causes an early one.
- **Token fetches.** Short deadlines make #144 worse, so the detached fetch lands first.
- **`RequestOptions`** gains `Headers` and typed properties, with a matching `TryGetProperty`, and loses `Timeout` and the unread `Tags`. The `Send` overloads that take
  `DexpaceClientOptions` go, once redirects can be turned off for one call.
- **The operation's name** comes from `OperationDescriptor`, which already holds it. It does not belong on the options the caller fills in.

### E. Delete what Java deleted (high value, L)

`Execution/` and `Recovery/` hold 1,607 lines. About 1,100 of them can go, with the 482 tests of the two folders to remove or port.

| Type | Fate |
|---|---|
| `ContextStore`, `DexpaceCallContexts`, the four context types | deleted |
| `RecoveryDispatcher`, both chains, `RetryRecovery`, the step interfaces, `StepFailure` | deleted |
| `Outcome` | internal, next to the retry engine |
| `IdempotencyKeyStep`, `ClientIdentityStep`, `ErrorMappingStep` | folded into their policies, which keep the settings |
| `ClientIdentityMode` | moved beside its policy |
| `CallKey`, `InstrumentationContext` | replaced by a call number and the operation's `Activity` on `PipelineContext` |
| `PipelineStage.Serde`, `PipelineContext.Activity`, `WithActivity` | deleted; no shipped policy uses the stage |

`BoundedMap` stays, because the token cache and Digest use it. The `Operation` stage goes with D. `PerHop` ships no policy either: keep it only if the test client or a named use needs it.

### F. Bodies and telemetry that leave the call alone (medium value, L)

- **Body logging** records what the caller reads and writes one event at the end. On dispose it cancels the read, releases the stream, and then logs from a copy taken under a lock. The event carries the
  attempt's trace ids as explicit keys, since the span has ended by then.
- **Bounding a read,** for `ReadTimeout` and for error bodies. On the asynchronous face, cancel the read. On the synchronous face, end the read from the reader's own side, with a receive timeout in the stream filter the SDK
  already installs. Never dispose a response under a read that is still running (#181). Over a borrowed `HttpClient` the synchronous limit cannot be kept, and the documentation says so.
- **Metrics.** The two instruments that duplicate `System.Net.Http` are the only two the SDK has. Replace them with one operation duration that carries attempts and outcome, so the
  meter does not end up empty. Metric names are a contract, so this part lands before the first publish.
- **One error classification** serves spans, metrics and logs, and one line is logged per retry.

### G. The public surface (medium value, M)

- **Names.** `IHttpClient` reads as an interface over `System.Net.Http.HttpClient`. Rename the two interfaces to `IHttpTransport` and `IAsyncHttpTransport`, and carry the word through the options, helpers and
  package types. Java kept one interface with an optional method; keeping two is a .NET choice. `Request` leaves the namespace called `Request`.
- **Handlers.** `IResponseHandler<T>` gains its synchronous member before the publish. A 2xx guard and a no-content handler can follow.
- **DI.** `ConfigurePipeline((sp, builder) => …)`, and composition errors at host start. This is the .NET answer to a Java plugin, so it ships with C.
- **Checks.** `EnsureSuccess` becomes `ThrowIfError`. `Build` refuses an `HttpPipeline` and names `Nest` and `Flatten`; `Nest` keeps working.
- **Defaults.** `SetDatePolicy` leaves `CreateDefault`.

Every new option in A, D and F also needs a configuration key or an entry on the code-only list, or a DI test fails.

## What to leave in Java

| Java feature | Why not here |
|---|---|
| `HttpPlugin`, install scopes, `minSdkVersion` | An extension method on `PipelineBuilder` and a NuGet version range. |
| `requiredPlugins` | A package reference cannot check that a policy is installed in this pipeline. A small `PipelineBuilder.Contains<T>()` can. |
| `Order.before` / `after` by string id | Stage plus insertion order, and `InsertBefore<T>`. No case was found that needs more. |
| One suspend engine | Driving an async engine from a sync caller is sync-over-async in .NET. The runtime itself uses the `bool async` pattern. |
| `Monitor` and typed events | `ActivitySource`, `Meter` and `ILogger` carry 8 of the 11 events already. |
| Tracing split from logging | The listener and the log level already switch them separately. |
| `sendSubrequest`, `detachedSideSender` | A policy uses its continuation. A credential uses a second pipeline over the same transport; `auth.md` has to show that before the publish. |
| `call.fork`, executors, schedulers, propagators | `Task.WhenAll`, the context's token and `ExecutionContext`. |
| Raw JSON tree, push SSE parser | `JsonElement` and `Stream`. |
| Four-state `JsonField`, leak detector | Deferred until a generator, or a user, asks. |

**Worth reporting to java-sdk:** removing secret query parameters by name damages a pre-signed redirect that uses the same name; and cancelling a shared token fetch when its last
waiter leaves starves low-rate clients (0 of 10 calls served, against 9 of 10 with a detached fetch).

**Different because .NET is different:** responses are released on failure only, because side requests go through the continuation here. An idempotency key does not prove that a retry
is safe, because `CreateDefault` stamps one on every `POST`.

## Decisions for the lead

1. **The specification (#174).** *Recommended:* one machine-readable amendment file now, and a full import once Java separates portable requirements from engine mechanics. Five gates have to learn to read it, and
   the ledger's cap of five unmet MUSTs needs a ruling that a retired requirement does not count. These depart from vendored MUSTs:

   | Work | Requirements |
   |---|---|
   | A | `AUTH-29`, `PIPE-17` |
   | B | `AUTH-1`, `AUTH-2`, `AUTH-26` |
   | D | `HTTP-34` |
   | E | `CTX-*`, most of `RECOV-*`, `PIPE-4` |
   | F | `BODY-22`, `BODY-23`, `BODY-28`, `OBS-36` |
   | G | `PIPE-26` |
   | #141, #147 | `RETRY-21` and `RECOV-24`, `AUTH-14` |

2. **The trust rule (#194).** Four rows of a permanent `Security` test assert that an unknown custom header survives a cross-origin redirect. A safe list withholds it. *Recommended:* accept the stricter rule and change that one
   assertion. The alternative is a list of secret names, which always trails real APIs. Decide too whether a pipeline with auth and no `BaseAddress` is refused or only warned about; *recommended:* a warning.
3. **Errors by default (#178).** `CreateDefault` returns a 4xx or 5xx as an ordinary response, so an event stream over a 401 looks empty. *Recommended:* map errors by default, with an opt-out.
4. **Re-sending a `POST` (#199).** The default repeats any request with a replayable body. *Recommended:* only when the operation says the API honours the key, stated on `OperationDescriptor`. It departs from
   `RETRY-5`, so make it a change of its own.
5. **What goes before the first publish.** *Recommended:* split by kind of change, not by package. Before: the defects, the deletions, new abstract members, removed or renamed members, changed defaults, the trust rule, and
   metric names, which is steps 1 to 14. After: everything purely additive. `0.1.0-alpha.1` can also be published as soon as the defects are fixed, with the breaks following in `0.2`.

## Order

The steps are numbered as in [Tracked work](#tracked-work).

- **Steps 1, 2, 4, 6 and 9 can start now.** None of them waits for a ruling. In step 1, #181 comes first: the other limits on body reads depend on it.
- **Step 3 needs decision 1,** and everything that departs from a vendored requirement waits for it.
- **Step 5 starts with the store,** and comes before the packages that touch the same files.
- **Steps 7 and 8 are designed together,** because both rewrite `AuthorizationPolicy`. They need step 6.
- **Step 10 needs step 9,** because short deadlines make the token defect worse. Step 11 needs step 8.
- **Steps 13 and 14 are the last before the first publish.** The renames go alone in one pull request.
- **Steps 15 and 16 can follow the publish.**

The generated client from step 2 keeps compiling through all of them.

Each step becomes a phase with its own design, plan and checklist, numbered from 13: the coverage gate orders phases by number alone and would treat a new `phase1` as older than the
MVP's. Record API changes in `PublicAPI.Unshipped.txt`, with `*REMOVED*` lines, and fold them into `Shipped` once before the tag. Ledger citations are re-derived in the pull request that moves them; there are about
250.

## Evidence and limits

- Six studies compared the two codebases, and a second pass tried to refute all 116 findings: 70 held and 46 changed. Six new reviewers then examined the first version of this document.
- The defects behind #135 to #187 were reproduced in separate programs. In #150 only the setting was: its DNS effect follows from documented runtime behaviour.
- The trust rule was run in a scratch copy. 19 of 5,684 core tests failed: 7 assert on the removed store, 4 on passing one options instance to every page, 4 are the rows in decision 2, and 4 pin behaviour that A changes on
  purpose. `TrustedOrigins` was an internal property there, with no validation, no configuration key and no log line.
- The store figure comes from skipping its registrations, not from deleting the types.
- B, C, D and F are designs. Nothing in them was built, apart from a probe of the hook base class and one of the logging stream.
- Only the core test project was run against the prototypes, not the transport, DI, conformance or AOT projects.
- The Java test suite was not run.
