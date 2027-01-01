# Subagent brief templates

Every subagent starts with a fresh context and cannot see the parent's conversation history. Include concrete file paths, OpenSpec context paths, scope boundaries, and verification commands in every brief.

## 1. Purely backend implementation (`floway/gpt-6.3-astra`)

Launch parameters:

- `agent`: `"worker"`
- `model`: `"floway/gpt-6.3-astra"`
- `label`: `"Implement task <id>"` (keep to 2-4 words)
- `options`: `{ skill: "context7-mcp, humanizer" }`

Brief structure:

```text
Goal: Implement OpenSpec task <task-number>: <exact task description>

Repository cwd: <repo-root>
OpenSpec change: <change-name>

Read first:
- AGENTS.md
- <relevant proposal.md, design.md, and spec.md paths from contextFiles>
- <existing source files or directories in this seam>

Scope and boundaries:
- Implement only what task <task-number> requires.
- Do NOT edit <tasks.md path> checkboxes and do NOT run git commit.
- Before using any library, framework, SDK, or CLI API, check official docs via Context7 (fall back to web search if unavailable).
- Reuse existing helpers where appropriate instead of duplicating logic.
- Add clear doc comments on modules, types, enums, traits/interfaces, and functions, plus concise why-comments on non-obvious logic, following the `humanizer` skill.
- Write behavior- and output-focused tests; do not assert private state or implementation details.

Validation required before returning:
- Run formatting, build/typecheck, linter, and relevant unit/integration tests for touched backend/infrastructure packages.

Escalation:
- If the spec has a contradiction, missing decision, or requires out-of-scope changes, use `contact_supervisor` with `reason: "need_decision"` or stop and report the blocker clearly without guessing.
```

## 2. Frontend-involved implementation (`floway/claude-opus-5-5`)

Launch parameters:

- `agent`: `"worker"`
- `model`: `"floway/claude-opus-5-5"`
- `label`: `"Implement UI task <id>"`
- `options`: `{ skill: "context7-mcp, humanizer, vue, vue-router-best-practices, vue-testing-best-practices, web-design-guidelines, ui-animation, modern-web-guidance" }`

Brief structure:

```text
Goal: Implement OpenSpec task <task-number>: <exact task description>

Repository cwd: <repo-root>
OpenSpec change: <change-name>

Read first:
- AGENTS.md
- .agents/skills/vue/SKILL.md, .agents/skills/vue-testing-best-practices/SKILL.md, .agents/skills/vue-router-best-practices/SKILL.md, .agents/skills/web-design-guidelines/SKILL.md, .agents/skills/ui-animation/SKILL.md, and .agents/skills/modern-web-guidance/SKILL.md (load the ones matching the UI surfaces you touch)
- <relevant proposal.md, design.md, and spec.md paths from contextFiles>
- <existing frontend/backend files in this seam>

Scope and boundaries:
- Implement only what task <task-number> requires (including any coupled API/client wiring belonging to this task).
- Do NOT edit <tasks.md path> checkboxes and do NOT run git commit.
- Check Context7 first for library/framework docs (shadcn-vue, motion-v, Vue, WXT, etc.), and run `modern-web-guidance` first for HTML/CSS/client-side web APIs.
- Check shadcn-vue before building custom primitives; use `@/` imports for `src` files outside the same folder; use Tailwind CSS classes with flex/grid `gap` instead of margin; use `motion-v` where animations simplify UI transitions.
- Add docs/comments following the `humanizer` skill.
- Write behavior-focused tests; never assert CSS class names, inline styles, or internal component state.

Validation required before returning:
- Run formatter, linter (`oxlint` / `oxfmt`), typecheck/build, and behavior tests for all touched packages.

Escalation:
- If the spec is ambiguous or needs an unapproved UX/product decision, use `contact_supervisor` with `reason: "need_decision"` or stop and report the blocker.
```

## 3. Post-task cleanup (`gemini-4-carbon`)

Launch parameters:

- `agent`: `"worker"`
- `model`: `"gemini-4-carbon"` (or any configured `<provider>/gemini-4-carbon`)
- `label`: `"Clean task <id>"`
- `options`: `{ skill: "cleanup, humanizer" }`

Brief structure:

```text
Goal: Run the `cleanup` skill on the uncommitted changes produced for OpenSpec task <task-number> (<short task title>).

Repository cwd: <repo-root>

Read first:
- .agents/skills/cleanup/SKILL.md (and `references/naming-and-comments.md` / `references/reorg-playbook.md` as needed)
- .agents/skills/humanizer/SKILL.md
- AGENTS.md

Scope and boundaries:
- Inspect `git status --short` and `git diff HEAD` first.
- Clean up ONLY the files created or modified for task <task-number> (plus direct call sites if you rename or move a symbol/file introduced in these changes).
- Remove dead code/bloat, improve naming, deduplicate logic, refine structure, and ensure docs/comments stay accurate and natural per `humanizer`.
- Preserve exact runtime behavior, public contracts, and OpenSpec spec compliance.
- Do NOT edit OpenSpec `tasks.md` checkboxes and do NOT run `git commit` or leave staged index mismatches.

Validation required before returning:
- Run the project's formatter, linter, typecheck/build, and test suite across affected packages, confirming zero regressions or broken imports.
```
