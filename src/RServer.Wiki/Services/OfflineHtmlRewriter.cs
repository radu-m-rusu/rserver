using System.Text.RegularExpressions;

namespace RServer.Wiki.Services;

public static partial class OfflineHtmlRewriter
{
    public static string RewriteForOffline(
        string html,
        bool isRootIndex,
        IReadOnlyDictionary<string, string> attachmentFileMap,
        IReadOnlySet<string> includedSlugs)
    {
        if (string.IsNullOrEmpty(html))
            return string.Empty;

        var prefix = isRootIndex ? string.Empty : "../";
        var pagePrefix = isRootIndex ? "pages/" : string.Empty;

        // 1. Rewrite /wiki/files/{id} in src="..." or href="..."
        var rewritten = FileUrlRegex().Replace(html, m =>
        {
            var attr = m.Groups[1].Value;
            var quote = m.Groups[2].Value;
            var id = m.Groups[3].Value;
            if (attachmentFileMap.TryGetValue(id, out var relFileName))
                return $"{attr}={quote}{prefix}files/{relFileName}{quote}";
            return m.Value;
        });

        // 2. Rewrite /wiki/p/{slug}(#anchor)? in href="..."
        rewritten = PageUrlRegex().Replace(rewritten, m =>
        {
            var quote = m.Groups[1].Value;
            var slug = m.Groups[2].Value;
            var anchor = m.Groups[3].Value;
            if (includedSlugs.Contains(slug))
                return $"href={quote}{pagePrefix}{slug}.html{anchor}{quote}";
            return $"href={quote}#{quote} data-offline-missing={quote}{slug}{quote}";
        });

        // 3. Rewrite /wiki or /wiki/ homepage links
        rewritten = HomeUrlRegex().Replace(rewritten, m =>
        {
            var quote = m.Groups[1].Value;
            return $"href={quote}{prefix}index.html{quote}";
        });

        return rewritten;
    }

    public static HashSet<string> ExtractReferencedAttachmentIds(string html)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in FileUrlRegex().Matches(html ?? string.Empty))
        {
            if (m.Groups[3].Success)
                ids.Add(m.Groups[3].Value);
        }
        return ids;
    }

    [GeneratedRegex(@"(src|href)=([""'])/wiki/files/([a-zA-Z0-9_\-]+)\2", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex FileUrlRegex();

    [GeneratedRegex(@"href=([""'])/wiki/p/([a-z0-9\-]+)(#[^""']*)?\1", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex PageUrlRegex();

    [GeneratedRegex(@"href=([""'])/wiki/?\1", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex HomeUrlRegex();
}
