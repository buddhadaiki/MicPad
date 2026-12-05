using System.IO;
using MicPad.Models;

namespace MicPad.Tests;

/// <summary>library.json must survive broken files, nulls and files held by other programs.</summary>
internal static class LibraryStoreTests
{
    public static void Run(Action<bool, string> check, string dir)
    {
        string? previous = Environment.GetEnvironmentVariable("MICPAD_DATA_DIR");
        Environment.SetEnvironmentVariable("MICPAD_DATA_DIR", dir);
        string file = Path.Combine(dir, "library.json");
        string backup = file + ".bak";
        try
        {
            Console.WriteLine("[library store: save keeps the previous version]");
            Fresh(dir);
            var data = new LibraryData { Folders = { new FolderEntry { Name = "Um" } } };
            LibraryStore.Save(data);
            data.Folders[0].Name = "Dois";
            LibraryStore.Save(data);
            check(File.ReadAllText(file).Contains("Dois") && File.ReadAllText(backup).Contains("Um"), "library.json is new, .bak is the previous save");
            check(!File.Exists(file + ".tmp"), "no .tmp left behind");

            var normal = LibraryStore.Load(out string? notice);
            check(normal.Folders[0].Name == "Dois" && notice == null, "a good file loads without any notice");

            Console.WriteLine("[library store: truncated file]");
            string good = File.ReadAllText(file);
            File.WriteAllText(file, good[..(good.Length / 2)]);
            var loaded = LibraryStore.Load(out notice);
            check(loaded.Folders.Count == 1 && loaded.Folders[0].Name == "Um", "recovered from library.json.bak");
            string? setAside = Directory.EnumerateFiles(dir, "library.json.corrompido-*").FirstOrDefault();
            check(setAside != null && File.ReadAllText(setAside) == good[..(good.Length / 2)], "broken file kept under another name");
            // The user has to know: the last change before the damage is not in the backup.
            check(notice != null && notice.Contains("cópia de segurança") && setAside != null && notice.Contains(setAside),
                $"the user is told it came from the backup, and where the broken file is ({notice})");

            Fresh(dir);
            File.WriteAllText(file, good[..(good.Length / 2)]);
            loaded = LibraryStore.Load(out notice);
            check(loaded.Folders.Count == 3 && loaded.Folders.All(f => f.Sounds.Count == 0), "no backup: default library");
            setAside = Directory.EnumerateFiles(dir, "library.json.corrompido-*").FirstOrDefault();
            check(setAside != null, "broken file kept even without a backup");
            check(notice != null && notice.Contains("padrão") && setAside != null && notice.Contains(setAside),
                $"the user is told the library started over, and where the old file is ({notice})");

            Console.WriteLine("[library store: nulls in valid JSON]");
            Fresh(dir);
            File.WriteAllText(file, "{\"Folders\":null}");
            loaded = LibraryStore.Load();
            check(loaded.Folders != null && loaded.Folders.Count == 0, "\"Folders\": null becomes an empty list");
            File.WriteAllText(file, "{\"Folders\":[{\"Id\":\"f\",\"Name\":\"x\",\"Sounds\":null},null," +
                "{\"Name\":null,\"Sounds\":[null,{\"Id\":\"s\",\"Name\":\"som\",\"Path\":null}]}]}");
            loaded = LibraryStore.Load();
            check(loaded.Folders.Count == 2 && loaded.Folders[0].Sounds.Count == 0, "\"Sounds\": null becomes an empty list, null folders dropped");
            check(loaded.Folders[1].Name == "" && loaded.Folders[1].Sounds.Count == 1 && loaded.Folders[1].Sounds[0].Path == "",
                "null sounds dropped, null text becomes empty");
            File.WriteAllText(file, "null");
            loaded = LibraryStore.Load();
            check(loaded.Folders.Count == 3, "a file holding just null counts as broken");

            Console.WriteLine("[library store: file held by another program]");
            Fresh(dir);
            LibraryStore.Save(new LibraryData { Folders = { new FolderEntry { Name = "Minha" } } });
            string before = File.ReadAllText(file);
            var filesBefore = Directory.GetFiles(dir).OrderBy(f => f).ToArray();
            Exception? error = null;
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                try
                {
                    LibraryStore.Load();
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            }
            check(error is LibraryUnavailableException && error.Message.Contains("em uso"),
                $"Load throws a clear error ({error?.GetType().Name}: {error?.Message.Split('\n')[0]})");
            check(Directory.GetFiles(dir).OrderBy(f => f).SequenceEqual(filesBefore) && File.ReadAllText(file) == before,
                "nothing was written or renamed");
            loaded = LibraryStore.Load();
            check(loaded.Folders.Count == 1 && loaded.Folders[0].Name == "Minha", "loads normally once the file is free");
        }
        finally
        {
            Environment.SetEnvironmentVariable("MICPAD_DATA_DIR", previous);
        }
    }

    private static void Fresh(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        Directory.CreateDirectory(dir);
    }
}
