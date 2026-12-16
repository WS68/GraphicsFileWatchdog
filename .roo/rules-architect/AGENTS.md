# Architect Mode Constraints

These are approved product requirements, not existing architecture discovered in code.

- Deliver Windows x64 first on `net10.0-windows`; use Eto.Forms/Eto.Drawing abstraction and keep application logic independent of the platform backend to enable future GTK and Cocoa implementations.
- Do not use direct `System.Windows.Forms` APIs in application code. The Windows-specific Eto backend package is compatible with this constraint.
- Separate recursive file watching/conversion concerns from UI presentation. The specification does not select converter formats, configuration strategy, or event deduplication/failure policy; resolve those explicitly before designing them as fixed behavior.
- Treat logging as a bounded UI projection: background producers dispatch through `Application.Instance.AsyncInvoke`; timestamp lines; cap retained output at 1,000 entries.
- UI targets: resizable 980x450 form centered on the primary screen's working area when shown; path-derived title retaining trailing characters if truncated; padded two-row layout with expanding read-only log and fixed lower-right Close control.
- Keep acceptance requirements measurable: warning-free target build, GUI-only launch, responsive real-time logs, selectable/copyable text, proportional resize, and correct Close behavior.
