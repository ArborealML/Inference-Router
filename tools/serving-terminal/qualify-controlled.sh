#!/usr/bin/env bash
set -euo pipefail

if [[ "$#" != 2 ]]; then
  echo 'usage: qualify-controlled.sh TEST_ASSEMBLY STAGED_STOCK_ARTIFACTS' >&2
  exit 2
fi
if [[ "$EUID" != 0 || "$(ip -o link show | cut -d: -f2 | xargs)" != lo ]]; then
  echo 'Use an isolated root network namespace with only loopback.' >&2
  exit 2
fi

assembly="$(realpath "$1")"
stock="$(realpath "$2")"
[[ -f "$assembly" && -d "$stock" ]]
for cut in fd-first native-first cancel; do
  if [[ -e "$stock/terminal-$cut.proof" ]]; then
    echo 'Use a fresh copy of the staged stock artifacts for each run.' >&2
    exit 2
  fi
done
dotnet_path="${DOTNET_HOST_PATH:-$(command -v dotnet)}"
export DOTNET_HOST_PATH="$dotnet_path"
export AIR_REQUIRE_STOCK_PROCESS_PROOF=1 AIR_STOCK_PROCESS_BINARIES="$stock"
receipt="$(mktemp -d "$stock/terminal-controlled-XXXXXX")"
sha256sum "$assembly" "$stock/"{air,air-operation-head,air-successor-observer,sockets.py} | tee "$receipt/inputs.sha256"
"$dotnet_path" test "$assembly" --filter 'FullyQualifiedName~StockProcessSeparatesTerminalPrerequisitesForTheOriginalSuccessor' \
  --logger 'trx;LogFileName=terminal-controlled.trx' --results-directory "$receipt"
python3 - "$stock" "$receipt" <<'PY'
from pathlib import Path
import shutil
import sys
from xml.etree import ElementTree

stock, receipt = map(Path, sys.argv[1:])
results = ElementTree.parse(receipt / "terminal-controlled.trx").findall(".//{*}UnitTestResult")
assert len(results) == 3 and all(result.attrib["outcome"] == "Passed" for result in results)
for cut in ("fd-first", "native-first", "cancel"):
    proof = stock / ("terminal-" + cut + ".proof")
    text = proof.read_text()
    assert "mode=controlled cut=" + cut + " " in text
    shutil.copyfile(proof, receipt / proof.name)
    print(text, end="")
print(receipt)
PY
