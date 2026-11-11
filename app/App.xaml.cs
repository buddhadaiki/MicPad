using System.Runtime.InteropServices;
using System.Windows;
using MicPad.Install;

namespace MicPad;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Elevated helper mode (--install / --uninstall / --update [--quiet]): see InstallerCommand.
        if (InstallerCommand.IsHelperMode(e.Args))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = InstallerCommand.Run(e.Args);
            Environment.ExitCode = code; // WPF's generated Main is void
            Shutdown(code);
            return;
        }

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            ReportCrash(args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => ReportCrash(args.ExceptionObject as Exception, fatal: true);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogCrash(args.Exception);
            args.SetObserved();
        };

        // The installer looks for this mutex by name: keep it.
        _singleInstance = new Mutex(true, @"Local\MicPadSingleInstance", out bool first);
        // Opening MicPad again brings the running window to the front instead of a second copy.
        _activate = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        if (!first)
        {
            AllowSetForegroundWindow(AsfwAny); // Let the running copy take the foreground.
            _activate.Set();
            Shutdown(0);
            return;
        }
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activate,
            (_, _) => Dispatcher.BeginInvoke(BringWindowToFront), null, Timeout.Infinite, executeOnlyOnce: false);

        SessionEnding += (_, _) =>
        {
            SessionIsEnding = true;
            SaveLibrary();
        };

        MainWindow window;
        try
        {
            window = new MainWindow();
        }
        catch (Models.LibraryUnavailableException ex)
        {
            // library.json exists but is held by another program. Close without touching it:
            // _window stays null, so SaveLibrary (OnExit, SessionEnding) has nothing to save.
            MessageBox.Show(ex.Message, "MicPad", MessageBoxButton.OK, MessageBoxImage.Warning);
            Environment.ExitCode = 1; // WPF's generated Main is void
            Shutdown(1);
            return;
        }
        _window = window;
        MainWindow = window;
        window.Show();
    }

    private const string ActivateEventName = @"Local\MicPadActivate";
    private const int AsfwAny = -1;
    private EventWaitHandle? _activate;
    private RegisteredWaitHandle? _activateWait;
    private MainWindow? _window;
    private static int _crashBoxOpen;

    /// <summary>True once Windows is logging off or shutting down: no questions on close.</summary>
    internal static bool SessionIsEnding { get; private set; }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private void BringWindowToFront()
    {
        if (_window is not { IsLoaded: true } window) return;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
    }

    /// <summary>Final save (log off, exit). Idempotent; a failure goes to the crash log.</summary>
    private void SaveLibrary()
    {
        try
        {
            if (_window?.SaveLibrary() is { } error) LogCrash(new IOException($"Não consegui salvar a biblioteca: {error}"));
        }
        catch (Exception ex)
        {
            LogCrash(ex);
        }
    }

    private static string CrashLogPath => Path.Combine(Models.LibraryStore.DataDir, "crash.log");

    private static void LogCrash(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Models.LibraryStore.DataDir);
            File.AppendAllText(CrashLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch
        {
            // Nothing else we can do.
        }
    }

    private void ReportCrash(Exception? ex, bool fatal = false)
    {
        LogCrash(ex);
        if (Dispatcher.CheckAccess())
        {
            ShowCrashBox(ex, fatal);
            return;
        }
        // AppDomain.UnhandledException arrives on the thread that failed, where MainWindow and
        // MessageBox cannot be used. Ask the UI thread; the process ends when this returns.
        try
        {
            Dispatcher.Invoke(() => ShowCrashBox(ex, fatal), System.Windows.Threading.DispatcherPriority.Send,
                CancellationToken.None, TimeSpan.FromSeconds(5));
        }
        catch
        {
            // The UI thread is stuck or gone: the log above is all we can do.
        }
    }

    private void ShowCrashBox(Exception? ex, bool fatal)
    {
        // The box runs its own message loop and timers keep ticking: an error that repeats on
        // every tick would stack boxes forever. One at a time; the rest only go to the log.
        if (Interlocked.Exchange(ref _crashBoxOpen, 1) == 1) return;
        try
        {
            bool windowUp = MainWindow is { IsLoaded: true };
            MessageBox.Show($"Algo deu errado no MicPad:\n\n{ex?.Message}\n\nDetalhes em {CrashLogPath}", "MicPad",
                MessageBoxButton.OK, MessageBoxImage.Error);
            if (!windowUp && !fatal) Shutdown(1);
        }
        finally
        {
            Interlocked.Exchange(ref _crashBoxOpen, 0);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        SaveLibrary();
        _activateWait?.Unregister(null);
        _activate?.Dispose();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
