# ADR 008: Passive tool-hook observations

**Status:** proposed in this stacked draft PR  
**Date:** 2026-12-31

## Context

The evaluator currently sees the backend's structured CLI output. That is useful
but it is not a complete trace of an agent's tool activity. Codex CLI JSONL can
omit tool actions that do not appear as supported items, and a provider's event
stream is not an OS-level filesystem audit. The benchmark needs a second,
clearly labelled source that listens at the harness boundary and can show when a
tool was about to run and when its hook callback ran afterward.

Codex and Copilot expose different hook payloads and failure events. Codex's
documented `tool_use_id` may correlate callbacks; Copilot hook payloads do not
promise a corresponding ID. Hook callbacks also add overhead and may be unable
to write to a destination outside a worker's sandbox.

## Decision

1. Keep each backend's native CLI telemetry unchanged and separately reported.
2. Install per-run passive `PreToolUse` and `PostToolUse` hooks for Codex, and
   `preToolUse`, `postToolUse`, and `postToolUseFailure` hooks for
   Copilot. Add session start/end receipts to distinguish a loaded-and-finished
   hook lifecycle from an absent or interrupted one.
3. Hook handlers return no stdout and exit successfully. They do not block,
   approve, deny, rewrite, or inject context for any tool call.
4. Persist only hook event name, a coarse allowlisted tool category, a
   one-way hash of the documented Codex `tool_use_id` when supplied, and local
   callback-receipt time. Do not persist
   arguments, results, paths, prompts, cwd, session IDs, or agent attribution.
5. Keep the hook capture in a per-run temporary location outside the worker
   checkout. Preserve existing CLI streams as separate sources; do not dedupe
   across sources or infer that an unobserved event did not happen.
6. Report lifecycle observation separately from event coverage. Both lifecycle
   receipts mean `lifecycleStatus=observed`, not complete coverage. Malformed
   payloads, uncorrelated events, unmatched starts, and instrumentation errors
   make `coverageStatus=partial`; otherwise coverage is `observed` only when
   lifecycle receipts were observed, or `unconfirmed` when they were not.
   `PostToolUse` is a neutral callback, not a success verdict. If the sandbox
   blocks capture, leave coverage unconfirmed and do not broaden sandbox
   permissions or silently move raw records into the worker checkout.
7. Treat callback timing as instrumentation, not exact execution duration.
   Codex's hook source can correlate on `tool_use_id`; Copilot callbacks remain
   event records without pairing unless a future documented field provides an
   ID. Never correlate by tool name, arguments, or guessed ordering.

## Consequences

The report can expose tool-boundary behavior that is absent from a CLI event
stream, while preserving the distinction between what each source actually
observed. Tool arguments and outputs are intentionally unavailable to the hook
report. Copilot hook coverage may be incomplete in sandboxed runs, and Codex
coverage remains limited to tools that emit hook events. A missing hook record
is not evidence of no tool call. Live coverage must be checked against pinned
CLI versions before using hook observations as a scored benchmark input.

## Acceptance criteria

- Both backends receive per-run hook config without changing the user's global
  CLI home, authentication, approvals, sandbox, or tool permissions.
- Fake-worker fixtures show session-start/end receipts and pre/post/failure
  callbacks are captured into the report separately from native telemetry.
- A Codex fixture with a `tool_use_id` correlates only those matching hook
  callbacks. Missing IDs remain explicitly uncorrelated; Copilot has no inferred
  IDs. No cross-source deduplication occurs.
- Hook input containing a sentinel argument, result, path, or secret does not
  place that sentinel in the normalized hook report or console output.
- Oversized and malformed input, and an unavailable capture sink, all return
  success with empty stdout and do not block or rewrite a worker tool call.
- If Copilot's `.github/hooks` path is missing, temporary directories created
  for the hook are removed after the worker. Existing symlink/reparse paths are
  rejected without writing through them. Cleanup failure is surfaced as a
  generic instrumentation warning and does not mask the worker result.
- Missing, malformed, or sandbox-blocked hook output remains `unconfirmed` or
  `partial`; it is never reported as zero tool use or successful coverage.
- A pre-hook emits no permission decision and a post-hook emits no modified
  result/context. Fake worker invocation remains unchanged apart from per-run
  config injection.
- Offline build and smoke tests pass. A live run documents actual supported
  events and overhead before hook data is used for evaluation scores.

## References

- [Codex hooks](https://learn.chatgpt.com/docs/hooks)
- [Copilot hooks reference](https://docs.github.com/en/copilot/reference/hooks-reference)
- [Using hooks with Copilot CLI](https://docs.github.com/en/copilot/how-tos/copilot-cli/customize-copilot/use-hooks)
