---
name: openspec-apply-orchestrator
description: Orchestrates OpenSpec change implementation across subagents one task at a time. Routes purely backend tasks to floway/gpt-6.3-astra, tasks involving frontend to floway/claude-opus-5-5, runs the cleanup skill on current changes with gemini-4-carbon after each task, commits the completed task, and proceeds to the next task. Use when applying an OpenSpec change through orchestrated subagents or when asked to run the apply change orchestrator.
compatibility: Requires openspec CLI, git, and pi-subagents.
---

# OpenSpec apply change orchestrator

Apply an OpenSpec change one task at a time from the parent session. The parent owns OpenSpec state, model routing, checkbox updates, and Git commits. Subagents implement and clean up each task inside the shared repository checkout.

## Model and skill routing

Check `subagent({ action: "models" })` before launching. Pin `floway/` for GPT and Claude models, and allow any configured provider for Gemini models (pass bare `gemini-4-carbon` or a matching `<provider>/gemini-4-carbon` entry from the active registry):

| Stage | Condition | Agent | Model | Skills |
| --- | --- | --- | --- | --- |
| Implement | Purely backend, CLI, database, worker, container, or non-UI infrastructure | `worker` | `floway/gpt-6.3-astra` | `context7-mcp, humanizer` |
| Implement | Touches any frontend, web UI, browser extension UI, components, styles, routes, or client-side code (including full-stack tasks) | `worker` | `floway/claude-opus-5-5` | `context7-mcp, humanizer, vue, vue-router-best-practices, vue-testing-best-practices, web-design-guidelines, ui-animation, modern-web-guidance` |
| Cleanup | Every task after implementation passes | `worker` | `gemini-4-carbon` | `cleanup, humanizer` |

If `subagent({ action: "models" })` reports that one of these model IDs was renamed or is unavailable, stop and report the exact registry error instead of substituting another model silently.

## Preflight

1. Resolve store and OpenSpec root. If the user named an OpenSpec store, run `openspec store list --json` and keep `--store <id>` on every `openspec` command that reads specs or changes (`list`, `status`, `instructions`). Run `openspec list --json` (with `--store <id>` when set) and confirm `root` is non-null. If `root` is `null` or a store error is returned, stop before writing anything, report the CLI message, and ask how to proceed. Never run `openspec init` unless the user asks for it.
2. Check Git state. Run `git status --short` (or `git rev-parse --is-inside-work-tree`). Because each task ends with a commit, confirm the repository is initialized:
   - If `.git` does not exist, ask the user before running `git init` (or initialize it if the current task explicitly requires setting up repository version control).
   - If unrelated dirty changes exist before starting the loop, pause and ask the user whether to stash, commit, or include them so task commits stay isolated.
3. Select the change. Use the change name passed by the user, infer it from conversation context, or auto-select when `openspec list --json` shows a single active change. If multiple active changes exist, ask the user which one to run. Announce the selected change name.
4. Inspect schema and apply state. Run:
   ```bash
   openspec status --change "<name>" --json
   openspec instructions apply --change "<name>" --json
   ```
   - If `state` is `"blocked"`, show `missingArtifacts` and the CLI `instruction`, then stop.
   - If `state` is `"all_done"`, report that every tracked task is already complete and suggest verification before archiving.
5. Read planning context once in the parent. Read every path returned in `contextFiles` (such as `proposal.md`, `design.md`, `specs/**/*.md`, and `tasks.md`), plus `AGENTS.md`. Honor `context` as required input and `operationGuidance` as advisory input without copying either verbatim into source or planning files.

## Task loop

Process pending tasks in order, with one writer at a time in the repository working tree. Never run two mutation-capable subagents concurrently on the same checkout.

For each pending task (`done: false`):

### 1. Classify the task

Inspect the task description and matching spec or design sections:

- Frontend-involved (`floway/claude-opus-5-5`): work under web or extension UI directories (such as `src/web`, `src/extension`, `components/`, `pages/`, `views/`, `.vue`, `.tsx`, `.css`, `.scss`), browser DOM/storage/content scripts, client routing, UI tests, or mixed tasks that combine backend and frontend edits.
- Purely backend (`floway/gpt-6.3-astra`): server APIs, domain logic, database schemas and migrations, background workers, CLI/services, Docker/deployment manifests, or root workspace files with no UI surface.

Announce the current task (`N/M`), classification (`backend` or `frontend`), and target model before launching.

### 2. Run the implementation subagent

Launch a single `worker` child (or a two-step `subagent({ workflow: true, async: true })` script that chains implementation into cleanup for this single task; see the workflow option below). Keep `async: true` so background children load ambient MCP extensions such as Context7 and can reach `contact_supervisor` if blocked. Yield after launch and let native completion wake the parent session instead of polling or calling `bg_wait`.

Pass `references/subagent-briefs.md` patterns in the task prompt:

- Exact task ID and full description from `openspec instructions apply`.
- Repository `cwd` and relevant `contextFiles` paths to read first.
- Spec requirements, design decisions, and file boundaries for this task only.
- Explicit instruction not to edit `tasks.md` checkboxes and not to run `git commit` (the parent handles both after cleanup).
- Required project rules from `AGENTS.md`: check Context7 first (web search fallback), add docs and comments following `humanizer`, reuse existing helpers where appropriate, and run format, lint, typecheck, and behavior-focused tests.

When the implementation child returns:

- If `ok` is `false`, or the child reports a blocker, missing spec decision, or out-of-scope requirement, stop right away. Surface the issue to the user without running cleanup, marking the task complete, or committing.
- Inspect `git status --short` to confirm expected files changed.

### 3. Run the cleanup subagent on current changes

For every completed task, whether backend or frontend, launch `worker` with `model: "gemini-4-carbon"` (or any configured `<provider>/gemini-4-carbon` from `subagent({ action: "models" })`) and `options: { skill: "cleanup, humanizer" }`:

- Scope the cleanup to the current uncommitted changes (`git status --short` and `git diff HEAD`) plus direct call sites affected by any symbol or file rename within this task.
- Instruct the child to read `.agents/skills/cleanup/SKILL.md` (and its `references/` files when renaming or moving files) and `.agents/skills/humanizer/SKILL.md` before editing.
- Require the child to preserve runtime behavior and spec contracts, run the project's formatter, linter, and test suite, leave zero broken imports or staged index surprises, and avoid committing or touching OpenSpec checkboxes.

If the cleanup child fails validation or breaks tests, resume that child once with the failing output to repair the regression, or stop and report the failure to the user.

### Single-task workflow script option

When no parent inspection is needed between implementation and cleanup for a well-bounded task, you may run Steps 2 and 3 in one async workflow call (include the matching ```` ```js workflow ```` block in the same reply and call `subagent({ workflow: true, async: true, args: { ... } })`):

```js workflow
const impl = await runs.run("implement", {
  label: args.implLabel,
  agent: "worker",
  model: args.implModel,
  skill: args.implSkills,
  cwd: args.cwd,
  task: args.implBrief,
});
if (!impl.ok) {
  return { stage: "implement", ok: false, output: impl.output };
}

const clean = await runs.run("cleanup", {
  label: args.cleanupLabel,
  agent: "worker",
  model: args.cleanupModel ?? "gemini-4-carbon",
  skill: "cleanup, humanizer",
  cwd: args.cwd,
  task: args.cleanupBrief + "\n\nImplementation summary:\n" + impl.output,
});
return {
  stage: "done",
  ok: clean.ok,
  implementOutput: impl.output,
  cleanupOutput: clean.output,
};
```

### 4. Verify, mark OpenSpec task complete, and commit

After `gemini-4-carbon` finishes cleanup:

1. Verify worktree and checks. Confirm the formatter and test suite passed in the cleanup report, and run a host check if anything looks uncertain.
2. Update the OpenSpec checkbox. Read the task's `sourcePath` around `line` from `openspec instructions apply --change "<name>" --json`. If line numbers shifted, rerun `openspec instructions apply --change "<name>" --json` first. Change `- [ ]` to `- [x]` for that task only.
3. Confirm OpenSpec progress. Rerun `openspec instructions apply --change "<name>" --json` and verify `progress.complete` incremented by 1.
4. Commit current changes. Stage all task changes and the updated `tasks.md` checkbox, confirm no secrets, `.env` files, or subagent scratch artifacts are staged, and create a focused commit such as `feat(<scope>): <concise summary> (<task-id>)`. Confirm `git status --short` is clean.
5. Proceed to the next pending task. Repeat from Step 1 until `state: "all_done"` or a blocker requires user input.

## Guardrails

- Never mark a task `- [x]` or commit when implementation, cleanup, formatting, or tests failed or remain partial.
- Never silently narrow, defer, or alter spec behavior to make a task pass; pause and ask the user when specs and reality conflict.
- Keep one commit per task so any task can be inspected or reverted cleanly.
- Delete any temporary brief or scratch files before staging; never commit run artifacts to the repository root.
