using Microsoft.VisualBasic.FileIO;

namespace MicPad.Models;

/// <summary>
/// MicPad keeps its own copy of every sound in %APPDATA%\MicPad\sons, so the original
/// files can be moved or deleted. Copies of sounds removed from the app go to the Recycle Bin.
/// </summary>
public static class SoundStorage
{
    public static string Dir => System.IO.Path.Combine(LibraryStore.DataDir, "sons");

    public static bool IsInLibrary(string path)
    {
        string root = System.IO.Path.GetFullPath(Dir).TrimEnd('\\') + "\\";
        return System.IO.Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Copies a file into the library and returns the copy's path (files already inside are kept as they are).</summary>
    public static string Import(string source)
    {
        string full = System.IO.Path.GetFullPath(source);
        if (IsInLibrary(full)) return full;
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
            try
            {
                File.Copy(full, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target))
            {
                // Another import took this name in the meantime; try the next one.
            }
        }
    }

    /// <summary>Sends a library copy to the Recycle Bin. Files outside the library are never touched.</summary>
    public static void Recycle(string path)
    {
        try
        {
            if (IsInLibrary(path) && File.Exists(path))
                FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
        }
        catch
        {
            // Leaving a stray copy behind is harmless.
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
}
