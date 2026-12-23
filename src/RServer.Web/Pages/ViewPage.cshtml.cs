using Microsoft.AspNetCore.Mvc;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;

namespace RServer.Web.Pages;

public sealed class ViewPageModel : WikiPageModelBase
{
    private readonly IWikiRepository _repo;
    private readonly IMarkdownService _markdown;

    public ViewPageModel(IWikiRepository repo, IMarkdownService markdown, ISearchIndexService searchIndex)
        : base(searchIndex)
    {
        _repo = repo;
        _markdown = markdown;
    }

    public WikiPage? WikiPageItem { get; private set; }
    public string RenderedHtml { get; private set; } = string.Empty;
    public IReadOnlyList<WikiAttachment> Attachments { get; private set; } = [];
    public string RequestedSlug { get; private set; } = string.Empty;

    public async Task<IActionResult> OnGetAsync(string slug, CancellationToken ct)
    {
        RequestedSlug = SlugNormalizer.Normalize(slug);
        await LoadSidebarAsync(ct);

        var page = await _repo.GetPageAsync(RequestedSlug, ct);
        if (page is null)
        {
            if (IsEditor)
                return Redirect($"/wiki/p/{RequestedSlug}/edit");
            return NotFound();
        }

        if (!page.IsPublic && !CanViewPrivate)
            return NotFound();

        WikiPageItem = page;
        ActiveSlug = page.Slug;
        var slugs = new HashSet<string>(SidebarPages.Select(p => p.Slug), StringComparer.OrdinalIgnoreCase);
        RenderedHtml = _markdown.RenderToSafeHtml(page.Content, slugs);
        Attachments = await _repo.ListAttachmentsForPageAsync(page.Slug, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(string slug, CancellationToken ct)
    {
        if (!IsEditor) return Unauthorized();
        var normalized = SlugNormalizer.Normalize(slug);
        await _repo.DeletePageAsync(normalized, CurrentUserEmail, ct);
        SearchIndex.Remove(normalized);
        return Redirect("/wiki");
    }
}
