#!/usr/bin/env python3
"""Exercise the exact patched Bonsai queue with disposable Unix broker sockets."""

import argparse
from pathlib import Path
import shutil
import subprocess
import tempfile


TASK_STUB = r"""#pragma once
#include <functional>
#include <memory>
#include <unordered_set>
#include <vector>

namespace air_terminal { class use; }
enum server_task_type { SERVER_TASK_TYPE_COMPLETION, SERVER_TASK_TYPE_CANCEL, SERVER_TASK_TYPE_METRICS };
struct task_result_state {};
struct server_task {
    server_task_type type;
    int id = -1;
    int id_target = -1;
    int id_slot = -1;
    int index = -1;
    std::vector<server_task> child_tasks;
    std::shared_ptr<air_terminal::use> native_use;

    explicit server_task(server_task_type type) : type(type) {}
    bool is_parent() const { return !child_tasks.empty(); }
    task_result_state create_state() const { return {}; }

    static std::unordered_set<int> get_list_id(const std::vector<server_task> & tasks) {
        std::unordered_set<int> ids;
        for (const auto & task : tasks) ids.insert(task.id);
        return ids;
    }
};
struct server_task_result {
    int id = -1;
    int index = -1;
    server_task_result * clone() const { return new server_task_result(*this); }
    bool is_error() const { return false; }
    bool is_stop() const { return true; }
    void update(task_result_state &) {}
};
using server_task_result_ptr = std::unique_ptr<server_task_result>;
"""

LOG_STUB = r"""#pragma once
#include <cassert>
#include <chrono>
#include <cstdint>

template <typename... Args> void ignore_log(Args && ...) {}
#define GGML_ASSERT(v) assert(v)
#define LOG_INF(...) ignore_log(__VA_ARGS__)
#define LOG_WRN(...) ignore_log(__VA_ARGS__)
#define LOG_ERR(...) ignore_log(__VA_ARGS__)
#define LOG_DBG(...) ignore_log(__VA_ARGS__)
#define SRV_DBG(...) ignore_log(__VA_ARGS__)
#define SRV_WRN(...) ignore_log(__VA_ARGS__)
inline int64_t ggml_time_ms() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
        std::chrono::steady_clock::now().time_since_epoch()).count();
}
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="unmodified pinned Bonsai source or manifest extract")
    parser.add_argument("--cxx", default="g++", help="C++17 compiler")
    args = parser.parse_args()
    adapters = Path(__file__).resolve().parent
    manifest = adapters / "bonsai-hip.sources.sha256"
    patch = adapters / "bonsai-hip.patch"

    def run(command, cwd, timeout=120):
        subprocess.run(command, cwd=cwd, check=True, timeout=timeout)

    source = args.source.resolve()
    run(["sha256sum", "--check", str(manifest)], source)
    with tempfile.TemporaryDirectory(prefix="air-bonsai-hip-") as temporary:
        scratch = Path(temporary)
        patched = scratch / "patched"
        for entry in manifest.read_text().splitlines():
            relative = Path(entry.split(maxsplit=1)[1])
            destination = patched / relative
            destination.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source / relative, destination)
        run(["git", "apply", "--check", str(patch)], patched)
        run(["git", "apply", str(patch)], patched)

        # Keep the production queue and reader verbatim. The peripheral types avoid
        # linking the model, CUDA/ROCm, or the full server in these scheduling cuts.
        for filename in ("server-queue.h", "server-queue.cpp"):
            shutil.copyfile(patched / "tools" / "server" / filename, scratch / filename)
        (scratch / "server-task.h").write_text(TASK_STUB)
        (scratch / "log.h").write_text(LOG_STUB)
        run([args.cxx, "-std=c++17", "-Wall", "-Wextra", "-Werror", "-pthread",
             "-I", str(scratch), "-I", str(adapters),
             str(adapters / "test_bonsai_hip_queue.cpp"), "server-queue.cpp", "-o", "queue-test"], scratch)
        run(["./queue-test"], scratch, timeout=15)


if __name__ == "__main__":
    main()
