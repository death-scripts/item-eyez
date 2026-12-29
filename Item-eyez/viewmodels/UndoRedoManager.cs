using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Item_eyez.Viewmodels
{
    public class UndoRedoManager : INotifyPropertyChanged
    {
        private static UndoRedoManager? instance;
        private readonly Stack<IUndoRedoCommand> undoStack = new();
        private readonly Stack<IUndoRedoCommand> redoStack = new();

        private UndoRedoManager() { }

        public static UndoRedoManager Instance => instance ??= new UndoRedoManager();

        public event PropertyChangedEventHandler? PropertyChanged;

        public bool CanUndo => undoStack.Count > 0;
        public bool CanRedo => redoStack.Count > 0;

        public void Clear()
        {
            undoStack.Clear();
            redoStack.Clear();
            NotifyStateChanged();
        }

        public void Execute(IUndoRedoCommand command)
        {
            command.Execute();
            undoStack.Push(command);
            redoStack.Clear();
            NotifyStateChanged();
        }

        public void Undo()
        {
            if (undoStack.Count == 0) return;

            var command = undoStack.Pop();
            command.Undo();
            redoStack.Push(command);
            NotifyStateChanged();
        }

        public void Redo()
        {
            if (redoStack.Count == 0) return;

            var command = redoStack.Pop();
            command.Execute();
            undoStack.Push(command);
            NotifyStateChanged();
        }

        private void NotifyStateChanged()
        {
            OnPropertyChanged(nameof(CanUndo));
            OnPropertyChanged(nameof(CanRedo));
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
