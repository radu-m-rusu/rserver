using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;

namespace RServer.Wiki.Repositories;

public sealed class SqliteWikiRepository : IWikiRepository, ISyncableWikiRepository
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly IMarkdownService _markdown;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public SqliteWikiRepository(IOptions<WikiOptions> options, IMarkdownService markdown)
        : this(options.Value.SqlitePath, markdown)
    {
    }

    public SqliteWikiRepository(string sqlitePath, IMarkdownService markdown)
    {
        _markdown = markdown;
        var resolvedPath = string.IsNullOrWhiteSpace(sqlitePath) ? "./data/rserver-wiki.db" : sqlitePath;
        _dbPath = Path.GetFullPath(resolvedPath);
        var dir = Path.GetDirectoryName(_dbPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            DefaultTimeout = 10
        };
        _connectionString = csb.ToString();
        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void InitializeSchema()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS wiki_pages (
                slug                TEXT PRIMARY KEY,
                title               TEXT NOT NULL,
                content             TEXT NOT NULL,
                excerpt             TEXT NOT NULL DEFAULT '',
                is_public           INTEGER NOT NULL DEFAULT 1,
                tags_json           TEXT NOT NULL DEFAULT '[]',
                current_version     INTEGER NOT NULL DEFAULT 1,
                content_hash        TEXT NOT NULL,
                owner_id            TEXT NOT NULL DEFAULT 'offline-admin',
                created_at          TEXT NOT NULL,
                created_by          TEXT NOT NULL DEFAULT '',
                updated_at          TEXT NOT NULL,
                updated_by          TEXT NOT NULL DEFAULT '',
                is_deleted          INTEGER NOT NULL DEFAULT 0,
                base_cloud_version  INTEGER NULL,
                base_content_hash   TEXT NULL,
                is_dirty            INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS wiki_revisions (
                slug                   TEXT NOT NULL,
                version                INTEGER NOT NULL,
                title                  TEXT NOT NULL,
                content                TEXT NOT NULL,
                is_public              INTEGER NOT NULL DEFAULT 1,
                tags_json              TEXT NOT NULL DEFAULT '[]',
                change_summary         TEXT NOT NULL DEFAULT '',
                restored_from_version  INTEGER NULL,
                content_hash           TEXT NOT NULL,
                size_bytes             INTEGER NOT NULL DEFAULT 0,
                owner_id               TEXT NOT NULL DEFAULT 'offline-admin',
                created_at             TEXT NOT NULL,
                created_by             TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (slug, version)
            );

            CREATE TABLE IF NOT EXISTS wiki_attachments (
                id                  TEXT PRIMARY KEY,
                page_slug           TEXT NOT NULL,
                file_name           TEXT NOT NULL,
                stored_name         TEXT NOT NULL DEFAULT '',
                content_type        TEXT NOT NULL,
                size_bytes          INTEGER NOT NULL,
                is_image            INTEGER NOT NULL DEFAULT 0,
                storage_provider    TEXT NOT NULL DEFAULT 'SqliteLocal',
                external_id         TEXT NOT NULL DEFAULT '',
                storage_folder      TEXT NOT NULL DEFAULT 'local',
                drive_web_view_link TEXT NOT NULL DEFAULT '',
                sha256              TEXT NOT NULL DEFAULT '',
                owner_id            TEXT NOT NULL DEFAULT 'offline-admin',
                uploaded_at         TEXT NOT NULL,
                uploaded_by         TEXT NOT NULL DEFAULT '',
                content_blob        BLOB NULL,
                is_deleted          INTEGER NOT NULL DEFAULT 0,
                is_dirty            INTEGER NOT NULL DEFAULT 0
            );

            CREATE INDEX IF NOT EXISTS ix_wiki_attachments_page_slug
                ON wiki_attachments (page_slug) WHERE is_deleted = 0;

            CREATE TABLE IF NOT EXISTS sync_metadata (
                key    TEXT PRIMARY KEY,
                value  TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS wiki_users (
                uid          TEXT PRIMARY KEY,
                username     TEXT NOT NULL,
                email        TEXT NOT NULL,
                display_name TEXT NOT NULL DEFAULT '',
                role         TEXT NOT NULL DEFAULT 'viewer',
                created_at   TEXT NOT NULL,
                created_by   TEXT NOT NULL DEFAULT ''
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public Task<WikiPage?> GetPageAsync(string slug, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT slug, title, content, excerpt, is_public, tags_json, current_version, content_hash,
                   owner_id, created_at, created_by, updated_at, updated_by, is_deleted
            FROM wiki_pages
            WHERE slug = $slug AND is_deleted = 0;
            """;
        cmd.Parameters.AddWithValue("$slug", normalized);
        using var reader = cmd.ExecuteReader();
        return Task.FromResult(reader.Read() ? ReadPage(reader) : null);
    }

    public Task<IReadOnlyList<WikiPage>> ListPagesAsync(bool includePrivate, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includePrivate
            ? """
              SELECT slug, title, content, excerpt, is_public, tags_json, current_version, content_hash,
                     owner_id, created_at, created_by, updated_at, updated_by, is_deleted
              FROM wiki_pages
              WHERE is_deleted = 0
              ORDER BY updated_at DESC;
              """
            : """
              SELECT slug, title, content, excerpt, is_public, tags_json, current_version, content_hash,
                     owner_id, created_at, created_by, updated_at, updated_by, is_deleted
              FROM wiki_pages
              WHERE is_deleted = 0 AND is_public = 1
              ORDER BY updated_at DESC;
              """;
        var pages = new List<WikiPage>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            pages.Add(ReadPage(reader));
        return Task.FromResult<IReadOnlyList<WikiPage>>(pages);
    }

    public async Task<SavePageResult> SavePageAsync(SavePageRequest request, CancellationToken ct = default)
    {
        var slug = SlugNormalizer.Normalize(request.Slug);
        var title = request.Title.Trim();
        var content = request.Content ?? string.Empty;
        var tags = request.Tags ?? [];
        var hash = WikiPage.ComputeHash(title, content, request.IsPublic, tags);
        var excerpt = _markdown.BuildExcerpt(content);
        var now = DateTimeOffset.UtcNow;

        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            WikiPage? existing = null;
            int? baseCloudVersion = null;
            string? baseContentHash = null;
            var existingDeleted = false;

            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = """
                    SELECT slug, title, content, excerpt, is_public, tags_json, current_version, content_hash,
                           owner_id, created_at, created_by, updated_at, updated_by, is_deleted,
                           base_cloud_version, base_content_hash
                    FROM wiki_pages
                    WHERE slug = $slug;
                    """;
                sel.Parameters.AddWithValue("$slug", slug);
                using var r = sel.ExecuteReader();
                if (r.Read())
                {
                    existing = ReadPage(r);
                    existingDeleted = existing.IsDeleted;
                    baseCloudVersion = r.IsDBNull(14) ? null : r.GetInt32(14);
                    baseContentHash = r.IsDBNull(15) ? null : r.GetString(15);
                }
            }

            var activeExisting = existing is { IsDeleted: false } ? existing : null;
            var currentVersion = existing?.CurrentVersion ?? 0;

            if (activeExisting is not null && request.ExpectedVersion >= 0 && request.ExpectedVersion != currentVersion)
            {
                return new SavePageResult(activeExisting, false, IsConflict: true, ActualVersion: currentVersion);
            }

            if (activeExisting is not null && activeExisting.ContentHash == hash)
            {
                return new SavePageResult(activeExisting, false);
            }

            var newVersion = currentVersion + 1;
            var ownerId = activeExisting?.OwnerId is { Length: > 0 } oid ? oid : request.ActorUid;
            var createdAt = activeExisting?.CreatedAt ?? now;
            var createdBy = activeExisting?.CreatedBy is { Length: > 0 } cb ? cb : request.ActorEmail;
            var isDirty = !string.Equals(baseContentHash, hash, StringComparison.Ordinal) || existingDeleted;
            if (string.Equals(baseContentHash, hash, StringComparison.Ordinal))
                isDirty = false;

            var page = new WikiPage
            {
                Slug = slug,
                Title = title,
                Content = content,
                Excerpt = excerpt,
                IsPublic = request.IsPublic,
                Tags = [.. tags],
                CurrentVersion = newVersion,
                ContentHash = hash,
                OwnerId = ownerId,
                CreatedAt = createdAt,
                CreatedBy = createdBy,
                UpdatedAt = now,
                UpdatedBy = request.ActorEmail,
                IsDeleted = false
            };

            var tagsJson = JsonSerializer.Serialize(page.Tags);
            using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO wiki_pages (
                        slug, title, content, excerpt, is_public, tags_json, current_version, content_hash,
                        owner_id, created_at, created_by, updated_at, updated_by, is_deleted,
                        base_cloud_version, base_content_hash, is_dirty
                    ) VALUES (
                        $slug, $title, $content, $excerpt, $is_public, $tags_json, $current_version, $content_hash,
                        $owner_id, $created_at, $created_by, $updated_at, $updated_by, 0,
                        $base_cloud_version, $base_content_hash, $is_dirty
                    )
                    ON CONFLICT(slug) DO UPDATE SET
                        title = excluded.title,
                        content = excluded.content,
                        excerpt = excluded.excerpt,
                        is_public = excluded.is_public,
                        tags_json = excluded.tags_json,
                        current_version = excluded.current_version,
                        content_hash = excluded.content_hash,
                        owner_id = excluded.owner_id,
                        updated_at = excluded.updated_at,
                        updated_by = excluded.updated_by,
                        is_deleted = 0,
                        is_dirty = excluded.is_dirty;
                    """;
                upsert.Parameters.AddWithValue("$slug", page.Slug);
                upsert.Parameters.AddWithValue("$title", page.Title);
                upsert.Parameters.AddWithValue("$content", page.Content);
                upsert.Parameters.AddWithValue("$excerpt", page.Excerpt);
                upsert.Parameters.AddWithValue("$is_public", page.IsPublic ? 1 : 0);
                upsert.Parameters.AddWithValue("$tags_json", tagsJson);
                upsert.Parameters.AddWithValue("$current_version", page.CurrentVersion);
                upsert.Parameters.AddWithValue("$content_hash", page.ContentHash);
                upsert.Parameters.AddWithValue("$owner_id", page.OwnerId);
                upsert.Parameters.AddWithValue("$created_at", page.CreatedAt.ToString("O"));
                upsert.Parameters.AddWithValue("$created_by", page.CreatedBy);
                upsert.Parameters.AddWithValue("$updated_at", page.UpdatedAt.ToString("O"));
                upsert.Parameters.AddWithValue("$updated_by", page.UpdatedBy);
                upsert.Parameters.AddWithValue("$base_cloud_version", (object?)baseCloudVersion ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$base_content_hash", (object?)baseContentHash ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$is_dirty", isDirty ? 1 : 0);
                upsert.ExecuteNonQuery();
            }

            var summary = string.IsNullOrWhiteSpace(request.ChangeSummary)
                ? (newVersion == 1 ? "Initial version" : "Updated page")
                : request.ChangeSummary.Trim();

            InsertRevision(conn, tx, slug, new WikiRevision
            {
                Version = newVersion,
                Title = page.Title,
                Content = page.Content,
                IsPublic = page.IsPublic,
                Tags = [.. page.Tags],
                ChangeSummary = summary,
                RestoredFromVersion = null,
                ContentHash = hash,
                SizeBytes = Encoding.UTF8.GetByteCount(page.Content),
                OwnerId = page.OwnerId,
                CreatedAt = now,
                CreatedBy = request.ActorEmail
            });

            tx.Commit();
            return new SavePageResult(page, true);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> DeletePageAsync(string slug, string actorEmail, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            // If the page existed in cloud (base_cloud_version IS NOT NULL), mark dirty so sync offers to delete it.
            // If it was created & deleted purely offline, clear is_dirty so we don't propose deleting a nonexistent cloud page.
            cmd.CommandText = """
                UPDATE wiki_pages
                SET is_deleted = 1,
                    updated_at = $updated_at,
                    updated_by = $updated_by,
                    is_dirty = CASE WHEN base_cloud_version IS NOT NULL THEN 1 ELSE 0 END
                WHERE slug = $slug AND is_deleted = 0;
                """;
            cmd.Parameters.AddWithValue("$slug", normalized);
            cmd.Parameters.AddWithValue("$updated_at", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$updated_by", actorEmail);
            return cmd.ExecuteNonQuery() > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<IReadOnlyList<WikiRevision>> ListRevisionsAsync(string slug, bool includePrivateRevisions, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = includePrivateRevisions
            ? """
              SELECT version, title, content, is_public, tags_json, change_summary, restored_from_version,
                     content_hash, size_bytes, owner_id, created_at, created_by
              FROM wiki_revisions
              WHERE slug = $slug
              ORDER BY version DESC;
              """
            : """
              SELECT version, title, content, is_public, tags_json, change_summary, restored_from_version,
                     content_hash, size_bytes, owner_id, created_at, created_by
              FROM wiki_revisions
              WHERE slug = $slug AND is_public = 1
              ORDER BY version DESC;
              """;
        cmd.Parameters.AddWithValue("$slug", normalized);
        var list = new List<WikiRevision>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadRevision(reader));
        return Task.FromResult<IReadOnlyList<WikiRevision>>(list);
    }

    public Task<WikiRevision?> GetRevisionAsync(string slug, int version, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT version, title, content, is_public, tags_json, change_summary, restored_from_version,
                   content_hash, size_bytes, owner_id, created_at, created_by
            FROM wiki_revisions
            WHERE slug = $slug AND version = $version;
            """;
        cmd.Parameters.AddWithValue("$slug", normalized);
        cmd.Parameters.AddWithValue("$version", version);
        using var reader = cmd.ExecuteReader();
        return Task.FromResult(reader.Read() ? ReadRevision(reader) : null);
    }

    public async Task<WikiPage?> RestoreRevisionAsync(string slug, int targetVersion, string actorUid, string actorEmail, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            WikiPage? current = null;
            string? baseContentHash = null;
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = """
                    SELECT slug, title, content, excerpt, is_public, tags_json, current_version, content_hash,
                           owner_id, created_at, created_by, updated_at, updated_by, is_deleted, base_content_hash
                    FROM wiki_pages
                    WHERE slug = $slug;
                    """;
                sel.Parameters.AddWithValue("$slug", normalized);
                using var r = sel.ExecuteReader();
                if (r.Read())
                {
                    current = ReadPage(r);
                    baseContentHash = r.IsDBNull(14) ? null : r.GetString(14);
                }
            }

            if (current is null)
                return null;

            WikiRevision? target = null;
            using (var selRev = conn.CreateCommand())
            {
                selRev.Transaction = tx;
                selRev.CommandText = """
                    SELECT version, title, content, is_public, tags_json, change_summary, restored_from_version,
                           content_hash, size_bytes, owner_id, created_at, created_by
                    FROM wiki_revisions
                    WHERE slug = $slug AND version = $version;
                    """;
                selRev.Parameters.AddWithValue("$slug", normalized);
                selRev.Parameters.AddWithValue("$version", targetVersion);
                using var r = selRev.ExecuteReader();
                if (r.Read())
                    target = ReadRevision(r);
            }

            if (target is null)
                return null;

            var now = DateTimeOffset.UtcNow;
            var newVersion = current.CurrentVersion + 1;
            var hash = WikiPage.ComputeHash(target.Title, target.Content, target.IsPublic, target.Tags);
            var isDirty = !string.Equals(baseContentHash, hash, StringComparison.Ordinal);

            current.Title = target.Title;
            current.Content = target.Content;
            current.Excerpt = _markdown.BuildExcerpt(target.Content);
            current.IsPublic = target.IsPublic;
            current.Tags = [.. target.Tags];
            current.CurrentVersion = newVersion;
            current.ContentHash = hash;
            current.UpdatedAt = now;
            current.UpdatedBy = actorEmail;
            current.IsDeleted = false;

            using (var upd = conn.CreateCommand())
            {
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE wiki_pages
                    SET title = $title,
                        content = $content,
                        excerpt = $excerpt,
                        is_public = $is_public,
                        tags_json = $tags_json,
                        current_version = $current_version,
                        content_hash = $content_hash,
                        updated_at = $updated_at,
                        updated_by = $updated_by,
                        is_deleted = 0,
                        is_dirty = $is_dirty
                    WHERE slug = $slug;
                    """;
                upd.Parameters.AddWithValue("$slug", normalized);
                upd.Parameters.AddWithValue("$title", current.Title);
                upd.Parameters.AddWithValue("$content", current.Content);
                upd.Parameters.AddWithValue("$excerpt", current.Excerpt);
                upd.Parameters.AddWithValue("$is_public", current.IsPublic ? 1 : 0);
                upd.Parameters.AddWithValue("$tags_json", JsonSerializer.Serialize(current.Tags));
                upd.Parameters.AddWithValue("$current_version", current.CurrentVersion);
                upd.Parameters.AddWithValue("$content_hash", current.ContentHash);
                upd.Parameters.AddWithValue("$updated_at", current.UpdatedAt.ToString("O"));
                upd.Parameters.AddWithValue("$updated_by", current.UpdatedBy);
                upd.Parameters.AddWithValue("$is_dirty", isDirty ? 1 : 0);
                upd.ExecuteNonQuery();
            }

            InsertRevision(conn, tx, normalized, new WikiRevision
            {
                Version = newVersion,
                Title = current.Title,
                Content = current.Content,
                IsPublic = current.IsPublic,
                Tags = [.. current.Tags],
                ChangeSummary = $"Restored from v{targetVersion}",
                RestoredFromVersion = targetVersion,
                ContentHash = hash,
                SizeBytes = Encoding.UTF8.GetByteCount(current.Content),
                OwnerId = string.IsNullOrWhiteSpace(current.OwnerId) ? actorUid : current.OwnerId,
                CreatedAt = now,
                CreatedBy = actorEmail
            });

            tx.Commit();
            return current;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SaveAttachmentAsync(WikiAttachment attachment, byte[]? contentBytes, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO wiki_attachments (
                    id, page_slug, file_name, stored_name, content_type, size_bytes, is_image,
                    storage_provider, external_id, storage_folder, drive_web_view_link, sha256,
                    owner_id, uploaded_at, uploaded_by, content_blob, is_deleted, is_dirty
                ) VALUES (
                    $id, $page_slug, $file_name, $stored_name, $content_type, $size_bytes, $is_image,
                    $storage_provider, $external_id, $storage_folder, $drive_web_view_link, $sha256,
                    $owner_id, $uploaded_at, $uploaded_by, $content_blob, 0, 1
                )
                ON CONFLICT(id) DO UPDATE SET
                    page_slug = excluded.page_slug,
                    file_name = excluded.file_name,
                    stored_name = excluded.stored_name,
                    content_type = excluded.content_type,
                    size_bytes = excluded.size_bytes,
                    is_image = excluded.is_image,
                    storage_provider = excluded.storage_provider,
                    external_id = excluded.external_id,
                    storage_folder = excluded.storage_folder,
                    drive_web_view_link = excluded.drive_web_view_link,
                    sha256 = excluded.sha256,
                    content_blob = COALESCE(excluded.content_blob, wiki_attachments.content_blob),
                    is_deleted = 0,
                    is_dirty = 1;
                """;
            BindAttachmentParams(cmd, attachment, contentBytes, isDirty: true);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<WikiAttachment?> GetAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, page_slug, file_name, stored_name, content_type, size_bytes, is_image,
                   storage_provider, external_id, storage_folder, drive_web_view_link, sha256,
                   owner_id, uploaded_at, uploaded_by
            FROM wiki_attachments
            WHERE id = $id AND is_deleted = 0;
            """;
        cmd.Parameters.AddWithValue("$id", attachmentId);
        using var reader = cmd.ExecuteReader();
        return Task.FromResult(reader.Read() ? ReadAttachment(reader) : null);
    }

    public Task<byte[]?> GetAttachmentBytesAsync(string attachmentId, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT content_blob FROM wiki_attachments WHERE id = $id AND is_deleted = 0;";
        cmd.Parameters.AddWithValue("$id", attachmentId);
        var val = cmd.ExecuteScalar();
        return Task.FromResult(val is byte[] bytes ? bytes : null);
    }

    public Task<IReadOnlyList<WikiAttachment>> ListAttachmentsForPageAsync(string pageSlug, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(pageSlug);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, page_slug, file_name, stored_name, content_type, size_bytes, is_image,
                   storage_provider, external_id, storage_folder, drive_web_view_link, sha256,
                   owner_id, uploaded_at, uploaded_by
            FROM wiki_attachments
            WHERE page_slug = $slug AND is_deleted = 0
            ORDER BY uploaded_at DESC;
            """;
        cmd.Parameters.AddWithValue("$slug", normalized);
        var list = new List<WikiAttachment>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadAttachment(reader));
        return Task.FromResult<IReadOnlyList<WikiAttachment>>(list);
    }

    public Task<IReadOnlyList<WikiAttachment>> ListAllAttachmentsAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, page_slug, file_name, stored_name, content_type, size_bytes, is_image,
                   storage_provider, external_id, storage_folder, drive_web_view_link, sha256,
                   owner_id, uploaded_at, uploaded_by
            FROM wiki_attachments
            WHERE is_deleted = 0
            ORDER BY uploaded_at DESC;
            """;
        var list = new List<WikiAttachment>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(ReadAttachment(reader));
        return Task.FromResult<IReadOnlyList<WikiAttachment>>(list);
    }

    public async Task<bool> DeleteAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE wiki_attachments
                SET is_deleted = 1,
                    is_dirty = 1
                WHERE id = $id AND is_deleted = 0;
                """;
            cmd.Parameters.AddWithValue("$id", attachmentId);
            return cmd.ExecuteNonQuery() > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<WikiUser?> GetUserByUidAsync(string uid, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT uid, username, email, display_name, role, created_at, created_by FROM wiki_users WHERE uid = $uid;";
        cmd.Parameters.AddWithValue("$uid", uid);
        using var r = cmd.ExecuteReader();
        return Task.FromResult(r.Read() ? ReadUser(r) : null);
    }

    public Task<WikiUser?> GetUserByEmailAsync(string email, CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT uid, username, email, display_name, role, created_at, created_by FROM wiki_users WHERE lower(email) = lower($email);";
        cmd.Parameters.AddWithValue("$email", email);
        using var r = cmd.ExecuteReader();
        return Task.FromResult(r.Read() ? ReadUser(r) : null);
    }

    public Task<IReadOnlyList<WikiUser>> ListUsersAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT uid, username, email, display_name, role, created_at, created_by FROM wiki_users ORDER BY username ASC;";
        var list = new List<WikiUser>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(ReadUser(r));
        return Task.FromResult<IReadOnlyList<WikiUser>>(list);
    }

    public async Task UpsertUserAsync(WikiUser user, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO wiki_users (uid, username, email, display_name, role, created_at, created_by)
                VALUES ($uid, $username, $email, $display_name, $role, $created_at, $created_by)
                ON CONFLICT(uid) DO UPDATE SET
                    username = excluded.username,
                    email = excluded.email,
                    display_name = excluded.display_name,
                    role = excluded.role;
                """;
            cmd.Parameters.AddWithValue("$uid", user.Uid);
            cmd.Parameters.AddWithValue("$username", user.Username);
            cmd.Parameters.AddWithValue("$email", user.Email);
            cmd.Parameters.AddWithValue("$display_name", user.DisplayName);
            cmd.Parameters.AddWithValue("$role", user.Role);
            cmd.Parameters.AddWithValue("$created_at", (user.CreatedAt == default ? DateTimeOffset.UtcNow : user.CreatedAt).ToString("O"));
            cmd.Parameters.AddWithValue("$created_by", user.CreatedBy);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<bool> DeleteUserAsync(string uid, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM wiki_users WHERE uid = $uid;";
            cmd.Parameters.AddWithValue("$uid", uid);
            return cmd.ExecuteNonQuery() > 0;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<OfflineSyncStatus> GetSyncStatusAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        var meta = ReadMetadata(conn);

        int ScalarInt(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        var dirtyPages = ScalarInt("SELECT COUNT(*) FROM wiki_pages WHERE is_dirty = 1 AND is_deleted = 0;");
        var dirtyDeletedPages = ScalarInt("SELECT COUNT(*) FROM wiki_pages WHERE is_dirty = 1 AND is_deleted = 1 AND base_cloud_version IS NOT NULL;");
        var dirtyAttachments = ScalarInt("SELECT COUNT(*) FROM wiki_attachments WHERE is_dirty = 1 AND is_deleted = 0;");
        var dirtyDeletedAttachments = ScalarInt("SELECT COUNT(*) FROM wiki_attachments WHERE is_dirty = 1 AND is_deleted = 1;");
        var totalPages = ScalarInt("SELECT COUNT(*) FROM wiki_pages WHERE is_deleted = 0;");
        var totalAttachments = ScalarInt("SELECT COUNT(*) FROM wiki_attachments WHERE is_deleted = 0;");

        meta.TryGetValue("last_import_at_utc", out var lastImportAt);
        meta.TryGetValue("last_import_snapshot_id", out var snapshotId);
        meta.TryGetValue("last_exported_from", out var exportedFrom);

        return Task.FromResult(new OfflineSyncStatus(
            IsOfflineMode: true,
            SqlitePath: _dbPath,
            LastImportAtUtc: lastImportAt,
            LastImportSnapshotId: snapshotId,
            LastExportedFrom: exportedFrom,
            DirtyPageCount: dirtyPages,
            DirtyDeletedPageCount: dirtyDeletedPages,
            DirtyAttachmentCount: dirtyAttachments,
            DirtyDeletedAttachmentCount: dirtyDeletedAttachments,
            TotalPages: totalPages,
            TotalAttachments: totalAttachments));
    }

    public Task<IReadOnlyDictionary<string, string>> GetSyncMetadataAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        return Task.FromResult<IReadOnlyDictionary<string, string>>(ReadMetadata(conn));
    }

    public async Task SetSyncMetadataAsync(string key, string value, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            SetMetadata(conn, null, key, value);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<ZipImportResult> ImportSnapshotAsync(
        IReadOnlyList<WikiPage> pages,
        IReadOnlyDictionary<string, IReadOnlyList<WikiRevision>> revisionsBySlug,
        IReadOnlyList<(WikiAttachment Attachment, byte[] Bytes)> attachments,
        bool cleanReplace,
        string snapshotId,
        string exportedFrom,
        CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            var dirtyPageSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var dirtyAttachmentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (cleanReplace)
            {
                using var clear = conn.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM wiki_pages; DELETE FROM wiki_revisions; DELETE FROM wiki_attachments;";
                clear.ExecuteNonQuery();
            }
            else
            {
                using (var selDirty = conn.CreateCommand())
                {
                    selDirty.Transaction = tx;
                    selDirty.CommandText = "SELECT slug FROM wiki_pages WHERE is_dirty = 1;";
                    using var r = selDirty.ExecuteReader();
                    while (r.Read()) dirtyPageSlugs.Add(r.GetString(0));
                }
                using (var selDirtyAtt = conn.CreateCommand())
                {
                    selDirtyAtt.Transaction = tx;
                    selDirtyAtt.CommandText = "SELECT id FROM wiki_attachments WHERE is_dirty = 1;";
                    using var r = selDirtyAtt.ExecuteReader();
                    while (r.Read()) dirtyAttachmentIds.Add(r.GetString(0));
                }
            }

            var importedPages = 0;
            var preservedDirty = 0;
            var importedRevisions = 0;
            var importedAttachments = 0;
            var warnings = new List<string>();

            foreach (var p in pages)
            {
                var slug = SlugNormalizer.Normalize(p.Slug);
                if (!cleanReplace && dirtyPageSlugs.Contains(slug))
                {
                    preservedDirty++;
                    continue;
                }

                var contentHash = string.IsNullOrWhiteSpace(p.ContentHash)
                    ? WikiPage.ComputeHash(p.Title, p.Content, p.IsPublic, p.Tags ?? [])
                    : p.ContentHash;
                var excerpt = string.IsNullOrWhiteSpace(p.Excerpt)
                    ? _markdown.BuildExcerpt(p.Content)
                    : p.Excerpt;
                var version = Math.Max(1, p.CurrentVersion);
                var createdAt = p.CreatedAt == default ? DateTimeOffset.UtcNow : p.CreatedAt;
                var updatedAt = p.UpdatedAt == default ? createdAt : p.UpdatedAt;

                using (var upsert = conn.CreateCommand())
                {
                    upsert.Transaction = tx;
                    upsert.CommandText = """
                        INSERT INTO wiki_pages (
                            slug, title, content, excerpt, is_public, tags_json, current_version, content_hash,
                            owner_id, created_at, created_by, updated_at, updated_by, is_deleted,
                            base_cloud_version, base_content_hash, is_dirty
                        ) VALUES (
                            $slug, $title, $content, $excerpt, $is_public, $tags_json, $current_version, $content_hash,
                            $owner_id, $created_at, $created_by, $updated_at, $updated_by, 0,
                            $base_cloud_version, $base_content_hash, 0
                        )
                        ON CONFLICT(slug) DO UPDATE SET
                            title = excluded.title,
                            content = excluded.content,
                            excerpt = excluded.excerpt,
                            is_public = excluded.is_public,
                            tags_json = excluded.tags_json,
                            current_version = excluded.current_version,
                            content_hash = excluded.content_hash,
                            owner_id = excluded.owner_id,
                            created_at = excluded.created_at,
                            created_by = excluded.created_by,
                            updated_at = excluded.updated_at,
                            updated_by = excluded.updated_by,
                            is_deleted = 0,
                            base_cloud_version = excluded.base_cloud_version,
                            base_content_hash = excluded.base_content_hash,
                            is_dirty = 0;
                        """;
                    upsert.Parameters.AddWithValue("$slug", slug);
                    upsert.Parameters.AddWithValue("$title", p.Title);
                    upsert.Parameters.AddWithValue("$content", p.Content);
                    upsert.Parameters.AddWithValue("$excerpt", excerpt);
                    upsert.Parameters.AddWithValue("$is_public", p.IsPublic ? 1 : 0);
                    upsert.Parameters.AddWithValue("$tags_json", JsonSerializer.Serialize(p.Tags ?? []));
                    upsert.Parameters.AddWithValue("$current_version", version);
                    upsert.Parameters.AddWithValue("$content_hash", contentHash);
                    upsert.Parameters.AddWithValue("$owner_id", string.IsNullOrWhiteSpace(p.OwnerId) ? "offline-admin" : p.OwnerId);
                    upsert.Parameters.AddWithValue("$created_at", createdAt.ToString("O"));
                    upsert.Parameters.AddWithValue("$created_by", p.CreatedBy ?? string.Empty);
                    upsert.Parameters.AddWithValue("$updated_at", updatedAt.ToString("O"));
                    upsert.Parameters.AddWithValue("$updated_by", p.UpdatedBy ?? string.Empty);
                    upsert.Parameters.AddWithValue("$base_cloud_version", version);
                    upsert.Parameters.AddWithValue("$base_content_hash", contentHash);
                    upsert.ExecuteNonQuery();
                }

                if (revisionsBySlug.TryGetValue(slug, out var revList) && revList.Count > 0)
                {
                    foreach (var rev in revList)
                    {
                        InsertRevision(conn, tx, slug, rev);
                        importedRevisions++;
                    }
                }
                else
                {
                    InsertRevision(conn, tx, slug, new WikiRevision
                    {
                        Version = version,
                        Title = p.Title,
                        Content = p.Content,
                        IsPublic = p.IsPublic,
                        Tags = [.. (p.Tags ?? [])],
                        ChangeSummary = "Imported from cloud ZIP snapshot",
                        ContentHash = contentHash,
                        SizeBytes = Encoding.UTF8.GetByteCount(p.Content),
                        OwnerId = string.IsNullOrWhiteSpace(p.OwnerId) ? "offline-admin" : p.OwnerId,
                        CreatedAt = updatedAt,
                        CreatedBy = p.UpdatedBy ?? string.Empty
                    });
                    importedRevisions++;
                }

                importedPages++;
            }

            foreach (var (att, bytes) in attachments)
            {
                if (!cleanReplace && dirtyAttachmentIds.Contains(att.Id))
                    continue;

                using var upsertAtt = conn.CreateCommand();
                upsertAtt.Transaction = tx;
                upsertAtt.CommandText = """
                    INSERT INTO wiki_attachments (
                        id, page_slug, file_name, stored_name, content_type, size_bytes, is_image,
                        storage_provider, external_id, storage_folder, drive_web_view_link, sha256,
                        owner_id, uploaded_at, uploaded_by, content_blob, is_deleted, is_dirty
                    ) VALUES (
                        $id, $page_slug, $file_name, $stored_name, $content_type, $size_bytes, $is_image,
                        $storage_provider, $external_id, $storage_folder, $drive_web_view_link, $sha256,
                        $owner_id, $uploaded_at, $uploaded_by, $content_blob, 0, 0
                    )
                    ON CONFLICT(id) DO UPDATE SET
                        page_slug = excluded.page_slug,
                        file_name = excluded.file_name,
                        stored_name = excluded.stored_name,
                        content_type = excluded.content_type,
                        size_bytes = excluded.size_bytes,
                        is_image = excluded.is_image,
                        storage_provider = excluded.storage_provider,
                        external_id = excluded.external_id,
                        storage_folder = excluded.storage_folder,
                        drive_web_view_link = excluded.drive_web_view_link,
                        sha256 = excluded.sha256,
                        content_blob = excluded.content_blob,
                        is_deleted = 0,
                        is_dirty = 0;
                    """;
                BindAttachmentParams(upsertAtt, att, bytes, isDirty: false);
                upsertAtt.ExecuteNonQuery();
                importedAttachments++;
            }

            SetMetadata(conn, tx, "last_import_at_utc", DateTimeOffset.UtcNow.ToString("O"));
            SetMetadata(conn, tx, "last_import_snapshot_id", snapshotId);
            SetMetadata(conn, tx, "last_exported_from", exportedFrom);

            tx.Commit();
            return new ZipImportResult(
                importedPages,
                preservedDirty,
                importedRevisions,
                importedAttachments,
                snapshotId,
                exportedFrom,
                warnings);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public Task<OfflineSyncBundle> BuildOfflineSyncBundleAsync(CancellationToken ct = default)
    {
        using var conn = OpenConnection();
        var meta = ReadMetadata(conn);
        var bundle = new OfflineSyncBundle
        {
            SchemaVersion = 2,
            GeneratedAtUtc = DateTimeOffset.UtcNow,
            SourceSnapshotId = meta.GetValueOrDefault("last_import_snapshot_id", string.Empty),
            SourceExportedFrom = meta.GetValueOrDefault("last_exported_from", string.Empty)
        };

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT p.slug, p.title, p.content, p.is_public, p.tags_json, p.current_version,
                       p.content_hash, p.base_cloud_version, p.base_content_hash, p.updated_at,
                       p.updated_by, p.is_deleted,
                       COALESCE((SELECT r.change_summary FROM wiki_revisions r WHERE r.slug = p.slug AND r.version = p.current_version), '') AS change_summary
                FROM wiki_pages p
                WHERE p.is_dirty = 1
                ORDER BY p.slug ASC;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var slug = r.GetString(0);
                var isDeleted = r.GetInt32(11) != 0;
                var baseVersion = r.IsDBNull(7) ? (int?)null : r.GetInt32(7);

                if (isDeleted)
                {
                    if (baseVersion.HasValue)
                        bundle.DeletedPageSlugs.Add(slug);
                    continue;
                }

                bundle.UpsertedPages.Add(new OfflineSyncPageItem
                {
                    Slug = slug,
                    Title = r.GetString(1),
                    Content = r.GetString(2),
                    IsPublic = r.GetInt32(3) != 0,
                    Tags = ParseTags(r.GetString(4)),
                    LocalVersion = r.GetInt32(5),
                    ContentHash = r.GetString(6),
                    BaseCloudVersion = baseVersion,
                    BaseContentHash = r.IsDBNull(8) ? null : r.GetString(8),
                    UpdatedAt = ParseTimestamp(r.GetString(9)),
                    UpdatedBy = r.GetString(10),
                    ChangeSummary = r.GetString(12)
                });
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, page_slug, file_name, stored_name, content_type, size_bytes, is_image,
                       sha256, uploaded_at, uploaded_by, is_deleted
                FROM wiki_attachments
                WHERE is_dirty = 1
                ORDER BY uploaded_at ASC;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var id = r.GetString(0);
                var isDeleted = r.GetInt32(10) != 0;
                if (isDeleted)
                {
                    bundle.DeletedAttachmentIds.Add(id);
                    continue;
                }

                var fileName = r.GetString(2);
                var safeName = SlugNormalizer.SanitizeFileName(fileName).Replace("/", "_").Replace("\\", "_").Replace("..", "_");
                bundle.AddedAttachments.Add(new OfflineSyncAttachmentItem
                {
                    Id = id,
                    PageSlug = r.GetString(1),
                    FileName = fileName,
                    StoredName = r.GetString(3),
                    ContentType = r.GetString(4),
                    SizeBytes = r.GetInt64(5),
                    IsImage = r.GetInt32(6) != 0,
                    Sha256 = r.GetString(7),
                    ZipPath = $"files/{id}-{safeName}",
                    UploadedAt = ParseTimestamp(r.GetString(8)),
                    UploadedBy = r.GetString(9)
                });
            }
        }

        return Task.FromResult(bundle);
    }

    public async Task MarkAllCleanAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE wiki_pages
                    SET is_dirty = 0,
                        base_cloud_version = current_version,
                        base_content_hash = content_hash
                    WHERE is_deleted = 0;
                    DELETE FROM wiki_pages WHERE is_deleted = 1;
                    UPDATE wiki_attachments SET is_dirty = 0 WHERE is_deleted = 0;
                    DELETE FROM wiki_attachments WHERE is_deleted = 1;
                    """;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static void InsertRevision(SqliteConnection conn, SqliteTransaction tx, string slug, WikiRevision rev)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO wiki_revisions (
                slug, version, title, content, is_public, tags_json, change_summary,
                restored_from_version, content_hash, size_bytes, owner_id, created_at, created_by
            ) VALUES (
                $slug, $version, $title, $content, $is_public, $tags_json, $change_summary,
                $restored_from_version, $content_hash, $size_bytes, $owner_id, $created_at, $created_by
            );
            """;
        cmd.Parameters.AddWithValue("$slug", slug);
        cmd.Parameters.AddWithValue("$version", rev.Version);
        cmd.Parameters.AddWithValue("$title", rev.Title);
        cmd.Parameters.AddWithValue("$content", rev.Content);
        cmd.Parameters.AddWithValue("$is_public", rev.IsPublic ? 1 : 0);
        cmd.Parameters.AddWithValue("$tags_json", JsonSerializer.Serialize(rev.Tags ?? []));
        cmd.Parameters.AddWithValue("$change_summary", rev.ChangeSummary ?? string.Empty);
        cmd.Parameters.AddWithValue("$restored_from_version", (object?)rev.RestoredFromVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$content_hash", string.IsNullOrWhiteSpace(rev.ContentHash)
            ? WikiPage.ComputeHash(rev.Title, rev.Content, rev.IsPublic, rev.Tags ?? [])
            : rev.ContentHash);
        cmd.Parameters.AddWithValue("$size_bytes", rev.SizeBytes > 0 ? rev.SizeBytes : Encoding.UTF8.GetByteCount(rev.Content ?? string.Empty));
        cmd.Parameters.AddWithValue("$owner_id", rev.OwnerId ?? string.Empty);
        cmd.Parameters.AddWithValue("$created_at", (rev.CreatedAt == default ? DateTimeOffset.UtcNow : rev.CreatedAt).ToString("O"));
        cmd.Parameters.AddWithValue("$created_by", rev.CreatedBy ?? string.Empty);
        cmd.ExecuteNonQuery();
    }

    private static void BindAttachmentParams(SqliteCommand cmd, WikiAttachment att, byte[]? bytes, bool isDirty)
    {
        cmd.Parameters.AddWithValue("$id", att.Id);
        cmd.Parameters.AddWithValue("$page_slug", SlugNormalizer.Normalize(att.PageSlug));
        cmd.Parameters.AddWithValue("$file_name", att.FileName);
        cmd.Parameters.AddWithValue("$stored_name", att.StoredName ?? string.Empty);
        cmd.Parameters.AddWithValue("$content_type", string.IsNullOrWhiteSpace(att.ContentType) ? "application/octet-stream" : att.ContentType);
        cmd.Parameters.AddWithValue("$size_bytes", bytes?.LongLength ?? att.SizeBytes);
        cmd.Parameters.AddWithValue("$is_image", att.IsImage ? 1 : 0);
        cmd.Parameters.AddWithValue("$storage_provider", string.IsNullOrWhiteSpace(att.StorageProvider) ? "SqliteLocal" : att.StorageProvider);
        cmd.Parameters.AddWithValue("$external_id", att.ExternalId ?? string.Empty);
        cmd.Parameters.AddWithValue("$storage_folder", string.IsNullOrWhiteSpace(att.StorageFolder) ? "local" : att.StorageFolder);
        cmd.Parameters.AddWithValue("$drive_web_view_link", att.DriveWebViewLink ?? string.Empty);
        cmd.Parameters.AddWithValue("$sha256", att.Sha256 ?? string.Empty);
        cmd.Parameters.AddWithValue("$owner_id", string.IsNullOrWhiteSpace(att.OwnerId) ? "offline-admin" : att.OwnerId);
        cmd.Parameters.AddWithValue("$uploaded_at", (att.UploadedAt == default ? DateTimeOffset.UtcNow : att.UploadedAt).ToString("O"));
        cmd.Parameters.AddWithValue("$uploaded_by", att.UploadedBy ?? string.Empty);
        cmd.Parameters.AddWithValue("$content_blob", (object?)bytes ?? DBNull.Value);
        _ = isDirty;
    }

    private static Dictionary<string, string> ReadMetadata(SqliteConnection conn)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM sync_metadata;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            dict[r.GetString(0)] = r.GetString(1);
        return dict;
    }

    private static void SetMetadata(SqliteConnection conn, SqliteTransaction? tx, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO sync_metadata (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.ExecuteNonQuery();
    }

    private static WikiPage ReadPage(SqliteDataReader r) => new()
    {
        Slug = r.GetString(0),
        Title = r.GetString(1),
        Content = r.GetString(2),
        Excerpt = r.GetString(3),
        IsPublic = r.GetInt32(4) != 0,
        Tags = ParseTags(r.GetString(5)),
        CurrentVersion = r.GetInt32(6),
        ContentHash = r.GetString(7),
        OwnerId = r.GetString(8),
        CreatedAt = ParseTimestamp(r.GetString(9)),
        CreatedBy = r.GetString(10),
        UpdatedAt = ParseTimestamp(r.GetString(11)),
        UpdatedBy = r.GetString(12),
        IsDeleted = r.GetInt32(13) != 0
    };

    private static WikiRevision ReadRevision(SqliteDataReader r) => new()
    {
        Version = r.GetInt32(0),
        Title = r.GetString(1),
        Content = r.GetString(2),
        IsPublic = r.GetInt32(3) != 0,
        Tags = ParseTags(r.GetString(4)),
        ChangeSummary = r.GetString(5),
        RestoredFromVersion = r.IsDBNull(6) ? null : r.GetInt32(6),
        ContentHash = r.GetString(7),
        SizeBytes = r.GetInt32(8),
        OwnerId = r.GetString(9),
        CreatedAt = ParseTimestamp(r.GetString(10)),
        CreatedBy = r.GetString(11)
    };

    private static WikiAttachment ReadAttachment(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        PageSlug = r.GetString(1),
        FileName = r.GetString(2),
        StoredName = r.GetString(3),
        ContentType = r.GetString(4),
        SizeBytes = r.GetInt64(5),
        IsImage = r.GetInt32(6) != 0,
        StorageProvider = r.GetString(7),
        ExternalId = r.GetString(8),
        StorageFolder = r.GetString(9),
        DriveWebViewLink = r.GetString(10),
        Sha256 = r.GetString(11),
        OwnerId = r.GetString(12),
        UploadedAt = ParseTimestamp(r.GetString(13)),
        UploadedBy = r.GetString(14)
    };

    private static WikiUser ReadUser(SqliteDataReader r) => new()
    {
        Uid = r.GetString(0),
        Username = r.GetString(1),
        Email = r.GetString(2),
        DisplayName = r.GetString(3),
        Role = r.GetString(4),
        CreatedAt = ParseTimestamp(r.GetString(5)),
        CreatedBy = r.GetString(6)
    };

    private static List<string> ParseTags(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static DateTimeOffset ParseTimestamp(string iso) =>
        DateTimeOffset.TryParse(iso, out var dto) ? dto : DateTimeOffset.UtcNow;
}
