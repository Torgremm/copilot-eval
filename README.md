# Copilot Eval

A .NET 11 CLI for running and reviewing one GitHub Copilot CLI or OpenAI Codex CLI task. Call the wrapper from a terminal, coordinator, or CI job. It does not require an app extension or MCP server.

## Run

Build with `dotnet build` and install and authenticate the selected CLI separately. Point the evaluator at a disposable workspace; it does not provision or isolate that workspace. Copilot remains the default when no backend is specified.

```powershell
Get-Content -Raw task.txt | dotnet run --project path/to/eval.csproj -- start path/to/disposable-worktree
Get-Content -Raw task.txt | dotnet run --project path/to/eval.csproj -- start path/to/disposable-worktree --backend codex
```

After building, invoke the generated apphost (`eval.exe` on Windows, `./eval` on Linux) to avoid build output in stdout and to avoid the shell's `eval` builtin. Always close the stdin pipe when sending the prompt. The command blocks until the child exits or times out. It emits one JSON report on stdout for an attempted run, and returns nonzero if it could not run the worker successfully.

On Windows, make the native `copilot.exe` or `codex.exe` available on PATH. If the installation only exposes a shell shim or the binary uses another name, set `EVAL_COPILOT_EXECUTABLE` or `EVAL_CODEX_EXECUTABLE` to the absolute path of the trusted native executable. The wrapper does not run prompts through a shell. Codex starts with its workspace-write sandbox and no approval prompts; the wrapper does not grant blanket permissions to Copilot. Only evaluate trusted material in an environment suitable for the CLI’s local configuration and permissions.

The report adds a `backend` field while retaining the existing version-2 report fields. It includes elapsed time, the child exit code, the last captured assistant message when available, and paths to the raw event trace and worker stderr. Trace and stderr files remain local under the system temporary directory and may contain sensitive task content. Do not commit or share them by default.

## Telemetry and the JSON report

Follow the data through the entry point, worker process, and backend parser:

1. `Program.cs` validates the command, reads the prompt and writes one JSON report.
2. `WorkerProcess.cs` starts the selected worker, records each stdout line to the raw trace, and forwards the line to the parser. Stderr goes to a separate diagnostic file. There is no daemon, SDK subscription, or hook.
3. `CopilotTelemetry.cs` joins tool starts and completions by `data.toolCallId`. `CodexTelemetry.cs` reads Codex item events and joins observed starts and completions by `item.id`. Both implement `IWorkerTelemetry`.
4. `EvalReport.cs` defines the JSON contract for the run, telemetry counts, and tool calls.

- `telemetry.toolCalls[]`: one entry per observed call ID, with tool name, known path arguments, any event timestamps, and start and completion flags. `success: null` means the stream did not report a boolean completion outcome.
- `telemetry.eventCounts`, `malformedLines`, `uncorrelatedToolEvents`, and `duplicateToolEvents`: counts to help interpret the capture.
- `tracePath` and `stderrPath`: local files for deeper inspection. Commands, full arguments and tool result bodies are not copied into `telemetry.toolCalls`.

Event shapes follow [GitHub's Copilot event reference](https://github.com/github/copilot-sdk/blob/main/docs/features/streaming-events.md#tool-execution-events) and [Codex CLI JSONL events](https://developers.openai.com/blog/eval-skills). Codex reports observed command, file-change, MCP and web-search items. Its file-change events can be completion-only, and the report does not infer file reads from command strings or invent timestamps or success values. The backends do not necessarily emit equivalent events; a shell event is not a filesystem trace.

Successful process exit is not a correctness verdict. This starter does not execute acceptance checks, record every filesystem access, or rank subagents. It does not enable blanket Copilot tool permissions. Keep acceptance checks separate from the worker prompt when adding grading.

Run `bash tests/smoke.sh` on a Unix-like runner with the .NET 11 SDK. It uses fake Copilot and Codex executables and makes no model requests. This does not prove live event coverage for an installed CLI version.
