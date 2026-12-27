using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using ClipboardManager.Core.Models;

namespace ClipboardManager.Core.Classification;

/// <summary>
/// Local, rule-based, confidence-scored classifier. Order: sensitive → structured → links → code → text.
/// </summary>
public sealed class ContentClassifier
{
    // NonBacktracking guarantees O(N) linear time and prevents UI freezes / ReDoS on adversarial clipboard text.
    // Unbounded quantifiers (* / +) take 1 automata node in NonBacktracking (unlike {0,500}) while remaining strictly O(N).
    private const RegexOptions Opts = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private const RegexOptions FlatOpts = RegexOptions.Compiled | RegexOptions.CultureInvariant;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex UrlRx = new(@"^(?:https?|ftp)://[^\s/$.?#][^\s]*$", Opts | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex WwwRx = new(@"^www\.[a-z0-9-]+(?:\.[a-z0-9-]+)+(?:/\S*)?$", Opts | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex EmailRx = new(@"^[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}$", Opts, MatchTimeout);
    private static readonly Regex PhoneRx = new(@"^\+?[0-9][0-9 ().-]{7,18}[0-9]$", Opts, MatchTimeout);
    private static readonly Regex OtpRx = new(@"^(?:\d{6}|\d{3}[ -]\d{3})$", Opts, MatchTimeout);
    private static readonly Regex NumberRx = new(@"^[-+]?(?:\d{1,3}(?:[,.]\d{3})+|\d+)(?:[.,]\d+)?$", Opts, MatchTimeout);
    private static readonly Regex Ipv4Rx = new(@"^(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)(?::\d{1,5})?$", Opts, MatchTimeout);
    private static readonly Regex SqlRx = new(
        @"^\s*(?:SELECT\s.+\sFROM\s|INSERT\s+INTO\s|UPDATE\s+\S+\s+SET\s|DELETE\s+FROM\s|CREATE\s+(?:TABLE|INDEX|VIEW|VIRTUAL\s+TABLE|DATABASE|PROCEDURE|FUNCTION)\s|ALTER\s+TABLE\s|DROP\s+(?:TABLE|INDEX|VIEW|DATABASE)\s|WITH\s+\w+\s+AS\s*\()",
        Opts | RegexOptions.IgnoreCase | RegexOptions.Singleline, MatchTimeout);
    // Flat anchored keyword alternation: linear-time with Compiled + MatchTimeout (exceeds NonBacktracking's 1000-node cap).
    private static readonly Regex ShellRx = new(
        @"^\s*(?:\$\s+)?(?:sudo\s+)?(?:git|docker|docker-compose|kubectl|npm|npx|pnpm|yarn|pip|pip3|python|python3|dotnet|cargo|go|ssh|scp|curl|wget|cd|ls|mkdir|rm|cp|mv|chmod|chown|cat|grep|tail|head|systemctl|apt|apt-get|brew|winget|choco|helm|terraform|az|aws|gcloud|ping|tracert|traceroute|netstat|ipconfig|powershell|pwsh|Get-\w+|Set-\w+)(?:\s|$)",
        FlatOpts, MatchTimeout);
    private static readonly Regex MarkdownRx = new(@"(?m)^(?:#{1,6}\s+\S|[-*+]\s+\S|\d+\.\s+\S|>\s+\S|```)|\[[^\]]+\]\([^)]+\)|\*\*[^*]+\*\*", Opts, MatchTimeout);
    private static readonly Regex YamlLineRx = new(@"^\s*(?:-\s+)?[A-Za-z_][\w.-]*:(?:\s+\S.*)?$", Opts, MatchTimeout);
    private static readonly Regex LogLineRx = new(@"^\s*(?:\[?\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2}|\[?(?:INFO|WARN|WARNING|ERROR|DEBUG|TRACE|FATAL)\]?\s)", Opts, MatchTimeout);
    private static readonly Regex CodeTokenRx = new(
        @"\b(?:function|const|let|var|return|class|public|private|static|void|import|from|def|fn|func|package|namespace|using|interface|async|await|=>|#include|println|console\.log|System\.out)\b|[{};]\s*$|=>",
        Opts | RegexOptions.Multiline, MatchTimeout);
    private static readonly Regex JsRx = new(
        @"(?:\b(?:const|let|var)\s+[A-Za-z_$]\w*\s*=|=>|\bfunction\s*[A-Za-z_$]?\w*\s*\(|\bconsole\.(?:log|error|warn|info)\b|\b(?:async\s+)?function\b|\bexport\s+(?:default|const|let|var|function|class)\b)",
        Opts, MatchTimeout);
    private static readonly Regex JsRx2 = new(
        @"(?:\bimport\s+[^\r\n]+\s+from\s+['""]|\btypeof\s+\w+|\bdocument\.(?:getElementById|querySelector)\b|\bprocess\.env\b|\bJSON\.(?:parse|stringify)\b)",
        Opts, MatchTimeout);
    private static readonly Regex PythonRx = new(
        @"(?m)^\s*(?:def\s+[A-Za-z_]\w*\s*\([^\r\n]*\)\s*:|class\s+[A-Za-z_]\w*[^\r\n]*:|import\s+[A-Za-z_]|from\s+[A-Za-z_]\w*\s+import|\bprint\s*\(|\belif\b|\b__init__\b|\bself\.[A-Za-z_])",
        Opts, MatchTimeout);
    private static readonly Regex CSharpRx = new(
        @"(?m)\b(?:using\s+System(?:\.\w+)*\s*;|namespace\s+[A-Za-z_]|public\s+(?:class|record|struct|interface|enum)\s+[A-Za-z_]|Console\.WriteLine\b|Task<(?:[A-Za-z_]|void)>|async\s+Task\b|var\s+[A-Za-z_]\w*\s*=\s*new\s+[A-Za-z_])",
        Opts, MatchTimeout);
    private static readonly Regex HtmlRx = new(
        @"<!DOCTYPE\s+html|<html[\s>]|<div[\s>]|<span[\s>]|<body[\s>]|<table[\s>]|<script[\s>]|<style[\s>]",
        Opts | RegexOptions.IgnoreCase, MatchTimeout);
    private static readonly Regex CssRx = new(
        @"(?m)^\s*[.#]?[a-zA-Z_-][\w-]*\s*\{[^}]*(?:display|color|margin|padding|background|font-size|border)\s*:[^}]+}",
        Opts, MatchTimeout);
    private static readonly Regex GoRx = new(
        @"\b(?:func\s+(?:\([A-Za-z_]\w*\s+\*?[A-Za-z_]\w*\)\s+)?[A-Za-z_]\w*\(|package\s+(?:main|[a-z_]\w*)\b|fmt\.(?:Println|Printf|Sprintf)\b)",
        Opts, MatchTimeout);
    private static readonly Regex RustRx = new(
        @"\b(?:fn\s+[a-z_]\w*\s*\(|let\s+mut\s+[a-z_]|impl\s+[A-Za-z_]|println!\s*\()",
        Opts, MatchTimeout);
    private static readonly Regex JavaRx = new(
        @"\b(?:public\s+static\s+void\s+main\s*\(|System\.out\.println\s*\()",
        Opts, MatchTimeout);

    public ClassificationResult Classify(CapturedContent content)
    {
        if (content.ImagePng is { Length: > 0 }) return new(ContentKind.Image, "png", 1.0);
        if (content.Files is { Count: > 0 }) return new(ContentKind.Files, content.Files.Count == 1 ? "file" : "files", 1.0);
        return ClassifyText(content.Text ?? "");
    }

    public ClassificationResult ClassifyText(string text)
    {
        var t = text.Trim();
        if (t.Length == 0) return new(ContentKind.Text, "plain", 0.5);

        var secret = SensitiveDataDetector.Detect(t);
        if (secret is not null) return new(ContentKind.Sensitive, secret, 0.9, IsSensitive: true);

        if (RemoteCredentials.TryParse(t, out var creds) && creds is not null)
            return new(ContentKind.Text, creds.Provider.ToLowerInvariant(), 0.95);

        bool singleLine = !t.Contains('\n');

        if (singleLine)
        {
            if (SafeIsMatch(UrlRx, t) || SafeIsMatch(WwwRx, t)) return new(ContentKind.Url, UrlSubtype(t), 0.98);
            if (SafeIsMatch(EmailRx, t)) return new(ContentKind.Email, "email", 0.97);
            if (SafeIsMatch(Ipv4Rx, t)) return new(ContentKind.Text, "ip", 0.95);
            if (SafeIsMatch(OtpRx, t)) return new(ContentKind.Number, "otp", 0.90);
            if (SafeIsMatch(NumberRx, t)) return new(ContentKind.Number, "number", 0.95);
            if (SafeIsMatch(PhoneRx, t) && t.Count(char.IsDigit) >= 9) return new(ContentKind.Phone, "phone", 0.85);
        }

        if (LooksLikeJson(t)) return new(ContentKind.Code, "json", 0.98);
        if (LooksLikeXml(t)) return new(ContentKind.Code, "xml", 0.95);

        // Cap sample length for heuristic regex classification so huge clipboard blobs stay fast.
        var sample = t.Length > 16_000 ? t[..16_000] : t;
        if (SafeIsMatch(SqlRx, sample)) return new(ContentKind.Code, "sql", 0.95);
        if (SafeIsMatch(ShellRx, FirstLine(sample))) return new(ContentKind.Code, "shell", 0.9);
        if (LooksLikeLog(sample)) return new(ContentKind.Text, "log", 0.85);
        if (LooksLikeYaml(sample)) return new(ContentKind.Code, "yaml", 0.8);

        int codeHits = SafeMatchCount(CodeTokenRx, sample);
        int lines = sample.Split('\n').Length;
        if (codeHits >= 2 && (codeHits >= lines / 3.0 || lines <= 3)) return new(ContentKind.Code, "code", Math.Min(0.6 + codeHits * 0.05, 0.9));

        if (!singleLine && SafeMatchCount(MarkdownRx, sample) >= 2) return new(ContentKind.Text, "markdown", 0.75);

        return new(ContentKind.Text, "plain", 0.6);
    }

    private static bool SafeIsMatch(Regex rx, string input)
    {
        try { return rx.IsMatch(input); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static int SafeMatchCount(Regex rx, string input)
    {
        try { return rx.Matches(input).Count; }
        catch (RegexMatchTimeoutException) { return 0; }
    }

    private static string FirstLine(string t)
    {
        int i = t.IndexOf('\n');
        return i < 0 ? t : t[..i];
    }

    private static bool HostMatchesDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static string UrlSubtype(string url)
    {
        var host = TryGetHost(url);
        if (host is null) return "url";
        if (HostMatchesDomain(host, "github.com")) return "github";
        if (HostMatchesDomain(host, "youtube.com") || HostMatchesDomain(host, "youtu.be")) return "youtube";
        if (HostMatchesDomain(host, "figma.com")) return "figma";
        return "url";
    }

    public static string? TryGetHost(string url)
    {
        var candidate = url.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? "https://" + url : url;
        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ? uri.Host : null;
    }

    private static bool LooksLikeJson(string t)
    {
        if (!((t.StartsWith('{') && t.EndsWith('}')) || (t.StartsWith('[') && t.EndsWith(']')))) return false;
        try
        {
            using var _ = JsonDocument.Parse(t);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool LooksLikeXml(string t)
    {
        if (!(t.StartsWith('<') && t.EndsWith('>'))) return false;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(t), settings);
            while (reader.Read()) { }
            return true;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static bool LooksLikeYaml(string t)
    {
        var lines = t.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#')).ToList();
        if (lines.Count < 2) return false;
        int hits = lines.Count(l => YamlLineRx.IsMatch(l) || l.TrimStart().StartsWith("- "));
        bool hasNesting = lines.Any(l => l.StartsWith("  ") || l.StartsWith("\t"));
        return hits >= lines.Count * 0.8 && (hasNesting || lines.Count >= 3);
    }

    private static bool LooksLikeLog(string t)
    {
        var lines = t.Split('\n').Where(l => l.Trim().Length > 0).ToList();
        if (lines.Count == 0) return false;
        int hits = lines.Count(l => LogLineRx.IsMatch(l));
        return hits >= Math.Max(1, lines.Count * 0.6);
    }

    /// <summary>
    /// Normalizes text to eliminate accidental duplicates caused by surrounding whitespace
    /// or inconsistent line endings while preserving intentional formatting.
    /// </summary>
    public static string NormalizeText(string text, ContentKind kind)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // Structured entities (Email, URL, Phone, Number) should never have surrounding whitespace
        if (kind is ContentKind.Email or ContentKind.Url or ContentKind.Phone or ContentKind.Number)
            return text.Trim();

        // Single-line text (no newlines): accidental surrounding whitespace is very common (web selection, drag-and-drop, Excel cells)
        if (!text.Contains('\n') && !text.Contains('\r'))
        {
            // For code, preserve leading whitespace/indentation but trim trailing whitespace
            if (kind == ContentKind.Code)
                return text.TrimEnd();

            return text.Trim();
        }

        // Multi-line text: normalize line endings and trim trailing whitespace/newlines
        return text.Replace("\r\n", "\n").TrimEnd();
    }

    /// <summary>Builds a short one-line title for list display.</summary>
    public static string MakeTitle(string? text, int max = 120)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (RemoteCredentials.TryParse(text, out var creds) && creds is not null)
            return creds.ToFormattedTitle();

        var line = text.Trim().Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        line = Regex.Replace(line, @"\s+", " ");
        return line.Length <= max ? line : line[..(max - 1)] + "…";
    }

    /// <summary>Masked preview for sensitive values, e.g. "sk_li••••••••••••ab12".</summary>
    public static string Mask(string secret)
    {
        var s = secret.Trim();
        if (s.Length <= 12) return new string('•', Math.Max(8, s.Length));
        int keepStart = Math.Min(5, s.Length / 4);
        return s[..keepStart] + new string('•', 12) + s[^4..];
    }

    /// <summary>Infers code language (JavaScript, Python, C#, etc.) from text when subtype is generic code.</summary>
    public static string DetectCodeLanguage(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Code";
        var t = text.Trim();
        if (t.Length > 4_000) t = t[..4_000];
        if (SafeIsMatch(JsRx, t) || SafeIsMatch(JsRx2, t)) return "JavaScript";
        if (SafeIsMatch(PythonRx, t)) return "Python";
        if (SafeIsMatch(CSharpRx, t)) return "C#";
        if (SafeIsMatch(HtmlRx, t)) return "HTML";
        if (SafeIsMatch(CssRx, t)) return "CSS";
        if (SafeIsMatch(GoRx, t)) return "Go";
        if (SafeIsMatch(RustRx, t)) return "Rust";
        if (SafeIsMatch(JavaRx, t)) return "Java";
        return "Code";
    }

    /// <summary>Returns a friendly human-readable classification label (e.g. "SQL", "JavaScript", "GitHub URL", "Screenshot", "JSON").</summary>
    public static string GetClassificationLabel(ContentKind kind, string subtype, string? text = null)
    {
        return kind switch
        {
            ContentKind.Code => subtype.ToLowerInvariant() switch
            {
                "sql" => "SQL",
                "json" => "JSON",
                "xml" => "XML",
                "yaml" => "YAML",
                "shell" => "Shell",
                _ => DetectCodeLanguage(text),
            },
            ContentKind.Url => subtype.ToLowerInvariant() switch
            {
                "github" => "GitHub URL",
                "youtube" => "YouTube URL",
                "figma" => "Figma URL",
                _ => "URL",
            },
            ContentKind.Image => "Screenshot",
            ContentKind.Text => subtype.ToLowerInvariant() switch
            {
                "markdown" => "Markdown",
                "log" => "Log",
                "ip" => "IP Address",
                "ultraviewer" => "UltraViewer",
                "teamviewer" => "TeamViewer",
                "anydesk" => "AnyDesk",
                "remote-desktop" => "Remote Desktop",
                _ => "Plain Text",
            },
            ContentKind.Email => "Email",
            ContentKind.Phone => "Phone",
            ContentKind.Number => subtype.Equals("otp", StringComparison.OrdinalIgnoreCase) ? "OTP Code" : "Number",
            ContentKind.Files => subtype.Equals("file", StringComparison.OrdinalIgnoreCase) ? "File" : "Files",
            ContentKind.Snippet => subtype.Equals("template", StringComparison.OrdinalIgnoreCase) ? "Template" : "Snippet",
            ContentKind.Sensitive => subtype.ToLowerInvariant() switch
            {
                "api-key" => "API Key",
                "aws-key" => "AWS Key",
                "token" => "Token",
                "token-url" => "Signed / Token URL",
                "jwt" => "JWT",
                "private-key" => "Private Key",
                "auth-header" => "Auth Header",
                "connection-string" => "Connection String",
                "payment-card" => "Payment Card",
                "password" => "Password",
                _ => "Sensitive",
            },
            _ => !string.IsNullOrEmpty(subtype) ? char.ToUpperInvariant(subtype[0]) + subtype[1..] : kind.ToString(),
        };
    }

    /// <summary>
    /// Returns a Segoe Fluent Icons / MDL2 Assets Unicode codepoint for the classification.
    /// These are monochrome vector glyphs — no color emoji — they inherit Foreground and
    /// automatically invert (black → white) when a ListBoxItem is selected.
    /// Reference: https://docs.microsoft.com/en-us/windows/apps/design/style/segoe-fluent-icons-font
    /// </summary>
    public static string GetClassificationIcon(ContentKind kind, string subtype, string? text = null)
    {
        // All values are Segoe Fluent Icons / Segoe MDL2 Assets codepoints.
        // Render with FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets" in XAML.
        return kind switch
        {
            ContentKind.Code => subtype.ToLowerInvariant() switch
            {
                "sql"          => "\uE71D",  // StorageOptical (database cylinder look)
                "json"         => "\uE943",  // Code (curly braces glyph)
                "xml"          => "\uE943",  // Code
                "yaml"         => "\uE8A5",  // Document (structured text)
                "shell"        => "\uE756",  // CommandPrompt
                _              => "\uE943",  // Code (generic)
            },
            ContentKind.Url => subtype.ToLowerInvariant() switch
            {
                "github"       => "\uE71B",  // Link (chain link)
                "youtube"      => "\uE714",  // Video
                "figma"        => "\uE771",  // Design / Shapes
                _              => "\uE71B",  // Link
            },
            ContentKind.Image  => "\uEB9F",  // Photo (camera/image glyph)
            ContentKind.Text   => subtype.ToLowerInvariant() switch
            {
                "markdown"     => "\uE8A5",  // Document
                "log"          => "\uE9D9",  // ClipboardList / Activity
                "ip"           => "\uE839",  // Globe / Network
                "ultraviewer"  => "\uE7F4",  // Connected / Remote Screen
                "teamviewer"   => "\uE7F4",  // Connected / Remote Screen
                "anydesk"      => "\uE7F4",  // Connected / Remote Screen
                "remote-desktop" => "\uE7F4",// Connected / Remote Screen
                _              => "\uE8C4",  // Page with text lines (plain text)
            },
            ContentKind.Email      => "\uE715",  // Mail
            ContentKind.Phone      => "\uE717",  // Phone
            ContentKind.Number     => "\uE8EF",  // Calculator
            ContentKind.Files      => "\uE8B7",  // Folder
            ContentKind.Snippet    => "\uE8C8",  // Paste / Snippet
            ContentKind.Sensitive  => "\uE72E",  // Lock (padlock)
            _                      => "\uE8C4",  // Page with text lines (fallback)
        };
    }

    /// <summary>Returns the Segoe Fluent Icons codepoint concatenated with the label, e.g. "\uE71D SQL" or "\uE943 JavaScript". Render the icon portion with FontFamily="Segoe Fluent Icons, Segoe MDL2 Assets".</summary>
    public static string GetClassificationHeader(ContentKind kind, string subtype, string? text = null)
    {
        var icon = GetClassificationIcon(kind, subtype, text);
        var label = GetClassificationLabel(kind, subtype, text);
        return $"{icon} {label}";
    }
}
