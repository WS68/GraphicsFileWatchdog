# Implementation and verification record

## Initial queue-idle message

Added the optional `-i` / `--initial-message` launch flag and a one-time best-effort `All files processed.` log notification after initial discovery and queue idleness, including empty trees. Failed conversions do not suppress it. The application version is now 1.0.3. See the operational guide for its limits.

### Verification on 2026-12-17

- The three documented Release/win-x64 application, Core test-project, and EtoSmoke test-project builds passed with zero warnings and errors.
- The first full Core test run reported 226 passed and one failed out of 227; the failure details were not captured in the available output. A subsequent targeted test build failed because a Core test `ProcessStub.exe` process (PID 9832, `--hang`) held its output file. Its path and command line were inspected, and the fixture process was terminated. A later full Core run passed 228/228; that rerun does not establish a cause for the initial failure.
- Targeted new-feature tests passed: 6/6 Core and 3/3 EtoSmoke.
- Full EtoSmoke runs reported a failure in `Connected_runtime_and_real_window_process_late_inputs_then_close_at_true_idle(useButton: False)` with a `TaskCanceledException` during process shutdown; a second run reported the same failure. The available output did not include a final suite summary. No cause or fix is asserted.
- Markdown preview/rendering validation was not run; there is no configured documentation build target.

## Current change: watched-root local converter configuration

Implemented a startup-only `.gfwdog.json` configuration layer in the watched root. The local layer is parsed first. Unless `ignoreGlobals` is `true`, the required global `settings.json` is loaded and merged; local definitions replace matching global mappings case-insensitively, and local `null` values disable mappings. Empty local and merged mappings are permitted. Configuration errors prevent startup and retain the failing file path in diagnostics. Converter working directory and relative executable resolution remain based on the application directory.

The application version was incremented from 1.0.1 to 1.0.2 for this functionality. Internal and user-facing configuration documentation were updated.

### Verification run on 2026-12-16

Environment: Windows 11 Pro x64, .NET SDK 10.0.303, Release/win-x64.

| Command | Result |
| --- | --- |
| `dotnet test tests\GraphicsFileWatchdog.Tests\GraphicsFileWatchdog.Tests.csproj -c Release -r win-x64` | Passed: 222/222. An initial invocation failed during build because a prior `ProcessStub.exe` test fixture (PID 37640, `--hang`) held the output file open; after confirming it was the fixture executable, it was terminated and the rerun passed. |
| `dotnet build src\GraphicsFileWatchdog.App\GraphicsFileWatchdog.App.csproj -c Release -r win-x64` | Passed: 0 warnings, 0 errors on rerun. First build exposed nullable warning-as-error CS8602 at `StartupComposition.cs`; fixed by asserting the validated launch context non-null. |
| `dotnet build tests\EtoSmoke\GraphicsFileWatchdog.EtoSmoke.csproj -c Release -r win-x64` | Passed: 0 warnings, 0 errors. |
| `dotnet test tests\EtoSmoke\GraphicsFileWatchdog.EtoSmoke.csproj -c Release -r win-x64` | Passed: 31/31. |
| `dotnet build tests\GraphicsFileWatchdog.Tests\GraphicsFileWatchdog.Tests.csproj -c Release -r win-x64` | Passed: 0 warnings, 0 errors. |

Markdown rendering/link validation was not run; the repository documents use of its available Markdown previewer and has no configured documentation build target.

## Historical verification

No prior `plans/task_plan.md` was present when this record was created. Historical test/build outcomes have not been reconstructed or inferred.
