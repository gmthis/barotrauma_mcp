namespace BarotraumaMcp.Core.Submarine;

/// <summary>
/// Pure-logic waypoint and spawnpoint filtering/pagination helper for sub_get_waypoints.
/// </summary>
public static class WayPointQueryFilter
{
    public const int MinLimit = 1;
    public const int MaxLimit = 500;

    public sealed record WayPointRecord(
        ushort Id,
        string SpawnType,
        bool IsSpawnPoint,
        Point2Dto Position,
        ushort? HullId,
        ushort[] LinkedWaypointIds,
        ushort? ConnectedGapId,
        ushort? ConnectedDoorItemId,
        ushort? LadderItemId,
        ushort? StairStructureId,
        string? AssignedJob,
        string? IdCardDesc,
        string[] IdCardTags,
        string[] Tags,
        bool IsTraversable,
        bool IsSelected);

    public sealed record Criteria(
        IReadOnlySet<string>? SpawnTypes = null,
        IReadOnlySet<ushort>? HullIds = null,
        BoundsFilter? Bounds = null,
        bool OnlySpawnPoints = false,
        bool OnlyPathWaypoints = false,
        bool OnlyDisconnected = false,
        bool OnlySelected = false,
        int Offset = 0,
        int Limit = 200);

    public sealed record Result(
        int TotalMatched,
        int Offset,
        int Limit,
        bool Truncated,
        List<WayPointRecord> WayPoints);

    public static Result Execute(IReadOnlyList<WayPointRecord> all, Criteria criteria)
    {
        var offset = Math.Max(0, criteria.Offset);
        var limit = Math.Clamp(criteria.Limit, MinLimit, MaxLimit);

        var typeSet = criteria.SpawnTypes is null || criteria.SpawnTypes.Count == 0
            ? null
            : criteria.SpawnTypes is HashSet<string> hs && ReferenceEquals(hs.Comparer, StringComparer.OrdinalIgnoreCase)
                ? hs
                : new HashSet<string>(criteria.SpawnTypes, StringComparer.OrdinalIgnoreCase);

        var matched = new List<WayPointRecord>();
        var isAlreadySorted = true;
        ushort prevId = 0;
        for (var i = 0; i < all.Count; i++)
        {
            var wp = all[i];

            if (criteria.OnlySelected && !wp.IsSelected) continue;
            if (criteria.OnlySpawnPoints && !wp.IsSpawnPoint) continue;
            if (criteria.OnlyPathWaypoints && wp.IsSpawnPoint) continue;
            if (criteria.OnlyDisconnected && wp.LinkedWaypointIds.Length > 0) continue;

            if (typeSet is not null && !typeSet.Contains(wp.SpawnType))
            {
                continue;
            }

            if (criteria.HullIds is { Count: > 0 } &&
                (!wp.HullId.HasValue || !criteria.HullIds.Contains(wp.HullId.Value)))
            {
                continue;
            }

            if (criteria.Bounds is not null && !criteria.Bounds.Contains(wp.Position.X, wp.Position.Y))
            {
                continue;
            }

            if (matched.Count > 0 && wp.Id < prevId)
            {
                isAlreadySorted = false;
            }
            prevId = wp.Id;
            matched.Add(wp);
        }

        if (!isAlreadySorted)
        {
            matched.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        }

        var totalMatched = matched.Count;
        var page = offset >= totalMatched
            ? new List<WayPointRecord>()
            : matched.GetRange(offset, Math.Min(limit, totalMatched - offset));
        var truncated = offset + page.Count < totalMatched;

        return new Result(totalMatched, offset, limit, truncated, page);
    }
}
