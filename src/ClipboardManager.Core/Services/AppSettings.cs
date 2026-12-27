using System.Text.Json;
using System.Text.Json.Serialization;
using ClipboardManager.Core.Models;

namespace ClipboardManager.Core.Services;

/// <summary>User settings, persisted as JSON in the data folder (settings.json).</summary>
public sealed class AppSettings
{
    public string Language { get; set; } = "en";
    public bool CaptureEnabled { get; set; } = true;
    public string QuickPasteHotkey { get; set; } = "Ctrl+Shift+V";
    public int MaxItems { get; set; } = 5000;
    public long MaxImageBytes { get; set; } = 20 * 1024 * 1024;
    public long MaxTextChars { get; set; } = 1_000_000;
    /// <summary>Maximum total size (bytes) of unpinned history items before oldest items (images first) are evicted. ≤ 0 = unlimited.</summary>
    public long MaxStorageBytes { get; set; } = 200L * 1024 * 1024;

    /// <summary>Last position of the Quick Paste window (null = centered).</summary>
    public double? QuickPasteLeft { get; set; }
    public double? QuickPasteTop { get; set; }
    /// <summary>Custom sizes for the Quick Paste window (null = defaults: 760×520 palette, 360×440 pinned).</summary>
    public double? QuickPasteWidth { get; set; }
    public double? QuickPasteHeight { get; set; }
    public double? QuickPastePinnedWidth { get; set; }
    public double? QuickPastePinnedHeight { get; set; }
    /// <summary>Quick Paste stays open (doesn't hide when it loses focus).</summary>
    public bool QuickPasteKeepOpen { get; set; }
    /// <summary>Quick Paste docked as a sidebar: "None", "Left" or "Right".</summary>
    public string SidebarEdge { get; set; } = "None";
    /// <summary>Enable iOS-style frosted glass transparency (disabled by default; solid white background).</summary>
    public bool EnableTransparency { get; set; } = false;
    /// <summary>Translucency opacity between 0.50 and 1.0. Default 1.0 (opaque).</summary>
    public double TransparencyOpacity { get; set; } = 1.0;
    /// <summary>Split ratio between List and Preview panes (e.g. 0.40 for 40% list / 60% preview).</summary>
    public double? QuickPasteListRatio { get; set; }
    /// <summary>Compact single-column widget mode.</summary>
    public bool WidgetMode { get; set; }

    /// <summary>Whether the welcome balloon hint has been shown on first launch.</summary>
    public bool WelcomeShown { get; set; } = false;

    /// <summary>Whether the hint about minimizing to tray on close has been shown.</summary>
    public bool CloseTipShown { get; set; } = false;

    /// <summary>Whether the in-app onboarding banner has been dismissed by clicking [X].</summary>
    public bool OnboardingDismissed { get; set; } = false;

    /// <summary>Recent searches displayed in the search drop-down (max 10, newest first).</summary>
    public List<string> RecentSearches { get; set; } = new();

    /// <summary>Last-used configuration for the Password Generator.</summary>
    public PasswordGeneratorOptions PasswordGenerator { get; set; } = new();

    public void AddRecentSearch(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return;
        query = query.Trim();
        RecentSearches.RemoveAll(s => s.Equals(query, StringComparison.OrdinalIgnoreCase));
        RecentSearches.Insert(0, query);
        if (RecentSearches.Count > 10)
            RecentSearches.RemoveRange(10, RecentSearches.Count - 10);
    }

    // Privacy
    public bool DetectSensitive { get; set; } = true;
    public bool NeverStorePasswords { get; set; } = true;
    public bool NeverStorePrivateKeys { get; set; } = true;
    public bool BlurSensitive { get; set; } = true;
    /// <summary>Encrypt the history with the OS account protector (DPAPI on Windows, AES-GCM key on macOS): database fields and images; the search index stays in memory.</summary>
    public bool EncryptDatabase { get; set; } = true;
    /// <summary>Check GitHub Releases automatically on startup (off by default to remain strictly offline unless opted in).</summary>
    public bool CheckForUpdatesAutomatically { get; set; } = false;
    /// <summary>Recognize text in copied images (Windows OCR, offline) so they can be searched and pasted as text.</summary>
    public bool OcrEnabled { get; set; } = true;
    public List<string> ExcludedApplications { get; set; } = new()
    {
        "1Password", "KeePass", "KeePassXC", "Bitwarden", "LastPass",
        "Dashlane", "NordPass", "Proton Pass", "Enpass", "RoboForm", "Vaultwarden",
        "Keychain Access", "Passwords", "MacPass", "Strongbox",
        "CredentialUIBroker", "Authy", "Yubico Authenticator", "2FAS",
    };

    /// <summary>Retention per kind in minutes. Missing or ≤ 0 = never expires.</summary>
    public Dictionary<string, int> RetentionMinutes { get; set; } = DefaultRetention();

    public static Dictionary<string, int> DefaultRetention() => new()
    {
        [nameof(ContentKind.Sensitive)] = 5,
        ["password"] = 1,
        ["otp"] = 2,                                    // 2 minutes (6-digit OTPs)
        ["remote-desktop"] = 15,                        // 15 minutes (UltraViewer, TeamViewer, AnyDesk)
        [nameof(ContentKind.Text)] = 60 * 24,           // 1 day
        [nameof(ContentKind.Code)] = 60 * 24 * 7,       // 7 days
        [nameof(ContentKind.Url)] = 60 * 24 * 3,        // 3 days
        [nameof(ContentKind.Email)] = 60 * 24,          // 1 day
        [nameof(ContentKind.Phone)] = 60 * 24,          // 1 day
        [nameof(ContentKind.Number)] = 60 * 24,         // 1 day
        [nameof(ContentKind.Image)] = 60,               // 1 hour
        [nameof(ContentKind.Files)] = 60 * 24,          // 1 day
    };

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static AppSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOpts);
                if (s is not null)
                {
                    // Fill retention keys added in newer versions.
                    foreach (var kv in DefaultRetention()) s.RetentionMinutes.TryAdd(kv.Key, kv.Value);
                    s.PasswordGenerator = (s.PasswordGenerator ?? new PasswordGeneratorOptions()).Normalized();
                    return s;
                }
            }
        }
        catch (JsonException)
        {
            // Corrupt file: fall back to defaults (the bad file is kept for inspection).
            try { File.Copy(path, path + ".bak", overwrite: true); } catch (IOException) { }
        }
        return new AppSettings();
    }

    private static readonly object SaveGate = new();

    public void Save(string path)
    {
        lock (SaveGate)
        {
            var fullPath = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var tmp = $"{fullPath}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
            {
                try { File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            File.Move(tmp, fullPath, overwrite: true);
        }
    }
}
