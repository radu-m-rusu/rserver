using System.Net;
using System.Text.RegularExpressions;
using Ganss.Xss;
using Markdig;
using RServer.Wiki.Abstractions;

namespace RServer.Wiki.Services;

public sealed partial class MarkdigMarkdownService : IMarkdownService
{
    private readonly MarkdownPipeline _pipeline;
    private readonly HtmlSanitizer _sanitizer;

    public MarkdigMarkdownService()
    {
        _pipeline = new MarkdownPipelineBuilder()
            .UseAdvancedExtensions()
            .Build();

        _sanitizer = new HtmlSanitizer();
        _sanitizer.AllowedSchemes.Clear();
        _sanitizer.AllowedSchemes.Add("https");
        _sanitizer.AllowedSchemes.Add("http");
        _sanitizer.AllowedSchemes.Add("mailto");

        foreach (var tag in new[] { "details", "summary", "input", "mark", "kbd", "figure", "figcaption" })
            _sanitizer.AllowedTags.Add(tag);

        foreach (var attr in new[] { "class", "id", "type", "checked", "disabled", "loading", "data-wiki-missing" })
            _sanitizer.AllowedAttributes.Add(attr);

        _sanitizer.RemovingAttribute += (_, e) =>
        {
            // Keep relative /wiki/ links and anchors
            if ((e.Attribute.Name.Equals("href", StringComparison.OrdinalIgnoreCase) ||
                 e.Attribute.Name.Equals("src", StringComparison.OrdinalIgnoreCase)) &&
                (e.Attribute.Value.StartsWith('/') || e.Attribute.Value.StartsWith('#')))
            {
                e.Cancel = true;
            }
        };
    }

    public string RenderToSafeHtml(string markdown, IReadOnlySet<string>? existingSlugs = null)
    {
        if (string.IsNullOrEmpty(markdown))
            return string.Empty;

        var withWikiLinks = ExpandWikiLinks(markdown, existingSlugs);
        var rawHtml = Markdown.ToHtml(withWikiLinks, _pipeline);
        return _sanitizer.Sanitize(rawHtml);
    }

    public string ExtractPlainText(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
            return string.Empty;

        var plain = Markdown.ToPlainText(markdown, _pipeline);
        plain = MultiWhitespaceRegex().Replace(plain, " ").Trim();
        return plain;
    }

    public string BuildExcerpt(string markdown, int maxLength = 220)
    {
        var plain = ExtractPlainText(markdown);
        if (plain.Length <= maxLength)
            return plain;
        return plain[..maxLength].TrimEnd() + "...";
    }

    private static string ExpandWikiLinks(string markdown, IReadOnlySet<string>? existingSlugs)
    {
        // Replace [[Target]] or [[slug|Display Label]] outside fenced code blocks
        var segments = CodeFenceSplitRegex().Split(markdown);
        for (var i = 0; i < segments.Length; i++)
        {
            if (segments[i].StartsWith("```", StringComparison.Ordinal) || segments[i].StartsWith("~~~", StringComparison.Ordinal))
                continue;

            segments[i] = WikiLinkRegex().Replace(segments[i], match =>
            {
                var rawTarget = match.Groups[1].Value.Trim();
                var rawLabel = match.Groups[2].Success ? match.Groups[2].Value.Trim() : rawTarget;
                var slug = SlugNormalizer.Normalize(rawTarget);
                var encodedLabel = WebUtility.HtmlEncode(rawLabel);
                var missingAttr = existingSlugs is not null && !existingSlugs.Contains(slug)
                    ? " class=\"wikilink wikilink-missing\" data-wiki-missing=\"true\""
                    : " class=\"wikilink\"";
                return $"<a href=\"/wiki/p/{slug}\"{missingAttr}>{encodedLabel}</a>";
            });
        }

        return string.Concat(segments);
    }

    [GeneratedRegex(@"\[\[([^\]|]+)(?:\|([^\]]+))?\]\]", RegexOptions.Compiled)]
    private static partial Regex WikiLinkRegex();

    [GeneratedRegex(@"(```[\s\S]*?```|~~~[\s\S]*?~~~)", RegexOptions.Compiled)]
    private static partial Regex CodeFenceSplitRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex MultiWhitespaceRegex();
}
