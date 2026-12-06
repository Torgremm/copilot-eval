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
cat <<'EVENTS'
{"type":"tool.execution_start","timestamp":"2026-12-06T12:00:00Z","data":{"toolCallId":"read-1","toolName":"view","arguments":{"path":"example.txt","private":"keep out of report"}}}
{"type":"tool.execution_start","data":{"toolCallId":"shell-1","toolName":"bash","arguments":{"command":"keep out of report"}}}
{"type":"tool.execution_complete","timestamp":"2026-12-06T12:00:01Z","data":{"toolCallId":"read-1","success":true,"result":{"content":"keep out of report"}}}
{"type":"tool.execution_complete","data":{"toolCallId":"shell-1","success":false}}
{"type":"tool.execution_start","data":{"toolCallId":"read-2","toolName":"view","arguments":{"paths":["a.txt","b.txt","a.txt"]}}}
{"type":"tool.execution_complete","data":{"toolCallId":"orphan","success":true}}
{"type":"tool.execution_complete","data":{"success":true}}
{"type":"tool.execution_complete","data":{"toolCallId":"read-1","success":false}}
diagnostic on stdout
{"type":"assistant.message","data":{"content":"Checked the sample."}}
EVENTS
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
assert good["schemaVersion"] == 2
telemetry = good["telemetry"]
assert telemetry["totalRecords"] == 9 and telemetry["malformedLines"] == 1
assert telemetry["eventCounts"]["tool.execution_start"] == 3
assert telemetry["uncorrelatedToolEvents"] == telemetry["duplicateToolEvents"] == 1
calls = {call["toolCallId"]:call for call in telemetry["toolCalls"]}
assert calls["read-1"]["toolName"] == "view"
assert calls["read-1"]["paths"] == ["example.txt"]
assert calls["read-1"]["startedAt"] == "2026-12-06T12:00:00Z"
assert calls["read-1"]["sawCompletion"] and calls["read-1"]["success"] is True
assert calls["shell-1"]["success"] is False and calls["shell-1"]["paths"] == []
assert not calls["read-2"]["sawCompletion"] and calls["read-2"]["success"] is None
assert calls["read-2"]["paths"] == ["a.txt", "b.txt"]
assert not calls["orphan"]["sawStart"] and calls["orphan"]["sawCompletion"]
assert "keep out of report" not in json.dumps(good)
assert good["acceptance"] == "not_configured"
for result in (good, bad):
    trace = pathlib.Path(result["tracePath"])
    stderr = pathlib.Path(result["stderrPath"])
    assert len(trace.read_text().splitlines()) == 10
    assert stderr.read_text() == "worker diagnostic\n"
    trace.unlink()
    stderr.unlink()
    trace.parent.rmdir()
PY
