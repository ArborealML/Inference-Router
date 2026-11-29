# Native terminal adapters

These Linux overlays cover the commissioned serial Strata HIP worker, the
single-lane llama-server Vulkan recipe and the single-slot Bonsai HIP fork.
The AIR serving broker joins native release and accepted socket closure.
Physical qualification of the rebuilt bundles remains open.

## Source and build

Check the unmodified source content before applying an overlay. The staged
compiler, native object provenance, resolved libraries, Vulkan loader and ICD,
Python imports, device placement and effective environment also form part of
the approved bundle. Keep the result in an immutable image or equally
protected artifact set. Enroll the rebuilt artifacts through the existing
commissioning path.

| Overlay | Baseline source | SHA-256 |
| --- | --- | --- |
| Strata | `serve/server.py` | `cf619027e13a59d3e389532b3861fc14cd76ed59cd2849cc30bf1bf657dbf236` |
| Strata | `src/program/generate.cpp` | `ba0f0a92b152848df4bcb403bc85eec62d21aa041615706f20ba105c5582340f` |
| Vulkan | `tools/server/server-context.cpp` | `bc44c602e3638f81ce0ea2300f6f3dc1ea4599f42dc9f32bd3e555de214c6ee3` |
| Vulkan | `tools/server/server-http.cpp` | `aad15b757323f36b81235182c4a0a35d448399012ae3ef4fed9902b716fa17ea` |

All three Strata manifest files matched Strata commit
`1a937829a591cd1a5a70f7da014ad052917df1ca`. All thirteen Vulkan manifest
files matched llama.cpp commit `9309bf1bcfe8d52b0fb7ef906474db94041a5e0c`.
The measured Vulkan launch identified its build as `46c152a1`. Record the
actual checkout and resolved runtime separately when commissioning a rebuild.

From the approved backend source root, verify the matching `*.sources.sha256`
manifest with `sha256sum --check` and apply the matching patch with
`git apply --check` and `git apply`. For Strata, copy
`air_native_terminal.py` to `serve/`, rebuild the native worker and install the
matching Python handler. Use the serial configuration with one effective lane
and one visible HIP device, `--spec 2`, and no batch, slot, split or media worker.
The default suffix policy retains the MTP cap of two and expands the verifier
window to four. The commissioned guard checks both the requested and effective
window and requires the default suffix settings for that expansion. The
previously accepted `--spec 2` forms with an effective window of two retain
their startup behavior. Chained lookup stays outside the commissioned recipe.
For Vulkan, copy `air_native_terminal.hpp` to `tools/server/` and rebuild both
the wrapper and the implementation library against the matching cpp-httplib.
Use the enrolled single-lane Vulkan/CPU topology with the ordinary transfer
and compute fence path. Leave `GGML_VK_SERIALIZE_SUBMISSIONS` unset.

For Bonsai, verify `bonsai-hip.sources.sha256` against the approved
`c9c34bc9c4042c13a31598ebf43461cd0ad8f00d` HIP fork checkout before applying
`bonsai-hip.patch`. Copy
`air_native_terminal.hpp` to `tools/server/` and rebuild the wrapper,
implementation library and vendored cpp-httplib against that checkout. Enroll
the rebuilt binary and libraries with the measured HIP worker, the one-slot
8,192-token text recipe and `LLAMA_SYNC_TRIM=0` in the launch environment.
The adapter synchronizes the target and any distinct draft context on the
compute owner before resetting the slot. It retains the original task ID
across pre-slot cancellation and counts submitted work even when the prefill
batch has no output. HTTP completion stops the result reader before sealing
the broker exchange. Commissioned Bonsai refuses the fork's resumable
`X-Conversation-Id` stream mode.

Set `AIR_SERVING_TERMINAL_SOCKET` in the approved handler environment to the
existing protected terminal listener. With the variable absent, the overlays
leave ordinary HTTP behavior available. Commissioned HTTP allows roster,
state and single-lane text chat over the broker's connection-per-use
transport. Strata tags each serial command before dispatch and sends the final
proof after its tagged native release, the corresponding DONE drain and HTTP
handler completion. Vulkan tracks actual scheduled tasks through cycles of
queue and slot ownership, including cancellation during no-output prefill.

The adapter release and accepted-descriptor absence are separate facts. AIR
confirms both before durable retirement. A missing receipt, unsupported
request, unknown native effect, failed synchronization or zero-dispatch
application keeps the original use unresolved.

## Offline checks

Run the adapter controls from the AIR checkout on Linux. They use disposable
local sockets and synthetic native leg transitions. The tests exercise the
wire fields and ownership reducer without requiring an inference engine.

```sh
python3 -B tools/serving-terminal/test_air_native_terminal.py
python3 -B tools/serving-terminal/test_strata_serial_window.py /path/to/pinned/strata-source
python3 -B tools/serving-terminal/test_bonsai_hip_overlay.py /path/to/pinned/bonsai-source
g++ -std=c++17 -Wall -Wextra -Werror -pthread tools/serving-terminal/test_air_native_terminal.cpp -o /tmp/air-native-terminal-test
/tmp/air-native-terminal-test
```

The Bonsai control verifies the source manifest, applies the full patch to a
temporary copy and compiles the patched queue and response reader with
peripheral task and logging stubs. It checks cancellation with an original
in the ready queue, in the deferred queue and popped by the yielded worker.

The Strata window control applies the overlay to a temporary copy of the
manifest-verified native source and compiles the option parsing, normalization
and startup predicate with a CPU device-count stub. Backend GPU qualification
uses the separate disposable trials below.

## Stock broker controls

Build the Release tests and stage the stock artifacts listed in
[`stock-process-proof.sh`](../ci/stock-process-proof.sh). Use a fresh staging
directory for each run. The focused launcher needs a disposable Linux x64
network namespace and the same kernel and account prerequisites as the stock
process proof.

```sh
sudo -n unshare --net -- bash -euc '
  ip link set lo up
  export DOTNET_HOST_PATH="$1"
  exec tools/serving-terminal/qualify-controlled.sh "$2" "$3"
' bash "$(command -v dotnet)" \
  tests/Arboreal.InferenceRouter.Tests/bin/Release/net11.0/Arboreal.InferenceRouter.Tests.dll \
  /path/to/staged-stock-artifacts
```

The controlled cases use the shipped terminal receiver, anchored broker,
manager, router and actual TCP descriptors. A disposable CPU worker holds one
prerequisite at a time. The original successor remains queued while either
prerequisite is outstanding, including after cancellation. A separate manager
can complete on its own resident before the release. Each case records the
original and successor receipts and checks delivery, durable retirement and
one send of the original successor. The launcher retains the inputs, case
receipts and TRX under the staging directory.

## Disposable native backend trials

Use one isolated Linux x64 loopback namespace per trial. Provision a private
short Unix path for the terminal listener and a fresh directory writable by
the disposable backend UID. Start the exact candidate with
`AIR_SERVING_TERMINAL_SOCKET` pointing to that path. Supply its real handler
and worker PIDs to the witness command. The operator controls the disposable
backend lifetime. Use the same PID for both Vulkan roles when the renderer
and HTTP handler share one process.

Run `baseline-buffered`, `baseline` and `retirement-held` against the
uninstrumented rebuilt bundle. The retirement trial pauses the test anchor
after the exact native proof and descriptor absence and before the successor
can proceed. For the other controls, apply the helper to a **separate
disposable copy** of the patched source and rebuild the affected components.

```sh
tools/serving-terminal/prepare-physical-overlay.py hip /path/to/disposable/hip-source
tools/serving-terminal/prepare-physical-overlay.py vulkan /path/to/disposable/vulkan-source
```

Give the separately built handler and worker
`AIR_TERMINAL_QUALIFICATION_DIR` pointing to the control directory. Strata
needs the rebuilt worker and the instrumented `serve/` directory. Vulkan
needs the rebuilt server implementation. In the isolated namespace, with
the backend ready and before issuing other HTTP traffic, run the following
with the effective model ID, profile, context, port and PIDs for that trial.

```sh
tools/serving-terminal/physical-witness.py native-held "$handler_pid" "$worker_pid" \
  "$port" "$model" "$profile" "$context" "$control" "$terminal" "$witness" \
  --operation-timeout-ms "$operation_timeout_ms"
tools/serving-terminal/qualify-physical.sh "$test_assembly" "$witness" "$receipt_directory"
```

The optional timeout defaults to 120,000 ms. It applies separately to each
application, including generation and retirement. Set it to the host's
qualified operation duration. Readiness and observation of an already
reached control gate have separate short deadlines.

The real broker first joins roster and state GETs to separate accepted
sockets. The trial requires the expected model in the roster and matches
`/props` `default_generation_settings.n_ctx` and `total_slots` to the
specified context and one slot. The operator supplies the profile label,
and the source, executable and driver receipts bind the installed runtime
separately. The test then keeps the same original successor invocation and
bytes across a refused reservation and later send. In `native-held`, the disposable
build stops an attributable submitted leg at the checked release path after
the caller sees output. In `cancel`, the caller disconnects after output and
the test observes the exact accepted descriptor disappear before allowing
native completion. In `fd-held`, the handler retains a duplicate of the exact
accepted descriptor after the valid native completion frame reaches the AIR
receiver. Each held trial requires pending broker occupancy before release
and proven device release plus descriptor absence before retirement. It then
sends the original successor once and checks the broker's refusal to reuse
either invocation identity. The runner counts its own HTTP sends. Native
invocation counts require a backend-side observation. Keep the per-use stage
files and the TRX.

The Vulkan `prefill-cancel` mode pauses in a successfully submitted batch
with no output while the queue is yielded. It disconnects the original
caller before allowing the batch to advance through cancellation and checked
release. `bad-worker` and `lost-proof` send a changed worker start time or
drop the completion frame after the native check. Both leave the original
use held after the descriptor goes away, with zero successor sends. These
are terminal transport faults. A driver error requires separate evidence.

These tests use the production terminal receiver, socket evidence and broker
file store with a local test-issued exclusion and anchor. The held cases
prove the release path was paused on an actually submitted backend leg.
Kernel activity at the pause, checked HIP deferred-producer activity and
Vulkan draft or transfer-only activity need specific observations. The stock
broker controls cover the real writer and manager queue. A final installed
run must also verify the actual external role and runtime closure and observe
progress on a physically independent accelerator domain. The two measured
recipes share one device, so exercise them in separate runs.
