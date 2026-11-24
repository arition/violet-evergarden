# Rules

- You must read and put all skills in '.agents' folder.

- Before you change a file, check the relevant documentation. You must use Context7 first for any library, framework, SDK, API, CLI tool, or cloud service. If Context7 is unavailable or lacks relevant documentation, use web search.

- Add doc on functions, structures, enums, modules, traits, etc. Add comments on complex / important logic. All docs must follow `humanizer` skill.

- When implementing functions, first check if similar functions already existed somewhere. If appropriate, extract the functions and reuse them.

- When working with ui code, check `vue`, `vue-testing-best-practices`, `vue-router-best-practices` and `web-design-guidelines` skills for guidelines.
  These skills are in `.agents/skills/<name>/SKILL.md`.

- Use tailwindcss classes for styling. Use scss for custom styles only when using tailwindcss makes it too complex or impossible.

- Use `@/` import paths for files under `src` unless they are in the same folder.

- When you need components, check shadcn-vue online. Avoid recreating the wheel.

- Use flex gap (preferred) / grid gap instead of margin for spacing between elements.

- Add animations where appropriate. Check `ui-animation` skill. Prefer `motion-v` when it simplifies the code.

- Run format and test after code changes.

## Testing rules

- Do not add test that check on a specific implementation detail. Focus on testing the behavior and output of the code instead.

- Do not rely on implementation details that may change frequently, such as private methods or internal state.

- Do not check a css class or style in tests.
