using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Web.Pages.Admin;

[Authorize(Policy = "WikiAdmin")]
public sealed class UsersModel : WikiPageModelBase
{
    private readonly IWikiRepository _repo;
    private readonly IFirebaseUserManager _userManager;
    private readonly WikiOptions _options;

    public UsersModel(
        IWikiRepository repo,
        IFirebaseUserManager userManager,
        IOptions<WikiOptions> options,
        ISearchIndexService searchIndex)
        : base(searchIndex)
    {
        _repo = repo;
        _userManager = userManager;
        _options = options.Value;
    }

    public IReadOnlyList<WikiUser> Users { get; private set; } = [];
    public string DefaultAdminUsername => _options.DefaultAdminUsername;
    public string UsernameEmailDomain => _options.UsernameEmailDomain;
    public bool HasDefaultAdminUser => Users.Any(u =>
        string.Equals(u.Username, _options.DefaultAdminUsername, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(u.Email, _options.DefaultAdminEmail, StringComparison.OrdinalIgnoreCase));

    [BindProperty] public string NewUsername { get; set; } = string.Empty;
    [BindProperty] public string NewPassword { get; set; } = string.Empty;
    [BindProperty] public string NewDisplayName { get; set; } = string.Empty;
    [BindProperty] public string NewRole { get; set; } = WikiRoles.Editor;

    public string? StatusMessage { get; private set; }
    public string? ErrorMessage { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        Users = await _repo.ListUsersAsync(ct);
    }

    public async Task<IActionResult> OnPostCreateAsync(CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        try
        {
            var created = await _userManager.CreateUserAsync(
                NewUsername,
                NewPassword,
                NewDisplayName,
                NewRole,
                CurrentUserEmail,
                ct);

            StatusMessage = $"Saved user \"{created.Username}\" ({created.Email}) with role \"{created.Role}\".";
            NewUsername = string.Empty;
            NewPassword = string.Empty;
            NewDisplayName = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }

        Users = await _repo.ListUsersAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostUpdateRoleAsync(string uid, string role, CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        var user = await _repo.GetUserByUidAsync(uid, ct);
        if (user is not null)
        {
            user.Role = WikiRoles.Normalize(role);
            await _repo.UpsertUserAsync(user, ct);
            StatusMessage = $"Updated role for \"{user.Username}\" to \"{user.Role}\".";
        }

        Users = await _repo.ListUsersAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostResetPasswordAsync(string uid, string newPassword, CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        try
        {
            await _userManager.UpdateUserPasswordAsync(uid, newPassword, ct);
            StatusMessage = "Password updated successfully.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }

        Users = await _repo.ListUsersAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string uid, CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        if (string.Equals(uid, User.GetUid(), StringComparison.Ordinal))
        {
            ErrorMessage = "You cannot delete the currently signed-in account.";
        }
        else
        {
            await _userManager.DeleteUserAsync(uid, ct);
            StatusMessage = "User removed.";
        }

        Users = await _repo.ListUsersAsync(ct);
        return Page();
    }
}
