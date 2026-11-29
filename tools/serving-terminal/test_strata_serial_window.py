#!/usr/bin/env python3
"""Run the pinned Strata option parser, normalizer and terminal guard on a CPU."""

import argparse
import hashlib
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile


HERE = Path(__file__).resolve().parent
NATIVE = "src/program/generate.cpp"


def excerpt(source, start, end):
    return source.split(start, 1)[1].split(end, 1)[0]


def harness(source):
    defaults = []
    for name in ("spec", "batch", "suffix_draft", "mtp_max_t", "lookup_chain", "lookup_chain_min"):
        declarations = re.findall(rf"^    int {name} = \d+;", source, re.MULTILINE)
        # The alternative non-HIP spec default occurs first in the pinned source.
        defaults.append(declarations[-1])
    options = ("spec", "batch", "suffix-draft", "mtp-max-t", "lookup-chain", "lookup-chain-min")
    clauses = [re.search(rf'^        else if \(a == "--{name}"\).*$', source, re.MULTILINE).group() for name in options]
    clauses[0] = clauses[0].replace("else if", "if", 1)
    declarations = excerpt(source, "    bool have_logits_stride = false;\n", "    for (int i = 1; i < argc; ++i)")
    normalization = excerpt(source, "    strata::core::qsa_set_kv_resident(o.kv_resident);\n", "    // dflash2-kern:")
    guard = "        const char * air_flag =" + excerpt(source, "        const char * air_flag =", "        struct StdinShared")
    return '''
#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string>
#include <vector>

int main(int argc, char ** argv) {
    struct Options {
        bool vision = false;
        int peer_device = -1;
        std::vector<int64_t> expert_cache_remote;
''' + "\n".join(defaults) + '''
    } o;
''' + declarations + '''
    for (int i = 1; i < argc; ++i) {
        const std::string a = argv[i];
        auto next = [&](const char *) { return argv[++i]; };
''' + "\n".join(clauses) + '''
    }
''' + normalization + '''
    const bool multi_gpu = false;
    const std::vector<int> stages;
    const auto * prefill_helper_src = static_cast<const char *>(nullptr);
    const int primary_device = 0;
    constexpr int cudaSuccess = 0;
    const auto cudaGetDeviceCount = [](int * count) {
        *count = std::getenv("TEST_TWO_DEVICES") ? 2 : 1;
        return cudaSuccess;
    };
    std::printf("%d/%d\\n", o.spec, o.mtp_max_t);
''' + guard + '''
}
'''


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("strata_source_tree", type=Path)
    args = parser.parse_args()
    source = args.strata_source_tree / NATIVE
    digest = next(line.split()[0] for line in (HERE / "strata-serial-hip.sources.sha256").read_text().splitlines()
                  if line.endswith("  " + NATIVE))
    assert hashlib.sha256(source.read_bytes()).hexdigest() == digest, "Strata input does not match the pinned source"

    with tempfile.TemporaryDirectory(prefix="air-strata-serial-window-") as scratch:
        root = Path(scratch)
        native = root / NATIVE
        native.parent.mkdir(parents=True)
        shutil.copyfile(source, native)
        subprocess.run(["git", "apply", f"--include={NATIVE}", HERE / "strata-serial-hip.patch"], cwd=root, check=True)
        test_source = root / "test.cpp"
        test_source.write_text(harness(native.read_text()))
        binary = root / "test"
        subprocess.run([os.environ.get("CXX", "c++"), "-std=c++17", "-Wall", "-Wextra", "-Werror",
                        "-DSTRATA_USE_HIP", test_source, "-o", binary], check=True)
        commissioned = {**os.environ, "AIR_NATIVE_SERIAL_TERMINAL": "1"}
        commissioned.pop("TEST_TWO_DEVICES", None)
        cases = (
            ("measured defaults", "--spec 2", "4/2", 0, commissioned),
            ("previously accepted MTP only", "--spec 2 --suffix-draft 0", "2/0", 0, commissioned),
            ("previously accepted explicit MTP cap", "--spec 2 --mtp-max-t 2", "2/2", 0, commissioned),
            ("raw four", "--spec 4", "6/4", 1, commissioned),
            ("raw four aliases the measured tuple", "--spec 4 --mtp-max-t 2", "4/2", 1, commissioned),
            ("explicit suffix default", "--spec 2 --suffix-draft 3", "4/2", 1, commissioned),
            ("explicit MTP cap default", "--spec 2 --mtp-max-t 0", "4/2", 1, commissioned),
            ("lookup chain override", "--spec 2 --lookup-chain 1", "5/2", 1, commissioned),
            ("lookup chain alias", "--spec 2 --suffix-draft 0 --lookup-chain 2", "4/2", 1, commissioned),
            ("explicit lookup minimum default", "--spec 2 --lookup-chain-min 3", "4/2", 1, commissioned),
            ("two devices", "--spec 2", "4/2", 1, {**commissioned, "TEST_TWO_DEVICES": "1"}),
            ("ordinary four", "--spec 4", "6/4", 0, {**commissioned, "AIR_NATIVE_SERIAL_TERMINAL": "0"}),
        )
        for name, arguments, normalized, code, env in cases:
            result = subprocess.run([binary, *arguments.split()], capture_output=True, text=True, env=env)
            assert (result.stdout.strip(), result.returncode) == (normalized, code), (
                name, normalized, code, result.stdout, result.returncode, result.stderr)
        print(f"{len(cases)} pinned Strata serial window controls passed")


if __name__ == "__main__":
    main()
