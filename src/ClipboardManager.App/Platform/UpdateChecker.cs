using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ClipboardManager.App.Platform;

public sealed record UpdateInfo(string TagName, Version Version, string ReleaseUrl, string? DownloadUrl, string? AssetName, string? Sha256SumsUrl, string? Body);
public sealed record InstallerDownloadResult(string? FilePath, bool HashVerified, string? Error);

/// <summary>Checks GitHub Releases for newer versions of the app with strict URL and SHA-256 verification.</summary>
internal static class UpdateChecker
{
    private const string RepoOwner = "duytiena2";
    private const string RepoName = "advanced-clipboard-manager";
    private static readonly Regex SafeTagRx = new(@"^[0-9A-Za-z._-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly string[] AllowedDownloadHosts =
    {
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    };

    private static readonly HttpClient HttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 5,
    })
    { Timeout = TimeSpan.FromSeconds(30) };

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is not null ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 1, 0);
        }
    }

    public static string CurrentVersionString => $"{CurrentVersion.Major}.{CurrentVersion.Minor}.{CurrentVersion.Build}";

    internal static bool IsAllowedReleaseUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith($"/{RepoOwner}/{RepoName}/", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAllowedDownloadUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var host in AllowedDownloadHosts)
        {
            if (uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
            {
                if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                    return uri.AbsolutePath.StartsWith($"/{RepoOwner}/{RepoName}/releases/download/", StringComparison.OrdinalIgnoreCase);
                return true;
            }
        }
        return false;
    }

    public static async Task<UpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest");
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("AdvancedClipboardManager", CurrentVersionString));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.v3+json"));

            using var res = await HttpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode) return null;

            var json = await res.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("tag_name", out var tagProp)) return null;
            var tag = tagProp.GetString()?.Trim();
            if (string.IsNullOrWhiteSpace(tag) || !SafeTagRx.IsMatch(tag)) return null;

            var cleanTag = tag.TrimStart('v', 'V');
            int dash = cleanTag.IndexOf('-');
            var versionPart = dash > 0 ? cleanTag[..dash] : cleanTag;

            if (!Version.TryParse(versionPart, out var remoteVersion))
            {
                if (!Version.TryParse(versionPart + ".0", out remoteVersion)) return null;
            }

            var current = CurrentVersion;
            if (remoteVersion <= current) return null;

            var fallbackUrl = $"https://github.com/{RepoOwner}/{RepoName}/releases/latest";
            var rawHtmlUrl = root.TryGetProperty("html_url", out var htmlProp) ? htmlProp.GetString() : null;
            var htmlUrl = IsAllowedReleaseUrl(rawHtmlUrl) ? rawHtmlUrl! : fallbackUrl;

            var body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : null;

            string? downloadUrl = null;
            string? assetName = null;
            string? sha256SumsUrl = null;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (string.IsNullOrWhiteSpace(name) || !IsAllowedDownloadUrl(url)) continue;

                    if (name.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        sha256SumsUrl = url;
                        continue;
                    }
                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
                        {
                            downloadUrl = url;
                            assetName = name;
                        }
                        else if (downloadUrl is null)
                        {
                            downloadUrl = url;
                            assetName = name;
                        }
                    }
                }
            }

            return new UpdateInfo(tag, remoteVersion, htmlUrl, downloadUrl, assetName, sha256SumsUrl, body);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }

    public static async Task<InstallerDownloadResult> DownloadAndVerifyInstallerAsync(
        UpdateInfo update, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl) || !IsAllowedDownloadUrl(update.DownloadUrl))
            return new(null, false, "Download URL is missing or untrusted.");
        if (!SafeTagRx.IsMatch(update.TagName))
            return new(null, false, "Release tag contains invalid characters.");
        if (string.IsNullOrWhiteSpace(update.Sha256SumsUrl) || !IsAllowedDownloadUrl(update.Sha256SumsUrl) || string.IsNullOrWhiteSpace(update.AssetName))
            return new(null, false, "Release does not provide SHA256SUMS.txt verification.");

        string? expectedHash = await FetchExpectedSha256Async(update.Sha256SumsUrl, update.AssetName, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(expectedHash))
            return new(null, false, "Could not find a valid SHA-256 checksum for this installer.");

        // Download into a private per-user subfolder under DataFolder rather than shared %TEMP%.
        var updatesDir = Path.Combine(PackageInfo.DataFolder, "updates");
        Directory.CreateDirectory(updatesDir);
        var finalPath = Path.Combine(updatesDir, $"AdvancedClipboardManager-Setup-{update.TagName}.exe");
        var tempPath = Path.Combine(updatesDir, $"{Guid.NewGuid():N}.download");

        try
        {
            using var response = await HttpClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (!IsAllowedDownloadUrl(response.RequestMessage?.RequestUri?.ToString()))
                return new(null, false, "Redirected to an untrusted host.");

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            await using (var contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, useAsync: true))
            {
                var buffer = new byte[8192];
                long totalRead = 0;
                int bytesRead;
                while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer, 0, bytesRead, cancellationToken).ConfigureAwait(false);
                    totalRead += bytesRead;
                    if (totalBytes > 0 && progress is not null)
                        progress.Report((int)((totalRead * 100) / totalBytes));
                }
            }

            string actualHash;
            await using (var verifyStream = new FileStream(tempPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                actualHash = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            }

            if (!CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.ASCII.GetBytes(actualHash),
                    System.Text.Encoding.ASCII.GetBytes(expectedHash.ToLowerInvariant())))
            {
                TryDelete(tempPath);
                return new(null, false, "SHA-256 checksum mismatch; aborted installation.");
            }

            File.Move(tempPath, finalPath, overwrite: true);
            return new(finalPath, true, null);
        }
        catch (Exception ex)
        {
            TryDelete(tempPath);
            App.Log(ex);
            return new(null, false, ex.Message);
        }
    }

    private static async Task<string?> FetchExpectedSha256Async(string sumsUrl, string assetName, CancellationToken ct)
    {
        try
        {
            using var res = await HttpClient.GetAsync(sumsUrl, ct).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode || !IsAllowedDownloadUrl(res.RequestMessage?.RequestUri?.ToString())) return null;
            var body = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            foreach (var rawLine in body.Split('\n'))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                // Format: "<64-hex>  <filename>" or "<64-hex> *<filename>"
                var parts = line.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 2) continue;
                var hash = parts[0].Trim();
                var name = parts[1].Trim().TrimStart('*');
                if (hash.Length == 64 && IsHex(hash) &&
                    (name.Equals(assetName, StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileName(name).Equals(assetName, StringComparison.OrdinalIgnoreCase)))
                {
                    return hash;
                }
            }
            return null;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }

    private static bool IsHex(string s)
    {
        foreach (var c in s)
            if (!Uri.IsHexDigit(c)) return false;
        return true;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
