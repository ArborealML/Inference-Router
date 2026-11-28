# Native terminal adapters

These Linux overlays cover the commissioned serial Strata HIP worker and the
single-lane llama-server Vulkan recipe. The existing AIR serving broker joins
device release and accepted socket closure. Physical qualification of the
rebuilt bundles remains open.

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

From the approved backend source root, verify the matching `*.sources.sha256`
manifest with `sha256sum --check` and apply the matching patch with
`git apply --check` and `git apply`. For Strata, copy
`air_native_terminal.py` to `serve/`, rebuild the native worker and install the
matching Python handler. Use the serial configuration with one effective lane
and one visible HIP device, `--spec 2`, and no batch, slot, split or media worker.
For Vulkan, copy `air_native_terminal.hpp` to `tools/server/` and rebuild both
the wrapper and the implementation library against the matching cpp-httplib.
Use the enrolled single-lane Vulkan/CPU topology with the ordinary transfer
and compute fence path. Leave `GGML_VK_SERIALIZE_SUBMISSIONS` unset.

Set `AIR_SERVING_TERMINAL_SOCKET` in the approved handler environment to the
existing protected terminal listener. With the variable absent, both overlays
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
g++ -std=c++17 -Wall -Wextra -Werror -pthread tools/serving-terminal/test_air_native_terminal.cpp -o /tmp/air-native-terminal-test
/tmp/air-native-terminal-test
```

Device qualification must separately hold actual request-attributable work
after visible output or a client disconnect, confirm no retirement while the
native barrier or accepted descriptor is outstanding, and prove the original
successor resumes only after the confirmed retirement.
