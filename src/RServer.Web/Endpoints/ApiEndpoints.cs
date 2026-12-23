using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;
using RServer.Wiki.Storage;

namespace RServer.Web.Endpoints;

public static class ApiEndpoints
{
    public sealed record SessionRequest(string IdToken);
    public sealed record PreviewRequest(string Markdown);

    public static void MapWikiApiEndpoints(this WebApplication app)
    {
        // Health check
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok", service = "rserver-wiki", version = AppVersionInfo.Current }));

        // Firebase Session exchange (14-day max Firebase Session Cookie + silent client renewal so users never re-enter passwords)
        app.MapPost("/auth/session", async (
            [FromBody] SessionRequest req,
            IFirebaseTokenVerifier verifier,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.IdToken))
                return Results.BadRequest(new { error = "Missing Firebase ID token." });

            var verified = await verifier.VerifyIdTokenAsync(req.IdToken, ct);
            if (verified is null)
                return Results.Unauthorized();

            if (!verified.IsAllowedUser)
                return Results.Json(new { error = "This account is not authorized for this wiki. Ask an admin to add your account." }, statusCode: StatusCodes.Status403Forbidden);

            var sessionDuration = TimeSpan.FromDays(14); // Maximum Firebase session cookie lifetime; auto-renewed silently by auth-keepalive.js
            var sessionCookie = await verifier.CreateSessionCookieAsync(req.IdToken, sessionDuration, ct);
            ctx.Response.Cookies.Append(FirebaseAuthenticationHandler.SessionCookieName, sessionCookie, new CookieOptions
            {
                HttpOnly = true,
                Secure = ctx.Request.IsHttps || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("K_SERVICE")),
                SameSite = SameSiteMode.Lax,
                Path = "/wiki",
                MaxAge = sessionDuration,
                Expires = DateTimeOffset.UtcNow.Add(sessionDuration)
            });

            return Results.Ok(new
            {
                username = verified.Username,
                email = verified.Email,
                name = verified.DisplayName,
                role = verified.Role,
                isAdmin = verified.IsAdmin,
                isEditor = verified.IsEditor
            });
        });

        app.MapGet("/auth/status", (HttpContext ctx) =>
        {
            if (ctx.User?.Identity?.IsAuthenticated != true)
                return Results.Ok(new { authenticated = false });

            return Results.Ok(new
            {
                authenticated = true,
                username = ctx.User.GetUsername(),
                email = ctx.User.GetEmail(),
                role = ctx.User.GetWikiRole(),
                isAdmin = ctx.User.IsWikiAdmin(),
                isEditor = ctx.User.IsWikiEditor()
            });
        });

        app.MapPost("/auth/logout", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Delete(FirebaseAuthenticationHandler.SessionCookieName, new CookieOptions { Path = "/wiki" });
            return Results.Ok(new { signedOut = true });
        });

        // Search autocomplete API (strictly respects isPublic)
        app.MapGet("/api/search", async (
            [FromQuery] string? q,
            [FromQuery] int? limit,
            ISearchIndexService searchIndex,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            var canViewPrivate = ctx.User.CanViewPrivatePages();
            var hits = await searchIndex.SearchAsync(q ?? string.Empty, includePrivate: canViewPrivate, limit: limit ?? 10, ct);
            return Results.Ok(hits.Select(h => new
            {
                slug = h.Slug,
                title = h.Title,
                isPublic = h.IsPublic,
                tags = h.Tags,
                snippetHtml = h.HighlightedSnippetHtml,
                url = $"/wiki/p/{h.Slug}"
            }));
        });

        // Markdown live preview (Owner only + Antiforgery)
        app.MapPost("/api/preview", async (
            [FromBody] PreviewRequest req,
            IMarkdownService markdown,
            ISearchIndexService searchIndex,
            IAntiforgery antiforgery,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(ctx);
            var pages = await searchIndex.ListCachedPagesAsync(includePrivate: true, ct);
            var slugs = new HashSet<string>(pages.Select(p => p.Slug), StringComparer.OrdinalIgnoreCase);
            var html = markdown.RenderToSafeHtml(req.Markdown ?? string.Empty, slugs);
            return Results.Ok(new { html });
        }).RequireAuthorization("WikiEditor");

        // File & Image upload (defaults to Personal Google Drive My Drive/bin when X-Drive-Access-Token is supplied,
        // and caches bytes <= 8 MiB in Firestore chunks so public/private viewing & offline ZIP export work seamlessly)
        app.MapPost("/api/files/upload", async (
            HttpContext ctx,
            IWikiRepository repo,
            GoogleDriveUploadHelper driveHelper,
            IOptions<WikiOptions> opts,
            IAntiforgery antiforgery,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(ctx);
            var logger = loggerFactory.CreateLogger("FileUpload");
            var options = opts.Value;

            if (!ctx.Request.HasFormContentType)
                return Results.BadRequest(new { error = "Expected multipart/form-data." });

            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.BadRequest(new { error = "No file provided." });

            if (file.Length > options.MaxUploadBytes)
                return Results.BadRequest(new { error = $"File exceeds the {options.MaxUploadBytes / (1024 * 1024)} MiB upload limit." });

            var rawSlug = form["pageSlug"].ToString();
            var pageSlug = string.IsNullOrWhiteSpace(rawSlug) ? "home" : SlugNormalizer.Normalize(rawSlug);
            var safeFileName = SlugNormalizer.SanitizeFileName(file.FileName);
            var contentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType;
            var isImage = SlugNormalizer.IsSafeRasterImage(contentType, safeFileName);

            byte[] fileBytes;
            using (var ms = new MemoryStream((int)file.Length))
            {
                await file.CopyToAsync(ms, ct);
                fileBytes = ms.ToArray();
            }

            var sha256 = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
            var attachmentId = Guid.NewGuid().ToString("N")[..16];
            var storedName = $"{DateTimeOffset.UtcNow:yyyyMMdd}-{pageSlug}-{attachmentId[..6]}-{safeFileName}";

            var driveToken = ctx.Request.Headers["X-Drive-Access-Token"].ToString().Trim();
            var storageProvider = "FirestoreChunk";
            var externalId = string.Empty;
            var driveLink = string.Empty;
            var storageFolder = $"My Drive/{options.DriveDefaultFolder}";
            string? driveWarning = null;

            if (!string.IsNullOrWhiteSpace(driveToken))
            {
                try
                {
                    var driveResult = await driveHelper.UploadToFolderAsync(
                        driveToken,
                        options.DriveDefaultFolder,
                        storedName,
                        contentType,
                        fileBytes,
                        ct);
                    storageProvider = "GoogleDrive";
                    externalId = driveResult.FileId;
                    driveLink = driveResult.WebViewLink;
                    storageFolder = driveResult.FolderPath;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Google Drive upload failed; falling back to wiki chunk cache.");
                    driveWarning = "Uploaded to wiki storage cache (Google Drive authorization expired or unavailable — reconnect Drive to mirror to My Drive/bin).";
                }
            }

            byte[]? bytesToCache = fileBytes.Length <= options.MaxInlineCacheBytes ? fileBytes : null;
            if (bytesToCache is null && string.IsNullOrWhiteSpace(externalId))
            {
                return Results.BadRequest(new
                {
                    error = $"Files larger than {options.MaxInlineCacheBytes / (1024 * 1024)} MiB require Google Drive (My Drive/{options.DriveDefaultFolder}) to be connected first."
                });
            }

            var attachment = new WikiAttachment
            {
                Id = attachmentId,
                PageSlug = pageSlug,
                FileName = safeFileName,
                StoredName = storedName,
                ContentType = contentType,
                SizeBytes = fileBytes.Length,
                IsImage = isImage,
                StorageProvider = storageProvider,
                ExternalId = externalId,
                StorageFolder = storageFolder,
                DriveWebViewLink = driveLink,
                Sha256 = sha256,
                OwnerId = ctx.User.GetUid(),
                UploadedAt = DateTimeOffset.UtcNow,
                UploadedBy = ctx.User.GetEmail()
            };

            await repo.SaveAttachmentAsync(attachment, bytesToCache, ct);

            var url = $"/wiki/files/{attachment.Id}";
            var markdown = isImage
                ? $"![{safeFileName}]({url})"
                : $"[{safeFileName}]({url})";

            return Results.Ok(new
            {
                id = attachment.Id,
                url,
                markdown,
                fileName = attachment.FileName,
                sizeBytes = attachment.SizeBytes,
                isImage = attachment.IsImage,
                storageProvider = attachment.StorageProvider,
                storageFolder = attachment.StorageFolder,
                driveWebViewLink = attachment.DriveWebViewLink,
                warning = driveWarning
            });
        }).RequireAuthorization("WikiEditor");

        // Serve attachment (enforces owning page's isPublic visibility!)
        app.MapGet("/files/{id}", async (
            string id,
            IWikiRepository repo,
            GoogleDriveUploadHelper driveHelper,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            var att = await repo.GetAttachmentAsync(id, ct);
            if (att is null) return Results.NotFound();

            var canViewPrivate = ctx.User.CanViewPrivatePages();
            var page = await repo.GetPageAsync(att.PageSlug, ct);
            if (page is not null && !page.IsPublic && !canViewPrivate)
                return Results.NotFound();

            if (!string.IsNullOrWhiteSpace(att.Sha256) &&
                string.Equals(ctx.Request.Headers.IfNoneMatch.ToString().Trim('"'), att.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return Results.StatusCode(StatusCodes.Status304NotModified);
            }

            var bytes = await repo.GetAttachmentBytesAsync(att.Id, ct);
            if (bytes is null && !string.IsNullOrWhiteSpace(att.ExternalId))
            {
                var driveToken = ctx.Request.Headers["X-Drive-Access-Token"].ToString().Trim();
                if (!string.IsNullOrWhiteSpace(driveToken))
                    bytes = await driveHelper.DownloadAsync(driveToken, att.ExternalId, ct);
            }

            if (bytes is null)
                return Results.NotFound();

            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; sandbox";
            if (!string.IsNullOrWhiteSpace(att.Sha256))
                ctx.Response.Headers.ETag = $"\"{att.Sha256}\"";

            var isPublic = page?.IsPublic ?? true;
            ctx.Response.Headers.CacheControl = isPublic ? "public, max-age=3600" : "private, no-store";

            if (att.IsImage)
            {
                ctx.Response.Headers.ContentDisposition = $"inline; filename=\"{att.FileName}\"";
                return Results.File(bytes, att.ContentType);
            }

            return Results.File(bytes, att.ContentType, fileDownloadName: att.FileName);
        });

        // Delete attachment (Owner only + Antiforgery)
        app.MapDelete("/files/{id}", async (
            string id,
            IWikiRepository repo,
            GoogleDriveUploadHelper driveHelper,
            IAntiforgery antiforgery,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(ctx);
            var att = await repo.GetAttachmentAsync(id, ct);
            if (att is null) return Results.NotFound();

            var driveToken = ctx.Request.Headers["X-Drive-Access-Token"].ToString().Trim();
            if (!string.IsNullOrWhiteSpace(att.ExternalId) && !string.IsNullOrWhiteSpace(driveToken))
            {
                try { await driveHelper.DeleteAsync(driveToken, att.ExternalId, ct); } catch { /* ignore */ }
            }

            await repo.DeleteAttachmentAsync(id, ct);
            return Results.Ok(new { deleted = true, id });
        }).RequireAuthorization("WikiEditor");

        // Owner-only "Download Website as ZIP" offline static site export
        app.MapPost("/admin/export-zip", async (
            HttpContext ctx,
            IStaticSiteExporter exporter,
            IWebHostEnvironment env,
            IAntiforgery antiforgery,
            CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(ctx);

            var includePrivate = true;
            var includeBinaries = true;
            string? driveToken = ctx.Request.Headers["X-Drive-Access-Token"].ToString().Trim();

            if (ctx.Request.HasFormContentType)
            {
                var form = await ctx.Request.ReadFormAsync(ct);
                if (form.TryGetValue("includePrivate", out var privVal))
                    includePrivate = string.Equals(privVal.ToString(), "true", StringComparison.OrdinalIgnoreCase) || privVal.ToString() == "on";
                if (form.TryGetValue("includeBinaries", out var binVal))
                    includeBinaries = string.Equals(binVal.ToString(), "true", StringComparison.OrdinalIgnoreCase) || binVal.ToString() == "on";
                if (string.IsNullOrWhiteSpace(driveToken) && form.TryGetValue("driveAccessToken", out var dt))
                    driveToken = dt.ToString().Trim();
            }

            var cssPath = Path.Combine(env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot"), "css", "wiki.css");
            var cssContent = File.Exists(cssPath) ? await File.ReadAllTextAsync(cssPath, ct) : string.Empty;

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
            var fileName = $"rserver-wiki-export-{stamp}Z.zip";

            ctx.Response.ContentType = "application/zip";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
            ctx.Response.Headers.CacheControl = "no-store";

            // Build into a MemoryStream/pipe cleanly so ZipArchive writes standard central directory without sync-IO restrictions
            using var ms = new MemoryStream();
            await exporter.ExportToStreamAsync(
                ms,
                new StaticExportOptions(includePrivate, includeBinaries),
                cssContent,
                driveToken,
                ct);
            ms.Position = 0;
            await ms.CopyToAsync(ctx.Response.Body, ct);
        }).RequireAuthorization("WikiEditor");

        // Offline-mode compact changes ZIP export for syncing back to live wiki
        app.MapPost("/admin/sync/export-changes", async (
            HttpContext ctx,
            IWikiSyncService syncService,
            IAntiforgery antiforgery,
            CancellationToken ct) =>
        {
            await antiforgery.ValidateRequestAsync(ctx);

            var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
            var fileName = $"rserver-wiki-sync-{stamp}Z.zip";

            ctx.Response.ContentType = "application/zip";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
            ctx.Response.Headers.CacheControl = "no-store";

            using var ms = new MemoryStream();
            await syncService.ExportOfflineChangesZipAsync(ms, ct);
            ms.Position = 0;
            await ms.CopyToAsync(ctx.Response.Body, ct);
        }).RequireAuthorization("WikiAdmin");
    }
}
