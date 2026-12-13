# Evaluator architecture decisions

Discussion record, 2026-12-13. These describe the proposed replay architecture, not features already implemented. See [issue #5](https://github.com/Torgremm/copilot-eval/issues/5) for the longer-term benchmark and [issue #4](https://github.com/Torgremm/copilot-eval/issues/4) for independent checks.

| ADR | Decision | Status |
| --- | --- | --- |
| 001 | Start with local, commit-addressed replay | Agreed direction |
| 002 | Qualify and freeze prompts before running workers | Agreed direction |
| 003 | Separate the runner from the diagnostic coordinator | Agreed direction |
| 004 | Measure paired runs and keep holdouts separate | Agreed direction |
| 005 | Scope instructions and skills by .NET solution | Proposed convention |
| 006 | Move to Azure DevOps only after the local loop works | Deferred |
| 007 | Record the rationale for skill changes without exposing holdouts | Agreed direction |

## ADR-001 · Local, commit-addressed replay

Start from a checkout on the developer's machine. Proposed surface: `copilot-eval replay <commit> --runs 3`, with an explicit base override. Resolve the commit once; use its first parent as the default starting state for squash commits and conventional merges, and require an explicit base for a root commit or a change spread over a rebased series. The completed commit/diff is a reference, not an exact-match answer. Do not expose it or future Git history to workers. Run trials in independent disposable workspaces, never in the developer's active working tree. Use the same backend and model within a skill comparison; Codex and Copilot can be separate cohorts.

## ADR-002 · Prepare and qualify cases separately

Use the commit title and body (and the ticket/PR description when available) to draft a requirements-only prompt. Remove solution clues that would not be available at the starting commit. In the local prototype preview the prompt before launching workers. Freeze the prompt, IDs, base/reference SHAs, solution scope and check definition together. A qualified behavior check fails on the base and passes on the reference. If automated case preparation cannot extract clear requirements, rule out leakage or validate the check, reject the case rather than grading it on diff resemblance. Without a qualified check, label a run diagnostic and ungraded. No fresh prompt generation inside an A/B comparison.

## ADR-003 · Deterministic execution, agent diagnosis

Ordinary code owns scheduling, isolation, timeouts, budgets, exit status, diff capture, independent checks and event ingestion. The read-only coordinator agent reviews the evidence for three runs and proposes a specific instruction/skill edit, citing run/span IDs, recurring versus isolated problems, alternatives and a prediction that can be measured. It does not apply edits. Start with a per-run timeline: timed tool spans, overlap, available completion/outcome, and gaps. Separate observed timings from estimates; do not call gaps model thinking or infer a file read from a shell event. Use structured traces where available; keep raw traces and case data private and out of workers' access when not needed. Outcome grades come from checks, not the coordinator's confidence.

## ADR-004 · Same case on both sides, separate holdouts

Baseline and candidate are **instruction/skill revisions**, not two different historical PRs. Run both on the same historical case with the same prompt, base, model/backend, permissions, budgets and checks. Three repeated runs help diagnose a pattern but do not prove an edit generalizes. Evaluate the proposed edit on cases that the coordinator did not see while proposing it, across more than one task family if available. If a holdout informs a revision, move it into the diagnosis pool. Judge acceptance first, then wall time, cost and hands-on review/rework per accepted result. Report failures and inconclusive outcomes, not just averages.

Sample within a solution initially. Use changed-line count only as a rough sampling filter; 300 mechanical lines and 30 cross-project behavior changes are not equivalent. If balancing a pool, group by task type and breadth (affected projects/files, dependency or API changes, test scope), and strip generated/churn-only changes before using size. Never substitute matching by size for paired runs of the same case.

## ADR-005 · Solution-scoped instruction and skill bundles

Start with one explicit adjacent manifest per solution, e.g. `Payments.sln.agent.yml` beside `Payments.sln` or `Payments.slnx.agent.yml` beside `Payments.slnx`. The manifest names the instruction file and lists applicable skill IDs/paths. Pin the case to a solution explicitly; if scope is ambiguous, do not choose silently. Keep shared repo guidance separate from solution guidance; add project overrides only when distinct needs recur, not for every project up front. Resolve and log the selected paths and revisions. The evaluator loads this convention explicitly through each backend adapter; the sidecar is not assumed to be automatically discovered by Codex or Copilot. Define precedence and test which instruction bundle each backend actually received. Bundle variants must not change application source, the prompt, or the acceptance criteria.

## ADR-006 · CI deployment comes later

First prove the local loop with one known commit and real acceptance checks. Then move case preparation and scheduled evaluation into separate jobs: prepare and qualify cases ahead of time, sample one qualified case nightly with a recorded seed, and support pinning a case for manual reruns. Azure DevOps can schedule the job on an isolated worker, not on the Azure DevOps Server host. Keep limited credentials outside agent-generated code and avoid source-repo writes. Begin with a small fixed budget and keep these experiments out of required PR checks until they are reliable.

## ADR-007 · Skill change decision record

Use Git for the diff and the skill-change PR for a short, human-readable rationale. One record per proposed change, including rejected/reverted ones: paths and baseline/candidate revisions; observed friction with sanitized diagnosis run/span references; proposed rule and what improvement it predicts; independent acceptance, wall time and token/cost outcome from the same held-out case(s); decision (proposed, accepted, rejected, inconclusive, or reverted) and why. Record author/date and link the resulting PR and exact commit when available. The evaluator may draft the rationale; only actually observed results belong in the validation section.

Keep holdout IDs, prompts, expected results, raw traces and check files outside the worker checkout, visible only to the evaluator and authorized human. A directory name or an instruction to ignore it is not isolation. For public repos put only sanitized summaries and opaque references in PRs; store supporting reports privately. Correctness and patch scope gate acceptance, time/tokens/cost measure effort, traces explain differences. Do not give ungraded runs credit for correctness or promote a skill change based just on its diagnosis ticket.

PR template for a skill or instruction change:

- **Observed friction:** what happened, with run/span references that are safe to share.
- **Change + prediction:** one proposed rule, why it might help, and the expected effect.
- **Validation:** acceptance before/after on the same held-out case(s), measured time and usage, gaps; no holdout content.
- **Decision:** proposed / keep / reject / inconclusive / revert, and why.
