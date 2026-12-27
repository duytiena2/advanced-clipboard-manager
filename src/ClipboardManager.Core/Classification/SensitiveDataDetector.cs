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

        if (LooksLikeRandomPassword(trimmed)) return "password";
        return LooksLikeRandomSecret(trimmed) ? "token" : null;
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
