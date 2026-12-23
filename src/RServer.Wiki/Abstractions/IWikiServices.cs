using RServer.Wiki.Models;

namespace RServer.Wiki.Abstractions;

public interface IWikiRepository
{
    Task<WikiPage?> GetPageAsync(string slug, CancellationToken ct = default);
    Task<IReadOnlyList<WikiPage>> ListPagesAsync(bool includePrivate, CancellationToken ct = default);
    Task<SavePageResult> SavePageAsync(SavePageRequest request, CancellationToken ct = default);
    Task<bool> DeletePageAsync(string slug, string actorEmail, CancellationToken ct = default);

    Task<IReadOnlyList<WikiRevision>> ListRevisionsAsync(string slug, bool includePrivateRevisions, CancellationToken ct = default);
    Task<WikiRevision?> GetRevisionAsync(string slug, int version, CancellationToken ct = default);
    Task<WikiPage?> RestoreRevisionAsync(string slug, int targetVersion, string actorUid, string actorEmail, CancellationToken ct = default);

    Task SaveAttachmentAsync(WikiAttachment attachment, byte[]? contentBytes, CancellationToken ct = default);
    Task<WikiAttachment?> GetAttachmentAsync(string attachmentId, CancellationToken ct = default);
    Task<byte[]?> GetAttachmentBytesAsync(string attachmentId, CancellationToken ct = default);
    Task<IReadOnlyList<WikiAttachment>> ListAttachmentsForPageAsync(string pageSlug, CancellationToken ct = default);
    Task<IReadOnlyList<WikiAttachment>> ListAllAttachmentsAsync(CancellationToken ct = default);
    Task<bool> DeleteAttachmentAsync(string attachmentId, CancellationToken ct = default);

    Task<WikiUser?> GetUserByUidAsync(string uid, CancellationToken ct = default);
    Task<WikiUser?> GetUserByEmailAsync(string email, CancellationToken ct = default);
    Task<IReadOnlyList<WikiUser>> ListUsersAsync(CancellationToken ct = default);
    Task UpsertUserAsync(WikiUser user, CancellationToken ct = default);
    Task<bool> DeleteUserAsync(string uid, CancellationToken ct = default);
}

public interface IMarkdownService
{
    string RenderToSafeHtml(string markdown, IReadOnlySet<string>? existingSlugs = null);
    string ExtractPlainText(string markdown);
    string BuildExcerpt(string markdown, int maxLength = 220);
}

public interface IDiffService
{
    DiffResult ComputeDiff(string slug, WikiRevision from, WikiRevision to, string mode = "split");
}

public interface ISearchIndexService
{
    Task EnsureHydratedAsync(CancellationToken ct = default);
    Task RefreshAsync(CancellationToken ct = default);
    void Upsert(WikiPage page);
    void Remove(string slug);
    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, bool includePrivate, int limit = 25, CancellationToken ct = default);
    Task<IReadOnlyList<WikiPage>> ListCachedPagesAsync(bool includePrivate, CancellationToken ct = default);
}

public interface IStaticSiteExporter
{
    Task ExportToStreamAsync(
        Stream outputStream,
        StaticExportOptions options,
        string cssContent,
        string? driveAccessToken = null,
        CancellationToken ct = default);
}

public interface ISyncableWikiRepository
{
    Task<OfflineSyncStatus> GetSyncStatusAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetSyncMetadataAsync(CancellationToken ct = default);
    Task SetSyncMetadataAsync(string key, string value, CancellationToken ct = default);
    Task<ZipImportResult> ImportSnapshotAsync(
        IReadOnlyList<WikiPage> pages,
        IReadOnlyDictionary<string, IReadOnlyList<WikiRevision>> revisionsBySlug,
        IReadOnlyList<(WikiAttachment Attachment, byte[] Bytes)> attachments,
        bool cleanReplace,
        string snapshotId,
        string exportedFrom,
        CancellationToken ct = default);
    Task<OfflineSyncBundle> BuildOfflineSyncBundleAsync(CancellationToken ct = default);
    Task MarkAllCleanAsync(CancellationToken ct = default);
}

public interface IWikiSyncService
{
    Task<ZipImportResult> ImportZipIntoLocalAsync(Stream zipStream, bool cleanReplace, CancellationToken ct = default);
    Task ExportOfflineChangesZipAsync(Stream outputStream, CancellationToken ct = default);
    Task<SyncPreviewResult> BuildWebSyncPreviewAsync(Stream zipStream, string fileName, string adminUid, CancellationToken ct = default);
    SyncPreviewResult? GetCachedPreview(string previewId, string adminUid);
    Task<SyncApplySummary> ApplyWebSyncAsync(
        SyncApplySelection selection,
        string adminUid,
        string adminEmail,
        string? driveAccessToken = null,
        CancellationToken ct = default);
}
