using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Web.Pages;

public sealed class IndexModel : WikiPageModelBase
{
    private readonly IWikiRepository _repo;
    private readonly IMarkdownService _markdown;

    public IndexModel(IWikiRepository repo, IMarkdownService markdown, ISearchIndexService searchIndex)
        : base(searchIndex)
    {
        _repo = repo;
        _markdown = markdown;
    }

    public WikiPage? HomePage { get; private set; }
    public string RenderedHomeHtml { get; private set; } = string.Empty;
    public IReadOnlyList<WikiAttachment> HomeAttachments { get; private set; } = [];
    public IReadOnlyList<WikiPage> RecentPages { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        await LoadSidebarAsync(ct);
        ActiveSlug = "home";

        var home = await _repo.GetPageAsync("home", ct);
        if (home is not null && (home.IsPublic || CanViewPrivate))
        {
            HomePage = home;
            var slugs = new HashSet<string>(SidebarPages.Select(p => p.Slug), StringComparer.OrdinalIgnoreCase);
            RenderedHomeHtml = _markdown.RenderToSafeHtml(home.Content, slugs);
            HomeAttachments = await _repo.ListAttachmentsForPageAsync("home", ct);
        }

        RecentPages = SidebarPages
            .OrderByDescending(p => p.UpdatedAt)
            .Take(12)
            .ToList();
    }
}
