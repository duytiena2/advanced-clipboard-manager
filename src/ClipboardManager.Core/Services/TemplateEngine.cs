using System.Globalization;
using System.Text;

namespace ClipboardManager.Core.Services;

/// <summary>Values available to a snippet template.</summary>
public sealed class TemplateContext
{
    /// <summary>Local time used for {date}/{time}.</summary>
    public DateTime Now { get; init; } = DateTime.Now;
    public CultureInfo Culture { get; init; } = CultureInfo.CurrentCulture;
    /// <summary>Current clipboard text for {clipboard} (read lazily, only when the template uses it).</summary>
    public Func<string?> Clipboard { get; init; } = () => null;
    /// <summary>Options used for {password} / {passphrase} variables.</summary>
    public PasswordGeneratorOptions? PasswordOptions { get; init; }
}

/// <summary>
/// Expands snippet variables:
/// {date} {time} {datetime} — current local date/time in the user's format;
/// {date:yyyy-MM-dd} {time:HH:mm:ss} — custom .NET format;
/// {clipboard} — current clipboard text; {uuid} — a new GUID;
/// {password} / {password:16} — cryptographically secure random password;
/// {passphrase} / {passphrase:4} — memorable random passphrase;
/// {{ and }} — literal braces.
/// Unknown variables are left unchanged.
/// </summary>
public static class TemplateEngine
{
    public static IReadOnlyList<(string Variable, string Description)> Variables { get; } = new[]
    {
        ("{date}", "today's date"),
        ("{time}", "current time"),
        ("{datetime}", "date and time"),
        ("{date:dd/MM/yyyy}", "date in a custom format"),
        ("{clipboard}", "current clipboard text"),
        ("{uuid}", "a new unique id"),
        ("{password}", "a secure random password"),
        ("{password:20}", "a 20-character random password"),
        ("{passphrase}", "a memorable passphrase"),
    };

    public static bool HasVariables(string template) => template.Contains('{');

    /// <summary>Returns true if the template expands a generated secret ({password} or {passphrase}).</summary>
    public static bool ContainsSecretVariable(string? template)
    {
        if (string.IsNullOrEmpty(template) || !template.Contains('{')) return false;
        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{') { i++; continue; }
            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}') { i++; continue; }
            if (c != '{') continue;

            int end = template.IndexOf('}', i + 1);
            if (end < 0) break;
            int nestedOpen = template.IndexOf('{', i + 1);
            if (nestedOpen >= 0 && nestedOpen < end)
            {
                i = nestedOpen - 1;
                continue;
            }
            var token = template[(i + 1)..end];
            int colon = token.IndexOf(':');
            var name = (colon < 0 ? token : token[..colon]).Trim().ToLowerInvariant();
            var format = colon < 0 ? null : token[(colon + 1)..].Trim();

            if (name == "password" && (format is null || int.TryParse(format, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                return true;
            if (name == "passphrase" && (format is null || int.TryParse(format, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                return true;
            i = end;
        }
        return false;
    }

    public static string Expand(string template, TemplateContext? ctx = null)
    {
        ctx ??= new TemplateContext();
        var sb = new StringBuilder(template.Length);
        string? clipboard = null;
        string Clipboard() => clipboard ??= ctx.Clipboard() ?? "";

        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{') { sb.Append('{'); i++; continue; }
            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}') { sb.Append('}'); i++; continue; }
            if (c != '{') { sb.Append(c); continue; }

            int end = template.IndexOf('}', i + 1);
            if (end < 0) { sb.Append(template, i, template.Length - i); break; }
            int nestedOpen = template.IndexOf('{', i + 1);
            if (nestedOpen >= 0 && nestedOpen < end)
            {
                // Advance to the inner '{' so "{hello {date}}" still expands {date}.
                sb.Append(template, i, nestedOpen - i);
                i = nestedOpen - 1;
                continue;
            }
            var token = template[(i + 1)..end];
            int colon = token.IndexOf(':');
            var name = (colon < 0 ? token : token[..colon]).Trim().ToLowerInvariant();
            var format = colon < 0 ? null : token[(colon + 1)..];

            string? value = name switch
            {
                "date" => Format(ctx.Now, format ?? "d", ctx.Culture),
                "time" => Format(ctx.Now, format ?? "t", ctx.Culture),
                "datetime" => Format(ctx.Now, format ?? "g", ctx.Culture),
                "uuid" or "guid" when format is null => Guid.NewGuid().ToString(),
                "clipboard" when format is null => Clipboard(),
                "password" => GeneratePasswordToken(format, ctx.PasswordOptions),
                "passphrase" => GeneratePassphraseToken(format, ctx.PasswordOptions),
                _ => null,
            };
            if (value is null) sb.Append(template, i, end - i + 1); // unknown: keep as typed
            else sb.Append(value);
            i = end;
        }
        return sb.ToString();
    }

    private static string? Format(DateTime when, string format, CultureInfo culture)
    {
        try { return when.ToString(format, culture); }
        catch (FormatException) { return null; }
    }

    private static string? GeneratePasswordToken(string? format, PasswordGeneratorOptions? baseOptions)
    {
        var opt = (baseOptions ?? new PasswordGeneratorOptions()).Clone();
        opt.Mode = PasswordMode.Random;
        if (format is not null)
        {
            if (!int.TryParse(format.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int len))
                return null;
            opt.Length = len;
        }
        return PasswordGenerator.GenerateRandom(opt);
    }

    private static string? GeneratePassphraseToken(string? format, PasswordGeneratorOptions? baseOptions)
    {
        var opt = (baseOptions ?? new PasswordGeneratorOptions()).Clone();
        opt.Mode = PasswordMode.Passphrase;
        if (format is not null)
        {
            if (!int.TryParse(format.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int words))
                return null;
            opt.WordCount = words;
        }
        return PasswordGenerator.GeneratePassphrase(opt);
    }
}
