#!/usr/bin/env bash
set -euo pipefail

if [[ "$#" != 3 ]]; then
  echo 'usage: qualify-physical.sh TEST_ASSEMBLY BACKEND_WITNESS EMPTY_RECEIPT_DIRECTORY' >&2
  exit 2
fi
if [[ "$EUID" != 0 || "$(ip -o link show | cut -d: -f2 | xargs)" != lo ]]; then
  echo 'Use an isolated root network namespace with only loopback.' >&2
  exit 2
fi

assembly="$(realpath "$1")"
witness="$(realpath "$2")"
receipt="$(realpath "$3")"
[[ -f "$assembly" && -f "$witness" && -d "$receipt" && -z "$(ls -A "$receipt")" ]]
dotnet_path="${DOTNET_HOST_PATH:-$(command -v dotnet)}"
export AIR_PHYSICAL_TERMINAL_BOOTSTRAP="$witness"
sha256sum "$assembly" "$witness" | tee "$receipt/inputs.sha256"
cp -- "$witness" "$receipt/backend.json"
"$dotnet_path" test "$assembly" --filter 'FullyQualifiedName~PhysicalBrokerAcceptsMeasuredNativeTerminal' \
  --logger 'trx;LogFileName=terminal-physical.trx' --results-directory "$receipt"
python3 - "$receipt/terminal-physical.trx" <<'PY'
import sys
from xml.etree import ElementTree

results = ElementTree.parse(sys.argv[1]).findall(".//{*}UnitTestResult")
assert len(results) == 1 and results[0].attrib["outcome"] == "Passed", "expected one executed passing trial"
for output in results[0].findall(".//{*}StdOut"):
    print(output.text)
PY
