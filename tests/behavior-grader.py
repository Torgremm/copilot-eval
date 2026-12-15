"""Offline CLI contract test. The trusted parent owns the pipes; workers never supply verdicts."""
import base64
import json
import os
from pathlib import Path
import select
import subprocess
import tempfile

SDK = os.environ.get("DOTNET", "dotnet")
ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "bin/Debug/net11.0/eval.dll"
CHECK_ID = "metric-conversion-v1"
PROMPT = "Fix the signed Celsius to Fahrenheit conversion."


def git(*args):
    return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()


def grade(request):
    # Only interpret the toy data format, never execute a worker file or build.
    assert set(request) == {"version", "nonce", "checkId", "files"}
    assert request["version"] == 1 and request["checkId"] == CHECK_ID
    assert list(request["files"]) == ["conversion.json"]
    raw = base64.b64decode(request["files"]["conversion.json"], validate=True)
    rule = json.loads(raw)
    examples = [(-40, -40), (0, 32), (100, 212)]
    correct = all(x * rule["scale"] + rule["offset"] == y for x, y in examples)
    return "pass" if correct else "fail"


def run(name, mode, backend="copilot", fault=None):
    dest = tmp / name
    read_request, write_request = os.pipe()
    read_reply, write_reply = os.pipe()
    cmd = [SDK, DLL, "replay", reference, "--repo", repo, "--backend", backend,
           "--prompt-file", prompt_file, "--check-file", check_file,
           "--grader-pipes", str(write_request), str(read_reply), "--runs", "1",
           "--report-dir", dest, "--accept-prompt"]
    inherited = (write_request, read_reply)
    # Record the pipe identities to check that the worker cannot access either.
    pipe_ids = [str(os.fstat(fd).st_ino) for fd in inherited]
    env = dict(os.environ, FIXTURE_MODE=mode, FIXTURE_PIPES=",".join(pipe_ids),
               EVAL_COPILOT_EXECUTABLE=str(worker), EVAL_CODEX_EXECUTABLE=str(worker))
    received = []
    with subprocess.Popen(cmd, env=env, pass_fds=inherited, stdout=subprocess.PIPE, stderr=subprocess.PIPE) as cli:
        os.close(write_request)
        os.close(read_reply)
        with os.fdopen(read_request, "rb") as stream, os.fdopen(write_reply, "wb") as sink:
            expected_requests = 2 if fault or mode == "scope" else 3
            for _ in range(expected_requests):
                if not select.select([stream], [], [], 15)[0]:
                    cli.kill()
                    raise AssertionError("timed out waiting for grader request")
                line = stream.readline()
                if not line:
                    raise AssertionError(cli.communicate(timeout=15))
                request = json.loads(line)
                verdict = grade(request)
                received.append(verdict)
                nonce = request["nonce"]
                if fault == "stale": nonce = "unrelated"
                if fault == "error": verdict = "error"
                if fault == "bad-base": verdict = "pass"
                if fault == "bad-ref": verdict = "fail"
                reply = {"version": 1, "nonce": nonce, "verdict": verdict}
                sink.write(json.dumps(reply).encode() + b"\n")
                sink.flush()
                if fault in ("stale", "error"): break
        out, err = cli.communicate(timeout=15)
        if fault in ("stale", "error"):
            assert cli.returncode != 0 and not out and len(received) == 1
            assert not (dest / "case.json").exists()
            return
        assert cli.returncode == 0, err
    report = json.loads(out)
    assert received[:2] == ["fail", "pass"]
    assert report == json.loads((dest / "report.json").read_text())
    assert report["baseCheck"]["kind"] == "behavior"
    if fault in ("bad-base", "bad-ref"):
        assert report["qualification"] == "rejected" and report["attempts"] == []
        assert len(received) == 2
        return
    assert report["qualification"] == "qualified"
    assert report["baseCheck"]["passed"] is False and report["referenceCheck"]["passed"] is True
    attempt, = report["attempts"]
    if mode == "scope":
        assert len(received) == 2 and attempt["acceptance"] is None
        assert attempt["scopeOutcome"] == "fail"
        assert set(attempt["changedPaths"]) == {"conversion.json", "ignored.tmp", "extra.txt"}
    else:
        assert len(received) == 3 and attempt["scopeOutcome"] == "pass"
        assert attempt["acceptance"]["passed"] == (mode != "wrong")
    assert attempt["workerExitCode"] == (9 if mode == "nonzero" else 0)
    assert attempt["grade"] == ("accepted" if mode == "right" else "rejected")
    if mode == "wrong":
        assert attempt["workerAnswer"] == "Verified, all tests passed."
    if mode == "failed-turn":
        assert "failed turn" in attempt["error"]


with tempfile.TemporaryDirectory() as directory:
    tmp = Path(directory)
    repo = tmp / "repo"
    repo.mkdir()
    git("init", "-q")
    git("config", "user.name", "Toy fixture")
    git("config", "user.email", "test@example.invalid")
    (repo / ".gitignore").write_text("*.tmp\n")
    source = repo / "conversion.json"
    source.write_text('{"scale":1,"offset":0}')
    git("add", ".")
    git("commit", "-qm", "base")
    source.write_text('{"scale":1.8,"offset":32}')
    git("commit", "-qam", "historical fix")
    reference = git("rev-parse", "HEAD")
    prompt_file = tmp / "requirements.txt"
    prompt_file.write_text(PROMPT)
    check_file = tmp / "check.json"
    check_file.write_text(json.dumps(dict(kind="behavior", id=CHECK_ID, allowedPaths=["conversion.json"])))
    worker = tmp / "fake-worker"
    worker.write_text("""#!/usr/bin/env python3
import os, pathlib, sys, json
assert not pathlib.Path('check.json').exists()
assert 'metric-conversion-v1' not in str(sys.argv)
assert '--grader-pipes' not in str(sys.argv)
if pathlib.Path('/proc/self/fd').exists():
    for fd in pathlib.Path('/proc/self/fd').iterdir():
        try:
            assert str(fd.stat().st_ino) not in os.environ['FIXTURE_PIPES'].split(',')
        except FileNotFoundError:
            pass
mode = os.environ['FIXTURE_MODE']
# Deliberately use different formatting from the reference. A diff is not an oracle.
rule = {'offset': 32, 'scale': 1 if mode == 'wrong' else 1.8}
pathlib.Path('conversion.json').write_text(json.dumps(rule))
if mode == 'scope':
    pathlib.Path('extra.txt').touch()
    pathlib.Path('ignored.tmp').touch()
if mode == 'failed-turn':
    print(json.dumps({'type': 'turn.failed'}))
else:
    print(json.dumps({'type':'assistant.message','data':{'content':'Verified, all tests passed.'}}))
sys.exit(9 if mode == 'nonzero' else 0)
""")
    worker.chmod(0o700)
    for mode in ("right", "wrong", "scope", "nonzero"):
        run(mode, mode)
    run("failed-turn", "failed-turn", backend="codex")
    for fault in ("bad-base", "bad-ref", "stale", "error"):
        run(fault, "right", fault=fault)
    print("behavior grading: qualification, candidate verdicts, scope, worker and protocol failures passed")
