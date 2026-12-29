using System;
using System.Collections.Generic;
using Item_eyez.Database;

namespace Item_eyez.Viewmodels
{
    public interface IUndoRedoCommand
    {
        void Execute();
        void Undo();
    }

    public class AddItemCommand : IUndoRedoCommand
    {
        private readonly Guid id;
        private readonly string name;
        private readonly string description;
        private readonly decimal value;
        private readonly string categories;
        private readonly Guid? parentContainerId;
        private readonly Guid? parentRoomId;
        private readonly IItemEyezDatabase db;

        public AddItemCommand(IItemEyezDatabase db, Guid id, string name, string description, decimal value, string categories, Guid? parentContainerId = null, Guid? parentRoomId = null)
        {
            this.db = db;
            this.id = id;
            this.name = name;
            this.description = description;
            this.value = value;
            this.categories = categories;
            this.parentContainerId = parentContainerId;
            this.parentRoomId = parentRoomId;
        }

        public void Execute()
        {
            db.AddItem(id, name, description, value, categories);
            if (parentContainerId.HasValue)
            {
                db.AssociateItemWithContainer(id, parentContainerId.Value);
            }
            if (parentRoomId.HasValue)
            {
                db.AssociateItemWithRoom(id, parentRoomId.Value);
            }
        }

        public void Undo()
        {
            db.DeleteItem(id);
        }
    }

    public class DeleteItemCommand : IUndoRedoCommand
    {
        private readonly Guid id;
        private readonly string name;
        private readonly string description;
        private readonly decimal value;
        private readonly string categories;
        private readonly Guid? parentContainerId;
        private readonly Guid? parentRoomId;
        private readonly IItemEyezDatabase db;

        public DeleteItemCommand(IItemEyezDatabase db, Item item)
        {
            this.db = db;
            this.id = item.Id;
            this.name = item.Name;
            this.description = item.Description;
            this.value = item.Value;
            this.categories = item.Categories;
            this.parentContainerId = item.ContainedIn?.Id;
            this.parentRoomId = item.StoredIn?.Id;
        }

        public void Execute()
        {
            db.DeleteItem(id);
        }

        public void Undo()
        {
            db.AddItem(id, name, description, value, categories);
            if (parentContainerId.HasValue)
            {
                db.AssociateItemWithContainer(id, parentContainerId.Value);
            }
            if (parentRoomId.HasValue)
            {
                db.AssociateItemWithRoom(id, parentRoomId.Value);
            }
        }
    }

    public class AddContainerCommand : IUndoRedoCommand
    {
        private readonly Guid id;
        private readonly string name;
        private readonly string description;
        private readonly Guid? parentContainerId;
        private readonly Guid? parentRoomId;
        private readonly IItemEyezDatabase db;

        public AddContainerCommand(IItemEyezDatabase db, Guid id, string name, string description, Guid? parentContainerId = null, Guid? parentRoomId = null)
        {
            this.db = db;
            this.id = id;
            this.name = name;
            this.description = description;
            this.parentContainerId = parentContainerId;
            this.parentRoomId = parentRoomId;
        }

        public void Execute()
        {
            db.AddContainer(id, name, description);
            if (parentContainerId.HasValue)
            {
                db.SetItemsContainer(id, parentContainerId.Value);
            }
            else if (parentRoomId.HasValue)
            {
                // Only set room if not in a container, usually, but schema allows both?
                // Logic usually: Container is in Container OR Room.
                db.SetItemsRoom(id, parentRoomId.Value);
            }
        }

        public void Undo()
        {
            db.DeleteContainer(id);
        }
    }

    public class DeleteContainerCommand : IUndoRedoCommand
    {
        private readonly Guid id;
        private readonly string name;
        private readonly string description;
        private readonly Guid? parentContainerId;
        private readonly Guid? parentRoomId;
        private readonly IItemEyezDatabase db;

        public DeleteContainerCommand(IItemEyezDatabase db, Container container)
        {
            this.db = db;
            this.id = container.Id;
            this.name = container.Name;
            this.description = container.Description;
            this.parentContainerId = container.ContainedIn?.Id;
            this.parentRoomId = container.StoredIn?.Id;
        }

        public void Execute()
        {
            db.DeleteContainer(id);
        }

        public void Undo()
        {
            db.AddContainer(id, name, description);
            if (parentContainerId.HasValue)
            {
                db.SetItemsContainer(id, parentContainerId.Value);
            }
            else if (parentRoomId.HasValue)
            {
                db.SetItemsRoom(id, parentRoomId.Value);
            }
        }
    }

    public class AddRoomCommand : IUndoRedoCommand
    {
        private readonly Guid id;
        private readonly string name;
        private readonly string description;
        private readonly IItemEyezDatabase db;

        public AddRoomCommand(IItemEyezDatabase db, Guid id, string name, string description)
        {
            this.db = db;
            this.id = id;
            this.name = name;
            this.description = description;
        }

        public void Execute()
        {
            db.AddRoom(id, name, description);
        }

        public void Undo()
        {
            db.DeleteRoom(id);
        }
    }

    public class DeleteRoomCommand : IUndoRedoCommand
    {
        private readonly Guid id;
        private readonly string name;
        private readonly string description;
        private readonly IItemEyezDatabase db;

        public DeleteRoomCommand(IItemEyezDatabase db, Room room)
        {
            this.db = db;
            this.id = room.Id;
            this.name = room.Name;
            this.description = room.Description;
        }

        public void Execute()
        {
            db.DeleteRoom(id);
        }

        public void Undo()
        {
            db.AddRoom(id, name, description);
        }
    }

    public class MoveEntityCommand : IUndoRedoCommand
    {
        private readonly IItemEyezDatabase db;
        private readonly object entity;
        private readonly Guid entityId;

        // For Item/Container: Old Parent Info
        private readonly Guid? oldParentContainerId;
        private readonly Guid? oldParentRoomId;

        // For Item/Container: New Parent Info
        private readonly Guid? newParentContainerId;
        private readonly Guid? newParentRoomId;

        // For Room: Old Parent Room Info
        private readonly Guid? oldParentRoomForRoomId;
        // For Room: New Parent Room Info
        private readonly Guid? newParentRoomForRoomId;

        public MoveEntityCommand(IItemEyezDatabase db, object entity,
            Guid? newParentContainerId, Guid? newParentRoomId, Guid? newParentRoomForRoomId = null)
        {
            this.db = db;
            this.entity = entity;

            if (entity is Item item)
            {
                this.entityId = item.Id;
                this.oldParentContainerId = item.ContainedIn?.Id;
                this.oldParentRoomId = item.StoredIn?.Id;
            }
            else if (entity is Container container)
            {
                this.entityId = container.Id;
                this.oldParentContainerId = container.ContainedIn?.Id;
                this.oldParentRoomId = container.StoredIn?.Id;
            }
            else if (entity is Room room)
            {
                this.entityId = room.Id;
                this.oldParentRoomForRoomId = db.GetRoomParent(room.Id);
            }

            this.newParentContainerId = newParentContainerId;
            this.newParentRoomId = newParentRoomId;
            this.newParentRoomForRoomId = newParentRoomForRoomId;
        }

        // Additional constructor for forcing old state (e.g. if Entity object is already modified or for Room)
        // Actually, for Room, we need to know the old parent.
        public MoveEntityCommand(IItemEyezDatabase db, Room room, Guid? oldParentRoomId, Guid? newParentRoomId)
        {
            this.db = db;
            this.entity = room;
            this.entityId = room.Id;
            this.oldParentRoomForRoomId = oldParentRoomId;
            this.newParentRoomForRoomId = newParentRoomId;
        }

        public void Execute()
        {
            ApplyMove(newParentContainerId, newParentRoomId, newParentRoomForRoomId);
        }

        public void Undo()
        {
            ApplyMove(oldParentContainerId, oldParentRoomId, oldParentRoomForRoomId);
        }

        private void ApplyMove(Guid? containerId, Guid? roomId, Guid? roomParentId)
        {
            if (entity is Item)
            {
                if (containerId.HasValue)
                {
                    db.AssociateItemWithContainer(entityId, containerId.Value);
                }
                else if (roomId.HasValue)
                {
                    db.UnassociateItemFromContainer(entityId); // Ensure not in container
                    db.SetItemsRoom(entityId, roomId.Value);
                }
                else
                {
                   // Root item: No container, No room?
                   db.UnassociateItemFromContainer(entityId);
                   db.SetItemsRoom(entityId, null);
                }
            }
            else if (entity is Container)
            {
                if (containerId.HasValue)
                {
                    db.SetItemsContainer(entityId, containerId.Value);
                }
                else if (roomId.HasValue)
                {
                    db.SetItemsContainer(entityId, null);
                    db.SetItemsRoom(entityId, roomId.Value);
                }
                else
                {
                    db.SetItemsContainer(entityId, null);
                    db.SetItemsRoom(entityId, null);
                }
            }
            else if (entity is Room)
            {
                db.SetRoomParent(entityId, roomParentId);
            }
        }
    }

    public class BatchCommand : IUndoRedoCommand
    {
        private readonly List<IUndoRedoCommand> commands;
        private readonly IItemEyezDatabase db;
        private readonly string description;

        public BatchCommand(IItemEyezDatabase db, string description, IEnumerable<IUndoRedoCommand> commands)
        {
            this.db = db;
            this.description = description;
            this.commands = new List<IUndoRedoCommand>(commands);
        }

        public void Execute()
        {
            db.BeginBatch();
            try
            {
                foreach (var cmd in commands)
                {
                    cmd.Execute();
                }
            }
            finally
            {
                db.EndBatch();
            }
        }

        public void Undo()
        {
            db.BeginBatch();
            try
            {
                // Undo in reverse order
                for (int i = commands.Count - 1; i >= 0; i--)
                {
                    commands[i].Undo();
                }
            }
            finally
            {
                db.EndBatch();
            }
        }

        public override string ToString() => description;
    }
}
