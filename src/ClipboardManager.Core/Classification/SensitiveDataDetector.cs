using System.Text.RegularExpressions;

namespace ClipboardManager.Core.Classification;

/// <summary>
/// Detects secrets (API keys, tokens, private keys, credentials) using local linear-time regex rules only.
/// Nothing is ever sent off the machine.
/// </summary>
public static class SensitiveDataDetector
{
    // NonBacktracking guarantees O(N) linear time and eliminates ReDoS on untrusted clipboard input.
    private const RegexOptions Opts = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);
    private const int ScanHeadChars = 65_536;
    private const int ScanTailChars = 16_384;

    // (subtype, pattern) — ordered from most to least specific.
    private static readonly (string Subtype, Regex Pattern)[] Rules =
    {
        ("private-key", new Regex(@"-----BEGIN (?:RSA |EC |DSA |OPENSSH |ENCRYPTED |PGP |SSH2 ENCRYPTED )?PRIVATE KEY(?: BLOCK)?-----", Opts, MatchTimeout)),
        ("private-key", new Regex(@"PuTTY-User-Key-File-[23]:", Opts, MatchTimeout)),
        ("jwt", new Regex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\b", Opts, MatchTimeout)),
        ("aws-key", new Regex(@"\b(?:AKIA|ASIA)[0-9A-Z]{16}\b", Opts, MatchTimeout)),
        ("api-key", new Regex(@"\b(?:sk|pk|rk)_(?:live|test)_[A-Za-z0-9]{16,}\b", Opts, MatchTimeout)),           // Stripe-style
        ("api-key", new Regex(@"\bsk-(?:proj-|ant-)?[A-Za-z0-9_-]{20,}\b", Opts, MatchTimeout)),                    // OpenAI/Anthropic-style
        ("token", new Regex(@"\bgh[pousr]_[A-Za-z0-9]{36,}\b", Opts, MatchTimeout)),                                // GitHub classic
        ("token", new Regex(@"\bgithub_pat_[A-Za-z0-9_]{22,}\b", Opts, MatchTimeout)),                              // GitHub fine-grained
        ("token", new Regex(@"\bglpat-[A-Za-z0-9_-]{20,}\b", Opts, MatchTimeout)),                                  // GitLab PAT
        ("token", new Regex(@"\bnpm_[A-Za-z0-9]{36,}\b", Opts, MatchTimeout)),                                      // npm token
        ("token", new Regex(@"\bpypi-[A-Za-z0-9_-]{32,}\b", Opts, MatchTimeout)),                                   // PyPI token
        ("token", new Regex(@"\bhf_[A-Za-z0-9]{30,}\b", Opts, MatchTimeout)),                                       // HuggingFace token
        ("token", new Regex(@"\bxox[abprs]-[A-Za-z0-9-]{10,}\b", Opts, MatchTimeout)),                              // Slack
        ("token", new Regex(@"\bAIza[0-9A-Za-z_-]{35}\b", Opts, MatchTimeout)),                                     // Google API key
        ("auth-header", new Regex(@"(?:^|\bAuthorization\s*:\s*)(?:Bearer|Basic)\s+[A-Za-z0-9._~+/=-]{16,}", Opts | RegexOptions.IgnoreCase | RegexOptions.Multiline, MatchTimeout)),
        ("password", new Regex(@"^\s*(?:export\s+)?[A-Za-z0-9_.-]*(?:password|passwd|pwd|passphrase|secret|api[_-]?key|access[_-]?token|auth[_-]?token)\s*[:=]\s*[""']?[^\s""'=][^\s""']{3,}[""']?\s*$", Opts | RegexOptions.IgnoreCase | RegexOptions.Multiline, MatchTimeout)),
        ("password", new Regex(@"^\s*token\s*[:=]\s*[""']?[^\s""'=][^\s""']{3,}[""']?\s*$", Opts | RegexOptions.IgnoreCase | RegexOptions.Multiline, MatchTimeout)),
        ("connection-string", new Regex(@"(?:^|;)\s*(?:Password|Pwd)\s*=\s*[^;\r\n]+", Opts | RegexOptions.IgnoreCase | RegexOptions.Multiline, MatchTimeout)),
        ("connection-string", new Regex(@"\b[a-z][a-z0-9+.-]*://[^\s:/@]+:[^\s@/]+@[^\s]+", Opts | RegexOptions.IgnoreCase, MatchTimeout)), // scheme://user:pass@host
    };

    /// <summary>Returns the secret subtype, or null when the text does not look sensitive.</summary>
    public static string? Detect(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        // Fast unbounded check for private keys so large bundles (> 20 KB) can never bypass NeverStorePrivateKeys.
        if (text.Contains("PRIVATE KEY-----", StringComparison.Ordinal) ||
            text.Contains("PRIVATE KEY BLOCK-----", StringComparison.Ordinal) ||
            text.Contains("PuTTY-User-Key-File-", StringComparison.Ordinal))
        {
            return "private-key";
        }

        var trimmed = text.Trim();
        // Scan head (and tail if huge) to catch secrets anywhere in large pasted logs/configs without excessive CPU.
        if (trimmed.Length <= ScanHeadChars)
        {
            var hit = MatchRules(trimmed);
            if (hit is not null) return hit;
        }
        else
        {
            var headHit = MatchRules(trimmed[..ScanHeadChars]);
            if (headHit is not null) return headHit;
            var tailHit = MatchRules(trimmed[^ScanTailChars..]);
            if (tailHit is not null) return tailHit;
            return null;
        }

        if (LooksLikeTokenizedUrl(trimmed)) return "token-url";
        if (LooksLikePaymentCard(trimmed)) return "payment-card";
        if (LooksLikeRandomPassword(trimmed)) return "password";
        return LooksLikeRandomSecret(trimmed) ? "token" : null;
    }

    private static readonly HashSet<string> StrongUrlSecretParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "access_token", "id_token", "refresh_token", "auth_token", "reset_token",
        "magic_token", "session_token", "private_token", "token",
        "api_key", "apikey", "client_secret", "secret",
        "password", "passwd", "pwd",
        "x-amz-signature", "x-amz-security-token", "x-goog-signature", "x-goog-credential", "sas",
    };

    private static readonly HashSet<string> LongUrlSecretParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "sig", "signature", "auth", "key", "session", "session_id",
    };

    /// <summary>
    /// Detects HTTP(S) URLs carrying sensitive query/fragment parameters (OAuth tokens, presigned S3/GCS signatures, magic login links).
    /// Linear-time parser (no regex backtracking) with length thresholds to avoid false positives on benign params like ?code=200.
    /// </summary>
    internal static bool LooksLikeTokenizedUrl(string text)
    {
        if (text.Length > 8192) return false;
        int schemeIdx = text.IndexOf("https://", StringComparison.OrdinalIgnoreCase);
        if (schemeIdx < 0) schemeIdx = text.IndexOf("http://", StringComparison.OrdinalIgnoreCase);
        if (schemeIdx < 0) return false;

        int endIdx = schemeIdx;
        while (endIdx < text.Length && !char.IsWhiteSpace(text[endIdx])) endIdx++;
        var url = text[schemeIdx..endIdx];
        int qIdx = url.IndexOf('?');
        int hIdx = url.IndexOf('#');
        if (qIdx < 0 && hIdx < 0) return false;

        if (qIdx >= 0)
        {
            var query = hIdx > qIdx ? url[(qIdx + 1)..hIdx] : url[(qIdx + 1)..];
            if (HasSensitiveUrlParams(query)) return true;
        }
        if (hIdx >= 0)
        {
            var frag = url[(hIdx + 1)..];
            if (HasSensitiveUrlParams(frag)) return true;
        }
        return false;
    }

    private static bool HasSensitiveUrlParams(string segment)
    {
        foreach (var part in segment.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0 || eq >= part.Length - 1) continue;
            var key = part[..eq];
            var val = part[(eq + 1)..];
            if (StrongUrlSecretParams.Contains(key) && val.Length >= 8) return true;
            if (LongUrlSecretParams.Contains(key) && val.Length >= 16) return true;
        }
        return false;
    }

    /// <summary>
    /// Detects standalone payment card numbers (Visa, Mastercard, Amex, Discover, JCB, UnionPay) validated with IIN prefix + Luhn checksum.
    /// </summary>
    internal static bool LooksLikePaymentCard(string s)
    {
        if (s.Length < 13 || s.Length > 25) return false;
        if (s[0] == '-' || s[^1] == '-') return false;

        Span<int> digits = stackalloc int[25];
        int count = 0;
        foreach (char c in s)
        {
            if (c is >= '0' and <= '9')
            {
                digits[count++] = c - '0';
            }
            else if (c is not (' ' or '-'))
            {
                return false;
            }
        }
        if (count < 13 || count > 19) return false;

        // Reject trivial all-identical digit strings.
        bool allSame = true;
        for (int i = 1; i < count; i++)
        {
            if (digits[i] != digits[0]) { allSame = false; break; }
        }
        if (allSame) return false;

        int p2 = digits[0] * 10 + digits[1];
        int p3 = p2 * 10 + digits[2];
        int p4 = p3 * 10 + digits[3];

        bool validIin =
            (digits[0] == 4 && count is 13 or 16 or 19) ||                                  // Visa
            ((p2 is >= 51 and <= 55 || p4 is >= 2221 and <= 2720) && count == 16) ||         // Mastercard
            (p2 is 34 or 37 && count == 15) ||                                               // American Express
            ((p4 == 6011 || p2 == 65 || p3 is >= 644 and <= 649) && count == 16) ||          // Discover
            (p4 is >= 3528 and <= 3589 && count == 16) ||                                    // JCB
            (p2 == 62 && count is >= 16 and <= 19);                                          // UnionPay

        if (!validIin) return false;

        int sum = 0;
        bool dbl = false;
        for (int i = count - 1; i >= 0; i--)
        {
            int d = digits[i];
            if (dbl)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            dbl = !dbl;
        }
        return sum % 10 == 0;
    }

    private static string? MatchRules(string sample)
    {
        foreach (var (subtype, pattern) in Rules)
        {
            try
            {
                if (pattern.IsMatch(sample)) return subtype;
            }
            catch (RegexMatchTimeoutException)
            {
                // Keep evaluating remaining rules safely.
            }
        }
        return null;
    }

    /// <summary>
    /// Single-token generated password (12..128 chars) combining upper, lower, digit and symbol with high entropy.
    /// Rejects URLs and file paths to avoid false positives.
    /// </summary>
    internal static bool LooksLikeRandomPassword(string s)
    {
        if (s.Length < 12 || s.Length > 128) return false;
        if (s.Contains("://", StringComparison.Ordinal) || s.StartsWith('/') || s.StartsWith("./", StringComparison.Ordinal) ||
            s.StartsWith("\\\\", StringComparison.Ordinal) || (s.Length >= 3 && char.IsAsciiLetter(s[0]) && s[1] == ':' && s[2] is '\\' or '/'))
            return false;

        bool upper = false, lower = false, digit = false, symbol = false;
        foreach (var c in s)
        {
            if (c < 0x21 || c > 0x7E) return false; // must be single-token printable ASCII (no whitespace)
            if (char.IsAsciiLetterUpper(c)) upper = true;
            else if (char.IsAsciiLetterLower(c)) lower = true;
            else if (char.IsAsciiDigit(c)) digit = true;
            else if (c is not ('_' or '-' or '.' or '/' or '+' or '=')) symbol = true;
        }
        if (!(upper && lower && digit && symbol)) return false;
        return ShannonEntropy(s) >= 3.4;
    }

    /// <summary>
    /// Single "word" of 24+ chars mixing upper, lower and digits with high entropy — typical for generated keys.
    /// </summary>
    internal static bool LooksLikeRandomSecret(string s)
    {
        if (s.Length < 24 || s.Length > 512) return false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c)) return false;
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '+' or '/' or '=')) return false;
        }
        bool upper = false, lower = false, digit = false;
        foreach (var c in s)
        {
            upper |= char.IsAsciiLetterUpper(c);
            lower |= char.IsAsciiLetterLower(c);
            digit |= char.IsAsciiDigit(c);
        }
        if (!(upper && lower && digit)) return false;
        return ShannonEntropy(s) >= 4.0;
    }

    internal static double ShannonEntropy(string s)
    {
        var counts = new Dictionary<char, int>();
        foreach (var c in s) counts[c] = counts.TryGetValue(c, out var n) ? n + 1 : 1;
        double entropy = 0;
        foreach (var n in counts.Values)
        {
            double p = (double)n / s.Length;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }
}
