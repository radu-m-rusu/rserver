using Microsoft.AspNetCore.Mvc;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;

namespace RServer.Web.Pages;

public sealed class DiffModel : WikiPageModelBase
{
    private readonly IWikiRepository _repo;
    private readonly IDiffService _diffService;

    public DiffModel(IWikiRepository repo, IDiffService diffService, ISearchIndexService searchIndex)
        : base(searchIndex)
    {
        _repo = repo;
        _diffService = diffService;
    }

    public WikiPage? WikiPageItem { get; private set; }
    public DiffResult? Diff { get; private set; }

    public async Task<IActionResult> OnGetAsync(string slug, int from, int to, string? mode, CancellationToken ct)
    {
        var normalized = SlugNormalizer.Normalize(slug);
        await LoadSidebarAsync(ct);

        var page = await _repo.GetPageAsync(normalized, ct);
        if (page is null || (!page.IsPublic && !CanViewPrivate))
            return NotFound();

        if (from <= 0) from = Math.Max(1, page.CurrentVersion - 1);
        if (to <= 0) to = page.CurrentVersion;

        var fromRev = await _repo.GetRevisionAsync(page.Slug, from, ct);
        var toRev = await _repo.GetRevisionAsync(page.Slug, to, ct);
        if (fromRev is null || toRev is null)
            return NotFound();

        // Private-era revision protection
        if (!CanViewPrivate && (!fromRev.IsPublic || !toRev.IsPublic))
            return NotFound();

        WikiPageItem = page;
        ActiveSlug = page.Slug;
        Diff = _diffService.ComputeDiff(page.Slug, fromRev, toRev, mode ?? "split");
        return Page();
    }

    public async Task<IActionResult> OnPostRestoreAsync(string slug, int version, CancellationToken ct)
    {
        if (!IsEditor) return Unauthorized();
        var normalized = SlugNormalizer.Normalize(slug);
        var restored = await _repo.RestoreRevisionAsync(normalized, version, User.GetUid(), User.GetEmail(), ct);
        if (restored is null) return NotFound();

        SearchIndex.Upsert(restored);
        return Redirect($"/wiki/p/{restored.Slug}");
    }
}
