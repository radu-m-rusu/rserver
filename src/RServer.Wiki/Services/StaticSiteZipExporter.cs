using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Storage;

namespace RServer.Wiki.Services;

public sealed class StaticSiteZipExporter : IStaticSiteExporter
{
    private static readonly HashSet<string> PreCompressedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".pdf", ".zip", ".gz", ".7z", ".mp4", ".mp3", ".woff2"
    };

    private readonly IWikiRepository _repository;
    private readonly IMarkdownService _markdown;
    private readonly GoogleDriveUploadHelper _driveHelper;
    private readonly SemaphoreSlim _exportLock = new(1, 1);

    public StaticSiteZipExporter(
        IWikiRepository repository,
        IMarkdownService markdown,
        GoogleDriveUploadHelper driveHelper)
    {
        _repository = repository;
        _markdown = markdown;
        _driveHelper = driveHelper;
    }

    public async Task ExportToStreamAsync(
        Stream outputStream,
        StaticExportOptions options,
        string cssContent,
        string? driveAccessToken = null,
        CancellationToken ct = default)
    {
        await _exportLock.WaitAsync(ct);
        try
        {
            var pages = (await _repository.ListPagesAsync(options.IncludePrivatePages, ct))
                .OrderByDescending(p => string.Equals(p.Slug, "home", StringComparison.OrdinalIgnoreCase))
                .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var includedSlugs = new HashSet<string>(pages.Select(p => p.Slug), StringComparer.OrdinalIgnoreCase);
            var allAttachments = await _repository.ListAllAttachmentsAsync(ct);

            // Render each page once to detect embedded attachment references too
            var renderedBySlug = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var referencedAttachmentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var page in pages)
            {
                var html = _markdown.RenderToSafeHtml(page.Content, includedSlugs);
                renderedBySlug[page.Slug] = html;
                foreach (var id in OfflineHtmlRewriter.ExtractReferencedAttachmentIds(html))
                    referencedAttachmentIds.Add(id);
            }

            // Include attachments belonging to included pages (or explicitly referenced by an included page)
            var attachmentsToBundle = allAttachments
                .Where(a =>
                    (includedSlugs.Contains(a.PageSlug) || referencedAttachmentIds.Contains(a.Id)) &&
                    (a.IsImage || options.IncludeBinaryAttachments))
                .GroupBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();

            // Build collision-safe, zip-slip-free relative filenames inside files/
            var attachmentFileMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var att in attachmentsToBundle)
            {
                var safeName = SlugNormalizer.SanitizeFileName(att.FileName).Replace("/", "_").Replace("\\", "_").Replace("..", "_");
                attachmentFileMap[att.Id] = $"{att.Id}-{safeName}";
            }

            var attachmentsByPage = attachmentsToBundle
                .GroupBy(a => a.PageSlug, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            using var archive = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: true);

            // 1. Bundle static CSS + offline search script + search index JS (zero fetch() for file://!)
            await WriteTextEntryAsync(archive, "assets/wiki.css", cssContent, ct);
            await WriteTextEntryAsync(archive, "assets/offline-search.js", OfflineSearchScript, ct);

            var searchIndexItems = pages.Select(p => new
            {
                slug = p.Slug,
                title = p.Title,
                isPublic = p.IsPublic,
                tags = p.Tags,
                excerpt = p.Excerpt,
                body = _markdown.ExtractPlainText(p.Content)
            }).ToList();

            var searchIndexJs = "window.WIKI_SEARCH_INDEX = " +
                JsonSerializer.Serialize(searchIndexItems, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }) + ";\n";
            await WriteTextEntryAsync(archive, "assets/search-index.js", searchIndexJs, ct);

            // 2. Write each page's static HTML and raw Markdown backup
            foreach (var page in pages)
            {
                var offlineBody = OfflineHtmlRewriter.RewriteForOffline(
                    renderedBySlug[page.Slug],
                    isRootIndex: false,
                    attachmentFileMap,
                    includedSlugs);

                attachmentsByPage.TryGetValue(page.Slug, out var pageAtts);
                var pageHtml = BuildOfflineHtmlDocument(
                    page.Title,
                    page,
                    offlineBody,
                    pages,
                    pageAtts ?? [],
                    attachmentFileMap,
                    isRootIndex: false);

                await WriteTextEntryAsync(archive, $"pages/{page.Slug}.html", pageHtml, ct);
                await WriteTextEntryAsync(archive, $"markdown/{page.Slug}.md", BuildMarkdownWithFrontmatter(page), ct);

                if (options.IncludeRevisions)
                {
                    var revs = await _repository.ListRevisionsAsync(page.Slug, includePrivateRevisions: options.IncludePrivatePages, ct);
                    if (revs.Count > 0)
                    {
                        var revsJson = JsonSerializer.Serialize(revs, new JsonSerializerOptions
                        {
                            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                            WriteIndented = true
                        });
                        await WriteTextEntryAsync(archive, $"revisions/{page.Slug}.json", revsJson, ct);
                    }
                }
            }

            // 3. Write root index.html (renders "home" if present, else a full directory index)
            var homePage = pages.FirstOrDefault(p => string.Equals(p.Slug, "home", StringComparison.OrdinalIgnoreCase));
            string indexBody;
            List<WikiAttachment> homeAtts = [];
            if (homePage is not null)
            {
                indexBody = OfflineHtmlRewriter.RewriteForOffline(
                    renderedBySlug[homePage.Slug],
                    isRootIndex: true,
                    attachmentFileMap,
                    includedSlugs);
                attachmentsByPage.TryGetValue(homePage.Slug, out var foundAtts);
                if (foundAtts is not null) homeAtts = foundAtts;
            }
            else
            {
                indexBody = BuildFallbackDirectoryHtml(pages, isRootIndex: true);
            }

            var indexHtml = BuildOfflineHtmlDocument(
                homePage?.Title ?? "rserver Wiki",
                homePage,
                indexBody,
                pages,
                homeAtts,
                attachmentFileMap,
                isRootIndex: true);
            await WriteTextEntryAsync(archive, "index.html", indexHtml, ct);

            // 4. Bundle all images & binary attachments (deduplicated)
            var bundledManifestFiles = new List<object>();
            var warnings = new List<string>();
            foreach (var att in attachmentsToBundle)
            {
                byte[]? bytes = await _repository.GetAttachmentBytesAsync(att.Id, ct);
                if (bytes is null && !string.IsNullOrWhiteSpace(att.ExternalId) && !string.IsNullOrWhiteSpace(driveAccessToken))
                {
                    bytes = await _driveHelper.DownloadAsync(driveAccessToken, att.ExternalId, ct);
                }

                if (bytes is null)
                {
                    warnings.Add($"Attachment {att.Id} ({att.FileName}) content was unavailable at export time.");
                    continue;
                }

                var relName = attachmentFileMap[att.Id];
                var ext = Path.GetExtension(relName);
                var level = PreCompressedExtensions.Contains(ext)
                    ? CompressionLevel.NoCompression
                    : CompressionLevel.Optimal;

                var entry = archive.CreateEntry($"files/{relName}", level);
                await using (var entryStream = entry.Open())
                {
                    await entryStream.WriteAsync(bytes, ct);
                }

                bundledManifestFiles.Add(new
                {
                    id = att.Id,
                    pageSlug = att.PageSlug,
                    fileName = att.FileName,
                    storedName = att.StoredName,
                    contentType = att.ContentType,
                    sizeBytes = bytes.Length,
                    isImage = att.IsImage,
                    sha256 = att.Sha256,
                    zipPath = $"files/{relName}",
                    storageProvider = att.StorageProvider,
                    externalId = att.ExternalId,
                    storageFolder = att.StorageFolder,
                    uploadedAt = att.UploadedAt,
                    uploadedBy = att.UploadedBy
                });
            }

            // 5. Write sync-bundle.json when exporting from a local offline SQLite copy
            if (_repository is ISyncableWikiRepository syncableRepo)
            {
                var syncBundle = await syncableRepo.BuildOfflineSyncBundleAsync(ct);
                var syncBundleJson = JsonSerializer.Serialize(syncBundle, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    WriteIndented = true
                });
                await WriteTextEntryAsync(archive, "sync-bundle.json", syncBundleJson, ct);
            }

            // 6. Write manifest.json (Schema v2, backward-compatible with v1 readers)
            var snapshotId = Guid.NewGuid().ToString("N");
            var exportedFrom = _repository is ISyncableWikiRepository
                ? "offline-local"
                : "https://rserver.cloud.run/wiki";

            var manifest = new
            {
                schemaVersion = 2,
                snapshotId,
                exportedFrom,
                exportedAtUtc = DateTimeOffset.UtcNow,
                includePrivatePages = options.IncludePrivatePages,
                includeBinaryAttachments = options.IncludeBinaryAttachments,
                includeRevisions = options.IncludeRevisions,
                pageCount = pages.Count,
                fileCount = bundledManifestFiles.Count,
                pages = pages.Select(p => new
                {
                    slug = p.Slug,
                    title = p.Title,
                    isPublic = p.IsPublic,
                    tags = p.Tags,
                    version = p.CurrentVersion,
                    contentHash = p.ContentHash,
                    createdAt = p.CreatedAt,
                    createdBy = p.CreatedBy,
                    updatedAt = p.UpdatedAt,
                    updatedBy = p.UpdatedBy,
                    htmlPath = $"pages/{p.Slug}.html",
                    markdownPath = $"markdown/{p.Slug}.md",
                    revisionsPath = options.IncludeRevisions ? $"revisions/{p.Slug}.json" : null
                }),
                files = bundledManifestFiles,
                warnings
            };

            var manifestJson = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
            await WriteTextEntryAsync(archive, "manifest.json", manifestJson, ct);
        }
        finally
        {
            _exportLock.Release();
        }
    }

    private static async Task WriteTextEntryAsync(ZipArchive archive, string entryPath, string content, CancellationToken ct)
    {
        var entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        var bytes = Encoding.UTF8.GetBytes(content);
        await stream.WriteAsync(bytes, ct);
    }

    private static string BuildMarkdownWithFrontmatter(WikiPage page)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.AppendLine($"title: \"{page.Title.Replace("\"", "\\\"")}\"");
        sb.AppendLine($"slug: {page.Slug}");
        sb.AppendLine($"public: {page.IsPublic.ToString().ToLowerInvariant()}");
        sb.AppendLine($"version: {page.CurrentVersion}");
        sb.AppendLine($"tags: [{string.Join(", ", page.Tags)}]");
        sb.AppendLine($"updatedAt: {page.UpdatedAt:O}");
        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append(page.Content);
        return sb.ToString();
    }

    private static string BuildFallbackDirectoryHtml(List<WikiPage> pages, bool isRootIndex)
    {
        var pagePrefix = isRootIndex ? "pages/" : string.Empty;
        var sb = new StringBuilder();
        sb.AppendLine("<h1>rserver Wiki (Offline Copy)</h1>");
        sb.AppendLine("<p>Select any page below or use the search box above.</p>");
        sb.AppendLine("<ul>");
        foreach (var p in pages)
        {
            var badge = p.IsPublic ? "" : " <span class=\"badge badge-private\">Private</span>";
            sb.AppendLine($"<li><a href=\"{pagePrefix}{p.Slug}.html\">{WebUtility.HtmlEncode(p.Title)}</a>{badge}</li>");
        }
        sb.AppendLine("</ul>");
        return sb.ToString();
    }

    private static string BuildOfflineHtmlDocument(
        string pageTitle,
        WikiPage? currentPage,
        string bodyHtml,
        List<WikiPage> allPages,
        List<WikiAttachment> pageAttachments,
        Dictionary<string, string> attachmentFileMap,
        bool isRootIndex)
    {
        var prefix = isRootIndex ? string.Empty : "../";
        var pagePrefix = isRootIndex ? "pages/" : string.Empty;

        var sidebarItems = new StringBuilder();
        foreach (var p in allPages)
        {
            var active = currentPage is not null && string.Equals(p.Slug, currentPage.Slug, StringComparison.OrdinalIgnoreCase)
                ? " class=\"active\""
                : string.Empty;
            var lockIcon = p.IsPublic ? string.Empty : " <span class=\"badge badge-private\">Private</span>";
            sidebarItems.AppendLine($"<li><a href=\"{pagePrefix}{p.Slug}.html\"{active}>{WebUtility.HtmlEncode(p.Title)}</a>{lockIcon}</li>");
        }

        var attachmentsHtml = new StringBuilder();
        if (pageAttachments.Count > 0)
        {
            attachmentsHtml.AppendLine("<section class=\"attachments-panel\"><h3>Attachments</h3><ul class=\"attachment-list\">");
            foreach (var att in pageAttachments)
            {
                if (!attachmentFileMap.TryGetValue(att.Id, out var relName)) continue;
                var href = $"{prefix}files/{relName}";
                var downloadAttr = att.IsImage ? string.Empty : " download";
                attachmentsHtml.AppendLine($"<li><a href=\"{href}\"{downloadAttr}>{WebUtility.HtmlEncode(att.FileName)}</a> <span class=\"muted\">({FormatBytes(att.SizeBytes)})</span></li>");
            }
            attachmentsHtml.AppendLine("</ul></section>");
        }

        var visibilityBadge = currentPage is null
            ? string.Empty
            : (currentPage.IsPublic
                ? "<span class=\"badge badge-public\">Public</span>"
                : "<span class=\"badge badge-private\">Private</span>");

        var tagsHtml = currentPage is { Tags.Count: > 0 }
            ? "<div class=\"tag-row\">" + string.Join(" ", currentPage.Tags.Select(t => $"<span class=\"tag\">#{WebUtility.HtmlEncode(t)}</span>")) + "</div>"
            : string.Empty;

        return $$"""
<!DOCTYPE html>
<html lang="en" data-offline-root="{{prefix}}">
<head>
  <meta charset="utf-8" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>{{WebUtility.HtmlEncode(pageTitle)}} — rserver Wiki (Offline)</title>
  <link rel="stylesheet" href="{{prefix}}assets/wiki.css" />
</head>
<body>
  <header class="topbar">
    <div class="topbar-left">
      <a class="brand" href="{{prefix}}index.html">rserver <span>/ wiki</span></a>
      <span class="badge">Offline Copy</span>
    </div>
    <div class="topbar-search">
      <input id="offline-search-input" type="search" placeholder="Search offline wiki... (/)" autocomplete="off" />
      <div id="offline-search-results" class="search-dropdown" hidden></div>
    </div>
    <div class="topbar-right">
      <button id="theme-toggle" type="button" class="btn btn-ghost">Theme</button>
    </div>
  </header>
  <div class="layout">
    <aside class="sidebar">
      <div class="sidebar-heading">Pages ({{allPages.Count}})</div>
      <ul class="page-list">
        {{sidebarItems}}
      </ul>
    </aside>
    <main class="content">
      <article class="wiki-article">
        <div class="page-header">
          <div>
            <h1>{{WebUtility.HtmlEncode(pageTitle)}}</h1>
            <div class="meta-row">
              {{visibilityBadge}}
              {{(currentPage is not null ? $"<span class=\"muted\">v{currentPage.CurrentVersion} · Updated {currentPage.UpdatedAt:yyyy-MM-dd HH:mm} UTC</span>" : string.Empty)}}
            </div>
            {{tagsHtml}}
          </div>
        </div>
        <div class="markdown-body">
          {{bodyHtml}}
        </div>
        {{attachmentsHtml}}
      </article>
    </main>
  </div>
  <script src="{{prefix}}assets/search-index.js"></script>
  <script src="{{prefix}}assets/offline-search.js"></script>
</body>
</html>
""";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }

    private const string OfflineSearchScript = """
(function () {
  const input = document.getElementById('offline-search-input');
  const results = document.getElementById('offline-search-results');
  const themeBtn = document.getElementById('theme-toggle');
  const rootPrefix = document.documentElement.getAttribute('data-offline-root') || '';
  const pagePrefix = rootPrefix === '' ? 'pages/' : '';

  if (themeBtn) {
    themeBtn.addEventListener('click', function () {
      const next = document.documentElement.getAttribute('data-theme') === 'dark' ? 'light' : 'dark';
      document.documentElement.setAttribute('data-theme', next);
    });
  }

  document.addEventListener('keydown', function (e) {
    if (e.key === '/' && document.activeElement !== input && !/INPUT|TEXTAREA/.test(document.activeElement.tagName)) {
      e.preventDefault();
      input && input.focus();
    }
  });

  if (!input || !results || !Array.isArray(window.WIKI_SEARCH_INDEX)) return;

  function escapeHtml(s) {
    return String(s || '').replace(/[&<>"']/g, function (c) {
      return ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[c];
    });
  }

  input.addEventListener('input', function () {
    const q = input.value.trim().toLowerCase();
    if (!q) { results.hidden = true; results.innerHTML = ''; return; }
    const terms = q.split(/\s+/).filter(Boolean);
    const hits = window.WIKI_SEARCH_INDEX.map(function (item) {
      const t = (item.title || '').toLowerCase();
      const b = (item.body || '').toLowerCase();
      const tags = (item.tags || []).join(' ').toLowerCase();
      let score = 0;
      for (const term of terms) {
        if (t.includes(term)) score += 40;
        if (tags.includes(term)) score += 25;
        if (b.includes(term)) score += 10;
      }
      return { item, score };
    }).filter(function (x) { return x.score > 0; })
      .sort(function (a, b) { return b.score - a.score; })
      .slice(0, 10);

    if (hits.length === 0) {
      results.innerHTML = '<div class="search-empty">No matching pages</div>';
      results.hidden = false;
      return;
    }

    results.innerHTML = hits.map(function (h) {
      const href = pagePrefix + h.item.slug + '.html';
      const badge = h.item.isPublic ? '' : ' <span class="badge badge-private">Private</span>';
      return '<a class="search-item" href="' + href + '"><strong>' + escapeHtml(h.item.title) + '</strong>' + badge +
        '<div class="search-snippet">' + escapeHtml(h.item.excerpt || '') + '</div></a>';
    }).join('');
    results.hidden = false;
  });

  document.addEventListener('click', function (e) {
    if (!results.contains(e.target) && e.target !== input) results.hidden = true;
  });
})();
""";
}
