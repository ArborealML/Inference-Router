# Use AIR from Pi

The extension targets Pi 1.3. Start AIR with a configured loopback listener.
From the AIR checkout, use Pi's `-e` option to load the extension and choose a
canonical model ID that your listener lists at `/v1/models`. This command uses
the port in the [DeepSeek and Qwen example](../../samples/router.models.example.toml).

```sh
PI_AIR_BASE_URL=http://127.0.0.1:8399/v1 \
  pi -e "$PWD/tools/pi-air/index.mjs" --provider air --model deepseek-v3
```

Replace the port and model ID if your configuration uses different values.
`PI_AIR_BASE_URL` must use `http://127.0.0.1` and end in `/v1` with no
trailing slash. Set `AIR_API_KEY` if your local listener requires a bearer key.
Pi needs a configured serving profile or an observed context window for the
selected model. The sample reads that window from
`default_generation_settings.n_ctx` in the backend's `/props` response.
Adjust the probe if your backend reports it elsewhere. Use `/model` to
change the active model after startup.

### Optional launcher integration

The installer can update an existing compatible Python launcher. It takes
the launcher file as its argument and checks for `router_provider(path)`,
`main()`, and the expected settings, environment and execution paths before
replacing the file. Keep a copy of your launcher before installing. The
installer embeds the catalog and sensitivity helpers in the extension entry.

```sh
python3 tools/pi-air/install.py /path/to/launcher.py
AIR_CONFIG=/path/to/router.toml python3 /path/to/launcher.py
```

The launcher uses the configured AIR listener and keeps its existing discovery
path when AIR is unconfigured. To upgrade an embedded installation, rerun the
installer. In each open interactive Pi session, run `/reload` when the session is idle.
During a response, tool run, restart wait or compaction, Pi refuses `/reload` and lets the work continue.
Enter `/reload` again when the work finishes. A new Pi process loads the installed entry at startup.

## Model and request controls

- **Select a model** with Pi’s built-in `/model`. Both loaded and cold configured models appear. A fresh session prefers a healthy resident. If none is resident it starts on the configured default when available. Pi restores its saved model on resume. Catalog and engine notifications update the picker while the session is open. Reconnection and `/reload` fetch the current snapshot.
- **Choose a shared selector** when AIR advertises one. It appears beside its exact model variants, and `/context` lists the available windows for that selector. Pi sends the chosen window as its ordinary minimum, including the window selected by `/context default`. A bound session reads the picker from its enrolled group. [Shared selector configuration](../../SPEC.md#7-configuration-toml)
- **Read throughput** in the AIR footer. Pi shows Reading Context, Reasoning, Responding, Preparing Tool, or Executing Tool as those events arrive. Only Reading Context shows a percentage, for example `Reading Context (47.5%)`. Prompt completion includes cached tokens; throughput measures newly processed tokens. During prefill, Maya and Strata can report newly processed tokens and elapsed prompt time. During decode, Pi uses per-token timings or streaming usage counts where available. A tilde marks a text-based estimate (four characters per token). A dash means no usable sample has arrived; a backend without prompt-progress events cannot show live prefill. For a model shared by different backend families, AIR selects the engine after admission. Pi omits family-specific request flags and uses the progress or timings the stream supplies. Final backend timings replace estimates. Use `/air-status` for the ticket ID.
- **Set the conversation ceiling** with `/context 64k`, `/context 1m` or `/context default`. `/context` lists each token window once and shows the observed resident window separately. The ceiling controls Pi's transcript, compaction and output budget. An ordinary explicit selection or a known catalog default also asks AIR for that many tokens. AIR selects the serving profile and slot count. On restore, Pi preserves a saved capacity while it remains configured. If a fresh catalog confirms its withdrawal and supplies a configured default, the next request uses that default and retains any explicit floor.
- **Require a minimum window** with `/context floor 64k`. The floor is independent of the ceiling and persists per session branch and model. Use `/context floor off` to resume ordinary AIR routing. The current floor contract applies to the enrolled DeepSeek text shape described in the [router specification](../../SPEC.md#numeric-context-fit-for-enrolled-maya). A listener without numeric support cannot receive an explicit floor.
- **Change the context during a tool** with an explicit window such as `/context 128k`. If the new window is larger for the active model, Pi uses it on the next fresh tool continuation. An issued request and its retries keep their window. Pi shows the selected and active windows and when the change applies.
- **Change the next turn** with `/model`, a smaller context window, or `/context default`. The model and priority stay fixed across tool continuations. A queued follow-up uses the selection when Pi starts it. Direct registry calls use their own selection, and summaries keep their own thread identity.
- **Fit the transcript** before downsizing. If the transcript and output reserve exceed the ceiling, use `/compact` before lowering it. Pi can reduce the output limit and add a compaction notice when the local budget has room for that notice. The backend still qualifies the original numeric request under its own render and fit contract.
- **Check sensitivity** with `/sensitive` or `/sensitivity`. Both show the current session or confirmed group sensitivity. Use `on` to escalate and `off` to lower. The footer displays `s: y` for on and `s: n` for off.
- **Set the request priority** with `/priority normal`, `/priority high` or `/priority low`. Use `/priority default` to defer to the router’s configured priority. The session saves the choice for its branch.
- **Follow a request** in the Pi footer or with `/air-status`. The extension reads the ticket returned by the original inference response. While the displayed ticket is queued, the composer shows **Waiting**. Dispatch restores Pi’s usual working indicator. The footer clears when the stream ends. Pi shows the result in the transcript, and the command can read the latest ticket on this branch after completion. `/air-cancel` aborts this session’s active inference connection. If several calls overlap on one branch, run `/air-cancel` to list their IDs and use `/air-cancel ID` for the intended call. Pi’s ordinary abort also propagates to AIR.
- **Wait through `air restart`.** If local AIR confirms that it refused your request before queueing it, Pi shows **Waiting for AIR restart**. Pi waits up to five minutes, checks the current route and sensitivity, and sends the same prepared request. Use ordinary abort or `/air-cancel` to stop the wait. The restart wait applies to ordinary and trusted-only loopback chat. [Restart behavior](../../SPEC.md#132-design-research-pass-disposition)
- **Cancel a run during a tool** with Pi’s ordinary abort. With a compatible local listener, Pi tells AIR to release the run’s tool preference while the tool is still unwinding. Waiting requests can then compete for the lane. Pi uses the same registration for tool returns and retries, and releases it when the run settles.
- **See session cost** with `/session`. AIR attributes each response to its completed ticket and selected route, including later responses in the same tool turn. Pi saves the reported, estimated, local or settled source alongside the assistant message. If AIR cannot attribute an amount, the session total omits it. Configure hosted response evidence and rates in AIR. [Cost configuration](../../SPEC.md#7-configuration-toml) A completed ticket for an explicitly unmetered host records zero incremental cost. If Pi cannot verify the receipt, it leaves the amount unknown.
- **See recorded AIR attribution** with `/air-cost`. It lists the known subtotal, its estimated portion when present, and unpriced requests across all saved branches in the session. It reads the transcript locally after reopen and counts each recorded request once, including requests that share a ticket identifier across router restarts. A protected request that loses its connection after dispatch begins can remain unpriced even when Pi never receives a ticket.

Live Pi qualification verified 32k and 256k inference. With two requests in flight, cancelling the selected ticket left the other request running through completion.

The extension uses read-only admin discovery and ticket snapshots. Pi streams the original response through its OpenAI adapter. AIR launcher settings disable automatic transport and agent-error retries. The client sends its session ID as `X-Inference-Thread`. It verifies the actual listener's catalog header before sending an explicit `X-Inference-Context` floor. Ordinary requests send `X-Inference-Required-Context` for an explicit window or a default known across the model's advertised placements. An exact model with only an observed window uses it for local budgeting. A selected preview ceiling with the floor off applies only to Pi's local budget. Ordinary selections keep using their minimum when the listener gains numeric preview support. Enable the floor-only preview for a disposable Pi session with `PI_AIR_NUMERIC_CONTEXT_PREVIEW=1`. A manual numeric choice starts the preview for that model. A saved floor refuses inference when the preview is disabled. Clear it with `/context floor off` or enable the preview again. Automatic exact fit is unavailable.

Run the catalog checks with `node --test tools/pi-air/catalog.test.mjs`. With Pi 1.3 on the path, `python3 tools/pi-air/test_prompt_budget.py` verifies a same-session extension upgrade and that a new prompt exceeding the selected window reaches the user as an error before an inference or automatic compaction request reaches the loopback fixture.

`python3 tools/pi-air/test_turn_selection.py` checks the request model and captured context during a held tool call, retry, queued follow-up, and cancellation. It also checks child-session attribution, direct registry calls with the caller's thread and cancellation, threshold and retention settings for automatic compaction, and separate routing for manual and automatic summaries.

## Configure request fields for an AIR route

Pi uses standard OpenAI chat fields for a model that can route to an unknown or hosted engine. The common request keeps the transcript, tools and output limit. A route only receives a top-level `reasoning_effort` when every candidate supports that field and value. This check includes candidate aliases and applies to retries, summary requests and direct registry calls. Explicitly configured local engines use their chat template and native progress fields when all candidate engines support them.

Save a capability file at `~/arboreal/inference-router/pi-wire-capabilities.json` or set `PI_AIR_WIRE_CAPABILITIES_FILE` to its path. Use the exact engine and canonical model IDs from AIR's catalog. Declare only capabilities confirmed by the upstream. A missing default file uses standard OpenAI behavior. An explicit path must name a readable capability file. Run `/reload` in Pi to load changes.

The [example capability file](../../samples/pi/wire-capabilities.example.json) includes both types of adapter. `maxOutputTokens` is a positive integer and defaults to 32,768 for each placement. Pi uses the lowest ceiling across all placements for a request spelling, including aliases. The selected context, transcript fit and smaller caller limits can further reduce the output allowance.

For qualified local adapters, set `dialect` to `llama` or `hyper` and declare supported levels with `templateReasoningEfforts`. Pi keeps the levels shared across applicable local placements. An omitted list uses the template defaults. An empty list disables selectable reasoning for the placement. For `openai`, declare supported top-level controls with `reasoningEfforts`. `none` enables the Pi off choice. An empty OpenAI effort list leaves reasoning to the upstream. A mixed local and hosted model also leaves reasoning to the upstream because the two routes encode it differently. A required structured-output parameter needs support on every route. An unavailable requirement fails before the POST. For providers with a final usage frame, `stream_options` requests `include_usage: true` when every candidate route declares support. Hosted estimates use AIR's confirmed per-model rates and their recorded timestamp. Protected cost attribution uses the session’s enrolled HTTPS origin and dedicated policy-group read proof.

For a local DeepSeek renderer that implements effort history v1, declare the capability
on every eligible placement of the model, including routes reached through aliases.

```json
{"engines":{"example-local":{"dialect":"llama","models":{
  "deepseek-model":{"effortHistory":"deepseek-v1"}
}}}}
```

Pi places the first known effort and later changes at their assistant boundaries while
sending the current setting in the usual template controls. It reconstructs those markers
from the projected conversation when you resume or fork. Ordinary agent replies and tool
continuations can use v1. Protected writer requests, explicit numeric floors, summaries
and direct or inherited provider calls use the existing wire format. Remove the capability
and reload Pi to return ordinary agent requests to the existing format.

When upgrading an existing installation, copy its capability file and explicitly declare the adapter for each local engine. Add `templateReasoningEfforts` for models with qualified template presets and `maxOutputTokens` where the previous model ceiling differed from 32,768. Preserve existing OpenAI effort lists, optional parameters and `effortHistory` declarations. Check the copy with a disposable Pi session before installing it.

## Read current session sensitivity from another extension

An external operator can authorize a saved Pi session to read one existing AIR policy group.
Install the private JSON file at `${XDG_CONFIG_HOME:-$HOME/.config}/arboreal/pi-sensitivity-bindings.json`
or set `PI_AIR_SENSITIVITY_BINDINGS_FILE` to its absolute path. The explicit path takes priority.
The next sensitivity read in a running Pi process can discover a newly installed binding. The
operator supplies a proof already enrolled for the group with `Read` permission. Use a
read-only proof for this integration. Store the proof as a single line in its own file.
The binding and proof must be regular files owned by the Pi user or root, with
owner-only permissions such as `0600` or `0400`. AIR's ordinary API key has no role in this read.

```json
{
  "version": 1,
  "bindings": [{
    "sessionId": "PI_SESSION_ID",
    "sessionFile": "/path/to/approved-session.jsonl",
    "origin": "https://air.example.org:7443",
    "group": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
    "readProofFile": "/path/to/air-read-proof",
    "caFile": "/path/to/air-trust-anchor.pem"
  }]
}
```

Use the approved direct or forwarded HTTPS origin of the mutable protected writer. Omit
`caFile` when it uses the system trust store. HTTPS checks the configured origin's certificate
and hostname. The file authorizes the saved session and its normal conversation turns.
An independently authorized restored session can reuse its binding at the same path and ID.
A fork, a new session, or a restored copy at another path needs its own authorization.
An ordinary unbound session starts off. A protected session that loses its binding reports effective on.

For a new authorized root, a trusted launcher may start stock Pi with
`--session-id PI_ROOT_UUID --session-dir /path/to/private/sessions` and set
`PI_AIR_SENSITIVITY_ROOT_FILE` to a private operator manifest. The manifest names the
exact root UUID, its session directory, a writable private state file and the distinct
proof enrolled for root creation. It also supplies the group’s scoped proofs.

```json
{
  "version": 1,
  "sessionId": "11111111-1111-4111-8111-111111111111",
  "sessionDirectory": "/path/to/private/sessions",
  "stateFile": "/path/to/private/root-binding.json",
  "origin": "https://air.example.org:7443",
  "bootstrapProofFile": "/path/to/air-root-proof",
  "readProofFile": "/path/to/air-read-proof",
  "escalateProofFile": "/path/to/air-escalate-proof",
  "inferenceProofFile": "/path/to/air-inference-proof",
  "caFile": "/path/to/air-trust-anchor.pem"
}
```

Pi starts the root request during startup, even when the transcript file is still lazy.
The authenticated root response identifies the canonical group and store. Pi saves the
exact session path and ID with that association, then reads the scoped policy. Keep the
state file and the exact session file for restore. Existing conversations require explicit
binding or their own previously saved root association. Forks and new session IDs need
their own enrollment. A process started with a root manifest requires an exact root or
separately authorized session binding before inference.

An ordinary Pi session starts with sensitivity off. Both `/sensitive on|off` and
`/sensitivity on|off` update that session, including after resume or extension reload.
While on, Pi discovers and uses only trusted AIR routes. Set `trusted = true` on an
AIR engine to trust its models by default. A concrete catalog entry can set its own
`trusted` value to override that engine default. Pi checks listener support before
sending prompt bytes. Peer reads for ordinary
sessions return `{sensitivity: "sensitive" | "insensitive", scope: "session", revision: N}`.
The session revision starts at 1 and advances on each transition.

The peer extension can query through Pi's event bus. It receives a callback with
`{sensitivity: "sensitive", revision: N}`, `{sensitivity: "insensitive", revision: N}`,
or the session-scoped form above. An inactive or mismatched session query can return `{sensitivity: "unknown"}`.

```js
let newestRead = 0;
function querySensitivity(pi, ctx, show) {
    const read = ++newestRead;
    pi.events.emit("air:sensitivity:read:v1", {
        sessionId: ctx.sessionManager.getSessionId(),
        reply: result => { if (read === newestRead) show(result); },
    });
}
// Also advance newestRead whenever the view is closed or changes session.
```

Register for `air:sensitivity:refresh:v1` when loading the peer extension. This event
has no payload and also follows confirmed off commands. Query on `session_start` and
again on refresh using the current context.
That handles either extension load order. The peer should discard a callback if its own
view has switched sessions. Without a bridge reply, the peer has no authority to treat the conversation as off. Each available
read fetches fresh scoped status. Queries arriving during a read wait for a new read and
receive replies in order. If the waiting list is full, the active session returns effective on. Query
again after a policy change or when refreshing an open view. The event bus carries no group or proof
and is shared by extensions already trusted to run inside the Pi process.

A protected session defaults to effective on while binding. It also reports on
when the protected writer denies the read, the request times out, or the writer cannot
confirm its effective policy. Pi retains its latest observed revision and store across
reloads and proof rotation. It reports effective on for older or conflicting revisions.
Read-only bindings can still query a listener that omits the store ID. Mutation and
protected inference require an identified store and a consistent confirmed revision.
After Pi verifies a store, subsequent reads require that identity.
A local legacy writer or a protected ingress serving a fixed policy snapshot does not
provide this observation. Session changes cancel old reads and invalidate their replies.
`/sensitive on` (also `/sensitivity on` or the argument `sensitive`) and the one-way agent tool
`set_thread_sensitivity({sensitivity: "sensitive"})` request escalation for the saved session’s
bound group. Add `escalateProofFile` to the same binding for its separately enrolled
`EscalateSensitivity` credential. For protected chat, also set `inferenceProofFile` to a third
proof with `Inference` for that existing group. Each proof is a distinct owner-only file in the
same 43-character format as the read proof. Scope and credential issuance belong to the operator.
The policy operation contains only its operation ID, expected revision and target. An optional reason remains part of the tool transcript.

Escalation records a local requirement before the request. AIR must acknowledge the operation
at the expected policy revision, then a fresh scoped read must confirm the result. An ambiguous
response can be retried with `/sensitivity on`, including after reload of the same saved session.
Pi reuses the original operation ID and revision in its original store and group.
A stale revision requires a new explicit request. An unresolved escalation saved by an
older Pi client without a store ID needs operator reconciliation.
The footer stays at `s: y` while escalation awaits confirmation. Use `/sensitive` for policy details.

Both command spellings accept `off` or `insensitive`. If AIR already confirms the group is
insensitive, the command reports its revision. If AIR confirms it is sensitive, the command
uses the optional `lowerProofFile` when the workstation authority has enrolled its SHA-256 digest
as `Lowering` alongside the caller’s existing proof digests. This distinct proof grants only
lowering for its activated group. The user command submits the exact operation and revision,
checks confirmed policy and refreshes peers without opening an approval prompt. Without
this grant, the command uses the escalation proof to request separate human approval. It reports receipt
only after AIR accepts the request. If receipt is uncertain, retry `/sensitive off` to reuse
the original operation at that revision. Pi checks for confirmed lowering for up to one
minute while the session is active and refreshes peers when it sees the approval take
effect. Use `/sensitive` to check AIR's confirmed policy at any time. Pi releases a local
sensitivity requirement only after it confirms
insensitive policy at a later revision in the same store and group. It continues to use the
bound protected inference route. The agent tool remains escalation-only.

After AIR accepts a still-current request, Pi can print the exact approval command for
the store, group, revision and operation. Run it in a terminal on the workstation that
hosts the approval authority. A workstation can opt in to opening an approval popup
from the originating attached tmux pane. The root-owned
`/etc/arboreal-air/workstation-pi.json` must match the bound HTTPS origin, CA and store.
It contains `version` (1), `origin`, `caFile`, `policyStore` and the public `owner` name.
The configuration and public CA must have root-owned, non-writable ancestors and regular,
root-owned files. The popup invokes `sudo -k` with the pinned workstation policy program.
Configure the workstation to require fresh interactive authentication for that command,
followed by its exact-operation confirmation. Dismissing the popup leaves approval to
the independent authority. Pi displays the next policy state after an authenticated read.

A binding with `inferenceProofFile` sends ordinary AIR chat, tool continuations, retries and
auxiliary calls, including compaction, to the bound HTTPS origin. It sends the inference
credential and group header there. An unavailable proof, lost binding or unconfirmed escalation
blocks the request before sending its transcript. A control-only binding can confirm a group
policy. AIR blocks all inference for that session until the operator enrolls its inference credential. Unrelated unbound sessions keep their
ordinary AIR route. A positive group read alone does not establish that previous traffic went
through protected inference. For a bound or escalation-marked session, Pi refuses ordinary prompts and summarization through another selected provider. A child using another session ID must obtain its own binding. An independently loaded extension, external tool, or process making its own network calls requires separate egress controls. Catalog discovery uses the ordinary listener. After a protected stream completes, Pi can read its exact cost receipt at the enrolled HTTPS origin. Protected progress polling and remote cancellation are unavailable in this adapter. The ordinary listener receives only ordinary ticket lookups. Closing the stream closes its client connection. Protected chat currently rejects an explicit numeric context floor.

Enroll the writer's exact private destination with `Chat | PiTextChat` to use Pi's
streaming tool definitions, text tool results, local thinking controls and tool-free
summaries. Bind the Pi inference proof to that destination without commercial inference
or overflow authority. Tool execution stays in Pi. The writer rejects media, external
schema references and other controls outside this dialect before dispatch. An ordinary
context choice still sends its token minimum for AIR to route.

Run `python3 tools/pi-air/test_sensitivity.py` with Pi 1.3 and OpenSSL on the path. It loads
two extensions through real Pi RPC and uses disposable loopback servers.
