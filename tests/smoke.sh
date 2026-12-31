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
python3 - <<'PY'
import json, pathlib, subprocess
files = list(pathlib.Path('.github/hooks').glob('copilot-eval-tool-observation-*.json'))
assert len(files) == 1
hooks = json.loads(files[0].read_text())['hooks']
for event, payload in [
    ('sessionStart', {'sessionId':'ignored'}),
    ('preToolUse', {'toolName':'view','toolInput':{'path':'do-not-save','secret':'HOOK_SECRET'}}),
    ('postToolUse', {'toolName':'view','toolResult':{'textResultForLlm':'HOOK_SECRET'}}),
    ('postToolUseFailure', {'toolName':'bash','error':'HOOK_SECRET'}),
    ('sessionEnd', {'sessionId':'ignored'}),
]:
    hook = hooks[event][0]
    result = subprocess.run([hook['exec'], *hook['args']], input=json.dumps(payload), text=True, capture_output=True)
    assert result.returncode == 0 and result.stdout == ''
for payload in ['{malformed HOOK_SECRET}', ' ' * (1024 * 1024 + 1)]:
    hook = hooks['preToolUse'][0]
    result = subprocess.run([hook['exec'], *hook['args']], input=payload, text=True, capture_output=True)
    assert result.returncode == 0 and result.stdout == ''
PY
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
repo=$PWD
mkdir "$scratch/copilot-workspace"
run() { (cd "$scratch/copilot-workspace"; printf 'Inspect the sample.\n' | PATH="$scratch:$PATH" dotnet "$repo/bin/Debug/net11.0/eval.dll" start "$PWD"); }
run > "$scratch/pass.json"
if FAKE_EXIT=7 run > "$scratch/fail.json"; then
  echo 'Expected a failing worker to yield a nonzero exit status' >&2
  exit 1
fi
python3 - "$scratch/pass.json" "$scratch/fail.json" <<'PY'
import json, pathlib, shutil, sys
good, bad = (json.loads(pathlib.Path(p).read_text()) for p in sys.argv[1:])
assert good["workerExitCode"] == 0 and bad["workerExitCode"] == 7
assert good["workerAnswer"] == "Checked the sample."
assert good["schemaVersion"] == 3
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
hooks = good["toolHooks"]
assert hooks["lifecycleStatus"] == "observed" and hooks["coverageStatus"] == "partial"
assert hooks["sessionStarts"] == hooks["sessionEnds"] == 1
assert hooks["preToolUseEvents"] == hooks["postToolUseEvents"] == 1
assert hooks["postToolUseFailureEvents"] == 1 and hooks["uncorrelatedToolEvents"] == 3
assert hooks["malformedEvents"] == 2
assert hooks["correlatedCalls"] == []
assert "HOOK_SECRET" not in json.dumps(hooks)
assert good["acceptance"] == "not_configured"
for result in (good, bad):
    trace = pathlib.Path(result["tracePath"])
    stderr = pathlib.Path(result["stderrPath"])
    assert len(trace.read_text().splitlines()) == 10
    assert stderr.read_text() == "worker diagnostic\n"
    trace.unlink()
    stderr.unlink()
    shutil.rmtree(trace.parent)
PY

cat > "$scratch/codex" <<'FAKE'
#!/usr/bin/env bash
set -eu
python3 - "$@" <<'PY'
import json, subprocess, sys, tomllib
args = sys.argv[1:]
configs = []
while len(args) >= 2 and args[0] == '-c':
    configs.append(args[1]); args = args[2:]
assert configs[0] == 'features.hooks=true'
assert len(configs) == 5
assert args[:8] == ['-a','never','exec','--json','--sandbox','workspace-write','--skip-git-repo-check','--']
assert len(args) == 9 and args[8].startswith('--Inspect the sample "$not-expanded" ;')
for config in configs[1:]:
    parsed = tomllib.loads(config)
    event = next(k for k in ('SessionStart','SessionEnd','PreToolUse','PostToolUse') if k in parsed['hooks'])
    handler = parsed['hooks'][event][0]['hooks'][0]
    command = handler['command']
    payload = {'hook_event_name':event,'tool_name':'Bash','tool_use_id':'codex-hook-call',
               'tool_input':{'command':'HOOK_SECRET'},'tool_output':'HOOK_SECRET'}
    proc = subprocess.run(['bash','-lc',command],input=json.dumps(payload),text=True,capture_output=True)
    assert proc.returncode == 0 and proc.stdout == ''
PY
[[ $PWD == "$EXPECTED_WORKSPACE" && ${COPILOT_EVAL_WORKER:-} == 1 ]]
cat <<'EVENTS'
{"type":"thread.started","thread_id":"t"}
{"type":"turn.started"}
{"type":"item.started","item":{"type":"command_execution","id":"exec-1","command":"keep out of report","status":"in_progress","exit_code":null}}
{"type":"item.completed","item":{"type":"command_execution","id":"exec-1","command":"keep out of report","aggregated_output":"keep out of report","status":"completed","exit_code":0}}
{"type":"item.started","item":{"type":"command_execution","id":"partial","status":"in_progress"}}
{"type":"item.completed","item":{"type":"file_change","id":"change","changes":[{"path":"example.txt","kind":"update"}],"status":"completed"}}
{"type":"item.completed","item":{"type":"command_execution","id":"failed","status":"failed","exit_code":7}}
{"type":"item.completed","item":{"type":"mcp_tool_call","id":"mcp","tool":"lookup","arguments":{"path":"keep out of report"},"status":"completed"}}
{"type":"item.completed","item":{"type":"web_search","id":"search","query":"keep out of report"}}
{"type":"item.completed","item":{"type":"future_event","id":"ignore"}}
{"type":"item.completed","item":{"type":"command_execution","status":"completed"}}
{"type":"item.completed","item":{"type":"command_execution","id":"exec-1","status":"failed","exit_code":55}}
not a JSON line
{"type":"item.completed","item":{"type":"agent_message","id":"answer","text":"Codex checked the sample."}}
EVENTS
if [[ ${FAKE_TURN_FAILED:-0} == 1 ]]; then
    printf '%s\n' '{"type":"turn.failed","error":{"message":"keep out of report"}}'
else
    printf '%s\n' '{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":3}}'
fi
printf 'codex diagnostic\n' >&2
exit "${FAKE_EXIT:-0}"
FAKE
chmod +x "$scratch/codex"
mkdir "$scratch/workspace with spaces"
run_codex() {
  printf '%s\n' '--Inspect the sample "$not-expanded" ;' |
    EXPECTED_WORKSPACE="$scratch/workspace with spaces" PATH="$scratch:$PATH" \
    dotnet bin/Debug/net11.0/eval.dll start --backend codex "$scratch/workspace with spaces"
}
run_codex > "$scratch/codex-pass.json"
if FAKE_TURN_FAILED=1 run_codex > "$scratch/codex-turn-fail.json"; then
  echo 'Expected a failed Codex turn to fail even if the process exits cleanly' >&2
  exit 1
fi
if FAKE_EXIT=7 run_codex > "$scratch/codex-exit-fail.json"; then
  echo 'Expected a failing Codex process to yield a nonzero exit status' >&2
  exit 1
fi
if EVAL_CODEX_EXECUTABLE="$scratch/missing" run_codex > "$scratch/codex-missing.json"; then
  echo 'Expected a missing native Codex executable to yield a nonzero exit status' >&2
  exit 1
fi
python3 - "$scratch/pass.json" "$scratch"/codex-{pass,turn-fail,exit-fail,missing}.json <<'PY'
import json, pathlib, shutil, sys
copilot, good, turn_bad, exit_bad, missing = (json.loads(pathlib.Path(p).read_text()) for p in sys.argv[1:])
assert copilot["backend"] == "copilot"
assert all(r["backend"] == "codex" and r["schemaVersion"] == 3 for r in (good, turn_bad, exit_bad, missing))
assert good["workerExitCode"] == 0 and good["error"] is None
assert turn_bad["workerExitCode"] == 0 and "failed turn" in turn_bad["error"]
assert exit_bad["workerExitCode"] == 7
assert missing["workerExitCode"] is None and missing["error"]
assert missing["telemetry"]["totalRecords"] == 0 and missing["tracePath"] is None
assert missing["toolHooks"]["lifecycleStatus"] == "unconfirmed"
assert good["workerAnswer"] == "Codex checked the sample."
assert good["acceptance"] == "not_configured"
telemetry = good["telemetry"]
assert telemetry["totalRecords"] == 14 and telemetry["malformedLines"] == 1
assert telemetry["uncorrelatedToolEvents"] == telemetry["duplicateToolEvents"] == 1
calls = {c["toolCallId"]: c for c in telemetry["toolCalls"]}
assert set(calls) == {"exec-1", "partial", "change", "failed", "mcp", "search"}
assert calls["exec-1"]["toolName"] == "command_execution"
assert calls["exec-1"]["sawStart"] and calls["exec-1"]["sawCompletion"] and calls["exec-1"]["success"] is True
assert calls["exec-1"]["paths"] == [] and calls["exec-1"]["startedAt"] is None
assert calls["partial"]["sawStart"] and not calls["partial"]["sawCompletion"] and calls["partial"]["success"] is None
assert calls["change"]["paths"] == ["example.txt"] and not calls["change"]["sawStart"] and calls["change"]["success"] is True
assert calls["failed"]["success"] is False
assert calls["mcp"]["toolName"] == "lookup" and calls["mcp"]["paths"] == []
assert calls["search"]["success"] is None
hooks = good["toolHooks"]
assert hooks["lifecycleStatus"] == "observed" and hooks["coverageStatus"] == "observed"
assert hooks["sessionStarts"] == hooks["sessionEnds"] == 1
assert hooks["preToolUseEvents"] == hooks["postToolUseEvents"] == 1
assert hooks["postToolUseFailureEvents"] == 0 and hooks["uncorrelatedToolEvents"] == 0
assert hooks["correlatedCalls"][0]["toolName"] == "command"
assert hooks["correlatedCalls"][0]["preToolUseEvents"] == hooks["correlatedCalls"][0]["postToolUseEvents"] == 1
assert "HOOK_SECRET" not in json.dumps(hooks)
for result in (good, turn_bad, exit_bad):
    trace = pathlib.Path(result["tracePath"])
    stderr = pathlib.Path(result["stderrPath"])
    assert "keep out of report" not in json.dumps(result)
    assert "keep out of report" in trace.read_text()
    assert len(trace.read_text().splitlines()) == 15
    assert stderr.read_text() == "codex diagnostic\n"
    trace.unlink()
    stderr.unlink()
    shutil.rmtree(trace.parent)
PY

if dotnet bin/Debug/net11.0/eval.dll start --backend unknown > "$scratch/invalid.json" 2> "$scratch/invalid.stderr"; then
  echo 'Expected invalid backend to fail' >&2
  exit 1
fi
[[ ! -s "$scratch/invalid.json" ]]
grep -q 'Usage: eval start' "$scratch/invalid.stderr"
printf 'unchanged' > "$scratch/not-a-directory"
printf '%s\n' '{"toolName":"Bash"}' | dotnet bin/Debug/net11.0/eval.dll telemetry-hook copilot preToolUse "$scratch/not-a-directory" > "$scratch/hook-fs.stdout"
[[ ! -s "$scratch/hook-fs.stdout" ]]
[[ $(cat "$scratch/not-a-directory") == unchanged ]]
[[ ! -e "$scratch/copilot-workspace/.github" ]]
