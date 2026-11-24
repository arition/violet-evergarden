---
name: cleanup
description: End-to-end codebase cleanup, naming improvement, deduplication, refactoring, optimization, and file/folder reorganization. Use when the user asks to clean up code, improve readability, rename variables/functions/classes/files/folders, update or prune comments, remove dead or duplicate/bloat code, refactor and optimize logic, or reorganize project directory structure.
---

# Codebase Cleanup

Autonomously clean up, rename, deduplicate, refactor, optimize, and reorganize code so the codebase is accurate, cohesive, lean, and immediately understandable to humans—while preserving exact runtime behavior.

## Reference Guides

Load these bundled references as needed during execution:
- `references/naming-and-comments.md` — Naming standards across variables, functions, classes, files, and folders, plus rules for pruning vs. rewriting comments.
- `references/reorg-playbook.md` — Directory structure principles, splitting/merging modules, breaking circular dependencies, and the zero-breakage file/folder move checklist.

## Operating Mode: Autonomous End-to-End Execution

Execute the full cleanup workflow directly without stopping to ask permission for routine renames, dead-code removal, deduplication, refactoring, or internal file/folder moves:
1. **Establish baseline first**: Discover project conventions, build/lint/typecheck/test commands, and run baseline checks before editing.
2. **Preserve behavior**: Every external input, output, side effect, error contract, and framework convention must keep working identically unless the user explicitly requested a behavior or breaking public-API change.
3. **Separate structural moves from logic edits internally**: Complete and verify file/folder moves and renames in clean steps so any regression is trivial to isolate and fix immediately.
4. **Leave zero broken references**: Update every import, export, mock path, test, config, script, and doc reference before finishing.

## Cleanup Scope (Six Pillars)

### 1. Dead Code & Bloat Removal
Do this **first** so you never waste effort renaming or moving dead code:
- Delete unused imports, variables, parameters, private helpers, unreferenced types/interfaces, and orphan files.
- Remove commented-out code blocks, leftover debug logs, obsolete feature flags, and unreachable branches.
- Collapse pass-through wrappers, single-implementation speculative abstractions, redundant type casts, and no-op boilerplate.
- Prune unused dependencies or stale config entries only when verified unused across all scripts, configs, and runtime entry points.

### 2. File & Folder Reorganization
Read `references/reorg-playbook.md` before moving files or directories:
- Rename vague or inconsistent files and folders (`utils2`, `misc`, `helpers`, `temp`, `new`) to reflect their exact domain responsibility and match repository casing conventions.
- Move misplaced files so cohesive domain/feature code lives together instead of sprawling across catch-all folders.
- Split multi-responsibility "god files" along clean seams; merge fragmented micro-files that add indirection without value.
- Break circular dependencies and remove unnecessary `index` barrel chains.
- Respect framework-mandated paths (e.g., Next.js `app/`, Go packages, Cargo targets, `package.json` `exports`/`bin`). Use `git mv` when git-tracked, update all static/dynamic imports, path aliases, test mocks, and configs, and delete empty directories left behind.

### 3. Accurate, Human-Readable Naming
Read `references/naming-and-comments.md` and audit names at every level:
- **Variables & constants**: Replace generic (`data`, `val`, `temp`, `obj`, `res`, `arr`) and cryptic (`usr`, `cfg`, `proc`) names with specific domain nouns; include units where helpful (`retryDelayMs`, `maxUploadBytes`).
- **Booleans**: Use clear predicate prefixes (`is*`, `has*`, `can*`, `should*`).
- **Functions & methods**: Use honest `verb + noun` names that reflect actual behavior and side effects (never name a mutating or network-writing function `get*`).
- **Classes & types**: Name after concrete domain roles rather than `Manager`, `Processor`, `Helper`, or `*Data` / `*Info`.
- **Consistent domain vocabulary**: Enforce one term per concept across the touched scope instead of mixing synonyms (`user` vs `account` vs `member`).

### 4. Comment Hygiene & Accuracy
- **Delete** comments that merely narrate what the code already says, commented-out code, stale TODOs, and inline changelog noise.
- **Fix** outdated docstrings, JSDoc/TSDoc types, parameter names, and misleading comments that drifted from actual code behavior.
- **Keep or write** concise comments strictly for **why**: non-obvious business invariants, protocol/platform quirks, concurrency/ordering constraints, and deliberate performance trade-offs.
- Prefer extracting a well-named function or variable over keeping a `// --- Step 2: ... ---` section comment.

### 5. Deduplication & Structural Refactoring
- Extract genuinely duplicated business logic into a single well-named function or module (avoid premature abstraction when two blocks only look superficially similar and evolve for different reasons).
- Flatten deep nesting (3+ levels) using guard clauses and early returns.
- Replace dense nested ternaries, magic numbers/strings, and boolean flag parameters (`run(true, false)`) with named constants, lookup maps, discriminated unions, or clear options objects.
- Decompose long, multi-purpose functions into focused helpers at a consistent level of abstraction.

### 6. Code & Runtime Optimization
Optimize idiomatic clarity and obvious algorithmic/runtime waste without sacrificing readability:
- Replace accidental $O(n^2)$ lookups (e.g., `.find()` / `.includes()` inside loops) with `Map` / `Set` lookups.
- Eliminate redundant allocations, repeated parsing/serialization, duplicate I/O calls, or sequential `await` calls that are independent and safe to parallelize (`Promise.all`).
- Use modern, idiomatic language constructs (e.g., optional chaining, nullish coalescing, comprehensions, standard library utilities) that match the project's target runtime.
- Do not introduce obscure micro-optimizations that make code harder to maintain unless profiling or hot-path requirements justify them.

## Execution Workflow

### Step 1: Discover & Baseline
1. Inspect repository structure, language/tooling configs (`package.json`, `tsconfig.json`, `pyproject.toml`, `Cargo.toml`, `go.mod`, linter/formatter configs, `AGENTS.md`/`CLAUDE.md`).
2. Determine scope: if the user named specific files/folders/modules, focus there (plus all call sites affected by renames/moves); if asked to clean up the whole repo or project, cover the full codebase systematically.
3. Run existing typecheck, linter, and test suite to establish a known baseline.

### Step 2: Audit & Sequence
Scan the target scope and order work from coarse to fine so later passes stay clean:
1. **Prune dead code & bloat**
2. **Reorganize folders & files** (splits, merges, moves, file/folder renames + import/config updates)
3. **Deduplicate, refactor & optimize** module internals
4. **Rename symbols** (classes, functions, types, variables, constants) across declarations and references
5. **Clean up & update comments / docs**

For large codebases, execute module-by-module or pass-by-pass, running fast checks (`tsc`, linter, targeted tests) after each structural step. Use scripted/AST-aware search-and-replace when updating large numbers of call sites rather than error-prone manual edits.

### Step 3: Verify & Self-Review
Before finishing, run the full verification checklist:
- [ ] Typecheck, build, linter, and formatter pass with zero new errors or warnings.
- [ ] Full test suite passes (update test file locations, import paths, mock strings, and symbol names where refactored—never weaken assertions to make broken refactors pass).
- [ ] Search for leftover references to old file paths, old symbol names, unused imports, and empty directories (`git status` / grep check).
- [ ] Review `git diff` to confirm behavior is preserved, project conventions are respected, and every change improves clarity, structure, or efficiency.

### Step 4: Report Concisely
Summarize the cleanup grouped by impact:
- **Structure & Moves**: Files/folders moved, renamed, split, or merged.
- **Removed Bloat**: Dead files, unused exports/helpers, duplicate code consolidated.
- **Naming & Comments**: Key symbol renames and comment updates.
- **Refactoring & Optimization**: Complexity reductions and performance improvements.
- **Verification**: Exact build/lint/test commands run and their results.
