#!/usr/bin/env bash
set -eu
cd "$(dirname "$0")/.."
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
cat > "$scratch/copilot" <<'FAKE'
#!/usr/bin/env bash
set -eu
[[ $# == 4 && $1 == -p && $2 == 'Inspect the sample.'* && $3 == --output-format && $4 == json ]]
[[ ${COPILOT_EVAL_WORKER:-} == 1 ]]
printf '%s\n' '{"type":"tool.execution_start","data":{"toolName":"view","path":"example.txt"}}' 'diagnostic on stdout' '{"type":"assistant.message","data":{"content":"Checked the sample."}}'
printf 'worker diagnostic\n' >&2
exit "${FAKE_EXIT:-0}"
FAKE
chmod +x "$scratch/copilot"
dotnet build --nologo >&2
run() { printf 'Inspect the sample.\n' | PATH="$scratch:$PATH" dotnet bin/Debug/net11.0/eval.dll start "$PWD"; }
run > "$scratch/pass.json"
if FAKE_EXIT=7 run > "$scratch/fail.json"; then
  echo 'Expected a failing worker to yield a nonzero exit status' >&2
  exit 1
fi
python3 - "$scratch/pass.json" "$scratch/fail.json" <<'PY'
import json, pathlib, sys
good, bad = (json.loads(pathlib.Path(p).read_text()) for p in sys.argv[1:])
assert good["workerExitCode"] == 0 and bad["workerExitCode"] == 7
assert good["workerAnswer"] == "Checked the sample."
assert good["totalRecords"] == 2 and good["malformedLines"] == 1
assert good["eventCounts"]["tool.execution_start"] == 1
assert good["acceptance"] == "not_configured"
for result in (good, bad):
    trace = pathlib.Path(result["tracePath"])
    stderr = pathlib.Path(result["stderrPath"])
    assert len(trace.read_text().splitlines()) == 3
    assert stderr.read_text() == "worker diagnostic\n"
    trace.unlink()
    stderr.unlink()
    trace.parent.rmdir()
PY
