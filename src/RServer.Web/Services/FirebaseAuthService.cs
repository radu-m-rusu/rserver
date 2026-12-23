using System.Text.Json;
using FirebaseAdmin;
using FirebaseAdmin.Auth;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;
using RServer.Wiki.Models;

namespace RServer.Web.Services;

public sealed record VerifiedFirebaseUser(
    string Uid,
    string Email,
    bool EmailVerified,
    string DisplayName,
    bool IsAllowedEditor);

public sealed record FirebaseClientConfig(
    string ApiKey,
    string AppId,
    string AuthDomain,
    string ProjectId,
    string FirestoreDatabaseId,
    string GoogleClientId);

public interface IFirebaseTokenVerifier
{
    Task<VerifiedFirebaseUser?> VerifyIdTokenAsync(string idToken, CancellationToken ct = default);
    Task<VerifiedFirebaseUser?> VerifySessionCookieAsync(string sessionCookie, CancellationToken ct = default);
    Task<string> CreateSessionCookieAsync(string idToken, TimeSpan expiresIn, CancellationToken ct = default);
}

public sealed class FirebaseAuthService : IFirebaseTokenVerifier
{
    private readonly WikiOptions _options;
    private readonly ILogger<FirebaseAuthService> _logger;
    private readonly Lazy<FirebaseAuth> _auth;

    public FirebaseAuthService(IOptions<WikiOptions> options, ILogger<FirebaseAuthService> logger)
    {
        _options = options.Value;
        _logger = logger;
        _auth = new Lazy<FirebaseAuth>(() =>
        {
            if (FirebaseApp.DefaultInstance is null)
            {
                FirebaseApp.Create(new AppOptions
                {
                    ProjectId = _options.ProjectId,
                    Credential = GoogleCredential.GetApplicationDefault()
                });
            }
            return FirebaseAuth.DefaultInstance;
        });
    }

    public async Task<VerifiedFirebaseUser?> VerifyIdTokenAsync(string idToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idToken)) return null;
        try
        {
            var decoded = await _auth.Value.VerifyIdTokenAsync(idToken, ct);
            return MapToken(decoded);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Firebase ID token verification failed.");
            return null;
        }
    }

    public async Task<VerifiedFirebaseUser?> VerifySessionCookieAsync(string sessionCookie, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(sessionCookie)) return null;
        try
        {
            var decoded = await _auth.Value.VerifySessionCookieAsync(sessionCookie, checkRevoked: false, ct);
            return MapToken(decoded);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Firebase session cookie verification failed.");
            return null;
        }
    }

    public async Task<string> CreateSessionCookieAsync(string idToken, TimeSpan expiresIn, CancellationToken ct = default)
    {
        return await _auth.Value.CreateSessionCookieAsync(
            idToken,
            new SessionCookieOptions { ExpiresIn = expiresIn },
            ct);
    }

    private VerifiedFirebaseUser MapToken(FirebaseToken token)
    {
        var email = token.Claims.TryGetValue("email", out var e) ? e?.ToString() ?? string.Empty : string.Empty;
        var verified = token.Claims.TryGetValue("email_verified", out var ev) && ev is bool b && b;
        var name = token.Claims.TryGetValue("name", out var n) ? n?.ToString() ?? email : email;
        var isEditor = verified &&
            !string.IsNullOrWhiteSpace(_options.AllowedEditorEmail) &&
            string.Equals(email, _options.AllowedEditorEmail, StringComparison.OrdinalIgnoreCase);

        return new VerifiedFirebaseUser(token.Uid, email, verified, name, isEditor);
    }

    public static FirebaseClientConfig LoadClientConfig(string contentRootPath, WikiOptions opts)
    {
        var candidates = new[]
        {
            Path.Combine(contentRootPath, "firebase-applet-config.json"),
            Path.Combine(AppContext.BaseDirectory, "firebase-applet-config.json"),
            Path.GetFullPath(Path.Combine(contentRootPath, "..", "..", "firebase-applet-config.json"))
        };

        foreach (var path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var root = doc.RootElement;
                return new FirebaseClientConfig(
                    root.TryGetProperty("apiKey", out var k) ? k.GetString() ?? "" : "",
                    root.TryGetProperty("appId", out var a) ? a.GetString() ?? "" : "",
                    root.TryGetProperty("authDomain", out var ad) ? ad.GetString() ?? "" : "",
                    root.TryGetProperty("projectId", out var p) ? p.GetString() ?? opts.ProjectId : opts.ProjectId,
                    root.TryGetProperty("firestoreDatabaseId", out var db) ? db.GetString() ?? opts.FirestoreDatabaseId : opts.FirestoreDatabaseId,
                    opts.GoogleClientId);
            }
            catch
            {
                // Fall back to options
            }
        }

        return new FirebaseClientConfig("", "", "", opts.ProjectId, opts.FirestoreDatabaseId, opts.GoogleClientId);
    }
}
