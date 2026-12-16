# Architect Mode Guidance

- Treat approved requirements in [`application-design.md`](../../docs/internal/application-design.md) as target constraints, not as architecture discovered in code.
- Design against the internal design requirements in [`application-design.md`](../../docs/internal/application-design.md) and the functional contract in [`watch-conversion-spec.md`](../../docs/internal/watch-conversion-spec.md).
- Keep proposed designs separated into explicit responsibilities and record platform boundaries before implementation.
- Do not resolve unspecified converter formats, configuration behavior, or failure policy by assumption; reference the relevant contract or mark the decision as open.
- Make acceptance requirements measurable and traceable to the internal contract and the user documentation.
- Check architectural claims against existing source and recorded verification evidence; distinguish target requirements from implemented behavior.
- Preserve repository policies from [`AGENTS.md`](../../AGENTS.md), including factual reporting and separation of user documentation from internal design specifications.
