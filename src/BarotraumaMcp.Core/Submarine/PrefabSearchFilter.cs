namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure, engine-independent prefab catalog search and pagination logic
/// supporting both ItemPrefabs and StructurePrefabs with coarse/standard/detailed detail levels.
/// </summary>
public static class PrefabSearchFilter
{
    public const int MaxCoarseLimit = 500;
    public const int MaxStandardLimit = 200;
    public const int MaxDetailedLimit = 50;

    public sealed record PrefabSummary(
        string PrefabId,
        string Name,
        string OriginalName,
        string Category,
        string[] Tags,
        string[] Aliases,
        float Width,
        float Height,
        float Scale,
        bool Linkable,
        bool HideInMenus,
        bool HideInEditors,
        bool IsModded,
        bool HasConnectionPanel,
        string EntityType = "item",
        bool HasBody = false,
        float BodyWidth = 0f,
        float BodyHeight = 0f,
        float BodyRadius = 0f,
        string? BodyShape = null,
        Corners4Dto? CollisionCorners = null);

    public sealed record Criteria(
        string? Query = null,
        IReadOnlySet<string>? Categories = null,
        IReadOnlySet<string>? TagsAny = null,
        bool IncludeHidden = false,
        bool OnlyWireable = false,
        int Offset = 0,
        int Limit = 50,
        string EntityType = "item",
        string DetailLevel = "standard");

    public sealed record Result(
        int TotalMatched,
        int Offset,
        int Limit,
        bool Truncated,
        List<PrefabSummary> Prefabs);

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
            "detailed" => 15,
            _ => 50
        };
    }

    public static Result Execute(IReadOnlyList<PrefabSummary> allPrefabs, Criteria criteria)
    {
        var query = string.IsNullOrWhiteSpace(criteria.Query) ? null : criteria.Query.Trim();
        var entityType = string.IsNullOrWhiteSpace(criteria.EntityType) ? "item" : criteria.EntityType.Trim().ToLowerInvariant();
        var maxLimit = GetMaxLimitForDetailLevel(criteria.DetailLevel);
        var offset = Math.Max(0, criteria.Offset);
        var limit = Math.Clamp(criteria.Limit, 1, maxLimit);

        var matched = new List<PrefabSummary>();
        for (var i = 0; i < allPrefabs.Count; i++)
        {
            var p = allPrefabs[i];

            if (entityType != "all" && !string.Equals(p.EntityType, entityType, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!criteria.IncludeHidden && (p.HideInEditors || p.HideInMenus))
            {
                continue;
            }

            if (criteria.OnlyWireable && !p.HasConnectionPanel)
            {
                continue;
            }

            if (criteria.Categories is { Count: > 0 } && !MatchesAnyCategory(p.Category, criteria.Categories))
            {
                continue;
            }

            if (criteria.TagsAny is { Count: > 0 } && !MatchesAnyTag(p.Tags, criteria.TagsAny))
            {
                continue;
            }

            if (query is not null && !MatchesQuery(p, query))
            {
                continue;
            }

            matched.Add(p);
        }

        // Pre-compute match rank once per matched prefab to avoid O(M log M) repeated string comparisons during Sort
        var totalMatched = matched.Count;
        List<PrefabSummary> ordered;
        if (query is not null && totalMatched > 1)
        {
            var ranked = new (byte Rank, PrefabSummary Item)[totalMatched];
            for (var i = 0; i < totalMatched; i++)
            {
                var p = matched[i];
                ranked[i] = ((byte)ComputeMatchRank(p, query), p);
            }

            Array.Sort(ranked, static (a, b) =>
            {
                var cmp = a.Rank.CompareTo(b.Rank);
                if (cmp != 0)
                {
                    return cmp;
                }

                var idCmp = string.Compare(a.Item.PrefabId, b.Item.PrefabId, StringComparison.OrdinalIgnoreCase);
                return idCmp != 0 ? idCmp : string.Compare(a.Item.EntityType, b.Item.EntityType, StringComparison.OrdinalIgnoreCase);
            });

            ordered = new List<PrefabSummary>(totalMatched);
            for (var i = 0; i < totalMatched; i++)
            {
                ordered.Add(ranked[i].Item);
            }
        }
        else
        {
            matched.Sort(static (a, b) =>
            {
                var idCmp = string.Compare(a.PrefabId, b.PrefabId, StringComparison.OrdinalIgnoreCase);
                return idCmp != 0 ? idCmp : string.Compare(a.EntityType, b.EntityType, StringComparison.OrdinalIgnoreCase);
            });
            ordered = matched;
        }

        var page = offset >= totalMatched
            ? new List<PrefabSummary>()
            : ordered.GetRange(offset, Math.Min(limit, totalMatched - offset));
        var truncated = offset + page.Count < totalMatched;

        return new Result(totalMatched, offset, limit, truncated, page);
    }

    private static bool MatchesAnyCategory(string categoryFlags, IReadOnlySet<string> wanted)
    {
        if (string.IsNullOrWhiteSpace(categoryFlags))
        {
            return false;
        }

        if (wanted.Contains(categoryFlags))
        {
            return true;
        }

        // MapEntityCategory is a [Flags] enum formatted as "Electrical, Machine"
        var span = categoryFlags.AsSpan();
        while (!span.IsEmpty)
        {
            var comma = span.IndexOf(',');
            ReadOnlySpan<char> part;
            if (comma < 0)
            {
                part = span.Trim();
                span = ReadOnlySpan<char>.Empty;
            }
            else
            {
                part = span.Slice(0, comma).Trim();
                span = span.Slice(comma + 1);
            }

            if (part.IsEmpty)
            {
                continue;
            }

            foreach (var candidate in wanted)
            {
                if (part.Equals(candidate.AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool MatchesAnyTag(string[] tags, IReadOnlySet<string> wanted)
    {
        for (var i = 0; i < tags.Length; i++)
        {
            if (wanted.Contains(tags[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesQuery(PrefabSummary p, string query)
    {
        if (p.PrefabId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            p.OriginalName.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        for (var i = 0; i < p.Aliases.Length; i++)
        {
            if (p.Aliases[i].Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        for (var i = 0; i < p.Tags.Length; i++)
        {
            if (p.Tags[i].Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int ComputeMatchRank(PrefabSummary p, string query)
    {
        if (string.Equals(p.PrefabId, query, StringComparison.OrdinalIgnoreCase)) return 0;
        if (p.PrefabId.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 1;
        if (string.Equals(p.Name, query, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.OriginalName, query, StringComparison.OrdinalIgnoreCase)) return 2;
        if (p.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ||
            p.OriginalName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) return 3;
        return 4;
    }
}
