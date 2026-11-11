using System.Text.Json;

namespace MicPad.Models;

public sealed class SoundEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";

    /// <summary>Where the sound was imported from (informational; the app plays <see cref="Path"/>).</summary>
    public string? SourcePath { get; set; }
}

public sealed class FolderEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public List<SoundEntry> Sounds { get; set; } = new();
}

public sealed class LibraryData
{
    public List<FolderEntry> Folders { get; set; } = new();
    public string? SelectedFolderId { get; set; }
    public string? MicDeviceId { get; set; }
    public double MicVolume { get; set; } = 0.7;
    public double PhoneVolume { get; set; } = 0.5;
    public bool MonitorEnabled { get; set; }
    public double MonitorVolume { get; set; } = 0.8;
}

/// <summary>Loads and saves the library as JSON in %APPDATA%\MicPad.</summary>
public static class LibraryStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>%APPDATA%\MicPad, or MICPAD_DATA_DIR when set (tests / portable use).</summary>
    public static string DataDir =>
        Environment.GetEnvironmentVariable("MICPAD_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicPad");

    private static string FilePath => Path.Combine(DataDir, "library.json");

    public static LibraryData Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var data = JsonSerializer.Deserialize<LibraryData>(File.ReadAllText(FilePath), Options);
                if (data != null) return data;
            }
        }
        catch
        {
            // A broken file falls back to defaults; the old copy is kept for recovery.
            try
            {
                File.Copy(FilePath, FilePath + ".bak", overwrite: true);
            }
            catch
            {
                // ignore
            }
        }
        return new LibraryData
        {
            Folders = { new FolderEntry { Name = "Memes" }, new FolderEntry { Name = "Músicas" }, new FolderEntry { Name = "Efeitos" } },
        };
    }

    public static void Save(LibraryData data)
    {
        Directory.CreateDirectory(DataDir);
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(data, Options));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
