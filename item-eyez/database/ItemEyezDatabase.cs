// Copyright (c) death-scripts. All rights reserved.

using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http.Headers;
using System.Text.Json;
using Item_eyez.Viewmodels;

namespace Item_eyez.Database
{
    /// <summary>
    /// UI-thread inventory for one session. All reads use the last loaded snapshot plus pending
    /// edits. Writes are serialized over HTTP so each request uses the last acknowledged ETag.
    /// </summary>
    public sealed class ItemEyezDatabase : IItemEyezDatabase
    {
        private static ItemEyezDatabase? current;
        private readonly InventoryApi api;
        private Dictionary<Guid, DatabaseExportRoom> rooms;
        private Dictionary<Guid, DatabaseExportContainer> containers;
        private Dictionary<Guid, DatabaseExportItem> items;
        private Dictionary<Guid, DatabaseExportItemContainer> containerLinks;
        private Dictionary<Guid, DatabaseExportItemRoom> roomLinks;
        private EntityTagHeaderValue version;
        private long revision;
        private long savedRevision;
        private int batchDepth;

        private ItemEyezDatabase(InventoryApi api, DatabaseExportModel inventory, EntityTagHeaderValue version)
        {
            this.api = api;
            this.version = version;
            this.Load(inventory);
        }

        /// <summary>Notifies views when inventory changes.</summary>
        public delegate void DataChangedEventHandler(object sender, EventArgs e);

        /// <inheritdoc/>
        public event DataChangedEventHandler? DataChanged;

        internal event EventHandler? StatusChanged;

        internal event EventHandler? InventoryReplaced;

        internal bool HasUnsavedChanges => this.revision != this.savedRevision;

        internal string? SaveError { get; private set; }

        internal Task PendingSave { get; private set; } = Task.CompletedTask;

        /// <summary>Returns the inventory of the signed-in desktop user.</summary>
        public static ItemEyezDatabase Instance() => current ?? throw new InvalidOperationException("Sign in first.");

        internal static async Task<ItemEyezDatabase> OpenAsync(InventoryApi api, CancellationToken cancellation = default)
        {
            var (inventory, version) = await api.LoadAsync(cancellation);
            return new ItemEyezDatabase(api, inventory, version);
        }

        internal static void SetCurrent(ItemEyezDatabase? database) => current = database;

        internal async Task RefreshAsync(bool discardChanges)
        {
            await this.PendingSave;
            if (this.HasUnsavedChanges && !discardChanges)
            {
                throw new InvalidOperationException("There are unsaved changes.");
            }

            long before = this.revision;
            var (inventory, version) = await this.api.LoadAsync(CancellationToken.None);
            if (this.revision != before)
            {
                throw new InvalidOperationException("Changes were made during refresh. Try again.");
            }

            this.Load(inventory);
            this.version = version;
            this.savedRevision = this.revision;
            this.SaveError = null;
            this.InventoryReplaced?.Invoke(this, EventArgs.Empty);
            this.DataChanged?.Invoke(this, EventArgs.Empty);
            this.StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        internal void RetrySave()
        {
            if (this.PendingSave.IsCompleted && this.HasUnsavedChanges && this.batchDepth == 0)
            {
                this.SaveError = null;
                this.PendingSave = this.SaveChangesAsync();
                this.StatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        internal void Reset()
        {
            this.Load(new DatabaseExportModel());
            this.InventoryReplaced?.Invoke(this, EventArgs.Empty);
            this.Changed();
        }

        /// <inheritdoc/>
        public Guid AddContainer(string name, string description)
        {
            Guid id = Guid.NewGuid();
            this.AddContainer(id, name, description);
            return id;
        }

        /// <inheritdoc/>
        public void AddContainer(Guid id, string name, string description)
        {
            this.containers.Add(id, new() { Id = id, Name = name, Description = description });
            this.Changed();
        }

        /// <inheritdoc/>
        public Guid AddItem(string name, string description, decimal value, string categories)
        {
            Guid id = Guid.NewGuid();
            this.AddItem(id, name, description, value, categories);
            return id;
        }

        /// <inheritdoc/>
        public void AddItem(Guid id, string name, string description, decimal value, string categories)
        {
            this.items.Add(id, new() { Id = id, Name = name, Description = description, Value = value, Categories = categories });
            this.Changed();
        }

        /// <inheritdoc/>
        public void AddRoom(string name, string description) => this.AddRoom(Guid.NewGuid(), name, description);

        /// <inheritdoc/>
        public void AddRoom(Guid id, string name, string description)
        {
            this.rooms.Add(id, new() { Id = id, Name = name, Description = description });
            this.Changed();
        }

        /// <inheritdoc/>
        public void SetRoomParent(Guid roomId, Guid? parentRoomId)
        {
            if (this.rooms.TryGetValue(roomId, out var room) &&
                (!parentRoomId.HasValue || this.rooms.ContainsKey(parentRoomId.Value)) &&
                CanMove(roomId, parentRoomId, this.GetRoomParent))
            {
                room.ParentRoomId = parentRoomId;
                this.Changed();
            }
        }

        /// <inheritdoc/>
        public void AssociateItemWithContainer(Guid itemId, Guid containerId) => this.SetItemsContainer(itemId, containerId);

        /// <inheritdoc/>
        public void AssociateItemWithRoom(Guid itemId, Guid roomId) => this.SetItemsRoom(itemId, roomId);

        /// <inheritdoc/>
        public void BeginBatch() => this.batchDepth++;

        /// <inheritdoc/>
        public void EndBatch()
        {
            if (--this.batchDepth == 0)
            {
                this.Changed();
            }
        }

        /// <inheritdoc/>
        public void DeleteContainer(Guid containerId)
        {
            this.containers.Remove(containerId);
            foreach (Guid child in this.containerLinks.Values.Where(link => link.ContainerId == containerId).Select(link => link.ItemId).ToArray())
            {
                this.containerLinks.Remove(child);
            }

            this.RemoveLinks(containerId);
            this.Changed();
        }

        /// <inheritdoc/>
        public void DeleteItem(Guid itemId)
        {
            this.items.Remove(itemId);
            this.RemoveLinks(itemId);
            this.Changed();
        }

        /// <inheritdoc/>
        public void DeleteRoom(Guid roomId)
        {
            this.rooms.Remove(roomId);
            foreach (var room in this.rooms.Values.Where(room => room.ParentRoomId == roomId))
            {
                room.ParentRoomId = null;
            }

            foreach (Guid child in this.roomLinks.Values.Where(link => link.RoomId == roomId).Select(link => link.ItemId).ToArray())
            {
                this.roomLinks.Remove(child);
            }

            this.Changed();
        }

        /// <inheritdoc/>
        public Guid? GetContainerIdForEntity(Guid entityId) => this.containerLinks.GetValueOrDefault(entityId)?.ContainerId;

        /// <inheritdoc/>
        public Guid? GetRoomIdForEntity(Guid entityId) => this.roomLinks.GetValueOrDefault(entityId)?.RoomId;

        /// <inheritdoc/>
        public Guid? GetRoomParent(Guid roomId) => this.rooms.GetValueOrDefault(roomId)?.ParentRoomId;

        /// <inheritdoc/>
        public ObservableCollection<Container> GetContainersWithRelationships() =>
            new(this.containers.Values.Select(row => new Container(row.Id, row.Name, row.Description ?? "")));

        /// <inheritdoc/>
        public ObservableCollection<Item> GetItemsWithRelationships() =>
            new(this.items.Values.Select(row => new Item(row.Id, row.Name, row.Description ?? "", row.Value ?? 0m, row.Categories ?? "")));

        /// <inheritdoc/>
        public ObservableCollection<Room> GetRoomsList() =>
            new(this.rooms.Values.Select(row => new Room(row.Id, row.Name, row.Description ?? "")));

        /// <inheritdoc/>
        public Container GetItemsContainer(Guid itemId)
        {
            if (this.GetContainerIdForEntity(itemId) is Guid id && this.containers.TryGetValue(id, out var row))
            {
                return new Container(id, row.Name, row.Description ?? "");
            }

            return null;
        }

        /// <inheritdoc/>
        public Room GetItemsRoom(Guid itemId)
        {
            Guid? roomId = this.GetRoomIdForEntity(itemId);
            while (this.GetContainerIdForEntity(itemId) is Guid parent)
            {
                itemId = parent;
                roomId = this.GetRoomIdForEntity(parent) ?? roomId;
            }

            return roomId is Guid id && this.rooms.TryGetValue(id, out var row)
                ? new Room(id, row.Name, row.Description ?? "")
                : null;
        }

        /// <inheritdoc/>
        public void SetItemsContainer(Guid itemId, Guid? containerId)
        {
            if (containerId is Guid id)
            {
                if ((!this.items.ContainsKey(itemId) && !this.containers.ContainsKey(itemId)) ||
                    !this.containers.ContainsKey(id) || !CanMove(itemId, id, this.GetContainerIdForEntity))
                {
                    return;
                }

                this.containerLinks[itemId] = new() { ItemId = itemId, ContainerId = id };
                this.roomLinks.Remove(itemId);
            }
            else
            {
                this.containerLinks.Remove(itemId);
            }

            this.Changed();
        }

        /// <inheritdoc/>
        public void SetItemsRoom(Guid itemId, Guid? roomId)
        {
            if (roomId is Guid id)
            {
                if ((!this.items.ContainsKey(itemId) && !this.containers.ContainsKey(itemId)) || !this.rooms.ContainsKey(id))
                {
                    return;
                }

                this.roomLinks[itemId] = new() { ItemId = itemId, RoomId = id };
            }
            else
            {
                this.roomLinks.Remove(itemId);
            }

            this.Changed();
        }

        /// <inheritdoc/>
        public void UnassociateItemFromContainer(Guid itemId) => this.SetItemsContainer(itemId, null);

        /// <inheritdoc/>
        public void UnassociateItemFromRoom(Guid itemId) => this.SetItemsRoom(itemId, null);

        /// <inheritdoc/>
        public void UpdateContainer(Guid containerId, string newName, string newDescription)
        {
            if (this.containers.TryGetValue(containerId, out var row))
            {
                row.Name = newName;
                row.Description = newDescription;
                this.Changed();
            }
        }

        /// <inheritdoc/>
        public void UpdateItem(Guid itemId, string newName, string newDescription, decimal newValue, string newCategories)
        {
            if (this.items.TryGetValue(itemId, out var row))
            {
                row.Name = newName;
                row.Description = newDescription;
                row.Value = newValue;
                row.Categories = newCategories;
                this.Changed();
            }
        }

        /// <inheritdoc/>
        public void UpdateRoom(Guid roomId, string newName, string newDescription)
        {
            if (this.rooms.TryGetValue(roomId, out var row))
            {
                row.Name = newName;
                row.Description = newDescription;
                this.Changed();
            }
        }

        /// <inheritdoc/>
        public void ExportData(string filePath)
        {
            using FileStream stream = new(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(stream, this.Snapshot(), new JsonSerializerOptions { WriteIndented = true });
        }

        /// <inheritdoc/>
        public void ImportData(string filePath, bool resetExisting)
        {
            using FileStream stream = File.OpenRead(filePath);
            using StreamReader reader = new(stream);
            DatabaseExportModel inventory = InventoryJson.Read(System.Text.Encoding.UTF8.GetBytes(reader.ReadToEnd()));
            if (!resetExisting)
            {
                inventory.Rooms.AddRange(this.rooms.Values);
                inventory.Containers.AddRange(this.containers.Values);
                inventory.Items.AddRange(this.items.Values);
                inventory.ItemRooms.AddRange(this.roomLinks.Values);
                inventory.ItemContainers.AddRange(this.containerLinks.Values);
            }

            this.ReplaceInventory(inventory);
        }

        internal void ImportLegacy(Action<ItemEyezDatabase> populate)
        {
            // Legacy Access parsing invokes many individual mutations. Stage them against a
            // private copy so a failed import cannot upload a partially populated inventory.
            var snapshot = InventoryJson.Read(InventoryJson.Serialize(this.Snapshot()));
            var staged = new ItemEyezDatabase(this.api, snapshot, this.version);
            staged.BeginBatch();
            populate(staged);
            this.ReplaceInventory(staged.Snapshot());
        }

        private void ReplaceInventory(DatabaseExportModel inventory)
        {
            // Validate the combined document and its wire size before touching current data.
            _ = InventoryJson.Serialize(inventory);
            this.Load(inventory);
            this.InventoryReplaced?.Invoke(this, EventArgs.Empty);
            this.Changed();
        }

        private static bool CanMove(Guid id, Guid? parent, Func<Guid, Guid?> getParent)
        {
            while (parent.HasValue)
            {
                if (parent == id)
                {
                    return false;
                }

                parent = getParent(parent.Value);
            }

            return true;
        }

        private void RemoveLinks(Guid id)
        {
            this.containerLinks.Remove(id);
            this.roomLinks.Remove(id);
        }

        private void Load(DatabaseExportModel inventory)
        {
            this.rooms = inventory.Rooms.ToDictionary(row => row.Id);
            this.containers = inventory.Containers.ToDictionary(row => row.Id);
            this.items = inventory.Items.ToDictionary(row => row.Id);
            this.containerLinks = inventory.ItemContainers.ToDictionary(row => row.ItemId);
            this.roomLinks = inventory.ItemRooms.ToDictionary(row => row.ItemId);
        }

        private DatabaseExportModel Snapshot() => new()
        {
            Rooms = [.. this.rooms.Values],
            Containers = [.. this.containers.Values],
            Items = [.. this.items.Values],
            ItemContainers = [.. this.containerLinks.Values],
            ItemRooms = [.. this.roomLinks.Values],
        };

        private void Changed()
        {
            if (this.batchDepth != 0)
            {
                return;
            }

            this.revision++;
            this.RetrySave();
            this.DataChanged?.Invoke(this, EventArgs.Empty);
        }

        private async Task SaveChangesAsync()
        {
            try
            {
                // Coalesce synchronous edits (e.g. adding an item and assigning its location).
                await Task.Delay(250);
                while (this.HasUnsavedChanges)
                {
                    long sending = this.revision;
                    byte[] payload = InventoryJson.Serialize(this.Snapshot());
                    this.version = await this.api.SaveAsync(payload, this.version);
                    this.savedRevision = sending;
                }
            }
            catch (Exception error)
            {
                // Keep local edits and the original version for export or an explicit retry.
                this.SaveError = error.Message;
            }

            this.StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
