using Barotrauma;
using Barotrauma.Items.Components;
using BarotraumaMcp.Core.Submarine;
using BarotraumaMcp.Core.Undo;
using Microsoft.Xna.Framework;

namespace BarotraumaMcp.Mod.Editor;

/// <summary>
/// Shared helper for putting, moving, validating, and recursively spawning items inside
/// Barotrauma ItemContainer inventories (used by sub_edit_inventory and sub_spawn_item).
/// </summary>
public static class InventoryEditHelper
{
    public const int MaxNestedDepth = 4;

    public static bool TryResolveContainer(
        Item containerItem,
        int containerIndex,
        out ItemContainer? container,
        out string? error)
    {
        container = null;
        error = null;

        var comps = containerItem.Components;
        var matchedCount = 0;
        if (comps is not null)
        {
            for (var i = 0; i < comps.Count; i++)
            {
                if (comps[i] is ItemContainer ic)
                {
                    if (matchedCount == containerIndex)
                    {
                        container = ic;
                    }
                    matchedCount++;
                }
            }
        }

        if (matchedCount == 0)
        {
            error = $"Item {containerItem.ID} ({containerItem.Name}) does not have an ItemContainer component.";
            return false;
        }

        if (container is null || containerIndex < 0 || containerIndex >= matchedCount)
        {
            error = $"containerIndex {containerIndex} out of range for item {containerItem.ID} ({containerItem.Name}, has {matchedCount} ItemContainer component(s)).";
            container = null;
            return false;
        }

        if (container.Inventory is null)
        {
            error = $"ItemContainer[{containerIndex}] on item {containerItem.ID} ({containerItem.Name}) has no initialized Inventory.";
            container = null;
            return false;
        }

        return true;
    }

    public static bool ValidatePutPrefabForDryRun(
        ItemPrefab prefab,
        ItemContainer container,
        int? slotIndex,
        int count,
        float? condition,
        bool force,
        out string? error)
    {
        error = null;
        var inv = container.Inventory;
        if (inv is null)
        {
            error = $"Container item {container.Item.ID} has no initialized Inventory.";
            return false;
        }

        if (slotIndex.HasValue && (slotIndex.Value < 0 || slotIndex.Value >= inv.Capacity))
        {
            error = $"slotIndex {slotIndex.Value} out of range for container {container.Item.ID} (capacity={inv.Capacity}, valid 0..{inv.Capacity - 1}).";
            return false;
        }

        if (force)
        {
            if (slotIndex.HasValue)
            {
                return true;
            }
            if (inv.EmptySlotCount < count)
            {
                error = $"Container {container.Item.ID} ({container.Item.Name}) has only {inv.EmptySlotCount} empty slot(s) for {count} forced item(s) (capacity={inv.Capacity}).";
                return false;
            }
            return true;
        }

        if (slotIndex.HasValue)
        {
            if (!container.CanBeContained(prefab, slotIndex.Value))
            {
                error = BuildRestrictionError(prefab.Identifier.Value, container, slotIndex);
                return false;
            }

            var canPut = inv.HowManyCanBePut(prefab, slotIndex.Value, condition, ignoreItemsInSlot: false);
            if (canPut < count)
            {
                error = $"Slot {slotIndex.Value} of container {container.Item.ID} ({container.Item.Name}) can accept at most {canPut} '{prefab.Identifier.Value}' (requested {count}).";
                return false;
            }
            return true;
        }

        if (!container.CanBeContained(prefab))
        {
            error = BuildRestrictionError(prefab.Identifier.Value, container, null);
            return false;
        }

        var totalCanPut = inv.HowManyCanBePut(prefab, condition);
        if (totalCanPut < count)
        {
            error = $"Container {container.Item.ID} ({container.Item.Name}) can accept at most {totalCanPut} '{prefab.Identifier.Value}' (requested {count}; emptySlots={inv.EmptySlotCount}/{inv.Capacity}).";
            return false;
        }

        return true;
    }

    public static bool TryPutItem(
        Item item,
        ItemContainer container,
        int? slotIndex,
        bool force,
        out int assignedSlot,
        out string? error,
        bool deferPositionUpdate = false)
    {
        assignedSlot = -1;
        error = null;

        var inv = container.Inventory;
        if (inv is null)
        {
            error = $"Container item {container.Item.ID} has no initialized Inventory.";
            return false;
        }

        if (ReferenceEquals(item, container.Item))
        {
            error = $"Cannot put item {item.ID} inside itself.";
            return false;
        }

        if (slotIndex.HasValue)
        {
            if (slotIndex.Value < 0 || slotIndex.Value >= inv.Capacity)
            {
                error = $"slotIndex {slotIndex.Value} out of range for container {container.Item.ID} (capacity={inv.Capacity}, valid 0..{inv.Capacity - 1}).";
                return false;
            }

            if (inv.TryPutItem(item, slotIndex.Value, allowSwapping: false, allowCombine: true, user: null, createNetworkEvent: false))
            {
                assignedSlot = inv.FindIndex(item);
                if (assignedSlot < 0) assignedSlot = slotIndex.Value;
                if (!deferPositionUpdate) container.SetContainedItemPositions();
                return true;
            }

            if (force)
            {
                inv.ForceToSlot(item, slotIndex.Value);
                var idx = inv.FindIndex(item);
                if (idx >= 0)
                {
                    assignedSlot = idx;
                    if (!deferPositionUpdate) container.SetContainedItemPositions();
                    return true;
                }
            }

            error = !container.CanBeContained(item, slotIndex.Value)
                ? BuildRestrictionError(item.Prefab?.Identifier.Value ?? item.Name, container, slotIndex)
                : $"Slot {slotIndex.Value} of container {container.Item.ID} ({container.Item.Name}) is full or cannot stack '{item.Prefab?.Identifier.Value ?? item.Name}'.";
            return false;
        }

        if (inv.TryPutItem(item, user: null, createNetworkEvent: false))
        {
            assignedSlot = inv.FindIndex(item);
            if (!deferPositionUpdate) container.SetContainedItemPositions();
            return true;
        }

        if (force)
        {
            var emptySlot = FindFirstEmptySlot(inv);
            if (emptySlot >= 0)
            {
                inv.ForceToSlot(item, emptySlot);
                var idx = inv.FindIndex(item);
                if (idx >= 0)
                {
                    assignedSlot = idx;
                    if (!deferPositionUpdate) container.SetContainedItemPositions();
                    return true;
                }
            }
            error = $"Container {container.Item.ID} ({container.Item.Name}) has no empty slot for forced insertion (capacity={inv.Capacity}).";
            return false;
        }

        error = !container.CanBeContained(item)
            ? BuildRestrictionError(item.Prefab?.Identifier.Value ?? item.Name, container, null)
            : $"Container {container.Item.ID} ({container.Item.Name}) is full or cannot accept '{item.Prefab?.Identifier.Value ?? item.Name}' (emptySlots={inv.EmptySlotCount}/{inv.Capacity}).";
        return false;
    }

    public static int FindFirstEmptySlot(Inventory inv)
    {
        for (var i = 0; i < inv.Capacity; i++)
        {
            if (inv.GetItemAt(i) is null)
            {
                return i;
            }
        }
        return -1;
    }

    public static void DetachFromParentInventory(Item item)
    {
        if (item.ParentInventory is { } parentInv)
        {
            parentInv.RemoveItem(item);
        }
    }

    public static void PlaceInWorld(Item item, Vector2 nativeWorldPosition)
    {
        DetachFromParentInventory(item);
        var delta = nativeWorldPosition - item.Position;
        if (delta.LengthSquared() > 1e-4f)
        {
            item.Move(delta, ignoreContacts: true);
        }
        if (item.body is not null)
        {
            item.body.Enabled = true;
            item.UpdateTransform();
        }
        item.FindHull();
    }

    public static IMcpUndoAction CreateCascadeSafeRemoveUndo(Item item, string label)
    {
        var captured = item;
        return new DelegateUndoAction(
            label,
            () =>
            {
                if (captured.Removed)
                {
                    return new UndoActionOutcome(true, $"Item #{captured.ID} was already removed (cascade).");
                }
                DetachFromParentInventory(captured);
                MapEntity.SelectedList?.Remove(captured);
                captured.Remove();
                return new UndoActionOutcome(true, $"Removed item #{captured.ID}.");
            });
    }

    private static string BuildRestrictionError(string prefabOrName, ItemContainer container, int? slotIndex)
    {
        var slotPart = slotIndex.HasValue ? $" slot {slotIndex.Value}" : string.Empty;
        var restrictions = string.IsNullOrWhiteSpace(container.ContainableRestrictions)
            ? string.Empty
            : $" (ContainableRestrictions='{container.ContainableRestrictions}')";
        return $"Item '{prefabOrName}' is rejected by container {container.Item.ID} ({container.Item.Name}){slotPart} due to containable tag/identifier restrictions{restrictions}. Pass force=true to override if intended.";
    }
}
