using ClipboardManager.Core.Models;

namespace ClipboardManager.Core.Services;

/// <summary>expires_at = created_at + retention(kind). Pinned items never expire.</summary>
public sealed class ExpirationPolicy
{
    private readonly AppSettings _settings;

    public ExpirationPolicy(AppSettings settings) => _settings = settings;

    public TimeSpan? RetentionFor(ContentKind kind, string subtype)
    {
        if (kind == ContentKind.Sensitive && subtype == "password" && _settings.RetentionMinutes.TryGetValue("password", out var pw))
            return pw > 0 ? TimeSpan.FromMinutes(pw) : null;
        if (kind == ContentKind.Number && subtype.Equals("otp", StringComparison.OrdinalIgnoreCase) &&
            _settings.RetentionMinutes.TryGetValue("otp", out var otp))
            return otp > 0 ? TimeSpan.FromMinutes(otp) : null;
        if (kind == ContentKind.Text &&
            subtype.ToLowerInvariant() is "ultraviewer" or "teamviewer" or "anydesk" or "remote-desktop" &&
            _settings.RetentionMinutes.TryGetValue("remote-desktop", out var rdp))
            return rdp > 0 ? TimeSpan.FromMinutes(rdp) : null;
        return _settings.RetentionMinutes.TryGetValue(kind.ToString(), out var m) && m > 0 ? TimeSpan.FromMinutes(m) : null;
    }

    public DateTimeOffset? ExpiresAt(ClipboardItem item, DateTimeOffset from)
    {
        if (item.IsPinned && !item.IsSensitive) return null;
        var retention = RetentionFor(item.Kind, item.Subtype);
        return retention is null ? null : from + retention.Value;
    }
}
