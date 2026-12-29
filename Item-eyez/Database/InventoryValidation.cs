// ----------------------------------------------------------------------------
// <copyright company="death-scripts">
// Copyright (c) death-scripts. All rights reserved.
// </copyright>
// ----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Item_eyez.Database
{
    /// <summary>Shared invariants for desktop imports and API writes.</summary>
    public static class InventoryValidation
    {
        /// <summary>Returns the first validation error or null for a valid snapshot.</summary>
        public static string? Validate(DatabaseExportModel? inventory)
        {
            if (inventory?.Rooms is null || inventory.Items is null || inventory.Containers is null ||
                inventory.ItemContainers is null || inventory.ItemRooms is null)
            {
                return "Expected rooms, containers, items and both lists of relationships.";
            }

            HashSet<Guid> rooms = new();
            HashSet<Guid> containers = new();
            HashSet<Guid> movable = new();
            Dictionary<Guid, Guid> parents = new();
            foreach (var room in inventory.Rooms)
            {
                if (room is null || !ValidEntity(room.Id, room.Name, room.Description) || !rooms.Add(room.Id))
                {
                    return "Each room needs a unique ID, a name of 1–255 characters and a description up to 65,535 characters.";
                }

                if (room.ParentRoomId is Guid parent)
                {
                    parents.Add(room.Id, parent);
                }
            }

            foreach (Guid parent in parents.Values)
            {
                if (!rooms.Contains(parent))
                {
                    return "The parent room does not exist.";
                }
            }

            foreach (var container in inventory.Containers)
            {
                if (container is null || !ValidEntity(container.Id, container.Name, container.Description) ||
                    rooms.Contains(container.Id) || !containers.Add(container.Id))
                {
                    return "Each container needs a unique ID, a name of 1–255 characters and a description up to 65,535 characters.";
                }

                movable.Add(container.Id);
            }

            foreach (var item in inventory.Items)
            {
                if (item is null || !ValidEntity(item.Id, item.Name, item.Description) ||
                    rooms.Contains(item.Id) || !movable.Add(item.Id) || item.Categories?.Length > 65535)
                {
                    return "Each item needs a unique ID, a name of 1–255 characters and description and categories up to 65,535 characters each.";
                }

                if (item.Value is decimal value &&
                    (value is < -99999999.99m or > 99999999.99m || decimal.Round(value, 2) != value))
                {
                    return "Use an item value between -99999999.99 and 99999999.99 with at most two decimal places.";
                }
            }

            HashSet<Guid> assignedRooms = new();
            foreach (var link in inventory.ItemRooms)
            {
                if (link is null || !movable.Contains(link.ItemId) || !rooms.Contains(link.RoomId) ||
                    !assignedRooms.Add(link.ItemId))
                {
                    return "An item or container can have at most one link to an existing room.";
                }
            }

            foreach (var link in inventory.ItemContainers)
            {
                if (link is null || !movable.Contains(link.ItemId) || !containers.Contains(link.ContainerId) ||
                    !parents.TryAdd(link.ItemId, link.ContainerId))
                {
                    return "An item or container can have at most one link to an existing container.";
                }
            }

            // Check both hierarchies iteratively so even a very deep import cannot overflow the stack.
            HashSet<Guid> visited = new();
            HashSet<Guid> path = new();
            foreach (Guid id in parents.Keys)
            {
                path.Clear();
                Guid current = id;
                while (!visited.Contains(current) && parents.TryGetValue(current, out Guid next))
                {
                    if (!path.Add(current))
                    {
                        return "A room or container cannot be inside itself, even indirectly.";
                    }

                    current = next;
                }

                visited.UnionWith(path);
            }

            return null;
        }

        private static bool ValidEntity(Guid id, string name, string? description) =>
            id != Guid.Empty && !string.IsNullOrWhiteSpace(name) && name.Length <= 255 &&
            (description is null || description.Length <= 65535);
    }
}
