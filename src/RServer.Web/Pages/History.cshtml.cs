using Microsoft.AspNetCore.Mvc;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;

namespace RServer.Web.Pages;

public sealed class HistoryModel : WikiPageModelBase
{
    private readonly IWikiRepository _repo;

    public HistoryModel(IWikiRepository repo, ISearchIndexService searchIndex)
        : base(searchIndex)
    {
        _repo = repo;
    }

    public WikiPage? WikiPageItem { get; private set; }
    public IReadOnlyList<WikiRevision> Revisions { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(string slug, CancellationToken ct)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        await LoadSidebarAsync(ct);

        var page = await _repo.GetPageAsync(normalized, ct);
        if (page is null || (!page.IsPublic && !CanViewPrivate))
            return NotFound();

        WikiPageItem = page;
        ActiveSlug = page.Slug;
        // Private-era revision protection: anonymous readers only see revisions where IsPublic == true
        Revisions = await _repo.ListRevisionsAsync(page.Slug, includePrivateRevisions: CanViewPrivate, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRestoreAsync(string slug, int version, CancellationToken ct)
    {
        if (!IsEditor) return Unauthorized();
        var normalized = SlugNormalizer.Normalize(slug);
        var restored = await _repo.RestoreRevisionAsync(normalized, version, User.GetUid(), User.GetEmail(), ct);
        if (restored is null) return NotFound();

        SearchIndex.Upsert(restored);
        return string.Equals(restored.Slug, "home", StringComparison.OrdinalIgnoreCase)
            ? Redirect("/wiki")
            : Redirect($"/wiki/p/{restored.Slug}");
    }
}
