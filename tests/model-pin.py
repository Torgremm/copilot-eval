"""Exercise literal model pins and fail-closed benchmark labels without inference."""
import json
import os
from pathlib import Path
import subprocess
import shutil
import tempfile

DLL = Path(__file__).resolve().parents[1] / "bin/Debug/net11.0/eval.dll"
MODEL = "gpt-6-luna"
PROMPT = "Correct the sample."
WORKER = r"""#!/usr/bin/env python3
import json, os, pathlib, sys
model = os.environ["FIXTURE_MODEL"]
backend = os.environ["FIXTURE_BACKEND"]
mode = os.environ["FIXTURE_MODE"]
prompt = "Correct the sample.\n\n"
argv = sys.argv[1:]
if backend == "codex":
    config = []
    while len(argv) >= 2 and argv[0] == "-c":
        config.append(argv[1]); argv = argv[2:]
    assert config[0] == "features.hooks=true" and len(config) == 5
    assert all('type="command"' in item and 'commandWindows=' in item for item in config[1:])
if mode != "default":
    assert argv[:2] == ["--model", model]
    argv = argv[2:]
if backend == "copilot":
    assert len(argv) == 4 and argv[0] == "-p" and argv[1].startswith(prompt)
    assert argv[2:] == ["--output-format", "json"]
else:
    assert argv[:-1] == ["-a", "never", "exec", "--json", "--sandbox", "workspace-write", "--skip-git-repo-check", "--"]
    assert argv[-1].startswith(prompt)
with open(os.environ["FIXTURE_LOG"], "a") as log:
    log.write("launch\n")
if mode == "unavailable":
    sys.exit(22)
pathlib.Path("sample").write_text("fixed\n")
def emit(type, **data):
    print(json.dumps(dict(type=type, data=data)))
if backend == "copilot":
    emit("session.start", selectedModel=model) # Configuration is not usage.
    if mode in ("match", "mixed", "partial"):
        emit("assistant.usage", model=model)
    if mode == "mixed":
        emit("assistant.usage", model="gpt-6.2-sol")
    if mode == "partial":
        emit("assistant.usage", inputTokens=123)
    emit("assistant.message", content="I used " + model)
else:
    print('{"type":"thread.started","thread_id":"toy"}')
    print('{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":3}}')
"""


def test(root):
    root = Path(root)
    repo = root / "repo"
    repo.mkdir()
    cli = [os.environ.get("DOTNET", "dotnet"), DLL]

    def git(*args):
        return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()

    git("init", "-q")
    git("config", "user.name", "Test fixture")
    git("config", "user.email", "test@example.invalid")
    for text in ("wrong", "fixed"):
        (repo / "sample").write_text(text + "\n")
        git("add", ".")
        git("commit", "-qm", text)
    prompt = root / "prompt"
    prompt.write_text(PROMPT)
    check = root / "check.json"
    check.write_text(json.dumps(dict(id="toy", allowedPaths=["sample"],
        assertions=[dict(path="sample", kind="file_contains", value="fixed")])))
    worker = root / "worker"
    worker.write_text(WORKER)
    worker.chmod(0o700)
    log = root / "launches"
    env = dict(os.environ, EVAL_COPILOT_EXECUTABLE=str(worker), EVAL_CODEX_EXECUTABLE=str(worker),
               FIXTURE_MODEL=MODEL, FIXTURE_LOG=str(log))

    def call(args, backend, mode):
        log.write_text("")
        return subprocess.run([*cli, *args, "--backend", backend,
                               *([] if mode == "default" else ["--model", MODEL])],
                              env=dict(env, FIXTURE_BACKEND=backend, FIXTURE_MODE=mode),
                              input=PROMPT, text=True, capture_output=True, timeout=20)

    samples = [("copilot", "default", "not_requested", [], 0), ("codex", "default", "not_requested", [], 0),
               ("copilot", "match", "reported_match", [MODEL], 0),
               ("copilot", "mixed", "reported_mismatch", [MODEL, "gpt-6.2-sol"], 1),
               ("copilot", "partial", "not_observed", [MODEL], 1),
               ("copilot", "missing", "not_observed", [], 1),
               ("codex", "missing", "not_observed", [], 1),
               ("copilot", "unavailable", "not_observed", [], 1)]
    work = root / "start"
    work.mkdir()
    for backend, mode, status, observed, code in samples:
        proc = call(["start", work], backend, mode)
        assert proc.returncode == code, proc.stderr
        report = json.loads(proc.stdout)
        assert report["workerExitCode"] == (22 if mode == "unavailable" else 0)
        evidence = dict(requested=None if mode == "default" else MODEL, observed=observed, status=status)
        assert report["modelEvidence"] == evidence
        assert log.read_text() == "launch\n" # No backend retries with a default.
        for name in ("tracePath", "stderrPath"):
            Path(report[name]).unlink()
        shutil.rmtree(Path(report["tracePath"]).parent)

        target = root / f"{backend}-{mode}"
        proc = call(["replay", git("rev-parse", "HEAD"), "--repo", repo, "--report-dir", target,
                     "--prompt-file", prompt, "--check-file", check, "--runs", "2", "--accept-prompt"],
                     backend, mode)
        assert proc.returncode == 0, proc.stderr
        series = json.loads(proc.stdout)
        eligible = status in ("not_requested", "reported_match")
        assert series["requestedModel"] == evidence["requested"] and series["qualification"] == "qualified"
        assert len(series["attempts"]) == (2 if eligible else 1)
        assert log.read_text().count("launch\n") == len(series["attempts"])
        for attempt in series["attempts"]:
            assert attempt["modelEvidence"] == evidence
            assert attempt["grade"] == ("accepted" if eligible else "ungraded")
            assert attempt["acceptance"]["passed"] == (mode != "unavailable")

    for bad in (["--model", "auto"], ["--model", "--backend"], ["--model", "6 Luna"],
                ["--model", MODEL, "--model", MODEL]):
        for command in (["start", work], ["replay", "placeholder"]):
            proc = subprocess.run([*cli, *command, *bad], env=env, capture_output=True, timeout=10)
            assert proc.returncode == 64 and not proc.stdout


with tempfile.TemporaryDirectory() as tmp:
    test(tmp)
print("Both CLI flags, default behavior, observed evidence and no fallback passed.")
