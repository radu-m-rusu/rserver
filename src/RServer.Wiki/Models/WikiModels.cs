using System.Security.Cryptography;
using System.Text;

namespace RServer.Wiki.Models;

public sealed class WikiOptions
{
    public const string SectionName = "Wiki";

    public string ProjectId { get; set; } = string.Empty;
    public string FirestoreDatabaseId { get; set; } = "rserver-wiki-db";
    public string AllowedEditorEmail { get; set; } = "radumrusu@gmail.com";
    public List<string> AdditionalAdminEmails { get; set; } = ["radurusu@yahoo.com", "radurusu@yhotmail.com"];
    public string DefaultAdminUsername { get; set; } = "radu";
    public string UsernameEmailDomain { get; set; } = "rserver.wiki";
    public string DriveDefaultFolder { get; set; } = "bin";
    public string GoogleClientId { get; set; } = string.Empty;
    public long MaxUploadBytes { get; set; } = 30 * 1024 * 1024; // 30 MiB
    public long MaxInlineCacheBytes { get; set; } = 8 * 1024 * 1024; // 8 MiB chunk cache in Firestore
    public long MaxSyncZipBytes { get; set; } = 100 * 1024 * 1024; // 100 MiB max sync archive
    public bool UseInMemoryRepository { get; set; } = false;
    public string StorageMode { get; set; } = "Firestore"; // "Firestore" | "Sqlite" | "InMemory"
    public string SqlitePath { get; set; } = "./data/rserver-wiki.db";
    public string ImportZipPath { get; set; } = string.Empty;

    public bool IsOfflineSqliteMode =>
        string.Equals(StorageMode, "Sqlite", StringComparison.OrdinalIgnoreCase);

    public string DefaultAdminEmail => $"{DefaultAdminUsername.Trim().ToLowerInvariant()}@{UsernameEmailDomain}";

    public string ResolveLoginEmail(string usernameOrEmail)
    {
        var trimmed = (usernameOrEmail ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(trimmed)) return string.Empty;
        return trimmed.Contains('@') ? trimmed : $"{trimmed}@{UsernameEmailDomain}";
    }

    public bool IsBootstrapAdminEmail(string? email)
    {
        if (string.IsNullOrWhiteSpace(email)) return false;
        var trimmed = email.Trim();
        if (string.Equals(trimmed, AllowedEditorEmail, StringComparison.OrdinalIgnoreCase))
            return true;
        if (string.Equals(trimmed, DefaultAdminEmail, StringComparison.OrdinalIgnoreCase))
            return true;
        return AdditionalAdminEmails is not null &&
               AdditionalAdminEmails.Any(a => !string.IsNullOrWhiteSpace(a) &&
                                              string.Equals(a.Trim(), trimmed, StringComparison.OrdinalIgnoreCase));
    }
}

public static class WikiRoles
{
    public const string Admin = "admin";
    public const string Editor = "editor";
    public const string Viewer = "viewer";

    public static string Normalize(string? role) => (role ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        Admin => Admin,
        Editor => Editor,
        _ => Viewer
    };

    public static bool CanEdit(string? role) =>
        string.Equals(role, Admin, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, Editor, StringComparison.OrdinalIgnoreCase);

    public static bool CanViewPrivate(string? role) =>
        CanEdit(role) || string.Equals(role, Viewer, StringComparison.OrdinalIgnoreCase);

    public static bool IsAdmin(string? role) =>
        string.Equals(role, Admin, StringComparison.OrdinalIgnoreCase);
}

public sealed class WikiUser
{
    public string Uid { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Role { get; set; } = WikiRoles.Viewer;
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
}

public sealed class WikiPage
{
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string Excerpt { get; set; } = string.Empty;
    public bool IsPublic { get; set; } = true;
    public List<string> Tags { get; set; } = [];
    public int CurrentVersion { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = string.Empty;
    public bool IsDeleted { get; set; }

    public static string ComputeHash(string title, string content, bool isPublic, IEnumerable<string> tags)
    {
        var normalizedTags = string.Join(",", tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
        var payload = $"{title}\n{isPublic}\n{normalizedTags}\n{content}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(bytes);
    }
}

public sealed class WikiRevision
{
    public int Version { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool IsPublic { get; set; } = true;
    public List<string> Tags { get; set; } = [];
    public string ChangeSummary { get; set; } = string.Empty;
    public int? RestoredFromVersion { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public int SizeBytes { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = string.Empty;

    public string RevisionDocId => Version.ToString("D6");
}

public sealed class WikiAttachment
{
    public string Id { get; set; } = string.Empty;
    public string PageSlug { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string StoredName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public bool IsImage { get; set; }
    public string StorageProvider { get; set; } = "FirestoreChunk";
    public string ExternalId { get; set; } = string.Empty;
    public string StorageFolder { get; set; } = "My Drive/bin";
    public string DriveWebViewLink { get; set; } = string.Empty;
    public string Sha256 { get; set; } = string.Empty;
    public int ChunkCount { get; set; }
    public string OwnerId { get; set; } = string.Empty;
    public DateTimeOffset UploadedAt { get; set; }
    public string UploadedBy { get; set; } = string.Empty;
}

public sealed record SavePageRequest(
    string Slug,
    string Title,
    string Content,
    bool IsPublic,
    List<string> Tags,
    string ChangeSummary,
    int ExpectedVersion,
    string ActorUid,
    string ActorEmail);

public sealed record SavePageResult(
    WikiPage Page,
    bool CreatedNewRevision,
    bool IsConflict = false,
    int ActualVersion = 0);

public sealed record DiffResult(
    string Slug,
    WikiRevision FromRevision,
    WikiRevision ToRevision,
    bool TitleChanged,
    bool VisibilityChanged,
    bool TagsChanged,
    string Mode,
    List<SideBySideDiffRow> SideBySideRows,
    List<UnifiedDiffRow> UnifiedRows,
    int AddedLines,
    int RemovedLines);

public sealed record DiffPieceSegment(string Text, string ChangeType);

public sealed record SideBySideDiffRow(
    int? OldLineNumber,
    string OldChangeType,
    List<DiffPieceSegment> OldSegments,
    int? NewLineNumber,
    string NewChangeType,
    List<DiffPieceSegment> NewSegments);

public sealed record UnifiedDiffRow(
    int? LineNumber,
    string ChangeType,
    string Text);

public sealed record SearchHit(
    string Slug,
    string Title,
    bool IsPublic,
    List<string> Tags,
    string HighlightedSnippetHtml,
    DateTimeOffset UpdatedAt,
    int Score);

public sealed record StaticExportOptions(
    bool IncludePrivatePages = true,
    bool IncludeBinaryAttachments = true,
    bool IncludeRevisions = true);

public sealed record OfflineSyncStatus(
    bool IsOfflineMode,
    string SqlitePath,
    string? LastImportAtUtc,
    string? LastImportSnapshotId,
    string? LastExportedFrom,
    int DirtyPageCount,
    int DirtyDeletedPageCount,
    int DirtyAttachmentCount,
    int DirtyDeletedAttachmentCount,
    int TotalPages,
    int TotalAttachments)
{
    public int TotalDirtyCount =>
        DirtyPageCount + DirtyDeletedPageCount + DirtyAttachmentCount + DirtyDeletedAttachmentCount;
}

public sealed class OfflineSyncBundle
{
    public int SchemaVersion { get; set; } = 2;
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public string SourceSnapshotId { get; set; } = string.Empty;
    public string SourceExportedFrom { get; set; } = string.Empty;
    public List<OfflineSyncPageItem> UpsertedPages { get; set; } = [];
    public List<string> DeletedPageSlugs { get; set; } = [];
    public List<OfflineSyncAttachmentItem> AddedAttachments { get; set; } = [];
    public List<string> DeletedAttachmentIds { get; set; } = [];
}

public sealed class OfflineSyncPageItem
{
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public bool IsPublic { get; set; } = true;
    public List<string> Tags { get; set; } = [];
    public int LocalVersion { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public int? BaseCloudVersion { get; set; }
    public string? BaseContentHash { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = string.Empty;
    public string ChangeSummary { get; set; } = string.Empty;
}

public sealed class OfflineSyncAttachmentItem
{
    public string Id { get; set; } = string.Empty;
    public string PageSlug { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string StoredName { get; set; } = string.Empty;
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public bool IsImage { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public string ZipPath { get; set; } = string.Empty;
    public DateTimeOffset UploadedAt { get; set; }
    public string UploadedBy { get; set; } = string.Empty;
}

public enum SyncItemClassification
{
    New,
    CleanUpdate,
    Unchanged,
    Conflict,
    Delete
}

public sealed record SyncPagePreviewItem(
    string Slug,
    string Title,
    SyncItemClassification Classification,
    int? CloudVersion,
    bool? CloudIsPublic,
    string? CloudTitle,
    bool IncomingIsPublic,
    string IncomingTitle,
    int IncomingLocalVersion,
    int? BaseCloudVersion,
    bool DefaultSelected,
    DiffResult? ConflictDiff,
    OfflineSyncPageItem? IncomingPage);

public sealed record SyncAttachmentPreviewItem(
    string Id,
    string PageSlug,
    string FileName,
    string StoredName,
    string ContentType,
    long SizeBytes,
    bool IsImage,
    string Sha256,
    SyncItemClassification Classification,
    bool DefaultSelected,
    byte[]? Bytes);

public sealed record SyncPreviewResult(
    string PreviewId,
    string OwnerUid,
    string SourceFileName,
    DateTimeOffset GeneratedAtUtc,
    List<SyncPagePreviewItem> Pages,
    List<SyncAttachmentPreviewItem> Attachments,
    List<string> Warnings)
{
    public int NewPageCount => Pages.Count(p => p.Classification == SyncItemClassification.New);
    public int CleanUpdateCount => Pages.Count(p => p.Classification == SyncItemClassification.CleanUpdate);
    public int ConflictCount => Pages.Count(p => p.Classification == SyncItemClassification.Conflict);
    public int DeletePageCount => Pages.Count(p => p.Classification == SyncItemClassification.Delete);
    public int UnchangedPageCount => Pages.Count(p => p.Classification == SyncItemClassification.Unchanged);
    public int NewAttachmentCount => Attachments.Count(a => a.Classification == SyncItemClassification.New);
    public int DeleteAttachmentCount => Attachments.Count(a => a.Classification == SyncItemClassification.Delete);
}

public sealed record SyncApplySelection(
    string PreviewId,
    HashSet<string> ApplySlugs,
    HashSet<string> DeleteSlugs,
    HashSet<string> ApplyAttachmentIds,
    HashSet<string> DeleteAttachmentIds);

public sealed record SyncApplySummary(
    int CreatedPages,
    int UpdatedPages,
    int ConflictResolvedPages,
    int DeletedPages,
    int SkippedPages,
    int UploadedAttachments,
    int DeletedAttachments,
    List<string> AppliedSlugs,
    List<string> Warnings);

public sealed record ZipImportResult(
    int ImportedPages,
    int PreservedDirtyPages,
    int ImportedRevisions,
    int ImportedAttachments,
    string SnapshotId,
    string ExportedFrom,
    List<string> Warnings);
