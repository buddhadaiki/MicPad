using System.Windows;

namespace MicPad.Install;

public enum InstallerAction
{
    Install,
    Uninstall,
    Update,
}

/// <summary>A parsed helper-mode command line. <see cref="Error"/> is set when it is invalid.</summary>
public sealed record InstallerRequest(InstallerAction? Action, string? DeviceId, bool Quiet, string? Error)
{
    public bool IsValid => Error == null && Action != null;
}

/// <summary>
/// The elevated helper mode, run by the app (via "runas") and by the Setup (already elevated):
///   MicPad.exe --install "&lt;mic id&gt;" [--quiet]
///   MicPad.exe --uninstall [--quiet]
///   MicPad.exe --update [--quiet]
/// --quiet: no window or message box on any path, only the log and the exit code.
/// Exit codes: 0 = done (including "nothing to do"), 1 = error, 2 = invalid arguments.
/// While it runs it holds the mutex <see cref="MutexName"/>, so the Setup can wait for it.
/// </summary>
public static class InstallerCommand
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitInvalidArguments = 2;

    public const string MutexName = @"Global\MicPadInstaller";

    /// <summary>How long to wait for another helper that is still running.</summary>
    public static readonly TimeSpan MutexWait = TimeSpan.FromMinutes(5);

    private const string Usage = "Uso: MicPad.exe --install \"<id do microfone>\" | --uninstall | --update  [--quiet]";

    /// <summary>True when the command line asks for the helper mode instead of the window.</summary>
    public static bool IsHelperMode(IReadOnlyList<string> args) =>
        args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase) ||
                      a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase) ||
                      a.Equals("--update", StringComparison.OrdinalIgnoreCase) ||
                      a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));

    public static InstallerRequest Parse(IReadOnlyList<string> args)
    {
        bool quiet = args.Any(a => a.Equals("--quiet", StringComparison.OrdinalIgnoreCase));
        InstallerAction? action = null;
        string? deviceId = null;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i];
            InstallerAction? found = arg.ToLowerInvariant() switch
            {
                "--install" => InstallerAction.Install,
                "--uninstall" => InstallerAction.Uninstall,
                "--update" => InstallerAction.Update,
                _ => null,
            };
            if (found != null)
            {
                if (action != null) return new InstallerRequest(null, null, quiet, "Só um comando por vez.");
                action = found;
                if (found == InstallerAction.Install)
                {
                    if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        return new InstallerRequest(null, null, quiet, "Faltou o ID do microfone.");
                    deviceId = args[++i];
                    if (!ApoInstaller.TryGetEndpointKey(deviceId, out _))
                        return new InstallerRequest(null, null, quiet, $"ID de microfone inválido: {deviceId}");
                }
            }
            else if (!arg.Equals("--quiet", StringComparison.OrdinalIgnoreCase))
            {
                return new InstallerRequest(null, null, quiet, $"Argumento desconhecido: {arg}");
            }
        }
        if (action == null) return new InstallerRequest(null, null, quiet, "Faltou o comando.");
        return new InstallerRequest(action, deviceId, quiet, null);
    }

    /// <summary>Runs the helper mode and returns the process exit code. Never throws.</summary>
    public static int Run(IReadOnlyList<string> args)
    {
        var request = Parse(args);
        if (!request.IsValid)
        {
            // Not logged: install.log may only be written after TrySecureDataDirs protected its folder.
            if (!request.Quiet) ShowError($"{request.Error}\n\n{Usage}");
            return ExitInvalidArguments;
        }

        Mutex? mutex = null;
        bool owned = false;
        try
        {
            mutex = new Mutex(false, MutexName);
            owned = Acquire(mutex, TimeSpan.Zero);
            bool waited = !owned;
            if (!owned)
            {
                owned = Acquire(mutex, MutexWait);
                if (!owned)
                    throw new InvalidOperationException("Outra instalação do MicPad continua em andamento. Tente de novo daqui a pouco.");
            }

            // Before anything is logged. A failure only turns the log off; a junction or link in
            // place of the folders stops --install and --update (not --uninstall).
            ApoInstaller.TrySecureDataDirs(unsafeIsFatal: request.Action != InstallerAction.Uninstall);
            ApoInstaller.Log($"MicPad {typeof(InstallerCommand).Assembly.GetName().Version}: {string.Join(" ", args)}" +
                             (waited ? " (esperou outra instalação terminar)" : ""));
            switch (request.Action)
            {
                case InstallerAction.Install:
                    ApoInstaller.Install(request.DeviceId!);
                    break;
                case InstallerAction.Uninstall:
                    ApoInstaller.Uninstall();
                    break;
                case InstallerAction.Update:
                    ApoInstaller.Update();
                    break;
            }
            return ExitOk;
        }
        catch (Exception ex)
        {
            ApoInstaller.Log($"ERRO: {ex}");
            if (!request.Quiet) ShowError($"{ex.Message}\n\nLog: {ApoInstaller.LogPath}");
            return ExitError;
        }
        finally
        {
            if (owned) mutex!.ReleaseMutex();
            mutex?.Dispose();
        }
    }

    private static bool Acquire(Mutex mutex, TimeSpan timeout)
    {
        try
        {
            return mutex.WaitOne(timeout);
        }
        catch (AbandonedMutexException)
        {
            // A previous helper died while holding it; the mutex is ours now.
            return true;
        }
    }

    private static void ShowError(string text) =>
        MessageBox.Show(text, "MicPad: instalação", MessageBoxButton.OK, MessageBoxImage.Error);
}
