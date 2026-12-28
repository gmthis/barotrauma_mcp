using System.Text.Json.Serialization;

namespace BarotraumaMcp.Core.Submarine;

public sealed record ItemSummaryRecord(
    ushort Id,
    string Name,
    string PrefabId,
    ushort? HullId,
    Point2Dto Position,
    ushort? ContainerItemId,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Components,
    bool IsSelected,
    bool IsWire,
    bool IsContained,
    Size2Dto? Size = null,
    Corners4Dto? CollisionCorners = null,
    string? CollisionSource = null);

public sealed record ItemSummaryDto(
    [property: JsonPropertyName("id")] ushort Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("prefabId")] string PrefabId,
    [property: JsonPropertyName("hullId")] ushort? HullId,
    [property: JsonPropertyName("position")] Point2Dto Position,
    [property: JsonPropertyName("size")] Size2Dto Size,
    [property: JsonPropertyName("collisionCorners")] Corners4Dto CollisionCorners,
    [property: JsonPropertyName("containerItemId")] ushort? ContainerItemId,
    [property: JsonPropertyName("tags")] IReadOnlyList<string> Tags,
    [property: JsonPropertyName("components")] IReadOnlyList<string> Components,
    [property: JsonPropertyName("isSelected")] bool IsSelected);

public sealed record ItemQueryCriteria(
    string? NameContains = null,
    IReadOnlySet<string>? PrefabIds = null,
    IReadOnlySet<string>? TagsAny = null,
    IReadOnlySet<string>? ComponentTypes = null,
    IReadOnlySet<ushort>? HullIds = null,
    BoundsFilter? Bounds = null,
    bool OnlySelected = false,
    bool ExcludeWires = true,
    bool ExcludeContained = false,
    int Offset = 0,
    int Limit = 100,
    string DetailLevel = "standard");

public sealed record ItemQueryResult(
    [property: JsonPropertyName("totalMatched")] int TotalMatched,
    [property: JsonPropertyName("offset")] int Offset,
    [property: JsonPropertyName("limit")] int Limit,
    [property: JsonPropertyName("truncated")] bool Truncated,
    [property: JsonPropertyName("items")] IReadOnlyList<ItemSummaryDto> Items);

public sealed record ItemMatchPage(
    int TotalMatched,
    int Offset,
    int Limit,
    bool Truncated,
    IReadOnlyList<ItemSummaryRecord> Items);

/// <summary>
/// Pure-logic item filtering and pagination helper for sub_query_items.
/// Supports coarse (high-volume up to 500), standard (up to 300), and detailed (up to 50) detail levels.
/// </summary>
public static class ItemQueryFilter
{
    public const int MinLimit = 1;
    public const int MaxLimit = 300;
    public const int MaxCoarseLimit = 500;
    public const int MaxDetailedLimit = 50;

    public static int GetMaxLimitForDetailLevel(string? detailLevel)
    {
        return detailLevel?.Trim().ToLowerInvariant() switch
        {
            "coarse" => MaxCoarseLimit,
            "detailed" => MaxDetailedLimit,
            _ => MaxLimit
        };
    }

    public static int GetDefaultLimitForDetailLevel(string? detailLevel)
    {
        return detailLevel?.Trim().ToLowerInvariant() switch
        {
            "coarse" => 200,
            "detailed" => 20,
            _ => 100
        };
    }

    public static ItemMatchPage ExecuteRecords(
        IReadOnlyList<ItemSummaryRecord> allItems,
        ItemQueryCriteria criteria)
    {
        var maxAllowed = GetMaxLimitForDetailLevel(criteria.DetailLevel);
        var offset = Math.Max(0, criteria.Offset);
        var limit = Math.Clamp(criteria.Limit, MinLimit, maxAllowed);

        var prefabSet = ToIgnoreCaseSet(criteria.PrefabIds);
        var tagsSet = ToIgnoreCaseSet(criteria.TagsAny);
        var compSet = ToIgnoreCaseSet(criteria.ComponentTypes);
        var nameContains = string.IsNullOrWhiteSpace(criteria.NameContains)
            ? null
            : criteria.NameContains.Trim();

        var matched = new List<ItemSummaryRecord>();
        var isAlreadySorted = true;
        ushort prevId = 0;
        for (var i = 0; i < allItems.Count; i++)
        {
            var item = allItems[i];

            if (criteria.ExcludeWires && item.IsWire) continue;
            if (criteria.ExcludeContained && item.IsContained) continue;
            if (criteria.OnlySelected && !item.IsSelected) continue;

            if (nameContains is not null &&
                !item.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase) &&
                !item.PrefabId.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (prefabSet is not null && !prefabSet.Contains(item.PrefabId))
            {
                continue;
            }

            if (tagsSet is not null && !AnyMatches(item.Tags, tagsSet))
            {
                continue;
            }

            if (compSet is not null && !AnyMatches(item.Components, compSet))
            {
                continue;
            }

            if (criteria.HullIds is { Count: > 0 } &&
                (!item.HullId.HasValue || !criteria.HullIds.Contains(item.HullId.Value)))
            {
                continue;
            }

            if (criteria.Bounds is not null && !criteria.Bounds.Contains(item.Position.X, item.Position.Y))
            {
                continue;
            }

            if (matched.Count > 0 && item.Id < prevId)
            {
                isAlreadySorted = false;
            }
            prevId = item.Id;
            matched.Add(item);
        }

        if (!isAlreadySorted)
        {
            matched.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        }

        var totalMatched = matched.Count;
        var pageItems = new List<ItemSummaryRecord>(Math.Min(limit, Math.Max(0, totalMatched - offset)));
        var end = Math.Min(totalMatched, offset + limit);
        for (var i = offset; i < end; i++)
        {
            pageItems.Add(matched[i]);
        }

        var truncated = offset + pageItems.Count < totalMatched;
        return new ItemMatchPage(totalMatched, offset, limit, truncated, pageItems);
    }

    private static HashSet<string>? ToIgnoreCaseSet(IReadOnlySet<string>? source)
    {
        if (source is null || source.Count == 0)
        {
            return null;
        }
        if (source is HashSet<string> hs && ReferenceEquals(hs.Comparer, StringComparer.OrdinalIgnoreCase))
        {
            return hs;
        }
        return new HashSet<string>(source, StringComparer.OrdinalIgnoreCase);
    }

    public static ItemQueryResult Execute(
        IReadOnlyList<ItemSummaryRecord> allItems,
        ItemQueryCriteria criteria)
    {
        var page = ExecuteRecords(allItems, criteria);
        var dtos = new List<ItemSummaryDto>(page.Items.Count);
        for (var i = 0; i < page.Items.Count; i++)
        {
            var m = page.Items[i];
            var size = m.Size ?? new Size2Dto(0, 0);
            var corners = m.CollisionCorners ?? BaroGeometry.ComputeRotatedCorners(m.Position.X, m.Position.Y, size.Width, size.Height);
            dtos.Add(new ItemSummaryDto(
                Id: m.Id,
                Name: m.Name,
                PrefabId: m.PrefabId,
                HullId: m.HullId,
                Position: m.Position,
                Size: size,
                CollisionCorners: corners,
                ContainerItemId: m.ContainerItemId,
                Tags: m.Tags,
                Components: m.Components,
                IsSelected: m.IsSelected));
        }

        return new ItemQueryResult(page.TotalMatched, page.Offset, page.Limit, page.Truncated, dtos);
    }

    private static bool AnyMatches(IReadOnlyList<string> values, HashSet<string> targetSet)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (targetSet.Contains(values[i]))
            {
                return true;
            }
        }
        return false;
    }
}
