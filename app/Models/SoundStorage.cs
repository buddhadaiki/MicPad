using System.Runtime.InteropServices;

namespace MicPad.Models;

/// <summary>
/// MicPad keeps its own copy of every sound in %APPDATA%\MicPad\sons, so the original
/// files can be moved or deleted. Copies of sounds removed from the app go to the Recycle Bin.
/// </summary>
public static class SoundStorage
{
    private const string PartialSuffix = ".part";
    private static readonly HashSet<string> CleanedDirs = new(StringComparer.OrdinalIgnoreCase);

    public static string Dir => System.IO.Path.Combine(LibraryStore.DataDir, "sons");

    /// <summary>Whether the path is inside the library folder; false for an empty or invalid path.</summary>
    public static bool IsInLibrary(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string root = System.IO.Path.GetFullPath(Dir).TrimEnd('\\') + "\\";
            return System.IO.Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes copies left half-written (*.part) by an import that was interrupted.
    /// Runs once per library folder; <see cref="Import"/> calls it before its first copy.
    /// </summary>
    public static void CleanupPartials()
    {
        string dir = System.IO.Path.GetFullPath(Dir);
        lock (CleanedDirs)
        {
            if (!CleanedDirs.Add(dir)) return;
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string part in Directory.EnumerateFiles(dir, "*" + PartialSuffix))
                {
                    try
                    {
                        File.Delete(part);
                    }
                    catch
                    {
                        // Still in use; it is tried again on the next start.
                    }
                }
            }
            catch
            {
                // Cleaning up is a convenience.
            }
        }
    }

    // Recycling runs in the background, one file at a time, while an import may hand out the
    // very same copy (same content imported again). The gate makes "is this copy free?" and
    // "send it to the bin" one step against Import, and a copy that Import handed out stays
    // claimed until the caller has put it in the library (or given up on it) and calls Release.
    private static readonly object RecycleGate = new();
    private static readonly Dictionary<string, int> Claims = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Copies a file into the library and returns the copy's path (files already inside are kept
    /// as they are). The copy is claimed: it cannot be recycled until <see cref="Release"/>.
    /// </summary>
    public static string Import(string source)
    {
        lock (RecycleGate)
        {
            string path = ImportCore(source);
            lock (Claims) Claims[path] = Claims.GetValueOrDefault(path) + 1;
            return path;
        }
    }

    /// <summary>
    /// Ends the claim <see cref="Import"/> took; call once per path it returned. Takes only the
    /// claims lock, never the gate: the UI thread calls it, and Recycle holds the gate while it
    /// asks the UI thread whether a copy is in use.
    /// </summary>
    public static void Release(string path)
    {
        lock (Claims)
        {
            if (!Claims.TryGetValue(path, out int n)) return;
            if (n <= 1) Claims.Remove(path);
            else Claims[path] = n - 1;
        }
    }

    private static string ImportCore(string source)
    {
        string full = System.IO.Path.GetFullPath(source);
        if (IsInLibrary(full)) return full;
        CleanupPartials();
        Directory.CreateDirectory(Dir);

        string name = System.IO.Path.GetFileNameWithoutExtension(full);
        string ext = System.IO.Path.GetExtension(full);
        for (int n = 1; ; n++)
        {
            string target = System.IO.Path.Combine(Dir, n == 1 ? name + ext : $"{name} ({n}){ext}");
            if (File.Exists(target))
            {
                if (SameContent(full, target)) return target; // same sound imported before
                continue;
            }
            // Copy under a temporary name and rename at the end, so an interrupted copy
            // never sits in the library under its final name.
            string partial = target + PartialSuffix;
            FileStream output;
            try
            {
                output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException) when (File.Exists(partial))
            {
                continue; // another import is copying to this name right now
            }
            try
            {
                using (output)
                using (var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    input.CopyTo(output);
                }
                File.Move(partial, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target))
            {
                // Another import took this name in the meantime; try the next one.
                TryDelete(partial);
            }
            catch
            {
                TryDelete(partial);
                throw;
            }
        }
    }

    /// <summary>
    /// Sends a library copy to the Recycle Bin, unless an import has it claimed or
    /// <paramref name="stillUsed"/> says a sound uses it now (asked right before, under the same
    /// gate as Import). Files outside the library are never touched.
    /// </summary>
    public static void Recycle(string path, Func<string, bool> stillUsed)
    {
        lock (RecycleGate)
        {
            try
            {
                if (!IsInLibrary(path) || !File.Exists(path)) return;
                lock (Claims)
                {
                    if (Claims.ContainsKey(path)) return;
                }
                if (stillUsed(path)) return;
                SendToRecycleBin(path);
            }
            catch
            {
                // Leaving a stray copy behind is harmless.
            }
        }
    }

    /// <summary>How a copy leaves the library: the shell's Recycle Bin. Tests swap it (never the user's bin).</summary>
    internal static Action<string> SendToRecycleBin = ShellRecycle;

    private static void ShellRecycle(string path)
    {
        // SHFileOperation with every UI flag off: this runs on the thread pool, where a shell
        // dialog would have no owner window and could hide behind MicPad.
        var op = new ShFileOpStruct
        {
            wFunc = FoDelete,
            pFrom = System.IO.Path.GetFullPath(path) + "\0\0",
            fFlags = FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent,
        };
        SHFileOperationW(ref op);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Removed on the next start.
        }
    }

    private static bool SameContent(string a, string b)
    {
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);
        if (fa.Length != fb.Length) return false;
        const int Block = 1 << 16;
        using var sa = fa.OpenRead();
        using var sb = fb.OpenRead();
        var ba = new byte[Block];
        var bb = new byte[Block];
        int ra;
        while ((ra = sa.ReadAtLeast(ba, Block, throwOnEndOfStream: false)) > 0)
        {
            int rb = sb.ReadAtLeast(bb, Block, throwOnEndOfStream: false);
            if (ra != rb || !ba.AsSpan(0, ra).SequenceEqual(bb.AsSpan(0, rb))) return false;
        }
        return true;
    }

    // ---- Shell interop ----------------------------------------------------------
    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref ShFileOpStruct operation);
}
