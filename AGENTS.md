# SynmerScript

SynmerScript is the next-generation scripting language for SynmerEngine. This repository contains its WebAssembly (Wasm) compiler, built with Roslyn and Binaryen.

## Design goals

- Use a subset of C# and reuse Roslyn so C# developers can work with familiar syntax and diagnostics.
- Compile game scripts and third-party mods to Wasm for fast, sandboxed execution.
- Use C-compatible layouts for supported plain old data (POD) types so the host can read script data directly from Wasm memory without copying it.

## Coding standards

- Follow the existing naming conventions and code style.
- Consider algorithmic complexity, especially when searching collections. Check whether an existing lookup structure can answer the query directly. Small, bounded scans are acceptable. Do not add a data structure solely to eliminate such a scan.
- Before adding defensive checks, trace the call path and identify the invariants that callers or earlier stages already establish. Validate external input at the appropriate boundary and preserve those invariants downstream. Avoid duplicate validation and checks for conditions that cannot occur at that point.
- Prefer direct implementations that use existing project abstractions. Introduce helpers or abstractions only when they solve a concrete problem in the task.
- Before finishing, review the changed code in its calling context for redundant validation, avoidable scans, duplicated state, unnecessary conversions, and unused code.

## Documentation and comments

Technical documentation describes the current implementation and its public contracts. Write for a reader who has not seen the development conversation.

- Write documentation only in `docs/agent_docs/` unless the user explicitly authorizes another location.
- Do not modify `AGENTS.md` unless the user explicitly requests it.
- When a design changes, rewrite the affected explanation around the resulting design. Remove stale names, superseded mechanisms, and duplicate explanations.
- Avoid defining the current design by denying an abandoned or hypothetical alternative. Phrases such as "no longer," "instead of the old implementation," "removed X," and "does not use Y" usually belong in change history.
- Keep negative statements when they define a meaningful contract, such as invalid inputs, unsupported operations, pointer lifetime restrictions, or observable failure and cleanup behavior. Explain the consequences for the caller.
- Keep implementation descriptions separate from future work. Label unfinished features explicitly and avoid presenting planned behavior as available.
- Preserve the language of the document being edited. Use exact API names and verify examples, links, call order, and return types.
- Comments should explain intent, invariants, or non-obvious constraints. Avoid narrating the edit or repeating the surrounding code.

## Testing

- You may write and run tests while modifying code.
- Place tests you create on your own in `tmp/`, local correctness tests requested by the user in `local/`, and public tests requested by the user in `tests/`.
- Before finishing, remove all test-related content you created during the task unless the user explicitly asks you to keep it. This includes test code, scripts, fixtures, configurations, generated outputs, and temporary changes to the build for testing. Preserve pre-existing tests and user-authored changes.
