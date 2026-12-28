using System.Text.Json;
using Barotrauma;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Cached on-demand catalog tool exposing official Barotrauma &amp; loaded Mod editor identifiers:
/// container_autofill tags, idcard access tags, hull room_names, and jobs.
/// Static catalog scans are cached in BaroPrefabCatalogCache; filtering and JSON serialization run off the main thread.
/// </summary>
public sealed class BaroGetEditorCatalogTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "category",
        "query",
        "includeSampleItems",
        "onlyInContainerUI",
        "limit"
    };

    private static readonly string[] AllowedCategories =
    [
        "container_autofill",
        "idcard",
        "room_names",
        "jobs"
    ];

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "category": {
              "type": "string",
              "enum": ["container_autofill", "idcard", "room_names", "jobs"],
              "description": "Catalog type: container_autofill | idcard | room_names | jobs."
            },
            "query": { "type": "string", "description": "Substring filter on id/tag, displayName, group, or samples." },
            "includeSampleItems": { "type": "boolean", "default": true, "description": "For container_autofill, include up to 6 sample items." },
            "onlyInContainerUI": { "type": "boolean", "default": false, "description": "For container_autofill, only UI-visible tags." },
            "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 200 }
          },
          "required": ["category"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;

    public string Name => "baro_get_editor_catalog";
    public string Description => "Query cached Barotrauma & Mod editor catalogs: container_autofill tags, idcard access tags, room_names (roomname.*), and jobs (JobPrefab).";
    public JsonElement InputSchema => Schema;

    public BaroGetEditorCatalogTool(IMainThreadDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetEnumString(argsObj, "category", string.Empty, AllowedCategories, out var category, out err) ||
            !JsonArgHelper.TryGetString(argsObj, "query", out var query, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeSampleItems", true, out var includeSampleItems, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "onlyInContainerUI", false, out var onlyInContainerUI, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "limit", 200, 1, 500, out var limit, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (string.IsNullOrEmpty(category))
        {
            return McpToolCallResult.Error($"Missing required parameter 'category' (allowed: {string.Join(", ", AllowedCategories)}).");
        }

        var trimmedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        return category switch
        {
            "container_autofill" => await QueryContainerAutofillAsync(trimmedQuery, includeSampleItems, onlyInContainerUI, limit, cancellationToken).ConfigureAwait(false),
            "idcard" => await QueryIdCardAsync(trimmedQuery, limit, cancellationToken).ConfigureAwait(false),
            "room_names" => await QueryRoomNamesAsync(trimmedQuery, limit, cancellationToken).ConfigureAwait(false),
            "jobs" => await QueryJobsAsync(trimmedQuery, limit, cancellationToken).ConfigureAwait(false),
            _ => McpToolCallResult.Error($"Unsupported category '{category}'.")
        };
    }

    private async Task<McpToolCallResult> QueryContainerAutofillAsync(
        string? query,
        bool includeSampleItems,
        bool onlyInContainerUI,
        int limit,
        CancellationToken cancellationToken)
    {
        var cached = await _dispatcher.InvokeAsync(
            () => BaroPrefabCatalogCache.GetOrBuildContainerAutofill(includeSampleItems),
            cancellationToken).ConfigureAwait(false);

        var matched = new List<object>();
        for (var i = 0; i < cached.Count; i++)
        {
            var e = cached[i];
            if (onlyInContainerUI && !e.ShowInContainerUI) continue;

            var samples = includeSampleItems ? e.SampleItems : null;
            if (query is not null &&
                !e.Tag.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !e.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !e.Group.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !(samples?.Any(s => s.Contains(query, StringComparison.OrdinalIgnoreCase)) ?? false))
            {
                continue;
            }

            matched.Add(new
            {
                tag = e.Tag,
                displayName = e.DisplayName,
                group = string.IsNullOrEmpty(e.Group) ? null : e.Group,
                showInContainerUI = e.ShowInContainerUI ? (bool?)true : null,
                description = string.IsNullOrWhiteSpace(e.Description) ? null : e.Description,
                recommendedAmount = e.RecommendedAmount > 0 ? (int?)e.RecommendedAmount : null,
                sampleItems = samples is { Length: > 0 } ? samples : null
            });
        }

        return PaginateCatalog("container_autofill", matched, limit);
    }

    private async Task<McpToolCallResult> QueryIdCardAsync(string? query, int limit, CancellationToken cancellationToken)
    {
        // Main thread: fetch cached static entries + lightweight dynamic scan of active submarine only
        var (staticEntries, subDynamicEntries, resolvedDisplayNames) = await _dispatcher.InvokeAsync(() =>
        {
            var statics = BaroPrefabCatalogCache.GetOrBuildStaticIdCards();
            var dynamicTags = new List<(string Tag, string Source, string? JobLabel)>();

            if (SubEditorContext.TryGetActiveSubmarine(out var sub, out _, out _) && sub is not null)
            {
                var buckets = SubEditorContext.CollectSubmarineBuckets(sub, collectItems: true, collectWayPoints: true);
                foreach (var wp in buckets.WayPoints)
                {
                    if (wp.IdCardTags is null || wp.IdCardTags.Length == 0) continue;
                    var wpJob = wp.AssignedJob;
                    var wpJobLabel = wpJob is not null
                        ? (string.IsNullOrWhiteSpace(wpJob.Name?.Value) ? wpJob.Identifier.Value : $"{wpJob.Identifier.Value}({wpJob.Name.Value})")
                        : null;

                    foreach (var rawTag in wp.IdCardTags)
                    {
                        if (!string.IsNullOrWhiteSpace(rawTag))
                        {
                            dynamicTags.Add((rawTag.Trim(), "current_sub_spawnpoint", wpJobLabel));
                        }
                    }
                }

                foreach (var item in buckets.Items)
                {
                    var comps = item.Components;
                    if (comps is null) continue;
                    for (var c = 0; c < comps.Count; c++)
                    {
                        var reqMap = comps[c]?.RequiredItems;
                        if (reqMap is null) continue;
                        foreach (var list in reqMap.Values)
                        {
                            if (list is null) continue;
                            foreach (var rel in list)
                            {
                                if (rel?.Identifiers is null) continue;
                                foreach (var id in rel.Identifiers)
                                {
                                    var val = id.Value;
                                    if (string.IsNullOrWhiteSpace(val)) continue;
                                    if (val.StartsWith("id_", StringComparison.OrdinalIgnoreCase) ||
                                        val.StartsWith("jobid:", StringComparison.OrdinalIgnoreCase) ||
                                        string.Equals(val, "idcard", StringComparison.OrdinalIgnoreCase))
                                    {
                                        dynamicTags.Add((val.Trim(), "current_sub_required", null));
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // Pre-resolve localization display names for tags lacking a static preferred name
            var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in statics)
            {
                if (s.PreferredDisplayName is null)
                {
                    var loc = TryResolveLocalizedIdCardTag(s.Tag);
                    if (loc is not null) displayNames[s.Tag] = loc;
                }
            }
            foreach (var d in dynamicTags)
            {
                if (!displayNames.ContainsKey(d.Tag))
                {
                    var loc = TryResolveLocalizedIdCardTag(d.Tag);
                    if (loc is not null) displayNames[d.Tag] = loc;
                }
            }

            return (statics, dynamicTags, displayNames);
        }, cancellationToken).ConfigureAwait(false);

        // Background thread: merge, sort, filter, paginate, and serialize
        var entriesMap = new Dictionary<string, IdCardTagAccumulator>(staticEntries.Count + subDynamicEntries.Count, StringComparer.OrdinalIgnoreCase);

        IdCardTagAccumulator GetOrCreate(string tag)
        {
            if (!entriesMap.TryGetValue(tag, out var acc))
            {
                acc = new IdCardTagAccumulator(tag);
                entriesMap[tag] = acc;
            }
            return acc;
        }

        foreach (var s in staticEntries)
        {
            var acc = GetOrCreate(s.Tag);
            acc.PreferredDisplayName ??= s.PreferredDisplayName;
            foreach (var j in s.Jobs) acc.Jobs.Add(j);
            foreach (var src in s.Sources) acc.Sources.Add(src);
        }

        foreach (var (tag, source, jobLabel) in subDynamicEntries)
        {
            var acc = GetOrCreate(tag);
            acc.UsedOnCurrentSub = true;
            acc.Sources.Add(source);
            if (jobLabel is not null) acc.Jobs.Add(jobLabel);
        }

        var ordered = entriesMap.Values
            .OrderByDescending(a => a.UsedOnCurrentSub)
            .ThenBy(a => a.Tag.StartsWith("id_", StringComparison.OrdinalIgnoreCase) ? 0
                : a.Tag.StartsWith("jobid:", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(a => a.Tag, StringComparer.OrdinalIgnoreCase);

        var matched = new List<object>();
        foreach (var acc in ordered)
        {
            var displayName = acc.PreferredDisplayName
                ?? (resolvedDisplayNames.TryGetValue(acc.Tag, out var locName) ? locName : null)
                ?? (acc.Jobs.Count > 0 ? string.Join(", ", acc.Jobs) : acc.Tag);

            if (query is not null &&
                !acc.Tag.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !displayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !acc.Jobs.Any(j => j.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            matched.Add(new
            {
                tag = acc.Tag,
                displayName = string.Equals(displayName, acc.Tag, StringComparison.Ordinal) ? null : displayName,
                usedOnCurrentSub = acc.UsedOnCurrentSub ? (bool?)true : null,
                jobs = acc.Jobs.Count > 0 ? acc.Jobs.ToArray() : null
            });
        }

        return PaginateCatalog("idcard", matched, limit);
    }

    private async Task<McpToolCallResult> QueryRoomNamesAsync(string? query, int limit, CancellationToken cancellationToken)
    {
        var cached = await _dispatcher.InvokeAsync(
            BaroPrefabCatalogCache.GetOrBuildRoomNames,
            cancellationToken).ConfigureAwait(false);

        var matched = new List<object>();
        for (var i = 0; i < cached.Count; i++)
        {
            var e = cached[i];
            if (query is not null &&
                !e.Key.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !e.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matched.Add(new
            {
                key = e.Key,
                displayName = e.DisplayName
            });
        }

        return PaginateCatalog("room_names", matched, limit);
    }

    private async Task<McpToolCallResult> QueryJobsAsync(string? query, int limit, CancellationToken cancellationToken)
    {
        var cached = await _dispatcher.InvokeAsync(
            BaroPrefabCatalogCache.GetOrBuildJobs,
            cancellationToken).ConfigureAwait(false);

        var matched = new List<object>();
        for (var i = 0; i < cached.Count; i++)
        {
            var e = cached[i];
            if (query is not null &&
                !e.JobId.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !e.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                !e.IdCardTags.Any(t => t.Contains(query, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            matched.Add(new
            {
                jobId = e.JobId,
                displayName = e.DisplayName,
                autoIdCardTag = $"jobid:{e.JobId}",
                hiddenJob = e.HiddenJob ? (bool?)true : null,
                idCardTags = e.IdCardTags.Length > 0 ? e.IdCardTags : null
            });
        }

        return PaginateCatalog("jobs", matched, limit);
    }

    private static string? TryResolveLocalizedIdCardTag(string tag)
    {
        var direct = TextManager.Get($"idcardtag.{tag}");
        if (direct.Loaded && !string.IsNullOrWhiteSpace(direct.Value))
        {
            return direct.Value;
        }

        if (tag.StartsWith("id_", StringComparison.OrdinalIgnoreCase))
        {
            var suffix = tag.Substring(3);
            var jobName = TextManager.Get($"jobname.{suffix}");
            if (jobName.Loaded && !string.IsNullOrWhiteSpace(jobName.Value))
            {
                return jobName.Value;
            }
            var roomName = TextManager.Get($"roomname.{suffix}");
            if (roomName.Loaded && !string.IsNullOrWhiteSpace(roomName.Value))
            {
                return roomName.Value;
            }
        }

        return null;
    }

    private sealed class IdCardTagAccumulator(string tag)
    {
        public string Tag { get; } = tag;
        public string? PreferredDisplayName { get; set; }
        public bool UsedOnCurrentSub { get; set; }
        public SortedSet<string> Jobs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public SortedSet<string> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private static McpToolCallResult PaginateCatalog(string category, List<object> entries, int limit)
    {
        var totalMatched = entries.Count;
        var page = totalMatched > limit ? entries.GetRange(0, limit) : entries;
        return McpToolCallResult.Json(new
        {
            category,
            totalMatched,
            returned = page.Count,
            truncated = page.Count < totalMatched,
            entries = page
        });
    }
}
