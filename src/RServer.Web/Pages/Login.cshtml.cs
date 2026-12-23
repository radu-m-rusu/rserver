using RServer.Web.Services;
using RServer.Wiki.Abstractions;

namespace RServer.Web.Pages;

public sealed class LoginModel : WikiPageModelBase
{
    public FirebaseClientConfig FirebaseConfig { get; }

    public LoginModel(ISearchIndexService searchIndex, FirebaseClientConfig firebaseConfig)
        : base(searchIndex)
    {
        FirebaseConfig = firebaseConfig;
    }

    public string ReturnUrl { get; private set; } = "/wiki";

    public async Task OnGetAsync(string? returnUrl, CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        if (!string.IsNullOrWhiteSpace(returnUrl) && returnUrl.StartsWith("/wiki", StringComparison.OrdinalIgnoreCase))
            ReturnUrl = returnUrl;
    }
}
