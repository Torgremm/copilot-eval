#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
sdk="${DOTNET:-dotnet}"
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
repo="$scratch/repo"
mkdir -p "$repo" "$scratch/bin"
git -C "$repo" init -q
git -C "$repo" config user.name "Replay fixture"
git -C "$repo" config user.email "replay-fixture@example.invalid"
printf '*.ignored\n' > "$repo/.gitignore"
printf 'before\n' > "$repo/sample.txt"
git -C "$repo" add .gitignore sample.txt
git -C "$repo" commit -qm "baseline"
base=$(git -C "$repo" rev-parse HEAD)
printf 'middle\n' > "$repo/middle.txt"
git -C "$repo" add middle.txt
git -C "$repo" commit -qm "unrelated intermediate"
printf 'after\n' > "$repo/sample.txt"
git -C "$repo" add sample.txt
git -C "$repo" commit -m "Fix sample" -m "Requirements: preserve the file format."
reference=$(git -C "$repo" rev-parse HEAD)

cat > "$scratch/requirements.md" <<'PROMPT'
Update sample.txt to contain the accepted greeting.
PROMPT
cat > "$scratch/check.json" <<'CHECK'
{
  "id": "sample-greeting-v1",
  "allowedPaths": ["sample.txt"],
  "assertions": [
    { "path": "sample.txt", "kind": "file_contains", "value": "after" }
  ]
}
CHECK
cat > "$scratch/scope-fail.json" <<'CHECK'
{
  "id": "sample-greeting-scope-fail",
  "allowedPaths": ["only-this-path.txt"],
  "assertions": [
    { "path": "sample.txt", "kind": "file_contains", "value": "after" }
  ]
}
CHECK
cat > "$scratch/bin/copilot" <<'FAKE'
#!/usr/bin/env bash
set -euo pipefail
[[ ${COPILOT_EVAL_WORKER:-} == 1 ]]
[[ $# == 4 && $1 == -p && $3 == --output-format && $4 == json ]]
[[ $(git rev-list --count --all) == 1 ]]
[[ -z $(git remote -v) ]]
[[ "${PWD:-}" == "$(pwd)" ]]
[[ -z "${GIT_DIR:-}" && -z "${GIT_WORK_TREE:-}" ]]
printf 'after\n' > sample.txt
if [[ ${SCOPE_IGNORED:-0} == 1 ]]; then
  printf 'generated junk\n' > scope.ignored
fi
printf '%s\n' '{"type":"tool.execution_start","timestamp":"2026-12-13T00:00:00Z","data":{"toolCallId":"fixture-edit","toolName":"edit","arguments":{"path":"sample.txt"}}}'
printf '%s\n' '{"type":"tool.execution_complete","timestamp":"2026-12-13T00:00:02Z","data":{"toolCallId":"fixture-edit","success":true}}'
printf '%s\n' '{"type":"assistant.message","data":{"content":"Updated sample.txt and verified it."}}'
exit "${FAKE_EXIT:-0}"
FAKE
chmod +x "$scratch/bin/copilot"

"$sdk" build --nologo >/dev/null
run_replay() {
  local check="$1" runs="$2" destination="$3"
  local run_args=()
  if [[ -n "$runs" ]]; then run_args=(--runs "$runs"); fi
  PWD="$repo" GIT_DIR="$repo/.git" PATH="$scratch/bin:$PATH" "$sdk" bin/Debug/net11.0/eval.dll replay "$reference" \
    --repo "$repo" --base "$base" --prompt-file "$scratch/requirements.md" \
    --check-file "$check" --report-dir "$destination" --accept-prompt "${run_args[@]}" \
    2>"$destination.preview.log"
}
mkdir -p "$scratch/qualified" "$scratch/scope-fail" "$scratch/ungraded"
run_replay "$scratch/check.json" "" "$scratch/qualified" > "$scratch/qualified/stdout.json"
SCOPE_IGNORED=1 run_replay "$scratch/scope-fail.json" 1 "$scratch/scope-fail" > "$scratch/scope-fail/stdout.json"
mkdir -p "$scratch/worker-fail"
FAKE_EXIT=7 run_replay "$scratch/check.json" 1 "$scratch/worker-fail" > "$scratch/worker-fail/stdout.json"
PATH="$scratch/bin:$PATH" "$sdk" bin/Debug/net11.0/eval.dll replay "$reference" \
  --repo "$repo" --base "$base" --prompt-file "$scratch/requirements.md" \
  --runs 1 --report-dir "$scratch/ungraded" --accept-prompt \
  > "$scratch/ungraded/stdout.json" 2>"$scratch/ungraded/preview.log"

python3 - "$scratch" <<'PY'
import json, pathlib, sys
root = pathlib.Path(sys.argv[1])
qualified = json.loads((root / "qualified/stdout.json").read_text())
assert qualified["qualification"] == "qualified"
assert qualified["requestedRuns"] == 3
assert len(qualified["attempts"]) == 3
assert qualified["baseCheck"]["passed"] is False
assert qualified["referenceCheck"]["passed"] is True
for attempt in qualified["attempts"]:
    assert attempt["workerExitCode"] == 0
    assert attempt["grade"] == "accepted"
    assert attempt["scopeOutcome"] == "pass"
    assert attempt["acceptance"]["passed"] is True
    assert attempt["timeline"]["timedSpanCount"] == 1
    assert attempt["timeline"]["processElapsedMs"] >= 0
    assert pathlib.Path(attempt["tracePath"]).is_file()
assert pathlib.Path(qualified["caseDescriptorPath"]).is_file()
assert pathlib.Path(qualified["coordinatorEvidencePath"]).is_file()

scope = json.loads((root / "scope-fail/stdout.json").read_text())
assert scope["qualification"] == "qualified"
assert scope["attempts"][0]["acceptance"]["passed"] is True
assert scope["attempts"][0]["scopeOutcome"] == "fail"
assert scope["attempts"][0]["grade"] == "rejected"
assert "scope.ignored" in scope["attempts"][0]["changedPaths"]

worker_fail = json.loads((root / "worker-fail/stdout.json").read_text())
assert worker_fail["attempts"][0]["workerExitCode"] == 7
assert worker_fail["attempts"][0]["acceptance"]["passed"] is True
assert worker_fail["attempts"][0]["grade"] == "rejected"

ungraded = json.loads((root / "ungraded/stdout.json").read_text())
assert ungraded["qualification"] == "ungraded"
assert ungraded["attempts"][0]["grade"] == "ungraded"
assert ungraded["attempts"][0]["acceptance"] is None
assert ungraded["attempts"][0]["timeline"]["timedSpanCount"] == 1
for preview in (root / "qualified/preview.log", root / "scope-fail/preview.log", root / "ungraded/preview.log"):
    assert "Frozen worker prompt preview" in preview.read_text()
print("local replay integration smoke tests passed")
PY
