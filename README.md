# Copilot Eval

A .NET 11 CLI for running and reviewing one GitHub Copilot CLI task. The coordinating Copilot app agent or its subagent calls the wrapper as a terminal command. It does not require an app extension or MCP server.

## Run

Build with `dotnet build`. Install and authenticate GitHub Copilot CLI separately. Point the evaluator at a disposable workspace; it does not provision or isolate that workspace.

```powershell
Get-Content -Raw task.txt | dotnet run --project path/to/eval.csproj -- start path/to/disposable-worktree
```

After building, invoke the generated apphost (`eval.exe` on Windows, `./eval` on Linux) to avoid build output in stdout and to avoid the shell's `eval` builtin. Always close the stdin pipe when sending the prompt. The command blocks until the child exits or times out. It emits one JSON report on stdout for an attempted run, and returns nonzero if it could not run the worker successfully.

The report includes elapsed time, the child exit code, the last captured assistant message when available, and paths to the raw event trace and worker stderr. Trace and stderr files remain local under the system temporary directory and may contain sensitive task content. Do not commit or share them by default.

## Telemetry and the JSON report

Follow the data through four files:

1. `Program.cs` validates the command, reads the prompt and writes one JSON report.
2. `CopilotProcess.cs` starts the worker, records each stdout line to the raw trace, and forwards the line to the parser. Stderr goes to a separate diagnostic file. There is no daemon, SDK subscription, or hook.
3. `CopilotTelemetry.cs` owns the event names and interpretation. It joins tool starts and completions by `data.toolCallId`.
4. `EvalReport.cs` defines the JSON contract for the run, telemetry counts, and tool calls.

- `telemetry.toolCalls[]`: one entry per observed call ID, with tool name, known path arguments, any event timestamps, and start and completion flags. `success: null` means the stream did not report a boolean completion outcome.
- `telemetry.eventCounts`, `malformedLines`, `uncorrelatedToolEvents`, and `duplicateToolEvents`: counts to help interpret the capture.
- `tracePath` and `stderrPath`: local files for deeper inspection. Commands, full arguments and tool result bodies are not copied into `telemetry.toolCalls`.

Event shapes follow [GitHub's Copilot event reference](https://github.com/github/copilot-sdk/blob/main/docs/features/streaming-events.md#tool-execution-events). The smoke test simulates that stream; it is not proof of event coverage in any installed CLI version. A shell event is not a filesystem trace.

Successful process exit is not a correctness verdict. This starter does not execute acceptance checks, record every filesystem access, or rank subagents. It does not enable blanket Copilot tool permissions. Keep acceptance checks separate from the worker prompt when adding grading.

Run `bash tests/smoke.sh` on a Unix-like runner with the .NET 11 SDK. It uses a fake Copilot executable and sends no request to GitHub.
