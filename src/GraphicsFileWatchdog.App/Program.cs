using Eto.Drawing;
using Eto.Forms;
using GraphicsFileWatchdog.Core;

namespace GraphicsFileWatchdog.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var launchDirectory = Environment.CurrentDirectory;
        var applicationDirectory = AppContext.BaseDirectory;
        var preparation = StartupComposition.Prepare(args, launchDirectory, applicationDirectory,
            (application, watched) => ConverterConfiguration.Load(application, watched));
        var validLaunch = preparation.IsValid;
        var launch = preparation.Launch;
        var configuration = preparation.Configuration;
        var diagnostic = preparation.Diagnostic;

        using var application = new Application(Eto.Platforms.WinForms);
        var clock = new SystemClock();
        var log = new TimestampedLog(clock);
        ShutdownActions actions = ShutdownActions.Empty();
        Action<string>? reportFailure = null;
        var acceptMonitoringUi = 1;
        try
        {
            StartupComposition.TryStart(preparation, (validatedLaunch, validatedConfiguration) =>
                actions = ApplicationRuntime.Start(validatedLaunch, validatedConfiguration, log,
                    message =>
                    {
                        log.Write(message);
                        application.AsyncInvoke(() =>
                        {
                            if (Volatile.Read(ref acceptMonitoringUi) != 0)
                                reportFailure?.Invoke(message);
                        });
                    }, dispatchOnUi: action => application.AsyncInvoke(action)));
        }
        catch (Exception exception)
        {
            diagnostic = new StartupDiagnostic(StartupDiagnosticCode.InvalidWatchedRoot,
                $"Monitoring failed: {exception.Message}", launch!.WatchedRoot);
            log.Write(diagnostic.Message);
        }
        var runtimeActions = actions;
        actions = actions with
        {
            StopLogDispatch = () =>
            {
                Interlocked.Exchange(ref acceptMonitoringUi, 0);
                runtimeActions.StopLogDispatch();
            }
        };
        using var window = new MainWindow(log, validLaunch ? launch : null, diagnostic,
            action => application.AsyncInvoke(action), application.Quit,
            exception => log.Write($"Shutdown failed: {exception.Message}"), actions);
        reportFailure = window.ReportMonitoringFailure;
        application.Run(window);
    }
}

internal sealed class MainWindow : Form
{
    private const int MaximumTitleLength = 96;
    internal const int DefaultClientWidth = 980;
    internal const int DefaultClientHeight = 450;
    private readonly TextArea _logArea;
    private readonly Label _errorIndicator;
    private readonly Label _versionLabel;
    private readonly TableLayout _bottomRow;
    private readonly TimestampedLog _log;
    private readonly ShutdownCoordinator _shutdown;
    private readonly Action<Action> _dispatchOnUi;
    private readonly object _dispatchGate = new();
    private bool _acceptLogDispatch = true;
    private bool _allowClose;
    private Task? _shutdownTask;

    internal TextArea LogArea => _logArea;
    internal Button ClearButton { get; }
    internal Button CloseButton { get; }
    internal Label ErrorIndicator => _errorIndicator;
    internal Label VersionLabel => _versionLabel;
    internal TableLayout BottomRow => _bottomRow;
    internal static string ApplicationVersion
    {
        get
        {
            var version = typeof(MainWindow).Assembly.GetName().Version;
            return version is null
                ? "0.0.1"
                : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    public MainWindow(TimestampedLog log, LaunchContext? launch, StartupDiagnostic? diagnostic,
        Action<Action> dispatchOnUi, Action quit, Action<Exception>? reportShutdownFailure = null,
        ShutdownActions? shutdownActions = null)
    {
        _log = log;
        ArgumentNullException.ThrowIfNull(dispatchOnUi);
        ArgumentNullException.ThrowIfNull(quit);
        _dispatchOnUi = dispatchOnUi;
        Title = MakeWindowTitle(launch?.WatchedRoot);
        ClientSize = new Size(DefaultClientWidth, DefaultClientHeight);
        Resizable = true;
        Shown += (_, _) => CenterOnScreen();
        _logArea = new TextArea
        {
            ReadOnly = true,
            Wrap = false,
            Font = new Font(FontFamilies.Monospace, 10)
        };
        _errorIndicator = new Label { Text = diagnostic?.Message ?? string.Empty, Visible = diagnostic is not null, Wrap = WrapMode.None };
        _versionLabel = new Label { Text = ApplicationVersion, TextAlignment = TextAlignment.Center, Wrap = WrapMode.None };

        ClearButton = new Button { Text = "Очистить" };
        ClearButton.Click += (_, _) =>
        {
            _log.Clear();
            UpdateLogProjection();
        };
        CloseButton = new Button { Text = "Закрыть" };
        CloseButton.Click += (_, _) => BeginShutdown();
        var errorArea = new TableLayout
        {
            Rows =
            {
                new TableRow(
                    new TableCell(ClearButton, false),
                    new TableCell(_errorIndicator, true))
            }
        };
        var closeArea = new TableLayout
        {
            Rows =
            {
                new TableRow(
                    new TableCell(new Panel(), true),
                    new TableCell(CloseButton, false))
            }
        };
        _bottomRow = new TableLayout
        {
            Rows =
            {
                new TableRow(
                    new TableCell(errorArea, true),
                    new TableCell(_versionLabel, false),
                    new TableCell(closeArea, true))
            }
        };
        Content = new TableLayout
        {
            Padding = new Padding(10),
            Spacing = new Size(8, 8),
            Rows =
            {
                new TableRow(new TableCell(_logArea, true)) { ScaleHeight = true },
                new TableRow(new TableCell(_bottomRow, true))
            }
        };
        _log.Changed += OnLogChanged;
        Closing += (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            BeginShutdown();
        };
        Closed += (_, _) => StopLogDispatch();
        var actions = shutdownActions ?? ShutdownActions.Empty();
        _shutdown = new ShutdownCoordinator(actions.BeginShutdown, actions.StopWatcher, actions.StopScansAsync,
            actions.CancelWorker, actions.DiscardBacklog, actions.WorkerCompletion,
            () => { StopLogDispatch(); actions.StopLogDispatch(); },
            action => dispatchOnUi(() => { _allowClose = true; action(); }), quit, reportShutdownFailure);
        log.Write(diagnostic?.Message ?? $"Watching root: {launch!.WatchedRoot}");
    }

    private void CenterOnScreen()
    {
        var screen = Screen.PrimaryScreen;
        if (screen is null || Width <= 0 || Height <= 0)
        {
            return;
        }

        var area = screen.WorkingArea;
        Location = new Point((int)(area.X + (area.Width - Width) / 2),
            (int)(area.Y + (area.Height - Height) / 2));
    }

    internal void ReportMonitoringFailure(string message)
    {
        _errorIndicator.Text = message;
        _errorIndicator.Visible = true;
    }

    internal static string MakeWindowTitle(string? watchedRoot)
    {
        if (string.IsNullOrEmpty(watchedRoot))
        {
            return "GraphicsFileWatchdog";
        }

        return watchedRoot.Length <= MaximumTitleLength
            ? watchedRoot
            : "…" + watchedRoot[^ (MaximumTitleLength - 1)..];
    }

    private void OnLogChanged(string line)
    {
        _ = line;
        lock (_dispatchGate)
        {
            if (!_acceptLogDispatch)
            {
                return;
            }

            _dispatchOnUi(UpdateLogProjection);
        }
    }

    private void UpdateLogProjection()
    {
        lock (_dispatchGate)
        {
            if (!_acceptLogDispatch) return;
        }

        _logArea.Text = string.Join(Environment.NewLine, _log.Lines);
        _logArea.ScrollToEnd();
    }

    private void StopLogDispatch()
    {
        lock (_dispatchGate)
        {
            _acceptLogDispatch = false;
        }

        _log.Changed -= OnLogChanged;
    }

    private void BeginShutdown()
    {
        _shutdownTask ??= _shutdown.ShutdownAsync();
    }
}
