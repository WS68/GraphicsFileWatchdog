# GraphicsFileWatchdog

GraphicsFileWatchdog watches a selected directory tree and runs user-configured programs for changed files whose extensions are mapped in `settings.json`. The converter and output format are user-selected; no converter is bundled.

## User documentation

- [Configuration and argument templates](docs/configuration-and-arguments.md) — global `settings.json`, nearest-per-directory `.gfwdog.json`, merge/disable rules, supported macros, EXE/CMD/BAT examples, and v1 argument limits.
- [Operation and guarantee boundaries](docs/operation-and-guarantees.md) — start-up, discovery, recovery, conversion order, diagnostics, failure boundaries, shutdown, and current limitations.

## Internal documentation

- [Application design requirements](docs/internal/application-design.md) — target platform, UI, logging, shutdown, and acceptance requirements.
- [Watch and conversion specification](docs/internal/watch-conversion-spec.md) — target contract for the watch and conversion behavior, including its v1 limitations.
- [Implementation plan and verification history](plans/task_plan.md) — task status and recorded evidence; this is the source of truth for progress and checks.

## Requirements

- Windows x64.
- To build or test: .NET 10 SDK and restored NuGet packages.
- To run the framework-dependent GUI application: .NET 10 Windows Desktop Runtime (x64).
- The application project targets `net10.0-windows`, `win-x64`, and `x64`, produces a GUI `WinExe` named `gfwdog`, uses Eto.Forms/Eto.Platform.Windows 2.9.0, and copies `settings.json` beside the application output.
- To perform conversions, install and configure the programs or scripts you choose. Their availability is not included or guaranteed by this application.

## Build and test

Run these commands from the repository root in a Windows command prompt or PowerShell. The following are the verified Release/win-x64 project commands; building the whole solution with a solution-level RID is not supported by this SDK (`NETSDK1134`).

```powershell
dotnet build src\GraphicsFileWatchdog.App\GraphicsFileWatchdog.App.csproj -c Release -r win-x64
dotnet build tests\GraphicsFileWatchdog.Tests\GraphicsFileWatchdog.Tests.csproj -c Release -r win-x64
dotnet build tests\EtoSmoke\GraphicsFileWatchdog.EtoSmoke.csproj -c Release -r win-x64
dotnet test tests\GraphicsFileWatchdog.Tests\GraphicsFileWatchdog.Tests.csproj -c Release -r win-x64
dotnet test tests\EtoSmoke\GraphicsFileWatchdog.EtoSmoke.csproj -c Release -r win-x64
```

The recorded P052 run on 2026-12-15 (Windows 11 Pro x64, .NET 10 SDK, Release/win-x64) reports all three project builds successful with zero warnings/errors, 217/217 core tests and 26/26 EtoSmoke tests passing ([P052](plans/task_plan.md)). The later accepted [P055](plans/task_plan.md) record reports 217/217 and 30/30 with its protocol's actual flags: the Core run used `--logger "console;verbosity=normal"` (and a repeat used `--no-build --no-restore --logger "console;verbosity=normal"`), while the EtoSmoke run used `--no-build --no-restore --logger "console;verbosity=normal"`; the test-project builds in that session used `-p:NuGetAudit=false` because an attempt without it failed only with the environmental `NU1900` error (nuget.org unreachable). That flag is not part of the standard commands above. Historical P032/P036 results—including the recorded 149/149 core and 19/19 EtoSmoke passes and intermittent failures—and later intermittent failures recorded in the plan (for example P050, P053, P054, and P055) remain historical; a successful rerun does not establish a cause or fix. P055's added layout test is automated EtoSmoke coverage, not a fresh manual GUI session.

## Run

Build the application first. Launch the built `gfwdog.exe` from `src\GraphicsFileWatchdog.App\bin\Release\net10.0-windows\win-x64\` (or its equivalent output directory). Put `settings.json` beside it; optionally put `.gfwdog.json` in the watched root and subdirectories, where each nearest local file replaces the parent's local layer and merges with global settings unless `ignoreGlobals` is true. Run with no argument to watch the process working directory, or pass one watched-directory argument; paths containing spaces must be quoted. Do not pass `-i` or `--initial-message`: those options were removed and now cause a startup error. After initial discovery and queue processing, a single best-effort `All files processed.` log message is always enabled. Use **Очистить** at the bottom left to clear the log immediately; monitoring continues and new messages appear normally. The error indicator is not reset. Use the window's **Закрыть** button or its close control to request shutdown. See [Start the application](docs/operation-and-guarantees.md#start-the-application) for operational details and limitations. The GUI has been launched and closed interactively; the README states the run procedure without guaranteeing a packaging/deployment format and refers to the linked operational guide for the implemented recovery, shutdown, and failure boundaries.

## Documentation checks

There is no configured documentation generator or documentation build target. A documentation build is therefore not applicable; do not infer one from the application build. Validate Markdown links and rendering with the repository's available Markdown previewer.

## License

This project is licensed under the [Apache License 2.0](LICENSE).
