using System.Security.Cryptography;
using System.Text;

namespace RServer.Wiki.Models;

public sealed class WikiOptions
{
    public const string SectionName = "Wiki";

    public string ProjectId { get; set; } = string.Empty;
    public string FirestoreDatabaseId { get; set; } = "rserver-wiki-db";
    public string AllowedEditorEmail { get; set; } = "radumrusu@gmail.com";
    public string DefaultAdminUsername { get; set; } = "radu";
    public string UsernameEmailDomain { get; set; } = "rserver.wiki";
    public string DriveDefaultFolder { get; set; } = "bin";
    public string GoogleClientId { get; set; } = string.Empty;
    public long MaxUploadBytes { get; set; } = 30 * 1024 * 1024; // 30 MiB
    public long MaxInlineCacheBytes { get; set; } = 8 * 1024 * 1024; // 8 MiB chunk cache in Firestore
    public bool UseInMemoryRepository { get; set; } = false;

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
        return string.Equals(email, AllowedEditorEmail, StringComparison.OrdinalIgnoreCase)
            || string.Equals(email, DefaultAdminEmail, StringComparison.OrdinalIgnoreCase);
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
    bool IncludeBinaryAttachments = true);
