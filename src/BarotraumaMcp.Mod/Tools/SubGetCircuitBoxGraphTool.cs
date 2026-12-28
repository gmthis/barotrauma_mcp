using System.Text.Json;
using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Dispatch;
using BarotraumaMcp.Core.Protocol;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Tools;
using BarotraumaMcp.Mod.Editor;

namespace BarotraumaMcp.Mod.Tools;

/// <summary>
/// Reads the internal topology of a CircuitBox item using O(1) FindItemById lookup,
/// cached property attribute flags, compact null/default omission, and off-main-thread JSON serialization.
/// </summary>
public sealed class SubGetCircuitBoxGraphTool : IMcpTool
{
    private static readonly HashSet<string> AllowedArgs = new(StringComparer.Ordinal)
    {
        "itemId",
        "includeBackingProperties",
        "includeLabels"
    };

    private static readonly JsonElement Schema = DelegateMcpTool.ParseSchema(
        """
        {
          "type": "object",
          "properties": {
            "itemId": { "type": "integer", "minimum": 0, "maximum": 65535, "description": "CircuitBox Item ID." },
            "includeBackingProperties": { "type": "boolean", "default": true },
            "includeLabels": { "type": "boolean", "default": true }
          },
          "required": ["itemId"],
          "additionalProperties": false
        }
        """);

    private readonly IMainThreadDispatcher _dispatcher;

    public string Name => "sub_get_circuitbox_graph";
    public string Description => "Inspect a CircuitBox's internal topology: IO pins, internal components (backing item IDs & editable props), wires, and labels.";
    public JsonElement InputSchema => Schema;

    public SubGetCircuitBoxGraphTool(IMainThreadDispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    public async Task<McpToolCallResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken)
    {
        if (!JsonArgHelper.TryGetObject(arguments, out var argsObj, out var err) ||
            !JsonArgHelper.ValidateAllowedProperties(argsObj, AllowedArgs, out err) ||
            !JsonArgHelper.TryGetInt(argsObj, "itemId", -1, 0, ushort.MaxValue, out var rawItemId, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeBackingProperties", true, out var includeBackingProperties, out err) ||
            !JsonArgHelper.TryGetBool(argsObj, "includeLabels", true, out var includeLabels, out err))
        {
            return McpToolCallResult.Error(err ?? "Invalid arguments.");
        }

        if (rawItemId < 0)
        {
            return McpToolCallResult.Error("Missing required parameter 'itemId'.");
        }

        var itemId = (ushort)rawItemId;
        var (payload, error) = await _dispatcher.InvokeAsync(
            () => CaptureGraphOnMainThread(itemId, includeBackingProperties, includeLabels),
            cancellationToken).ConfigureAwait(false);

        return error is not null ? McpToolCallResult.Error(error) : McpToolCallResult.Json(payload!);
    }

    private static (object? Payload, string? Error) CaptureGraphOnMainThread(
        ushort itemId,
        bool includeBackingProperties,
        bool includeLabels)
    {
        if (!SubEditorContext.TryGetActiveSubmarine(out var sub, out var isSubEditor, out var error) || sub is null)
        {
            return (null, error ?? "No submarine is loaded.");
        }

        var targetItem = SubEditorContext.FindItemById(sub, itemId);
        if (targetItem is null)
        {
            return (null, $"Item {itemId} was not found on submarine '{sub.Info?.Name ?? "Unnamed"}'.");
        }

        var box = targetItem.GetComponent<CircuitBox>();
        if (box is null)
        {
            return (null, $"Item {itemId} ('{targetItem.Name}', prefab '{targetItem.Prefab?.Identifier.Value}') does not have a CircuitBox component.");
        }

        var wiresByConn = new Dictionary<CircuitBoxConnection, List<ushort>>(box.Wires.Count * 2);
        foreach (var wire in box.Wires)
        {
            if (wire.From is not null)
            {
                if (!wiresByConn.TryGetValue(wire.From, out var list))
                {
                    list = new List<ushort>(2);
                    wiresByConn[wire.From] = list;
                }
                list.Add(wire.ID);
            }
            if (wire.To is not null)
            {
                if (!wiresByConn.TryGetValue(wire.To, out var list))
                {
                    list = new List<ushort>(2);
                    wiresByConn[wire.To] = list;
                }
                list.Add(wire.ID);
            }
        }

        CircuitBoxInputOutputNode? inputNodeObj = null;
        CircuitBoxInputOutputNode? outputNodeObj = null;
        foreach (var n in box.InputOutputNodes)
        {
            if (n.NodeType == CircuitBoxInputOutputNode.Type.Input) inputNodeObj = n;
            else if (n.NodeType == CircuitBoxInputOutputNode.Type.Output) outputNodeObj = n;
        }

        var inputPins = box.Inputs.Select(c => BuildIoPinDto(c, inputNodeObj, wiresByConn)).ToArray();
        var outputPins = box.Outputs.Select(c => BuildIoPinDto(c, outputNodeObj, wiresByConn)).ToArray();

        var orderedComps = box.Components.ToList();
        orderedComps.Sort(static (a, b) => a.ID.CompareTo(b.ID));

        var components = new List<object>(orderedComps.Count);
        foreach (var comp in orderedComps)
        {
            var backingItem = comp.Item;
            var pins = new List<object>(comp.Connectors.Length);
            foreach (var conn in comp.Connectors)
            {
                ushort[]? wids = null;
                if (wiresByConn.TryGetValue(conn, out var list) && list.Count > 0)
                {
                    list.Sort();
                    wids = list.ToArray();
                }

                var full = conn is CircuitBoxNodeConnection nc && !nc.HasAvailableSlots;
                pins.Add(new
                {
                    name = conn.Name,
                    isOutput = conn.IsOutput ? (bool?)true : null,
                    hasAvailableSlots = full ? (bool?)false : null,
                    connectedWireIds = wids
                });
            }

            List<object>? properties = null;
            if (includeBackingProperties && backingItem is { Removed: false })
            {
                var extracted = ExtractBackingComponentProperties(backingItem);
                if (extracted.Count > 0) properties = extracted;
            }

            components.Add(new
            {
                componentId = comp.ID,
                backingItemId = backingItem is { Removed: false } ? (ushort?)backingItem.ID : null,
                prefabId = backingItem?.Prefab?.Identifier.Value ?? string.Empty,
                name = backingItem?.Name ?? comp.Label.Value.Value,
                position = SubEditorContext.ToPoint2Dto(comp.Position),
                pins,
                properties
            });
        }

        var orderedWires = box.Wires.ToList();
        orderedWires.Sort(static (a, b) => a.ID.CompareTo(b.ID));
        var wires = new List<object>(orderedWires.Count);
        foreach (var wire in orderedWires)
        {
            wires.Add(new
            {
                wireId = wire.ID,
                from = DescribeEndpoint(wire.From),
                to = DescribeEndpoint(wire.To),
                wirePrefabId = wire.UsedItemPrefab?.Identifier.Value
            });
        }

        object[]? labels = null;
        if (includeLabels && box.Labels.Count > 0)
        {
            var orderedLabels = box.Labels.ToList();
            orderedLabels.Sort(static (a, b) => a.ID.CompareTo(b.ID));
            labels = orderedLabels.Select(l => (object)new
            {
                labelId = l.ID,
                header = string.IsNullOrEmpty(l.HeaderText.Value) ? null : l.HeaderText.Value,
                body = string.IsNullOrEmpty(l.BodyText.Value) ? null : l.BodyText.Value,
                position = SubEditorContext.ToPoint2Dto(l.Position),
                size = SubEditorContext.ToPoint2Dto(l.Size)
            }).ToArray();
        }

        return (new
        {
            isSubEditor,
            itemId = targetItem.ID,
            name = targetItem.Name,
            prefabId = targetItem.Prefab?.Identifier.Value ?? string.Empty,
            locked = box.Locked ? (bool?)true : null,
            isFull = box.IsFull ? (bool?)true : null,
            inputNode = new
            {
                position = inputNodeObj is not null ? SubEditorContext.ToPoint2Dto(inputNodeObj.Position) : new Point2Dto(0, 0),
                pins = inputPins
            },
            outputNode = new
            {
                position = outputNodeObj is not null ? SubEditorContext.ToPoint2Dto(outputNodeObj.Position) : new Point2Dto(0, 0),
                pins = outputPins
            },
            components,
            wires,
            labels
        }, null);
    }

    private static object BuildIoPinDto(
        CircuitBoxConnection conn,
        CircuitBoxInputOutputNode? ioNode,
        Dictionary<CircuitBoxConnection, List<ushort>> wiresByConn)
    {
        string? labelOverride = null;
        if (ioNode?.ConnectionLabelOverrides is not null &&
            ioNode.ConnectionLabelOverrides.TryGetValue(conn.Name, out var overridden) &&
            !string.IsNullOrEmpty(overridden))
        {
            labelOverride = overridden;
        }

        ushort[]? wids = null;
        if (wiresByConn.TryGetValue(conn, out var list) && list.Count > 0)
        {
            list.Sort();
            wids = list.ToArray();
        }

        return new
        {
            name = conn.Name,
            labelOverride,
            isOutputInsideBox = conn.IsOutput ? (bool?)true : null,
            connectedWireIds = wids
        };
    }

    private static object DescribeEndpoint(CircuitBoxConnection? conn)
    {
        if (conn is null)
        {
            return new { nodeType = "unknown", pin = string.Empty };
        }

        if (conn is CircuitBoxNodeConnection nc)
        {
            return new
            {
                nodeType = "component",
                componentId = (ushort?)nc.Component.ID,
                pin = nc.Name
            };
        }

        if (conn is CircuitBoxInputConnection)
        {
            return new { nodeType = "input", pin = conn.Name };
        }

        if (conn is CircuitBoxOutputConnection)
        {
            return new { nodeType = "output", pin = conn.Name };
        }

        return new { nodeType = conn.GetType().Name, pin = conn.Name };
    }

    private static List<object> ExtractBackingComponentProperties(Item backingItem)
    {
        var result = new List<object>();
        foreach (var comp in backingItem.Components)
        {
            if (comp is ConnectionPanel or Holdable or Pickable) continue;
            if (comp.SerializableProperties is null || comp.SerializableProperties.Count == 0) continue;

            var props = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var sp in comp.SerializableProperties.Values)
            {
                if (sp is null) continue;
                var flags = ItemComponentPropertyHelper.GetPropertyFlags(sp);
                if (!flags.IsEditable) continue;

                if (SubEditorContext.TryGetSerializablePropertyValue(sp, comp, out var rawVal))
                {
                    props[sp.Name] = SubEditorContext.FormatPropertyValue(rawVal);
                }
            }

            if (props.Count > 0)
            {
                result.Add(new
                {
                    component = comp.GetType().Name,
                    values = props
                });
            }
        }

        return result;
    }
}
