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

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = contentRoot
});

// Respect Cloud Run PORT environment variable; bind 0.0.0.0 on Cloud Run, 127.0.0.1 locally
var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
var isCloudRun = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("K_SERVICE"));
if (!builder.Environment.IsEnvironment("Testing"))
{
    var host = isCloudRun ? "0.0.0.0" : "127.0.0.1";
    builder.WebHost.UseUrls($"http://{host}:{port}");
}

// Configure WikiOptions (merged with firebase-applet-config.json)
builder.Services.Configure<WikiOptions>(builder.Configuration.GetSection(WikiOptions.SectionName));
builder.Services.PostConfigure<WikiOptions>(opts =>
{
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
    return FirebaseAuthService.LoadClientConfig(builder.Environment.ContentRootPath, opts);
});

// Core wiki services
builder.Services.AddSingleton<IMarkdownService, MarkdigMarkdownService>();
builder.Services.AddSingleton<IDiffService, DiffPlexDiffService>();
builder.Services.AddHttpClient<GoogleDriveUploadHelper>();

var useInMemory = builder.Configuration.GetValue<bool>("Wiki:UseInMemoryRepository");
if (useInMemory)
{
    builder.Services.AddSingleton<IWikiRepository, InMemoryWikiRepository>();
}
else
{
    builder.Services.AddSingleton<IWikiRepository, FirestoreWikiRepository>();
}

builder.Services.AddSingleton<ISearchIndexService, InMemorySearchIndexService>();
builder.Services.AddSingleton<IStaticSiteExporter, StaticSiteZipExporter>();

// Authentication & Authorization (100% Firebase Auth Admin SDK verification)
builder.Services.AddSingleton<FirebaseAuthService>();
builder.Services.AddSingleton<IFirebaseTokenVerifier>(sp => sp.GetRequiredService<FirebaseAuthService>());
builder.Services.AddSingleton<IFirebaseUserManager>(sp => sp.GetRequiredService<FirebaseAuthService>());
builder.Services.AddAuthentication(FirebaseAuthenticationHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, FirebaseAuthenticationHandler>(FirebaseAuthenticationHandler.SchemeName, _ => { });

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
