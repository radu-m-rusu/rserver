using DiffPlex;
using DiffPlex.DiffBuilder;
using DiffPlex.DiffBuilder.Model;
using RServer.Wiki.Abstractions;
using RServer.Wiki.Models;

namespace RServer.Wiki.Services;

public sealed class DiffPlexDiffService : IDiffService
{
    public DiffResult ComputeDiff(string slug, WikiRevision from, WikiRevision to, string mode = "split")
    {
        var normalizedMode = string.Equals(mode, "unified", StringComparison.OrdinalIgnoreCase)
            ? "unified"
            : "split";

        var differ = new Differ();
        var sbsModel = new SideBySideDiffBuilder(differ).BuildDiffModel(from.Content ?? string.Empty, to.Content ?? string.Empty, ignoreWhitespace: false);
        var inlineModel = new InlineDiffBuilder(differ).BuildDiffModel(from.Content ?? string.Empty, to.Content ?? string.Empty, ignoreWhitespace: false);

        var sideBySideRows = new List<SideBySideDiffRow>();
        var maxLines = Math.Max(sbsModel.OldText.Lines.Count, sbsModel.NewText.Lines.Count);
        for (var i = 0; i < maxLines; i++)
        {
            var oldLine = i < sbsModel.OldText.Lines.Count ? sbsModel.OldText.Lines[i] : null;
            var newLine = i < sbsModel.NewText.Lines.Count ? sbsModel.NewText.Lines[i] : null;

            sideBySideRows.Add(new SideBySideDiffRow(
                oldLine?.Position,
                MapChangeType(oldLine?.Type ?? ChangeType.Imaginary),
                BuildSegments(oldLine),
                newLine?.Position,
                MapChangeType(newLine?.Type ?? ChangeType.Imaginary),
                BuildSegments(newLine)));
        }

        var unifiedRows = new List<UnifiedDiffRow>();
        var added = 0;
        var removed = 0;
        foreach (var line in inlineModel.Lines)
        {
            var changeType = MapChangeType(line.Type);
            if (line.Type == ChangeType.Inserted) added++;
            if (line.Type == ChangeType.Deleted) removed++;
            unifiedRows.Add(new UnifiedDiffRow(line.Position, changeType, line.Text ?? string.Empty));
        }

        var titleChanged = !string.Equals(from.Title, to.Title, StringComparison.Ordinal);
        var visibilityChanged = from.IsPublic != to.IsPublic;
        var fromTags = string.Join(",", from.Tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
        var toTags = string.Join(",", to.Tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase));
        var tagsChanged = !string.Equals(fromTags, toTags, StringComparison.OrdinalIgnoreCase);

        return new DiffResult(
            slug,
            from,
            to,
            titleChanged,
            visibilityChanged,
            tagsChanged,
            normalizedMode,
            sideBySideRows,
            unifiedRows,
            added,
            removed);
    }

    private static List<DiffPieceSegment> BuildSegments(DiffPiece? piece)
    {
        if (piece is null)
            return [];

        if (piece.SubPieces is { Count: > 0 })
        {
            return piece.SubPieces
                .Select(sp => new DiffPieceSegment(sp.Text ?? string.Empty, MapChangeType(sp.Type)))
                .ToList();
        }

        return [new DiffPieceSegment(piece.Text ?? string.Empty, MapChangeType(piece.Type))];
    }

    private static string MapChangeType(ChangeType type) => type switch
    {
        ChangeType.Inserted => "inserted",
        ChangeType.Deleted => "deleted",
        ChangeType.Modified => "modified",
        ChangeType.Imaginary => "imaginary",
        _ => "unchanged"
    };
}
