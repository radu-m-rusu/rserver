using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using RServer.Wiki.Models;

namespace RServer.Web.Services;

/// <summary>
/// Loopback-only offline authentication handler used exclusively when Wiki:StorageMode == "Sqlite".
/// Authenticates local requests as the offline admin without requiring Firebase or internet access.
/// </summary>
public sealed class OfflineLocalAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "OfflineLocal";
    private readonly WikiOptions _wikiOptions;

    public OfflineLocalAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IOptions<WikiOptions> wikiOptions)
        : base(options, logger, encoder)
    {
        _wikiOptions = wikiOptions.Value;
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var username = string.IsNullOrWhiteSpace(_wikiOptions.DefaultAdminUsername)
            ? "radu"
            : _wikiOptions.DefaultAdminUsername;

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, "offline-admin"),
            new(ClaimTypes.Email, _wikiOptions.DefaultAdminEmail),
            new(ClaimTypes.Name, $"{username} (Offline)"),
            new("wiki_username", $"{username} (Offline)"),
            new("wiki_role", WikiRoles.Admin),
            new("wiki_admin", "true"),
            new("wiki_editor", "true"),
            new("wiki_viewer", "true"),
            new("wiki_offline", "true")
        };

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName)));
    }
}

public sealed class OfflineNoOpFirebaseServices : IFirebaseTokenVerifier, IFirebaseUserManager
{
    public Task<VerifiedFirebaseUser?> VerifyIdTokenAsync(string idToken, CancellationToken ct = default) =>
        Task.FromResult<VerifiedFirebaseUser?>(null);

    public Task<VerifiedFirebaseUser?> VerifySessionCookieAsync(string sessionCookie, CancellationToken ct = default) =>
        Task.FromResult<VerifiedFirebaseUser?>(null);

    public Task<string> CreateSessionCookieAsync(string idToken, TimeSpan expiresIn, CancellationToken ct = default) =>
        Task.FromException<string>(new InvalidOperationException("Cloud sign-in is disabled in Offline mode."));

    public Task<WikiUser> CreateUserAsync(string username, string password, string displayName, string role, string createdBy, CancellationToken ct = default) =>
        Task.FromException<WikiUser>(new InvalidOperationException("User account management is only available on the live cloud wiki."));

    public Task UpdateUserPasswordAsync(string uid, string newPassword, CancellationToken ct = default) =>
        Task.FromException(new InvalidOperationException("User account management is only available on the live cloud wiki."));

    public Task DeleteUserAsync(string uid, CancellationToken ct = default) =>
        Task.FromException(new InvalidOperationException("User account management is only available on the live cloud wiki."));
}
