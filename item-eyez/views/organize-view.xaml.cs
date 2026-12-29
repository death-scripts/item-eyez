// ----------------------------------------------------------------------------
// <copyright company="death-scripts">
// Copyright (c) death-scripts. All rights reserved.
// </copyright>
//                   ██████╗ ███████╗ █████╗ ████████╗██╗  ██╗
//                   ██╔══██╗██╔════╝██╔══██╗╚══██╔══╝██║  ██║
//                   ██║  ██║█████╗  ███████║   ██║   ███████║
//                   ██║  ██║██╔══╝  ██╔══██║   ██║   ██╔══██║
//                   ██████╔╝███████╗██║  ██║   ██║   ██║  ██║
//                   ╚═════╝ ╚══════╝╚═╝  ╚═╝   ╚═╝   ╚═╝  ╚═╝
//
//              ███████╗ ██████╗██████╗ ██╗██████╗ ████████╗███████╗
//              ██╔════╝██╔════╝██╔══██╗██║██╔══██╗╚══██╔══╝██╔════╝
//              ███████╗██║     ██████╔╝██║██████╔╝   ██║   ███████╗
//              ╚════██║██║     ██╔══██╗██║██╔═══╝    ██║   ╚════██║
//              ███████║╚██████╗██║  ██║██║██║        ██║   ███████║
//              ╚══════╝ ╚═════╝╚═╝  ╚═╝╚═╝╚═╝        ╚═╝   ╚══════╝
// ----------------------------------------------------------------------------
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Item_eyez.Database;
using Item_eyez.Viewmodels;

namespace Item_eyez.Views
{
    /// <summary>
    /// The organize view.
    /// </summary>
    /// <seealso cref="System.Windows.Controls.UserControl" />
    /// <seealso cref="System.Windows.Markup.IComponentConnector" />
    /// <seealso cref="System.Windows.Markup.IStyleConnector" />
    public partial class Organize_view : UserControl
    {
        /// <summary>
        /// The database.
        /// </summary>
        private readonly ItemEyezDatabase db = ItemEyezDatabase.Instance();

        /// <summary>
        /// The selected nodes.
        /// </summary>
        private readonly HashSet<HierarchyNode> selectedNodes = [];

        /// <summary>
        /// The highlighted drop target node.
        /// </summary>
        private HierarchyNode? highlighted;

        /// <summary>
        /// The start point.
        /// </summary>
        private Point startPoint;

        /// <summary>
        /// Initializes a new instance of the <see cref="Organize_view"/> class.
        /// </summary>
        public Organize_view() => this.InitializeComponent();

        /// <summary>
        /// Gets the container from event.
        /// </summary>
        /// <param name="container">The container.</param>
        /// <param name="source">The source.</param>
        /// <returns>
        /// The nullable.
        /// </returns>
        private static TreeViewItem? GetContainerFromEvent(ItemsControl container, DependencyObject? source)
        {
            while (source != null && source != container)
            {
                if (source is TreeViewItem item)
                {
                    return item;
                }

                source = VisualTreeHelper.GetParent(source);
            }

            return null;
        }

        /// <summary>
        /// Removes the node.
        /// </summary>
        /// <param name="list">The list.</param>
        /// <param name="node">The node.</param>
        /// <returns>
        /// The boolean.
        /// </returns>
        private static bool RemoveNode(ObservableCollection<HierarchyNode> list, HierarchyNode node)
        {
            if (list.Remove(node))
            {
                return true;
            }

            foreach (HierarchyNode child in list)
            {
                if (RemoveNode(child.Children, node))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// Handles the OnClick event of the AddContainer control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="RoutedEventArgs"/> instance containing the event data.</param>
        private void AddContainer_OnClick(object sender, RoutedEventArgs e)
        {
            Guid id = Guid.NewGuid();
            Guid? parentContainerId = null;
            if (sender is MenuItem { DataContext: Container parent })
            {
                parentContainerId = parent.Id;
            }

            var command = new AddContainerCommand(this.db, id, "New Container", string.Empty, parentContainerId);
            UndoRedoManager.Instance.Execute(command);
        }

        /// <summary>
        /// Handles the Click event of the AddContainerRoot control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="RoutedEventArgs"/> instance containing the event data.</param>
        private void AddContainerRoot_Click(object sender, RoutedEventArgs e) => this.AddContainer_OnClick(sender, e);

        /// <summary>
        /// Handles the OnClick event of the AddItem control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="RoutedEventArgs"/> instance containing the event data.</param>
        private void AddItem_OnClick(object sender, RoutedEventArgs e)
        {
            Guid id = Guid.NewGuid();
            Guid? parentContainerId = null;
            if (sender is MenuItem { DataContext: Container parent })
            {
                parentContainerId = parent.Id;
            }

            var command = new AddItemCommand(this.db, id, "New Item", string.Empty, 0m, string.Empty, parentContainerId);
            UndoRedoManager.Instance.Execute(command);
        }

        /// <summary>
        /// Handles the Click event of the AddItemRoot control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="RoutedEventArgs"/> instance containing the event data.</param>
        private void AddItemRoot_Click(object sender, RoutedEventArgs e) => this.AddItem_OnClick(sender, e);

        /// <summary>
        /// Handles the Click event of the AddRoomRoot control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="RoutedEventArgs"/> instance containing the event data.</param>
        private void AddRoomRoot_Click(object sender, RoutedEventArgs e)
        {
            Guid id = Guid.NewGuid();
            var command = new AddRoomCommand(this.db, id, "New Room", string.Empty);
            UndoRedoManager.Instance.Execute(command);
        }

        /// <summary>
        /// Clears the selection and editing state.
        /// </summary>
        private void ClearSelection()
        {
            foreach (HierarchyNode? n in this.selectedNodes.ToList())
            {
                n.IsSelected = false;
                n.IsEditing = false;
            }

            this.selectedNodes.Clear();
        }

        /// <summary>
        /// Handles the OnClick event of the DeleteNode control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="RoutedEventArgs"/> instance containing the event data.</param>
        /// <exception cref="System.Exception">Unexpected Case.</exception>
        private void DeleteNode_OnClick(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem { DataContext: HierarchyNode node })
            {
                IUndoRedoCommand? command = null;
                switch (node.Entity)
                {
                    case Item item:
                        command = new DeleteItemCommand(this.db, item);
                        break;

                    case Container cont:
                        command = new DeleteContainerCommand(this.db, cont);
                        break;

                    case Room room:
                        command = new DeleteRoomCommand(this.db, room);
                        break;

                    default:
                        // Ignore unknown types or throw
                        break;
                }

                if (command != null)
                {
                    UndoRedoManager.Instance.Execute(command);
                }
            }
        }

        /// <summary>
        /// Handles the MouseMove event of the DragHandle control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="MouseEventArgs"/> instance containing the event data.</param>
        private void DragHandle_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                Point pos = e.GetPosition(null);
                if (Math.Abs(pos.X - this.startPoint.X) > SystemParameters.MinimumHorizontalDragDistance ||
                    Math.Abs(pos.Y - this.startPoint.Y) > SystemParameters.MinimumVerticalDragDistance)
                {
                    FrameworkElement element = (FrameworkElement)sender;
                    if (element.DataContext is not HierarchyNode node)
                    {
                        return;
                    }

                    if (!this.selectedNodes.Contains(node))
                    {
                        this.ClearSelection();
                        node.IsSelected = true;
                        _ = this.selectedNodes.Add(node);
                    }

                    _ = DragDrop.DoDragDrop(element, this.selectedNodes.ToList(), DragDropEffects.Move);
                }
            }
        }

        /// <summary>
        /// Handles the PreviewMouseLeftButtonDown event of the DragHandle control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="MouseButtonEventArgs"/> instance containing the event data.</param>
        private void DragHandle_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e) => this.startPoint = e.GetPosition(null);

        /// <summary>
        /// Handles the DragOver event of the Tree control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="DragEventArgs"/> instance containing the event data.</param>
        private void Tree_DragOver(object sender, DragEventArgs e)
        {
            TreeView treeView = (TreeView)sender;
            TreeViewItem? item = GetContainerFromEvent(treeView, e.OriginalSource as DependencyObject);
            HierarchyNode? targetNode = item?.DataContext as HierarchyNode;

            if (this.highlighted != null && this.highlighted != targetNode)
            {
                this.highlighted.IsDropTarget = false;
            }

            if (targetNode == null)
            {
                if (this.highlighted != null)
                {
                    this.highlighted.IsDropTarget = false;
                    this.highlighted = null;
                }

                // Dropping on empty space (root) is always allowed.
                e.Effects = DragDropEffects.Move;
                e.Handled = true;
                return;
            }

            List<HierarchyNode>? nodes = e.Data.GetData(typeof(List<HierarchyNode>)) as List<HierarchyNode>;
            if (nodes == null && e.Data.GetData(typeof(HierarchyNode)) is HierarchyNode single)
            {
                nodes = [single];
            }

            bool canDrop = false;
            if (nodes != null)
            {
                foreach (HierarchyNode node in nodes)
                {
                    if (node == targetNode)
                    {
                        continue;
                    }

                    if (node.Entity is Room && targetNode.Entity is Container)
                    {
                        continue;
                    }

                    canDrop = true;
                    break;
                }
            }

            this.highlighted = targetNode;
            this.highlighted.IsDropTarget = canDrop;
            e.Effects = canDrop ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }

        /// <summary>
        /// Finds the parent node of the specified node.
        /// </summary>
        /// <param name="nodes">The nodes to search recursively.</param>
        /// <param name="target">The target node.</param>
        /// <param name="currentParent">The current parent node.</param>
        /// <returns>The parent node if found; otherwise, <c>null</c>.</returns>
        private static HierarchyNode? FindParentNode(ObservableCollection<HierarchyNode> nodes, HierarchyNode target)
        {
            foreach (var node in nodes)
            {
                if (node == target)
                {
                    return null; // found at this level, parent is whatever passed as context (handled by caller)
                }

                if (node.Children.Contains(target))
                {
                    return node;
                }

                var found = FindParentNode(node.Children, target);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }

        /// <summary>
        /// Handles the Drop event of the Tree control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="DragEventArgs"/> instance containing the event data.</param>
        private void Tree_Drop(object sender, DragEventArgs e)
        {
            List<HierarchyNode>? nodes = e.Data.GetData(typeof(List<HierarchyNode>)) as List<HierarchyNode>;
            if (nodes == null)
            {
                if (e.Data.GetData(typeof(HierarchyNode)) is not HierarchyNode single)
                {
                    return;
                }

                nodes = [single];
            }

            TreeView treeView = (TreeView)sender;
            TreeViewItem? targetItem = GetContainerFromEvent(treeView, e.OriginalSource as DependencyObject);
            HierarchyNode? targetNode = targetItem?.DataContext as HierarchyNode;
            OrganizeViewModel vm = (OrganizeViewModel)this.DataContext;

            var commands = new List<IUndoRedoCommand>();

            foreach (HierarchyNode node in nodes)
            {
                if (node == targetNode) continue;
                if (node.Entity is Room && targetNode?.Entity is Container) continue;

                // Identify Old Parent (necessary primarily for Rooms, but useful for verification)
                // Note: Item and Container entities store their parent info, but Room doesn't effectively.
                // We use helper to find the HierarchyNode parent.
                HierarchyNode? oldParentNode = FindParentNode(vm.Roots, node);
                // Also check RightRoots if not found?
                if (oldParentNode == null)
                {
                    oldParentNode = FindParentNode(vm.RightRoots, node);
                }

                Guid? oldParentId = oldParentNode?.Id;

                // For Rooms: we need a MoveEntityCommand capable of using this "oldParentId"
                // because Room object doesn't store "ParentRoomId".

                Guid? targetContainerId = null;
                Guid? targetRoomId = null;
                Guid? targetRoomParentId = null;

                if (targetNode == null)
                {
                    // Dropping to Root
                    // No container, no room (null)
                }
                else
                {
                    if (targetNode.Entity is Container c)
                    {
                        targetContainerId = c.Id;
                    }
                    else if (targetNode.Entity is Room r)
                    {
                        if (node.Entity is Room)
                        {
                            targetRoomParentId = r.Id;
                        }
                        else
                        {
                            targetRoomId = r.Id; // Items/Containers in a Room
                        }
                    }
                }

                if (node.Entity is Room roomEnt)
                {
                   commands.Add(new MoveEntityCommand(this.db, roomEnt, oldParentId, targetRoomParentId));
                }
                else
                {
                   // Items and Containers
                   commands.Add(new MoveEntityCommand(this.db, node.Entity, targetContainerId, targetRoomId));
                }
            }

            if (commands.Count > 0)
            {
                var batch = new BatchCommand(this.db, "Move Items", commands);
                UndoRedoManager.Instance.Execute(batch);

                // Expand target for better UX
                if (targetNode != null)
                {
                    targetNode.IsExpanded = true;
                }
            }

            this.ClearSelection();

            // Note: DB updates trigger DataChanged event in OrganizeViewModel, which calls Load(),
            // so we don't need manual UI updates here.

            if (this.highlighted != null)
            {
                this.highlighted.IsDropTarget = false;
                this.highlighted = null;
            }

            e.Handled = true;
        }

        /// <summary>
        /// Handles the LeftClick event of the Tree control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="MouseButtonEventArgs"/> instance containing the event data.</param>
        private void Tree_LeftClick(object sender, MouseButtonEventArgs e)
        {
            TreeView treeView = (TreeView)sender;
            if (GetContainerFromEvent(treeView, e.OriginalSource as DependencyObject) == null)
            {
                ContextMenu menu = new();
                _ = menu.Items.Add(new MenuItem { Header = "Add Item" });
                ((MenuItem)menu.Items[0]).Click += this.AddItem_OnClick;
                _ = menu.Items.Add(new MenuItem { Header = "Add Container" });
                ((MenuItem)menu.Items[1]).Click += this.AddContainer_OnClick;
                _ = menu.Items.Add(new MenuItem { Header = "Add Room" });
                ((MenuItem)menu.Items[2]).Click += this.AddRoomRoot_Click;
                menu.IsOpen = true;
            }
        }

        /// <summary>
        /// Handles the PreviewMouseLeftButtonDown event of the Tree control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="MouseButtonEventArgs"/> instance containing the event data.</param>
        private void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            TreeView treeView = (TreeView)sender;
            if (GetContainerFromEvent(treeView, e.OriginalSource as DependencyObject) == null)
            {
                this.ClearSelection();
            }
        }

        /// <summary>
        /// Handles the LeftClick event of the TreeViewItem control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="MouseButtonEventArgs"/> instance containing the event data.</param>
        private void TreeViewItem_LeftClick(object sender, MouseButtonEventArgs e)
        {
            TreeViewItem item = (TreeViewItem)sender;
            if (item.DataContext is not HierarchyNode node)
            {
                return;
            }

            if (!node.IsSelected)
            {
                this.ClearSelection();
                node.IsSelected = true;
                _ = this.selectedNodes.Add(node);
            }

            ContextMenu menu = new();
            if (node.Entity is Container cont)
            {
                MenuItem addItem = new() { Header = "Add Item", DataContext = cont };
                addItem.Click += this.AddItem_OnClick;
                _ = menu.Items.Add(addItem);

                MenuItem addContainer = new() { Header = "Add Container", DataContext = cont };
                addContainer.Click += this.AddContainer_OnClick;
                _ = menu.Items.Add(addContainer);
            }

            _ = menu.Items.Add(new MenuItem { Header = "Delete", DataContext = node, Command = null });
            ((MenuItem)menu.Items[^1]).Click += this.DeleteNode_OnClick;
            menu.IsOpen = true;
        }

        /// <summary>
        /// Handles the PreviewMouseLeftButtonDown event of the TreeViewItem control.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="MouseButtonEventArgs"/> instance containing the event data.</param>
        private void TreeViewItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            TreeViewItem item = (TreeViewItem)sender;
            if (item.DataContext is not HierarchyNode node)
            {
                return;
            }

            if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                if (node.IsSelected)
                {
                    node.IsSelected = false;
                    _ = this.selectedNodes.Remove(node);
                }
                else
                {
                    node.IsSelected = true;
                    _ = this.selectedNodes.Add(node);
                }
            }
            else
            {
                this.ClearSelection();
                node.IsSelected = true;
                _ = this.selectedNodes.Add(node);
            }
        }

        /// <summary>
        /// Handles the MouseDoubleClick event of the TreeViewItem control to start editing.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="MouseButtonEventArgs"/> instance containing the event data.</param>
        private void TreeViewItem_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not TreeViewItem item)
            {
                return;
            }

            // Only start editing for the innermost TreeViewItem that was actually double-clicked.
            if (e.OriginalSource is DependencyObject source)
            {
                TreeViewItem? clickedItem = FindAncestor<TreeViewItem>(source);
                if (clickedItem != item)
                {
                    return;
                }
            }

            if (item.DataContext is not HierarchyNode node)
            {
                return;
            }

            this.ClearSelection();
            node.IsSelected = true;
            node.IsEditing = true;
            _ = this.selectedNodes.Add(node);

            TextBox? textBox = FindVisualChild<TextBox>(item);
            if (textBox != null)
            {
                textBox.Focus();
                textBox.SelectAll();
                Keyboard.Focus(textBox);
            }

            e.Handled = true;
        }

        /// <summary>
        /// Handles the LostKeyboardFocus event of the node TextBox control to end editing.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="KeyboardFocusChangedEventArgs"/> instance containing the event data.</param>
        private void NodeTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is TextBox textBox && textBox.DataContext is HierarchyNode node)
            {
                node.IsEditing = false;
            }
        }

        /// <summary>
        /// Handles the KeyDown event of the node TextBox control to accept/cancel editing.
        /// </summary>
        /// <param name="sender">The source of the event.</param>
        /// <param name="e">The <see cref="KeyEventArgs"/> instance containing the event data.</param>
        private void NodeTextBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox textBox || textBox.DataContext is not HierarchyNode node)
            {
                return;
            }

            if (e.Key == Key.Enter || e.Key == Key.Return)
            {
                node.IsEditing = false;
                textBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                node.IsEditing = false;
                textBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
                e.Handled = true;
            }
        }

        /// <summary>
        /// Finds the first visual child of the specified type.
        /// </summary>
        /// <typeparam name="T">The type of child to find.</typeparam>
        /// <param name="parent">The parent element.</param>
        /// <returns>The child element if found; otherwise, <c>null</c>.</returns>
        private static T? FindVisualChild<T>(DependencyObject parent)
            where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typedChild)
                {
                    return typedChild;
                }

                T? result = FindVisualChild<T>(child);
                if (result != null)
                {
                    return result;
                }
            }

            return null;
        }

        /// <summary>
        /// Finds the first ancestor of the specified type.
        /// </summary>
        /// <typeparam name="T">The type of ancestor to find.</typeparam>
        /// <param name="current">The starting element.</param>
        /// <returns>The ancestor element if found; otherwise, <c>null</c>.</returns>
        private static T? FindAncestor<T>(DependencyObject? current)
            where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T typed)
                {
                    return typed;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }
    }
}
