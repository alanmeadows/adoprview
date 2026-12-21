using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AdoPrView;

public sealed class RepoRef
{
    public string Org { get; set; } = "";
    public string Project { get; set; } = "";
    public string Repo { get; set; } = "";
    public string? RepoId { get; set; }
    public string? ProjectId { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    internal static string KeyFor(string org, string project, string repo) => $"{org}/{project}/{repo}".ToLowerInvariant();
    [JsonIgnore] public string Key => KeyFor(Org, Project, Repo);
    [JsonIgnore] public string WebUrl => $"https://dev.azure.com/{Org}/{Uri.EscapeDataString(Project)}/_git/{Uri.EscapeDataString(Repo)}";

    public static RepoRef? Parse(string input)
    {
        input = input.Trim();
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return null;
        var segs = uri.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToList();
        string org;
        if (uri.Host.Equals("dev.azure.com", StringComparison.OrdinalIgnoreCase))
        {
            if (segs.Count < 1) return null;
            org = segs[0]; segs.RemoveAt(0);
        }
        else if (uri.Host.EndsWith(".visualstudio.com", StringComparison.OrdinalIgnoreCase))
        {
            org = uri.Host.Split('.')[0];
            if (segs.Count > 0 && segs[0].Equals("DefaultCollection", StringComparison.OrdinalIgnoreCase)) segs.RemoveAt(0);
        }
        else return null;
        var gi = segs.FindIndex(s => s.Equals("_git", StringComparison.OrdinalIgnoreCase));
        if (gi < 0 || gi + 1 >= segs.Count) return null;
        var repo = segs[gi + 1];
        var project = gi > 0 ? segs[gi - 1] : repo;
        return new RepoRef { Org = org, Project = project, Repo = repo };
    }
}

public sealed class AutoCompleteOptions
{
    public string MergeStrategy { get; set; } = "squash";
    public bool DeleteSourceBranch { get; set; } = true;
    public bool TransitionWorkItems { get; set; } = true;
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// Optional automated review bot whose PR threads get their own gate, applied only to PRs in its
/// Azure DevOps organization. Unconfigured means no bot gate.
public sealed class ReviewBotSettings
{
    public string Name { get; set; } = "";
    public string AuthorId { get; set; } = "";
    public string Organization { get; set; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class ApprovalProviderSettings
{
    public bool Enabled { get; set; }
    public string? AssemblyPath { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class AppSettings
{
    string _theme = "light";
    public string Theme { get => _theme; set => _theme = value == "github" ? "light" : value; }
    public List<RepoRef> Repos { get; set; } = new();
    public List<string> Whitelist { get; set; } = new();
    public string? Scope { get; set; }   // all|mine|watched; null = all
    public List<string> Hidden { get; set; } = new();   // "{repoId}:{prId}"
    public int RefreshSeconds { get; set; } = 120;
    public int MergeCheckMinutes { get; set; } = 10;
    internal const int DefaultCompletedHistoryLimit = 100;
    int _completedHistoryLimit = DefaultCompletedHistoryLimit;
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public int CompletedHistoryLimit
    {
        get => _completedHistoryLimit;
        set => _completedHistoryLimit = value >= 0 ? value
            : throw new JsonException("Completed PRs per repository must be a non-negative whole number (0 for unlimited).");
    }
    public bool Notifications { get; set; } = true;
    public bool Sound { get; set; } = true;
    public bool IgnoreDrafts { get; set; }
    public AutoCompleteOptions AutoComplete { get; set; } = new();
    public string? TriageInstructions { get; set; }
    public string? AdditionalTriageInstructions { get; set; }
    public string FixBackend { get; set; } = "windows-native";
    public bool MergeOrderAllowValidation { get; set; }
    public string MergeOrderFallbackStrategy { get; set; } = "squash";
    internal const int DefaultMergeOrderRunSize = 12;
    int _mergeOrderRunSize = DefaultMergeOrderRunSize;
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public int MergeOrderRunSize
    {
        get => _mergeOrderRunSize;
        set => _mergeOrderRunSize = value > 0 ? value
            : throw new JsonException("PRs per merge-order analysis must be a positive whole number.");
    }
    internal const int DefaultMergeOrderGoTimeoutMinutes = 15;
    int _mergeOrderGoTimeoutMinutes = DefaultMergeOrderGoTimeoutMinutes;
    [JsonNumberHandling(JsonNumberHandling.Strict)]
    public int MergeOrderGoTimeoutMinutes
    {
        get => _mergeOrderGoTimeoutMinutes;
        set => _mergeOrderGoTimeoutMinutes = value is >= 1 and <= 60 ? value
            : throw new JsonException("Go validation timeout must be a whole number from 1 to 60 minutes per step.");
    }
    public string? WslDistro { get; set; }
    public Dictionary<string, string> WslRepoDirectories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> NativeRepoDirectories { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public WindowPlacement? Window { get; set; }
    public ReviewBotSettings? ReviewBot { get; set; }
    public string? FixSkill { get; set; }
    public List<string> FixReviewerModels { get; set; } = new();
    public ApprovalProviderSettings? ApprovalProvider { get; set; }
    public SpeechConnection? VideoSpeech { get; set; }
    // Fields written by other versions or tools survive every save.
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }

    internal (string Backend, string? Distro) FixHost()
    {
        if (FixBackend is not ("windows-native" or "wsl"))
            throw new ArgumentException("Choose Windows or WSL in Settings > Copilot Fix.");
        if (FixBackend == "wsl" && string.IsNullOrWhiteSpace(WslDistro))
            throw new ArgumentException("Select an explicit installed WSL distro in Settings > Copilot Fix.");
        return (FixBackend, FixBackend == "wsl" ? WslDistro!.Trim() : null);
    }

    internal static bool ValidMergeOrderStrategy(string? strategy) => strategy is "squash" or "noFastForward";

    internal (string Backend, string? Distro, string Directory) FixTarget(RepoRef repo)
    {
        var (backend, distro) = FixHost();
        var directories = backend == "wsl" ? WslRepoDirectories : NativeRepoDirectories;
        if (directories is null || !directories.TryGetValue(repo.Key, out var path) || string.IsNullOrWhiteSpace(path))
            throw new ArgumentException($"Set the {(backend == "wsl" ? "WSL" : "Windows")} repository path for {repo.Repo} in Settings > Copilot Fix.");
        return (backend, distro, path.Trim());
    }
}

public sealed class WindowPlacement
{
    public double Left { get; set; }
    public double Top { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool Maximized { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

public sealed class SettingsLoadException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class SettingsStore
{
    public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AdoPrView");
    public static readonly string DefaultFilePath = Path.Combine(Dir, "settings.json");
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    readonly object _gate = new();
    readonly string? _path;

    public AppSettings Current { get; private set; } = new();

    public SettingsStore() : this(DefaultFilePath) { }
    internal SettingsStore(string path) { _path = path; Current = Load(path); }
    internal SettingsStore(AppSettings settings) { Current = settings; }

    // A missing file starts empty. An unreadable or malformed file is never replaced with defaults.
    internal static AppSettings Load(string path)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return new AppSettings(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { throw new SettingsLoadException($"Settings could not be read from {path}: {ex.Message}. The file was not changed.", ex); }
        try
        {
            using var document = JsonDocument.Parse(text);
            var settings = document.RootElement.Deserialize<AppSettings>(Json)
                ?? throw new SettingsLoadException($"Settings at {path} are empty (null). The file was not changed; fix or move it, then restart.");
            // Older versions used Notifications for both tray behavior and the chime.
            if (!document.RootElement.EnumerateObject().Any(p => p.Name.Equals("sound", StringComparison.OrdinalIgnoreCase)))
                settings.Sound = settings.Notifications;
            // Older versions' "All" showed only mine plus watched authors; keep that view for existing watch lists.
            if (settings.Whitelist.Count > 0 &&
                !document.RootElement.EnumerateObject().Any(p => p.Name.Equals("scope", StringComparison.OrdinalIgnoreCase)))
                settings.Scope = "watched";
            return settings;
        }
        catch (JsonException ex)
        { throw new SettingsLoadException($"Settings at {path} are not valid: {ex.Message}. The file was not changed; fix or move it, then restart.", ex); }
    }

    public void Update(Action<AppSettings> mutate)
    {
        lock (_gate)
        {
            var next = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(Current, Json), Json)!;
            mutate(next);
            Save(next);
            Current = next;
        }
    }

    public void SetTheme(string theme)
    {
        if (!AppTheme.IsSupported(theme)) throw new ArgumentException("Choose Light Mode or Dark Mode.");
        lock (_gate)
        {
            var previous = Current.Theme;
            Current.Theme = theme;
            try { Save(Current); }
            catch { Current.Theme = previous; throw; }
        }
    }

    void Save(AppSettings settings)
    {
        if (_path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(settings, Json));
        File.Move(tmp, _path, true);
    }
}