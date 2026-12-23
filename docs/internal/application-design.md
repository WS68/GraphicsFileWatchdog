# Application design requirements

This document consolidates approved internal design requirements for GraphicsFileWatchdog. General repository rules and policies are in [the root guidance](../../AGENTS.md). The functional watch and conversion contract is in [the watch and conversion specification](watch-conversion-spec.md).

These requirements describe the target design and are not evidence that a feature is implemented. User-facing behavior is documented in [the user guides](../../README.md).

## Product and platform

- Product goal: recursively watch a selected directory and convert changed files to a graphic format in real time through user-configured programs.
- Windows x64 is the v1 target: .NET 10 `net10.0-windows`, `WinExe`, and Eto.Forms/Eto.Platform.Windows 2.9.0.
- Use Eto.Forms and Eto.Drawing only. Direct `System.Windows.Forms` calls are prohibited.
- Keep UI and business logic independent of Windows-specific controls and the platform backend so future GTK/Linux and Cocoa/macOS backends can be added.
- Separate recursive file watching and conversion concerns from UI presentation. Keep configuration validation, path/macro handling, file-state coordination, queue processing, process execution, and UI logging behind independent responsibilities.
- Isolate Windows command-interpreter launching, lock-error classification, and process-tree termination behind platform adapters. Use injectable clocks, filesystem probes, process runners, and log sinks for deterministic tests.
- Converter format, selection, and configuration behavior are defined by [the watch and conversion specification](watch-conversion-spec.md); do not hard-code an assumed format or converter policy outside that contract.

## Main window and layout

- The main window title shows the watched root path, retaining its trailing characters when truncated.
- The window is resizable with a 980x450 client area (700x450 widened by 40%) and is centered on the primary screen's working area when shown.
- Application version 1.0.6 is declared as `<Version>` in the application project.
- Use a two-row `TableLayout` with 10px outer padding and 8px spacing.
- The upper row contains an expanding read-only multiline log area. The fixed-height bottom row contains the Clear button aligned to the left, the error indicator, the application version label, and the Close button aligned to the right.
- The version label displays only the three-component application version (major.minor.build) from the assembly metadata, without a prefix, and is centered horizontally on the full client area. The error indicator must not displace the version label.
- The Clear button text is «Очистить». It immediately clears retained and displayed log lines without confirmation or an extra log entry; subsequent messages continue to appear. It does not reset the error indicator or affect monitoring.
- The Close button text is «Закрыть».

## UI and logging

- The log area uses monospace 10pt text, no wrapping, horizontal and vertical scrolling, and automatically scrolls to the newest entry.
- Each line uses the local-time prefix `[HH:mm:ss] <message>`.
- Centralize log formatting and enforce both the timestamp prefix and the 1,000-line rolling limit. Keep displayed text and retained line count consistent when trimming.
- Retain at most 1,000 entries and discard the oldest entries beyond the limit. Long or multiline diagnostic text must not bypass this limit.
- Marshal every background log update through `Application.Instance.AsyncInvoke`. Do not mutate UI controls from watcher or worker threads.
- Preserve selectable/copyable read-only text, the expanding log and fixed bottom control layout, no-wrap scrolling, monospace presentation, append auto-scroll, and responsive resizing.

## Shutdown

- Both the Close button and the normal window-close action converge on one application-lifetime shutdown coordinator and quit the Eto application.
- Shutdown first rejects new commands, stops the watcher and scans, cancels the worker, and discards pending work rather than waiting for the full backlog. If a converter is active, request termination of its process tree and observe or reap its exit.
- Complete coordinated asynchronous teardown before final application exit rather than leaving fire-and-forget cleanup that can be interrupted by process termination. Keep UI message processing responsive during teardown.
- Do not misreport cancellation as a successful conversion. Diagnose process-termination failures where possible; detached or escaped descendants cannot be guaranteed to terminate.
- UI shutdown must not deadlock waiting for a worker that is dispatching UI logs. Stop UI log dispatch once its lifetime ends.

The complete shutdown and failure boundaries are specified in [section 9 of the watch and conversion specification](watch-conversion-spec.md#9-shutdown-and-failure-boundaries).

## Acceptance targets

- Warning-free Windows x64 target build.
- GUI-only launch without a console window.
- Responsive real-time logs under rapid background events.
- Selectable/copyable log text; proportional resize; append auto-scroll; no-wrap horizontal and vertical scrolling; no more than 1,000 retained lines.
- Centered resizable 980x450 window with a path-derived title that preserves trailing characters when truncated, the required padding and spacing, and a right-aligned Close button.
- Correct Close button and window-close behavior through the coordinated shutdown path.
