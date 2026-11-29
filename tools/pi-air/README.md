# Use AIR from Pi CLM

With Pi 1.3 and an existing Pi CLM installation, install the extension beside the launcher. The installer recognizes the launcher that ships an `air_provider.py` helper. It checks the launcher layout before replacing files. For upgrades, run the same installer and use `/reload` in the open session. The installer embeds the catalog and sensitivity helpers in the extension entry so the running Pi process picks them up together.

```sh
python3 tools/pi-air/install.py /path/to/pi-clm.py
AIR_CONFIG=/path/to/router.toml pi-clm
```

The launcher reads the local AIR listener from the configuration. Set `AIR_API_KEY` when that listener requires authentication. The existing legacy backend discovery still runs when the launcher has no AIR configuration. Existing Pi flags, session directory, tools and CLM extensions are available in both modes.

- **Select a model** with Pi’s built-in `/model`. Both loaded and cold configured models appear. A fresh session prefers a healthy resident. If none is resident it starts on the configured default when available. Pi restores its saved model on resume. Catalog and engine notifications update the picker while the session is open. Reconnection and `/reload` fetch the current snapshot.
- **Read throughput** in the AIR footer. Pi shows Reading Context, Reasoning, Responding, Preparing Tool, or Executing Tool as those events arrive. Only Reading Context shows a percentage, for example `Reading Context (47.5%)`. Prompt completion includes cached tokens; throughput measures newly processed tokens. During prefill, Maya and Strata can report newly processed tokens and elapsed prompt time. During decode, Pi uses per-token timings or streaming usage counts where available. A tilde marks a text-based estimate (four characters per token). A dash means no usable sample has arrived; a backend without prompt-progress events cannot show live prefill. For a model shared by different backend families, AIR selects the engine after admission. Pi omits family-specific request flags and uses the progress or timings the stream supplies. Final backend timings replace estimates. Use `/air-status` for the ticket ID.
- **Inspect context** with `/context`. The picker labels each configured profile with its capacity and slot count by engine, alongside observed residency. Use `/context NAME` to choose a profile or `/context default` to use the configured default. RPC clients can send these commands through `prompt`. Choices follow the current session branch and model.
- **Change the next turn** with `/model` or `/context`. In an AIR turn, tool continuations and retries use the captured AIR model and profile. A queued follow-up uses the selection in effect when Pi starts it. Selecting and queueing are local operations. AIR performs any necessary backend switch during request admission.
- **Fit the transcript** before downsizing. Pi checks a pending profile against the transcript and output reserve when it starts the next request. If they exceed the new window, use `/compact` on a larger profile. When multiple engines advertise a profile name, Pi budgets to the smallest advertised capacity for that name. If the catalog supplies no single default profile, Pi shows a warning and lets AIR choose the tier using the captured context minimum. A withdrawn selection requires a new choice.
- **Follow a request** in the Pi footer or with `/air-status`. The extension reads the ticket returned by the original inference response. While the displayed ticket is queued, the composer shows **Waiting**. Dispatch restores Pi’s usual working indicator. The footer clears when the stream ends. Pi shows the result in the transcript, and the command can read the latest ticket on this branch after completion. `/air-cancel` aborts this session’s active inference connection. If several calls overlap on one branch, run `/air-cancel` to list their IDs and use `/air-cancel ID` for the intended call. Pi’s ordinary abort also propagates to AIR.

Live Pi qualification verified 32k and 256k inference. With two requests in flight, cancelling the selected ticket left the other request running through completion.

The extension uses read-only admin discovery and ticket snapshots. Pi streams the original response through its OpenAI adapter. AIR launcher settings disable automatic transport and agent-error retries. The client sends its session ID as `X-Inference-Thread`, the chosen capacity as `X-Inference-Required-Context`, and an exact `X-Inference-Profile` when a named profile applies.

Run the catalog checks with `node --test tools/pi-air/catalog.test.mjs`. With Pi 1.3 on the path, `python3 tools/pi-air/test_prompt_budget.py` verifies a same-session extension upgrade and that a new prompt exceeding the selected window reaches the user as an error before an inference or automatic compaction request reaches the loopback fixture.

`python3 tools/pi-air/test_turn_selection.py` checks the request model and profile during a held tool call, retry, queued follow-up, and cancellation. It also checks child-session attribution, direct registry calls with the caller's thread and cancellation, threshold and retention settings for automatic compaction, and separate routing for manual and automatic summaries.

## Read current session sensitivity from another extension

An external operator can authorize a saved Pi session to read one existing AIR policy group.
Set `PI_AIR_SENSITIVITY_BINDINGS_FILE` to the absolute path of a private JSON file. The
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
An unbound session returns `unknown`.

The peer extension can query through Pi's event bus. It receives a callback with
`{sensitivity: "sensitive", revision: N}`, `{sensitivity: "insensitive", revision: N}`,
or `{sensitivity: "unknown"}`.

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
has no payload. Query on `session_start` and again on refresh using the current context.
That handles either extension load order. The peer should discard a callback if its own
view has switched sessions, or show `unknown` if no bridge replies. Each available
read fetches fresh scoped status. Queries arriving during a read wait for a new read and
receive replies in order. If the waiting list is full, a query returns `unknown`. Query
again after a policy change or when refreshing an open view. The event bus carries no group or proof
and is shared by extensions already trusted to run inside the Pi process.

The first query can return `unknown` while the session binds. It also returns `unknown`
when the protected writer denies the read, the request times out, or the writer cannot
confirm its effective policy. Old or conflicting revisions get the same result.
A local legacy writer or a protected ingress serving a fixed policy snapshot does not
provide this observation. Session changes cancel old reads and invalidate their replies.
The feature reads sensitivity and grants no permission to change policy or route inference.

Run `python3 tools/pi-air/test_sensitivity.py` with Pi 1.3 and OpenSSL on the path. It loads
two extensions through real Pi RPC and uses disposable loopback servers.
