using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RServer.Web.Services;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;
using RServer.Wiki.Services;

namespace RServer.Web.Pages;

[Authorize(Policy = "WikiEditor")]
public sealed class EditPageModel : WikiPageModelBase
{
    private readonly IWikiRepository _repo;
    private readonly IMarkdownService _markdown;

    public EditPageModel(IWikiRepository repo, IMarkdownService markdown, ISearchIndexService searchIndex)
        : base(searchIndex)
    {
        _repo = repo;
        _markdown = markdown;
    }

    [BindProperty] public string SlugInput { get; set; } = string.Empty;
    [BindProperty] public string TitleInput { get; set; } = string.Empty;
    [BindProperty] public string ContentInput { get; set; } = string.Empty;
    [BindProperty] public bool IsPublicInput { get; set; } = true; // Checked by default!
    [BindProperty] public string TagsInput { get; set; } = string.Empty;
    [BindProperty] public string ChangeSummaryInput { get; set; } = string.Empty;
    [BindProperty] public int ExpectedVersion { get; set; } = 0;

    public bool IsNewPage { get; private set; }
    public string? ErrorMessage { get; private set; }
    public string InitialPreviewHtml { get; private set; } = string.Empty;
    public IReadOnlyList<WikiAttachment> Attachments { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(string? slug, CancellationToken ct)
    {
        await LoadSidebarAsync(ct);

        if (string.IsNullOrWhiteSpace(slug))
        {
            IsNewPage = true;
            IsPublicInput = true; // Public checkbox checked by default
            ExpectedVersion = 0;
            return Page();
        }

        var normalized = SlugNormalizer.Normalize(slug);
        SlugInput = normalized;
        ActiveSlug = normalized;

        var existing = await _repo.GetPageAsync(normalized, ct);
        if (existing is null)
        {
            IsNewPage = true;
            TitleInput = string.Equals(normalized, "home", StringComparison.OrdinalIgnoreCase)
                ? "Home"
                : ToTitleCase(normalized);
            IsPublicInput = true; // Public checkbox checked by default
            ExpectedVersion = 0;
            return Page();
        }

        IsNewPage = false;
        TitleInput = existing.Title;
        ContentInput = existing.Content;
        IsPublicInput = existing.IsPublic;
        TagsInput = string.Join(", ", existing.Tags);
        ExpectedVersion = existing.CurrentVersion;
        InitialPreviewHtml = _markdown.RenderToSafeHtml(existing.Content);
        Attachments = await _repo.ListAttachmentsForPageAsync(normalized, ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? slug, CancellationToken ct)
    {
        await LoadSidebarAsync(ct);

        var targetSlug = !string.IsNullOrWhiteSpace(slug)
            ? SlugNormalizer.Normalize(slug)
            : SlugNormalizer.Normalize(string.IsNullOrWhiteSpace(SlugInput) ? TitleInput : SlugInput);

        if (string.IsNullOrWhiteSpace(TitleInput))
        {
            ErrorMessage = "Page title is required.";
            SlugInput = targetSlug;
            return Page();
        }

        if (!SlugNormalizer.IsValid(targetSlug))
        {
            ErrorMessage = "Slug must contain letters or numbers.";
            return Page();
        }

        if (System.Text.Encoding.UTF8.GetByteCount(ContentInput ?? string.Empty) > 512 * 1024)
        {
            ErrorMessage = "Page Markdown content exceeds the 512 KiB limit.";
            SlugInput = targetSlug;
            return Page();
        }

        var tags = SlugNormalizer.NormalizeTags(TagsInput);
        var result = await _repo.SavePageAsync(new SavePageRequest(
            targetSlug,
            TitleInput.Trim(),
            ContentInput ?? string.Empty,
            IsPublicInput,
            tags,
            ChangeSummaryInput ?? string.Empty,
            ExpectedVersion,
            User.GetUid(),
            User.GetEmail()), ct);

        if (result.IsConflict)
        {
            ErrorMessage = $"Conflict detected: this page was updated to v{result.ActualVersion} in another session. Please review and save again.";
            ExpectedVersion = result.ActualVersion;
            SlugInput = targetSlug;
            InitialPreviewHtml = _markdown.RenderToSafeHtml(ContentInput ?? string.Empty);
            Attachments = await _repo.ListAttachmentsForPageAsync(targetSlug, ct);
            return Page();
        }

        SearchIndex.Upsert(result.Page);
        return string.Equals(result.Page.Slug, "home", StringComparison.OrdinalIgnoreCase)
            ? Redirect("/wiki")
            : Redirect($"/wiki/p/{result.Page.Slug}");
    }

    private static string ToTitleCase(string slug) =>
        string.Join(' ', slug.Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
}
