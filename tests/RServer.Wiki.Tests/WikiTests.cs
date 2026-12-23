using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Repositories;
using RServer.Wiki.Services;
using RServer.Wiki.Storage;
using Xunit;

namespace RServer.Wiki.Tests;

public sealed class MarkdownAndDiffTests
{
    private readonly MarkdigMarkdownService _markdown = new();
    private readonly DiffPlexDiffService _diff = new();

    [Fact]
    public void RenderToSafeHtml_StripsXssAndExpandsWikiLinks()
    {
        var md = "# Hello\n\nSee [[Linux Setup|Linux]] and <script>alert(1)</script><img src=x onerror=alert(2)> [bad](javascript:alert(3))";
        var html = _markdown.RenderToSafeHtml(md, new HashSet<string> { "linux-setup" });

        Assert.Contains("href=\"/wiki/p/linux-setup\"", html);
        Assert.Contains(">Linux</a>", html);
        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("onerror", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ComputeDiff_ProducesSplitAndUnifiedRowsWithMetadataFlags()
    {
        var v1 = new WikiRevision { Version = 1, Title = "Old Title", Content = "line 1\nline 2\nline 3", IsPublic = false, Tags = ["a"] };
        var v2 = new WikiRevision { Version = 2, Title = "New Title", Content = "line 1\nline 2 edited\nline 3\nline 4", IsPublic = true, Tags = ["a", "b"] };

        var result = _diff.ComputeDiff("test", v1, v2, "split");

        Assert.True(result.TitleChanged);
        Assert.True(result.VisibilityChanged);
        Assert.True(result.TagsChanged);
        Assert.True(result.AddedLines >= 1);
        Assert.True(result.RemovedLines >= 1);
        Assert.NotEmpty(result.SideBySideRows);
        Assert.NotEmpty(result.UnifiedRows);
    }
}

public sealed class RepositorySearchAndExportTests
{
    private readonly MarkdigMarkdownService _markdown = new();
    private readonly InMemoryWikiRepository _repo;
    private readonly InMemorySearchIndexService _search;
    private readonly StaticSiteZipExporter _exporter;

    public RepositorySearchAndExportTests()
    {
        _repo = new InMemoryWikiRepository(_markdown);
        _search = new InMemorySearchIndexService(_repo, _markdown);
        _exporter = new StaticSiteZipExporter(_repo, _markdown, new GoogleDriveUploadHelper(new HttpClient()));
    }

    [Fact]
    public async Task SaveAndRestore_CreatesImmutableAppendOnlyRevisionsAndDetectsConflict()
    {
        var r1 = await _repo.SavePageAsync(new SavePageRequest("notes", "Notes", "v1 body", false, ["work"], "init", 0, "uid1", "radumrusu@gmail.com"));
        Assert.True(r1.CreatedNewRevision);
        Assert.Equal(1, r1.Page.CurrentVersion);

        // Stale expectedVersion triggers conflict
        var conflict = await _repo.SavePageAsync(new SavePageRequest("notes", "Notes", "stale", true, ["work"], "stale", 0, "uid1", "radumrusu@gmail.com"));
        Assert.True(conflict.IsConflict);
        Assert.Equal(1, conflict.ActualVersion);

        var r2 = await _repo.SavePageAsync(new SavePageRequest("notes", "Notes", "v2 public body", true, ["work"], "made public", 1, "uid1", "radumrusu@gmail.com"));
        Assert.Equal(2, r2.Page.CurrentVersion);

        // Anonymous revision list hides v1 (private era)
        var publicRevs = await _repo.ListRevisionsAsync("notes", includePrivateRevisions: false);
        Assert.Single(publicRevs);
        Assert.Equal(2, publicRevs[0].Version);

        // Owner sees both revisions
        var allRevs = await _repo.ListRevisionsAsync("notes", includePrivateRevisions: true);
        Assert.Equal(2, allRevs.Count);

        // Restore v1 creates v3 without deleting v1 or v2
        var restored = await _repo.RestoreRevisionAsync("notes", 1, "uid1", "radumrusu@gmail.com");
        Assert.NotNull(restored);
        Assert.Equal(3, restored!.CurrentVersion);
        Assert.Equal("v1 body", restored.Content);
        Assert.False(restored.IsPublic);

        var rev3 = await _repo.GetRevisionAsync("notes", 3);
        Assert.Equal(1, rev3?.RestoredFromVersion);
    }

    [Fact]
    public async Task SearchIndex_NeverLeaksPrivatePagesToAnonymousUsers()
    {
        var pub = (await _repo.SavePageAsync(new SavePageRequest("public-guide", "Public Guide", "Kubernetes cluster setup", true, ["k8s"], "", 0, "u1", "radumrusu@gmail.com"))).Page;
        var priv = (await _repo.SavePageAsync(new SavePageRequest("secret-plan", "Secret Plan", "Kubernetes secret token plan", false, ["k8s"], "", 0, "u1", "radumrusu@gmail.com"))).Page;
        _search.Upsert(pub);
        _search.Upsert(priv);

        var anonHits = await _search.SearchAsync("Kubernetes", includePrivate: false);
        Assert.Single(anonHits);
        Assert.Equal("public-guide", anonHits[0].Slug);

        var ownerHits = await _search.SearchAsync("Kubernetes", includePrivate: true);
        Assert.Equal(2, ownerHits.Count);
    }

    [Fact]
    public async Task StaticSiteZipExporter_BundlesPagesImagesAndRewritesLinksForFileProtocol()
    {
        var imgBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3, 4 };
        var binBytes = Encoding.UTF8.GetBytes("binary-payload");
        var privImgBytes = new byte[] { 137, 80, 78, 71, 9, 9, 9 };

        await _repo.SaveAttachmentAsync(new WikiAttachment
        {
            Id = "img01",
            PageSlug = "home",
            FileName = "arch.png",
            ContentType = "image/png",
            SizeBytes = imgBytes.Length,
            IsImage = true,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(imgBytes)),
            OwnerId = "u1"
        }, imgBytes);

        await _repo.SaveAttachmentAsync(new WikiAttachment
        {
            Id = "bin01",
            PageSlug = "home",
            FileName = "tool.bin",
            ContentType = "application/octet-stream",
            SizeBytes = binBytes.Length,
            IsImage = false,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(binBytes)),
            OwnerId = "u1"
        }, binBytes);

        await _repo.SaveAttachmentAsync(new WikiAttachment
        {
            Id = "privimg01",
            PageSlug = "private-notes",
            FileName = "secret.png",
            ContentType = "image/png",
            SizeBytes = privImgBytes.Length,
            IsImage = true,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(privImgBytes)),
            OwnerId = "u1"
        }, privImgBytes);

        await _repo.SavePageAsync(new SavePageRequest(
            "home", "Home", "Welcome! See [[Guide]]\n\n![Arch](/wiki/files/img01)\n\n[Download](/wiki/files/bin01)",
            true, ["home"], "init", 0, "u1", "radumrusu@gmail.com"));

        await _repo.SavePageAsync(new SavePageRequest(
            "guide", "Guide", "Back to [[Home]] and image ![Arch](/wiki/files/img01)",
            true, ["docs"], "init", 0, "u1", "radumrusu@gmail.com"));

        await _repo.SavePageAsync(new SavePageRequest(
            "private-notes", "Private Notes", "Top secret ![Secret](/wiki/files/privimg01)",
            false, ["private"], "init", 0, "u1", "radumrusu@gmail.com"));

        // 1. Full export (includes private pages & binaries)
        using var fullMs = new MemoryStream();
        await _exporter.ExportToStreamAsync(fullMs, new StaticExportOptions(IncludePrivatePages: true, IncludeBinaryAttachments: true), "body{}");
        fullMs.Position = 0;

        using (var zip = new ZipArchive(fullMs, ZipArchiveMode.Read))
        {
            var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("index.html", entryNames);
            Assert.Contains("assets/wiki.css", entryNames);
            Assert.Contains("assets/search-index.js", entryNames);
            Assert.Contains("assets/offline-search.js", entryNames);
            Assert.Contains("pages/home.html", entryNames);
            Assert.Contains("pages/guide.html", entryNames);
            Assert.Contains("pages/private-notes.html", entryNames);
            Assert.Contains("markdown/home.md", entryNames);
            Assert.Contains("files/img01-arch.png", entryNames);
            Assert.Contains("files/bin01-tool.bin", entryNames);
            Assert.Contains("files/privimg01-secret.png", entryNames);
            Assert.Contains("manifest.json", entryNames);

            // Verify relative link & image rewriting for file:// in root index.html and pages/guide.html
            var indexHtml = ReadEntry(zip, "index.html");
            Assert.Contains("src=\"files/img01-arch.png\"", indexHtml);
            Assert.Contains("href=\"pages/guide.html\"", indexHtml);
            Assert.DoesNotContain("/wiki/files/", indexHtml);
            Assert.DoesNotContain("/wiki/p/", indexHtml);

            var guideHtml = ReadEntry(zip, "pages/guide.html");
            Assert.Contains("src=\"../files/img01-arch.png\"", guideHtml);
            Assert.Contains("href=\"home.html\"", guideHtml);
            Assert.Contains("href=\"../assets/wiki.css\"", guideHtml);
        }

        // 2. Public-only, images-only export excludes private page, private image, and binary file
        using var pubMs = new MemoryStream();
        await _exporter.ExportToStreamAsync(pubMs, new StaticExportOptions(IncludePrivatePages: false, IncludeBinaryAttachments: false), "body{}");
        pubMs.Position = 0;

        using (var zip = new ZipArchive(pubMs, ZipArchiveMode.Read))
        {
            var entryNames = zip.Entries.Select(e => e.FullName).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("pages/home.html", entryNames);
            Assert.Contains("files/img01-arch.png", entryNames);
            Assert.DoesNotContain("pages/private-notes.html", entryNames);
            Assert.DoesNotContain("files/privimg01-secret.png", entryNames);
            Assert.DoesNotContain("files/bin01-tool.bin", entryNames);

            var searchJs = ReadEntry(zip, "assets/search-index.js");
            Assert.DoesNotContain("Top secret", searchJs);
        }
    }

    private static string ReadEntry(ZipArchive zip, string path)
    {
        using var sr = new StreamReader(zip.GetEntry(path)!.Open());
        return sr.ReadToEnd();
    }
}

public sealed class WikiWebIntegrationTests : IClassFixture<WikiTestWebAppFactory>
{
    private readonly WikiTestWebAppFactory _factory;

    public WikiWebIntegrationTests(WikiTestWebAppFactory factory) => _factory = factory;

    [Fact]
    public async Task RootRedirectsToWiki_AndPrivateContentIsHiddenFromAnonymousUsers()
    {
        using var anonClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var rootRes = await anonClient.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, rootRes.StatusCode);
        Assert.Equal("/wiki", rootRes.Headers.Location?.ToString());

        var healthRes = await anonClient.GetAsync("/wiki/healthz");
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);

        // Seed public & private pages + attachments directly in test repository
        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IWikiRepository>();
            var search = scope.ServiceProvider.GetRequiredService<ISearchIndexService>();
            var pub = (await repo.SavePageAsync(new SavePageRequest("open-doc", "Open Doc", "Public content", true, [], "init", 0, "owner-uid", "radumrusu@gmail.com"))).Page;
            var priv = (await repo.SavePageAsync(new SavePageRequest("locked-doc", "Locked Doc", "Private content", false, [], "init", 0, "owner-uid", "radumrusu@gmail.com"))).Page;
            search.Upsert(pub);
            search.Upsert(priv);

            await repo.SaveAttachmentAsync(new WikiAttachment
            {
                Id = "priv-file-1",
                PageSlug = "locked-doc",
                FileName = "secret.bin",
                ContentType = "application/octet-stream",
                SizeBytes = 4,
                IsImage = false,
                OwnerId = "owner-uid"
            }, [1, 2, 3, 4]);

            await repo.SaveAttachmentAsync(new WikiAttachment
            {
                Id = "pub-bin-1",
                PageSlug = "open-doc",
                FileName = "archive.bin",
                ContentType = "application/octet-stream",
                SizeBytes = 4,
                IsImage = false,
                OwnerId = "owner-uid"
            }, [5, 6, 7, 8]);
        }

        // Anonymous: sees public page, gets 404 on private page & private file, no Download ZIP button on /wiki
        var pubPageRes = await anonClient.GetAsync("/wiki/p/open-doc");
        Assert.Equal(HttpStatusCode.OK, pubPageRes.StatusCode);

        var privPageRes = await anonClient.GetAsync("/wiki/p/locked-doc");
        Assert.Equal(HttpStatusCode.NotFound, privPageRes.StatusCode);

        var privFileRes = await anonClient.GetAsync("/wiki/files/priv-file-1");
        Assert.Equal(HttpStatusCode.NotFound, privFileRes.StatusCode);

        var pubBinRes = await anonClient.GetAsync("/wiki/files/pub-bin-1");
        Assert.Equal(HttpStatusCode.OK, pubBinRes.StatusCode);
        Assert.Equal("nosniff", pubBinRes.Headers.GetValues("X-Content-Type-Options").First());
        Assert.Contains("attachment", pubBinRes.Content.Headers.ContentDisposition?.DispositionType ?? "");

        var anonHome = await anonClient.GetStringAsync("/wiki");
        Assert.DoesNotContain("Download Website as ZIP", anonHome);

        var anonExport = await anonClient.PostAsync("/wiki/admin/export-zip", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonExport.StatusCode);

        // Authenticated Owner: sees private page, private file, and Download Website as ZIP button
        using var ownerClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        ownerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-owner-token");

        var ownerPrivRes = await ownerClient.GetAsync("/wiki/p/locked-doc");
        Assert.Equal(HttpStatusCode.OK, ownerPrivRes.StatusCode);

        var ownerHome = await ownerClient.GetStringAsync("/wiki");
        Assert.Contains("Download Website as ZIP", ownerHome);

        // Owner new-page form has Public checkbox checked by default!
        var newPageHtml = await ownerClient.GetStringAsync("/wiki/new");
        Assert.Matches(new Regex(@"<input[^>]*id=""public-checkbox""[^>]*checked=""checked"""), newPageHtml);

        // Admin can access /wiki/admin/users and /wiki/admin/sync; editor & viewer cannot
        var adminUsersRes = await ownerClient.GetAsync("/wiki/admin/users");
        Assert.Equal(HttpStatusCode.OK, adminUsersRes.StatusCode);
        var adminSyncRes = await ownerClient.GetAsync("/wiki/admin/sync");
        Assert.Equal(HttpStatusCode.OK, adminSyncRes.StatusCode);

        var anonSyncExport = await anonClient.PostAsync("/wiki/admin/sync/export-changes", null);
        Assert.Equal(HttpStatusCode.Unauthorized, anonSyncExport.StatusCode);

        using var viewerClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        viewerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-viewer-token");
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync("/wiki/p/locked-doc")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/wiki/new")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/wiki/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/wiki/admin/sync")).StatusCode);

        using var editorClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        editorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-editor-token");
        Assert.Equal(HttpStatusCode.OK, (await editorClient.GetAsync("/wiki/new")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editorClient.GetAsync("/wiki/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editorClient.GetAsync("/wiki/admin/sync")).StatusCode);

        // Verify login page includes Forgot password? button and top-right version badge matches project version
        var loginHtml = await anonClient.GetStringAsync("/wiki/login");
        Assert.Contains("id=\"forgot-password-btn\"", loginHtml);
        Assert.Contains("Forgot password?", loginHtml);
        Assert.Contains($"id=\"app-version\" class=\"version-pill\" title=\"rserver Wiki v{AppVersionInfo.Current}\">{AppVersionInfo.Current}</span>", loginHtml);
        Assert.Matches(new Regex(@"^\d+\.\d+\.\d+$"), AppVersionInfo.Current);

        var healthJson = await anonClient.GetStringAsync("/wiki/healthz");
        Assert.Contains($"\"version\":\"{AppVersionInfo.Current}\"", healthJson);

        // Verify username alias resolution and bootstrap admins (including radurusu@yahoo.com & radurusu@hotmail.com)
        var opts = new WikiOptions { DefaultAdminUsername = "radu", UsernameEmailDomain = "rserver.wiki" };
        Assert.Equal("radu@rserver.wiki", opts.ResolveLoginEmail("radu"));
        Assert.Equal("alice@rserver.wiki", opts.ResolveLoginEmail("Alice"));
        Assert.Equal("custom@example.com", opts.ResolveLoginEmail("custom@example.com"));
        Assert.True(opts.IsBootstrapAdminEmail("radu@rserver.wiki"));
        Assert.True(opts.IsBootstrapAdminEmail("radumrusu@gmail.com"));
        Assert.True(opts.IsBootstrapAdminEmail("radurusu@yahoo.com"));
        Assert.True(opts.IsBootstrapAdminEmail("radurusu@hotmail.com"));
        Assert.False(opts.IsBootstrapAdminEmail("stranger@example.com"));
    }
}

public sealed class AdminAuthAndOfflineSyncTests
{
    private readonly MarkdigMarkdownService _markdown = new();
    private readonly DiffPlexDiffService _diff = new();

    [Theory]
    [InlineData("radurusu@yahoo.com")]
    [InlineData("radurusu@hotmail.com")]
    public async Task FirebaseAuthService_AuthorizesBuiltInAdminEmailWithUnverifiedPasswordProvider(string adminEmail)
    {
        var repo = new InMemoryWikiRepository(_markdown);
        var opts = Microsoft.Extensions.Options.Options.Create(new WikiOptions());
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<FirebaseAuthService>.Instance;
        var authService = new FirebaseAuthService(opts, repo, logger);

        // 1. Firebase Console Email/Password account (email_verified = false) -> Authorized Admin
        var passwordClaims = new Dictionary<string, object>
        {
            ["email"] = adminEmail,
            ["email_verified"] = false,
            ["firebase"] = new Dictionary<string, object> { ["sign_in_provider"] = "password" }
        };
        var adminUser = await authService.EvaluateTokenClaimsAsync("uid-admin", passwordClaims);
        Assert.True(adminUser.IsAllowedUser);
        Assert.True(adminUser.IsAdmin);
        Assert.Equal(WikiRoles.Admin, adminUser.Role);

        // 2. Unverified Google OAuth token is still rejected
        var unverifiedGoogleClaims = new Dictionary<string, object>
        {
            ["email"] = adminEmail,
            ["email_verified"] = false,
            ["firebase"] = new Dictionary<string, object> { ["sign_in_provider"] = "google.com" }
        };
        var rejectedGoogle = await authService.EvaluateTokenClaimsAsync("uid-google-unverified", unverifiedGoogleClaims);
        Assert.False(rejectedGoogle.IsAllowedUser);

        // 3. Unknown email with password provider is still rejected
        var unknownClaims = new Dictionary<string, object>
        {
            ["email"] = "unknown@example.com",
            ["email_verified"] = true,
            ["firebase"] = new Dictionary<string, object> { ["sign_in_provider"] = "password" }
        };
        var rejectedUnknown = await authService.EvaluateTokenClaimsAsync("uid-unknown", unknownClaims);
        Assert.False(rejectedUnknown.IsAllowedUser);
    }

    [Fact]
    public async Task SqliteOfflineAndWebSync_FullRoundTripWithConflictsAttachmentsAndRevisions()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"rserver-wiki-test-{Guid.NewGuid():N}.db");
        try
        {
            var driveHelper = new GoogleDriveUploadHelper(new HttpClient());
            var wikiOpts = Microsoft.Extensions.Options.Options.Create(new WikiOptions { SqlitePath = dbPath, StorageMode = "Sqlite" });

            // --- 1. Seed Cloud Repository ---
            var cloudRepo = new InMemoryWikiRepository(_markdown);
            var cloudSearch = new InMemorySearchIndexService(cloudRepo, _markdown);
            var cloudExporter = new StaticSiteZipExporter(cloudRepo, _markdown, driveHelper);
            var cloudSync = new WikiSyncService(cloudRepo, _diff, cloudSearch, driveHelper, wikiOpts);

            var cloudImgBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 1, 2, 3 };
            await cloudRepo.SaveAttachmentAsync(new WikiAttachment
            {
                Id = "cloudimg1",
                PageSlug = "home",
                FileName = "banner.png",
                ContentType = "image/png",
                SizeBytes = cloudImgBytes.Length,
                IsImage = true,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(cloudImgBytes)),
                OwnerId = "admin-uid"
            }, cloudImgBytes);

            await cloudRepo.SavePageAsync(new SavePageRequest("home", "Home", "Welcome ![Banner](/wiki/files/cloudimg1)", true, ["main"], "init", 0, "admin-uid", "radurusu@yahoo.com"));
            await cloudRepo.SavePageAsync(new SavePageRequest("guide", "Guide", "Initial guide content", true, ["docs"], "init", 0, "admin-uid", "radurusu@yahoo.com"));
            await cloudRepo.SavePageAsync(new SavePageRequest("conflict-doc", "Conflict Doc", "Base line 1\nBase line 2", true, ["ops"], "init", 0, "admin-uid", "radurusu@yahoo.com"));
            await cloudRepo.SavePageAsync(new SavePageRequest("obsolete", "Obsolete Page", "Will be deleted offline", true, [], "init", 0, "admin-uid", "radurusu@yahoo.com"));

            // --- 2. Export v2 ZIP from Cloud ---
            using var cloudZipMs = new MemoryStream();
            await cloudExporter.ExportToStreamAsync(cloudZipMs, new StaticExportOptions(IncludePrivatePages: true, IncludeBinaryAttachments: true, IncludeRevisions: true), "body{}");
            cloudZipMs.Position = 0;

            using (var checkZip = new ZipArchive(cloudZipMs, ZipArchiveMode.Read, leaveOpen: true))
            {
                Assert.NotNull(checkZip.GetEntry("revisions/home.json"));
                using var sr = new StreamReader(checkZip.GetEntry("manifest.json")!.Open());
                var manifestText = await sr.ReadToEndAsync();
                Assert.Contains("\"schemaVersion\": 2", manifestText);
            }
            cloudZipMs.Position = 0;

            // --- 3. Import Cloud ZIP into Local SQLite Offline Repository ---
            var sqliteRepo = new SqliteWikiRepository(dbPath, _markdown);
            var offlineSearch = new InMemorySearchIndexService(sqliteRepo, _markdown);
            var offlineSync = new WikiSyncService(sqliteRepo, _diff, offlineSearch, driveHelper, wikiOpts);

            var importRes = await offlineSync.ImportZipIntoLocalAsync(cloudZipMs, cleanReplace: false);
            Assert.Equal(4, importRes.ImportedPages);
            Assert.Equal(1, importRes.ImportedAttachments);
            Assert.Equal(0, (await sqliteRepo.GetSyncStatusAsync()).TotalDirtyCount);
            Assert.Equal(cloudImgBytes, await sqliteRepo.GetAttachmentBytesAsync("cloudimg1"));

            // --- 4. Perform Offline Edits in SQLite ---
            // 4a. Clean fast-forward edit to "guide"
            var guideEdit = await sqliteRepo.SavePageAsync(new SavePageRequest("guide", "Guide", "Updated offline guide content", true, ["docs", "offline"], "offline edit", 1, "offline-admin", "radu@rserver.wiki"));
            Assert.True(guideEdit.CreatedNewRevision);
            Assert.Equal(2, guideEdit.Page.CurrentVersion);

            // 4b. New private page + new offline image
            var offlineImgBytes = new byte[] { 137, 80, 78, 71, 13, 10, 26, 10, 9, 8, 7 };
            await sqliteRepo.SaveAttachmentAsync(new WikiAttachment
            {
                Id = "offimg01",
                PageSlug = "offline-note",
                FileName = "sketch.png",
                ContentType = "image/png",
                SizeBytes = offlineImgBytes.Length,
                IsImage = true,
                Sha256 = Convert.ToHexStringLower(SHA256.HashData(offlineImgBytes)),
                OwnerId = "offline-admin"
            }, offlineImgBytes);
            await sqliteRepo.SavePageAsync(new SavePageRequest("offline-note", "Offline Note", "Private note ![Sketch](/wiki/files/offimg01)", false, ["personal"], "created offline", 0, "offline-admin", "radu@rserver.wiki"));

            // 4c. Edit "conflict-doc" offline AND concurrently edit it in Cloud -> triggers 3-way conflict
            await sqliteRepo.SavePageAsync(new SavePageRequest("conflict-doc", "Conflict Doc", "Base line 1\nOffline change", true, ["ops"], "offline change", 1, "offline-admin", "radu@rserver.wiki"));
            await cloudRepo.SavePageAsync(new SavePageRequest("conflict-doc", "Conflict Doc", "Base line 1\nCloud v2 change", true, ["ops"], "cloud edit", 1, "admin-uid", "radurusu@yahoo.com"));

            // 4d. Delete "obsolete" offline
            Assert.True(await sqliteRepo.DeletePageAsync("obsolete", "radu@rserver.wiki"));

            var dirtyStatus = await sqliteRepo.GetSyncStatusAsync();
            Assert.Equal(3, dirtyStatus.DirtyPageCount); // guide, offline-note, conflict-doc
            Assert.Equal(1, dirtyStatus.DirtyDeletedPageCount); // obsolete
            Assert.Equal(1, dirtyStatus.DirtyAttachmentCount); // offimg01

            // --- 5. Export Compact Offline Changes ZIP ---
            using var changesZipMs = new MemoryStream();
            await offlineSync.ExportOfflineChangesZipAsync(changesZipMs);
            changesZipMs.Position = 0;

            // --- 6. Upload to Web Cloud Sync & Preview ---
            var preview = await cloudSync.BuildWebSyncPreviewAsync(changesZipMs, "rserver-wiki-sync.zip", "admin-uid");
            var newItem = Assert.Single(preview.Pages, p => p.Slug == "offline-note");
            Assert.Equal(SyncItemClassification.New, newItem.Classification);
            Assert.True(newItem.DefaultSelected);
            Assert.False(newItem.IncomingIsPublic);

            var cleanItem = Assert.Single(preview.Pages, p => p.Slug == "guide");
            Assert.Equal(SyncItemClassification.CleanUpdate, cleanItem.Classification);
            Assert.True(cleanItem.DefaultSelected);

            var conflictItem = Assert.Single(preview.Pages, p => p.Slug == "conflict-doc");
            Assert.Equal(SyncItemClassification.Conflict, conflictItem.Classification);
            Assert.False(conflictItem.DefaultSelected); // Safe default: Keep Cloud
            Assert.NotNull(conflictItem.ConflictDiff);

            var deleteItem = Assert.Single(preview.Pages, p => p.Slug == "obsolete");
            Assert.Equal(SyncItemClassification.Delete, deleteItem.Classification);
            Assert.False(deleteItem.DefaultSelected); // Safe default: Opt-in delete

            var newAtt = Assert.Single(preview.Attachments, a => a.Id == "offimg01");
            Assert.Equal(SyncItemClassification.New, newAtt.Classification);
            Assert.True(newAtt.DefaultSelected);

            // --- 7. Apply Approved Changes (including conflict resolution + delete) ---
            var summary = await cloudSync.ApplyWebSyncAsync(
                new SyncApplySelection(
                    preview.PreviewId,
                    ApplySlugs: new HashSet<string>(["offline-note", "guide", "conflict-doc"], StringComparer.OrdinalIgnoreCase),
                    DeleteSlugs: new HashSet<string>(["obsolete"], StringComparer.OrdinalIgnoreCase),
                    ApplyAttachmentIds: new HashSet<string>(["offimg01"], StringComparer.OrdinalIgnoreCase),
                    DeleteAttachmentIds: new HashSet<string>(StringComparer.OrdinalIgnoreCase)),
                adminUid: "admin-uid",
                adminEmail: "radurusu@yahoo.com");

            Assert.Equal(1, summary.CreatedPages);
            Assert.Equal(1, summary.UpdatedPages);
            Assert.Equal(1, summary.ConflictResolvedPages);
            Assert.Equal(1, summary.DeletedPages);
            Assert.Equal(1, summary.UploadedAttachments);

            // Verify private visibility preserved & attachment ID preserved
            var syncedPrivate = await cloudRepo.GetPageAsync("offline-note");
            Assert.NotNull(syncedPrivate);
            Assert.False(syncedPrivate!.IsPublic);
            Assert.Equal(offlineImgBytes, await cloudRepo.GetAttachmentBytesAsync("offimg01"));

            // Verify zero-data-loss conflict resolution: Cloud v2 is still preserved in history, offline became v3!
            var resolvedConflict = await cloudRepo.GetPageAsync("conflict-doc");
            Assert.Equal(3, resolvedConflict!.CurrentVersion);
            Assert.Contains("Offline change", resolvedConflict.Content);
            var cloudV2 = await cloudRepo.GetRevisionAsync("conflict-doc", 2);
            Assert.NotNull(cloudV2);
            Assert.Contains("Cloud v2 change", cloudV2!.Content);

            Assert.Null(await cloudRepo.GetPageAsync("obsolete"));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var p = dbPath + suffix;
                if (File.Exists(p)) File.Delete(p);
            }
        }
    }

    [Fact]
    public async Task WikiSyncService_RejectsZipSlipTraversalPaths()
    {
        var repo = new InMemoryWikiRepository(_markdown);
        var search = new InMemorySearchIndexService(repo, _markdown);
        var sync = new WikiSyncService(
            repo,
            _diff,
            search,
            new GoogleDriveUploadHelper(new HttpClient()),
            Microsoft.Extensions.Options.Options.Create(new WikiOptions()));

        using var badZip = new MemoryStream();
        using (var archive = new ZipArchive(badZip, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("../../etc/evil.md");
            await using var s = entry.Open();
            await s.WriteAsync(Encoding.UTF8.GetBytes("bad"));
        }
        badZip.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            sync.BuildWebSyncPreviewAsync(badZip, "evil.zip", "admin-uid"));
    }
}

public sealed class WikiTestWebAppFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Wiki:UseInMemoryRepository"] = "true",
                ["Wiki:AllowedEditorEmail"] = "radumrusu@gmail.com"
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IWikiRepository>();
            services.AddSingleton<IWikiRepository, InMemoryWikiRepository>();
            services.RemoveAll<IFirebaseTokenVerifier>();
            services.AddSingleton<IFirebaseTokenVerifier, FakeFirebaseTokenVerifier>();
        });
    }

    private sealed class FakeFirebaseTokenVerifier : IFirebaseTokenVerifier
    {
        public Task<VerifiedFirebaseUser?> VerifyIdTokenAsync(string idToken, CancellationToken ct = default) => idToken switch
        {
            "test-owner-token" => Task.FromResult<VerifiedFirebaseUser?>(new VerifiedFirebaseUser("owner-uid", "radu", "radumrusu@gmail.com", true, "Radu", WikiRoles.Admin, true)),
            "test-editor-token" => Task.FromResult<VerifiedFirebaseUser?>(new VerifiedFirebaseUser("editor-uid", "alice", "alice@rserver.wiki", true, "Alice", WikiRoles.Editor, true)),
            "test-viewer-token" => Task.FromResult<VerifiedFirebaseUser?>(new VerifiedFirebaseUser("viewer-uid", "bob", "bob@rserver.wiki", true, "Bob", WikiRoles.Viewer, true)),
            _ => Task.FromResult<VerifiedFirebaseUser?>(null)
        };

        public Task<VerifiedFirebaseUser?> VerifySessionCookieAsync(string sessionCookie, CancellationToken ct = default) =>
            VerifyIdTokenAsync(sessionCookie, ct);

        public Task<string> CreateSessionCookieAsync(string idToken, TimeSpan expiresIn, CancellationToken ct = default) =>
            Task.FromResult(idToken);
    }
}
