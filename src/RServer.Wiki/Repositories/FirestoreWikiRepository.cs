using System.Text;
using Google.Cloud.Firestore;
using Microsoft.Extensions.Options;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;

namespace RServer.Wiki.Repositories;

public sealed class FirestoreWikiRepository : IWikiRepository
{
    private const string PagesCollection = "wiki_pages";
    private const string RevisionsSubcollection = "revisions";
    private const string AttachmentsCollection = "wiki_attachments";
    private const string ChunksSubcollection = "chunks";
    private const string UsersCollection = "wiki_users";
    private const int ChunkSizeBytes = 650 * 1024; // ~650 KiB binary -> ~870 KB base64 (< 1 MiB Firestore limit)

    private readonly FirestoreDb _db;
    private readonly IMarkdownService _markdown;

    public FirestoreWikiRepository(IOptions<WikiOptions> options, IMarkdownService markdown)
    {
        var opts = options.Value;
        _markdown = markdown;
        _db = new FirestoreDbBuilder
        {
            ProjectId = opts.ProjectId,
            DatabaseId = string.IsNullOrWhiteSpace(opts.FirestoreDatabaseId) ? "(default)" : opts.FirestoreDatabaseId
        }.Build();
    }

    public async Task<WikiPage?> GetPageAsync(string slug, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        var snap = await _db.Collection(PagesCollection).Document(normalized).GetSnapshotAsync(ct);
        if (!snap.Exists) return null;
        var page = MapPage(snap);
        return page.IsDeleted ? null : page;
    }

    public async Task<IReadOnlyList<WikiPage>> ListPagesAsync(bool includePrivate, CancellationToken ct = default)
    {
        Query query = _db.Collection(PagesCollection).WhereEqualTo("isDeleted", false);
        if (!includePrivate)
            query = query.WhereEqualTo("isPublic", true);

        var snapshot = await query.GetSnapshotAsync(ct);
        return snapshot.Documents
            .Select(MapPage)
            .OrderByDescending(p => p.UpdatedAt)
            .ToList();
    }

    public async Task<SavePageResult> SavePageAsync(SavePageRequest request, CancellationToken ct = default)
    {
        var slug = SlugNormalizer.Normalize(request.Slug);
        var now = DateTimeOffset.UtcNow;
        var hash = WikiPage.ComputeHash(request.Title, request.Content, request.IsPublic, request.Tags);
        var excerpt = _markdown.BuildExcerpt(request.Content);

        var pageRef = _db.Collection(PagesCollection).Document(slug);

        return await _db.RunTransactionAsync(async tx =>
        {
            var snap = await tx.GetSnapshotAsync(pageRef, ct);
            WikiPage? existing = snap.Exists ? MapPage(snap) : null;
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

            var page = new WikiPage
            {
                Slug = slug,
                Title = request.Title.Trim(),
                Content = request.Content,
                Excerpt = excerpt,
                IsPublic = request.IsPublic,
                Tags = [.. request.Tags],
                CurrentVersion = newVersion,
                ContentHash = hash,
                OwnerId = ownerId,
                CreatedAt = createdAt,
                CreatedBy = createdBy,
                UpdatedAt = now,
                UpdatedBy = request.ActorEmail,
                IsDeleted = false
            };

            var revision = new WikiRevision
            {
                Version = newVersion,
                Title = page.Title,
                Content = page.Content,
                IsPublic = page.IsPublic,
                Tags = [.. page.Tags],
                ChangeSummary = string.IsNullOrWhiteSpace(request.ChangeSummary)
                    ? (newVersion == 1 ? "Initial version" : "Updated page")
                    : request.ChangeSummary.Trim(),
                RestoredFromVersion = null,
                ContentHash = hash,
                SizeBytes = Encoding.UTF8.GetByteCount(page.Content),
                OwnerId = ownerId,
                CreatedAt = now,
                CreatedBy = request.ActorEmail
            };

            tx.Set(pageRef, ToPageDictionary(page));
            var revRef = pageRef.Collection(RevisionsSubcollection).Document(revision.RevisionDocId);
            tx.Set(revRef, ToRevisionDictionary(revision));

            return new SavePageResult(page, true);
        }, cancellationToken: ct);
    }

    public async Task<bool> DeletePageAsync(string slug, string actorEmail, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        var pageRef = _db.Collection(PagesCollection).Document(normalized);
        var snap = await pageRef.GetSnapshotAsync(ct);
        if (!snap.Exists) return false;

        await pageRef.UpdateAsync(new Dictionary<string, object>
        {
            ["isDeleted"] = true,
            ["updatedAt"] = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
            ["updatedBy"] = actorEmail
        }, cancellationToken: ct);
        return true;
    }

    public async Task<IReadOnlyList<WikiRevision>> ListRevisionsAsync(string slug, bool includePrivateRevisions, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        var revCol = _db.Collection(PagesCollection).Document(normalized).Collection(RevisionsSubcollection);
        var snapshot = await revCol.GetSnapshotAsync(ct);
        return snapshot.Documents
            .Select(MapRevision)
            .Where(r => includePrivateRevisions || r.IsPublic)
            .OrderByDescending(r => r.Version)
            .ToList();
    }

    public async Task<WikiRevision?> GetRevisionAsync(string slug, int version, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        var docId = version.ToString("D6");
        var snap = await _db.Collection(PagesCollection)
            .Document(normalized)
            .Collection(RevisionsSubcollection)
            .Document(docId)
            .GetSnapshotAsync(ct);
        return snap.Exists ? MapRevision(snap) : null;
    }

    public async Task<WikiPage?> RestoreRevisionAsync(string slug, int targetVersion, string actorUid, string actorEmail, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        var pageRef = _db.Collection(PagesCollection).Document(normalized);
        var targetRef = pageRef.Collection(RevisionsSubcollection).Document(targetVersion.ToString("D6"));

        return await _db.RunTransactionAsync(async tx =>
        {
            var pageSnap = await tx.GetSnapshotAsync(pageRef, ct);
            var targetSnap = await tx.GetSnapshotAsync(targetRef, ct);
            if (!pageSnap.Exists || !targetSnap.Exists) return null;

            var page = MapPage(pageSnap);
            var target = MapRevision(targetSnap);
            var now = DateTimeOffset.UtcNow;
            var newVersion = page.CurrentVersion + 1;
            var hash = WikiPage.ComputeHash(target.Title, target.Content, target.IsPublic, target.Tags);

            page.Title = target.Title;
            page.Content = target.Content;
            page.Excerpt = _markdown.BuildExcerpt(target.Content);
            page.IsPublic = target.IsPublic;
            page.Tags = [.. target.Tags];
            page.CurrentVersion = newVersion;
            page.ContentHash = hash;
            page.UpdatedAt = now;
            page.UpdatedBy = actorEmail;
            page.IsDeleted = false;

            var restoredRev = new WikiRevision
            {
                Version = newVersion,
                Title = page.Title,
                Content = page.Content,
                IsPublic = page.IsPublic,
                Tags = [.. page.Tags],
                ChangeSummary = $"Restored from v{targetVersion}",
                RestoredFromVersion = targetVersion,
                ContentHash = hash,
                SizeBytes = Encoding.UTF8.GetByteCount(page.Content),
                OwnerId = page.OwnerId is { Length: > 0 } oid ? oid : actorUid,
                CreatedAt = now,
                CreatedBy = actorEmail
            };

            tx.Set(pageRef, ToPageDictionary(page));
            tx.Set(pageRef.Collection(RevisionsSubcollection).Document(restoredRev.RevisionDocId), ToRevisionDictionary(restoredRev));
            return page;
        }, cancellationToken: ct);
    }

    public async Task SaveAttachmentAsync(WikiAttachment attachment, byte[]? contentBytes, CancellationToken ct = default)
    {
        var docRef = _db.Collection(AttachmentsCollection).Document(attachment.Id);
        var chunkCount = 0;

        if (contentBytes is { Length: > 0 })
        {
            var offset = 0;
            while (offset < contentBytes.Length)
            {
                var len = Math.Min(ChunkSizeBytes, contentBytes.Length - offset);
                var slice = new byte[len];
                Buffer.BlockCopy(contentBytes, offset, slice, 0, len);
                var chunkDoc = docRef.Collection(ChunksSubcollection).Document(chunkCount.ToString("D4"));
                await chunkDoc.SetAsync(new Dictionary<string, object>
                {
                    ["index"] = chunkCount,
                    ["dataBase64"] = Convert.ToBase64String(slice),
                    ["ownerId"] = attachment.OwnerId
                }, cancellationToken: ct);
                offset += len;
                chunkCount++;
            }
        }

        attachment.ChunkCount = chunkCount;
        await docRef.SetAsync(ToAttachmentDictionary(attachment), cancellationToken: ct);
    }

    public async Task<WikiAttachment?> GetAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        var snap = await _db.Collection(AttachmentsCollection).Document(attachmentId).GetSnapshotAsync(ct);
        return snap.Exists ? MapAttachment(snap) : null;
    }

    public async Task<byte[]?> GetAttachmentBytesAsync(string attachmentId, CancellationToken ct = default)
    {
        var chunksSnap = await _db.Collection(AttachmentsCollection)
            .Document(attachmentId)
            .Collection(ChunksSubcollection)
            .GetSnapshotAsync(ct);

        if (chunksSnap.Count == 0) return null;

        var ordered = chunksSnap.Documents
            .Select(d => (Index: d.GetValue<int>("index"), Data: d.GetValue<string>("dataBase64")))
            .OrderBy(x => x.Index)
            .ToList();

        using var ms = new MemoryStream();
        foreach (var item in ordered)
        {
            var bytes = Convert.FromBase64String(item.Data);
            ms.Write(bytes, 0, bytes.Length);
        }

        return ms.ToArray();
    }

    public async Task<IReadOnlyList<WikiAttachment>> ListAttachmentsForPageAsync(string pageSlug, CancellationToken ct = default)
    {
        var normalized = SlugNormalizer.Normalize(pageSlug);
        var snap = await _db.Collection(AttachmentsCollection)
            .WhereEqualTo("pageSlug", normalized)
            .GetSnapshotAsync(ct);

        return snap.Documents
            .Select(MapAttachment)
            .OrderByDescending(a => a.UploadedAt)
            .ToList();
    }

    public async Task<IReadOnlyList<WikiAttachment>> ListAllAttachmentsAsync(CancellationToken ct = default)
    {
        var snap = await _db.Collection(AttachmentsCollection).GetSnapshotAsync(ct);
        return snap.Documents
            .Select(MapAttachment)
            .OrderByDescending(a => a.UploadedAt)
            .ToList();
    }

    public async Task<bool> DeleteAttachmentAsync(string attachmentId, CancellationToken ct = default)
    {
        var docRef = _db.Collection(AttachmentsCollection).Document(attachmentId);
        var snap = await docRef.GetSnapshotAsync(ct);
        if (!snap.Exists) return false;

        var chunks = await docRef.Collection(ChunksSubcollection).GetSnapshotAsync(ct);
        foreach (var chunk in chunks.Documents)
            await chunk.Reference.DeleteAsync(cancellationToken: ct);

        await docRef.DeleteAsync(cancellationToken: ct);
        return true;
    }

    public async Task<WikiUser?> GetUserByUidAsync(string uid, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(uid)) return null;
        var snap = await _db.Collection(UsersCollection).Document(uid).GetSnapshotAsync(ct);
        return snap.Exists ? MapUser(snap) : null;
    }

    public async Task<WikiUser?> GetUserByEmailAsync(string email, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email)) return null;
        var snap = await _db.Collection(UsersCollection)
            .WhereEqualTo("email", email.Trim().ToLowerInvariant())
            .Limit(1)
            .GetSnapshotAsync(ct);
        return snap.Documents.Count > 0 ? MapUser(snap.Documents[0]) : null;
    }

    public async Task<IReadOnlyList<WikiUser>> ListUsersAsync(CancellationToken ct = default)
    {
        var snap = await _db.Collection(UsersCollection).GetSnapshotAsync(ct);
        return snap.Documents
            .Select(MapUser)
            .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task UpsertUserAsync(WikiUser user, CancellationToken ct = default)
    {
        var docRef = _db.Collection(UsersCollection).Document(user.Uid);
        await docRef.SetAsync(new Dictionary<string, object>
        {
            ["uid"] = user.Uid,
            ["username"] = user.Username.Trim().ToLowerInvariant(),
            ["email"] = user.Email.Trim().ToLowerInvariant(),
            ["displayName"] = user.DisplayName.Trim(),
            ["role"] = WikiRoles.Normalize(user.Role),
            ["createdAt"] = Timestamp.FromDateTimeOffset(user.CreatedAt == default ? DateTimeOffset.UtcNow : user.CreatedAt),
            ["createdBy"] = user.CreatedBy
        }, cancellationToken: ct);
    }

    public async Task<bool> DeleteUserAsync(string uid, CancellationToken ct = default)
    {
        var docRef = _db.Collection(UsersCollection).Document(uid);
        var snap = await docRef.GetSnapshotAsync(ct);
        if (!snap.Exists) return false;
        await docRef.DeleteAsync(cancellationToken: ct);
        return true;
    }

    private static WikiUser MapUser(DocumentSnapshot d) => new()
    {
        Uid = d.TryGetValue("uid", out string uid) ? uid : d.Id,
        Username = d.TryGetValue("username", out string un) ? un : string.Empty,
        Email = d.TryGetValue("email", out string em) ? em : string.Empty,
        DisplayName = d.TryGetValue("displayName", out string dn) ? dn : string.Empty,
        Role = d.TryGetValue("role", out string role) ? WikiRoles.Normalize(role) : WikiRoles.Viewer,
        CreatedAt = d.TryGetValue("createdAt", out Timestamp ca) ? ca.ToDateTimeOffset() : DateTimeOffset.UtcNow,
        CreatedBy = d.TryGetValue("createdBy", out string cb) ? cb : string.Empty
    };

    private static Dictionary<string, object> ToPageDictionary(WikiPage p) => new()
    {
        ["slug"] = p.Slug,
        ["title"] = p.Title,
        ["content"] = p.Content,
        ["excerpt"] = p.Excerpt,
        ["isPublic"] = p.IsPublic,
        ["tags"] = p.Tags,
        ["currentVersion"] = p.CurrentVersion,
        ["contentHash"] = p.ContentHash,
        ["ownerId"] = p.OwnerId,
        ["createdAt"] = Timestamp.FromDateTimeOffset(p.CreatedAt),
        ["createdBy"] = p.CreatedBy,
        ["updatedAt"] = Timestamp.FromDateTimeOffset(p.UpdatedAt),
        ["updatedBy"] = p.UpdatedBy,
        ["isDeleted"] = p.IsDeleted
    };

    private static Dictionary<string, object> ToRevisionDictionary(WikiRevision r)
    {
        var dict = new Dictionary<string, object>
        {
            ["version"] = r.Version,
            ["title"] = r.Title,
            ["content"] = r.Content,
            ["isPublic"] = r.IsPublic,
            ["tags"] = r.Tags,
            ["changeSummary"] = r.ChangeSummary,
            ["contentHash"] = r.ContentHash,
            ["sizeBytes"] = r.SizeBytes,
            ["ownerId"] = r.OwnerId,
            ["createdAt"] = Timestamp.FromDateTimeOffset(r.CreatedAt),
            ["createdBy"] = r.CreatedBy
        };
        if (r.RestoredFromVersion.HasValue)
            dict["restoredFromVersion"] = r.RestoredFromVersion.Value;
        return dict;
    }

    private static Dictionary<string, object> ToAttachmentDictionary(WikiAttachment a) => new()
    {
        ["id"] = a.Id,
        ["pageSlug"] = a.PageSlug,
        ["fileName"] = a.FileName,
        ["storedName"] = a.StoredName,
        ["contentType"] = a.ContentType,
        ["sizeBytes"] = a.SizeBytes,
        ["isImage"] = a.IsImage,
        ["storageProvider"] = a.StorageProvider,
        ["externalId"] = a.ExternalId,
        ["storageFolder"] = a.StorageFolder,
        ["driveWebViewLink"] = a.DriveWebViewLink,
        ["sha256"] = a.Sha256,
        ["chunkCount"] = a.ChunkCount,
        ["ownerId"] = a.OwnerId,
        ["uploadedAt"] = Timestamp.FromDateTimeOffset(a.UploadedAt),
        ["uploadedBy"] = a.UploadedBy
    };

    private static WikiPage MapPage(DocumentSnapshot d) => new()
    {
        Slug = d.TryGetValue("slug", out string slug) ? slug : d.Id,
        Title = d.TryGetValue("title", out string title) ? title : d.Id,
        Content = d.TryGetValue("content", out string content) ? content : string.Empty,
        Excerpt = d.TryGetValue("excerpt", out string excerpt) ? excerpt : string.Empty,
        IsPublic = !d.TryGetValue("isPublic", out bool isPub) || isPub,
        Tags = d.TryGetValue("tags", out List<string> tags) ? tags : [],
        CurrentVersion = d.TryGetValue("currentVersion", out int ver) ? ver : 1,
        ContentHash = d.TryGetValue("contentHash", out string hash) ? hash : string.Empty,
        OwnerId = d.TryGetValue("ownerId", out string ownerId) ? ownerId : string.Empty,
        CreatedAt = d.TryGetValue("createdAt", out Timestamp createdAt) ? createdAt.ToDateTimeOffset() : DateTimeOffset.UtcNow,
        CreatedBy = d.TryGetValue("createdBy", out string createdBy) ? createdBy : string.Empty,
        UpdatedAt = d.TryGetValue("updatedAt", out Timestamp updatedAt) ? updatedAt.ToDateTimeOffset() : DateTimeOffset.UtcNow,
        UpdatedBy = d.TryGetValue("updatedBy", out string updatedBy) ? updatedBy : string.Empty,
        IsDeleted = d.TryGetValue("isDeleted", out bool deleted) && deleted
    };

    private static WikiRevision MapRevision(DocumentSnapshot d) => new()
    {
        Version = d.TryGetValue("version", out int ver) ? ver : 1,
        Title = d.TryGetValue("title", out string title) ? title : string.Empty,
        Content = d.TryGetValue("content", out string content) ? content : string.Empty,
        IsPublic = !d.TryGetValue("isPublic", out bool isPub) || isPub,
        Tags = d.TryGetValue("tags", out List<string> tags) ? tags : [],
        ChangeSummary = d.TryGetValue("changeSummary", out string summary) ? summary : string.Empty,
        RestoredFromVersion = d.TryGetValue("restoredFromVersion", out int rfv) ? rfv : null,
        ContentHash = d.TryGetValue("contentHash", out string hash) ? hash : string.Empty,
        SizeBytes = d.TryGetValue("sizeBytes", out int size) ? size : 0,
        OwnerId = d.TryGetValue("ownerId", out string ownerId) ? ownerId : string.Empty,
        CreatedAt = d.TryGetValue("createdAt", out Timestamp createdAt) ? createdAt.ToDateTimeOffset() : DateTimeOffset.UtcNow,
        CreatedBy = d.TryGetValue("createdBy", out string createdBy) ? createdBy : string.Empty
    };

    private static WikiAttachment MapAttachment(DocumentSnapshot d) => new()
    {
        Id = d.TryGetValue("id", out string id) ? id : d.Id,
        PageSlug = d.TryGetValue("pageSlug", out string slug) ? slug : string.Empty,
        FileName = d.TryGetValue("fileName", out string fn) ? fn : "file",
        StoredName = d.TryGetValue("storedName", out string sn) ? sn : "file",
        ContentType = d.TryGetValue("contentType", out string ct) ? ct : "application/octet-stream",
        SizeBytes = d.TryGetValue("sizeBytes", out long size) ? size : 0,
        IsImage = d.TryGetValue("isImage", out bool isImg) && isImg,
        StorageProvider = d.TryGetValue("storageProvider", out string sp) ? sp : "FirestoreChunk",
        ExternalId = d.TryGetValue("externalId", out string eid) ? eid : string.Empty,
        StorageFolder = d.TryGetValue("storageFolder", out string sf) ? sf : "My Drive/bin",
        DriveWebViewLink = d.TryGetValue("driveWebViewLink", out string link) ? link : string.Empty,
        Sha256 = d.TryGetValue("sha256", out string sha) ? sha : string.Empty,
        ChunkCount = d.TryGetValue("chunkCount", out int cc) ? cc : 0,
        OwnerId = d.TryGetValue("ownerId", out string ownerId) ? ownerId : string.Empty,
        UploadedAt = d.TryGetValue("uploadedAt", out Timestamp up) ? up.ToDateTimeOffset() : DateTimeOffset.UtcNow,
        UploadedBy = d.TryGetValue("uploadedBy", out string ub) ? ub : string.Empty
    };
}
