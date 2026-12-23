using System.Text;
using System.Text.RegularExpressions;

namespace RServer.Wiki.Services;

public static partial class SlugNormalizer
{
    private static readonly Regex ValidSlugRegex = MyValidSlugRegex();
    private static readonly Regex UnsafeFileCharsRegex = MyUnsafeFileCharsRegex();

    public static string Normalize(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return "untitled";

        var trimmed = input.Trim().ToLowerInvariant();
        var sb = new StringBuilder(trimmed.Length);
        var lastWasHyphen = false;

        foreach (var ch in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastWasHyphen = false;
            }
            else if (ch is ' ' or '-' or '_' or '/' or '.')
            {
                if (sb.Length > 0 && !lastWasHyphen)
                {
                    sb.Append('-');
                    lastWasHyphen = true;
                }
            }
        }

        var result = sb.ToString().Trim('-');
        if (result.Length > 120)
            result = result[..120].Trim('-');

        return string.IsNullOrEmpty(result) ? "untitled" : result;
    }

    public static bool IsValid(string slug) =>
        !string.IsNullOrWhiteSpace(slug) && slug.Length <= 120 && ValidSlugRegex.IsMatch(slug);

    public static List<string> NormalizeTags(string? csvOrSpaceTags)
    {
        if (string.IsNullOrWhiteSpace(csvOrSpaceTags))
            return [];

        return csvOrSpaceTags
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => Normalize(t))
            .Where(t => t != "untitled" && t.Length <= 40)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();
    }

    public static string SanitizeFileName(string fileName)
    {
        var baseName = Path.GetFileName(fileName ?? "file");
        if (string.IsNullOrWhiteSpace(baseName))
            return "file";

        var cleaned = UnsafeFileCharsRegex.Replace(baseName, "_").Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned))
            cleaned = "file";
        if (cleaned.Length > 140)
            cleaned = cleaned[..140];
        return cleaned;
    }

    public static bool IsSafeRasterImage(string contentType, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return contentType.ToLowerInvariant() switch
        {
            "image/png" or "image/jpeg" or "image/jpg" or "image/webp" or "image/gif" =>
                ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif",
            _ => false
        };
    }

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.Compiled)]
    private static partial Regex MyValidSlugRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9._\- ]+", RegexOptions.Compiled)]
    private static partial Regex MyUnsafeFileCharsRegex();
}
