# AGENTS.md

This file provides general guidance and policies for agents working in this repository.

## Sources of truth

- User-facing documentation starts at [`README.md`](README.md).
- Internal design requirements are in [`docs/internal/application-design.md`](docs/internal/application-design.md) and the functional contract is in [`docs/internal/watch-conversion-spec.md`](docs/internal/watch-conversion-spec.md).
- Implementation status, verification evidence, and historical outcomes are recorded in [`plans/task_plan.md`](plans/task_plan.md).
- Mode-specific guidance is in [`.roo/rules-architect/AGENTS.md`](.roo/rules-architect/AGENTS.md), [`.roo/rules-code/AGENTS.md`](.roo/rules-code/AGENTS.md), [`.roo/rules-ask/AGENTS.md`](.roo/rules-ask/AGENTS.md), and [`.roo/rules-debug/AGENTS.md`](.roo/rules-debug/AGENTS.md).

## General policies

- The repository contains application, Core, and test projects. Read the relevant user guides, internal design documents, and recorded evidence before making architectural or behavioral claims.
- Internal design documents describe target requirements unless recorded evidence establishes implementation; do not claim unimplemented features as implemented. Keep user-facing documentation separate from internal design specifications.
- Verified build and test commands and environment prerequisites are documented in [`README.md`](README.md). Use those commands rather than guessing commands or flags.
- Keep reports factual. Preserve historical failures, conditions, and exceptions; never describe commands as executed without evidence. Successful reruns do not establish a cause or fix.
- Follow repository configuration and project conventions once established. Do not invent formatting rules, import ordering, error-handling patterns, or a test framework that project files and configuration do not establish.
- When adding new application functionality, automatically increment the last numeric component of the application version by 1. Do not increment the version for bug fixes, settings/configuration changes, or documentation updates alone.
- There is no configured documentation generator or documentation build target; do not infer one from the application build. Validate Markdown links and rendering with the repository's available Markdown previewer.
- Leave unrelated files and user changes untouched unless the task requires them. Keep documentation references relative and current when files move.
