# AGENTS.md

This file provides guidance to agents when working with code in this repository.

## Repository status
- The repository was empty when inspected; there is no project, source, configuration, test suite, or assistant rule set to infer established conventions from.
- The user's supplied file-monitoring GUI specification is a target, not an implementation. Treat every product detail below as unimplemented until code verifies it.
- Requested target: Windows x64, .NET 10 `net10.0-windows`, `WinExe`, Eto.Forms 2.9.0+ with Eto.Platform.Windows. Eto.Forms/Eto.Drawing are required UI APIs; direct `System.Windows.Forms` calls are prohibited.
- No build, lint, test, single-test, or run command is available yet. Do not invent commands; add verified commands when project configuration and tests exist.
- No repository-specific code style, import ordering, formatting configuration, error-handling pattern, or test framework has been discovered. Follow a convention only once established by project files/configuration.
- Product goal: recursively watch a selected directory and convert changed files to a graphic format in real time. Converter format/selection and configuration behavior are not specified; do not assume them.
- Portability goal: keep UI and business logic independent of Windows-specific controls to permit future GTK/Linux and Cocoa/macOS backends; Windows is the v1 target.

## Unimplemented UI and behavior requirements
- Main window: title shows the watched root path, retaining its trailing characters when truncated; default size 700x450, resizable, centered on screen.
- Use a two-row `TableLayout`: 10px outer padding, 8px spacing; expanding read-only multiline log area above and fixed-height bottom controls with Close aligned right.
- Log area: monospace 10pt, no wrapping, horizontal and vertical scrolling, automatically scroll to newest entry. Each line uses `[HH:mm:ss] <message>`.
- Background log writes must dispatch through `Application.Instance.AsyncInvoke`; retain at most 1,000 lines and discard oldest entries beyond the limit.
- Close button text is «Закрыть» and calls `Application.Instance.Quit()`.
