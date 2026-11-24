# Reorganization & Safe Move Playbook

## Directory & Module Design Principles

1. **Follow existing project conventions first**:
   - Inspect framework routing/layout rules before moving anything (e.g., Next.js `app/`, Astro `pages/`, Go package layout, Cargo workspaces, Python package `__init__.py` exports). Never break framework-mandated file paths.
2. **Prefer domain/feature cohesion over junk-drawer layers**:
   - Group closely related modules that change together (e.g., `billing/invoice.ts`, `billing/invoice.test.ts`, `billing/tax-calculator.ts`) rather than scattering across giant top-level `helpers/`, `utils/`, `misc/`, `types/`, and `constants/` folders.
   - Keep `shared/` or `lib/` strictly for genuinely domain-agnostic primitives (HTTP client, logger, date formatting, math helpers).
3. **Right-size files**:
   - **Split** oversized multi-responsibility files ("god files") along clear responsibility seams so each file has one obvious purpose.
   - **Merge** tiny single-line pass-through files or fragmented micro-files when splitting them forces readers to jump across five files to read twenty lines of logic.
4. **Eliminate circular dependencies**:
   - Ensure dependency arrows flow in one direction: `entry/UI/routes -> domain/features -> shared primitives`.
   - Break cycles by extracting shared types/contracts or inverting a dependency rather than using lazy-import hacks.
5. **Clean up barrel files (`index.ts` / `__init__.py`)**:
   - Remove deep chains of `export *` barrels that obscure origins, cause circular imports, or bloat bundles. Keep clean entry-point exports only at true package or feature boundaries.

## Safe File / Folder Move Checklist

Execute every move or rename systematically so zero broken references remain:

1. **Map all dependents before moving**:
   - Search the entire workspace for:
     - Static imports / `require()` / `from ... import` / `#include` / `use`
     - Dynamic imports (`import(...)`, lazy loaders)
     - Path aliases (`@/...`, `~/...`, `tsconfig.json` `paths`, `package.json` `imports`/`exports`, `pyproject.toml`)
     - Test files, mocks (`vi.mock`, `jest.mock`, `unittest.mock.patch` string paths!), and fixtures
     - Build scripts, Dockerfiles, CI workflows, bundler configs, and documentation paths
2. **Preserve git history when inside a git repository**:
   - Prefer `git mv <old> <new>` when git tracks the file so history and rename detection stay intact.
3. **Update all references atomically**:
   - Rewrite relative and aliased import paths in both moved files (outbound imports) and importer files (inbound imports).
   - Update mock target strings in tests — string-based mocks silently break or mock the wrong module if missed.
   - Remove empty directories left behind after moving files.
4. **Check external / public entry points**:
   - For libraries, CLI bins, or exported packages (`package.json#exports`, `main`, `__all__`, public headers), preserve external entry points or re-export cleanly unless the user explicitly asked for a breaking public API change.
5. **Verify immediately**:
   - Run typecheck, linter, bundler/build, and test suite right after structural moves before starting the next cleanup pass.
