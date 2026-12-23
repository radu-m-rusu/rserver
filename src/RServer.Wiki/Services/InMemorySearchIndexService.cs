using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Wiki.Services;

public sealed partial class InMemorySearchIndexService : ISearchIndexService
{
    private readonly IWikiRepository _repository;
    private readonly IMarkdownService _markdown;
    private readonly ConcurrentDictionary<string, IndexedEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _hydrateLock = new(1, 1);
    private DateTimeOffset _lastHydrated = DateTimeOffset.MinValue;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);

    public InMemorySearchIndexService(IWikiRepository repository, IMarkdownService markdown)
    {
        _repository = repository;
        _markdown = markdown;
    }

    public async Task EnsureHydratedAsync(CancellationToken ct = default)
    {
        if (DateTimeOffset.UtcNow - _lastHydrated < RefreshInterval && !_entries.IsEmpty)
            return;

        await _hydrateLock.WaitAsync(ct);
        try
        {
            if (DateTimeOffset.UtcNow - _lastHydrated < RefreshInterval && !_entries.IsEmpty)
                return;

            var pages = await _repository.ListPagesAsync(includePrivate: true, ct);
            var activeSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var page in pages)
            {
                if (page.IsDeleted) continue;
                activeSlugs.Add(page.Slug);
                _entries[page.Slug] = BuildEntry(page);
            }

            foreach (var key in _entries.Keys)
            {
                if (!activeSlugs.Contains(key))
                    _entries.TryRemove(key, out _);
            }

            _lastHydrated = DateTimeOffset.UtcNow;
        }
        finally
        {
            _hydrateLock.Release();
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        _lastHydrated = DateTimeOffset.MinValue;
        await EnsureHydratedAsync(ct);
    }

    public void Upsert(WikiPage page)
    {
        if (page.IsDeleted)
        {
            _entries.TryRemove(page.Slug, out _);
            return;
        }

        _entries[page.Slug] = BuildEntry(page);
        if (_lastHydrated == DateTimeOffset.MinValue)
            _lastHydrated = DateTimeOffset.UtcNow;
    }

    public void Remove(string slug) => _entries.TryRemove(slug, out _);

    public async Task<IReadOnlyList<WikiPage>> ListCachedPagesAsync(bool includePrivate, CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);
        return _entries.Values
            .Where(e => includePrivate || e.Page.IsPublic)
            .Select(e => e.Page)
            .OrderByDescending(p => string.Equals(p.Slug, "home", StringComparison.OrdinalIgnoreCase))
            .ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, bool includePrivate, int limit = 25, CancellationToken ct = default)
    {
        await EnsureHydratedAsync(ct);

        var cleaned = (query ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
            return [];

        var terms = cleaned
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => t.ToLowerInvariant())
            .Distinct()
            .ToList();

        var lowerPhrase = cleaned.ToLowerInvariant();
        var hits = new List<SearchHit>();

        foreach (var entry in _entries.Values)
        {
            // Strict visibility gate before any scoring or snippet extraction
            if (!includePrivate && !entry.Page.IsPublic)
                continue;

            var score = 0;
            if (entry.LowerTitle == lowerPhrase)
                score += 120;
            else if (entry.LowerTitle.Contains(lowerPhrase, StringComparison.Ordinal))
                score += 70;

            if (entry.LowerBody.Contains(lowerPhrase, StringComparison.Ordinal))
                score += 25;

            var matchedTerms = 0;
            foreach (var term in terms)
            {
                var termMatched = false;
                if (entry.LowerTitle.Contains(term, StringComparison.Ordinal))
                {
                    score += 40;
                    termMatched = true;
                }
                if (entry.LowerSlug.Contains(term, StringComparison.Ordinal))
                {
                    score += 25;
                    termMatched = true;
                }
                if (entry.LowerTags.Any(t => t.Contains(term, StringComparison.Ordinal)))
                {
                    score += 30;
                    termMatched = true;
                }
                if (entry.LowerHeadings.Contains(term, StringComparison.Ordinal))
                {
                    score += 20;
                    termMatched = true;
                }
                if (entry.LowerBody.Contains(term, StringComparison.Ordinal))
                {
                    score += 10;
                    termMatched = true;
                }

                if (termMatched) matchedTerms++;
            }

            if (score <= 0 || matchedTerms == 0)
                continue;

            if (matchedTerms == terms.Count && terms.Count > 1)
                score += 30;

            var snippetHtml = BuildHighlightedSnippet(entry.PlainBody, terms);
            hits.Add(new SearchHit(
                entry.Page.Slug,
                entry.Page.Title,
                entry.Page.IsPublic,
                entry.Page.Tags,
                snippetHtml,
                entry.Page.UpdatedAt,
                score));
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenByDescending(h => h.UpdatedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .ToList();
    }

    private IndexedEntry BuildEntry(WikiPage page)
    {
        var plainBody = _markdown.ExtractPlainText(page.Content);
        var headings = string.Join(" ", HeadingRegex().Matches(page.Content ?? string.Empty).Select(m => m.Groups[1].Value));
        return new IndexedEntry(
            page,
            page.Title.ToLowerInvariant(),
            page.Slug.ToLowerInvariant(),
            page.Tags.Select(t => t.ToLowerInvariant()).ToList(),
            headings.ToLowerInvariant(),
            plainBody,
            plainBody.ToLowerInvariant());
    }

    private static string BuildHighlightedSnippet(string plainBody, List<string> terms)
    {
        if (string.IsNullOrWhiteSpace(plainBody))
            return string.Empty;

        var lower = plainBody.ToLowerInvariant();
        var bestPos = -1;
        foreach (var term in terms)
        {
            var idx = lower.IndexOf(term, StringComparison.Ordinal);
            if (idx >= 0 && (bestPos < 0 || idx < bestPos))
                bestPos = idx;
        }

        const int radius = 85;
        var start = bestPos > radius ? bestPos - radius : 0;
        var len = Math.Min(plainBody.Length - start, radius * 2 + 20);
        var slice = plainBody.Substring(start, len).Trim();

        var prefix = start > 0 ? "..." : string.Empty;
        var suffix = start + len < plainBody.Length ? "..." : string.Empty;
        var encoded = WebUtility.HtmlEncode(prefix + slice + suffix);

        // Safely highlight matched terms on already HTML-encoded text
        foreach (var term in terms.OrderByDescending(t => t.Length))
        {
            if (term.Length < 2) continue;
            var pattern = Regex.Escape(WebUtility.HtmlEncode(term));
            encoded = Regex.Replace(encoded, pattern, m => $"<mark>{m.Value}</mark>", RegexOptions.IgnoreCase);
        }

        return encoded;
    }

    private sealed record IndexedEntry(
        WikiPage Page,
        string LowerTitle,
        string LowerSlug,
        List<string> LowerTags,
        string LowerHeadings,
        string PlainBody,
        string LowerBody);

    [GeneratedRegex(@"^#{1,6}\s+(.+)$", RegexOptions.Multiline | RegexOptions.Compiled)]
    private static partial Regex HeadingRegex();
}
