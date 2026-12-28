namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure-logic structure filtering and pagination helper for sub_query_structures.
/// </summary>
public static class StructureQueryFilter
{
    public const int MinLimit = 1;
    public const int MaxCoarseLimit = 500;
    public const int MaxStandardLimit = 200;
    public const int MaxDetailedLimit = 50;

    public sealed record StructureRecord(
        ushort Id,
        string Name,
        string PrefabId,
        Point2Dto Position,
        Size2Dto Size,
        BoundsDto Bounds,
        Corners4Dto CollisionCorners,
        bool HasBody,
        bool IsPlatform,
        bool IsHorizontal,
        bool IsSelected,
        IReadOnlyList<string> Tags);

    public sealed record Criteria(
        string? NameContains = null,
        IReadOnlySet<string>? PrefabIds = null,
        IReadOnlySet<string>? TagsAny = null,
        BoundsFilter? Bounds = null,
        bool? HasBody = null,
        bool? IsPlatform = null,
        bool? IsHorizontal = null,
        bool OnlySelected = false,
        int Offset = 0,
        int Limit = 100,
        string DetailLevel = "standard");

    public sealed record Result(
        int TotalMatched,
        int Offset,
        int Limit,
        bool Truncated,
        List<StructureRecord> Structures);

    public static int GetMaxLimitForDetailLevel(string? detailLevel)
    {
        return detailLevel?.Trim().ToLowerInvariant() switch
        {
            "coarse" => MaxCoarseLimit,
            "detailed" => MaxDetailedLimit,
            _ => MaxStandardLimit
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

    public static Result Execute(IReadOnlyList<StructureRecord> all, Criteria criteria)
    {
        var maxLimit = GetMaxLimitForDetailLevel(criteria.DetailLevel);
        var offset = Math.Max(0, criteria.Offset);
        var limit = Math.Clamp(criteria.Limit, MinLimit, maxLimit);

        var nameContains = string.IsNullOrWhiteSpace(criteria.NameContains) ? null : criteria.NameContains.Trim();
        var prefabSet = ToIgnoreCaseSet(criteria.PrefabIds);
        var tagsSet = ToIgnoreCaseSet(criteria.TagsAny);

        var matched = new List<StructureRecord>();
        var isAlreadySorted = true;
        ushort prevId = 0;
        for (var i = 0; i < all.Count; i++)
        {
            var s = all[i];

            if (criteria.OnlySelected && !s.IsSelected) continue;
            if (criteria.HasBody.HasValue && s.HasBody != criteria.HasBody.Value) continue;
            if (criteria.IsPlatform.HasValue && s.IsPlatform != criteria.IsPlatform.Value) continue;
            if (criteria.IsHorizontal.HasValue && s.IsHorizontal != criteria.IsHorizontal.Value) continue;

            if (nameContains is not null &&
                !s.Name.Contains(nameContains, StringComparison.OrdinalIgnoreCase) &&
                !s.PrefabId.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (prefabSet is not null && !prefabSet.Contains(s.PrefabId))
            {
                continue;
            }

            if (tagsSet is not null && !AnyMatches(s.Tags, tagsSet))
            {
                continue;
            }

            if (criteria.Bounds is not null && !criteria.Bounds.Contains(s.Position.X, s.Position.Y))
            {
                continue;
            }

            if (matched.Count > 0 && s.Id < prevId)
            {
                isAlreadySorted = false;
            }
            prevId = s.Id;
            matched.Add(s);
        }

        if (!isAlreadySorted)
        {
            matched.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        }

        var totalMatched = matched.Count;
        var page = offset >= totalMatched
            ? new List<StructureRecord>()
            : matched.GetRange(offset, Math.Min(limit, totalMatched - offset));
        var truncated = offset + page.Count < totalMatched;

        return new Result(totalMatched, offset, limit, truncated, page);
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
