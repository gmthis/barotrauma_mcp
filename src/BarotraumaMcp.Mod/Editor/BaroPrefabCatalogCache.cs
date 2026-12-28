using System.Collections.Concurrent;
using System.Xml.Linq;
using Barotrauma;
using BarotraumaMcp.Core.Submarine;

namespace BarotraumaMcp.Mod.Editor;

/// <summary>
/// Thread-safe, automatically invalidated in-memory cache for Barotrauma's static/semi-static
/// prefab and editor catalogs (ItemPrefab, StructurePrefab, ItemAssemblyPrefab, ContainerTagPrefab,
/// JobPrefab, roomname.* localization keys, and static idcard XML tags).
/// Invalidates automatically whenever loaded prefab counts or language change, and is cleared on plugin dispose.
/// Must be populated on the Barotrauma main thread; snapshots are immutable/read-only and safe to filter off-thread.
/// </summary>
public static class BaroPrefabCatalogCache
{
    public sealed record PrefabCatalogSnapshot(
        CatalogFingerprint Fingerprint,
        IReadOnlyList<PrefabSearchFilter.PrefabSummary> ItemSummaries,
        IReadOnlyList<PrefabSearchFilter.PrefabSummary> StructureSummaries,
        IReadOnlyList<PrefabSearchFilter.PrefabSummary> AssemblySummaries,
        Dictionary<string, (ItemPrefab Prefab, SubEditorContext.PrefabCollisionInfo Collision)> ItemLookup,
        Dictionary<string, (StructurePrefab Prefab, SubEditorContext.PrefabCollisionInfo Collision)> StructureLookup,
        Dictionary<string, ItemAssemblyPrefab> AssemblyLookup);

    public sealed record ContainerAutofillEntry(
        string Tag,
        string DisplayName,
        string Description,
        string Group,
        bool ShowInContainerUI,
        int RecommendedAmount,
        string[]? SampleItems);

    public sealed record StaticIdCardEntry(
        string Tag,
        string? PreferredDisplayName,
        string[] Jobs,
        string[] Sources);

    public sealed record RoomNameEntry(string Key, string DisplayName);

    public sealed record JobCatalogEntry(
        string JobId,
        string DisplayName,
        bool HiddenJob,
        string[] IdCardTags);

    public readonly record struct CatalogFingerprint(
        int ItemPrefabCount,
        int StructurePrefabCount,
        int AssemblyPrefabCount,
        int ContainerTagCount,
        int JobPrefabCount,
        string Language);

    private static readonly (string Tag, string FallbackLocKey, string FallbackLabel)[] VanillaIdCardConventions =
    [
        ("id_captain", "jobname.captain", "Captain / Command"),
        ("id_security", "jobname.securityofficer", "Security Officer"),
        ("id_medical", "jobname.medicaldoctor", "Medical Doctor"),
        ("id_engineer", "jobname.engineer", "Electrical Engineer"),
        ("id_mechanic", "jobname.mechanic", "Mechanic"),
        ("id_command", "roomname.command", "Command Room"),
        ("id_armory", "roomname.armory", "Armory"),
        ("id_brig", "roomname.brig", "Brig"),
        ("id_prison", "roomname.brig", "Prison / Brig"),
        ("id_research", "roomname.research", "Research"),
        ("id_vip", "idcardtag.id_vip", "VIP"),
        ("idcard", "entityname.idcard", "Any ID Card")
    ];

    private static readonly ConcurrentDictionary<ItemPrefab, bool> WirePrefabCache = new(ReferenceEqualityComparer.Instance);

    private static PrefabCatalogSnapshot? _prefabCatalog;
    private static (CatalogFingerprint Fp, bool WithSamples, IReadOnlyList<ContainerAutofillEntry> Entries)? _containerAutofill;
    private static (CatalogFingerprint Fp, IReadOnlyList<StaticIdCardEntry> Entries)? _staticIdCards;
    private static (CatalogFingerprint Fp, IReadOnlyList<RoomNameEntry> Entries)? _roomNames;
    private static (CatalogFingerprint Fp, IReadOnlyList<JobCatalogEntry> Entries)? _jobs;

    public static CatalogFingerprint CaptureFingerprint()
    {
        var lang = GameSettings.CurrentConfig.Language.Value.Value ?? string.Empty;
        return new CatalogFingerprint(
            ItemPrefabCount: ItemPrefab.Prefabs.Count(),
            StructurePrefabCount: StructurePrefab.Prefabs.Count(),
            AssemblyPrefabCount: ItemAssemblyPrefab.Prefabs.Count(),
            ContainerTagCount: ContainerTagPrefab.Prefabs.Count(),
            JobPrefabCount: JobPrefab.Prefabs.Count(),
            Language: lang);
    }

    public static bool IsWirePrefab(ItemPrefab? prefab)
    {
        if (prefab is null)
        {
            return false;
        }

        return WirePrefabCache.GetOrAdd(prefab, static p => ComputeIsWirePrefab(p));
    }

    public static PrefabCatalogSnapshot GetOrBuildPrefabCatalog()
    {
        var fp = CaptureFingerprint();
        var cached = _prefabCatalog;
        if (cached is not null && cached.Fingerprint == fp)
        {
            return cached;
        }

        var itemSummaries = new List<PrefabSearchFilter.PrefabSummary>(fp.ItemPrefabCount);
        var itemLookup = new Dictionary<string, (ItemPrefab Prefab, SubEditorContext.PrefabCollisionInfo Collision)>(fp.ItemPrefabCount, StringComparer.OrdinalIgnoreCase);

        foreach (var prefab in ItemPrefab.Prefabs)
        {
            if (prefab is null) continue;

            var hasConnectionPanel = HasConnectionPanelXml(prefab.ConfigElement);
            var collision = SubEditorContext.GetItemPrefabCollisionInfo(prefab);
            var id = prefab.Identifier.Value;
            itemLookup[id] = (prefab, collision);

            itemSummaries.Add(new PrefabSearchFilter.PrefabSummary(
                PrefabId: id,
                Name: prefab.Name.Value ?? string.Empty,
                OriginalName: prefab.OriginalName ?? string.Empty,
                Category: prefab.Category.ToString(),
                Tags: SafeIdentifierStrings(prefab.Tags),
                Aliases: SafeStrings(prefab.Aliases),
                Width: collision.ScaledSize.Width,
                Height: collision.ScaledSize.Height,
                Scale: prefab.Scale,
                Linkable: prefab.Linkable,
                HideInMenus: prefab.HideInMenus,
                HideInEditors: prefab.HideInEditors,
                IsModded: prefab.IsModded,
                HasConnectionPanel: hasConnectionPanel,
                EntityType: "item",
                HasBody: collision.HasBody,
                BodyWidth: collision.BodyWidth,
                BodyHeight: collision.BodyHeight,
                BodyRadius: collision.BodyRadius,
                BodyShape: collision.Shape,
                CollisionCorners: collision.CollisionCorners));
        }

        var structSummaries = new List<PrefabSearchFilter.PrefabSummary>(fp.StructurePrefabCount);
        var structLookup = new Dictionary<string, (StructurePrefab Prefab, SubEditorContext.PrefabCollisionInfo Collision)>(fp.StructurePrefabCount, StringComparer.OrdinalIgnoreCase);

        foreach (var sp in StructurePrefab.Prefabs)
        {
            if (sp is null) continue;

            var collision = SubEditorContext.GetStructurePrefabCollisionInfo(sp);
            var id = sp.Identifier.Value;
            structLookup[id] = (sp, collision);

            structSummaries.Add(new PrefabSearchFilter.PrefabSummary(
                PrefabId: id,
                Name: sp.Name.Value ?? string.Empty,
                OriginalName: sp.OriginalName ?? string.Empty,
                Category: sp.Category.ToString(),
                Tags: SafeIdentifierStrings(sp.Tags),
                Aliases: SafeStrings(sp.Aliases),
                Width: collision.ScaledSize.Width,
                Height: collision.ScaledSize.Height,
                Scale: sp.Scale,
                Linkable: sp.Linkable,
                HideInMenus: sp.HideInMenus,
                HideInEditors: sp.HideInEditors,
                IsModded: sp.IsModded,
                HasConnectionPanel: false,
                EntityType: "structure",
                HasBody: collision.HasBody,
                BodyWidth: collision.BodyWidth,
                BodyHeight: collision.BodyHeight,
                BodyRadius: 0f,
                BodyShape: collision.Shape,
                CollisionCorners: collision.CollisionCorners));
        }

        var assemblySummaries = new List<PrefabSearchFilter.PrefabSummary>(fp.AssemblyPrefabCount);
        var assemblyLookup = new Dictionary<string, ItemAssemblyPrefab>(fp.AssemblyPrefabCount, StringComparer.OrdinalIgnoreCase);

        foreach (var ap in ItemAssemblyPrefab.Prefabs)
        {
            if (ap is null) continue;

            var id = ap.Identifier.Value;
            assemblyLookup[id] = ap;

            var bounds = ap.Bounds;
            var w = Math.Max(0, bounds.Width);
            var h = Math.Max(0, bounds.Height);

            assemblySummaries.Add(new PrefabSearchFilter.PrefabSummary(
                PrefabId: id,
                Name: ap.Name.Value ?? string.Empty,
                OriginalName: ap.OriginalName ?? string.Empty,
                Category: ap.Category.ToString(),
                Tags: SafeIdentifierStrings(ap.Tags),
                Aliases: SafeStrings(ap.Aliases),
                Width: w,
                Height: h,
                Scale: 1f,
                Linkable: false,
                HideInMenus: ap.HideInMenus,
                HideInEditors: ap.HideInEditors,
                IsModded: ap.IsModded,
                HasConnectionPanel: false,
                EntityType: "assembly",
                HasBody: false,
                BodyWidth: w,
                BodyHeight: h,
                BodyRadius: 0f,
                BodyShape: "Rectangle",
                CollisionCorners: null));
        }

        var snapshot = new PrefabCatalogSnapshot(
            fp,
            itemSummaries,
            structSummaries,
            assemblySummaries,
            itemLookup,
            structLookup,
            assemblyLookup);

        _prefabCatalog = snapshot;
        return snapshot;
    }

    public static IReadOnlyList<ContainerAutofillEntry> GetOrBuildContainerAutofill(bool includeSampleItems)
    {
        var fp = CaptureFingerprint();
        var cached = _containerAutofill;
        if (cached is not null && cached.Value.Fp == fp && (cached.Value.WithSamples || !includeSampleItems))
        {
            return cached.Value.Entries;
        }

        var entries = new List<ContainerAutofillEntry>(fp.ContainerTagCount);
        foreach (var prefab in ContainerTagPrefab.Prefabs)
        {
            if (prefab is null) continue;

            var tag = prefab.Identifier.Value;
            var displayName = prefab.Name?.Value ?? string.Empty;
            var description = prefab.Description?.Value ?? string.Empty;
            var group = prefab.Category.Value ?? string.Empty;

            string[]? sampleItems = null;
            if (includeSampleItems)
            {
                try
                {
                    var probs = prefab.GetItemsAndSpawnProbabilities();
                    if (!probs.IsDefaultOrEmpty)
                    {
                        sampleItems = probs
                            .Where(p => p.Prefab is not null)
                            .OrderByDescending(p => MathF.Max(p.Probability, p.CampaignProbability))
                            .ThenBy(p => p.Prefab.Identifier.Value, StringComparer.OrdinalIgnoreCase)
                            .Take(6)
                            .Select(p =>
                            {
                                var id = p.Prefab.Identifier.Value;
                                var nm = p.Prefab.Name?.Value;
                                return string.IsNullOrWhiteSpace(nm) || string.Equals(nm, id, StringComparison.OrdinalIgnoreCase)
                                    ? id
                                    : $"{id}({nm})";
                            })
                            .ToArray();
                    }
                }
                catch
                {
                    sampleItems = null;
                }
            }

            entries.Add(new ContainerAutofillEntry(
                Tag: tag,
                DisplayName: displayName,
                Description: description,
                Group: group,
                ShowInContainerUI: prefab.ShowInContainerUI,
                RecommendedAmount: prefab.RecommendedAmount,
                SampleItems: sampleItems));
        }

        entries.Sort(static (a, b) =>
        {
            var gCmp = string.Compare(a.Group, b.Group, StringComparison.OrdinalIgnoreCase);
            return gCmp != 0 ? gCmp : string.Compare(a.Tag, b.Tag, StringComparison.OrdinalIgnoreCase);
        });

        _containerAutofill = (fp, includeSampleItems, entries);
        return entries;
    }

    public static IReadOnlyList<StaticIdCardEntry> GetOrBuildStaticIdCards()
    {
        var fp = CaptureFingerprint();
        var cached = _staticIdCards;
        if (cached is not null && cached.Value.Fp == fp)
        {
            return cached.Value.Entries;
        }

        var map = new Dictionary<string, (string? DisplayName, SortedSet<string> Jobs, SortedSet<string> Sources)>(StringComparer.OrdinalIgnoreCase);

        void Touch(string rawTag, string source, string? preferredName = null, string? jobLabel = null)
        {
            var t = rawTag.Trim();
            if (string.IsNullOrEmpty(t)) return;
            if (!map.TryGetValue(t, out var entry))
            {
                entry = (preferredName, new SortedSet<string>(StringComparer.OrdinalIgnoreCase), new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
            }
            else if (entry.DisplayName is null && preferredName is not null)
            {
                entry = (preferredName, entry.Jobs, entry.Sources);
            }
            entry.Sources.Add(source);
            if (jobLabel is not null) entry.Jobs.Add(jobLabel);
            map[t] = entry;
        }

        // 1. Standard Barotrauma submarine convention id_* tags
        foreach (var (tag, locKey, fallbackLabel) in VanillaIdCardConventions)
        {
            var loc = TextManager.Get(locKey);
            var label = loc.Loaded && !string.IsNullOrWhiteSpace(loc.Value) ? loc.Value : fallbackLabel;
            Touch(tag, "vanilla_convention", label);
        }

        // 2. JobPrefab automatic jobid:<job> + job XML idcard tags
        foreach (var job in JobPrefab.Prefabs)
        {
            if (job is null) continue;
            var jobId = job.Identifier.Value;
            if (string.IsNullOrWhiteSpace(jobId)) continue;

            var jobDisplayName = job.Name?.Value;
            var jobLabel = string.IsNullOrWhiteSpace(jobDisplayName) ? jobId : $"{jobId}({jobDisplayName})";

            Touch($"jobid:{jobId}", "job_auto", string.IsNullOrWhiteSpace(jobDisplayName) ? null : jobDisplayName, jobLabel);

            foreach (var xmlTag in ExtractJobIdCardTags(job))
            {
                Touch(xmlTag, "job_xml", null, jobLabel);
            }
        }

        // 3. Static ItemPrefab XML scan (cached once per content-package fingerprint instead of per call!)
        foreach (var itemPrefab in ItemPrefab.Prefabs)
        {
            if (itemPrefab?.ConfigElement is null) continue;
            foreach (var elem in itemPrefab.ConfigElement.Descendants())
            {
                foreach (var attr in elem.Attributes())
                {
                    var name = attr.Name.LocalName;
                    if (!string.Equals(name, "items", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(name, "tags", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var val = attr.Value;
                    if (!val.Contains("id_", StringComparison.OrdinalIgnoreCase) &&
                        !val.Contains("jobid:", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    foreach (var token in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (token.StartsWith("id_", StringComparison.OrdinalIgnoreCase) ||
                            token.StartsWith("jobid:", StringComparison.OrdinalIgnoreCase))
                        {
                            Touch(token, "prefab_xml");
                        }
                    }
                }
            }
        }

        // 4. ContainerTagPrefab id_* tags
        foreach (var ctp in ContainerTagPrefab.Prefabs)
        {
            if (ctp is null) continue;
            var val = ctp.Identifier.Value;
            if (!string.IsNullOrWhiteSpace(val) && val.StartsWith("id_", StringComparison.OrdinalIgnoreCase))
            {
                Touch(val, "container_tag", string.IsNullOrWhiteSpace(ctp.Name?.Value) ? null : ctp.Name.Value);
            }
        }

        var entries = new List<StaticIdCardEntry>(map.Count);
        foreach (var (tag, data) in map)
        {
            entries.Add(new StaticIdCardEntry(
                Tag: tag,
                PreferredDisplayName: data.DisplayName,
                Jobs: data.Jobs.Count > 0 ? data.Jobs.ToArray() : Array.Empty<string>(),
                Sources: data.Sources.ToArray()));
        }

        _staticIdCards = (fp, entries);
        return entries;
    }

    public static IReadOnlyList<RoomNameEntry> GetOrBuildRoomNames()
    {
        var fp = CaptureFingerprint();
        var cached = _roomNames;
        if (cached is not null && cached.Value.Fp == fp)
        {
            return cached.Value.Entries;
        }

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in TextManager.GetAllTagTextPairs())
        {
            var key = kv.Key.Value;
            if (string.IsNullOrEmpty(key) || !key.StartsWith("roomname.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!seen.ContainsKey(key))
            {
                var localized = TextManager.Get(key).Value;
                seen[key] = string.IsNullOrWhiteSpace(localized) ? kv.Value : localized;
            }
        }

        var entries = new List<RoomNameEntry>(seen.Count);
        foreach (var (key, displayName) in seen)
        {
            entries.Add(new RoomNameEntry(key, displayName));
        }
        entries.Sort(static (a, b) => string.Compare(a.Key, b.Key, StringComparison.OrdinalIgnoreCase));

        _roomNames = (fp, entries);
        return entries;
    }

    public static IReadOnlyList<JobCatalogEntry> GetOrBuildJobs()
    {
        var fp = CaptureFingerprint();
        var cached = _jobs;
        if (cached is not null && cached.Value.Fp == fp)
        {
            return cached.Value.Entries;
        }

        var entries = new List<JobCatalogEntry>(fp.JobPrefabCount);
        foreach (var job in JobPrefab.Prefabs)
        {
            if (job is null) continue;
            var jobId = job.Identifier.Value;
            entries.Add(new JobCatalogEntry(
                JobId: jobId,
                DisplayName: job.Name?.Value ?? string.Empty,
                HiddenJob: job.HiddenJob,
                IdCardTags: ExtractJobIdCardTags(job)));
        }
        entries.Sort(static (a, b) => string.Compare(a.JobId, b.JobId, StringComparison.OrdinalIgnoreCase));

        _jobs = (fp, entries);
        return entries;
    }

    public static void InvalidateAssemblies()
    {
        _prefabCatalog = null;
    }

    public static void Clear()
    {
        _prefabCatalog = null;
        _containerAutofill = null;
        _staticIdCards = null;
        _roomNames = null;
        _jobs = null;
        WirePrefabCache.Clear();
    }

    private static bool ComputeIsWirePrefab(ItemPrefab prefab)
    {
        var visited = new HashSet<ItemPrefab>(ReferenceEqualityComparer.Instance);
        for (var current = prefab; current is not null && visited.Add(current); current = current.ParentPrefab)
        {
            var cfg = current.ConfigElement;
            if (cfg is null) continue;

            foreach (var elem in cfg.Elements())
            {
                if (string.Equals(elem.Name.LocalName, "Wire", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            var tagsAttr = cfg.GetAttributeString("tags", string.Empty);
            if (!string.IsNullOrWhiteSpace(tagsAttr))
            {
                foreach (var tag in tagsAttr.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    if (string.Equals(tag, "wire", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasConnectionPanelXml(XElement? cfg)
    {
        if (cfg is null) return false;
        foreach (var child in cfg.Elements())
        {
            if (string.Equals(child.Name.LocalName, "ConnectionPanel", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string[] ExtractJobIdCardTags(JobPrefab job)
    {
        var root = job.Element;
        if (root is null) return Array.Empty<string>();

        SortedSet<string>? set = null;
        foreach (var elem in root.Descendants())
        {
            if (!string.Equals(elem.Name.LocalName, "Item", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? idAttr = null;
            string? tagsAttr = null;
            foreach (var a in elem.Attributes())
            {
                if (string.Equals(a.Name.LocalName, "identifier", StringComparison.OrdinalIgnoreCase))
                {
                    idAttr = a.Value;
                }
                else if (string.Equals(a.Name.LocalName, "tags", StringComparison.OrdinalIgnoreCase))
                {
                    tagsAttr = a.Value;
                }
            }

            if (!string.Equals(idAttr, "idcard", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(tagsAttr))
            {
                continue;
            }

            foreach (var token in tagsAttr.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(token))
                {
                    set ??= new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                    set.Add(token);
                }
            }
        }

        return set is null || set.Count == 0 ? Array.Empty<string>() : set.ToArray();
    }

    private static string[] SafeIdentifierStrings(IEnumerable<Identifier>? items)
    {
        if (items is null) return Array.Empty<string>();
        List<string>? list = null;
        foreach (var t in items)
        {
            var v = t.Value;
            if (!string.IsNullOrWhiteSpace(v))
            {
                list ??= [];
                list.Add(v);
            }
        }
        if (list is null || list.Count == 0) return Array.Empty<string>();
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list.ToArray();
    }

    private static string[] SafeStrings(IEnumerable<string>? items)
    {
        if (items is null) return Array.Empty<string>();
        List<string>? list = null;
        foreach (var v in items)
        {
            if (!string.IsNullOrWhiteSpace(v))
            {
                list ??= [];
                list.Add(v);
            }
        }
        if (list is null || list.Count == 0) return Array.Empty<string>();
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list.ToArray();
    }
}
