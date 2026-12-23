using System.Text.Json;
using FirebaseAdmin;
using FirebaseAdmin.Auth;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Web.Services;

public sealed record VerifiedFirebaseUser(
    string Uid,
    string Username,
    string Email,
    bool EmailVerified,
    string DisplayName,
    string Role,
    bool IsAllowedUser)
{
    public bool IsAdmin => IsAllowedUser && WikiRoles.IsAdmin(Role);
    public bool IsEditor => IsAllowedUser && WikiRoles.CanEdit(Role);
    public bool CanViewPrivate => IsAllowedUser && WikiRoles.CanViewPrivate(Role);
}

public sealed record FirebaseClientConfig(
    string ApiKey,
    string AppId,
    string AuthDomain,
    string ProjectId,
    string FirestoreDatabaseId,
    string GoogleClientId,
    string UsernameEmailDomain,
    string DefaultAdminUsername);

public interface IFirebaseTokenVerifier
{
    Task<VerifiedFirebaseUser?> VerifyIdTokenAsync(string idToken, CancellationToken ct = default);
    Task<VerifiedFirebaseUser?> VerifySessionCookieAsync(string sessionCookie, CancellationToken ct = default);
    Task<string> CreateSessionCookieAsync(string idToken, TimeSpan expiresIn, CancellationToken ct = default);
}

public interface IFirebaseUserManager
{
    Task<WikiUser> CreateUserAsync(string username, string password, string displayName, string role, string createdBy, CancellationToken ct = default);
    Task UpdateUserPasswordAsync(string uid, string newPassword, CancellationToken ct = default);
    Task DeleteUserAsync(string uid, CancellationToken ct = default);
}

public sealed class FirebaseAuthService : IFirebaseTokenVerifier, IFirebaseUserManager
{
    private readonly WikiOptions _options;
    private readonly IWikiRepository _repo;
    private readonly ILogger<FirebaseAuthService> _logger;
    private readonly Lazy<FirebaseAuth> _auth;

    public FirebaseAuthService(IOptions<WikiOptions> options, IWikiRepository repo, ILogger<FirebaseAuthService> logger)
    {
        _options = options.Value;
        _repo = repo;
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
            return await MapTokenAsync(decoded, ct);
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
            // Fast local cryptographic verification via Google's public certs (zero IAM required)
            var decodedIdToken = await _auth.Value.VerifyIdTokenAsync(sessionCookie, ct);
            return await MapTokenAsync(decodedIdToken, ct);
        }
        catch
        {
            try
            {
                var decoded = await _auth.Value.VerifySessionCookieAsync(sessionCookie, checkRevoked: false, ct);
                return await MapTokenAsync(decoded, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Firebase session cookie verification failed.");
                return null;
            }
        }
    }

    public async Task<string> CreateSessionCookieAsync(string idToken, TimeSpan expiresIn, CancellationToken ct = default)
    {
        try
        {
            return await _auth.Value.CreateSessionCookieAsync(
                idToken,
                new SessionCookieOptions { ExpiresIn = expiresIn },
                ct);
        }
        catch (FirebaseAuthException ex)
        {
            // Cloud Run default service accounts on Starter Tier do not have identitytoolkit createSessionCookie IAM;
            // store the already-verified official Firebase ID token in the HttpOnly cookie while auth-keepalive.js
            // silently refreshes it every 45 minutes via Firebase browserLocalPersistence.
            _logger.LogInformation("CreateSessionCookieAsync unavailable ({Code}); using verified Firebase ID token cookie.", ex.ErrorCode);
            return idToken;
        }
    }

    public async Task<WikiUser> CreateUserAsync(
        string username,
        string password,
        string displayName,
        string role,
        string createdBy,
        CancellationToken ct = default)
    {
        var cleanUsername = (username ?? string.Empty).Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(cleanUsername))
            throw new ArgumentException("Username is required.");
        if (string.IsNullOrEmpty(password) || password.Length < 6)
            throw new ArgumentException("Password must be at least 6 characters (Firebase Authentication minimum; no special character or case complexity required).");

        var email = _options.ResolveLoginEmail(cleanUsername);
        var normalizedRole = WikiRoles.Normalize(role);
        var finalDisplay = string.IsNullOrWhiteSpace(displayName) ? cleanUsername : displayName.Trim();

        UserRecord record;
        try
        {
            var existing = await _auth.Value.GetUserByEmailAsync(email, ct);
            record = await _auth.Value.UpdateUserAsync(new UserRecordArgs
            {
                Uid = existing.Uid,
                Password = password,
                DisplayName = finalDisplay,
                EmailVerified = true
            }, ct);
        }
        catch (FirebaseAuthException ex) when (ex.AuthErrorCode == AuthErrorCode.UserNotFound)
        {
            record = await _auth.Value.CreateUserAsync(new UserRecordArgs
            {
                Email = email,
                Password = password,
                DisplayName = finalDisplay,
                EmailVerified = true
            }, ct);
        }

        var wikiUser = new WikiUser
        {
            Uid = record.Uid,
            Username = cleanUsername.Contains('@') ? cleanUsername.Split('@')[0] : cleanUsername,
            Email = email,
            DisplayName = finalDisplay,
            Role = normalizedRole,
            CreatedAt = DateTimeOffset.UtcNow,
            CreatedBy = createdBy
        };

        await _repo.UpsertUserAsync(wikiUser, ct);
        return wikiUser;
    }

    public async Task UpdateUserPasswordAsync(string uid, string newPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 6)
            throw new ArgumentException("Password must be at least 6 characters.");

        await _auth.Value.UpdateUserAsync(new UserRecordArgs
        {
            Uid = uid,
            Password = newPassword
        }, ct);
    }

    public async Task DeleteUserAsync(string uid, CancellationToken ct = default)
    {
        try
        {
            await _auth.Value.DeleteUserAsync(uid, ct);
        }
        catch (FirebaseAuthException ex) when (ex.AuthErrorCode == AuthErrorCode.UserNotFound)
        {
            // Already deleted in Firebase Auth
        }
        await _repo.DeleteUserAsync(uid, ct);
    }

    private Task<VerifiedFirebaseUser> MapTokenAsync(FirebaseToken token, CancellationToken ct) =>
        EvaluateTokenClaimsAsync(token.Uid, token.Claims, ct);

    public async Task<VerifiedFirebaseUser> EvaluateTokenClaimsAsync(
        string uid,
        IReadOnlyDictionary<string, object> claims,
        CancellationToken ct = default)
    {
        var email = claims.TryGetValue("email", out var e) ? e?.ToString()?.Trim() ?? string.Empty : string.Empty;
        var verified = claims.TryGetValue("email_verified", out var ev) &&
                       (ev is true || (ev is string evs && bool.TryParse(evs, out var parsed) && parsed));
        var name = claims.TryGetValue("name", out var n) ? n?.ToString() ?? email : email;
        var isInternalAlias = email.EndsWith($"@{_options.UsernameEmailDomain}", StringComparison.OrdinalIgnoreCase);
        var signInProvider = ExtractSignInProvider(claims);
        var isPasswordProvider = string.Equals(signInProvider, "password", StringComparison.OrdinalIgnoreCase);
        var emailTrusted = verified || isInternalAlias || isPasswordProvider;

        // 1. Bootstrap admins (Google owner email, AdditionalAdminEmails such as radurusu@yahoo.com, or default admin alias)
        if (_options.IsBootstrapAdminEmail(email) && emailTrusted)
        {
            var uname = string.Equals(email, _options.AllowedEditorEmail, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(email, _options.DefaultAdminEmail, StringComparison.OrdinalIgnoreCase)
                ? _options.DefaultAdminUsername
                : email.Split('@')[0];
            return new VerifiedFirebaseUser(
                uid,
                uname,
                email,
                emailTrusted,
                string.IsNullOrWhiteSpace(name) ? uname : name,
                WikiRoles.Admin,
                IsAllowedUser: true);
        }

        // 2. Look up user in Firestore wiki_users by UID or email
        var profile = await _repo.GetUserByUidAsync(uid, ct)
            ?? (string.IsNullOrWhiteSpace(email) ? null : await _repo.GetUserByEmailAsync(email, ct));

        if (profile is not null && emailTrusted)
        {
            return new VerifiedFirebaseUser(
                uid,
                string.IsNullOrWhiteSpace(profile.Username) ? email.Split('@')[0] : profile.Username,
                email,
                emailTrusted,
                string.IsNullOrWhiteSpace(profile.DisplayName) ? name : profile.DisplayName,
                WikiRoles.Normalize(profile.Role),
                IsAllowedUser: true);
        }

        return new VerifiedFirebaseUser(uid, email.Split('@')[0], email, verified, name, string.Empty, IsAllowedUser: false);
    }

    private static string ExtractSignInProvider(IReadOnlyDictionary<string, object> claims)
    {
        if (claims.TryGetValue("sign_in_provider", out var direct) && direct is not null)
            return direct.ToString() ?? string.Empty;

        if (!claims.TryGetValue("firebase", out var fbObj) || fbObj is null)
            return string.Empty;

        if (fbObj is IReadOnlyDictionary<string, object> roDict && roDict.TryGetValue("sign_in_provider", out var p1))
            return p1?.ToString() ?? string.Empty;

        if (fbObj is IDictionary<string, object> dict && dict.TryGetValue("sign_in_provider", out var p2))
            return p2?.ToString() ?? string.Empty;

        if (fbObj is JsonElement je && je.ValueKind == JsonValueKind.Object &&
            je.TryGetProperty("sign_in_provider", out var p3))
            return p3.GetString() ?? string.Empty;

        // Handles Newtonsoft.Json.Linq.JObject (used internally by FirebaseAdmin SDK) without taking a direct package dependency
        var raw = fbObj.ToString();
        if (!string.IsNullOrWhiteSpace(raw) && raw.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(raw);
                if (doc.RootElement.TryGetProperty("sign_in_provider", out var p4))
                    return p4.GetString() ?? string.Empty;
            }
            catch
            {
                // Ignore malformed JSON
            }
        }

        return string.Empty;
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
                    opts.GoogleClientId,
                    opts.UsernameEmailDomain,
                    opts.DefaultAdminUsername);
            }
            catch
            {
                // Fall back to options
            }
        }

        return new FirebaseClientConfig("", "", "", opts.ProjectId, opts.FirestoreDatabaseId, opts.GoogleClientId, opts.UsernameEmailDomain, opts.DefaultAdminUsername);
    }
}
