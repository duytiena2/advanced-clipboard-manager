using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace ClipboardManager.Core.Services;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PasswordMode
{
    Random,
    Passphrase,
}

public enum PasswordStrengthLevel
{
    Weak,
    Fair,
    Good,
    Strong,
    VeryStrong,
}

public sealed record PasswordStrength(
    PasswordStrengthLevel Level,
    double EntropyBits,
    int Score); // 1..5

/// <summary>User preferences for the password generator, persisted in settings.json.</summary>
public sealed class PasswordGeneratorOptions
{
    public const int MinLength = 4;
    public const int MaxLength = 128;
    public const int MinWords = 3;
    public const int MaxWords = 10;

    public PasswordMode Mode { get; set; } = PasswordMode.Random;

    // Random password options
    public int Length { get; set; } = 16;
    public bool IncludeUppercase { get; set; } = true;
    public bool IncludeLowercase { get; set; } = true;
    public bool IncludeDigits { get; set; } = true;
    public bool IncludeSymbols { get; set; } = true;
    public bool ExcludeAmbiguous { get; set; } = false;

    // Passphrase options
    public int WordCount { get; set; } = 4;
    public string Separator { get; set; } = "-";
    public bool CapitalizeWords { get; set; } = true;
    public bool IncludeNumber { get; set; } = true;

    // Clipboard security
    /// <summary>Automatically clear the OS clipboard after N seconds (0 = disabled). Only clears if clipboard still holds the generated password.</summary>
    public int AutoClearSeconds { get; set; } = 30;

    public PasswordGeneratorOptions Clone() => new()
    {
        Mode = Mode,
        Length = Length,
        IncludeUppercase = IncludeUppercase,
        IncludeLowercase = IncludeLowercase,
        IncludeDigits = IncludeDigits,
        IncludeSymbols = IncludeSymbols,
        ExcludeAmbiguous = ExcludeAmbiguous,
        WordCount = WordCount,
        Separator = Separator,
        CapitalizeWords = CapitalizeWords,
        IncludeNumber = IncludeNumber,
        AutoClearSeconds = AutoClearSeconds,
    };

    public PasswordGeneratorOptions Normalized()
    {
        var copy = Clone();
        copy.Length = Math.Clamp(copy.Length, MinLength, MaxLength);
        copy.WordCount = Math.Clamp(copy.WordCount, MinWords, MaxWords);
        copy.Separator ??= "-";
        if (copy.Separator.Length > 4) copy.Separator = copy.Separator[..4];
        copy.AutoClearSeconds = Math.Clamp(copy.AutoClearSeconds, 0, 600);

        if (!copy.IncludeUppercase && !copy.IncludeLowercase && !copy.IncludeDigits && !copy.IncludeSymbols)
        {
            copy.IncludeLowercase = true;
        }
        return copy;
    }
}

/// <summary>
/// Cryptographically secure offline password &amp; passphrase generator using <see cref="RandomNumberGenerator"/>.
/// </summary>
public static class PasswordGenerator
{
    public const string UppercaseChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
    public const string LowercaseChars = "abcdefghijklmnopqrstuvwxyz";
    public const string DigitChars = "0123456789";
    public const string SymbolChars = "!@#$%^&*()-_=+[]{}|;:,.?";
    public const string AmbiguousChars = "0Oo1lI|";

    public static int WordListSize => PassphraseWordList.Words.Length;
    public static IReadOnlyList<string> WordList => PassphraseWordList.Words;

    public static string Generate(PasswordGeneratorOptions? options = null)
    {
        var opt = (options ?? new PasswordGeneratorOptions()).Normalized();
        return opt.Mode == PasswordMode.Passphrase
            ? GeneratePassphrase(opt)
            : GenerateRandom(opt);
    }

    public static string GenerateRandom(PasswordGeneratorOptions? options = null)
    {
        var opt = (options ?? new PasswordGeneratorOptions()).Normalized();
        var groups = BuildCharacterGroups(opt);

        var combinedChars = new List<char>(128);
        foreach (var g in groups)
        {
            for (int i = 0; i < g.Length; i++) combinedChars.Add(g[i]);
        }

        var result = new char[opt.Length];
        int index = 0;

        // Guarantee at least one character from each enabled class when length permits.
        if (opt.Length >= groups.Count)
        {
            foreach (var group in groups)
            {
                result[index++] = group[RandomNumberGenerator.GetInt32(group.Length)];
            }
        }

        // Fill remaining positions uniformly from the combined character pool.
        while (index < opt.Length)
        {
            result[index++] = combinedChars[RandomNumberGenerator.GetInt32(combinedChars.Count)];
        }

        // Fisher-Yates shuffle with CSPRNG to eliminate positional bias.
        for (int i = result.Length - 1; i > 0; i--)
        {
            int j = RandomNumberGenerator.GetInt32(i + 1);
            (result[i], result[j]) = (result[j], result[i]);
        }

        return new string(result);
    }

    public static string GeneratePassphrase(PasswordGeneratorOptions? options = null)
    {
        var opt = (options ?? new PasswordGeneratorOptions()).Normalized();
        var words = PassphraseWordList.Words;
        var chosen = new string[opt.WordCount];

        for (int i = 0; i < opt.WordCount; i++)
        {
            var word = words[RandomNumberGenerator.GetInt32(words.Length)];
            if (opt.CapitalizeWords && word.Length > 0)
            {
                word = char.ToUpperInvariant(word[0]) + word[1..];
            }
            chosen[i] = word;
        }

        if (opt.IncludeNumber)
        {
            int targetWord = RandomNumberGenerator.GetInt32(chosen.Length);
            int digit = RandomNumberGenerator.GetInt32(10);
            chosen[targetWord] += digit.ToString();
        }

        return string.Join(opt.Separator, chosen);
    }

    public static PasswordStrength EvaluateStrength(string password, PasswordGeneratorOptions? options = null)
    {
        if (string.IsNullOrEmpty(password))
        {
            return new PasswordStrength(PasswordStrengthLevel.Weak, 0, 1);
        }

        double entropyBits;
        if (options is not null && options.Mode == PasswordMode.Passphrase)
        {
            var opt = options.Normalized();
            entropyBits = opt.WordCount * Math.Log2(WordListSize);
            if (opt.IncludeNumber)
            {
                // Choice of digit (10) and which word carries it (WordCount)
                entropyBits += Math.Log2(10.0 * opt.WordCount);
            }
        }
        else if (options is not null && options.Mode == PasswordMode.Random)
        {
            var opt = options.Normalized();
            int poolSize = BuildCharacterGroups(opt).Sum(g => g.Length);
            entropyBits = poolSize > 1 ? password.Length * Math.Log2(poolSize) : 0;
        }
        else
        {
            // Fallback heuristic from character classes present in the password.
            bool hasUpper = false, hasLower = false, hasDigit = false, hasSymbol = false;
            foreach (char c in password)
            {
                if (c is >= 'A' and <= 'Z') hasUpper = true;
                else if (c is >= 'a' and <= 'z') hasLower = true;
                else if (c is >= '0' and <= '9') hasDigit = true;
                else hasSymbol = true;
            }
            int pool = (hasUpper ? 26 : 0) + (hasLower ? 26 : 0) + (hasDigit ? 10 : 0) + (hasSymbol ? 24 : 0);
            entropyBits = pool > 1 ? password.Length * Math.Log2(pool) : 0;
        }

        var (level, score) = entropyBits switch
        {
            < 36 => (PasswordStrengthLevel.Weak, 1),
            < 52 => (PasswordStrengthLevel.Fair, 2),
            < 72 => (PasswordStrengthLevel.Good, 3),
            < 96 => (PasswordStrengthLevel.Strong, 4),
            _ => (PasswordStrengthLevel.VeryStrong, 5),
        };

        return new PasswordStrength(level, Math.Round(entropyBits, 1), score);
    }

    private static List<string> BuildCharacterGroups(PasswordGeneratorOptions opt)
    {
        var groups = new List<string>(4);
        if (opt.IncludeUppercase) groups.Add(FilterAmbiguous(UppercaseChars, opt.ExcludeAmbiguous));
        if (opt.IncludeLowercase) groups.Add(FilterAmbiguous(LowercaseChars, opt.ExcludeAmbiguous));
        if (opt.IncludeDigits) groups.Add(FilterAmbiguous(DigitChars, opt.ExcludeAmbiguous));
        if (opt.IncludeSymbols) groups.Add(FilterAmbiguous(SymbolChars, opt.ExcludeAmbiguous));
        if (groups.Count == 0) groups.Add(FilterAmbiguous(LowercaseChars, opt.ExcludeAmbiguous));
        return groups;
    }

    private static string FilterAmbiguous(string source, bool excludeAmbiguous)
    {
        if (!excludeAmbiguous) return source;
        return new string(source.Where(c => !AmbiguousChars.Contains(c)).ToArray());
    }
}
