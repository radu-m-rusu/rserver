using Microsoft.AspNetCore.Mvc.RazorPages;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Web.Pages;

public abstract class WikiPageModelBase : PageModel
{
    protected ISearchIndexService SearchIndex { get; }

    protected WikiPageModelBase(ISearchIndexService searchIndex)
    {
        SearchIndex = searchIndex;
    }

    public bool IsAdmin => User.IsWikiAdmin();
    public bool IsEditor => User.IsWikiEditor();
    public bool CanViewPrivate => User.CanViewPrivatePages();
    public string CurrentUserEmail => User.GetEmail();
    public string CurrentUsername => User.GetUsername();
    public IReadOnlyList<WikiPage> SidebarPages { get; private set; } = [];
    public string? ActiveSlug { get; protected set; }

    protected async Task LoadSidebarAsync(CancellationToken ct = default)
    {
        SidebarPages = await SearchIndex.ListCachedPagesAsync(includePrivate: CanViewPrivate, ct);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F1} MB";
    }
}
