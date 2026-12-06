using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using MicPad.Models;

namespace MicPad.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class SoundViewModel : ObservableObject
{
    private string _name;
    private bool _exists = true;
    private bool _isPlaying;
    private bool _isLoading;
    private double _progress;
    private TimeSpan? _duration;

    public SoundViewModel(SoundEntry entry)
    {
        Entry = entry;
        _name = entry.Name;
    }

    public SoundEntry Entry { get; }
    public string Id => Entry.Id;
    public string Path => Entry.Path;

    public void Relocate(string path, string? sourcePath)
    {
        Entry.SourcePath ??= sourcePath;
        Entry.Path = path;
        OnPropertyChanged(nameof(Path));
    }

    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value)) Entry.Name = value;
        }
    }

    public bool Exists
    {
        get => _exists;
        set
        {
            if (Set(ref _exists, value)) OnPropertyChanged(nameof(Detail));
        }
    }

    public bool IsPlaying
    {
        get => _isPlaying;
        set
        {
            if (Set(ref _isPlaying, value)) OnPropertyChanged(nameof(Detail));
        }
    }

    public bool IsLoading
    {
        get => _isLoading;
        set
        {
            if (Set(ref _isLoading, value)) OnPropertyChanged(nameof(Detail));
        }
    }

    /// <summary>Number of the latest play request for this sound (see MainViewModel.Toggle).</summary>
    internal int LoadRequest { get; set; }

    public double Progress
    {
        get => _progress;
        set => Set(ref _progress, value);
    }

    public TimeSpan? Duration
    {
        get => _duration;
        set
        {
            if (Set(ref _duration, value)) OnPropertyChanged(nameof(Detail));
        }
    }

    public string Detail =>
        !Exists ? "arquivo não encontrado"
        : IsLoading ? "carregando…"
        : IsPlaying ? "tocando · clique para parar"
        : Duration is { } d ? (d.TotalHours >= 1 ? d.ToString(@"h\:mm\:ss") : d.ToString(@"m\:ss"))
        : "";
}

public sealed class FolderViewModel : ObservableObject
{
    private string _name;

    public FolderViewModel(FolderEntry entry)
    {
        Entry = entry;
        _name = entry.Name;
        Sounds = new ObservableCollection<SoundViewModel>(entry.Sounds.Select(s => new SoundViewModel(s)));
        Sounds.CollectionChanged += (_, _) => OnPropertyChanged(nameof(CountText));
    }

    public FolderEntry Entry { get; }
    public ObservableCollection<SoundViewModel> Sounds { get; }

    public string Name
    {
        get => _name;
        set
        {
            if (Set(ref _name, value)) Entry.Name = value;
        }
    }

    public string CountText => Sounds.Count == 1 ? "1 som" : $"{Sounds.Count} sons";

    private bool _hasPlaying;

    /// <summary>A sound of this folder is playing: the sidebar marks it, so a sound playing in
    /// another folder is still findable.</summary>
    public bool HasPlaying
    {
        get => _hasPlaying;
        set => Set(ref _hasPlaying, value);
    }
}

public sealed record MicDevice(string Id, string Name, bool IsVirtual = false, bool IsDefault = false)
{
    /// <summary>Shown after the name, dimmed: " · padrão do Windows" for the default device.</summary>
    public string Suffix => IsDefault ? " · padrão do Windows" : "";

    public override string ToString() => Name + Suffix;
}
