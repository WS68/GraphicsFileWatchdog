# Code Mode Guidance

All requirements here are specification-derived and remain unimplemented; no source or code conventions exist yet.

- Implement the UI using Eto.Forms and Eto.Drawing only; do not call `System.Windows.Forms` directly, despite the requested Windows Forms-backed Eto platform package.
- Keep platform-independent UI/business logic separate from the Windows backend so GTK and Cocoa backends can be added later.
- Marshal every background log update through `Application.Instance.AsyncInvoke`; do not mutate UI controls from watcher/worker threads.
- Centralize log formatting and enforce the `[HH:mm:ss]` prefix and 1,000-line rolling limit; keep the displayed text and retained line count consistent when trimming.
- Preserve the specified expanding log / fixed bottom control layout, no-wrap scrolling, monospace 10pt text, and append auto-scroll behavior.
- Conversion details beyond real-time conversion of changed files to a graphic format are unspecified; avoid hard-coding an assumed format or converter policy.
- No build/test/lint commands or formatting/import conventions are established. Derive these from project files after scaffolding rather than documenting guesses.
