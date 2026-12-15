"""Offline contract tests for the opt-in Copilot replay controls."""
import json
import os
from pathlib import Path
import subprocess
import tempfile

DLL = Path(__file__).resolve().parents[1] / "bin/Debug/net11.0/eval.dll"
MODEL = "gpt-6-luna"
WORKER = """#!/usr/bin/env python3
import json, os, pathlib, sys
mode = os.environ["CONTROL_MODE"]
args = sys.argv[1:]
with open(os.environ["CONTROL_LOG"], "a") as log:
    log.write("help\\n" if args == ["--help"] else "worker\\n")
if args == ["--help"]:
    print("      --model <model>\\n      --max-ai-credits <credits>")
    if mode != "unsupported":
        print("      --usage-output-file <file>")
    sys.exit()
assert args[:2] == ["--model", "gpt-6-luna"]
assert args[2:4] == ["--max-ai-credits", "30"]
if mode == "cap-only":
    assert args[4] == "-p"
else:
    assert args[4] == "--usage-output-file"
    usage = pathlib.Path(args[5])
    assert usage.is_absolute() and not usage.is_relative_to(pathlib.Path.cwd())
    assert args[6] == "-p"
    if mode == "linked":
        usage.symlink_to(os.environ["CONTROL_CANARY"])
    elif mode == "large":
        usage.write_bytes(b"x" * (1024 * 1024 + 1))
    elif mode == "malformed":
        usage.write_text("{")
    elif mode != "missing":
        usage.write_text(json.dumps(dict(models=["gpt-6-luna"])))
pathlib.Path("sample").write_text("fixed")
if mode != "usage-only":  # A usage artifact alone must never set the observed ID.
    model = "gpt-6.2-sol" if mode == "mismatch" else "gpt-6-luna"
    print(json.dumps(dict(type="assistant.usage", data=dict(model=model))))
"""


def test(tmp):
    tmp = Path(tmp)
    repo = tmp / "repo"
    repo.mkdir()

    def git(*args):
        return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()

    git("init", "-q")
    git("config", "user.name", "Offline fixture")
    git("config", "user.email", "test@example.invalid")
    for content in ("wrong", "fixed"):
        (repo / "sample").write_text(content)
        git("add", ".")
        git("commit", "-qm", content)
    worker = tmp / "worker"
    worker.write_text(WORKER)
    worker.chmod(0o700)
    prompt = tmp / "prompt"
    prompt.write_text("Correct the sample.")
    check = tmp / "check.json"
    check.write_text(json.dumps(dict(id="toy", allowedPaths=["sample"],
        assertions=[dict(path="sample", kind="file_contains", value="fixed")])))
    log = tmp / "launches"
    canary = tmp / "must-not-read.json"
    canary.write_text('{"fake":"not a copied artifact"}')

    base = [os.environ.get("DOTNET", "dotnet"), DLL, "replay", git("rev-parse", "HEAD"),
            "--repo", repo, "--runs", "2", "--prompt-file", prompt,
            "--accept-prompt", "--check-file", check, "--model", MODEL]

    def run(mode, args):
        log.write_text("")
        env = dict(os.environ, CONTROL_MODE=mode, CONTROL_LOG=str(log),
                   CONTROL_CANARY=str(canary), EVAL_COPILOT_EXECUTABLE=str(worker),
                   EVAL_CODEX_EXECUTABLE=str(worker))
        return subprocess.run([*base, "--report-dir", tmp / mode, *args], env=env,
                              text=True, capture_output=True, timeout=30)

    for mode, expected, scores, artifacts in [
        ("cap-only", "reported_match", True, None),
        ("match", "reported_match", True, "captured"),
        ("usage-only", "not_observed", False, "captured"),
        ("mismatch", "reported_mismatch", False, "captured"),
        ("missing", "reported_match", False, "missing"),
        ("malformed", "reported_match", False, "invalid"),
        ("linked", "reported_match", False, "invalid"),
        ("large", "reported_match", False, "invalid"),
    ]:
        args = ["--copilot-soft-credits", "30"] + ([] if mode == "cap-only" else ["--save-copilot-usage"])
        result = run(mode, args)
        assert result.returncode == 0, result.stderr
        report = json.loads(result.stdout)
        assert report["requestedCopilotSoftCreditLimit"] == 30
        assert len(report["attempts"]) == (2 if scores else 1)
        assert log.read_text().splitlines() == ["help"] + ["worker"] * len(report["attempts"])
        for attempt in report["attempts"]:
            assert attempt["modelEvidence"]["status"] == expected
            assert attempt["acceptance"]["passed"] is True and attempt["workerExitCode"] == 0
            assert attempt["grade"] == ("accepted" if scores else "ungraded")
            usage = attempt["copilotUsage"]
            if artifacts is None:
                assert usage is None
            elif artifacts == "captured":
                assert usage["status"] == artifacts
                assert json.loads(Path(usage["path"]).read_text()) == {"models":[MODEL]}
            else:
                assert usage == {"status":artifacts, "path":None}

    result = run("unsupported", ["--copilot-soft-credits", "30", "--save-copilot-usage"])
    assert result.returncode != 0 and log.read_text().splitlines() == ["help"]
    assert "did not advertise --usage-output-file" in result.stderr
    assert not (tmp / "unsupported").exists()
    for args in (["--copilot-soft-credits", "29"], ["--copilot-soft-credits", "30.5"],
                 ["--backend", "codex", "--save-copilot-usage"]):
        result = run("invalid-option", args)
        assert result.returncode == 64 and not log.read_text()


with tempfile.TemporaryDirectory() as sandbox:
    test(sandbox)
print("Copilot soft-credit flag, usage capture, and refusal paths passed (synthetic only).")
