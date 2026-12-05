using System.Security.Cryptography;

namespace MicPad.Install;

/// <summary>
/// Compares the registered effect DLL with the one that ships with the app. The status bar asks
/// every second, so the SHA-256 comparison is cached on path + size + modification time of both files.
/// </summary>
public static class ApoDllCheck
{
    private static readonly object Gate = new();
    private static string? _cacheKey;
    private static bool _cacheResult;

    /// <summary>
    /// True when the registered DLL is not <paramref name="expectedPath"/> or its content differs
    /// from <paramref name="bundledPath"/>. False when there is no bundled DLL to compare with,
    /// when the registered file does not exist, or on any read error.
    /// </summary>
    public static bool IsOutdated(string registeredPath, string expectedPath, string bundledPath)
    {
        try
        {
            var bundled = new FileInfo(bundledPath);
            if (!bundled.Exists) return false;
            if (!SamePath(registeredPath, expectedPath)) return true;
            var registered = new FileInfo(Normalize(registeredPath));
            if (!registered.Exists) return false;
            if (registered.Length != bundled.Length) return true;

            string key = string.Join("|", registered.FullName, registered.Length, registered.LastWriteTimeUtc.Ticks,
                bundled.FullName, bundled.Length, bundled.LastWriteTimeUtc.Ticks);
            lock (Gate)
            {
                if (_cacheKey == key) return _cacheResult;
            }
            bool outdated = !SameContent(registered.FullName, bundled.FullName);
            lock (Gate)
            {
                _cacheKey = key;
                _cacheResult = outdated;
            }
            return outdated;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Same bytes (SHA-256). Opens with full sharing: audiodg may have the DLL loaded.</summary>
    public static bool SameContent(string a, string b) => Hash(a).AsSpan().SequenceEqual(Hash(b));

    /// <summary>
    /// Same file name, whatever the letter case, quotes or environment variables. Text that is
    /// not a path (empty: an InprocServer32 key without its value) is no path's equal.
    /// </summary>
    public static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string Normalize(string path) =>
        Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')))
            .TrimEnd(Path.DirectorySeparatorChar);

    private static byte[] Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(stream);
    }
}
