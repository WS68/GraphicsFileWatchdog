# Code Mode Guidance

- Read [`AGENTS.md`](../../AGENTS.md) before working. Internal design requirements are in [`docs/internal/application-design.md`](../../docs/internal/application-design.md), and the functional contract is in [`docs/internal/watch-conversion-spec.md`](../../docs/internal/watch-conversion-spec.md).
- Implement and review code against those documents; do not reintroduce design specifications into agent guidance.
- Derive build, test, formatting, and import conventions from repository project files and established code. Do not invent commands or conventions that project configuration does not establish.
- Keep user-facing documentation separate from internal design specifications and update references when moving files.
- Report only checks actually run and results actually observed; preserve historical failures and conditions.
