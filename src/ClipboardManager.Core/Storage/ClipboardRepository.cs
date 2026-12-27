using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ClipboardManager.Core.Classification;
using ClipboardManager.Core.Models;
using ClipboardManager.Core.Platform;
using ClipboardManager.Core.Search;
using ClipboardManager.Core.Storage.Sqlite;

namespace ClipboardManager.Core.Storage;

/// <summary>
/// SQLite persistence for clipboard items, with FTS5 search (falls back to LIKE if FTS5 is missing).
/// <para>
/// Optional encryption (<see cref="IsEncrypted"/>): title, text, formatting and metadata are encrypted per field with
/// <see cref="IDataProtector"/>, and the full-text index lives in an attached in-memory database rebuilt at startup,
/// so no plaintext copy of the content is written to disk.
/// </para>
/// </summary>
public sealed class ClipboardRepository : IDisposable
{
    private const int SchemaVersion = 7;
    private const string EncryptedPrefix = "enc1:";
    private readonly SqliteDb _db;
    private readonly IDataProtector? _protector;
    private bool _encrypted;
    private byte[]? _hashKey;

    public bool FullTextEnabled { get; }
    public bool IsEncrypted => _encrypted;

    /// <summary>Full-text table: on disk normally, in memory when encrypted.</summary>
    private string Fts => _encrypted ? "mem.clipboard_search" : "main.clipboard_search";

    // html_content / rtf_content can be large, so lists only load a flag; the formats are read by GetRichText.
    private const string Columns =
        "id, content_type, subtype, title, text_content, binary_path, content_hash, size_bytes, created_at, " +
        "last_copied_at, accessed_at, expires_at, is_pinned, is_sensitive, copy_count, workspace, source_application, " +
        "detection_confidence, metadata_json, (html_content IS NOT NULL OR rtf_content IS NOT NULL), ocr_text";

    /// <param name="enableFullText">false forces the LIKE fallback (used by tests; also what happens when FTS5 is missing).</param>
    /// <param name="protector">Needed to open an encrypted database or to turn encryption on.</param>
    public ClipboardRepository(string databasePath, bool enableFullText = true, IDataProtector? protector = null)
    {
        _db = new SqliteDb(databasePath);
        _protector = protector;
        FullTextEnabled = enableFullText && _db.SupportsFts5();
        Migrate();
    }

    private void Migrate()
    {
        _db.Execute(@"CREATE TABLE IF NOT EXISTS clipboard_items (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            content_type TEXT NOT NULL,
            subtype TEXT NOT NULL DEFAULT '',
            title TEXT NOT NULL DEFAULT '',
            text_content TEXT NULL,
            binary_path TEXT NULL,
            content_hash TEXT NOT NULL,
            size_bytes INTEGER NOT NULL DEFAULT 0,
            created_at INTEGER NOT NULL,
            last_copied_at INTEGER NOT NULL,
            accessed_at INTEGER NULL,
            expires_at INTEGER NULL,
            is_pinned INTEGER NOT NULL DEFAULT 0,
            is_sensitive INTEGER NOT NULL DEFAULT 0,
            copy_count INTEGER NOT NULL DEFAULT 1,
            workspace TEXT NOT NULL DEFAULT 'Default',
            source_application TEXT NULL,
            detection_confidence REAL NOT NULL DEFAULT 0,
            metadata_json TEXT NULL
        );");
        // v2: formatting captured alongside text.
        AddColumnIfMissing("html_content", "TEXT NULL");
        AddColumnIfMissing("rtf_content", "TEXT NULL");
        // v4: text recognized in images.
        AddColumnIfMissing("ocr_text", "TEXT NULL");
        _db.Execute("CREATE UNIQUE INDEX IF NOT EXISTS ux_items_hash_ws ON clipboard_items(content_hash, workspace);");
        _db.Execute("CREATE INDEX IF NOT EXISTS ix_items_last_copied ON clipboard_items(last_copied_at DESC);");
        _db.Execute("CREATE INDEX IF NOT EXISTS ix_items_expires ON clipboard_items(expires_at) WHERE expires_at IS NOT NULL;");
        _db.Execute("CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);");

        // v3: optional encryption.
        _db.Execute("ATTACH DATABASE ':memory:' AS mem;");
        _encrypted = GetSetting("encrypted") == "1";
        if (_encrypted)
        {
            if (_protector is null) throw new InvalidOperationException("The clipboard database is encrypted, but no data protector is available.");
            _hashKey = UnprotectBase64(GetSetting("hash_key") ?? throw new InvalidOperationException("Encrypted database has no hash key."));
            // Crash recovery: remove any leftover on-disk FTS table from an interrupted encryption switch.
            if (FullTextEnabled) _db.Execute("DROP TABLE IF EXISTS main.clipboard_search;");
        }
        // v4 indexes with FoldForSearch (đ → d) and image OCR text, so older on-disk indexes are rebuilt once.
        int.TryParse(GetSetting("schema_version"), out var storedVersion);
        if (storedVersion < 6)
        {
            // Reset OCR text on all existing images so barcode/QR code detection gets a chance to scan all existing images.
            _db.Execute("UPDATE clipboard_items SET ocr_text = NULL WHERE content_type = 'Image';");
        }
        if (storedVersion < 7)
        {
            DeduplicateAndNormalizeExisting();
        }
        CreateSearchIndex(rebuild: _encrypted || storedVersion < 4 || storedVersion < 7);

        SetSetting("schema_version", SchemaVersion.ToString());
    }

    private void CreateSearchIndex(bool rebuild)
    {
        if (!FullTextEnabled) return;
        _db.Execute($"CREATE VIRTUAL TABLE IF NOT EXISTS {Fts} USING fts5(title, content, tokenize = 'unicode61 remove_diacritics 2');");
        if (rebuild) RebuildSearchIndex();
    }

    private void RebuildSearchIndex()
    {
        _db.InTransaction(() =>
        {
            _db.Execute($"DELETE FROM {Fts};");
            foreach (var item in _db.Query($"SELECT {Columns} FROM clipboard_items;", Map)) IndexForSearch(item);
            return 0;
        });
    }

    private void AddColumnIfMissing(string column, string definition)
    {
        var existing = _db.Query("PRAGMA main.table_info(clipboard_items);", r => r.GetString(1));
        if (!existing.Contains(column, StringComparer.OrdinalIgnoreCase))
            _db.Execute($"ALTER TABLE clipboard_items ADD COLUMN {column} {definition};");
    }

    private string? GetSetting(string key) =>
        _db.Scalar("SELECT value FROM main.settings WHERE key = ?;", r => r.GetString(0), key);

    private void SetSetting(string key, string value) =>
        _db.Execute("INSERT INTO main.settings(key, value) VALUES(?, ?) ON CONFLICT(key) DO UPDATE SET value = excluded.value;", key, value);

    // ---- Encryption ----

    /// <summary>
    /// Content hash used for de-duplication. When encrypted it is an HMAC with a per-database secret key, so the stored
    /// hashes cannot be used to confirm a guessed value (e.g. a short password).
    /// </summary>
    public string Hash(byte[] data) =>
        Convert.ToHexString(_hashKey is null ? SHA256.HashData(data) : HMACSHA256.HashData(_hashKey, data)).ToLowerInvariant();

    public byte[] ProtectBytes(byte[] data) => _protector?.Protect(data) ?? throw new InvalidOperationException("No data protector.");
    public byte[] UnprotectBytes(byte[] data) => _protector?.Unprotect(data) ?? throw new InvalidOperationException("No data protector.");

    private string? Protect(string? value)
    {
        if (!_encrypted || value is null) return value;
        return EncryptedPrefix + Convert.ToBase64String(_protector!.Protect(Encoding.UTF8.GetBytes(value)));
    }

    private string? Unprotect(string? value) =>
        value is not null && value.StartsWith(EncryptedPrefix, StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(UnprotectBase64(value[EncryptedPrefix.Length..]))
            : value;

    private byte[] UnprotectBase64(string base64)
    {
        if (_protector is null) throw new InvalidOperationException("The clipboard database is encrypted, but no data protector is available.");
        try
        {
            return _protector.Unprotect(Convert.FromBase64String(base64));
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                "The clipboard database was encrypted by another Windows account or computer and cannot be read here.", ex);
        }
    }

    /// <summary>
    /// Turns encryption on or off, rewriting every row. <paramref name="rekey"/> receives each decrypted item (after the
    /// mode switch, so <see cref="Hash"/> already uses the new scheme) and returns its new content hash and binary path
    /// (the caller converts image files). Old plaintext pages are removed with VACUUM afterwards.
    /// </summary>
    public void SetEncrypted(bool on, Func<ClipboardItem, (string Hash, string? BinaryPath)> rekey)
    {
        if (on == _encrypted) return;
        if (on && _protector is null) throw new InvalidOperationException("Encryption needs a data protector.");

        var oldFts = Fts;
        var (wasEncrypted, oldKey) = (_encrypted, _hashKey);
        try
        {
            RewriteRows(on, rekey);
        }
        catch
        {
            (_encrypted, _hashKey) = (wasEncrypted, oldKey); // the transaction was rolled back
            throw;
        }

        if (FullTextEnabled)
        {
            _db.Execute($"DROP TABLE IF EXISTS {oldFts};");
            _db.Execute($"CREATE VIRTUAL TABLE IF NOT EXISTS {Fts} USING fts5(title, content, tokenize = 'unicode61 remove_diacritics 2');");
            RebuildSearchIndex();
        }
        // Rewrite the file so freed pages with old plaintext are gone, then flush the WAL.
        _db.Execute("VACUUM main;");
        _db.Execute("PRAGMA main.wal_checkpoint(TRUNCATE);");
    }

    private void RewriteRows(bool on, Func<ClipboardItem, (string Hash, string? BinaryPath)> rekey)
    {
        _db.InTransaction(() =>
        {
            var items = _db.Query($"SELECT {Columns} FROM clipboard_items;", Map); // decrypted with the current mode
            var rich = items.ToDictionary(i => i.Id, i => GetRichText(i.Id));

            _encrypted = on;
            if (on)
            {
                _hashKey = RandomNumberGenerator.GetBytes(32);
                SetSetting("hash_key", Convert.ToBase64String(_protector!.Protect(_hashKey)));
            }
            else
            {
                _hashKey = null;
                _db.Execute("DELETE FROM main.settings WHERE key = 'hash_key';");
            }
            SetSetting("encrypted", on ? "1" : "0");

            // Two passes so new hashes never collide with old ones on the (hash, workspace) unique index.
            foreach (var item in items) _db.Execute("UPDATE clipboard_items SET content_hash = 'migrating:' || id WHERE id = ?;", item.Id);
            foreach (var item in items)
            {
                var (hash, path) = rekey(item);
                var r = rich[item.Id];
                _db.Execute("UPDATE clipboard_items SET title = ?, text_content = ?, metadata_json = ?, html_content = ?, rtf_content = ?, ocr_text = ?, content_hash = ?, binary_path = ? WHERE id = ?;",
                    Protect(item.Title), Protect(item.TextContent), Protect(item.MetadataJson), Protect(r?.Html), Protect(r?.Rtf), Protect(item.OcrText), hash, path, item.Id);
            }
            return 0;
        });
    }

    private void DeduplicateAndNormalizeExisting()
    {
        _db.InTransaction(() =>
        {
            var items = _db.Query($"SELECT {Columns} FROM clipboard_items;", Map);
            if (items.Count == 0) return 0;

            var rich = items.ToDictionary(i => i.Id, i => GetRichText(i.Id));
            var groups = new Dictionary<(string Hash, string Workspace), List<ClipboardItem>>();

            foreach (var item in items)
            {
                string newHash;
                if (item.Kind == ContentKind.Snippet)
                {
                    newHash = Hash(Encoding.UTF8.GetBytes("snippet:" + item.Title + "\0" + (item.TextContent ?? "")));
                }
                else if (item.Kind == ContentKind.Image)
                {
                    newHash = item.ContentHash;
                }
                else if (item.Kind == ContentKind.Files)
                {
                    newHash = Hash(Encoding.UTF8.GetBytes("files:" + (item.TextContent ?? "")));
                }
                else
                {
                    var normalized = ContentClassifier.NormalizeText(item.TextContent ?? "", item.Kind);
                    item.TextContent = normalized;
                    item.SizeBytes = Encoding.UTF8.GetByteCount(normalized);
                    item.Title = item.IsSensitive ? ContentClassifier.Mask(normalized) : ContentClassifier.MakeTitle(normalized);
                    newHash = Hash(Encoding.UTF8.GetBytes(normalized));
                }
                item.ContentHash = newHash;

                var key = (newHash, item.Workspace);
                if (!groups.TryGetValue(key, out var list))
                {
                    list = new List<ClipboardItem>();
                    groups[key] = list;
                }
                list.Add(item);
            }

            // Assign temporary hashes to avoid unique constraint violations on (content_hash, workspace)
            foreach (var item in items)
            {
                _db.Execute("UPDATE clipboard_items SET content_hash = 'migrating_v7:' || id WHERE id = ?;", item.Id);
            }

            // Keep primary (pinned first, then newest last_copied_at), combine copy counts, delete secondary duplicates
            foreach (var ((hash, workspace), groupItems) in groups)
            {
                var primary = groupItems.OrderByDescending(i => i.IsPinned)
                                        .ThenByDescending(i => i.LastCopiedAt)
                                        .First();

                var totalCopies = groupItems.Sum(i => Math.Max(1, i.CopyCount));
                primary.CopyCount = totalCopies;

                foreach (var dup in groupItems.Where(i => i.Id != primary.Id))
                {
                    _db.Execute("DELETE FROM clipboard_items WHERE id = ?;", dup.Id);
                    if (FullTextEnabled)
                    {
                        _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", dup.Id);
                    }
                }

                _db.Execute(@"UPDATE clipboard_items SET 
                    title = ?, 
                    text_content = ?, 
                    content_hash = ?, 
                    size_bytes = ?, 
                    copy_count = ? 
                    WHERE id = ?;",
                    Protect(primary.Title),
                    Protect(primary.TextContent),
                    primary.ContentHash,
                    primary.SizeBytes,
                    primary.CopyCount,
                    primary.Id);

                if (FullTextEnabled)
                {
                    _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", primary.Id);
                    IndexForSearch(primary);
                }
            }

            return 0;
        });
    }

    // ---- Items ----

    /// <summary>
    /// Inserts a new item, or — if the same content already exists in the workspace — bumps its copy count,
    /// recency, and overwrites its content and formatting instead of creating a duplicate.
    /// Returns the stored item and whether it was new.
    /// </summary>
    /// <param name="rich">Formatting copied with the text. On a re-copy it replaces the stored one (the latest copy wins).</param>
    public (ClipboardItem Item, bool IsNew) AddOrTouch(ClipboardItem item, RichText? rich = null)
    {
        var html = string.IsNullOrEmpty(rich?.Html) ? null : rich!.Html;
        var rtf = string.IsNullOrEmpty(rich?.Rtf) ? null : rich!.Rtf;
        return _db.InTransaction(() =>
        {
            var existing = _db.Scalar($"SELECT {Columns} FROM clipboard_items WHERE content_hash = ? AND workspace = ?;",
                Map, item.ContentHash, item.Workspace);
            if (existing is not null)
            {
                // Keep the existing (possibly user-adjusted) expiry if pinned; otherwise extend to the new one.
                var newExpiry = existing.IsPinned ? existing.ExpiresAt : item.ExpiresAt;

                // Preserve custom title if user has renamed this item
                var titleToKeep = (!string.IsNullOrWhiteSpace(existing.Title) && existing.Title != item.Title)
                    ? existing.Title
                    : item.Title;

                // Overwrite (ghi đè) existing item with the latest content, metadata, formatting and timestamp
                _db.Execute(@"UPDATE clipboard_items SET 
                    copy_count = copy_count + 1, 
                    last_copied_at = ?, 
                    expires_at = ?, 
                    source_application = COALESCE(?, source_application), 
                    title = ?, 
                    text_content = ?, 
                    binary_path = COALESCE(?, binary_path), 
                    size_bytes = ?, 
                    content_type = ?, 
                    subtype = ?, 
                    detection_confidence = ?, 
                    metadata_json = ?, 
                    html_content = ?, 
                    rtf_content = ? 
                    WHERE id = ?;",
                    item.LastCopiedAt, 
                    (object?)newExpiry, 
                    item.SourceApplication, 
                    Protect(titleToKeep), 
                    Protect(item.TextContent), 
                    item.BinaryPath, 
                    item.SizeBytes, 
                    item.Kind, 
                    item.Subtype, 
                    item.Confidence, 
                    Protect(item.MetadataJson), 
                    Protect(html), 
                    Protect(rtf), 
                    existing.Id);

                existing.CopyCount += 1;
                existing.LastCopiedAt = item.LastCopiedAt;
                existing.ExpiresAt = newExpiry;
                existing.Title = titleToKeep;
                existing.TextContent = item.TextContent;
                if (item.BinaryPath is not null) existing.BinaryPath = item.BinaryPath;
                existing.SizeBytes = item.SizeBytes;
                existing.Kind = item.Kind;
                existing.Subtype = item.Subtype;
                existing.Confidence = item.Confidence;
                existing.MetadataJson = item.MetadataJson;
                existing.HasRichText = html is not null || rtf is not null;
                if (item.SourceApplication is not null) existing.SourceApplication = item.SourceApplication;
                if (item.IsSensitive) existing.IsSensitive = true;

                if (FullTextEnabled)
                {
                    _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", existing.Id);
                    IndexForSearch(existing);
                }

                return (existing, false);
            }

            _db.Execute($@"INSERT INTO clipboard_items (content_type, subtype, title, text_content, binary_path, content_hash, size_bytes,
                created_at, last_copied_at, accessed_at, expires_at, is_pinned, is_sensitive, copy_count, workspace, source_application,
                detection_confidence, metadata_json, html_content, rtf_content) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?);",
                item.Kind, item.Subtype, Protect(item.Title), Protect(item.TextContent), item.BinaryPath, item.ContentHash, item.SizeBytes,
                item.CreatedAt, item.LastCopiedAt, (object?)item.AccessedAt, (object?)item.ExpiresAt, item.IsPinned, item.IsSensitive,
                item.CopyCount, item.Workspace, item.SourceApplication, item.Confidence, Protect(item.MetadataJson), Protect(html), Protect(rtf));
            item.Id = _db.LastInsertRowId;
            item.HasRichText = html is not null || rtf is not null;
            IndexForSearch(item);
            return (item, true);
        });
    }

    private void IndexForSearch(ClipboardItem item)
    {
        if (!FullTextEnabled) return;
        // Sensitive values (including their masked titles) are never put in the full-text index.
        if (item.IsSensitive) return;
        var content = item.Kind == ContentKind.Image ? item.OcrText ?? "" : item.TextContent ?? "";
        _db.Execute($"INSERT INTO {Fts}(rowid, title, content) VALUES (?, ?, ?);", item.Id, FoldForSearch(item.Title), FoldForSearch(content));
    }

    public ClipboardItem? Get(long id) =>
        _db.Scalar($"SELECT {Columns} FROM clipboard_items WHERE id = ?;", Map, id);

    public RichText? GetRichText(long id) =>
        _db.Scalar("SELECT html_content, rtf_content FROM clipboard_items WHERE id = ?;",
            r => new RichText(Unprotect(r.GetStringOrNull(0)), Unprotect(r.GetStringOrNull(1))), id);

    /// <summary>Most recent first; pinned items first when <paramref name="pinnedFirst"/> is true.</summary>
    public List<ClipboardItem> Search(SearchQuery query, int limit = 200, bool pinnedFirst = true)
    {
        var where = new List<string>();
        var args = new List<object?>();
        const string from = "clipboard_items i";
        // Without FTS5 the terms are matched in C# after loading (and decrypting) the rows, ignoring case and accents
        // like FTS does. SQL LIKE can't: it is accent-sensitive and can't see encrypted columns.
        bool filterInMemory = query.Terms.Count > 0 && !FullTextEnabled;
        string? ftsExpr = null;

        if (query.Terms.Count > 0 && FullTextEnabled)
        {
            ftsExpr = BuildFtsExpression(query.Terms);
            if (ftsExpr.Length > 0)
            {
                where.Add($"i.id IN (SELECT rowid FROM {Fts} WHERE clipboard_search MATCH ?)");
                args.Add(ftsExpr);
            }
            else
            {
                filterInMemory = true;
            }
        }
        if (query.Kind is not null) { where.Add("i.content_type = ?"); args.Add(query.Kind.Value.ToString()); }
        if (query.Subtype is not null) { where.Add("i.subtype = ?"); args.Add(query.Subtype); }
        if (query.Pinned is not null) { where.Add("i.is_pinned = ?"); args.Add(query.Pinned.Value); }
        if (query.Sensitive is not null) { where.Add("i.is_sensitive = ?"); args.Add(query.Sensitive.Value); }
        if (query.Before is not null) { where.Add("i.last_copied_at < ?"); args.Add(query.Before.Value); }
        if (query.After is not null) { where.Add("i.last_copied_at >= ?"); args.Add(query.After.Value); }

        var sql = new StringBuilder($"SELECT {Columns} FROM {from}");
        if (where.Count > 0) sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        sql.Append(pinnedFirst ? " ORDER BY i.is_pinned DESC, i.last_copied_at DESC" : " ORDER BY i.last_copied_at DESC");
        if (!filterInMemory)
        {
            sql.Append(" LIMIT ?");
            args.Add(limit);
        }
        try
        {
            var rows = _db.Query(sql.Append(';').ToString(), Map, args.ToArray());
            return filterInMemory ? rows.Where(i => MatchesAllTerms(i, query.Terms)).Take(limit).ToList() : rows;
        }
        catch (SqliteException) when (ftsExpr is not null)
        {
            // Fallback to in-memory matching if FTS5 rejects an unusual token sequence.
            return SearchInMemory(query, limit, pinnedFirst);
        }
    }

    private List<ClipboardItem> SearchInMemory(SearchQuery query, int limit, bool pinnedFirst)
    {
        var where = new List<string>();
        var args = new List<object?>();
        if (query.Kind is not null) { where.Add("i.content_type = ?"); args.Add(query.Kind.Value.ToString()); }
        if (query.Subtype is not null) { where.Add("i.subtype = ?"); args.Add(query.Subtype); }
        if (query.Pinned is not null) { where.Add("i.is_pinned = ?"); args.Add(query.Pinned.Value); }
        if (query.Sensitive is not null) { where.Add("i.is_sensitive = ?"); args.Add(query.Sensitive.Value); }
        if (query.Before is not null) { where.Add("i.last_copied_at < ?"); args.Add(query.Before.Value); }
        if (query.After is not null) { where.Add("i.last_copied_at >= ?"); args.Add(query.After.Value); }
        var sql = new StringBuilder($"SELECT {Columns} FROM clipboard_items i");
        if (where.Count > 0) sql.Append(" WHERE ").Append(string.Join(" AND ", where));
        sql.Append(pinnedFirst ? " ORDER BY i.is_pinned DESC, i.last_copied_at DESC;" : " ORDER BY i.last_copied_at DESC;");
        var rows = _db.Query(sql.ToString(), Map, args.ToArray());
        return query.Terms.Count > 0 ? rows.Where(i => MatchesAllTerms(i, query.Terms)).Take(limit).ToList() : rows.Take(limit).ToList();
    }

    private static bool MatchesAllTerms(ClipboardItem item, List<string> terms)
    {
        if (item.IsSensitive) return false;
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions opts = CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace;
        bool In(string? s, string t) => s is not null && compare.IndexOf(FoldForSearch(s), FoldForSearch(t), opts) >= 0;
        return terms.All(t => In(item.Title, t) || In(item.TextContent, t) || In(item.OcrText, t));
    }

    /// <summary>
    /// Folds letters that accent removal doesn't cover: Vietnamese đ/Đ are separate letters, not d + a mark,
    /// so "don" would never find "đơn" without this. Applied to indexed text and to search terms alike.
    /// </summary>
    internal static string FoldForSearch(string s) => s.Replace('đ', 'd').Replace('Đ', 'D');

    public List<ClipboardItem> Recent(int limit = 200) => Search(new SearchQuery(), limit);

    public void SetPinned(long id, bool pinned)
    {
        // Pinned items never expire (unless later unpinned), but sensitive items can never be pinned.
        if (pinned) _db.Execute("UPDATE clipboard_items SET is_pinned = 1, expires_at = NULL WHERE id = ? AND is_sensitive = 0;", id);
        else _db.Execute("UPDATE clipboard_items SET is_pinned = 0 WHERE id = ?;", id);
    }

    public void SetExpiry(long id, DateTimeOffset? expiresAt) =>
        _db.Execute("UPDATE clipboard_items SET expires_at = ? WHERE id = ?;", (object?)expiresAt, id);

    public void MarkAccessed(long id, DateTimeOffset when) =>
        _db.Execute("UPDATE clipboard_items SET accessed_at = ? WHERE id = ?;", when, id);



    /// <returns>Binary payload path of the deleted item (to remove from disk), if any.</returns>
    public string? Delete(long id)
    {
        var (path, wasSensitive) = _db.InTransaction(() =>
        {
            var row = _db.Scalar("SELECT binary_path, is_sensitive FROM clipboard_items WHERE id = ?;",
                r => (Path: r.GetStringOrNull(0), Sensitive: r.GetBool(1)), id);
            _db.Execute("DELETE FROM clipboard_items WHERE id = ?;", id);
            if (FullTextEnabled) _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", id);
            return row;
        });
        if (wasSensitive) CheckpointWal();
        return path;
    }

    /// <summary>Deletes every item whose expiry has passed. Pinned items are never touched.</summary>
    public List<string> DeleteExpired(DateTimeOffset now) =>
        DeleteExpired(now, out _);

    /// <summary>Deletes every item whose expiry has passed and reports how many rows were removed.</summary>
    public List<string> DeleteExpired(DateTimeOffset now, out int deletedCount) =>
        DeleteWhere("is_pinned = 0 AND expires_at IS NOT NULL AND expires_at <= ?", out deletedCount, now);

    /// <summary>Deletes all unpinned history items (snippets are kept).</summary>
    public List<string> ClearUnpinned() => DeleteWhere("is_pinned = 0 AND content_type <> 'Snippet'", out _);

    /// <summary>Keeps at most <paramref name="maxItems"/> unpinned history items, deleting the oldest. Snippets don't count.</summary>
    public List<string> EnforceMaxItems(int maxItems)
    {
        if (maxItems <= 0) return new();
        return DeleteWhere(
            "is_pinned = 0 AND content_type <> 'Snippet' AND id NOT IN (SELECT id FROM clipboard_items WHERE is_pinned = 0 AND content_type <> 'Snippet' ORDER BY last_copied_at DESC LIMIT ?)",
            out _,
            maxItems);
    }

    /// <summary>
    /// Evicts oldest unpinned history items (images first, then other types) until total unpinned size is within <paramref name="maxBytes"/>.
    /// Never evicts pinned items, snippets, or <paramref name="keepId"/>.
    /// </summary>
    public List<string> EnforceMaxStorageBytes(long maxBytes, long? keepId = null)
    {
        if (maxBytes <= 0) return new();
        bool hadSensitive = false;
        var removedPaths = _db.InTransaction(() =>
        {
            long total = _db.Scalar(
                "SELECT COALESCE(SUM(size_bytes), 0) FROM clipboard_items WHERE is_pinned = 0 AND content_type <> 'Snippet';",
                r => r.GetInt64(0));
            if (total <= maxBytes) return new List<string>();

            var candidates = _db.Query(
                @"SELECT id, size_bytes, binary_path, is_sensitive
                  FROM clipboard_items
                  WHERE is_pinned = 0 AND content_type <> 'Snippet' AND (? IS NULL OR id <> ?)
                  ORDER BY CASE WHEN content_type = 'Image' THEN 0 ELSE 1 END, last_copied_at ASC;",
                r => (Id: r.GetInt64(0), Size: r.GetInt64(1), Path: r.GetStringOrNull(2), Sensitive: r.GetBool(3)),
                (object?)keepId, (object?)keepId);

            var paths = new List<string>();
            foreach (var c in candidates)
            {
                if (total <= maxBytes) break;
                hadSensitive |= c.Sensitive;
                _db.Execute("DELETE FROM clipboard_items WHERE id = ?;", c.Id);
                if (FullTextEnabled) _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", c.Id);
                if (c.Path is not null) paths.Add(c.Path);
                total -= Math.Max(0, c.Size);
            }
            return paths;
        });
        if (hadSensitive) CheckpointWal();
        return removedPaths;
    }

    /// <summary>Replaces an item's title/text/subtype (snippet edits) and re-indexes it.</summary>
    public void UpdateContent(ClipboardItem item)
    {
        _db.InTransaction(() =>
        {
            _db.Execute("UPDATE clipboard_items SET subtype = ?, title = ?, text_content = ?, content_hash = ?, size_bytes = ?, workspace = ? WHERE id = ?;",
                item.Subtype, Protect(item.Title), Protect(item.TextContent), item.ContentHash, item.SizeBytes, item.Workspace, item.Id);
            if (FullTextEnabled)
            {
                _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", item.Id);
                IndexForSearch(item);
            }
            return 0;
        });
    }

    /// <summary>Marks an image as sensitive (e.g. OCR detected a secret inside the screenshot), unpins it, clears OCR text, and sets short expiry.</summary>
    public void MarkImageSensitive(ClipboardItem item, DateTimeOffset? expiresAt)
    {
        _db.InTransaction(() =>
        {
            if (_db.Execute("UPDATE clipboard_items SET is_sensitive = 1, is_pinned = 0, ocr_text = ?, expires_at = ? WHERE id = ?;",
                Protect(""), (object?)expiresAt, item.Id) == 0) return 0;
            item.IsSensitive = true;
            item.IsPinned = false;
            item.OcrText = "";
            item.ExpiresAt = expiresAt;
            if (FullTextEnabled) _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", item.Id);
            return 0;
        });
    }

    public HashSet<string> AllBinaryPaths() =>
        new(_db.Query("SELECT binary_path FROM clipboard_items WHERE binary_path IS NOT NULL;", r => r.GetString(0)), StringComparer.OrdinalIgnoreCase);

    public void CheckpointWal()
    {
        try { _db.Execute("PRAGMA main.wal_checkpoint(TRUNCATE);"); } catch (SqliteException) { }
    }

    /// <summary>Updates an item's title (custom rename) and re-indexes it for full-text search.</summary>
    public void RenameItem(long id, string newTitle)
    {
        _db.InTransaction(() =>
        {
            if (_db.Execute("UPDATE clipboard_items SET title = ? WHERE id = ?;", Protect(newTitle), id) == 0) return 0;
            var item = Get(id);
            if (item is not null && FullTextEnabled)
            {
                _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", id);
                IndexForSearch(item);
            }
            return 0;
        });
    }

    /// <summary>Stores the text recognized in an image ("" = none) and makes the image searchable by it.</summary>
    public void SetOcrText(ClipboardItem item, string text)
    {
        _db.InTransaction(() =>
        {
            if (_db.Execute("UPDATE clipboard_items SET ocr_text = ? WHERE id = ?;", Protect(text), item.Id) == 0) return 0; // deleted meanwhile
            item.OcrText = text;
            if (FullTextEnabled)
            {
                _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", item.Id);
                IndexForSearch(item);
            }
            return 0;
        });
    }

    /// <summary>Images that have not been through OCR yet, newest first.</summary>
    public List<ClipboardItem> ImagesWithoutOcr(int limit) =>
        _db.Query($"SELECT {Columns} FROM clipboard_items WHERE content_type = 'Image' AND ocr_text IS NULL ORDER BY last_copied_at DESC LIMIT ?;", Map, limit);

    /// <summary>Moves an item to the top of the recency order (used snippets float up).</summary>
    public void Touch(long id, DateTimeOffset when) =>
        _db.Execute("UPDATE clipboard_items SET last_copied_at = ?, accessed_at = ? WHERE id = ?;", when, when, id);

    public bool ExistsWithHash(string hash, string workspace, long exceptId) =>
        _db.Scalar("SELECT COUNT(*) FROM clipboard_items WHERE content_hash = ? AND workspace = ? AND id <> ?;", r => r.GetInt64(0), hash, workspace, exceptId) > 0;

    private List<string> DeleteWhere(string condition, out int deletedCount, params object?[] args)
    {
        int count = 0;
        bool hadSensitive = false;
        var paths = _db.InTransaction(() =>
        {
            var victims = _db.Query($"SELECT id, binary_path, is_sensitive FROM clipboard_items WHERE {condition};",
                r => (Id: r.GetInt64(0), Path: r.GetStringOrNull(1), Sensitive: r.GetBool(2)), args);
            count = victims.Count;
            foreach (var v in victims)
            {
                hadSensitive |= v.Sensitive;
                _db.Execute("DELETE FROM clipboard_items WHERE id = ?;", v.Id);
                if (FullTextEnabled) _db.Execute($"DELETE FROM {Fts} WHERE rowid = ?;", v.Id);
            }
            return victims.Where(v => v.Path is not null).Select(v => v.Path!).ToList();
        });
        deletedCount = count;
        // Flush zeroed secure_delete pages out of the WAL immediately when sensitive items are removed.
        if (hadSensitive) CheckpointWal();
        return paths;
    }

    public int Count() => (int)_db.Scalar("SELECT COUNT(*) FROM clipboard_items;", r => r.GetInt64(0));

    public long TotalSizeBytes() => _db.Scalar("SELECT COALESCE(SUM(size_bytes), 0) FROM clipboard_items;", r => r.GetInt64(0));

    /// <summary>FTS5 expression: each term sanitized and quoted (so user input can't inject operators or NUL bytes) with prefix matching.</summary>
    internal static string BuildFtsExpression(IEnumerable<string> terms)
    {
        var parts = new List<string>();
        foreach (var raw in terms)
        {
            var cleaned = new string(FoldForSearch(raw).Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (cleaned.Length == 0) continue;
            parts.Add("\"" + cleaned.Replace("\"", "\"\"") + "\"*");
        }
        return string.Join(" AND ", parts);
    }


    private ClipboardItem Map(SqliteRow r) => new()
    {
        Id = r.GetInt64(0),
        Kind = Enum.TryParse<ContentKind>(r.GetString(1), out var k) ? k : ContentKind.Text,
        Subtype = r.GetString(2),
        Title = Unprotect(r.GetString(3))!,
        TextContent = Unprotect(r.GetStringOrNull(4)),
        BinaryPath = r.GetStringOrNull(5),
        ContentHash = r.GetString(6),
        SizeBytes = r.GetInt64(7),
        CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)),
        LastCopiedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9)),
        AccessedAt = r.GetInt64OrNull(10) is { } a ? DateTimeOffset.FromUnixTimeMilliseconds(a) : null,
        ExpiresAt = r.GetInt64OrNull(11) is { } e ? DateTimeOffset.FromUnixTimeMilliseconds(e) : null,
        IsPinned = r.GetBool(12),
        IsSensitive = r.GetBool(13),
        CopyCount = r.GetInt32(14),
        Workspace = r.GetString(15),
        SourceApplication = r.GetStringOrNull(16),
        Confidence = r.GetDouble(17),
        MetadataJson = Unprotect(r.GetStringOrNull(18)),
        HasRichText = r.GetBool(19),
        OcrText = Unprotect(r.GetStringOrNull(20)),
    };

    public void Dispose() => _db.Dispose();
}
