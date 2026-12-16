# AGENTS.md

This file provides guidance to agents when working with code in this repository.

## Repository status
- The repository now contains application, Core, and test projects. [`README.md`](README.md) is the user-documentation entry point; [`plans/task_plan.md`](plans/task_plan.md) records implementation status, verification evidence, and historical outcomes.
- The product goal is recursive directory monitoring and real-time conversion through user-configured programs. The user guides describe implemented behavior, including watcher recovery and the terminal monitoring-failed boundary, while [`plans/watch-conversion-spec.md`](plans/watch-conversion-spec.md) remains the target contract; do not claim unimplemented features as implemented.
- Target: Windows x64, .NET 10 `net10.0-windows`, `WinExe`, Eto.Forms/Eto.Platform.Windows 2.9.0. Use Eto.Forms and Eto.Drawing; direct `System.Windows.Forms` calls are prohibited.
- Verified project build/test commands and environment prerequisites are documented in [`README.md`](README.md); current recorded evidence is in P052 and P055 of [`plans/task_plan.md`](plans/task_plan.md), with P032 retained as historical evidence. Keep reports factual, preserve historical failures and conditions, and never describe allowlisted commands as executed without evidence. There is no configured documentation build.
- No repository-specific code style, import ordering, formatting configuration, error-handling pattern, or test framework has been discovered. Follow a convention only once established by project files/configuration.
- Product goal: recursively watch a selected directory and convert changed files to a graphic format in real time. Converter format/selection and configuration behavior are not specified; do not assume them.
- Portability goal: keep UI and business logic independent of Windows-specific controls to permit future GTK/Linux and Cocoa/macOS backends; Windows is the v1 target.

## Confirmed UI and behavior requirements
- Main window: title shows the watched root path, retaining its trailing characters when truncated; resizable client area 980x450 (700x450 widened by 40%) centered on the primary screen's working area when shown; application version 1.0.1 is declared as `<Version>` in the application project.
- Use a two-row `TableLayout`: 10px outer padding, 8px spacing; expanding read-only multiline log area above and a fixed-height bottom row with Close aligned right.
- Log area: monospace 10pt, no wrapping, horizontal and vertical scrolling, automatically scroll to newest entry. Each line uses `[HH:mm:ss] <message>`.
- Background log writes must dispatch through `Application.Instance.AsyncInvoke`; retain at most 1,000 lines and discard oldest entries beyond the limit.
- Close button text is «Закрыть»; both the button and the window-close action first start the coordinated shutdown (reject new commands, stop watcher and scans, cancel worker and discard pending work) and then quit the Eto application.
