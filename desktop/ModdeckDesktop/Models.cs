using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;

namespace ModdeckDesktop;

public sealed class UserInfo
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public string CreatedAt { get; set; } = "";

    [JsonIgnore] public string Initial => string.IsNullOrWhiteSpace(Username) ? "?" : char.ToUpperInvariant(Username.Trim()[0]).ToString();
}

public sealed class AuthorInfo
{
    public string Id { get; set; } = "";
    public string Username { get; set; } = "";
    [JsonIgnore] public string Initial => string.IsNullOrWhiteSpace(Username) ? "?" : char.ToUpperInvariant(Username.Trim()[0]).ToString();
}

public sealed class GameCount
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
    public string Display => $"{Name} ({Count})";
}

public sealed class ModItem : INotifyPropertyChanged
{
    private static readonly (string Start, string End, string Accent)[] Palettes =
    {
        ("#3B23D9", "#C13584", "#FFAE5E"),
        ("#074A66", "#1D4ED8", "#45F0D0"),
        ("#1F3A0B", "#6D9E16", "#E4FF6B"),
        ("#7C2D12", "#DB2777", "#FFB45E"),
        ("#1E1B4B", "#6D28D9", "#67E8F9"),
        ("#123F41", "#0E7490", "#FDE68A"),
        ("#7F1D1D", "#EA580C", "#FDE047"),
        ("#1E293B", "#3F5F8A", "#93C5FD"),
    };

    private int _downloads;
    private Brush? _coverBrush;

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Game { get; set; } = "";
    public string Version { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Tags { get; set; } = new();
    public string Filename { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public AuthorInfo Author { get; set; } = new();
    public string DownloadUrl { get; set; } = "";

    public int Downloads
    {
        get => _downloads;
        set
        {
            if (_downloads == value) return;
            _downloads = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DownloadsLabel));
        }
    }

    [JsonIgnore] public bool IsOwned { get; set; }
    [JsonIgnore] public bool IsDownloading { get; set; } = false;
    [JsonIgnore] public string DownloadsLabel => FormatCount(Downloads);
    [JsonIgnore] public string AuthorName => string.IsNullOrWhiteSpace(Author?.Username) ? "unknown" : Author.Username;
    [JsonIgnore] public string AuthorInitial => string.IsNullOrWhiteSpace(Author?.Username) ? "?" : char.ToUpperInvariant(Author.Username.Trim()[0]).ToString();
    [JsonIgnore] public string VersionBadge => $"v{Version}";
    [JsonIgnore] public string FileBadge => $"{ExtensionLabel(Filename)} · {FormatBytes(SizeBytes)}";
    [JsonIgnore] public string SizeLabel => FormatBytes(SizeBytes);
    [JsonIgnore] public string TimeAgoLabel => TimeAgo(CreatedAt);
    [JsonIgnore] public string LongDateLabel
    {
        get
        {
            return DateTimeOffset.TryParse(CreatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed.ToLocalTime().ToString("MMM d, yyyy 'at' h:mm tt", CultureInfo.InvariantCulture)
                : CreatedAt;
        }
    }
    [JsonIgnore] public string DescriptionDisplay => string.IsNullOrWhiteSpace(Description) ? "The creator did not add extra details for this release." : Description;
    [JsonIgnore] public bool HasTags => Tags is { Count: > 0 };
    [JsonIgnore] public string Monogram => MonogramFor(Game);

    [JsonIgnore]
    public int ThemeIndex
    {
        get
        {
            var hash = 2166136261u;
            foreach (var ch in (Game ?? "").Trim().ToLowerInvariant())
            {
                hash ^= ch;
                hash = unchecked(hash * 16777619u);
            }
            return (int)(hash % 8);
        }
    }

    [JsonIgnore] public string AccentHex => Palettes[ThemeIndex].Accent;
    [JsonIgnore] public string StartHex => Palettes[ThemeIndex].Start;
    [JsonIgnore] public string EndHex => Palettes[ThemeIndex].End;

    [JsonIgnore]
    public Brush CoverBrush
    {
        get
        {
            if (_coverBrush != null) return _coverBrush;
            var palette = Palettes[ThemeIndex];
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
            };
            brush.GradientStops.Add(new GradientStop(ColorFromHex(palette.Start), 0));
            brush.GradientStops.Add(new GradientStop(ColorFromHex(palette.End), 1));
            brush.Freeze();
            _coverBrush = brush;
            return _coverBrush;
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static Color ColorFromHex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    public static string ExtensionLabel(string? filename)
    {
        var name = filename ?? "";
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return "FILE";
        var ext = new string(name[(dot + 1)..].Where(char.IsLetterOrDigit).ToArray());
        if (ext.Length == 0) return "FILE";
        return ext[..Math.Min(6, ext.Length)].ToUpperInvariant();
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double value = bytes;
        int index = 0;
        while (value >= 1024 && index < units.Length - 1)
        {
            value /= 1024;
            index++;
        }
        var digits = index == 0 || value >= 100 ? 0 : 1;
        return $"{value.ToString("0." + new string('#', digits), CultureInfo.InvariantCulture)} {units[index]}";
    }

    public static string FormatCount(int count)
    {
        if (count >= 1_000_000) return (count / 1_000_000.0).ToString(count >= 10_000_000 ? "0" : "0.#", CultureInfo.InvariantCulture) + "M";
        if (count >= 1_000) return (count / 1_000.0).ToString(count >= 10_000 ? "0" : "0.#", CultureInfo.InvariantCulture) + "K";
        return count.ToString(CultureInfo.InvariantCulture);
    }

    public static string TimeAgo(string? iso)
    {
        if (!DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var then))
            return "just now";
        var seconds = Math.Max(0, (DateTimeOffset.UtcNow - then).TotalSeconds);
        if (seconds < 45) return "just now";
        if (seconds < 3600) return $"{Math.Max(1, (int)(seconds / 60))}m ago";
        if (seconds < 86400) return $"{(int)(seconds / 3600)}h ago";
        if (seconds < 2592000) return $"{(int)(seconds / 86400)}d ago";
        var local = then.ToLocalTime();
        return local.Year == DateTime.Now.Year
            ? local.ToString("MMM d", CultureInfo.InvariantCulture)
            : local.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
    }

    public static string MonogramFor(string? game)
    {
        var cleaned = (game ?? "").Trim();
        if (cleaned.StartsWith("The ", StringComparison.OrdinalIgnoreCase)) cleaned = cleaned[4..];
        var words = cleaned.Split(new[] { ' ', '-', ':', '\'' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(w => new string(w.Where(char.IsLetterOrDigit).ToArray()))
            .Where(w => w.Length > 0)
            .ToList();
        if (words.Count >= 2) return (char.ToUpperInvariant(words[0][0]).ToString() + char.ToUpperInvariant(words[1][0]));
        var word = words.FirstOrDefault() ?? "MD";
        return word[..Math.Min(2, word.Length)].ToUpperInvariant();
    }

    public void RefreshDerived()
    {
        OnPropertyChanged(nameof(Downloads));
        OnPropertyChanged(nameof(DownloadsLabel));
        OnPropertyChanged(nameof(TimeAgoLabel));
    }
}

public sealed class ModsResponse
{
    public List<ModItem> Mods { get; set; } = new();
    public int Total { get; set; }
    public List<GameCount> Games { get; set; } = new();
}

public sealed class ModResponse
{
    public ModItem? Mod { get; set; }
}

public sealed class AuthResponse
{
    public UserInfo? User { get; set; }
}

public sealed class UserResponse
{
    public UserInfo? User { get; set; }
}

public sealed class StatsResponse
{
    public int Mods { get; set; }
    public int Creators { get; set; }
    public int Downloads { get; set; }
    public int Games { get; set; }
}

public sealed class AppInfoResponse
{
    public string Version { get; set; } = "";
    public string Filename { get; set; } = "ModdeckDesktop.exe";
    public bool Available { get; set; }
    public long SizeBytes { get; set; }
    public long MaxUploadBytes { get; set; }
}

public sealed class UploadForm
{
    public string Name { get; set; } = "";
    public string Game { get; set; } = "";
    public string Version { get; set; } = "1.0.0";
    public string Summary { get; set; } = "";
    public string Description { get; set; } = "";
    public string Tags { get; set; } = "";
    public string Filename { get; set; } = "";
    public long SizeBytes { get; set; }
    public string FilePath { get; set; } = "";
}

public sealed class ToastItem
{
    public string Title { get; set; } = "";
    public string Text { get; set; } = "";
    public string Monogram { get; set; } = "";
    public string AccentHex { get; set; } = "#C8F75A";
    public string StartHex { get; set; } = "#243312";
    public string EndHex { get; set; } = "#11170A";
    public bool IsError { get; set; }
    public string? ModId { get; set; }
    public DateTime ExpiresAt { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();

    public Brush CoverBrush
    {
        get
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
            };
            brush.GradientStops.Add(new GradientStop(ModItem.ColorFromHex(StartHex), 0));
            brush.GradientStops.Add(new GradientStop(ModItem.ColorFromHex(EndHex), 1));
            brush.Freeze();
            return brush;
        }
    }
}
