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

        // Admin can access /wiki/admin/users; editor & viewer cannot
        var adminUsersRes = await ownerClient.GetAsync("/wiki/admin/users");
        Assert.Equal(HttpStatusCode.OK, adminUsersRes.StatusCode);

        using var viewerClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        viewerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-viewer-token");
        Assert.Equal(HttpStatusCode.OK, (await viewerClient.GetAsync("/wiki/p/locked-doc")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/wiki/new")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewerClient.GetAsync("/wiki/admin/users")).StatusCode);

        using var editorClient = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        editorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "test-editor-token");
        Assert.Equal(HttpStatusCode.OK, (await editorClient.GetAsync("/wiki/new")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await editorClient.GetAsync("/wiki/admin/users")).StatusCode);

        // Verify username alias resolution has no complexity restrictions
        var opts = new WikiOptions { DefaultAdminUsername = "radu", UsernameEmailDomain = "rserver.wiki" };
        Assert.Equal("radu@rserver.wiki", opts.ResolveLoginEmail("radu"));
        Assert.Equal("alice@rserver.wiki", opts.ResolveLoginEmail("Alice"));
        Assert.Equal("custom@example.com", opts.ResolveLoginEmail("custom@example.com"));
        Assert.True(opts.IsBootstrapAdminEmail("radu@rserver.wiki"));
        Assert.True(opts.IsBootstrapAdminEmail("radumrusu@gmail.com"));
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
