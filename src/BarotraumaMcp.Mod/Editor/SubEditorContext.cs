using System.Collections.Concurrent;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Submarine;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Editor;

/// <summary>
/// Shared Submarine Editor helper providing consistent submarine resolution,
/// entity filtering, Y-up hull containment lookup, and Barotrauma value formatting.
/// Must only be invoked on the Barotrauma main thread.
/// </summary>
public static class SubEditorContext
{
    private static readonly ConcurrentDictionary<PropertyInfo, bool> ReadablePropertyCache = new();

    public static void ClearCaches()
    {
        ReadablePropertyCache.Clear();
    }
    public static bool TryGetActiveSubmarine(
        out Submarine? sub,
        out bool isSubEditor,
        out string? error,
        bool requireSubEditor = false)
    {
        isSubEditor = SubEditorScreen.IsSubEditor();
        sub = isSubEditor ? (SubEditorScreen.MainSub ?? Submarine.MainSub) : Submarine.MainSub;

        if (requireSubEditor && !isSubEditor)
        {
            error = "This operation requires the Submarine Editor to be active.";
            return false;
        }

        if (sub is null)
        {
            error = isSubEditor
                ? "Submarine Editor is active, but no submarine is currently loaded."
                : "No submarine is currently loaded. Please open a submarine in the Submarine Editor first.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Guard required by all write and editor-interaction tools:
    /// requires Submarine Editor active, a loaded MainSub, and no active save/load transition.
    /// </summary>
    public static bool TryGetEditableSubmarine(out Submarine? sub, out string? error)
    {
        if (!SubEditorScreen.IsSubEditor())
        {
            sub = null;
            error = "Write operations are only allowed while the Submarine Editor (SubEditorScreen) is active.";
            return false;
        }

        sub = SubEditorScreen.MainSub;
        if (sub is null)
        {
            error = "Submarine Editor is active, but no submarine (SubEditorScreen.MainSub) is currently loaded.";
            return false;
        }

        if (GameMain.Instance?.LoadingScreenOpen == true || SubEditorScreen.isAutoSaving || sub.Loading || Submarine.Unloading)
        {
            sub = null;
            error = "Submarine Editor is currently saving or loading. Please retry in a moment.";
            return false;
        }

        error = null;
        return true;
    }

    /// <summary>
    /// Stable per-instance key for the currently loaded submarine, ensuring undo entries
    /// never accidentally execute against a different or reloaded submarine instance.
    /// </summary>
    public static string GetSubmarineKey(Submarine sub)
    {
        var name = string.IsNullOrWhiteSpace(sub.Info?.Name) ? "unnamed" : sub.Info.Name;
        return $"{name}#{RuntimeHelpers.GetHashCode(sub):X8}";
    }

    /// <summary>
    /// Fast O(1) lookup for a single MapEntity on the given submarine via Barotrauma's native Entity ID table.
    /// Avoids scanning and sorting MapEntityList when only one or a few IDs are needed.
    /// </summary>
    public static MapEntity? FindEntityById(Submarine sub, ushort id)
    {
        if (Entity.FindEntityByID(id) is MapEntity found && BelongsToSubmarine(found, sub))
        {
            return found;
        }
        return null;
    }

    public static Item? FindItemById(Submarine sub, ushort id) =>
        FindEntityById(sub, id) as Item;

    public static Structure? FindStructureById(Submarine sub, ushort id) =>
        FindEntityById(sub, id) as Structure;

    public static Hull? FindHullById(Submarine sub, ushort id) =>
        FindEntityById(sub, id) as Hull;

    public static WayPoint? FindWayPointById(Submarine sub, ushort id) =>
        FindEntityById(sub, id) as WayPoint;

    public static Gap? FindGapById(Submarine sub, ushort id) =>
        FindEntityById(sub, id) as Gap;

    public static Dictionary<ushort, MapEntity> BuildEntityMap(Submarine sub)
    {
        var entities = MapEntity.MapEntityList;
        var map = new Dictionary<ushort, MapEntity>(entities?.Count ?? 0);
        if (entities is null) return map;

        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            if (BelongsToSubmarine(e, sub))
            {
                map[e.ID] = e;
            }
        }
        return map;
    }

    public static Dictionary<ushort, Item> BuildItemMap(Submarine sub)
    {
        var entities = MapEntity.MapEntityList;
        var map = new Dictionary<ushort, Item>(entities is not null ? entities.Count / 2 : 0);
        if (entities is null) return map;

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Item item && BelongsToSubmarine(item, sub))
            {
                map[item.ID] = item;
            }
        }
        return map;
    }

    public static Dictionary<ushort, Structure> BuildStructureMap(Submarine sub)
    {
        var entities = MapEntity.MapEntityList;
        var map = new Dictionary<ushort, Structure>(entities is not null ? entities.Count / 4 : 0);
        if (entities is null) return map;

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Structure s && BelongsToSubmarine(s, sub))
            {
                map[s.ID] = s;
            }
        }
        return map;
    }

    public static Dictionary<ushort, Hull> BuildHullMap(Submarine sub)
    {
        var entities = MapEntity.MapEntityList;
        var map = new Dictionary<ushort, Hull>();
        if (entities is null) return map;

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Hull h && BelongsToSubmarine(h, sub))
            {
                map[h.ID] = h;
            }
        }
        return map;
    }

    public static Dictionary<ushort, WayPoint> BuildWayPointMap(Submarine sub)
    {
        var entities = MapEntity.MapEntityList;
        var map = new Dictionary<ushort, WayPoint>();
        if (entities is null) return map;

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is WayPoint wp && BelongsToSubmarine(wp, sub))
            {
                map[wp.ID] = wp;
            }
        }
        return map;
    }

    public static Dictionary<ushort, Gap> BuildGapMap(Submarine sub)
    {
        var entities = MapEntity.MapEntityList;
        var map = new Dictionary<ushort, Gap>();
        if (entities is null) return map;

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Gap g && BelongsToSubmarine(g, sub))
            {
                map[g.ID] = g;
            }
        }
        return map;
    }

    public sealed record SubmarineBuckets(
        List<Hull> Hulls,
        List<Gap> Gaps,
        List<Item> Items,
        List<Structure> Structures,
        List<WayPoint> WayPoints);

    /// <summary>
    /// Single-pass bucketing over MapEntity.MapEntityList so tools that need multiple entity kinds
    /// (e.g. Hulls + Gaps + Items) only scan MapEntityList once instead of 2..4 times.
    /// </summary>
    public static SubmarineBuckets CollectSubmarineBuckets(
        Submarine sub,
        bool collectHulls = false,
        bool collectGaps = false,
        bool collectItems = false,
        bool collectStructures = false,
        bool collectWayPoints = false,
        bool sortById = false)
    {
        var hulls = collectHulls ? new List<Hull>(64) : new List<Hull>(0);
        var gaps = collectGaps ? new List<Gap>(64) : new List<Gap>(0);
        var items = collectItems ? new List<Item>(512) : new List<Item>(0);
        var structures = collectStructures ? new List<Structure>(256) : new List<Structure>(0);
        var waypoints = collectWayPoints ? new List<WayPoint>(256) : new List<WayPoint>(0);

        var entities = MapEntity.MapEntityList;
        if (entities is not null)
        {
            for (var i = 0; i < entities.Count; i++)
            {
                var e = entities[i];
                if (!BelongsToSubmarine(e, sub)) continue;

                switch (e)
                {
                    case Item item when collectItems:
                        items.Add(item);
                        break;
                    case Structure s when collectStructures:
                        structures.Add(s);
                        break;
                    case Hull h when collectHulls:
                        hulls.Add(h);
                        break;
                    case Gap g when collectGaps:
                        gaps.Add(g);
                        break;
                    case WayPoint wp when collectWayPoints:
                        waypoints.Add(wp);
                        break;
                }
            }
        }

        if (sortById)
        {
            if (hulls.Count > 1) hulls.Sort(static (a, b) => a.ID.CompareTo(b.ID));
            if (gaps.Count > 1) gaps.Sort(static (a, b) => a.ID.CompareTo(b.ID));
            if (items.Count > 1) items.Sort(static (a, b) => a.ID.CompareTo(b.ID));
            if (structures.Count > 1) structures.Sort(static (a, b) => a.ID.CompareTo(b.ID));
            if (waypoints.Count > 1) waypoints.Sort(static (a, b) => a.ID.CompareTo(b.ID));
        }

        return new SubmarineBuckets(hulls, gaps, items, structures, waypoints);
    }

    public static List<Hull> GetHullsUnsorted(Submarine sub)
    {
        var result = new List<Hull>(32);
        var entities = MapEntity.MapEntityList;
        if (entities is null) return result;

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Hull hull && BelongsToSubmarine(hull, sub))
            {
                result.Add(hull);
            }
        }
        return result;
    }

    public static List<MapEntity> GetAllEntities(Submarine sub)
    {
        var result = new List<MapEntity>();
        var entities = MapEntity.MapEntityList;
        if (entities is null)
        {
            return result;
        }

        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            if (BelongsToSubmarine(e, sub))
            {
                result.Add(e);
            }
        }

        result.Sort((a, b) => a.ID.CompareTo(b.ID));
        return result;
    }

    public static void RefreshEditorHudIfSelected(IEnumerable<MapEntity> modifiedEntities)
    {
        var selected = MapEntity.SelectedList;
        if (selected is null || selected.Count == 0)
        {
            return;
        }

        foreach (var entity in modifiedEntities)
        {
            if (selected.Contains(entity))
            {
                MapEntity.ClearEditingHUD();
                return;
            }
        }
    }

    public static bool BelongsToSubmarine(MapEntity? entity, Submarine sub)
    {
        return entity is { Removed: false } && (entity.Submarine == sub || entity.Submarine is null);
    }

    public static List<Hull> GetHulls(Submarine sub)
    {
        var result = new List<Hull>();
        var entities = MapEntity.MapEntityList;
        if (entities is null)
        {
            return result;
        }

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Hull hull && BelongsToSubmarine(hull, sub))
            {
                result.Add(hull);
            }
        }

        result.Sort((a, b) => a.ID.CompareTo(b.ID));
        return result;
    }

    public static List<Gap> GetGaps(Submarine sub)
    {
        var result = new List<Gap>();
        var entities = MapEntity.MapEntityList;
        if (entities is null)
        {
            return result;
        }

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Gap gap && BelongsToSubmarine(gap, sub))
            {
                result.Add(gap);
            }
        }

        result.Sort((a, b) => a.ID.CompareTo(b.ID));
        return result;
    }

    public static List<Item> GetItems(Submarine sub)
    {
        var result = new List<Item>();
        var entities = MapEntity.MapEntityList;
        if (entities is null)
        {
            return result;
        }

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Item item && BelongsToSubmarine(item, sub))
            {
                result.Add(item);
            }
        }

        result.Sort((a, b) => a.ID.CompareTo(b.ID));
        return result;
    }

    public static List<Structure> GetStructures(Submarine sub)
    {
        var result = new List<Structure>();
        var entities = MapEntity.MapEntityList;
        if (entities is null)
        {
            return result;
        }

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is Structure structure && BelongsToSubmarine(structure, sub))
            {
                result.Add(structure);
            }
        }

        result.Sort((a, b) => a.ID.CompareTo(b.ID));
        return result;
    }

    public static List<WayPoint> GetWayPoints(Submarine sub)
    {
        var result = new List<WayPoint>();
        var entities = MapEntity.MapEntityList;
        if (entities is null)
        {
            return result;
        }

        for (var i = 0; i < entities.Count; i++)
        {
            if (entities[i] is WayPoint wp && BelongsToSubmarine(wp, sub))
            {
                result.Add(wp);
            }
        }

        result.Sort((a, b) => a.ID.CompareTo(b.ID));
        return result;
    }

    public static (List<HullBoundsEntry> Entries, HashSet<ushort> ValidHullIds) BuildHullLookup(IReadOnlyList<Hull> hulls)
    {
        var entries = new List<HullBoundsEntry>(hulls.Count);
        var validIds = new HashSet<ushort>(hulls.Count);

        for (var i = 0; i < hulls.Count; i++)
        {
            var hull = hulls[i];
            var r = hull.Rect;
            entries.Add(new HullBoundsEntry(hull.ID, r.X, r.Y, r.Width, r.Height));
            validIds.Add(hull.ID);
        }

        return (entries, validIds);
    }

    /// <summary>
    /// Resolves which hull an item belongs to, prioritizing geometric Hull.Rect containment
    /// (since Item.CurrentHull may be stale in the Submarine Editor).
    /// For contained items, resolves using the root container's position first.
    /// </summary>
    public static ushort? ResolveItemHullId(
        Item item,
        IReadOnlyList<HullBoundsEntry> hullEntries,
        HashSet<ushort> validHullIds)
    {
        var anchor = item.IsContained && item.RootContainer is { Removed: false } root
            ? root
            : item;

        ushort? fallbackHullId = null;
        if (anchor.CurrentHull is { Removed: false } ch && validHullIds.Contains(ch.ID))
        {
            fallbackHullId = ch.ID;
        }
        else if (item.CurrentHull is { Removed: false } itemCh && validHullIds.Contains(itemCh.ID))
        {
            fallbackHullId = itemCh.ID;
        }

        var pos = anchor.Position;
        return BaroGeometry.FindContainingHullId(pos.X, pos.Y, hullEntries, fallbackHullId);
    }

    public static string[] GetItemTags(Item item)
    {
        var rawTags = item.GetTags();
        if (rawTags is null || rawTags.Count == 0)
        {
            return Array.Empty<string>();
        }

        if (rawTags.Count == 1)
        {
            foreach (var tag in rawTags)
            {
                var val = tag.Value;
                return string.IsNullOrWhiteSpace(val) ? Array.Empty<string>() : [val];
            }
        }

        var list = new List<string>(rawTags.Count);
        foreach (var tag in rawTags)
        {
            var val = tag.Value;
            if (!string.IsNullOrWhiteSpace(val))
            {
                list.Add(val);
            }
        }

        if (list.Count == 0)
        {
            return Array.Empty<string>();
        }

        list.Sort(StringComparer.OrdinalIgnoreCase);
        // Deduplicate in-place after sort
        var writeIdx = 1;
        for (var i = 1; i < list.Count; i++)
        {
            if (!string.Equals(list[i], list[writeIdx - 1], StringComparison.OrdinalIgnoreCase))
            {
                list[writeIdx++] = list[i];
            }
        }

        if (writeIdx == list.Count)
        {
            return list.ToArray();
        }

        var result = new string[writeIdx];
        list.CopyTo(0, result, 0, writeIdx);
        return result;
    }

    public static bool ItemHasAnyTag(Item item, HashSet<string> targetTags)
    {
        var rawTags = item.GetTags();
        if (rawTags is null || rawTags.Count == 0)
        {
            return false;
        }

        foreach (var tag in rawTags)
        {
            var val = tag.Value;
            if (!string.IsNullOrWhiteSpace(val) && targetTags.Contains(val))
            {
                return true;
            }
        }
        return false;
    }

    public static bool ItemHasAnyComponent(Item item, HashSet<string> targetComponents)
    {
        var comps = item.Components;
        if (comps is null || comps.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < comps.Count; i++)
        {
            if (targetComponents.Contains(comps[i].GetType().Name))
            {
                return true;
            }
        }
        return false;
    }

    public static string[] GetComponentTypeNames(Item item)
    {
        var comps = item.Components;
        if (comps is null || comps.Count == 0)
        {
            return Array.Empty<string>();
        }

        var names = new string[comps.Count];
        for (var i = 0; i < comps.Count; i++)
        {
            names[i] = comps[i].GetType().Name;
        }
        return names;
    }

    public static bool IsWireItem(Item item)
    {
        if (item.isWire) return true;
        if (item.Prefab is { } prefab)
        {
            return BaroPrefabCatalogCache.IsWirePrefab(prefab);
        }
        return item.GetComponent<Wire>() is not null;
    }

    public static Point2Dto ToPoint2Dto(Vector2 v) => new(v.X, v.Y);

    public static RectDto ToRectDto(Rectangle r) => new(r.X, r.Y, r.Width, r.Height);

    public static BoundsDto ToBoundsDto(Rectangle r) => BaroGeometry.FromBaroRect(r.X, r.Y, r.Width, r.Height);

    public static Point2Dto ToCenterDto(Rectangle r) => BaroGeometry.CenterFromBaroRect(r.X, r.Y, r.Width, r.Height);

    public static Size2Dto ToSizeDto(Rectangle r) => new(r.Width, r.Height);

    public sealed record EntityCollisionInfo(
        Size2Dto Size,
        Corners4Dto CollisionCorners,
        Corners4Dto RectCorners,
        string CollisionSource,
        string Shape,
        float CollisionWidth,
        float CollisionHeight,
        float CollisionRadius);

    public sealed record PrefabCollisionInfo(
        Size2Dto Size,
        Size2Dto ScaledSize,
        Corners4Dto CollisionCorners,
        string CollisionSource,
        bool HasBody,
        string Shape,
        float BodyWidth,
        float BodyHeight,
        float BodyRadius,
        Point2Dto BodyOffset,
        float BodyRotation);

    /// <summary>
    /// Computes accurate size and 4-point collision volume for a placed Item on the submarine.
    /// Uses PhysicsBody (converted from Farseer sim units to display pixels) when present,
    /// falling back to the rotated Item.Rect when the item has no physics body.
    /// </summary>
    public static EntityCollisionInfo GetItemCollisionInfo(Item item)
    {
        var rect = item.Rect;
        var rectSize = new Size2Dto(rect.Width, rect.Height);
        var center = item.Position;
        var flipSign = item.FlippedX != item.FlippedY;
        var rectCorners = BaroGeometry.ComputeRotatedCorners(
            center.X, center.Y, rect.Width, rect.Height, item.Rotation, flipSign);

        var body = item.body;
        if (body is not null)
        {
            var simSize = body.GetSize();
            var dispW = FarseerPhysics.ConvertUnits.ToDisplayUnits(simSize.X);
            var dispH = FarseerPhysics.ConvertUnits.ToDisplayUnits(simSize.Y);
            var dispRadius = FarseerPhysics.ConvertUnits.ToDisplayUnits(body.Radius);

            if (dispW > 0.01f && dispH > 0.01f)
            {
                var bodyRotDeg = MathHelper.ToDegrees(body.Rotation);
                // Farseer physics rotation is counter-clockwise radians in Y-up space, so invertRotationSign = true
                var bodyCorners = BaroGeometry.ComputeRotatedCorners(
                    center.X, center.Y, dispW, dispH,
                    MathF.Abs(bodyRotDeg) > 1e-3f ? bodyRotDeg : item.Rotation,
                    invertRotationSign: MathF.Abs(bodyRotDeg) > 1e-3f || flipSign);

                return new EntityCollisionInfo(
                    Size: rectSize,
                    CollisionCorners: bodyCorners,
                    RectCorners: rectCorners,
                    CollisionSource: "physics_body",
                    Shape: body.BodyShape.ToString(),
                    CollisionWidth: dispW,
                    CollisionHeight: dispH,
                    CollisionRadius: dispRadius);
            }
        }

        return new EntityCollisionInfo(
            Size: rectSize,
            CollisionCorners: rectCorners,
            RectCorners: rectCorners,
            CollisionSource: "rect",
            Shape: "Rectangle",
            CollisionWidth: rect.Width,
            CollisionHeight: rect.Height,
            CollisionRadius: 0f);
    }

    /// <summary>
    /// Computes accurate 4-point collision volume for a placed Structure on the submarine,
    /// using Barotrauma's native Structure.GetTransformedQuad() and custom BodyWidth/BodyHeight/BodyOffset when present.
    /// </summary>
    public static EntityCollisionInfo GetStructureCollisionInfo(Structure s)
    {
        var rect = s.Rect;
        var rectSize = new Size2Dto(rect.Width, rect.Height);
        var quad = s.GetTransformedQuad();
        var rectCorners = new Corners4Dto(
            TopLeft: ToPoint2Dto(quad.A),
            TopRight: ToPoint2Dto(quad.B),
            BottomRight: ToPoint2Dto(quad.C),
            BottomLeft: ToPoint2Dto(quad.D));

        if (!s.HasBody || s.DisableCollision)
        {
            return new EntityCollisionInfo(
                Size: rectSize,
                CollisionCorners: rectCorners,
                RectCorners: rectCorners,
                CollisionSource: s.DisableCollision ? "disabled_collision_rect" : "rect",
                Shape: "Rectangle",
                CollisionWidth: rect.Width,
                CollisionHeight: rect.Height,
                CollisionRadius: 0f);
        }

        var bw = s.BodyWidth > 0f ? s.BodyWidth : rect.Width;
        var bh = s.BodyHeight > 0f ? s.BodyHeight : rect.Height;
        var offset = s.BodyOffset;
        if (MathF.Abs(bw - rect.Width) > 0.5f ||
            MathF.Abs(bh - rect.Height) > 0.5f ||
            MathF.Abs(offset.X) > 0.5f ||
            MathF.Abs(offset.Y) > 0.5f ||
            MathF.Abs(s.BodyRotation) > 0.01f)
        {
            var flipSign = s.FlippedX != s.FlippedY;
            var centerX = s.Position.X + (s.FlippedX ? -offset.X : offset.X);
            var centerY = s.Position.Y + (s.FlippedY ? -offset.Y : offset.Y);
            var rot = s.Rotation + s.BodyRotation;
            var bodyCorners = BaroGeometry.ComputeRotatedCorners(centerX, centerY, bw, bh, rot, flipSign);
            return new EntityCollisionInfo(
                Size: rectSize,
                CollisionCorners: bodyCorners,
                RectCorners: rectCorners,
                CollisionSource: "structure_body",
                Shape: "Rectangle",
                CollisionWidth: bw,
                CollisionHeight: bh,
                CollisionRadius: 0f);
        }

        return new EntityCollisionInfo(
            Size: rectSize,
            CollisionCorners: rectCorners,
            RectCorners: rectCorners,
            CollisionSource: "structure_body",
            Shape: "Rectangle",
            CollisionWidth: rect.Width,
            CollisionHeight: rect.Height,
            CollisionRadius: 0f);
    }

    /// <summary>
    /// Extracts default size and 4 local collision corner points (centered at origin 0,0)
    /// for an ItemPrefab from its XML &lt;Body&gt; definition (falling back to prefab.Size * prefab.Scale).
    /// </summary>
    public static PrefabCollisionInfo GetItemPrefabCollisionInfo(ItemPrefab prefab)
    {
        var scale = prefab.Scale > 0f ? prefab.Scale : 1f;
        var rawW = prefab.Size.X;
        var rawH = prefab.Size.Y;
        var scaledW = rawW * scale;
        var scaledH = rawH * scale;

        var bodyElem = prefab.ConfigElement?.Elements()
            .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Body", StringComparison.OrdinalIgnoreCase));

        if (bodyElem is not null)
        {
            var w = ParseXmlFloat(bodyElem, "width") * scale;
            var h = ParseXmlFloat(bodyElem, "height") * scale;
            var r = ParseXmlFloat(bodyElem, "radius") * scale;

            string shape;
            float effW;
            float effH;
            if (r > 0f && w <= 0f && h <= 0f)
            {
                shape = "Circle";
                effW = r * 2f;
                effH = r * 2f;
            }
            else if (r > 0f && h > 0f && w <= 0f)
            {
                shape = "Capsule";
                effW = r * 2f;
                effH = h + r * 2f;
            }
            else if (r > 0f && w > 0f && h <= 0f)
            {
                shape = "HorizontalCapsule";
                effW = w + r * 2f;
                effH = r * 2f;
            }
            else
            {
                shape = "Rectangle";
                effW = w > 0f ? w : scaledW;
                effH = h > 0f ? h : scaledH;
            }

            if (effW > 0f && effH > 0f)
            {
                return new PrefabCollisionInfo(
                    Size: new Size2Dto(rawW, rawH),
                    ScaledSize: new Size2Dto(scaledW, scaledH),
                    CollisionCorners: BaroGeometry.ComputeRotatedCorners(0f, 0f, effW, effH),
                    CollisionSource: "physics_body",
                    HasBody: true,
                    Shape: shape,
                    BodyWidth: effW,
                    BodyHeight: effH,
                    BodyRadius: r,
                    BodyOffset: new Point2Dto(0f, 0f),
                    BodyRotation: 0f);
            }
        }

        return new PrefabCollisionInfo(
            Size: new Size2Dto(rawW, rawH),
            ScaledSize: new Size2Dto(scaledW, scaledH),
            CollisionCorners: BaroGeometry.ComputeRotatedCorners(0f, 0f, scaledW, scaledH),
            CollisionSource: "rect",
            HasBody: false,
            Shape: "Rectangle",
            BodyWidth: scaledW,
            BodyHeight: scaledH,
            BodyRadius: 0f,
            BodyOffset: new Point2Dto(0f, 0f),
            BodyRotation: 0f);
    }

    /// <summary>
    /// Extracts default size and 4 local collision corner points (centered at origin 0,0)
    /// for a StructurePrefab.
    /// </summary>
    public static PrefabCollisionInfo GetStructurePrefabCollisionInfo(StructurePrefab prefab)
    {
        var rawW = prefab.Size.X;
        var rawH = prefab.Size.Y;
        var scaledW = prefab.ScaledSize.X > 0f ? prefab.ScaledSize.X : rawW * (prefab.Scale > 0f ? prefab.Scale : 1f);
        var scaledH = prefab.ScaledSize.Y > 0f ? prefab.ScaledSize.Y : rawH * (prefab.Scale > 0f ? prefab.Scale : 1f);

        var bw = prefab.BodyWidth > 0f ? prefab.BodyWidth : scaledW;
        var bh = prefab.BodyHeight > 0f ? prefab.BodyHeight : scaledH;
        var offset = prefab.BodyOffset;
        var corners = BaroGeometry.ComputeRotatedCorners(offset.X, offset.Y, bw, bh, prefab.BodyRotation);

        return new PrefabCollisionInfo(
            Size: new Size2Dto(rawW, rawH),
            ScaledSize: new Size2Dto(scaledW, scaledH),
            CollisionCorners: corners,
            CollisionSource: prefab.Body ? "structure_body" : "rect",
            HasBody: prefab.Body,
            Shape: "Rectangle",
            BodyWidth: bw,
            BodyHeight: bh,
            BodyRadius: 0f,
            BodyOffset: ToPoint2Dto(offset),
            BodyRotation: prefab.BodyRotation);
    }

    private static float ParseXmlFloat(System.Xml.Linq.XElement elem, string attrName)
    {
        foreach (var attr in elem.Attributes())
        {
            if (string.Equals(attr.Name.LocalName, attrName, StringComparison.OrdinalIgnoreCase) &&
                float.TryParse(attr.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
            {
                return val;
            }
        }
        return 0f;
    }

    /// <summary>
    /// Safely reads a Barotrauma SerializableProperty via PropertyInfo without invoking
    /// Barotrauma's SerializableProperty.GetValue (which calls DebugConsole.ThrowError on
    /// reflection failures such as ref/ReadOnlySpan/indexed/static/abstract/generic properties).
    /// </summary>
    public static bool TryGetSerializablePropertyValue(
        SerializableProperty? sp,
        object? owner,
        out object? value)
    {
        value = null;
        if (sp is null || owner is null)
        {
            return false;
        }

        var propInfo = sp.PropertyInfo;
        if (propInfo is null)
        {
            return false;
        }

        if (!IsPropertySafelyReadable(propInfo))
        {
            return false;
        }

        if (propInfo.DeclaringType is { } declaringType && !declaringType.IsInstanceOfType(owner))
        {
            return false;
        }

        try
        {
            value = propInfo.GetValue(owner, null);
            return true;
        }
        catch
        {
            value = null;
            return false;
        }
    }

    private static bool IsPropertySafelyReadable(PropertyInfo propInfo)
    {
        return ReadablePropertyCache.GetOrAdd(propInfo, static p =>
        {
            if (!p.CanRead || p.GetIndexParameters().Length > 0)
            {
                return false;
            }

            var getter = p.GetGetMethod(nonPublic: true);
            if (getter is null ||
                getter.IsStatic ||
                getter.IsAbstract ||
                getter.ContainsGenericParameters ||
                getter.CallingConvention == CallingConventions.VarArgs)
            {
                return false;
            }

            var propType = p.PropertyType;
            if (propType.IsByRef ||
                propType.IsByRefLike ||
                propType.IsPointer ||
                propType.ContainsGenericParameters)
            {
                return false;
            }

            if (p.DeclaringType is { } declaringType &&
                (declaringType.IsByRefLike || declaringType.ContainsGenericParameters))
            {
                return false;
            }

            return true;
        });
    }

    /// <summary>
    /// Formats a Barotrauma / XNA / CLR property value into a JSON-safe representation.
    /// </summary>
    public static object? FormatPropertyValue(object? value)
    {
        return value switch
        {
            null => null,
            Identifier id => id.Value,
            LocalizedString ls => ls.Value,
            Color c => $"{c.R},{c.G},{c.B},{c.A}",
            Vector2 v => $"{v.X.ToString(CultureInfo.InvariantCulture)},{v.Y.ToString(CultureInfo.InvariantCulture)}",
            Vector3 v => $"{v.X.ToString(CultureInfo.InvariantCulture)},{v.Y.ToString(CultureInfo.InvariantCulture)},{v.Z.ToString(CultureInfo.InvariantCulture)}",
            Vector4 v => $"{v.X.ToString(CultureInfo.InvariantCulture)},{v.Y.ToString(CultureInfo.InvariantCulture)},{v.Z.ToString(CultureInfo.InvariantCulture)},{v.W.ToString(CultureInfo.InvariantCulture)}",
            Point p => $"{p.X},{p.Y}",
            Rectangle r => $"{r.X},{r.Y},{r.Width},{r.Height}",
            Identifier[] ids => ids.Select(i => i.Value).ToArray(),
            _ => PropertyValueFormatter.FormatPrimitiveOrFallback(value)
        };
    }
}
