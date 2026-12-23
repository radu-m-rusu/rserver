using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Web.Pages;

public sealed class SearchModel : WikiPageModelBase
{
    public SearchModel(ISearchIndexService searchIndex)
        : base(searchIndex)
    {
    }

    public string Query { get; private set; } = string.Empty;
    public IReadOnlyList<SearchHit> Results { get; private set; } = [];

    public async Task OnGetAsync(string? q, CancellationToken ct)
    {
        Query = (q ?? string.Empty).Trim();
        await LoadSidebarAsync(ct);

        if (!string.IsNullOrWhiteSpace(Query))
        {
            Results = await SearchIndex.SearchAsync(Query, includePrivate: CanViewPrivate, limit: 50, ct);
        }
    }
}
