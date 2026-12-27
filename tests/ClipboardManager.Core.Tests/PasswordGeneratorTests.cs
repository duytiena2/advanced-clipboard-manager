using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Services;

namespace ClipboardManager.Core.Tests;

public sealed class PasswordGeneratorTests
{
    [Test]
    public void Random_DefaultOptions_Generates16CharWithAllClasses()
    {
        for (int i = 0; i < 30; i++)
        {
            var pwd = PasswordGenerator.Generate();
            Assert.Equal(16, pwd.Length);
            Assert.True(pwd.Any(char.IsUpper), $"Missing uppercase in '{pwd}'");
            Assert.True(pwd.Any(char.IsLower), $"Missing lowercase in '{pwd}'");
            Assert.True(pwd.Any(char.IsDigit), $"Missing digit in '{pwd}'");
            Assert.True(pwd.Any(c => PasswordGenerator.SymbolChars.Contains(c)), $"Missing symbol in '{pwd}'");
        }
    }

    [Test]
    public void Random_ClampsLength_And_FallsBackWhenAllClassesUnchecked()
    {
        var tooShort = PasswordGenerator.GenerateRandom(new PasswordGeneratorOptions { Length = 1 });
        Assert.Equal(PasswordGeneratorOptions.MinLength, tooShort.Length);

        var tooLong = PasswordGenerator.GenerateRandom(new PasswordGeneratorOptions { Length = 999 });
        Assert.Equal(PasswordGeneratorOptions.MaxLength, tooLong.Length);

        var allOff = PasswordGenerator.GenerateRandom(new PasswordGeneratorOptions
        {
            Length = 12,
            IncludeUppercase = false,
            IncludeLowercase = false,
            IncludeDigits = false,
            IncludeSymbols = false,
        });
        Assert.Equal(12, allOff.Length);
        Assert.True(allOff.All(c => c is >= 'a' and <= 'z'));
    }

    [Test]
    public void Random_ExcludeAmbiguous_NeverContainsAmbiguousChars()
    {
        var opt = new PasswordGeneratorOptions
        {
            Length = 48,
            IncludeUppercase = true,
            IncludeLowercase = true,
            IncludeDigits = true,
            IncludeSymbols = true,
            ExcludeAmbiguous = true,
        };

        for (int i = 0; i < 50; i++)
        {
            var pwd = PasswordGenerator.GenerateRandom(opt);
            Assert.Equal(48, pwd.Length);
            Assert.False(pwd.Any(c => PasswordGenerator.AmbiguousChars.Contains(c)), $"Ambiguous char found in '{pwd}'");
        }
    }

    [Test]
    public void Random_ProducesUniqueValues()
    {
        var set = new HashSet<string>();
        for (int i = 0; i < 100; i++)
        {
            Assert.True(set.Add(PasswordGenerator.Generate()));
        }
    }

    [Test]
    public void Passphrase_RespectsWordCountSeparatorCapitalizeAndNumber()
    {
        var opt = new PasswordGeneratorOptions
        {
            Mode = PasswordMode.Passphrase,
            WordCount = 5,
            Separator = ".",
            CapitalizeWords = true,
            IncludeNumber = true,
        };

        var phrase = PasswordGenerator.Generate(opt);
        var parts = phrase.Split('.');
        Assert.Equal(5, parts.Length);
        Assert.True(parts.All(p => char.IsUpper(p[0])), $"Expected capitalized words: '{phrase}'");
        Assert.True(phrase.Any(char.IsDigit), $"Expected at least one digit: '{phrase}'");

        var plain = PasswordGenerator.Generate(new PasswordGeneratorOptions
        {
            Mode = PasswordMode.Passphrase,
            WordCount = 4,
            Separator = "-",
            CapitalizeWords = false,
            IncludeNumber = false,
        });
        var plainParts = plain.Split('-');
        Assert.Equal(4, plainParts.Length);
        Assert.True(plainParts.All(p => p.All(c => c is >= 'a' and <= 'z')), $"Expected lowercase words without digits: '{plain}'");
    }

    [Test]
    public void WordList_HasHighEntropyAndNoDuplicates()
    {
        Assert.True(PasswordGenerator.WordListSize >= 512, $"Expected >= 512 words, got {PasswordGenerator.WordListSize}");
        var unique = new HashSet<string>(PasswordGenerator.WordList, StringComparer.Ordinal);
        Assert.Equal(PasswordGenerator.WordList.Count, unique.Count);
        Assert.True(PasswordGenerator.WordList.All(w => w.Length >= 4 && w.All(c => c is >= 'a' and <= 'z')));
    }

    [Test]
    public void StrengthEvaluation_ScalesWithEntropy()
    {
        var weakOpt = new PasswordGeneratorOptions
        {
            Mode = PasswordMode.Random,
            Length = 6,
            IncludeUppercase = false,
            IncludeLowercase = false,
            IncludeDigits = true,
            IncludeSymbols = false,
        };
        var weak = PasswordGenerator.EvaluateStrength(PasswordGenerator.Generate(weakOpt), weakOpt);
        Assert.Equal(PasswordStrengthLevel.Weak, weak.Level);
        Assert.Equal(1, weak.Score);

        var strongOpt = new PasswordGeneratorOptions { Mode = PasswordMode.Random, Length = 20 };
        var strong = PasswordGenerator.EvaluateStrength(PasswordGenerator.Generate(strongOpt), strongOpt);
        Assert.Equal(PasswordStrengthLevel.VeryStrong, strong.Level);
        Assert.Equal(5, strong.Score);
        Assert.True(strong.EntropyBits > 100);

        var phraseOpt = new PasswordGeneratorOptions { Mode = PasswordMode.Passphrase, WordCount = 6, IncludeNumber = true };
        var phraseStrength = PasswordGenerator.EvaluateStrength(PasswordGenerator.Generate(phraseOpt), phraseOpt);
        Assert.True(phraseStrength.Level >= PasswordStrengthLevel.Good);
        Assert.True(phraseStrength.EntropyBits >= 60);

        // Heuristic evaluation without options
        var heuristic = PasswordGenerator.EvaluateStrength("Ab3!xY9@kL2#mN5$");
        Assert.True(heuristic.Level >= PasswordStrengthLevel.Strong);
    }

    [Test]
    public void Settings_PasswordGeneratorOptions_Roundtrip_And_BackCompat()
    {
        var dir = Path.Combine(Path.GetTempPath(), "acm-passgen-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "settings.json");
            var settings = new AppSettings();
            settings.PasswordGenerator = new PasswordGeneratorOptions
            {
                Mode = PasswordMode.Passphrase,
                Length = 24,
                IncludeSymbols = false,
                ExcludeAmbiguous = true,
                WordCount = 6,
                Separator = "_",
                CapitalizeWords = false,
                IncludeNumber = true,
                AutoClearSeconds = 60,
            };
            settings.Save(path);

            var loaded = AppSettings.Load(path);
            Assert.Equal(PasswordMode.Passphrase, loaded.PasswordGenerator.Mode);
            Assert.Equal(24, loaded.PasswordGenerator.Length);
            Assert.False(loaded.PasswordGenerator.IncludeSymbols);
            Assert.True(loaded.PasswordGenerator.ExcludeAmbiguous);
            Assert.Equal(6, loaded.PasswordGenerator.WordCount);
            Assert.Equal("_", loaded.PasswordGenerator.Separator);
            Assert.False(loaded.PasswordGenerator.CapitalizeWords);
            Assert.True(loaded.PasswordGenerator.IncludeNumber);
            Assert.Equal(60, loaded.PasswordGenerator.AutoClearSeconds);

            // Legacy JSON without PasswordGenerator property still loads cleanly with defaults.
            File.WriteAllText(path, "{\"Language\":\"vi\"}");
            var legacy = AppSettings.Load(path);
            Assert.NotNull(legacy.PasswordGenerator);
            Assert.Equal(16, legacy.PasswordGenerator.Length);
            Assert.Equal(30, legacy.PasswordGenerator.AutoClearSeconds);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Test]
    public void TemplateEngine_ExpandsPasswordAndPassphraseVariables()
    {
        var p1 = TemplateEngine.Expand("pw={password}");
        Assert.True(p1.StartsWith("pw="));
        Assert.Equal(3 + 16, p1.Length);

        var p2 = TemplateEngine.Expand("{password:24}");
        Assert.Equal(24, p2.Length);

        var pp = TemplateEngine.Expand("{passphrase:5}");
        Assert.Equal(5, pp.Split('-').Length);

        // Escaped braces remain literal
        Assert.Equal("{password}", TemplateEngine.Expand("{{password}}"));
        Assert.False(TemplateEngine.ContainsSecretVariable("{{password}}"));

        // Invalid length format left unchanged
        Assert.Equal("{password:abc}", TemplateEngine.Expand("{password:abc}"));
        Assert.False(TemplateEngine.ContainsSecretVariable("{password:abc}"));

        Assert.True(TemplateEngine.ContainsSecretVariable("Token: {password}"));
        Assert.True(TemplateEngine.ContainsSecretVariable("Key: {password:20}"));
        Assert.True(TemplateEngine.ContainsSecretVariable("Phrase: {passphrase:4}"));
        Assert.False(TemplateEngine.ContainsSecretVariable("Today: {date} {uuid}"));
    }

    [Test]
    public void Snippet_WithPasswordVariable_MarksPayloadSensitive()
    {
        var dir = Path.Combine(Path.GetTempPath(), "acm-passgen-svc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AppSettings { EncryptDatabase = false };
            using var svc = new ClipboardService(dir, settings, enableFullText: false);

            var secretSnippet = svc.SaveSnippet("New DB Cred", "pass={password:20}");
            var normalSnippet = svc.SaveSnippet("Date Stamp", "date={date:yyyy-MM-dd}");

            var secretPayload = svc.LoadPayload(secretSnippet);
            Assert.NotNull(secretPayload);
            Assert.True(secretPayload!.IsSensitive, "Snippet with {password} must be marked sensitive");
            Assert.Equal(5 + 20, secretPayload.Text!.Length);

            var normalPayload = svc.LoadPayload(normalSnippet);
            Assert.NotNull(normalPayload);
            Assert.False(normalPayload!.IsSensitive, "Normal snippet without secret variable should not be sensitive");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
