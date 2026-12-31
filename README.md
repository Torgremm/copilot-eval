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

The version-3 report includes the backend, elapsed time, child exit code, last captured assistant message when available, native CLI telemetry, and passive hook observations. Raw event trace and worker stderr files remain local under the system temporary directory and may contain sensitive task content. Do not commit or share them by default.

## Local replay MVP

Run from a checkout containing the historical commit:

```sh
dotnet run --project eval.csproj -- replay <reference-commit> \
  --prompt-file requirements.txt --check-file check.json --runs 3 --backend copilot
```

The prompt is previewed on stderr before any worker starts; type `yes` to approve it. `--accept-prompt` is available for scripted runs and still prints the preview. If `--prompt-file` is omitted, the commit subject/body are used as a draft; review them carefully for implementation clues before approval. Prompt generation makes no model/API call.

Each trial gets a `git archive` snapshot of the base in a new temporary Git repository containing one synthetic commit. The original `.git`, commit history, remotes and reference revision are not copied into that worker checkout. Trials run sequentially, defaulting to three (allowed: 1–5); each worker run has the existing five-minute timeout. This is a disposable checkout boundary, not an OS sandbox: Copilot runs with the permissions of the invoking account, so only use a trusted backend and a safe local environment.

The optional check JSON must be outside the source repository. The default check uses **declarative file assertions**, not an arbitrary shell command. Example:

```json
{
  "id": "greeting-v1",
  "allowedPaths": ["src/Greeting.cs", "tests"],
  "assertions": [
    { "path": "src/Greeting.cs", "kind": "file_contains", "value": "Hello" }
  ]
}
```

Supported assertion kinds: `file_exists`, `file_contains`, and `file_not_contains`. Paths are relative and checked without following symlinks. For a case to be graded, the aggregate check must fail on the base and pass on the reference, and `allowedPaths` must be specified. With no check, a check that does not distinguish base from reference, or no configured patch-scope allowlist, the run remains diagnostic and ungraded. A passing worker check outside the allowed path is rejected. Worker exit, independent behavior check, patch scope, and elapsed time are reported separately; model tokens/cost are not available from these CLI streams.

The default output folder is local `.copilot-eval/runs/` under the source repository. It contains the frozen case descriptor (including the private reference SHA), a structured report and sanitized coordinator-evidence JSON, plus local raw event traces and stderr. Do not share these artifacts publicly without reviewing them. The CLI passes workers only the approved prompt and base snapshot; it does not pass the case descriptor or check-file path/content. This is not filesystem confidentiality: a same-account worker may be able to read other files allowed to that account. Do not use secrets or holdout material, and do not treat the disposable checkout as a security sandbox. No coordinator/model call is made; the evidence artifact is available for a separately authorized, read-only review.

Run `bash tests/replay-smoke.sh` with the .NET 11 SDK. The fixture uses authored toy commits, a fake Copilot executable, and local checks; it makes no paid/model requests.

## Independent behavior checks for replay

A trusted parent can grade **behavior** instead of matching file text. Build first,
then run `python3 tests/behavior-grader.py` on Linux for an end-to-end example
using authored toy data, fake workers, and no model requests. The grader tests a
temperature conversion at several inputs; a wrong patch is rejected even when the
worker exits zero and says its tests passed.

The parent owns the check and creates two anonymous pipes. It launches the built
DLL directly with the usual replay arguments plus
`--check-file <private-json> --grader-pipes <request-write-handle> <reply-read-handle>`.
Pass only those two pipe ends to eval, close their copies in the parent, and drain
stdout/stderr alongside the protocol. Use a reviewed prompt file and
`--accept-prompt` for noninteractive use. The JSON file looks like this:

```json
{"kind":"behavior","id":"metric-conversion-v1","allowedPaths":["conversion.json"]}
```

Here `allowedPaths` is **both** the exact file-edit scope and the complete set of
input files submitted for grading. Use 1–64 existing relative files, no folders
or globs, at most 2 MiB total per request. Don't submit the full repository.
The grader should overlay those files onto the same fixed, independently prepared
base for every trial. A historical reference that needs other source changes
will not qualify unless those files are explicitly included.

### Local grader protocol v1

Each request is a single UTF-8 JSON line:
`{"version":1,"nonce":"...","checkId":"metric-conversion-v1","files":{"conversion.json":"...base64..."}}`.
The grader returns one flushed JSON line, at most 1024 bytes including the LF:
`{"version":1,"nonce":"...","verdict":"pass"}`. Echo the request nonce. Return
`fail` only for a completed behavioral mismatch. Signal infrastructure failure
with `error` or close the pipe. A stale, malformed, unavailable or timed-out
verdict aborts replay with nonzero exit, not an incorrect grade. Each exchange
has a two-minute deadline. The grader must independently validate the check ID,
file set, and data; never execute commands from either the source or the case.

The parent receives base and reference first. Only fail/pass qualifies; otherwise
the report has no attempts and no worker was started. Each in-scope attempt is
then checked independently. A failed worker process or turn still rejects a
passing patch. Out-of-scope changes are rejected without sending candidate data
(`acceptance: null`). Behavior-mode scope compares files including ignored and new
files, without trusting the worker's Git index. Links are not supported.

**Isolation is a deployment requirement.** Pipe handles are not inherited by the
worker and the CLI neither starts a grader executable nor copies private tests
into the worker checkout. This is not a sandbox. The fixture evaluates inert
data only. For untrusted workers use a separate OS security boundary with no
access to the grader, reports, parent processes, credentials or private check.
Terminate the worker and descendants before snapshotting. If grading executable
code, build and run it in a separate disposable, resource-limited environment
without network or access to the trusted verdict channel; keep assertions on
the trusted side. Do not run candidate builds on the grader host. The protocol
itself does not supply that isolation. The fixture exercises Linux, not Windows.

### Optional Linux probe for new C# source

After building eval with .NET 11, run
`python3 -B tests/isolated-replay.py /absolute/path/to/clean-dotnet8`.
This is an offline deployment example, **not** automatic protection for
`eval replay`. It requires an unprivileged user on x86-64 Linux with Debian-style
library paths, Python 3, Git, dash, util-linux (`unshare` and `prlimit`),
Bubblewrap and permission to create private user, network, PID, IPC, UTS and
mount namespaces. Tested with util-linux 2.41.5, Bubblewrap 0.12.0 and a
dedicated .NET 8.0.428 installation with a single .NET 8 reference pack.
Use a clean, credential-free SDK and system libraries on a dedicated runner.
If isolation is unavailable the test fails; it never falls back to host execution.

The fixture runs a namespace and resource-limit preflight, then calls the real
replay CLI with a trusted fake worker. It qualifies a historical toy conversion
and rejects a third, incorrect C# implementation despite a zero worker exit.
The grading parent sends only fixed C# sources, a data-only driver, the candidate
source bytes and bounded input values into each fresh namespace. The child can
see the input values and driver, but not the expected outputs, verdict pipes,
host home, repository or model credentials. The parent compares the returned
observations. The child has a private loopback-only network, a 128 MiB scratch
mount, read-only source and runtime mounts, and no inherited environment.
Roslyn compiles the bytes directly; there is no restore, MSBuild project,
candidate-selected command, or shared build cache.

The helper limits output to 4 KiB, wall time to 40 seconds, CPU to 25 seconds
and virtual address space to 4 GiB per process. Setup, compilation, timeout and
runtime errors abort the check; they are not behavioral results. These are
**not** aggregate cgroup limits or a VM. This tests benign patches, not hostile
multi-tenant workloads. The real agent still needs separate confinement from
the trusted parent. This example does not launch or isolate a signed-in worker,
and the narrow C# probe is not a substitute for a full project build.

## Pinning the benchmark model

Pass `--model gpt-6-luna` to `eval start` or `eval replay` with either backend.
This sends one literal `--model` argument to the selected CLI. Eval never retries
with a default. Leaving it out preserves the backend's existing defaults.
An explicit pin does not guarantee the server ran that model.

`modelEvidence` distinguishes the requested ID, observed IDs, and evidence status.
The Copilot adapter reads `assistant.usage.data.model` when the CLI emits it, not
the model's own prose or the session's selected setting. A match means all
reported usage IDs matched, not a server attestation that every call was observed.
The ordinary [Codex exec JSONL schema](https://github.com/openai/codex/blob/main/codex-rs/exec/src/exec_events.rs)
reports token usage, not the identity of the serving model, so the Codex
adapter currently reports `not_observed` even for a requested pin. For a pinned
replay, missing or mismatched evidence makes the attempt `ungraded` and stops
further attempts. `start` returns nonzero in that case, while still returning a
report. An acceptance check can pass independently of model evidence.

**No-prompt preflight:** Run `codex login status` and inspect `/model` and `/status`
in the local signed-in Codex CLI. In Copilot CLI, inspect `/model` and `/limits`
without entering a task. Neither picker proves runtime identity. Stop if the
account does not offer the requested model; do not substitute.

Eval requests process termination after five minutes per worker. This and
`--runs 1` bound intended run time and count, not token spend or dollars.
GitHub documents a [per-session soft limit](https://docs.github.com/en/copilot/how-tos/copilot-cli/use-copilot-cli/set-session-limit)
for Copilot's `--max-ai-credits` (minimum 30 credits, possible overshoot). See
the Copilot trial options below. Codex's
[usage dashboard and `/status`](https://learn.chatgpt.com/docs/pricing) report
account limits, not an eval spending limit. No hard spend cap is implemented.

Run `python3 -B tests/model-pin.py` after building .NET 11 to verify forwarding,
default preservation and evidence gating with fake workers. It sends no prompts
to a remote model.

### Copilot trial controls (optional)

For a single replay with an explicitly selected model, the **replay options**
are `--backend copilot --model gpt-6-luna --runs 1 --copilot-soft-credits 30 --save-copilot-usage`.
Before launching any worker, eval checks that the chosen Copilot executable's
`--help` advertises its required options. The child receives
`--max-ai-credits 30` and a local `--usage-output-file` path. The requested
limit applies **to each session**, not the whole series. GitHub's documented
minimum is 30 credits and the current response can overshoot; the [session
limit](https://docs.github.com/en/copilot/how-tos/copilot-cli/use-copilot-cli/set-session-limit)
is not an account spending gate. The supported flags were confirmed in
Copilot CLI 1.0.121 help without a prompt or auth request.

When requested, the raw JSON usage file is kept with the local report if
present and valid. Review before sharing. It is useful for diagnosing per-model
usage, but does not attest a served model, an allowance, account settings, or
billing. The event-derived `modelEvidence` is separate. Missing or malformed
requested usage leaves the attempt ungraded and ends the series. With neither
option, replay behaves as before. Both options are rejected for Codex.

**No-inference runner check:** On Linux, build with .NET 11 and run
`python3 -B tests/copilot-controls.py` and
`python3 -B tests/isolated-replay.py /absolute/path/to/clean-dotnet8`.
The first uses a fake CLI. The second requires actual isolation and fails
without falling back. A passing fixture certifies only this offline probe on
that host, not a safe authenticated worker. Windows and WSL2 were not tested.
For WSL2, confirm the distribution is version 2 with `wsl.exe --list --verbose`
and run both checks inside the distribution with Linux binaries and a repo
on the Linux filesystem, not via a Windows executable or mounted Windows
checkout. Windows sign-in should not be assumed to carry into WSL2. Before a
real trial, separately verify the intended runner's worker confinement and
[account-level overage control](https://docs.github.com/en/copilot/concepts/billing-and-usage/individuals/billing)
with included allowance remaining.

## Telemetry and the JSON report

Follow the data through the entry point, worker process, and backend parser:

1. `Program.cs` validates the command, reads the prompt and writes one JSON report.
2. `WorkerProcess.cs` starts the selected worker, records each stdout line to the raw trace, and forwards the line to the parser. Stderr goes to a separate diagnostic file. For each run, it also installs passive tool hooks in the disposable worker context and routes their minimized observations to a separate local capture directory outside that checkout.
3. `CopilotTelemetry.cs` joins Copilot CLI stream events by `data.toolCallId`. `CodexTelemetry.cs` reads Codex CLI JSONL item events and joins observed starts and completions by `item.id`. Both implement `IWorkerTelemetry`. `ToolHookCapture.cs` is a separate hook source; it never merges hook events with CLI events.
4. `EvalReport.cs` defines the JSON contract for each source's telemetry, coverage status, counts, and tool calls.

- `telemetry.toolCalls[]`: one entry per observed call ID, with tool name, known path arguments, any event timestamps, and start and completion flags. `success: null` means the stream did not report a boolean completion outcome.
- `telemetry.eventCounts`, `malformedLines`, `uncorrelatedToolEvents`, and `duplicateToolEvents`: counts to help interpret the capture.
- `tracePath` and `stderrPath`: local files for deeper inspection. Commands, full arguments and tool result bodies are not copied into `telemetry.toolCalls`.
- `toolHooks`: separate callback observations (`SessionStart`/`SessionEnd`, pre-tool, post-tool, and post-tool-failure where supported). Hook values are treated as untrusted: tool labels are reduced to coarse categories and Codex call IDs are one-way hashed. No hook input arguments, results, prompts, paths, cwd, session IDs, or agent attribution are saved. Copilot hooks do not promise a call ID, so their hook events are not paired. Native stream events and hook events are intentionally not deduplicated. `PostToolUse` is a neutral callback observation, not a success verdict.
- `toolHooks.lifecycleStatus` says whether lifecycle callbacks were observed (`observed`, `partial`, or `unconfirmed`); it does not certify tool-event coverage. `coverageStatus` is also explicit and becomes `partial` for malformed payloads, uncorrelated events, unmatched correlated starts, or instrumentation/cleanup warnings. Neither status claims complete coverage. An unconfirmed source can mean unsupported hooks, blocked collector writes, setup failure, or incomplete evidence. It is not proof that no tool was used. Existing stdout telemetry remains visible independently.
- Copilot's temporary repository hook config is created with a unique filename only after checking that `.github` and `.github/hooks` are ordinary directories, not symlinks/reparse points. Newly created empty directories are removed after the worker. If cleanup fails, the report carries a generic instrumentation warning and the workspace should be inspected before reuse; existing user files are not removed.

Event shapes follow [GitHub's Copilot hooks reference](https://docs.github.com/en/copilot/reference/hooks-reference), [Copilot CLI hooks guide](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/use-hooks), and [Codex hooks documentation](https://learn.chatgpt.com/docs/hooks). Codex reports observed command, file-change, MCP and web-search items through its native stream. Its file-change events can be completion-only, and the report does not infer file reads from command strings or invent timestamps or success values. Hooks and native streams have different coverage and are never assumed to be equivalent; a shell event is not a filesystem audit. Hook callbacks add measurable overhead, so reported callback timestamps are not exact tool execution timing.

Successful process exit is not a correctness verdict. The `start` command does not execute acceptance checks, record every filesystem access, or rank subagents. It does not enable blanket Copilot tool permissions. Keep acceptance checks separate from the worker prompt when adding grading.

Run `bash tests/smoke.sh` on a Unix-like runner with the .NET 11 SDK. It uses fake Copilot and Codex executables and makes no model requests. This does not prove live event coverage for an installed CLI version. Hook failures are passive and must never change tool permission, arguments, or results; sandboxed runners may be unable to write the external capture directory, in which case hook coverage stays unconfirmed rather than broadening the worker's filesystem permissions.
