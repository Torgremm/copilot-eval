"""Exercise the actual replay CLI and an offline, isolated C# grader. No model calls."""
import base64
import json
import os
from pathlib import Path
import select
import subprocess
import sys
import tempfile

from isolated_dotnet import run

SDK = Path(sys.argv[1])
DLL = Path(__file__).resolve().parents[1] / "bin/Debug/net11.0/eval.dll"
CHECK = "temperature-v1"
DRIVER = b"""
using System;
while (Console.ReadLine() is string line)
    Console.WriteLine(Conversion.ToFahrenheit(int.Parse(line)));
"""
BASE = b"class Conversion { public static int ToFahrenheit(int x) => x; }"
REFERENCE = BASE.replace(b"=> x;", b"=> (x * 9 / 5) + 32;")


def preflight():
    # Only a harmless canary is present in the parent. Never print the host environment.
    os.environ["GRADER_CANARY"] = "must not be passed"
    result = run(SDK, [b"""
using System;
using System.IO;
if (Environment.GetEnvironmentVariable("GRADER_CANARY") != null ||
    Directory.Exists("/home") || Directory.Exists("/run") || Directory.Exists("/etc") ||
    File.ReadAllLines("/proc/net/dev").Length != 3 ||
    !File.ReadAllText("/proc/net/dev").Contains("lo:") ||
    !File.ReadAllText("/proc/self/status").Contains("CapEff:\\t0000000000000000"))
    throw new Exception();
try { File.WriteAllText("/src/File0.cs", ""); throw new Exception(); }
catch (UnauthorizedAccessException) {}
catch (IOException) {}
Console.WriteLine(new FileInfo("/proc/self/ns/net").LinkTarget);
"""], b"")
    assert result.startswith(b"net:[") and result.strip().decode() != os.readlink("/proc/self/ns/net")
    for program, deadline, expected in [
        (b'System.Console.Write(new string((char)65, 4097));', 40, OverflowError),
        (b'System.Threading.Thread.Sleep(15000);', 4, TimeoutError),
    ]:
        try:
            run(SDK, [program], b"", timeout=deadline)
        except expected:
            continue
        raise AssertionError("Expected an output or time limit")


def grade(request):
    if request["version"] != 1 or request["checkId"] != CHECK or list(request["files"]) != ["Conversion.cs"]:
        raise ValueError("Unexpected case")
    candidate = base64.b64decode(request["files"]["Conversion.cs"], validate=True)
    # Driver and test inputs enter the child. Expected results and grading pipes never do.
    observed = run(SDK, [DRIVER, candidate], b"-40\n0\n100\n")
    return "pass" if observed == b"-40\n32\n212\n" else "fail"


def replay(root):
    repo = root / "repo"
    repo.mkdir()

    def git(*args):
        return subprocess.check_output(["git", "-C", repo, *args], text=True).strip()

    git("init", "-q")
    git("config", "user.name", "Offline fixture")
    git("config", "user.email", "test@example.invalid")
    for name, data in [("base", BASE), ("fix", REFERENCE)]:
        (repo / "Conversion.cs").write_bytes(data)
        git("add", ".")
        git("commit", "-qm", name)

    prompt = root / "prompt"
    prompt.write_text("Correct the temperature conversion.")
    check = root / "check.json"
    check.write_text(json.dumps(dict(kind="behavior", id=CHECK, allowedPaths=["Conversion.cs"])))
    worker = root / "worker"
    worker.write_text("""#!/usr/bin/env python3
import pathlib, json
p = pathlib.Path("Conversion.cs")
p.write_text(p.read_text().replace("=> x;", "=> x + 32;"))
print(json.dumps({"type":"assistant.message","data":{"content":"Fixed."}}))
""")
    worker.chmod(0o700)
    reader, writer = os.pipe()
    reply, sink = os.pipe()
    cmd = [os.environ.get("DOTNET", "dotnet"), DLL, "replay", git("rev-parse", "HEAD"),
           "--repo", repo, "--prompt-file", prompt, "--accept-prompt", "--check-file", check,
           "--grader-pipes", str(writer), str(reply), "--runs", "1", "--report-dir", root / "report"]
    with subprocess.Popen(cmd, env=dict(os.environ, EVAL_COPILOT_EXECUTABLE=str(worker)),
                          pass_fds=(writer, reply), stdout=subprocess.PIPE) as cli:
        os.close(writer)
        os.close(reply)
        with os.fdopen(reader, "rb") as requests, os.fdopen(sink, "wb") as responses:
            for expected in ("fail", "pass", "fail"):
                if not select.select([reader], [], [], 15)[0]:
                    cli.kill()
                    raise TimeoutError("Replay did not provide a grader request")
                request = json.loads(requests.readline())
                verdict = grade(request)
                assert verdict == expected
                answer = dict(version=1, nonce=request["nonce"], verdict=verdict)
                responses.write(json.dumps(answer).encode() + b"\n")
                responses.flush()
        output, _ = cli.communicate(timeout=15)
        assert cli.returncode == 0
    report = json.loads(output)
    assert report["qualification"] == "qualified"
    attempt, = report["attempts"]
    assert attempt["workerExitCode"] == 0 and attempt["grade"] == "rejected"
    assert attempt["scopeOutcome"] == "pass" and attempt["acceptance"]["passed"] is False


preflight()
with tempfile.TemporaryDirectory() as tmp:
    replay(Path(tmp))
print("Isolation checks, deadlines, output cap, qualification and incorrect C# patch rejection passed")
