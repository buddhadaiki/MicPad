using System.Windows;
using MicPad.Install;

namespace MicPad;

public partial class App : Application
{
    private Mutex? _singleInstance;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Elevated helper mode: MicPad re-launches itself with "runas" to install or remove the APO.
        if (e.Args.Length >= 1 && (e.Args[0] == "--install" || e.Args[0] == "--uninstall"))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = RunInstaller(e.Args);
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

        _singleInstance = new Mutex(true, @"Local\MicPadSingleInstance", out bool first);
        if (!first)
        {
            MessageBox.Show("O MicPad já está aberto.", "MicPad", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var window = new MainWindow();
        MainWindow = window;
        window.Show();
    }

    private static int RunInstaller(string[] args)
    {
        try
        {
            if (args[0] == "--install")
            {
                if (args.Length < 2) throw new ArgumentException("Faltou o ID do microfone.");
                ApoInstaller.Install(args[1]);
            }
            else
            {
                ApoInstaller.Uninstall();
            }
            return 0;
        }
        catch (Exception ex)
        {
            ApoInstaller.Log($"ERRO: {ex}");
            MessageBox.Show($"{ex.Message}\n\nLog: {ApoInstaller.LogPath}", "MicPad: instalação",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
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
        bool windowUp = MainWindow is { IsLoaded: true };
        MessageBox.Show($"Algo deu errado no MicPad:\n\n{ex?.Message}\n\nDetalhes em {CrashLogPath}", "MicPad",
            MessageBoxButton.OK, MessageBoxImage.Error);
        if (!windowUp && !fatal) Shutdown(1);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
