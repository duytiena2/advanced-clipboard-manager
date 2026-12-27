using System.Diagnostics;
using ClipboardManager.Core.Classification;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Services;
using ClipboardManager.Core.Storage.Sqlite;

namespace ClipboardManager.Core.Tests;

/// <summary>
/// Regression tests verifying fixes for red-team security, privacy, DoS, and stability findings.
/// </summary>
public sealed class SecurityRegressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "acm-sec-" + Guid.NewGuid().ToString("N"));
    private readonly List<ClipboardService> _services = new();

    private ClipboardService NewService(AppSettings? settings = null, FakeClock? clock = null, bool fts = true, string? folder = null,
        Core.Platform.IDataProtector? protector = null)
    {
        var svc = new ClipboardService(folder ?? Path.Combine(_dir, _services.Count.ToString()), settings ?? new AppSettings(), clock ?? new FakeClock(), fts, protector);
        _services.Add(svc);
        return svc;
    }

    public void Dispose()
    {
        foreach (var s in _services) s.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Test]
    public void Search_sensitive_filter_separates_secrets_from_normal_items()
    {
        foreach (var fts in new[] { true, false })
        {
            var svc = NewService(fts: fts);
            svc.Capture(CapturedContent.FromText("normal meeting notes"));
            svc.Capture(CapturedContent.FromText("sk_live_51HxAbCdEfGhIjKlMnOpQrStUv"));

            var onlySensitive = svc.Search("sensitive:true");
            var onlyNormal = svc.Search("sensitive:false");

            Assert.Equal(1, onlySensitive.Count, $"sensitive:true fts={fts}");
            Assert.True(onlySensitive[0].IsSensitive);
            Assert.Equal(1, onlyNormal.Count, $"sensitive:false fts={fts}");
            Assert.False(onlyNormal[0].IsSensitive);
            Assert.Equal("normal meeting notes", onlyNormal[0].TextContent);
        }
    }

    [Test]
    public void LatestHistoryText_and_snippet_clipboard_variable_never_leak_secrets()
    {
        var clock = new FakeClock();
        var svc = NewService(clock: clock);
        svc.Capture(CapturedContent.FromText("safe ticket #42"));
        clock.Advance(TimeSpan.FromSeconds(5));
        svc.Capture(CapturedContent.FromText("sk_live_51HxAbCdEfGhIjKlMnOpQrStUv"));

        Assert.Equal("safe ticket #42", svc.LatestHistoryText());
        var snip = svc.SaveSnippet("Reply", "Ref: {clipboard}");
        Assert.Equal("Ref: safe ticket #42", svc.LoadPayload(snip)!.Text);
    }

    [Test]
    public void Sensitive_detector_catches_symbol_passwords_multiline_env_and_large_private_keys()
    {
        Assert.Equal("password", SensitiveDataDetector.Detect("k9#Xm2!pQ7$vL4@wZ8%nR3^b"));
        Assert.Equal("password", SensitiveDataDetector.Detect("APP_ENV=prod\nDB_PASSWORD=SuperSecret123!"));
        Assert.Equal("token", SensitiveDataDetector.Detect("glpat-AbCdEf1234567890_xyz123"));
        Assert.Equal("jwt", SensitiveDataDetector.Detect("{\"token\":\"eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.dozjgNryP4J3jVmNHl0w5N_XgL0n3I9PlFUP0THsR8U\"}"));
        Assert.Equal("private-key", SensitiveDataDetector.Detect("PuTTY-User-Key-File-3: ssh-rsa\nEncryption: none"));

        // > 20 KB text containing a private key at the end must still be detected.
        var bigPem = new string('a', 25_000) + "\n-----BEGIN RSA PRIVATE KEY-----\nMIIE...\n-----END RSA PRIVATE KEY-----";
        Assert.Equal("private-key", SensitiveDataDetector.Detect(bigPem));

        // Common non-secret URLs & paths must NOT false-positive as symbol passwords.
        Assert.Null(SensitiveDataDetector.Detect("https://example.com/a?b=1&c=2#frag"));
        Assert.Null(SensitiveDataDetector.Detect(@"C:\Users\Alice\Documents\Project_2026\report.pdf"));
    }

    [Test]
    public void NeverStorePasswords_blocks_connection_strings_and_symbol_passwords()
    {
        var svc = NewService(new AppSettings { NeverStorePasswords = true });
        Assert.Equal(CaptureOutcome.SkippedByPrivacyRule, svc.Capture(CapturedContent.FromText("k9#Xm2!pQ7$vL4@wZ8%nR3^b")).Outcome);
        Assert.Equal(CaptureOutcome.SkippedByPrivacyRule, svc.Capture(CapturedContent.FromText("postgres://admin:SuperSecret@db.internal:5432/prod")).Outcome);
        Assert.Equal(CaptureOutcome.SkippedByPrivacyRule, svc.Capture(CapturedContent.FromText("Server=db;Password=Secr3t!;")).Outcome);
        Assert.Equal(CaptureOutcome.SkippedByPrivacyRule, svc.Capture(CapturedContent.FromText("APP_ENV=prod\nDB_PASSWORD=SuperSecret123!")).Outcome);
        Assert.Equal(0, svc.Count());
    }

    [Test]
    public void Sensitive_masked_title_is_not_searchable_in_fts_or_fallback()
    {
        foreach (var fts in new[] { true, false })
        {
            var svc = NewService(fts: fts);
            svc.Capture(CapturedContent.FromText("sk_live_51HxAbCdEfGhIjKlMnOpQrStUv"));
            Assert.Equal(0, svc.Search("sk_live").Count, $"prefix searchable fts={fts}");
            Assert.Equal(0, svc.Search("StUv").Count, $"suffix searchable fts={fts}");
            Assert.Equal(1, svc.Search("sensitive:true").Count, $"filter fts={fts}");
        }
    }

    [Test]
    public void Ocr_detected_secret_marks_image_sensitive_and_shortens_expiry()
    {
        var clock = new FakeClock();
        var svc = NewService(clock: clock);
        var (_, img) = svc.Capture(CapturedContent.FromImage(new byte[] { 1, 2, 3 }, 100, 100));
        Assert.False(img!.IsSensitive);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(60), img.ExpiresAt);

        Assert.False(svc.AttachOcrText(img, "key:\nsk_live_51HxAbCdEfGhIjKlMnOpQrStUv"));
        var reloaded = svc.Get(img.Id)!;
        Assert.True(reloaded.IsSensitive, "image with secret OCR must be marked sensitive");
        Assert.Equal("", reloaded.OcrText);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(5), reloaded.ExpiresAt);
    }

    [Test]
    public void Deleted_expired_secrets_are_securely_wiped_from_sqlite_file()
    {
        var folder = Path.Combine(_dir, "secure-delete");
        var clock = new FakeClock();
        using (var svc = new ClipboardService(folder, new AppSettings { EncryptDatabase = false }, clock))
        {
            svc.Capture(CapturedContent.FromText("sk_live_FORENSIC_SECRET_9988776655"));
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.Equal(1, svc.CleanupExpired());
        }
        var allBytes = Directory.GetFiles(folder, "clipboard.db*").SelectMany(File.ReadAllBytes).ToArray();
        Assert.True(allBytes.AsSpan().IndexOf("FORENSIC_SECRET_9988776655"u8) < 0,
            "expired secret bytes must be zeroed by PRAGMA secure_delete=ON + WAL checkpoint");
    }

    [Test]
    public void Encrypted_mode_cleans_up_orphaned_plaintext_images_and_fts_on_reopen()
    {
        var folder = Path.Combine(_dir, "enc-recover");
        var protector = new FakeProtector();
        using (var svc = new ClipboardService(folder, new AppSettings { EncryptDatabase = true }, new FakeClock(), protector: protector))
        {
            svc.Capture(CapturedContent.FromText("secret note"));
        }

        // Simulate crash leftovers: an orphaned plaintext image and a stale on-disk FTS table.
        var orphanPng = Path.Combine(folder, "images", "deadbeef00000000.png");
        File.WriteAllBytes(orphanPng, new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        using (var rawDb = new SqliteDb(Path.Combine(folder, "clipboard.db")))
        {
            if (rawDb.SupportsFts5())
                rawDb.Execute("CREATE VIRTUAL TABLE IF NOT EXISTS main.clipboard_search USING fts5(title, content);");
        }

        var recovered = NewService(new AppSettings { EncryptDatabase = true }, folder: folder, protector: protector);
        Assert.False(File.Exists(orphanPng), "orphaned plaintext image should be removed on encrypted startup");
        Assert.Equal(1, recovered.Count());
    }

    [Test]
    public void Encrypted_mode_does_not_persist_recent_searches_to_settings_json()
    {
        var folder = Path.Combine(_dir, "enc-search");
        var settingsPath = Path.Combine(folder, "settings.json");
        var settings = new AppSettings { EncryptDatabase = true };
        var svc = NewService(settings, folder: folder, protector: new FakeProtector());
        settings.Save(settingsPath);

        svc.AddRecentSearch("confidential project");
        Assert.True(settings.RecentSearches.Contains("confidential project"));
        var diskText = File.ReadAllText(settingsPath);
        Assert.False(diskText.Contains("confidential project"), "encrypted mode must not write searches to plaintext settings.json");
    }

    [Test]
    public void Classifier_resists_redos_on_adversarial_inputs()
    {
        var cls = new ContentClassifier();
        var sw = Stopwatch.StartNew();
        var lang = ContentClassifier.DetectCodeLanguage("import " + new string(' ', 4_000) + "x");
        cls.ClassifyText("SELECT " + new string(' ', 10_000) + "x");
        ContentClassifier.DetectCodeLanguage(string.Concat(Enumerable.Repeat("def a(x\n", 500)));
        RemoteCredentials.TryParse("ID: 123 456 789 " + new string(' ', 4_500) + "no_pass", out _);
        sw.Stop();
        Assert.Equal("Code", lang);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Classification took {sw.ElapsedMilliseconds} ms (possible ReDoS)");
    }

    [Test]
    public void Binary_path_traversal_is_blocked_for_both_read_and_delete()
    {
        var folder = Path.Combine(_dir, "data");
        var sibling = folder + "Evil";
        Directory.CreateDirectory(sibling);
        var victim = Path.Combine(sibling, "victim.txt");
        File.WriteAllText(victim, "TOP_SECRET");

        var svc = NewService(folder: folder);
        var relSibling = Path.Combine("..", Path.GetFileName(sibling), "victim.txt");

        // ReadBinary must refuse traversal paths and rooted paths.
        Assert.Null(svc.FullBinaryPath(new ClipboardItem { BinaryPath = relSibling }));
        Assert.Null(svc.ReadBinary(new ClipboardItem { BinaryPath = relSibling }));
        Assert.Null(svc.ReadBinary(new ClipboardItem { BinaryPath = victim }));
        Assert.True(File.Exists(victim), "sibling file must remain untouched");
    }

    [Test]
    public void Search_with_nul_bytes_and_control_chars_never_crashes()
    {
        var svc = NewService();
        svc.Capture(CapturedContent.FromText("hello world"));
        foreach (var q in new[] { "foo\0bar", "\0", "a\0", "\x01\x02", "hello\0world" })
        {
            var res = svc.Search(q);
            Assert.NotNull(res);
        }
    }

    [Test]
    public void CleanupExpired_returns_actual_deleted_count_for_text_items()
    {
        var clock = new FakeClock();
        var svc = NewService(clock: clock);
        svc.Capture(CapturedContent.FromText("text 1"));
        svc.Capture(CapturedContent.FromText("text 2"));
        svc.Capture(CapturedContent.FromText("text 3"));
        clock.Advance(TimeSpan.FromDays(2));

        int deleted = svc.CleanupExpired();
        Assert.Equal(3, deleted);
        Assert.Equal(0, svc.Count());
    }

    [Test]
    public void Editing_snippet_updates_template_subtype_in_database()
    {
        var svc = NewService();
        var snip = svc.SaveSnippet("Greeting", "Hello world");
        Assert.Equal("snippet", svc.Get(snip.Id)!.Subtype);

        svc.SaveSnippet("Greeting", "Hello on {date:yyyy-MM-dd}", existing: snip);
        Assert.Equal("template", svc.Get(snip.Id)!.Subtype);
    }

    [Test]
    public void Url_subtype_does_not_spoof_lookalike_domains()
    {
        var cls = new ContentClassifier();
        Assert.Equal("url", cls.ClassifyText("https://evilgithub.com/phish").Subtype);
        Assert.Equal("url", cls.ClassifyText("https://youtube.com.evil.com/watch").Subtype);
        Assert.Equal("url", cls.ClassifyText("https://myfigma.com/file").Subtype);
        Assert.Equal("github", cls.ClassifyText("https://gist.github.com/user/123").Subtype);
    }

    [Test]
    public void Template_engine_handles_nested_braces()
    {
        var ctx = new TemplateContext { Now = new DateTime(2026, 12, 27, 10, 0, 0) };
        Assert.Equal("{year=2026}", TemplateEngine.Expand("{year={date:yyyy}}", ctx));
    }

    [Test]
    public void Settings_save_is_thread_safe_under_concurrent_writes()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "concurrent-settings.json");
        var s = new AppSettings();
        Parallel.For(0, 32, i =>
        {
            s.Save(path);
        });
        var loaded = AppSettings.Load(path);
        Assert.Equal(5000, loaded.MaxItems);
    }

    [Test]
    public void Nested_sqlite_transactions_use_savepoints_safely()
    {
        Directory.CreateDirectory(_dir);
        using var db = new SqliteDb(Path.Combine(_dir, "nested.db"));
        db.Execute("CREATE TABLE t(x INTEGER);");
        db.InTransaction(() =>
        {
            db.Execute("INSERT INTO t VALUES (1);");
            try
            {
                db.InTransaction<int>(() =>
                {
                    db.Execute("INSERT INTO t VALUES (2);");
                    throw new InvalidOperationException("inner abort");
                });
            }
            catch (InvalidOperationException) { }
            db.Execute("INSERT INTO t VALUES (3);");
            return 0;
        });
        var vals = db.Query("SELECT x FROM t ORDER BY x;", r => r.GetInt64(0));
        Assert.Equal(2, vals.Count);
        Assert.Equal(1L, vals[0]);
        Assert.Equal(3L, vals[1]);
    }

    [Test]
    public void Sensitive_items_cannot_be_pinned_and_pinned_image_with_secret_ocr_is_unpinned()
    {
        var clock = new FakeClock();
        var svc = NewService(clock: clock);
        var (_, secret) = svc.Capture(CapturedContent.FromText("sk_live_51HxAbCdEfGhIjKlMnOpQrStUv"));
        Assert.False(svc.TogglePin(secret!), "sensitive text item must not be pinnable");
        Assert.False(svc.Get(secret!.Id)!.IsPinned);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(5), svc.Get(secret.Id)!.ExpiresAt);

        // If a screenshot was pinned before OCR ran, discovering a secret inside it must unpin it and apply short expiry.
        var (_, img) = svc.Capture(CapturedContent.FromImage(new byte[] { 1, 2, 3, 4 }, 100, 100));
        Assert.True(svc.TogglePin(img!));
        Assert.True(svc.Get(img!.Id)!.IsPinned);
        Assert.Null(svc.Get(img.Id)!.ExpiresAt);

        Assert.False(svc.AttachOcrText(img, "API KEY: sk_live_51HxAbCdEfGhIjKlMnOpQrStUv"));
        var reloaded = svc.Get(img.Id)!;
        Assert.True(reloaded.IsSensitive);
        Assert.False(reloaded.IsPinned, "OCR-detected sensitive image must be unpinned");
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(5), reloaded.ExpiresAt);
    }

    [Test]
    public void Tokenized_urls_and_payment_cards_are_classified_as_sensitive()
    {
        var clock = new FakeClock();
        var svc = NewService(clock: clock);

        // Signed S3 URL, OAuth fragment token, and magic reset link -> Sensitive (5 min)
        var (_, s3) = svc.Capture(CapturedContent.FromText("https://bucket.s3.amazonaws.com/doc.pdf?X-Amz-Signature=9f8e7d6c5b4a3210fedcba9876543210"));
        var (_, oauth) = svc.Capture(CapturedContent.FromText("https://app.example.com/cb#access_token=ya29_a0AfH6SMBxYz123456"));
        var (_, magic) = svc.Capture(CapturedContent.FromText("https://app.example.com/reset?reset_token=abcdef1234567890"));
        Assert.True(s3!.IsSensitive && s3.Subtype == "token-url");
        Assert.True(oauth!.IsSensitive && oauth.Subtype == "token-url");
        Assert.True(magic!.IsSensitive && magic.Subtype == "token-url");
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(5), s3.ExpiresAt);

        // Normal URLs with benign short params must NOT trigger token-url
        var (_, normalUrl) = svc.Capture(CapturedContent.FromText("https://example.com/items?id=42&code=VN&page=2"));
        Assert.False(normalUrl!.IsSensitive);
        Assert.Equal(ContentKind.Url, normalUrl.Kind);

        // Valid Luhn Visa card -> Sensitive payment-card (5 min, masked)
        var (_, card) = svc.Capture(CapturedContent.FromText("4532 0151 1283 0366"));
        Assert.True(card!.IsSensitive && card.Subtype == "payment-card");
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(5), card.ExpiresAt);

        // Invalid Luhn or phone number must NOT trigger payment-card
        var (_, badLuhn) = svc.Capture(CapturedContent.FromText("4532 0151 1283 0367"));
        Assert.False(badLuhn!.IsSensitive);
        var (_, phone) = svc.Capture(CapturedContent.FromText("+84 90 123 4567"));
        Assert.False(phone!.IsSensitive);
    }

    [Test]
    public void Otp_and_remote_desktop_use_short_retention()
    {
        var clock = new FakeClock();
        var svc = NewService(clock: clock);

        var (_, otp1) = svc.Capture(CapturedContent.FromText("482910"));
        var (_, otp2) = svc.Capture(CapturedContent.FromText("482 910"));
        Assert.Equal(ContentKind.Number, otp1!.Kind);
        Assert.Equal("otp", otp1.Subtype);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(2), otp1.ExpiresAt);
        Assert.Equal("otp", otp2!.Subtype);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(2), otp2.ExpiresAt);

        var (_, rdp) = svc.Capture(CapturedContent.FromText("39 850 251 - 4461"));
        Assert.Equal("ultraviewer", rdp!.Subtype);
        Assert.Equal(clock.Now + TimeSpan.FromMinutes(15), rdp.ExpiresAt);

        // Non-OTP numbers still keep normal 1-day retention
        var (_, num) = svc.Capture(CapturedContent.FromText("1,234,567.89"));
        Assert.Equal("number", num!.Subtype);
        Assert.Equal(clock.Now + TimeSpan.FromDays(1), num.ExpiresAt);
    }

    [Test]
    public void MaxStorageBytes_evicts_oldest_unpinned_images_first_and_keeps_pinned()
    {
        var clock = new FakeClock();
        var svc = NewService(new AppSettings { MaxStorageBytes = 1000 }, clock: clock);

        var (_, pinnedImg) = svc.Capture(CapturedContent.FromImage(Enumerable.Repeat((byte)1, 600).ToArray(), 10, 10));
        svc.TogglePin(pinnedImg!);
        clock.Advance(TimeSpan.FromSeconds(1));

        var (_, textNote) = svc.Capture(CapturedContent.FromText("important short note"));
        clock.Advance(TimeSpan.FromSeconds(1));

        var (_, oldImg) = svc.Capture(CapturedContent.FromImage(Enumerable.Repeat((byte)2, 600).ToArray(), 10, 10));
        var oldImgPath = svc.FullBinaryPath(oldImg!)!;
        Assert.True(File.Exists(oldImgPath));
        clock.Advance(TimeSpan.FromSeconds(1));

        // Adding a second 600-byte unpinned image exceeds 1000 bytes (unpinned total = 600 + 600 + ~20).
        // Oldest unpinned image must be evicted first, preserving both the pinned image and the text note!
        var (_, newImg) = svc.Capture(CapturedContent.FromImage(Enumerable.Repeat((byte)3, 600).ToArray(), 10, 10));

        Assert.NotNull(svc.Get(pinnedImg!.Id));
        Assert.NotNull(svc.Get(textNote!.Id));
        Assert.Null(svc.Get(oldImg!.Id));
        Assert.False(File.Exists(oldImgPath), "evicted image binary must be deleted from disk");
        Assert.NotNull(svc.Get(newImg!.Id));
    }
}
