# Debug Mode Guidance

- Read [`AGENTS.md`](../../AGENTS.md) before investigating. Internal design requirements are in [`docs/internal/application-design.md`](../../docs/internal/application-design.md), and the functional contract is in [`docs/internal/watch-conversion-spec.md`](../../docs/internal/watch-conversion-spec.md).
- Use verified commands and environment prerequisites from [`README.md`](../../README.md); do not claim checks or tools exist without evidence.
- Reproduce and diagnose failures against observable behavior, and preserve historical failure conditions and results in reports.
- Check acceptance and diagnostic targets against the internal design requirements rather than assuming they are implemented.
- Keep user-facing documentation separate from internal design specifications and update references when moving files.
