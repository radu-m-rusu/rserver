using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Storage;

namespace RServer.Wiki.Services;

public sealed partial class WikiSyncService : IWikiSyncService
{
    private const long MaxTotalUncompressedBytes = 256L * 1024 * 1024; // 256 MiB zip-bomb cap
    private const long MaxTextEntryBytes = 16L * 1024 * 1024; // 16 MiB max per markdown/json entry
    private static readonly TimeSpan PreviewTtl = TimeSpan.FromMinutes(30);

    private static readonly HashSet<string> PreCompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".pdf", ".zip", ".gz", ".7z", ".mp4", ".mp3", ".woff2"
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    private readonly IWikiRepository _repository;
    private readonly IDiffService _diff;
    private readonly ISearchIndexService _searchIndex;
    private readonly GoogleDriveUploadHelper _driveHelper;
    private readonly WikiOptions _options;
    private readonly ConcurrentDictionary<string, CachedPreview> _previews = new(StringComparer.Ordinal);

    public WikiSyncService(
        IWikiRepository repository,
        IDiffService diff,
        ISearchIndexService searchIndex,
        GoogleDriveUploadHelper driveHelper,
        IOptions<WikiOptions> options)
    {
        _repository = repository;
        _diff = diff;
        _searchIndex = searchIndex;
        _driveHelper = driveHelper;
        _options = options.Value;
    }

    public async Task<ZipImportResult> ImportZipIntoLocalAsync(Stream zipStream, bool cleanReplace, CancellationToken ct = default)
    {
        if (_repository is not ISyncableWikiRepository syncable)
            throw new InvalidOperationException("ZIP snapshot import is only supported when running in local offline SQLite mode.");

        using var buffered = await CopyWithLimitAsync(zipStream, _options.MaxSyncZipBytes, ct);
        using var archive = new ZipArchive(buffered, ZipArchiveMode.Read, leaveOpen: false);
        ValidateArchiveEntries(archive);

        var parsed = await ParseArchiveSnapshotAsync(archive, ct);
        var result = await syncable.ImportSnapshotAsync(
            parsed.Pages,
            parsed.RevisionsBySlug,
            parsed.Attachments,
            cleanReplace,
            parsed.SnapshotId,
            parsed.ExportedFrom,
            ct);

        await _searchIndex.RefreshAsync(ct);
        var combinedWarnings = new List<string>(parsed.Warnings);
        combinedWarnings.AddRange(result.Warnings);
        return result with { Warnings = combinedWarnings };
    }

    public async Task ExportOfflineChangesZipAsync(Stream outputStream, CancellationToken ct = default)
    {
        if (_repository is not ISyncableWikiRepository syncable)
            throw new InvalidOperationException("Offline changes export is only supported when running in local offline SQLite mode.");

        var bundle = await syncable.BuildOfflineSyncBundleAsync(ct);
        using var archive = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true);

        var bundleJson = JsonSerializer.Serialize(bundle, JsonOptions);
        var bundleEntry = archive.CreateEntry("sync-bundle.json", CompressionLevel.Optimal);
        await using (var s = bundleEntry.Open())
        {
            await s.WriteAsync(Encoding.UTF8.GetBytes(bundleJson), ct);
        }

        foreach (var att in bundle.AddedAttachments)
        {
            var bytes = await _repository.GetAttachmentBytesAsync(att.Id, ct);
            if (bytes is null) continue;

            ValidateSafeEntryPath(att.ZipPath);
            var ext = Path.GetExtension(att.ZipPath);
            var level = PreCompressedExtensions.Contains(ext)
                ? CompressionLevel.NoCompression
                : CompressionLevel.Optimal;

            var entry = archive.CreateEntry(att.ZipPath, level);
            await using var es = entry.Open();
            await es.WriteAsync(bytes, ct);
        }
    }

    public async Task<SyncPreviewResult> BuildWebSyncPreviewAsync(
        Stream zipStream,
        string fileName,
        string adminUid,
        CancellationToken ct = default)
    {
        EvictExpiredPreviews();

        using var buffered = await CopyWithLimitAsync(zipStream, _options.MaxSyncZipBytes, ct);
        using var archive = new ZipArchive(buffered, ZipArchiveMode.Read, leaveOpen: false);
        ValidateArchiveEntries(archive);

        var warnings = new List<string>();
        OfflineSyncBundle bundle;
        var attachmentBytesById = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        var syncBundleEntry = archive.GetEntry("sync-bundle.json");
        if (syncBundleEntry is not null)
        {
            var json = await ReadTextEntryAsync(syncBundleEntry, ct);
            bundle = JsonSerializer.Deserialize<OfflineSyncBundle>(json, JsonOptions)
                ?? throw new InvalidDataException("sync-bundle.json could not be parsed.");

            long totalRead = 0;
            foreach (var att in bundle.AddedAttachments)
            {
                if (string.IsNullOrWhiteSpace(att.ZipPath)) continue;
                ValidateSafeEntryPath(att.ZipPath);
                var entry = archive.GetEntry(att.ZipPath);
                if (entry is null)
                {
                    warnings.Add($"Attachment {att.Id} ({att.FileName}) was listed in sync-bundle.json but missing from archive.");
                    continue;
                }

                var bytes = await ReadBinaryEntryAsync(entry, _options.MaxUploadBytes, totalRead, ct);
                totalRead += bytes.LongLength;
                attachmentBytesById[att.Id] = bytes;
            }
        }
        else
        {
            // Fallback: full website ZIP (manifest.json + markdown/*.md + files/*) without sync-bundle.json
            var parsed = await ParseArchiveSnapshotAsync(archive, ct);
            warnings.AddRange(parsed.Warnings);
            bundle = new OfflineSyncBundle
            {
                SchemaVersion = 2,
                GeneratedAtUtc = DateTimeOffset.UtcNow,
                SourceSnapshotId = parsed.SnapshotId,
                SourceExportedFrom = parsed.ExportedFrom
            };

            foreach (var p in parsed.Pages)
            {
                var hash = WikiPage.ComputeHash(p.Title, p.Content, p.IsPublic, p.Tags);
                bundle.UpsertedPages.Add(new OfflineSyncPageItem
                {
                    Slug = p.Slug,
                    Title = p.Title,
                    Content = p.Content,
                    IsPublic = p.IsPublic,
                    Tags = [.. p.Tags],
                    LocalVersion = p.CurrentVersion,
                    ContentHash = hash,
                    BaseCloudVersion = p.CurrentVersion > 0 ? p.CurrentVersion : null,
                    BaseContentHash = string.IsNullOrWhiteSpace(p.ContentHash) ? null : p.ContentHash,
                    UpdatedAt = p.UpdatedAt,
                    UpdatedBy = p.UpdatedBy,
                    ChangeSummary = "Imported from full offline ZIP"
                });
            }

            foreach (var (att, bytes) in parsed.Attachments)
            {
                bundle.AddedAttachments.Add(new OfflineSyncAttachmentItem
                {
                    Id = att.Id,
                    PageSlug = att.PageSlug,
                    FileName = att.FileName,
                    StoredName = att.StoredName,
                    ContentType = att.ContentType,
                    SizeBytes = bytes.LongLength,
                    IsImage = att.IsImage,
                    Sha256 = att.Sha256,
                    UploadedAt = att.UploadedAt,
                    UploadedBy = att.UploadedBy
                });
                attachmentBytesById[att.Id] = bytes;
            }
        }

        // Compare incoming bundle against live repository state
        var livePages = (await _repository.ListPagesAsync(includePrivate: true, ct))
            .ToDictionary(p => p.Slug, StringComparer.OrdinalIgnoreCase);
        var liveAttachments = (await _repository.ListAllAttachmentsAsync(ct))
            .ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);

        var pageItems = new List<SyncPagePreviewItem>();
        foreach (var incoming in bundle.UpsertedPages)
        {
            var slug = SlugNormalizer.Normalize(incoming.Slug);
            incoming.Slug = slug;
            incoming.Tags ??= [];
            var incomingHash = WikiPage.ComputeHash(incoming.Title, incoming.Content, incoming.IsPublic, incoming.Tags);
            incoming.ContentHash = incomingHash;

            if (!livePages.TryGetValue(slug, out var cloud))
            {
                pageItems.Add(new SyncPagePreviewItem(
                    Slug: slug,
                    Title: incoming.Title,
                    Classification: SyncItemClassification.New,
                    CloudVersion: null,
                    CloudIsPublic: null,
                    CloudTitle: null,
                    IncomingIsPublic: incoming.IsPublic,
                    IncomingTitle: incoming.Title,
                    IncomingLocalVersion: incoming.LocalVersion,
                    BaseCloudVersion: incoming.BaseCloudVersion,
                    DefaultSelected: true,
                    ConflictDiff: null,
                    IncomingPage: incoming));
                continue;
            }

            if (string.Equals(cloud.ContentHash, incomingHash, StringComparison.Ordinal))
            {
                pageItems.Add(new SyncPagePreviewItem(
                    Slug: slug,
                    Title: cloud.Title,
                    Classification: SyncItemClassification.Unchanged,
                    CloudVersion: cloud.CurrentVersion,
                    CloudIsPublic: cloud.IsPublic,
                    CloudTitle: cloud.Title,
                    IncomingIsPublic: incoming.IsPublic,
                    IncomingTitle: incoming.Title,
                    IncomingLocalVersion: incoming.LocalVersion,
                    BaseCloudVersion: incoming.BaseCloudVersion,
                    DefaultSelected: false,
                    ConflictDiff: null,
                    IncomingPage: incoming));
                continue;
            }

            var isCleanFastForward = !string.IsNullOrWhiteSpace(incoming.BaseContentHash) &&
                                     string.Equals(cloud.ContentHash, incoming.BaseContentHash, StringComparison.Ordinal);

            if (isCleanFastForward)
            {
                pageItems.Add(new SyncPagePreviewItem(
                    Slug: slug,
                    Title: incoming.Title,
                    Classification: SyncItemClassification.CleanUpdate,
                    CloudVersion: cloud.CurrentVersion,
                    CloudIsPublic: cloud.IsPublic,
                    CloudTitle: cloud.Title,
                    IncomingIsPublic: incoming.IsPublic,
                    IncomingTitle: incoming.Title,
                    IncomingLocalVersion: incoming.LocalVersion,
                    BaseCloudVersion: incoming.BaseCloudVersion,
                    DefaultSelected: true,
                    ConflictDiff: null,
                    IncomingPage: incoming));
            }
            else
            {
                var cloudRev = new WikiRevision
                {
                    Version = cloud.CurrentVersion,
                    Title = cloud.Title,
                    Content = cloud.Content,
                    IsPublic = cloud.IsPublic,
                    Tags = [.. cloud.Tags],
                    CreatedAt = cloud.UpdatedAt,
                    CreatedBy = cloud.UpdatedBy
                };
                var incomingRev = new WikiRevision
                {
                    Version = Math.Max(cloud.CurrentVersion + 1, incoming.LocalVersion),
                    Title = incoming.Title,
                    Content = incoming.Content,
                    IsPublic = incoming.IsPublic,
                    Tags = [.. incoming.Tags],
                    CreatedAt = incoming.UpdatedAt,
                    CreatedBy = incoming.UpdatedBy
                };
                var conflictDiff = _diff.ComputeDiff(slug, cloudRev, incomingRev, "split");

                pageItems.Add(new SyncPagePreviewItem(
                    Slug: slug,
                    Title: incoming.Title,
                    Classification: SyncItemClassification.Conflict,
                    CloudVersion: cloud.CurrentVersion,
                    CloudIsPublic: cloud.IsPublic,
                    CloudTitle: cloud.Title,
                    IncomingIsPublic: incoming.IsPublic,
                    IncomingTitle: incoming.Title,
                    IncomingLocalVersion: incoming.LocalVersion,
                    BaseCloudVersion: incoming.BaseCloudVersion,
                    DefaultSelected: false,
                    ConflictDiff: conflictDiff,
                    IncomingPage: incoming));
            }
        }

        foreach (var delSlugRaw in bundle.DeletedPageSlugs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var delSlug = SlugNormalizer.Normalize(delSlugRaw);
            if (!livePages.TryGetValue(delSlug, out var cloud)) continue;
            pageItems.Add(new SyncPagePreviewItem(
                Slug: delSlug,
                Title: cloud.Title,
                Classification: SyncItemClassification.Delete,
                CloudVersion: cloud.CurrentVersion,
                CloudIsPublic: cloud.IsPublic,
                CloudTitle: cloud.Title,
                IncomingIsPublic: cloud.IsPublic,
                IncomingTitle: cloud.Title,
                IncomingLocalVersion: 0,
                BaseCloudVersion: cloud.CurrentVersion,
                DefaultSelected: false,
                ConflictDiff: null,
                IncomingPage: null));
        }

        var attachmentItems = new List<SyncAttachmentPreviewItem>();
        foreach (var att in bundle.AddedAttachments)
        {
            if (!attachmentBytesById.TryGetValue(att.Id, out var bytes))
                continue;

            var sha = string.IsNullOrWhiteSpace(att.Sha256)
                ? Convert.ToHexStringLower(SHA256.HashData(bytes))
                : att.Sha256;

            if (liveAttachments.TryGetValue(att.Id, out var existing) &&
                string.Equals(existing.Sha256, sha, StringComparison.OrdinalIgnoreCase))
            {
                attachmentItems.Add(new SyncAttachmentPreviewItem(
                    att.Id, att.PageSlug, att.FileName, att.StoredName, att.ContentType,
                    bytes.LongLength, att.IsImage, sha, SyncItemClassification.Unchanged,
                    DefaultSelected: false, Bytes: null));
            }
            else
            {
                attachmentItems.Add(new SyncAttachmentPreviewItem(
                    att.Id, SlugNormalizer.Normalize(att.PageSlug), SlugNormalizer.SanitizeFileName(att.FileName),
                    att.StoredName, att.ContentType, bytes.LongLength, att.IsImage, sha,
                    SyncItemClassification.New, DefaultSelected: true, Bytes: bytes));
            }
        }

        foreach (var delAttId in bundle.DeletedAttachmentIds.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!liveAttachments.TryGetValue(delAttId, out var existing)) continue;
            attachmentItems.Add(new SyncAttachmentPreviewItem(
                existing.Id, existing.PageSlug, existing.FileName, existing.StoredName, existing.ContentType,
                existing.SizeBytes, existing.IsImage, existing.Sha256, SyncItemClassification.Delete,
                DefaultSelected: false, Bytes: null));
        }

        var preview = new SyncPreviewResult(
            PreviewId: Guid.NewGuid().ToString("N"),
            OwnerUid: adminUid,
            SourceFileName: SlugNormalizer.SanitizeFileName(fileName),
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            Pages: pageItems
                .OrderBy(p => p.Classification switch
                {
                    SyncItemClassification.Conflict => 0,
                    SyncItemClassification.New => 1,
                    SyncItemClassification.CleanUpdate => 2,
                    SyncItemClassification.Delete => 3,
                    _ => 4
                })
                .ThenBy(p => p.Slug, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Attachments: attachmentItems,
            Warnings: warnings);

        _previews[preview.PreviewId] = new CachedPreview(preview, DateTimeOffset.UtcNow.Add(PreviewTtl));
        return preview;
    }

    public SyncPreviewResult? GetCachedPreview(string previewId, string adminUid)
    {
        EvictExpiredPreviews();
        if (string.IsNullOrWhiteSpace(previewId)) return null;
        if (_previews.TryGetValue(previewId, out var cached) &&
            cached.ExpiresAtUtc > DateTimeOffset.UtcNow &&
            string.Equals(cached.Preview.OwnerUid, adminUid, StringComparison.Ordinal))
        {
            return cached.Preview;
        }
        return null;
    }

    public async Task<SyncApplySummary> ApplyWebSyncAsync(
        SyncApplySelection selection,
        string adminUid,
        string adminEmail,
        string? driveAccessToken = null,
        CancellationToken ct = default)
    {
        EvictExpiredPreviews();
        if (!_previews.TryGetValue(selection.PreviewId, out var cached) ||
            cached.ExpiresAtUtc <= DateTimeOffset.UtcNow ||
            !string.Equals(cached.Preview.OwnerUid, adminUid, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Sync preview has expired or was not found. Please upload the ZIP archive again.");
        }

        var preview = cached.Preview;
        var created = 0;
        var updated = 0;
        var conflictResolved = 0;
        var deletedPages = 0;
        var skippedPages = 0;
        var uploadedAttachments = 0;
        var deletedAttachments = 0;
        var appliedSlugs = new List<string>();
        var warnings = new List<string>(preview.Warnings);

        foreach (var item in preview.Pages)
        {
            if (item.Classification == SyncItemClassification.Unchanged)
            {
                skippedPages++;
                continue;
            }

            if (item.Classification == SyncItemClassification.Delete)
            {
                if (selection.DeleteSlugs.Contains(item.Slug))
                {
                    if (await _repository.DeletePageAsync(item.Slug, adminEmail, ct))
                    {
                        _searchIndex.Remove(item.Slug);
                        deletedPages++;
                    }
                }
                else
                {
                    skippedPages++;
                }
                continue;
            }

            if (!selection.ApplySlugs.Contains(item.Slug) || item.IncomingPage is null)
            {
                skippedPages++;
                continue;
            }

            var incoming = item.IncomingPage;
            var summary = item.Classification == SyncItemClassification.Conflict
                ? "Synced from offline copy (conflict resolved)"
                : (string.IsNullOrWhiteSpace(incoming.ChangeSummary)
                    ? "Synced from offline copy"
                    : $"{incoming.ChangeSummary} (synced from offline)");

            var saveResult = await _repository.SavePageAsync(new SavePageRequest(
                Slug: item.Slug,
                Title: incoming.Title,
                Content: incoming.Content,
                IsPublic: incoming.IsPublic,
                Tags: [.. incoming.Tags],
                ChangeSummary: summary,
                ExpectedVersion: -1, // Admin-approved sync always appends a new immutable revision vN+1
                ActorUid: adminUid,
                ActorEmail: adminEmail), ct);

            _searchIndex.Upsert(saveResult.Page);
            appliedSlugs.Add(item.Slug);

            switch (item.Classification)
            {
                case SyncItemClassification.New:
                    created++;
                    break;
                case SyncItemClassification.CleanUpdate:
                    updated++;
                    break;
                case SyncItemClassification.Conflict:
                    conflictResolved++;
                    break;
            }
        }

        foreach (var att in preview.Attachments)
        {
            if (att.Classification == SyncItemClassification.Unchanged)
                continue;

            if (att.Classification == SyncItemClassification.Delete)
            {
                if (selection.DeleteAttachmentIds.Contains(att.Id))
                {
                    if (await _repository.DeleteAttachmentAsync(att.Id, ct))
                        deletedAttachments++;
                }
                continue;
            }

            if (att.Classification != SyncItemClassification.New ||
                !selection.ApplyAttachmentIds.Contains(att.Id) ||
                att.Bytes is null)
            {
                continue;
            }

            var safeFileName = SlugNormalizer.SanitizeFileName(att.FileName);
            var storedName = string.IsNullOrWhiteSpace(att.StoredName)
                ? $"{DateTimeOffset.UtcNow:yyyyMMdd}-{att.PageSlug}-{att.Id[..Math.Min(6, att.Id.Length)]}-{safeFileName}"
                : att.StoredName;
            var contentType = string.IsNullOrWhiteSpace(att.ContentType) ? "application/octet-stream" : att.ContentType;
            var storageProvider = "FirestoreChunk";
            var externalId = string.Empty;
            var driveLink = string.Empty;
            var storageFolder = $"My Drive/{_options.DriveDefaultFolder}";

            if (!string.IsNullOrWhiteSpace(driveAccessToken))
            {
                try
                {
                    var driveResult = await _driveHelper.UploadToFolderAsync(
                        driveAccessToken,
                        _options.DriveDefaultFolder,
                        storedName,
                        contentType,
                        att.Bytes,
                        ct);
                    storageProvider = "GoogleDrive";
                    externalId = driveResult.FileId;
                    driveLink = driveResult.WebViewLink;
                    storageFolder = driveResult.FolderPath;
                }
                catch
                {
                    warnings.Add($"Attachment {att.FileName} synced to wiki storage cache (Google Drive mirror unavailable).");
                }
            }

            byte[]? bytesToCache = att.Bytes.LongLength <= _options.MaxInlineCacheBytes ? att.Bytes : null;
            if (bytesToCache is null && string.IsNullOrWhiteSpace(externalId))
            {
                warnings.Add($"Skipped {att.FileName}: exceeds {_options.MaxInlineCacheBytes / (1024 * 1024)} MiB inline cache limit without active Google Drive session.");
                continue;
            }

            var wikiAtt = new WikiAttachment
            {
                Id = att.Id, // Preserve exact ID so ![img](/wiki/files/{id}) links written offline work immediately
                PageSlug = att.PageSlug,
                FileName = safeFileName,
                StoredName = storedName,
                ContentType = contentType,
                SizeBytes = att.Bytes.LongLength,
                IsImage = att.IsImage,
                StorageProvider = storageProvider,
                ExternalId = externalId,
                StorageFolder = storageFolder,
                DriveWebViewLink = driveLink,
                Sha256 = att.Sha256,
                OwnerId = adminUid,
                UploadedAt = DateTimeOffset.UtcNow,
                UploadedBy = adminEmail
            };

            await _repository.SaveAttachmentAsync(wikiAtt, bytesToCache, ct);
            uploadedAttachments++;
        }

        _previews.TryRemove(selection.PreviewId, out _);
        return new SyncApplySummary(
            created,
            updated,
            conflictResolved,
            deletedPages,
            skippedPages,
            uploadedAttachments,
            deletedAttachments,
            appliedSlugs,
            warnings);
    }

    private async Task<ParsedSnapshot> ParseArchiveSnapshotAsync(ZipArchive archive, CancellationToken ct)
    {
        var warnings = new List<string>();
        var pages = new List<WikiPage>();
        var revisionsBySlug = new Dictionary<string, IReadOnlyList<WikiRevision>>(StringComparer.OrdinalIgnoreCase);
        var attachments = new List<(WikiAttachment, byte[])>();
        var snapshotId = Guid.NewGuid().ToString("N");
        var exportedFrom = "zip-import";
        long totalBinaryRead = 0;

        var manifestEntry = archive.GetEntry("manifest.json");
        if (manifestEntry is not null)
        {
            var manifestJson = await ReadTextEntryAsync(manifestEntry, ct);
            using var doc = JsonDocument.Parse(manifestJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("snapshotId", out var sid) && sid.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(sid.GetString()))
                snapshotId = sid.GetString()!;
            if (root.TryGetProperty("exportedFrom", out var ef) && ef.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ef.GetString()))
                exportedFrom = ef.GetString()!;

            if (root.TryGetProperty("pages", out var pagesEl) && pagesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var pEl in pagesEl.EnumerateArray())
                {
                    var slug = pEl.TryGetProperty("slug", out var sl) ? SlugNormalizer.Normalize(sl.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(slug)) continue;

                    var mdPath = pEl.TryGetProperty("markdownPath", out var mp) ? mp.GetString() : $"markdown/{slug}.md";
                    string content = string.Empty;
                    FrontmatterMeta? fm = null;
                    if (!string.IsNullOrWhiteSpace(mdPath))
                    {
                        ValidateSafeEntryPath(mdPath);
                        var mdEntry = archive.GetEntry(mdPath);
                        if (mdEntry is not null)
                        {
                            var rawMd = await ReadTextEntryAsync(mdEntry, ct);
                            (fm, content) = StripFrontmatter(rawMd);
                        }
                        else
                        {
                            warnings.Add($"Markdown file {mdPath} was missing from archive; imported empty body for '{slug}'.");
                        }
                    }

                    var title = pEl.TryGetProperty("title", out var tEl) && !string.IsNullOrWhiteSpace(tEl.GetString())
                        ? tEl.GetString()!
                        : (fm?.Title ?? slug);
                    var isPublic = pEl.TryGetProperty("isPublic", out var pubEl) && pubEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? pubEl.GetBoolean()
                        : (fm?.IsPublic ?? true);
                    var version = pEl.TryGetProperty("version", out var vEl) && vEl.TryGetInt32(out var vInt)
                        ? vInt
                        : (fm?.Version ?? 1);

                    var tags = new List<string>();
                    if (pEl.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var tg in tagsEl.EnumerateArray())
                        {
                            var s = tg.GetString();
                            if (!string.IsNullOrWhiteSpace(s)) tags.Add(s);
                        }
                    }
                    else if (fm?.Tags is { Count: > 0 })
                    {
                        tags.AddRange(fm.Tags);
                    }

                    var createdAt = TryGetDate(pEl, "createdAt") ?? TryGetDate(pEl, "updatedAt") ?? fm?.UpdatedAt ?? DateTimeOffset.UtcNow;
                    var updatedAt = TryGetDate(pEl, "updatedAt") ?? createdAt;
                    var createdBy = pEl.TryGetProperty("createdBy", out var cb) ? cb.GetString() ?? string.Empty : string.Empty;
                    var updatedBy = pEl.TryGetProperty("updatedBy", out var ub) ? ub.GetString() ?? string.Empty : string.Empty;
                    var contentHash = pEl.TryGetProperty("contentHash", out var ch) && !string.IsNullOrWhiteSpace(ch.GetString())
                        ? ch.GetString()!
                        : WikiPage.ComputeHash(title, content, isPublic, tags);

                    pages.Add(new WikiPage
                    {
                        Slug = slug,
                        Title = title,
                        Content = content,
                        IsPublic = isPublic,
                        Tags = tags,
                        CurrentVersion = Math.Max(1, version),
                        ContentHash = contentHash,
                        CreatedAt = createdAt,
                        CreatedBy = createdBy,
                        UpdatedAt = updatedAt,
                        UpdatedBy = updatedBy
                    });

                    var revPath = pEl.TryGetProperty("revisionsPath", out var rp) ? rp.GetString() : $"revisions/{slug}.json";
                    if (!string.IsNullOrWhiteSpace(revPath))
                    {
                        ValidateSafeEntryPath(revPath);
                        var revEntry = archive.GetEntry(revPath);
                        if (revEntry is not null)
                        {
                            try
                            {
                                var revJson = await ReadTextEntryAsync(revEntry, ct);
                                var revs = JsonSerializer.Deserialize<List<WikiRevision>>(revJson, JsonOptions);
                                if (revs is { Count: > 0 })
                                    revisionsBySlug[slug] = revs;
                            }
                            catch
                            {
                                warnings.Add($"Could not parse revision history at {revPath}; imported current version only.");
                            }
                        }
                    }
                }
            }

            if (root.TryGetProperty("files", out var filesEl) && filesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var fEl in filesEl.EnumerateArray())
                {
                    var id = fEl.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
                    var zipPath = fEl.TryGetProperty("zipPath", out var zpEl) ? zpEl.GetString() ?? "" : "";
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(zipPath)) continue;

                    ValidateSafeEntryPath(zipPath);
                    var fileEntry = archive.GetEntry(zipPath);
                    if (fileEntry is null)
                    {
                        warnings.Add($"Attachment {id} ({zipPath}) missing from archive.");
                        continue;
                    }

                    var bytes = await ReadBinaryEntryAsync(fileEntry, _options.MaxUploadBytes, totalBinaryRead, ct);
                    totalBinaryRead += bytes.LongLength;
                    var fileName = fEl.TryGetProperty("fileName", out var fn) ? fn.GetString() ?? id : id;
                    var contentType = fEl.TryGetProperty("contentType", out var ctEl) ? ctEl.GetString() ?? "application/octet-stream" : "application/octet-stream";
                    var isImage = fEl.TryGetProperty("isImage", out var imgEl) && imgEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? imgEl.GetBoolean()
                        : SlugNormalizer.IsSafeRasterImage(contentType, fileName);
                    var sha256 = fEl.TryGetProperty("sha256", out var sEl) && !string.IsNullOrWhiteSpace(sEl.GetString())
                        ? sEl.GetString()!
                        : Convert.ToHexStringLower(SHA256.HashData(bytes));

                    var att = new WikiAttachment
                    {
                        Id = id,
                        PageSlug = fEl.TryGetProperty("pageSlug", out var ps) ? SlugNormalizer.Normalize(ps.GetString() ?? "home") : "home",
                        FileName = SlugNormalizer.SanitizeFileName(fileName),
                        StoredName = fEl.TryGetProperty("storedName", out var sn) ? sn.GetString() ?? string.Empty : string.Empty,
                        ContentType = contentType,
                        SizeBytes = bytes.LongLength,
                        IsImage = isImage,
                        StorageProvider = fEl.TryGetProperty("storageProvider", out var sp) ? sp.GetString() ?? "SqliteLocal" : "SqliteLocal",
                        ExternalId = fEl.TryGetProperty("externalId", out var eid) ? eid.GetString() ?? string.Empty : string.Empty,
                        StorageFolder = fEl.TryGetProperty("storageFolder", out var sf) ? sf.GetString() ?? "local" : "local",
                        Sha256 = sha256,
                        UploadedAt = TryGetDate(fEl, "uploadedAt") ?? DateTimeOffset.UtcNow,
                        UploadedBy = fEl.TryGetProperty("uploadedBy", out var uby) ? uby.GetString() ?? string.Empty : string.Empty
                    };
                    attachments.Add((att, bytes));
                }
            }
        }
        else
        {
            // Fallback: discover markdown/*.md directly if archive has no manifest.json
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.StartsWith("markdown/", StringComparison.OrdinalIgnoreCase) ||
                    !entry.FullName.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rawMd = await ReadTextEntryAsync(entry, ct);
                var (fm, body) = StripFrontmatter(rawMd);
                var fileSlug = Path.GetFileNameWithoutExtension(entry.Name);
                var slug = SlugNormalizer.Normalize(string.IsNullOrWhiteSpace(fm?.Slug) ? fileSlug : fm.Slug);
                var title = string.IsNullOrWhiteSpace(fm?.Title) ? slug : fm.Title;
                var isPublic = fm?.IsPublic ?? true;
                var tags = fm?.Tags ?? [];
                var hash = WikiPage.ComputeHash(title, body, isPublic, tags);

                pages.Add(new WikiPage
                {
                    Slug = slug,
                    Title = title,
                    Content = body,
                    IsPublic = isPublic,
                    Tags = tags,
                    CurrentVersion = Math.Max(1, fm?.Version ?? 1),
                    ContentHash = hash,
                    CreatedAt = fm?.UpdatedAt ?? DateTimeOffset.UtcNow,
                    UpdatedAt = fm?.UpdatedAt ?? DateTimeOffset.UtcNow
                });
            }
        }

        if (pages.Count == 0 && attachments.Count == 0)
            throw new InvalidDataException("ZIP archive did not contain any wiki pages or attachments (missing manifest.json and markdown/*.md).");

        return new ParsedSnapshot(pages, revisionsBySlug, attachments, snapshotId, exportedFrom, warnings);
    }

    private void EvictExpiredPreviews()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _previews)
        {
            if (kv.Value.ExpiresAtUtc <= now)
                _previews.TryRemove(kv.Key, out _);
        }
    }

    private static async Task<MemoryStream> CopyWithLimitAsync(Stream source, long maxBytes, CancellationToken ct)
    {
        var ms = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > maxBytes)
            {
                await ms.DisposeAsync();
                throw new InvalidDataException($"ZIP archive exceeds maximum allowed size of {maxBytes / (1024 * 1024)} MiB.");
            }
            await ms.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        ms.Position = 0;
        return ms;
    }

    public static void ValidateArchiveEntries(ZipArchive archive)
    {
        foreach (var entry in archive.Entries)
        {
            ValidateSafeEntryPath(entry.FullName);
        }
    }

    public static void ValidateSafeEntryPath(string entryPath)
    {
        if (string.IsNullOrWhiteSpace(entryPath))
            throw new InvalidDataException("ZIP archive contains an empty entry path.");
        if (entryPath.StartsWith('/') || entryPath.StartsWith('\\') || entryPath.Contains(':'))
            throw new InvalidDataException($"Unsafe ZIP entry path rejected: '{entryPath}'.");
        if (entryPath.Any(c => char.IsControl(c)))
            throw new InvalidDataException($"ZIP entry path contains invalid control characters: '{entryPath}'.");

        var segments = entryPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == ".."))
            throw new InvalidDataException($"Path traversal (zip-slip) rejected in ZIP entry: '{entryPath}'.");
    }

    private static async Task<string> ReadTextEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        var bytes = await ReadBinaryEntryAsync(entry, MaxTextEntryBytes, 0, ct);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> ReadBinaryEntryAsync(ZipArchiveEntry entry, long maxEntryBytes, long alreadyRead, CancellationToken ct)
    {
        await using var stream = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        long entryBytes = 0;
        long cumulativeBytes = alreadyRead;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            entryBytes += read;
            cumulativeBytes += read;
            if (entryBytes > maxEntryBytes)
                throw new InvalidDataException($"ZIP entry '{entry.FullName}' exceeds maximum allowed size.");
            if (cumulativeBytes > MaxTotalUncompressedBytes)
                throw new InvalidDataException("ZIP archive exceeds maximum allowed uncompressed size.");
            await ms.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        return ms.ToArray();
    }

    private static DateTimeOffset? TryGetDate(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(val.GetString(), out var dto))
            return dto;
        return null;
    }

    private static (FrontmatterMeta? Meta, string Body) StripFrontmatter(string rawMarkdown)
    {
        if (string.IsNullOrEmpty(rawMarkdown))
            return (null, string.Empty);

        var normalized = rawMarkdown.Replace("\r\n", "\n");
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
            return (null, rawMarkdown);

        var endIdx = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        var endLen = 5;
        if (endIdx < 0 && normalized.EndsWith("\n---", StringComparison.Ordinal))
        {
            endIdx = normalized.Length - 4;
            endLen = 4;
        }
        if (endIdx < 0)
            return (null, rawMarkdown);

        var header = normalized[4..endIdx];
        var body = normalized[(endIdx + endLen)..];
        if (body.StartsWith('\n'))
            body = body[1..];

        string? title = null, slug = null;
        bool? isPublic = null;
        int? version = null;
        DateTimeOffset? updatedAt = null;
        var tags = new List<string>();

        foreach (var line in header.Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim().ToLowerInvariant();
            var val = line[(colon + 1)..].Trim();
            switch (key)
            {
                case "title":
                    title = UnquoteYaml(val);
                    break;
                case "slug":
                    slug = UnquoteYaml(val);
                    break;
                case "public":
                    if (bool.TryParse(val, out var pub)) isPublic = pub;
                    break;
                case "version":
                    if (int.TryParse(val, out var ver)) version = ver;
                    break;
                case "updatedat":
                    if (DateTimeOffset.TryParse(val, out var dt)) updatedAt = dt;
                    break;
                case "tags":
                    var inner = val.Trim().TrimStart('[').TrimEnd(']');
                    if (!string.IsNullOrWhiteSpace(inner))
                    {
                        foreach (var t in inner.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            tags.Add(UnquoteYaml(t));
                    }
                    break;
            }
        }

        return (new FrontmatterMeta(title, slug, isPublic, version, tags, updatedAt), body);
    }

    private static string UnquoteYaml(string value)
    {
        var v = value.Trim();
        if (v.Length >= 2 && v.StartsWith('"') && v.EndsWith('"'))
            return v[1..^1].Replace("\\\"", "\"");
        return v;
    }

    private sealed record CachedPreview(SyncPreviewResult Preview, DateTimeOffset ExpiresAtUtc);
    private sealed record FrontmatterMeta(string? Title, string? Slug, bool? IsPublic, int? Version, List<string> Tags, DateTimeOffset? UpdatedAt);
    private sealed record ParsedSnapshot(
        List<WikiPage> Pages,
        Dictionary<string, IReadOnlyList<WikiRevision>> RevisionsBySlug,
        List<(WikiAttachment Attachment, byte[] Bytes)> Attachments,
        string SnapshotId,
        string ExportedFrom,
        List<string> Warnings);
}
