using System.Windows;
using System.Windows.Threading;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.App;

public partial class App : Application
{
    public static AppDiagnosticsLog Diagnostics { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = System.Globalization.CultureInfo.InvariantCulture;

        var version = ReleaseUpdater.GetCurrentVersion().ToString(3);
        Diagnostics = new AppDiagnosticsLog(appVersion: version);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Diagnostics?.Info($"Session exiting (code {e.ApplicationExitCode}).");
        Diagnostics?.Dispose();
        base.OnExit(e);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        var crashPath = Diagnostics?.WriteCrashReport("WPF DispatcherUnhandledException", e.Exception);
        if (e.Exception is OutOfMemoryException or StackOverflowException)
        {
            return;
        }

        e.Handled = true;
        try
        {
            MessageBox.Show(
                $"Es ist ein unerwarteter UI-Fehler aufgetreten.\n\n" +
                $"Fehler: {e.Exception.GetType().Name}: {e.Exception.Message}\n\n" +
                $"Crash-Report gespeichert unter:\n{crashPath ?? "(konnte nicht geschrieben werden)"}",
                "SuperCalc — Fehlerprotokoll erstellt",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        catch
        {
            // Ignore secondary failures while reporting a crash.
        }
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception ?? new InvalidOperationException(e.ExceptionObject?.ToString() ?? "Unknown unhandled exception");
        Diagnostics?.WriteCrashReport($"AppDomain.UnhandledException (terminating={e.IsTerminating})", ex);
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Diagnostics?.WriteCrashReport("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }
}
