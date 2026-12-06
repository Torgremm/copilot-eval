# Copilot Eval

A .NET 11 CLI for running and reviewing one GitHub Copilot CLI task. The coordinating Copilot app agent or its subagent calls the wrapper as a terminal command. It does not require an app extension or MCP server.

## Run

Build with `dotnet build`. Install and authenticate GitHub Copilot CLI separately. Point the evaluator at a disposable workspace; it does not provision or isolate that workspace.

```powershell
Get-Content -Raw task.txt | dotnet run --project path/to/eval.csproj -- start path/to/disposable-worktree
```

After building, invoke the generated apphost (`eval.exe` on Windows, `./eval` on Linux) to avoid build output in stdout and to avoid the shell's `eval` builtin. Always close the stdin pipe when sending the prompt. The command blocks until the child exits or times out. It emits one JSON report on stdout for an attempted run, and returns nonzero if it could not run the worker successfully.

The report includes elapsed time, the child exit code, counts by emitted event type, the last captured assistant message when available, and paths to the raw event trace and worker stderr. Trace and stderr files remain local under the system temporary directory and may contain sensitive task content. Do not commit or share them by default.

Successful process exit is not a correctness verdict. This starter does not execute acceptance checks, record every filesystem access, or rank subagents. It does not enable blanket Copilot tool permissions. Keep acceptance checks separate from the worker prompt when adding grading.

Run `bash tests/smoke.sh` on a Unix-like runner with the .NET 11 SDK. It uses a fake Copilot executable and sends no request to GitHub.
