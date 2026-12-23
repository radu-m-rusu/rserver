using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace RServer.Web.Services;

public sealed class FirebaseAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "FirebaseSession";
    public const string SessionCookieName = "__rserver_fb_session";

    private readonly IFirebaseTokenVerifier _verifier;

    public FirebaseAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IFirebaseTokenVerifier verifier)
        : base(options, logger, encoder)
    {
        _verifier = verifier;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        VerifiedFirebaseUser? verifiedUser = null;

        // 1. Check Authorization: Bearer <Firebase ID Token>
        if (Request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var header = authHeader.ToString();
            if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = header["Bearer ".Length..].Trim();
                verifiedUser = await _verifier.VerifyIdTokenAsync(token, Context.RequestAborted);
            }
        }

        // 2. Fall back to HttpOnly official Firebase Session Cookie
        if (verifiedUser is null && Request.Cookies.TryGetValue(SessionCookieName, out var cookieVal) && !string.IsNullOrWhiteSpace(cookieVal))
        {
            verifiedUser = await _verifier.VerifySessionCookieAsync(cookieVal, Context.RequestAborted);
        }

        if (verifiedUser is null || !verifiedUser.IsAllowedUser)
            return AuthenticateResult.NoResult();

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, verifiedUser.Uid),
            new(ClaimTypes.Email, verifiedUser.Email),
            new(ClaimTypes.Name, verifiedUser.DisplayName),
            new("wiki_username", verifiedUser.Username),
            new("wiki_role", verifiedUser.Role),
            new("wiki_admin", verifiedUser.IsAdmin ? "true" : "false"),
            new("wiki_editor", verifiedUser.IsEditor ? "true" : "false"),
            new("wiki_viewer", verifiedUser.CanViewPrivate ? "true" : "false")
        };

        var identity = new ClaimsIdentity(claims, SchemeName);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, SchemeName);
        return AuthenticateResult.Success(ticket);
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Request.Path.StartsWithSegments("/api") ||
            Request.Path.StartsWithSegments("/admin/export-zip") ||
            Request.Path.StartsWithSegments("/admin/sync/export-changes"))
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        var returnUrl = Uri.EscapeDataString($"{Request.PathBase}{Request.Path}{Request.QueryString}");
        Response.Redirect($"{Request.PathBase}/login?returnUrl={returnUrl}");
        return Task.CompletedTask;
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}

public static class ClaimsPrincipalExtensions
{
    public static bool IsWikiAdmin(this ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true &&
        string.Equals(user.FindFirst("wiki_admin")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    public static bool IsWikiEditor(this ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true &&
        string.Equals(user.FindFirst("wiki_editor")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    public static bool CanViewPrivatePages(this ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true &&
        string.Equals(user.FindFirst("wiki_viewer")?.Value, "true", StringComparison.OrdinalIgnoreCase);

    public static string GetUid(this ClaimsPrincipal? user) =>
        user?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? string.Empty;

    public static string GetEmail(this ClaimsPrincipal? user) =>
        user?.FindFirst(ClaimTypes.Email)?.Value ?? string.Empty;

    public static string GetUsername(this ClaimsPrincipal? user) =>
        user?.FindFirst("wiki_username")?.Value ?? user.GetEmail();

    public static string GetWikiRole(this ClaimsPrincipal? user) =>
        user?.FindFirst("wiki_role")?.Value ?? string.Empty;
}
