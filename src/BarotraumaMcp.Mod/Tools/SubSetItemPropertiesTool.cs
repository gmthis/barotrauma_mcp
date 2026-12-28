using System.Text.Json;
using System.Text.Json.Serialization;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Core.Undo;
using BarotraumaMcp.Mod.Config;
using BarotraumaMcp.Mod.Editor;
using BarotraumaMcp.Mod.Undo;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Batch-edits SerializableProperties on Items and ItemComponents in the Submarine Editor,
/// supporting automatic type conversion, dryRun validation, side-effect refreshes, and undo history.
/// </summary>
public sealed class SubSetItemPropertiesTool : IMcpTool
{
    private const int MinEdits = 1;
    private const int MaxEdits = 200;
    private const int MaxTotalPropertyWrites = 2000;
    private const int MaxCandidateNamesInError = 20;
    private const int MaxEchoStringLength = 240;

    private static readonly HashSet<string> AllowedTopArgs = new(StringComparer.Ordinal)
    {
        "dryRun",
        "allowSerializable",
        "allowNonEditable",
        "readBackProperties",
        "coordinateSpace",
        "edits"
    };

    private static readonly HashSet<string> AllowedEditArgs = new(StringComparer.Ordinal)
    {
        "itemIds",
        "component",
        "componentIndex",
        "properties"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "dryRun": { "type": "boolean", "description": "Validate only (default false)." },
            "allowSerializable": { "type": "boolean", "description": "Allow writable [Serialize] properties (default true)." },
            "allowNonEditable": { "type": "boolean", "description": "Allow internal/ReadOnly properties (default false)." },
            "readBackProperties": {
              "type": "array",
              "items": { "type": "string" },
              "description": "Property names to read back after writing."
            },
            "coordinateSpace": { "type": "string", "enum": ["default", "mapped", "native"] },
            "edits": {
              "type": "array",
              "minItems": 1,
              "maxItems": 200,
              "items": {
                "type": "object",
                "properties": {
                  "itemIds": {
                    "type": "array",
                    "items": { "type": "integer", "minimum": 0, "maximum": 65535 },
                    "minItems": 1
                  },
                  "component": { "type": "string", "description": "ItemComponent class name; omit to edit Item directly." },
                  "componentIndex": { "type": "integer", "minimum": 0, "description": "0-based index among same-type components." },
                  "properties": { "type": "object", "description": "Map of property name -> new value (supports virtual Item.Position)." }
                },
                "required": ["itemIds", "properties"],
                "additionalProperties": false
              }
            }
          },
          "required": ["edits"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;
    private readonly McpUndoManager _undoManager;
    private readonly Func<ModRuntimeConfig> _configProvider;
    private readonly Action<string> _logInfo;

    public string Name => "sub_set_item_properties";
    public string Description => "Batch-set SerializableProperties on Items/ItemComponents with type conversion, clamp warnings, post-write diagnostics (e.g. BaroPLC), optional readBackProperties, dryRun, and mcp_undo.";
    public JsonElement InputSchema => Schema;

    public SubSetItemPropertiesTool(
        IMainThreadDispatcher dispatcher,
        McpUndoManager undoManager,
        Func<ModRuntimeConfig> configProvider,
        Action<string> logInfo)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _undoManager = undoManager ?? throw new ArgumentNullException(nameof(undoManager));
        _configProvider = configProvider ?? throw new ArgumentNullException(nameof(configProvider));
        _logInfo = logInfo ?? throw new ArgumentNullException(nameof(logInfo));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedTopArgs, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "dryRun", false, out var dryRun, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "allowSerializable", true, out var allowSerializable, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "allowNonEditable", false, out var allowNonEditable, out err) ||
            !JsonArgHelper.TryGetStringSet(argsObj, "readBackProperties", out var readBackProperties, out err) ||
            !JsonArgHelper.TryGetCoordinateSpace(argsObj, out var coordinateSpace, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (!TryParseEdits(argsObj, out var edits, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid 'edits' parameter.");
        }

        var (response, error) = await _dispatcher.InvokeAsync(
            () => ExecuteOnMainThread(dryRun, allowSerializable, allowNonEditable, readBackProperties, edits, coordinateSpace),
            cancellationToken).ConfigureAwait(false);

        return error is not null
            ? McpToolCallResult.Error(error)
            : McpToolCallResult.Json(response!);
    }

    private (SubSetItemPropertiesResponse? Response, string? Error) ExecuteOnMainThread(
        bool dryRun,
        bool allowSerializable,
        bool allowNonEditable,
        HashSet<string>? readBackProperties,
        List<ParsedEditGroup> edits,
        string coordinateSpace)
    {
        if (!SubEditorContext.TryGetEditableSubmarine(out var sub, out var guardError) || sub is null)
        {
            return (null, guardError ?? "Submarine Editor is not active.");
        }

        var mapper = CoordinateMapperExtensions.FromConfig(_configProvider(), coordinateSpace);

        var results = new List<PropertyEditResultDto>();
        var undoActions = new List<IMcpUndoAction>();
        var modifiedItems = new HashSet<Item>();
        var itemsNeedingHullRefresh = new HashSet<Item>();
        var modifiedTargets = new List<(Item Item, object Target, string TargetLabel)>();
        var seenTargets = new HashSet<(ushort ItemId, object Target)>();
        var hintedMissingProps = new HashSet<(int EditIndex, string TargetType, string PropName)>();
        var requested = 0;
        var succeeded = 0;
        var failed = 0;
        var clamped = 0;
        var flatIndex = 0;

        for (var editIndex = 0; editIndex < edits.Count; editIndex++)
        {
            var group = edits[editIndex];
            var targetLabel = string.IsNullOrEmpty(group.ComponentName)
                ? "Item"
                : (group.ComponentIndex > 0 ? $"{group.ComponentName}[{group.ComponentIndex}]" : group.ComponentName);

            foreach (var itemId in group.ItemIds)
            {
                var item = SubEditorContext.FindItemById(sub, itemId);
                if (item is null || item.Removed)
                {
                    foreach (var (propName, _) in group.Properties)
                    {
                        requested++;
                        failed++;
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: propName,
                            Ok: false,
                            OldValue: null,
                            NewValue: null,
                            Error: $"Item {itemId} not found on current submarine."));
                    }
                    continue;
                }

                object targetObj;
                Dictionary<Identifier, SerializableProperty>? propMap;

                if (string.IsNullOrEmpty(group.ComponentName))
                {
                    targetObj = item;
                    propMap = item.SerializableProperties ?? SerializableProperty.GetProperties(item);
                }
                else
                {
                    if (!TryResolveComponent(item, group.ComponentName, group.ComponentIndex, out var comp, out var compError) || comp is null)
                    {
                        foreach (var (propName, _) in group.Properties)
                        {
                            requested++;
                            failed++;
                            results.Add(new PropertyEditResultDto(
                                Index: flatIndex++,
                                EditIndex: editIndex,
                                ItemId: itemId,
                                Target: targetLabel,
                                Property: propName,
                                Ok: false,
                                OldValue: null,
                                NewValue: null,
                                Error: compError));
                        }
                        continue;
                    }

                    targetObj = comp;
                    propMap = comp.SerializableProperties ?? SerializableProperty.GetProperties(comp);
                }

                foreach (var (propName, rawJson) in group.Properties)
                {
                    requested++;

                    if (ReferenceEquals(targetObj, item) &&
                        string.Equals(propName, "Position", StringComparison.OrdinalIgnoreCase))
                    {
                        HandleVirtualPositionEdit(
                            flatIndex++, editIndex, item, rawJson, dryRun, mapper,
                            results, undoActions, modifiedItems, ref succeeded, ref failed);
                        continue;
                    }

                    if (!TryFindSerializableProperty(propMap, propName, out var sp) || sp is null)
                    {
                        failed++;
                        var hint = string.Empty;
                        if (hintedMissingProps.Add((editIndex, targetObj.GetType().Name, propName)))
                        {
                            var candidates = GetCandidatePropertyNames(propMap, allowSerializable, allowNonEditable);
                            if (candidates.Length > 0)
                            {
                                hint = $" Available: {string.Join(", ", candidates)}.";
                            }
                        }
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: propName,
                            Ok: false,
                            OldValue: null,
                            NewValue: null,
                            Error: $"Property '{propName}' not found on {targetLabel} (item {itemId}).{hint}"));
                        continue;
                    }

                    var flags = ItemComponentPropertyHelper.GetPropertyFlags(sp);
                    if (!PropertyInspectionPolicy.CanWriteProperty(
                            flags.IsEditable,
                            flags.IsReadOnlyEditable,
                            flags.HasSerialize,
                            allowSerializable,
                            allowNonEditable,
                            out var denialReason))
                    {
                        failed++;
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: sp.Name,
                            Ok: false,
                            OldValue: null,
                            NewValue: null,
                            Error: $"Property '{sp.Name}' on {targetLabel} (item {itemId}) is {denialReason}"));
                        continue;
                    }

                    if (sp.PropertyInfo is null || !sp.PropertyInfo.CanWrite)
                    {
                        failed++;
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: sp.Name,
                            Ok: false,
                            OldValue: null,
                            NewValue: null,
                            Error: $"Property '{sp.Name}' on {targetLabel} (item {itemId}) is read-only."));
                        continue;
                    }

                    if (!BaroPropertyConverter.TryConvert(rawJson, sp.PropertyType, out var convertedValue, out var convertError))
                    {
                        failed++;
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: sp.Name,
                            Ok: false,
                            OldValue: null,
                            NewValue: null,
                            Error: $"Invalid value for '{sp.Name}' ({PropertyValueFormatter.FormatTypeName(sp.PropertyType)}): {convertError}"));
                        continue;
                    }

                    var isItemRect = ReferenceEquals(targetObj, item) &&
                                     string.Equals(sp.Name, "Rect", StringComparison.OrdinalIgnoreCase) &&
                                     convertedValue is Rectangle;
                    var valueToApply = isItemRect
                        ? (object)mapper.ToNativeXnaRect((Rectangle)convertedValue!)
                        : convertedValue;

                    if (!SubEditorContext.TryGetSerializablePropertyValue(sp, targetObj, out var oldRawValue))
                    {
                        failed++;
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: sp.Name,
                            Ok: false,
                            OldValue: null,
                            NewValue: null,
                            Error: $"Could not read current value of '{sp.Name}' on item {itemId}."));
                        continue;
                    }

                    var oldFormatted = mapper.FormatItemPropertyValue(targetObj, sp.Name, oldRawValue);
                    var plannedFormatted = mapper.FormatItemPropertyValue(targetObj, sp.Name, valueToApply);

                    if (dryRun)
                    {
                        succeeded++;
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: sp.Name,
                            Ok: true,
                            OldValue: TruncateForResponse(oldFormatted),
                            NewValue: TruncateForResponse(plannedFormatted),
                            Error: null));
                        continue;
                    }

                    var oldPosition = item.Position;
                    if (!BaroPropertyConverter.TryApply(targetObj, sp, valueToApply, out var applyError))
                    {
                        failed++;
                        results.Add(new PropertyEditResultDto(
                            Index: flatIndex++,
                            EditIndex: editIndex,
                            ItemId: itemId,
                            Target: targetLabel,
                            Property: sp.Name,
                            Ok: false,
                            OldValue: TruncateForResponse(oldFormatted),
                            NewValue: null,
                            Error: applyError));
                        continue;
                    }

                    if (ApplyPostSetWireShift(item, targetObj, sp.Name, oldPosition))
                    {
                        itemsNeedingHullRefresh.Add(item);
                    }
                    modifiedItems.Add(item);
                    if (seenTargets.Add((item.ID, targetObj)))
                    {
                        modifiedTargets.Add((item, targetObj, targetLabel));
                    }

                    var actualNewRaw = SubEditorContext.TryGetSerializablePropertyValue(sp, targetObj, out var readBack)
                        ? readBack
                        : valueToApply;
                    var actualFormatted = mapper.FormatItemPropertyValue(targetObj, sp.Name, actualNewRaw);
                    var isTagsProp = ReferenceEquals(targetObj, item) &&
                                     string.Equals(sp.Name, "Tags", StringComparison.OrdinalIgnoreCase);
                    var clampCheck = PropertyClampDetector.Check(
                        plannedFormatted,
                        actualFormatted,
                        ignoreCase: isTagsProp || IsCaseInsensitivePropertyType(sp.PropertyType),
                        unorderedCommaSet: isTagsProp);
                    if (clampCheck.IsClamped)
                    {
                        clamped++;
                    }

                    var capturedItem = item;
                    var capturedTarget = targetObj;
                    var capturedSp = sp;
                    var capturedOldRaw = oldRawValue;
                    var capturedLabel = targetLabel;

                    undoActions.Add(new DelegateUndoAction(
                        $"Restore {capturedLabel}.{capturedSp.Name} on item {capturedItem.ID}",
                        () =>
                        {
                            if (capturedItem.Removed)
                            {
                                return new UndoActionOutcome(false, string.Empty,
                                    $"Item {capturedItem.ID} was removed; cannot restore {capturedLabel}.{capturedSp.Name}.");
                            }

                            var posBeforeUndo = capturedItem.Position;
                            if (!BaroPropertyConverter.TryApply(capturedTarget, capturedSp, capturedOldRaw, out var undoErr))
                            {
                                return new UndoActionOutcome(false, string.Empty, undoErr);
                            }

                            if (ApplyPostSetWireShift(capturedItem, capturedTarget, capturedSp.Name, posBeforeUndo))
                            {
                                capturedItem.FindHull();
                            }
                            return new UndoActionOutcome(true,
                                $"Restored {capturedLabel}.{capturedSp.Name} on #{capturedItem.ID}.");
                        }));

                    succeeded++;
                    results.Add(new PropertyEditResultDto(
                        Index: flatIndex++,
                        EditIndex: editIndex,
                        ItemId: itemId,
                        Target: targetLabel,
                        Property: sp.Name,
                        Ok: true,
                        OldValue: TruncateForResponse(oldFormatted),
                        NewValue: TruncateForResponse(actualFormatted),
                        Error: null,
                        Clamped: clampCheck.IsClamped ? true : null,
                        Warning: clampCheck.Warning));
                }
            }
        }

        if (!dryRun && itemsNeedingHullRefresh.Count > 0)
        {
            foreach (var it in itemsNeedingHullRefresh)
            {
                if (!it.Removed) it.FindHull();
            }
        }

        List<ComponentDiagnosticDto>? componentDiagnostics = null;
        if (!dryRun && modifiedTargets.Count > 0)
        {
            componentDiagnostics = BuildPostWriteDiagnostics(modifiedTargets, readBackProperties, mapper);
        }

        string? undoToken = null;
        if (!dryRun && undoActions.Count > 0)
        {
            var modifiedSnapshot = modifiedItems.ToArray();
            SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot);
            var description = $"Updated {succeeded} property value(s) across {modifiedSnapshot.Length} item(s)";
            var entry = _undoManager.RecordBatch(
                sub,
                Name,
                description,
                undoActions,
                onBatchUndone: () => SubEditorContext.RefreshEditorHudIfSelected(modifiedSnapshot));
            undoToken = entry.UndoToken;
            _logInfo($"{Name}: {succeeded}/{requested} property change(s) applied across {modifiedSnapshot.Length} item(s) (undo={undoToken}).");
        }

        return (new SubSetItemPropertiesResponse(
            CoordinateSpace: mapper.EffectiveSpace,
            DryRun: dryRun,
            UndoToken: undoToken,
            Summary: new BatchSummaryDto(requested, succeeded, failed, clamped > 0 ? clamped : null),
            Results: results,
            ComponentDiagnostics: componentDiagnostics is { Count: > 0 } ? componentDiagnostics : null), null);
    }

    private static object? TruncateForResponse(object? value)
    {
        if (value is string s && s.Length > MaxEchoStringLength)
        {
            return $"{s[..200]}... [truncated, total {s.Length} chars]";
        }
        return value;
    }

    private static void HandleVirtualPositionEdit(
        int flatIndex,
        int editIndex,
        Item item,
        JsonElement rawJson,
        bool dryRun,
        CoordinateMapper mapper,
        List<PropertyEditResultDto> results,
        List<IMcpUndoAction> undoActions,
        HashSet<Item> modifiedItems,
        ref int succeeded,
        ref int failed)
    {
        if (!PropertyValueConverter.TryParseVector2(rawJson, out var targetVec, out var parseErr))
        {
            failed++;
            results.Add(new PropertyEditResultDto(
                Index: flatIndex,
                EditIndex: editIndex,
                ItemId: item.ID,
                Target: "Item",
                Property: "Position",
                Ok: false,
                OldValue: null,
                NewValue: null,
                Error: $"Invalid value for 'Position' (Vector2): {parseErr}"));
            return;
        }

        var oldNativePos = item.Position;
        var inputTargetPos = new Vector2(targetVec.X, targetVec.Y);
        var targetNativePos = mapper.ToNativeVector2(inputTargetPos);
        var oldFormatted = SubEditorContext.FormatPropertyValue(mapper.FromNativeVector2(oldNativePos));
        var plannedFormatted = SubEditorContext.FormatPropertyValue(mapper.FromNativeVector2(targetNativePos));

        if (dryRun)
        {
            succeeded++;
            results.Add(new PropertyEditResultDto(
                Index: flatIndex,
                EditIndex: editIndex,
                ItemId: item.ID,
                Target: "Item",
                Property: "Position",
                Ok: true,
                OldValue: oldFormatted,
                NewValue: plannedFormatted,
                Error: null));
            return;
        }

        var delta = targetNativePos - oldNativePos;
        if (delta.LengthSquared() > 1e-6f)
        {
            item.Move(delta, ignoreContacts: true);
        }
        modifiedItems.Add(item);

        var capturedItem = item;
        var capturedOldPos = oldNativePos;
        undoActions.Add(new DelegateUndoAction(
            $"Restore Position of item {capturedItem.ID}",
            () =>
            {
                if (capturedItem.Removed)
                {
                    return new UndoActionOutcome(false, string.Empty, $"Item {capturedItem.ID} was removed.");
                }
                var revertDelta = capturedOldPos - capturedItem.Position;
                if (revertDelta.LengthSquared() > 1e-6f)
                {
                    capturedItem.Move(revertDelta, ignoreContacts: true);
                }
                return new UndoActionOutcome(true, $"Restored Position of #{capturedItem.ID}.");
            }));

        succeeded++;
        results.Add(new PropertyEditResultDto(
            Index: flatIndex,
            EditIndex: editIndex,
            ItemId: item.ID,
            Target: "Item",
            Property: "Position",
            Ok: true,
            OldValue: oldFormatted,
            NewValue: SubEditorContext.FormatPropertyValue(mapper.FromNativeVector2(item.Position)),
            Error: null));
    }

    private static bool ApplyPostSetWireShift(Item item, object target, string propertyName, Vector2 positionBefore)
    {
        if (!ReferenceEquals(target, item))
        {
            return false;
        }

        if (string.Equals(propertyName, "Rect", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(propertyName, "Scale", StringComparison.OrdinalIgnoreCase))
        {
            var delta = item.Position - positionBefore;
            if (delta.LengthSquared() > 1e-6f)
            {
                item.GetComponent<ConnectionPanel>()?.MoveConnectedWires(delta);
            }
            return true;
        }

        return false;
    }

    private static bool TryResolveComponent(
        Item item,
        string componentName,
        int componentIndex,
        out ItemComponent? component,
        out string? error)
    {
        component = null;
        error = null;

        var comps = item.Components;
        if (comps is null || comps.Count == 0)
        {
            error = $"Item {item.ID} ({item.Name}) has no ItemComponents.";
            return false;
        }

        var matchedCount = 0;
        for (var i = 0; i < comps.Count; i++)
        {
            if (string.Equals(comps[i].GetType().Name, componentName, StringComparison.OrdinalIgnoreCase))
            {
                if (matchedCount == componentIndex)
                {
                    component = comps[i];
                    return true;
                }
                matchedCount++;
            }
        }

        if (matchedCount == 0)
        {
            var available = comps
                .Select(c => c.GetType().Name)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .Take(MaxCandidateNamesInError);
            error = $"Component '{componentName}' not found on item {item.ID} ({item.Name}). Available: {string.Join(", ", available)}.";
            return false;
        }

        error = $"componentIndex {componentIndex} out of range for '{componentName}' on item {item.ID} (found {matchedCount}).";
        return false;
    }

    private static bool TryFindSerializableProperty(
        Dictionary<Identifier, SerializableProperty>? propMap,
        string propName,
        out SerializableProperty? property)
    {
        property = null;
        if (propMap is null || propMap.Count == 0)
        {
            return false;
        }

        if (propMap.TryGetValue(new Identifier(propName), out var direct) && direct is not null)
        {
            property = direct;
            return true;
        }

        foreach (var sp in propMap.Values)
        {
            if (sp is not null && string.Equals(sp.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                property = sp;
                return true;
            }
        }

        return false;
    }

    private static bool IsCaseInsensitivePropertyType(Type? propertyType)
    {
        if (propertyType is null) return false;
        var effective = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        return effective == typeof(Identifier) ||
               effective == typeof(LanguageIdentifier) ||
               effective == typeof(Identifier[]);
    }

    private static string[] GetCandidatePropertyNames(
        Dictionary<Identifier, SerializableProperty>? propMap,
        bool allowSerializable,
        bool allowNonEditable)
    {
        if (propMap is null || propMap.Count == 0)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>(Math.Min(propMap.Count, MaxCandidateNamesInError));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sp in propMap.Values)
        {
            if (sp is null || string.IsNullOrEmpty(sp.Name) || sp.PropertyInfo is not { CanWrite: true })
            {
                continue;
            }
            if (!allowNonEditable)
            {
                var flags = ItemComponentPropertyHelper.GetPropertyFlags(sp);
                if (flags.IsReadOnlyEditable) continue;
                if (!flags.IsEditable && !(allowSerializable && flags.HasSerialize)) continue;
            }

            if (seen.Add(sp.Name))
            {
                list.Add(sp.Name);
            }
        }

        list.Sort(StringComparer.OrdinalIgnoreCase);
        if (list.Count > MaxCandidateNamesInError)
        {
            list.RemoveRange(MaxCandidateNamesInError, list.Count - MaxCandidateNamesInError);
        }
        return list.ToArray();
    }

    private static bool TryParseEdits(JsonElement argsObj, out List<ParsedEditGroup> edits, out string? error)
    {
        edits = [];
        error = null;

        if (argsObj.ValueKind != JsonValueKind.Object || !argsObj.TryGetProperty("edits", out var editsProp) ||
            editsProp.ValueKind != JsonValueKind.Array)
        {
            error = "Missing required parameter 'edits' (must be a non-empty array).";
            return false;
        }

        var count = editsProp.GetArrayLength();
        if (count < MinEdits || count > MaxEdits)
        {
            error = $"Parameter 'edits' must contain between {MinEdits} and {MaxEdits} group(s) (got {count}).";
            return false;
        }

        edits = new List<ParsedEditGroup>(count);
        var totalPlannedWrites = 0;
        var idx = 0;
        foreach (var elem in editsProp.EnumerateArray())
        {
            if (elem.ValueKind != JsonValueKind.Object)
            {
                error = $"edits[{idx}] must be a JSON object.";
                return false;
            }

            if (!JsonArgHelper.ValidateAllowedProperties(elem, AllowedEditArgs, out error) ||
                !JsonArgHelper.TryGetUShortList(elem, "itemIds", true, 1, 200, out var itemIds, out error) ||
                !JsonArgHelper.TryGetString(elem, "component", out var compName, out error) ||
                !JsonArgHelper.TryGetInt(elem, "componentIndex", 0, 0, 100, out var compIndex, out error))
            {
                error = $"edits[{idx}]: {error}";
                return false;
            }

            if (!elem.TryGetProperty("properties", out var propsObj) || propsObj.ValueKind != JsonValueKind.Object)
            {
                error = $"edits[{idx}]: missing required object 'properties'.";
                return false;
            }

            var propList = new List<(string Name, JsonElement Value)>();
            foreach (var prop in propsObj.EnumerateObject())
            {
                propList.Add((prop.Name, prop.Value.Clone()));
            }

            if (propList.Count == 0)
            {
                error = $"edits[{idx}]: 'properties' object must contain at least one property to set.";
                return false;
            }

            var distinctIds = itemIds!.Distinct().ToArray();
            totalPlannedWrites += distinctIds.Length * propList.Count;
            if (totalPlannedWrites > MaxTotalPropertyWrites)
            {
                error = $"Total planned property writes ({totalPlannedWrites}) exceeds limit ({MaxTotalPropertyWrites}). Split into smaller batches.";
                return false;
            }

            edits.Add(new ParsedEditGroup(
                ItemIds: distinctIds,
                ComponentName: string.IsNullOrWhiteSpace(compName) ? null : compName.Trim(),
                ComponentIndex: compIndex,
                Properties: propList));

            idx++;
        }

        return true;
    }

    private sealed record ParsedEditGroup(
        ushort[] ItemIds,
        string? ComponentName,
        int ComponentIndex,
        List<(string Name, JsonElement Value)> Properties);

    private sealed record BatchSummaryDto(
        [property: JsonPropertyName("requested")] int Requested,
        [property: JsonPropertyName("succeeded")] int Succeeded,
        [property: JsonPropertyName("failed")] int Failed,
        [property: JsonPropertyName("clamped")] int? Clamped = null);

    private sealed record PropertyEditResultDto(
        [property: JsonPropertyName("index")] int Index,
        [property: JsonPropertyName("editIndex")] int EditIndex,
        [property: JsonPropertyName("itemId")] ushort ItemId,
        [property: JsonPropertyName("target")] string Target,
        [property: JsonPropertyName("property")] string Property,
        [property: JsonPropertyName("ok")] bool Ok,
        [property: JsonPropertyName("oldValue")] object? OldValue,
        [property: JsonPropertyName("newValue")] object? NewValue,
        [property: JsonPropertyName("error")] string? Error,
        [property: JsonPropertyName("clamped")] bool? Clamped = null,
        [property: JsonPropertyName("warning")] string? Warning = null);

    private static List<ComponentDiagnosticDto> BuildPostWriteDiagnostics(
        List<(Item Item, object Target, string TargetLabel)> modifiedTargets,
        HashSet<string>? readBackProperties,
        CoordinateMapper mapper)
    {
        var diagnostics = new List<ComponentDiagnosticDto>();

        foreach (var (item, target, targetLabel) in modifiedTargets)
        {
            var plcDiag = PropertyInspectionPolicy.TryBuildPlcDiagnostic(target);
            string? logicHint = plcDiag?.LogicHint;
            if (logicHint is null && target is ItemComponent)
            {
                logicHint = SubGetWiringGraphTool.BuildLogicHint(item);
            }

            Dictionary<string, object?>? readBack = null;
            if (readBackProperties is { Count: > 0 })
            {
                readBack = new Dictionary<string, object?>(StringComparer.Ordinal);
                var propMap = target is Item it
                    ? (it.SerializableProperties ?? SerializableProperty.GetProperties(it))
                    : target is ItemComponent comp
                        ? (comp.SerializableProperties ?? SerializableProperty.GetProperties(comp))
                        : SerializableProperty.GetProperties(target);

                foreach (var propName in readBackProperties.OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    if (TryFindSerializableProperty(propMap, propName, out var sp) && sp is not null &&
                        SubEditorContext.TryGetSerializablePropertyValue(sp, target, out var val))
                    {
                        readBack[sp.Name] = mapper.FormatItemPropertyValue(target, sp.Name, val);
                    }
                }
            }

            if (plcDiag is not null || logicHint is not null || readBack is { Count: > 0 })
            {
                diagnostics.Add(new ComponentDiagnosticDto(
                    ItemId: item.ID,
                    Target: targetLabel,
                    IsCompiledOk: plcDiag?.IsCompiledOk,
                    CompileSummary: plcDiag?.CompileSummary,
                    LastCompileErrorText: plcDiag?.LastCompileErrorText,
                    LogicHint: logicHint,
                    ReadBack: readBack is { Count: > 0 } ? readBack : null));
            }
        }

        return diagnostics;
    }

    private sealed record ComponentDiagnosticDto(
        [property: JsonPropertyName("itemId")] ushort ItemId,
        [property: JsonPropertyName("target")] string Target,
        [property: JsonPropertyName("isCompiledOk")] bool? IsCompiledOk,
        [property: JsonPropertyName("compileSummary")] string? CompileSummary,
        [property: JsonPropertyName("lastCompileErrorText")] string? LastCompileErrorText,
        [property: JsonPropertyName("logicHint")] string? LogicHint,
        [property: JsonPropertyName("readBack")] IReadOnlyDictionary<string, object?>? ReadBack);

    private sealed record SubSetItemPropertiesResponse(
        [property: JsonPropertyName("coordinateSpace")] string CoordinateSpace,
        [property: JsonPropertyName("dryRun")] bool DryRun,
        [property: JsonPropertyName("undoToken")] string? UndoToken,
        [property: JsonPropertyName("summary")] BatchSummaryDto Summary,
        [property: JsonPropertyName("results")] IReadOnlyList<PropertyEditResultDto> Results,
        [property: JsonPropertyName("componentDiagnostics")] IReadOnlyList<ComponentDiagnosticDto>? ComponentDiagnostics = null);
}
