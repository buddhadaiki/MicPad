using System.Text;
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

/// <summary>
/// Thrown by <see cref="LibraryStore.Load"/> when library.json exists but cannot be read
/// (held by an antivirus, OneDrive, another program). The app must not start with an
/// empty library in that case, or the first save would overwrite the real one.
/// </summary>
public sealed class LibraryUnavailableException : IOException
{
    public LibraryUnavailableException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>Loads and saves the library as JSON in %APPDATA%\MicPad.</summary>
public static class LibraryStore
{
    private const int ReadAttempts = 6;
    private const int ReadRetryDelayMs = 250;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>%APPDATA%\MicPad, or MICPAD_DATA_DIR when set (tests / portable use).</summary>
    public static string DataDir =>
        Environment.GetEnvironmentVariable("MICPAD_DATA_DIR") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MicPad");

    private static string FilePath => Path.Combine(DataDir, "library.json");

    /// <summary>
    /// Reads the library. A file that cannot be parsed is set aside (renamed) and the last
    /// good copy (library.json.bak) is used instead; only when that also fails does the
    /// default library come back. A file that exists but cannot be read throws
    /// <see cref="LibraryUnavailableException"/> and nothing is written.
    /// </summary>
    public static LibraryData Load() => Load(out _);

    /// <summary>
    /// As <see cref="Load()"/>; <paramref name="notice"/> tells the user, in their words, when
    /// the library did not come from library.json as it was (null when it did).
    /// </summary>
    public static LibraryData Load(out string? notice)
    {
        notice = null;
        string file = FilePath;
        string backup = file + ".bak";

        string? text = ReadWithRetry(file);
        string? setAside = null;
        if (text != null)
        {
            if (TryParse(text) is { } data) return data;
            // Broken file: keep it under another name, so the next save cannot push it
            // over the good backup, then fall back to that backup.
            setAside = SetAside(file);
        }

        string? kept = setAside != null ? $" O arquivo danificado foi guardado em {setAside}." : "";
        string? backupText = ReadWithRetry(backup);
        if (backupText != null && TryParse(backupText) is { } recovered)
        {
            notice = text != null
                ? "Sua biblioteca de sons estava danificada e foi recuperada da cópia de segurança " +
                  "(a gravação anterior: a última mudança pode ter ficado de fora)." + kept
                : "O arquivo da biblioteca de sons não existia e ela foi recuperada da cópia de segurança.";
            return recovered;
        }

        if (text != null)
            notice = "Sua biblioteca de sons estava danificada e não havia cópia de segurança boa: " +
                     "o MicPad começou com a biblioteca padrão. Os sons copiados continuam na pasta sons." + kept;
        return new LibraryData
        {
            Folders = { new FolderEntry { Name = "Memes" }, new FolderEntry { Name = "Músicas" }, new FolderEntry { Name = "Efeitos" } },
        };
    }

    public static void Save(LibraryData data)
    {
        Directory.CreateDirectory(DataDir);
        string file = FilePath;
        string tmp = file + ".tmp";
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(data, Options);
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(json);
            stream.Flush(flushToDisk: true);
        }
        // File.Replace keeps the previous version as .bak, so the backup is always the
        // last file that was written completely.
        if (File.Exists(file))
            File.Replace(tmp, file, file + ".bak", ignoreMetadataErrors: true);
        else
            File.Move(tmp, file);
    }

    /// <summary>The file's text, or null when it does not exist. Transient read errors are retried.</summary>
    private static string? ReadWithRetry(string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= ReadAttempts)
                    throw new LibraryUnavailableException(
                        "Não consegui ler sua biblioteca de sons (o arquivo está em uso por outro programa). " +
                        $"Feche o MicPad e tente de novo.\n\n{path}\n{ex.Message}", ex);
                Thread.Sleep(ReadRetryDelayMs);
            }
        }
    }

    private static LibraryData? TryParse(string text)
    {
        try
        {
            var data = JsonSerializer.Deserialize<LibraryData>(text, Options);
            return data == null ? null : Normalize(data);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Valid JSON can still carry nulls where the app expects lists or text.</summary>
    private static LibraryData Normalize(LibraryData data)
    {
        data.Folders ??= new List<FolderEntry>();
        data.Folders.RemoveAll(f => f == null);
        foreach (var folder in data.Folders)
        {
            folder.Id ??= Guid.NewGuid().ToString("N");
            folder.Name ??= "";
            folder.Sounds ??= new List<SoundEntry>();
            folder.Sounds.RemoveAll(s => s == null);
            foreach (var sound in folder.Sounds)
            {
                sound.Id ??= Guid.NewGuid().ToString("N");
                sound.Name ??= "";
                sound.Path ??= "";
            }
        }
        return data;
    }

    /// <summary>
    /// Renames (or copies) a broken library file to library.json.corrompido-AAAAMMDD-HHMMSS
    /// (best effort); returns where it went, or null.
    /// </summary>
    private static string? SetAside(string file)
    {
        string target = $"{file}.corrompido-{DateTime.Now:yyyyMMdd-HHmmss}";
        try
        {
            File.Move(file, target, overwrite: true);
            return target;
        }
        catch
        {
            try
            {
                File.Copy(file, target, overwrite: true);
                return target;
            }
            catch
            {
                // The next save still moves it to .bak, so it is not lost.
                return null;
            }
        }
    }
}
