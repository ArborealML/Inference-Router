#!/usr/bin/env python3
"""Instrument an already patched, disposable backend tree for the physical test."""

import argparse
from pathlib import Path


HIP_NATIVE = [
    ('                if (!air_completed || cudaSetDevice(primary_device) != cudaSuccess || !ver.wait_commit(err)) return 1;',
     '''                if (!air_completed) return 1;
                std::string fixture_leg;
                {
                    std::lock_guard<std::mutex> lk(in_mu);
                    fixture_leg = in_shared->air_leg;
                }
                const auto fixture_separator = fixture_leg.find(':');
                if (fixture_separator != 32) return 1;
                const auto fixture_grant = fixture_leg.substr(0, fixture_separator);
                air_qualification::hold(fixture_grant, "native-held", fixture_leg);
                if (cudaSetDevice(primary_device) != cudaSuccess || !ver.wait_commit(err)) return 1;'''),
    ('                if (use_mtp && mtp.chain_live()) return 1;',
     '''                if (use_mtp && mtp.chain_live()) return 1;
                air_qualification::record(fixture_grant, "native-checked", fixture_leg);'''),
]

HIP_HANDLER = [
    ('import threading\n', 'import threading\nimport time\nfrom pathlib import Path\n'),
    ('class Use:', '''def _qualification_path(grant, stage):
    return Path(os.environ["AIR_TERMINAL_QUALIFICATION_DIR"]) / (grant.hex() + "." + stage)


def _qualification_duplicate(fd, kind):
    return os.dup(fd) if kind == 4 and _qualification_armed("fd-held") else None


def _qualification_armed(stage):
    return (Path(os.environ["AIR_TERMINAL_QUALIFICATION_DIR"]) / (stage + ".arm")).is_file()


def _qualification_hold(grant, fd):
    path = _qualification_path(grant, "fd-held")
    pending = path.with_suffix(".fd-held.pending")
    pending.write_text(str(os.fstat(fd).st_ino) + "\\n")
    pending.replace(path)
    release = path.with_suffix(".fd-held.release")
    deadline = time.monotonic() + 40
    while not release.is_file():
        if time.monotonic() >= deadline:
            raise OSError("qualification descriptor gate expired")
        time.sleep(0.02)


def _qualification_record(grant, stage, value):
    path = _qualification_path(grant, stage)
    pending = path.with_suffix("." + stage + ".pending")
    pending.write_text(str(value) + "\\n")
    pending.replace(path)


class Use:'''),
    ('            return cls(peer, grant, kind)', '            return cls(peer, grant, kind, _qualification_duplicate(fd, kind))'),
    ('    def __init__(self, peer, grant, kind):',
     '''    def __init__(self, peer, grant, kind, fixture_fd=None):
        self._fixture_fd = fixture_fd'''),
    ('    def register(self, worker):',
     '''    def __del__(self):
        self._close_fixture_descriptor()

    def _close_fixture_descriptor(self):
        fd, self._fixture_fd = getattr(self, "_fixture_fd", None), None
        if fd is not None:
            os.close(fd)

    def register(self, worker):'''),
    ('                    peer.sendall(self._grant + struct.pack(">iQI", *evidence))',
     '''                    if self._kind == 4 and _qualification_armed("lost-proof"):
                        _qualification_record(self._grant, "lost-proof", evidence[1])
                        return
                    bad_worker = self._kind == 4 and _qualification_armed("bad-worker")
                    if bad_worker:
                        evidence = (evidence[0], evidence[1] + 1, evidence[2])
                    peer.sendall(self._grant + struct.pack(">iQI", *evidence))
                    if bad_worker:
                        _qualification_record(self._grant, "bad-worker", evidence[1])
                    if self._fixture_fd is not None:
                        _qualification_hold(self._grant, self._fixture_fd)'''),
    ('                # The existing broker retains the unresolved use.\n                pass',
     '''                # The existing broker retains the unresolved use.
                pass
            finally:
                self._close_fixture_descriptor()'''),
]

VULKAN_CONTEXT = [
    ('                    llama_synchronize(ctx_tgt);\n                    if (ctx_dft) llama_synchronize(ctx_dft);',
     '''                    const bool fixture_submitted = native_use->qualification_submitted(native_id);
                    if (fixture_submitted) air_qualification::hold(native_use->qualification_grant(), "native-held", std::to_string(native_id));
                    llama_synchronize(ctx_tgt);
                    if (ctx_dft) llama_synchronize(ctx_dft);
                    if (fixture_submitted) air_qualification::record(native_use->qualification_grant(), "native-checked", std::to_string(native_id));'''),
    ('            ret = llama_process(ctx_tgt, LLAMA_PROCESS_TYPE_DECODE, batch.view.get());\n            if (ret == 0 && has_output) {',
     '''            ret = llama_process(ctx_tgt, LLAMA_PROCESS_TYPE_DECODE, batch.view.get());
            if (ret == 0 && !has_output && report_native_use && air_qualification::armed("prefill-held")) {
                const auto & slot = slots[batch.tokens[off].id_slot];
                if (slot.task && slot.task->native_use && slot.task->native_use->qualification_submitted(slot.task->id)) {
                    air_qualification::hold(slot.task->native_use->qualification_grant(), "prefill-held", std::to_string(slot.task->id));
                }
            }
            if (ret == 0 && has_output) {'''),
]

VULKAN_ADAPTER = [
    ('    bool cancelled_ = false;', '''    bool cancelled_ = false;
    int fixture_fd_ = -1;'''),
    ('            transfer(peer_, proof.data(), proof.size(), true);', '''            if (kind_ == 4 && air_qualification::armed("lost-proof")) {
                air_qualification::record(qualification_grant(), "lost-proof", std::to_string(start_));
                close_peer();
                return;
            }
            const bool bad_worker = kind_ == 4 && air_qualification::armed("bad-worker");
            if (bad_worker) put_be(proof.data() + 20, start_ + 1, 8);
            const bool sent = transfer(peer_, proof.data(), proof.size(), true);
            if (sent && bad_worker) air_qualification::record(qualification_grant(), "bad-worker", std::to_string(start_ + 1));
            if (sent && fixture_fd_ >= 0) {
                struct stat fd_identity{};
                if (::fstat(fixture_fd_, &fd_identity) != 0) throw std::runtime_error("qualification descriptor missing");
                air_qualification::hold(qualification_grant(), "fd-held", std::to_string(fd_identity.st_ino));
                ::close(fixture_fd_);
                fixture_fd_ = -1;
            }'''),
    ('    ~use() { close_peer(); }', '''    ~use() {
        close_peer();
#ifdef __linux__
        if (fixture_fd_ >= 0) ::close(fixture_fd_);
#endif
    }

    std::string qualification_grant() const {
        std::string key;
        constexpr char hex[] = "0123456789abcdef";
        for (auto byte : grant_) {
            key += hex[byte >> 4];
            key += hex[byte & 15];
        }
        return key;
    }

    bool qualification_submitted(int id) {
        const std::lock_guard<std::mutex> lock(gate_);
        const auto leg = legs_.find(id);
        return leg != legs_.end() && leg->second == phase::submitted;
    }'''),
    ('        return result;\n#else', '''        if (kind == 4 && air_qualification::armed("fd-held")) {
            result->fixture_fd_ = ::dup(accepted);
            if (result->fixture_fd_ < 0) return {};
        }
        return result;
#else'''),
    ('        cancelled_ = true;\n        for (auto & leg : legs_) {', '''        cancelled_ = true;
        for (auto & leg : legs_) {
            if (leg.second == phase::submitted && air_qualification::armed("prefill-held")) {
                air_qualification::record(qualification_grant(), "prefill-cancelled", std::to_string(leg.first));
            }'''),
]


def rewrite(source, replacements, include=False):
    result = source.read_text()
    for old, new in replacements:
        if result.count(old) != 1:
            raise ValueError(f"Unexpected input for {source.name}: {old.strip()}")
        result = result.replace(old, new)
    if include:
        include_text = '#include "air_qualification_gate.hpp"\n'
        if include_text in result:
            raise ValueError(f"Qualification header already present in {source.name}")
        result = include_text + result
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("engine", choices=("hip", "vulkan"))
    parser.add_argument("disposable_source_tree", type=Path)
    args = parser.parse_args()
    source = args.disposable_source_tree.resolve(strict=True)
    if args.engine == "hip":
        native = source / "src/program/generate.cpp"
        paths = [(native, HIP_NATIVE, True), (source / "serve/air_native_terminal.py", HIP_HANDLER, False)]
    else:
        native = source / "tools/server/server-context.cpp"
        paths = [(native, VULKAN_CONTEXT, False), (native.with_name("air_native_terminal.hpp"), VULKAN_ADAPTER, True)]
    header = native.with_name("air_qualification_gate.hpp")
    if header.exists():
        parser.error("use a fresh disposable source tree")
    rewritten = [(file, rewrite(file, replacements, include)) for file, replacements, include in paths]
    header.write_bytes(Path(__file__).with_name("qualification_gate.hpp").read_bytes())
    for file, result in rewritten:
        file.write_text(result)


if __name__ == "__main__":
    main()
