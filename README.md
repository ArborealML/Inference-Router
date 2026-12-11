![AIR — Arboreal Inference Router](docs/images/air-banner.svg)

# Arboreal Inference Router

AIR gives OpenAI-compatible clients one HTTP endpoint for inference across
local and remote backends. It queues requests by model, gives interactive
threads priority over queued background work, and uses engine health and
available slots to decide what can run. Clients can request a context window
or serving profile and stream the reply through the same endpoint.

[License](LICENSE) · [Specification](SPEC.md) · [CI workflow](.github/workflows/ci.yml)

## Try it without a GPU

From a checkout, use the [.NET SDK pinned by the repository](global.json),
Bash, Python 3 and curl. The smoke script starts AIR and a fixture backend
on loopback and stops both when it exits. It needs ports 18123 and 18321 free.

```bash
dotnet build src/Arboreal.InferenceRouter.Cli -c Release
bash tools/ci/smoke.sh ./src/Arboreal.InferenceRouter.Cli/bin/Release/net11.0/air
```

On Windows, use Git Bash and pass the path to `air.exe`. A successful run ends
with `SMOKE OK`. It checks model discovery, buffered and streamed chat, the CLI
client, and the response to a backend failure. If the executable cannot find
.NET, set `DOTNET_ROOT` to the directory containing your installed runtime.

## Connect your models

The [DeepSeek and Qwen example](samples/router.models.example.toml) connects
two already running OpenAI-compatible backends. It uses the public model
families as starting points. Pick weights and quantization that fit your
hardware, then copy the backend's actual model IDs and URLs into the file.
Use that backend's launch instructions to load the weights and set its
context and slots. Adjust the sample's capacity probe paths for your backend
if you want AIR to report those settings.

```bash
cp samples/router.models.example.toml router.example.toml
dotnet run --project src/Arboreal.InferenceRouter.Cli -- config -c router.example.toml
dotnet run --project src/Arboreal.InferenceRouter.Cli -- serve -c router.example.toml
```

The `config` command validates the file offline. Keep its output private if you
configured internal addresses, credential-file locations or lifecycle
arguments. The second starts AIR at the sample's loopback address. On Linux, it returns once the user service is listening. Use `air restart` to finish
accepted work and wait for the replacement service to become ready. An older running
service needs a one-time stop and start with this version before it supports `air restart`.
Use `air stop` for graceful shutdown or `air stop --force` to kill the service.
Use `serve --foreground` when running under another supervisor. Check the models
reported by your backends before sending requests.

```bash
curl -fsS http://127.0.0.1:8399/v1/models
curl -fsS http://127.0.0.1:8399/v1/chat/completions \
  -H 'Content-Type: application/json' \
  -d '{"model":"deepseek","messages":[{"role":"user","content":"Explain a priority queue in one sentence."}]}'
curl -N http://127.0.0.1:8399/v1/chat/completions \
  -H 'Content-Type: application/json' \
  -H 'X-Inference-Thread: example-conversation' \
  -d '{"model":"qwen","stream":true,"messages":[{"role":"user","content":"Give one example of a queue."}]}'
```

The sample aliases `deepseek` and `qwen` route to the configured canonical
IDs. Keep the aliases when replacing those IDs to reuse these calls. Point
other clients at `http://127.0.0.1:8399/v1`. An ordinary AIR listener exposes
its admin endpoints to callers that can reach it. For a shared network, use
an authenticating TLS proxy or an enrolled protected listener. See the
[client integration guide](docs/ai-integration.md).

## Features

- **Inference and model discovery.** Use buffered or SSE chat, legacy text completions, and model discovery covering configured and last-observed models per engine. AIR preserves complete SSE blocks and reports an interrupted stream. Stream buffer and upstream idle limits are configurable. [HTTP reference](SPEC.md#6-http-surface-server-project)
- **Queues, priorities and capacity.** Named threads share scheduling limits. Raise queued work's priority, request a context minimum or exact serving profile, and see which eligible routes are busy. Independent routes can keep serving while another route waits. After two minutes by default, the oldest eligible ticket takes precedence for competing capacity. Ordinary queue waits default to one hour. [Queue semantics](SPEC.md#55-queue-semantics)
- **Lifecycle ownership.** Forward to externally managed backends, use a delegated selector, or let AIR manage a pinned Docker recipe. Named profiles can have different launch settings even when their context and slot counts match. A queued request can drive an eligible local model switch and receive the reply on its original connection. [Local model switching](docs/local-model-switching.md)
- **Local thread residency.** On a router-owned Docker group, AIR gives an open chat thread time to return before another request replaces its model or profile. The thread can use this preference without a Pi run declaration. The engine setting `tool_continuation_grace_ms` limits the hold. [Queue semantics](SPEC.md#55-queue-semantics)
- **Physical timing history.** AIR can save local group switch times and the first request after startup. It records prompt processing, useful output, and verified tool returns when observed. [Timing history configuration](SPEC.md#7-configuration-toml)
- **Optional measured group scheduling.** Local Docker groups can compare when the last waiting reviewer would finish under different model orders. Configure `scheduler.group_scheduling = "shadow"` to read forecasts in the event feed or `"measured"` to use them when enough compatible history exists. The default is `"off"`. [Scheduling rules](SPEC.md#55-queue-semantics)
- **Hosted model capacity.** Forward-only endpoints can advertise a separate context window for each loaded model. AIR checks the selected model at dispatch, applies a shared configured concurrency cap, and reports a missing capacity declaration or an insufficient window. [Hosted configuration and fit](SPEC.md#76-serving-profiles-and-context-window-escalation)
- **Shared model selectors.** Enroll exact engine and model pairs under one selector. AIR chooses among the permitted placements using each variant’s context window and current capacity. Scoped discovery reports eligible concrete placements, and exact model IDs keep their existing meaning. [Configuration and protected routing](SPEC.md#7-configuration-toml)
- **Required upstream headers.** Set a literal policy header on every generation sent to a configured hosted engine or enrolled direct chat provider. AIR keeps each declaration scoped to that route and disables redirects. [Configuration](SPEC.md#7-configuration-toml)
- **Pi session cost.** Attribute provider-reported USD charges and token-rate estimates to the completed AIR route. Declare shared unmetered serving hosts to record zero incremental cost, including when Pi receives a tool call before AIR records cancellation. Pi persists each amount and its source and includes known amounts in `/session`. [Configuration](SPEC.md#7-configuration-toml)
- **Scoped commercial costs.** Use `air status --read-enrollment FILE` for the enrolled group’s provisional, unresolved and settled spend. Use `air tickets ID --read-enrollment FILE` or `air top --ticket ID --read-enrollment FILE` to compare a ticket’s estimate, provider report and verified settlement. [Read enrollment and permissions](SPEC.md#11-cli)
- **Operator controls.** Use `air status`, `air models`, `air tickets ID`, `air events` or the read-only `air top` monitor. `air top` opens on Hosts. Press 1–6 to select Hosts, Engines, Queues, Events, Threads or Models. Models shows each configured engine and model placement, including cold models, with its context windows and lane counts. Use `air top --ticket ID` to open Events with the ticket selected. Threads shows recent ordinary chat prompts and live provider reasoning, tool calls and assistant replies. Hosts summarizes reported availability, serving models and router in-flight work for each identified host or provider. Select any row, including Unassigned, to inspect its engines. Configure display hints for tunnels and other forward-only routes with the [inventory sample](samples/router.hosts-inventory.toml). The waiting request’s ticket reports completed local switch steps through startup or adoption. The HTTP API supports cancellation and explicit model switches, and operators can enable authenticated config reload and exact target reset. [CLI and shell completion](SPEC.md#11-cli) · [Configuration reload](SPEC.md#77-runtime-configuration-reload)
- **Drain-first service restart.** On Linux, use `air restart` for the local background user service. AIR finishes queued and active inference, including streams and model switches. New inference receives a retryable 503 during the drain. Ctrl+C before the handoff reopens admission. The command verifies that the replacement is ready. [Service commands](SPEC.md#11-cli)
- **Live configuration reload.** Edit the running router's startup file and use `air reload` to apply supported changes while admitted work continues. Supply the reload credential through `--token-file` or `ARBOREAL_ROUTER_RELOAD_TOKEN`. The command reports the resulting generation. [Configuration reload](SPEC.md#77-runtime-configuration-reload)
- **Managed concurrency.** Use `air concurrency`, `air concurrency set N` and `air concurrency clear` with the router’s reload credential to control a managed model’s admission target. Use `--host` or `--engine` when multiple residents match. AIR remembers the target across restarts and context changes, reports effective and attainable capacity, and drains accepted work before expanding onto a configured native recipe. [Concurrency and serving profiles](SPEC.md#76-serving-profiles-and-context-window-escalation)
- **Pi integration.** The checked-in Pi 1.3 extension supplies a model picker, context controls, request status and cancellation, and backend-dependent throughput reporting. A turn retains its model across tools. An explicit increase to that model’s ordinary context window applies to the next fresh tool continuation. Configure output ceilings and thinking controls per AIR placement. An ordinary explicit context choice or known catalog default sets a token minimum. AIR chooses the serving profile and parallelism. The optional numeric context floor needs an enrolled Maya DeepSeek text route and a supporting listener. Ordinary sessions start with sensitivity off and persist the user’s `/sensitive on|off` setting. Sensitive ordinary sessions use only trusted AIR routes configured by the operator. An enrolled session can read confirmed group sensitivity before inference, escalate it, or lower it with a distinct enrolled user command proof. Older enrollments retain separate human approval. Protected chat, text tool continuations and compaction can use a separately enrolled private destination. A failed escalation blocks dependent sends. [Pi setup and supported options](tools/pi-air/README.md)
- **Pi reasoning-effort history.** Opted-in local DeepSeek placements can keep past effort settings at their original response boundaries when you change the current level. Pi rebuilds those markers from the active conversation after resume, fork or compaction. [Route capability setup](tools/pi-air/README.md#configure-request-fields-for-an-air-route)
- **Pi restart wait.** If local AIR refuses a chat before admission during `air restart`, Pi can wait up to five minutes. When AIR returns, Pi checks the current route and submits the captured request. [Pi setup and controls](tools/pi-air/README.md#model-and-request-controls)
- **Protected conversation policy.** An enrolled launcher can bind a new insensitive root. The router preserves that policy group through resume and derivation. Authorized sessions can raise sensitivity, and a separately enrolled human authority can approve lowering for the exact group and revision. The workstation authority retries approved changes until it durably records application and preserves the operation history for exact replay. [Protected policy API](SPEC.md#6-http-surface-server-project)
- **Offline tuning.** On Linux x64 with glibc, `air tune plan` turns a configured catalog into a workload manifest and `air tune compare` compares observed summaries. [Tuning commands](SPEC.md#11-cli)

### In progress

Ordinary named chat on a router-owned local Docker engine can give a matching tool result one
opportunity to reuse the resident. While competing work waits for the last lane, AIR draws every
500 ms by default. The first draw keeps the lane with 80% probability. Later draws increasingly
weigh priority and queue age. An eligible tool result can claim immediately. Accepted drains and
overdue requests take precedence, and spare slots stay available. Set `tool_continuation_grace_ms = 0`
on the engine to restore ordinary ordering. Pi releases its run's preference when the run ends,
including when the user cancels during a tool. Paired live client qualification is pending.
[Queue semantics](SPEC.md#55-queue-semantics)

On an enrolled warm Maya DeepSeek text route, the v2 API supports automatic context fit and explicit token floors. The router measures the queued request before dispatch. Cold counting and installed Pi v2 support are pending. [Context fit](SPEC.md#numeric-context-fit-for-enrolled-maya)

The protected router can use authenticated host managers, fixed-placement
ingresses and a single writer with durable ticket and use records. Those paths
require independent authority and confinement evidence on the installed
hosts. A manager can set its own operation budget, and the writer honors an
earlier original cutoff. Stock process fixtures cover the first approved
resident in a catalog, exact retirement and writer recovery.
[Deployment contract](SPEC.md#121-router-host--listener)

Protected commercial serving requires enrolled HTTPS destinations, caller
authority and a durable spend reservation. The
[disabled provider examples](samples/router.commercial-disabled.toml) load
without enabling paid requests. Subscription entitlements and billing,
installed native retirement, broader numeric context fit, and hardware
tuning across deployed backends remain in qualification.

Installed sensitivity controls require provisioning the trusted root launcher and
independent human approval authority for that deployment.
The workstation authority can hold scope, policy and approval state in a separate
local OS service. It checks the initial conversation classification and the exact
human approval before committing any change to insensitive. Its writer serves
separate ordinary and protected listeners
through the same local scheduler and resident lease. Installed Pi and OS
authorization qualification remains in progress.

### Planned features

Measured placement across hosts, request batching, switch-rate limits, and
a browser-based operator view are planned. [Delivery milestones](backlog/milestones/README.md)

## Configure Docker switching

The [native Docker sample](samples/router.native-docker.toml) shows a launch
command, a model directory bind and the image ID, named repository digest and
platform pins. Set those values for the backend image and model paths you
use. The [legacy selector sample](samples/router.toml) shows delegated
launches and additional serving profiles. Use `air config -c FILE` to check
either file offline. Starting AIR with lifecycle enabled can change running
containers. Keep smoke tests on the [forward-only sample](samples/router.safe-smoke.toml).
TOML and JSON use the same schema.

## Build and contribute

Build from source for current development. The
[release workflow](.github/workflows/release.yml) publishes Linux x64 and
Windows x64 archives with SHA-256 checksums. To publish a standalone Linux
executable with a native toolchain installed, run the following command.

```bash
dotnet publish src/Arboreal.InferenceRouter.Cli -c Release -r linux-x64 -p:PublishAot=true
```

Run `air --version` to see the release tag or development label and the commit
embedded in the executable. Builds from source archives report the commit as `unknown`.

Run the focused checks in the [contributor guide](AGENTS.md). The
[routing library](src/Arboreal.InferenceRouter/) owns queues, scheduling and
engine state. The [server](src/Arboreal.InferenceRouter.Server/) exposes the
HTTP API, and the [CLI](src/Arboreal.InferenceRouter.Cli/) can host it or act
as a client. See the [benchmark guide](docs/benchmarks.md) for measurements
against the fixture backend.
