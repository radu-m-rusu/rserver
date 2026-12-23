using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using RServer.Web.Endpoints;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Repositories;
using RServer.Wiki.Services;
using RServer.Wiki.Storage;

var contentRoot = Directory.GetCurrentDirectory();
if (!Directory.Exists(Path.Combine(contentRoot, "wwwroot")) &&
    Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")))
{
    contentRoot = AppContext.BaseDirectory;
}

// Parse optional offline CLI flags (--offline, --sqlite-path, --import-zip, --port)
var cliOverrides = new Dictionary<string, string?>();
string? cliPort = null;
for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (string.Equals(arg, "--offline", StringComparison.OrdinalIgnoreCase))
    {
        cliOverrides["Wiki:StorageMode"] = "Sqlite";
    }
    else if (string.Equals(arg, "--sqlite-path", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        cliOverrides["Wiki:StorageMode"] = "Sqlite";
        cliOverrides["Wiki:SqlitePath"] = args[++i];
    }
    else if (string.Equals(arg, "--import-zip", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        cliOverrides["Wiki:ImportZipPath"] = args[++i];
    }
    else if (string.Equals(arg, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
    {
        cliPort = args[++i];
    }
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = contentRoot
});

if (cliOverrides.Count > 0)
{
    builder.Configuration.AddInMemoryCollection(cliOverrides);
}

var storageMode = builder.Configuration["Wiki:StorageMode"] ?? "Firestore";
var useInMemory = builder.Configuration.GetValue<bool>("Wiki:UseInMemoryRepository")
    || string.Equals(storageMode, "InMemory", StringComparison.OrdinalIgnoreCase);
var isOfflineSqlite = !useInMemory && string.Equals(storageMode, "Sqlite", StringComparison.OrdinalIgnoreCase);

// Respect Cloud Run PORT environment variable; bind 0.0.0.0 on Cloud Run, 127.0.0.1 locally (default 5080 in offline mode)
var port = cliPort ?? Environment.GetEnvironmentVariable("PORT") ?? (isOfflineSqlite ? "5080" : "8080");
var isCloudRun = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("K_SERVICE"));
if (!builder.Environment.IsEnvironment("Testing"))
{
    var host = (isCloudRun && !isOfflineSqlite) ? "0.0.0.0" : "127.0.0.1";
    builder.WebHost.UseUrls($"http://{host}:{port}");
}

// Configure WikiOptions (merged with firebase-applet-config.json)
builder.Services.Configure<WikiOptions>(builder.Configuration.GetSection(WikiOptions.SectionName));
builder.Services.PostConfigure<WikiOptions>(opts =>
{
    if (isOfflineSqlite)
    {
        opts.StorageMode = "Sqlite";
        return;
    }

    var clientCfg = FirebaseAuthService.LoadClientConfig(builder.Environment.ContentRootPath, opts);
    if (string.IsNullOrWhiteSpace(opts.ProjectId) && !string.IsNullOrWhiteSpace(clientCfg.ProjectId))
        opts.ProjectId = clientCfg.ProjectId;
    if (string.IsNullOrWhiteSpace(opts.FirestoreDatabaseId) && !string.IsNullOrWhiteSpace(clientCfg.FirestoreDatabaseId))
        opts.FirestoreDatabaseId = clientCfg.FirestoreDatabaseId;
    var envClientId = Environment.GetEnvironmentVariable("GOOGLE_CLIENT_ID")
        ?? Environment.GetEnvironmentVariable("VITE_GOOGLE_CLIENT_ID");
    if (!string.IsNullOrWhiteSpace(envClientId))
        opts.GoogleClientId = envClientId;
});

builder.Services.AddSingleton(sp =>
{
    var opts = sp.GetRequiredService<IOptions<WikiOptions>>().Value;
    return isOfflineSqlite
        ? new FirebaseClientConfig("", "", "", "", "", "", opts.UsernameEmailDomain, opts.DefaultAdminUsername)
        : FirebaseAuthService.LoadClientConfig(builder.Environment.ContentRootPath, opts);
});

// Core wiki services
builder.Services.AddSingleton<IMarkdownService, MarkdigMarkdownService>();
builder.Services.AddSingleton<IDiffService, DiffPlexDiffService>();
builder.Services.AddHttpClient<GoogleDriveUploadHelper>();

if (useInMemory)
{
    builder.Services.AddSingleton<IWikiRepository, InMemoryWikiRepository>();
}
else if (isOfflineSqlite)
{
    builder.Services.AddSingleton<SqliteWikiRepository>();
    builder.Services.AddSingleton<IWikiRepository>(sp => sp.GetRequiredService<SqliteWikiRepository>());
    builder.Services.AddSingleton<ISyncableWikiRepository>(sp => sp.GetRequiredService<SqliteWikiRepository>());
}
else
{
    builder.Services.AddSingleton<IWikiRepository, FirestoreWikiRepository>();
}

builder.Services.AddSingleton<ISearchIndexService, InMemorySearchIndexService>();
builder.Services.AddSingleton<IStaticSiteExporter, StaticSiteZipExporter>();
builder.Services.AddSingleton<IWikiSyncService, WikiSyncService>();

// Authentication & Authorization (Firebase Auth on Cloud; zero-cloud loopback admin in Offline SQLite mode)
if (isOfflineSqlite)
{
    builder.Services.AddSingleton<OfflineNoOpFirebaseServices>();
    builder.Services.AddSingleton<IFirebaseTokenVerifier>(sp => sp.GetRequiredService<OfflineNoOpFirebaseServices>());
    builder.Services.AddSingleton<IFirebaseUserManager>(sp => sp.GetRequiredService<OfflineNoOpFirebaseServices>());
    builder.Services.AddAuthentication(OfflineLocalAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, OfflineLocalAuthenticationHandler>(OfflineLocalAuthenticationHandler.SchemeName, _ => { });
}
else
{
    builder.Services.AddSingleton<FirebaseAuthService>();
    builder.Services.AddSingleton<IFirebaseTokenVerifier>(sp => sp.GetRequiredService<FirebaseAuthService>());
    builder.Services.AddSingleton<IFirebaseUserManager>(sp => sp.GetRequiredService<FirebaseAuthService>());
    builder.Services.AddAuthentication(FirebaseAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, FirebaseAuthenticationHandler>(FirebaseAuthenticationHandler.SchemeName, _ => { });
}

builder.Services.AddAuthorizationBuilder()
    .AddPolicy("WikiAdmin", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("wiki_admin", "true");
    })
    .AddPolicy("WikiEditor", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("wiki_editor", "true");
    });

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.Name = "__rserver_csrf";
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.HttpOnly = true;
});

builder.Services.AddRazorPages(options =>
{
    options.Conventions.AddPageRoute("/EditPage", "/new");
});

var app = builder.Build();

// Optional CLI startup ZIP snapshot import in Offline SQLite mode
var startupOpts = app.Services.GetRequiredService<IOptions<WikiOptions>>().Value;
if (startupOpts.IsOfflineSqliteMode && !string.IsNullOrWhiteSpace(startupOpts.ImportZipPath))
{
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("OfflineImport");
    if (File.Exists(startupOpts.ImportZipPath))
    {
        var syncService = app.Services.GetRequiredService<IWikiSyncService>();
        await using var zipFs = File.OpenRead(startupOpts.ImportZipPath);
        var importRes = await syncService.ImportZipIntoLocalAsync(zipFs, cleanReplace: false);
        logger.LogInformation(
            "Imported offline ZIP snapshot '{Path}': {Pages} pages ({Preserved} dirty local pages preserved), {Revisions} revisions, {Attachments} attachments.",
            startupOpts.ImportZipPath,
            importRes.ImportedPages,
            importRes.PreservedDirtyPages,
            importRes.ImportedRevisions,
            importRes.ImportedAttachments);
    }
    else
    {
        logger.LogWarning("Startup --import-zip file was not found: {Path}", startupOpts.ImportZipPath);
    }
}

app.UseForwardedHeaders(new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
});

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
}

// Redirect root "/" to "/wiki" while keeping PathBase("/wiki") clean for future rserver modules
app.Use(async (context, next) =>
{
    if (context.Request.Path == "/" || context.Request.Path == string.Empty)
    {
        context.Response.Redirect("/wiki");
        return;
    }
    await next();
});

app.UsePathBase("/wiki");
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();
app.MapWikiApiEndpoints();

app.Run();

public partial class Program;
