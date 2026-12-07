using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class SettingsWindow
    {
        private readonly Dictionary<string, List<ExplorerMenuItemSetting>> contextMenuDraft = new();
        private readonly ObservableCollection<ContextMenuRow> contextMenuRows = new();
        private ContextMenuRow menuDragRow;
        private Point menuDragStart;
        private MenuDropLine menuDropLine;
        private AdornerLayer menuDropLayer;

        private void LoadContextMenuEditor()
        {
            contextMenuDraft.Clear();
            if (settings.ContextMenus != null)
            {
                foreach (var pair in settings.ContextMenus)
                    if (pair.Value != null) contextMenuDraft.Add(pair.Key, new List<ExplorerMenuItemSetting>(pair.Value));
            }
            if (ContextMenuCommandList.ItemsSource == null)
            {
                ContextMenuCommandList.ItemsSource = contextMenuRows;
                ContextMenuAreaPicker.ItemsSource = ExplorerContextMenus.Profiles.Select(profile => profile.Area).Distinct().ToArray();
                ContextMenuAreaPicker.SelectedIndex = 1;
            }
            else
            {
                LoadContextMenuProfile();
            }
        }

        private void ContextMenuArea_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (ContextMenuAreaPicker.SelectedItem is not string area) return;
            ContextMenuProfilePicker.ItemsSource = ExplorerContextMenus.Profiles.Where(profile => profile.Area == area).ToArray();
            ContextMenuProfilePicker.SelectedIndex = 0;
        }

        private void ContextMenuProfile_SelectionChanged(object sender, SelectionChangedEventArgs e) => LoadContextMenuProfile();

        private void LoadContextMenuProfile()
        {
            if (ContextMenuProfilePicker.SelectedItem is not ExplorerMenuProfile profile) return;
            foreach (var row in contextMenuRows) row.PropertyChanged -= ContextMenuRow_Changed;
            contextMenuRows.Clear();
            foreach (var item in ExplorerContextMenus.GetItems(profile, contextMenuDraft))
            {
                var row = new ContextMenuRow(item);
                row.PropertyChanged += ContextMenuRow_Changed;
                contextMenuRows.Add(row);
            }
            ContextMenuCommandList.SelectedIndex = 0;
            RenderContextMenuPreview();
        }

        private void ContextMenuRow_Changed(object sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName != nameof(ContextMenuRow.Title)) CommitContextMenuDraft();
        }

        private void CommitContextMenuDraft()
        {
            if (ContextMenuProfilePicker.SelectedItem is not ExplorerMenuProfile profile) return;
            var items = contextMenuRows.Select(row => row.ToSetting()).ToList();
            if (items.SequenceEqual(profile.Defaults)) contextMenuDraft.Remove(profile.Id);
            else contextMenuDraft[profile.Id] = items;
            RenderContextMenuPreview();
            MarkDirty();
        }

        private void RenderContextMenuPreview()
        {
            if (ContextMenuProfilePicker.SelectedItem is not ExplorerMenuProfile profile) return;
            ContextMenuSampleText.Text = profile.Sample;
            MainWindow.PopulateExplorerMenu(ContextMenuPreviewItems.Items,
                ExplorerContextMenus.GetItems(profile, contextMenuDraft),
                tree: profile.Id.StartsWith("tree.", StringComparison.Ordinal),
                getHandler: action => (_, _) => SelectContextMenuRow(contextMenuRows.FirstOrDefault(row => row.Action == action.ToString())));
            UpdateContextMenuMoveButtons();
        }

        private void ContextMenuCommand_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateContextMenuMoveButtons();

        private void UpdateContextMenuMoveButtons()
        {
            var index = ContextMenuCommandList.SelectedIndex;
            ContextMenuMoveUp.IsEnabled = index > 0;
            ContextMenuMoveDown.IsEnabled = index >= 0 && index < contextMenuRows.Count - 1;
        }

        private void ContextMenuMoveUp_Click(object sender, RoutedEventArgs e) => MoveContextMenuRow(-1);
        private void ContextMenuMoveDown_Click(object sender, RoutedEventArgs e) => MoveContextMenuRow(1);

        private void MoveContextMenuRow(int offset)
        {
            var index = ContextMenuCommandList.SelectedIndex;
            MoveContextMenuRow(index, index + offset);
        }

        private void MoveContextMenuRow(int index, int next)
        {
            if (index < 0 || next < 0 || next >= contextMenuRows.Count) return;
            if (index == next) return;
            contextMenuRows.Move(index, next);
            SelectContextMenuRow(contextMenuRows[next]);
            CommitContextMenuDraft();
        }

        private void SelectContextMenuRow(ContextMenuRow row)
        {
            if (row == null) return;
            ContextMenuCommandList.SelectedItem = row;
            ContextMenuCommandList.ScrollIntoView(row);
        }

        private void ContextMenuDrag_MouseDown(object sender, MouseButtonEventArgs e)
        {
            menuDragRow = null;
            if (sender is not ItemsControl list || e.OriginalSource is not DependencyObject source) return;
            if (WpfTreeHelper.FindParent<CheckBox>(source) != null) return;
            var container = ItemsControl.ContainerFromElement(list, source);
            menuDragRow = RowForMenuContainer(container) ?? RowForMenuContainer(WpfTreeHelper.FindParent<MenuItem>(source));
            menuDragStart = e.GetPosition(list);
        }

        private void ContextMenuDrag_MouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || sender is not ItemsControl list || menuDragRow == null) return;
            var delta = e.GetPosition(list) - menuDragStart;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var row = menuDragRow;
            menuDragRow = null;
            try { DragDrop.DoDragDrop(list, new DataObject(typeof(ContextMenuRow), row), DragDropEffects.Move); }
            finally { ClearMenuDropLine(); }
        }

        private void ContextMenuDrag_DragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetData(typeof(ContextMenuRow)) is ContextMenuRow row && contextMenuRows.Contains(row)
                ? DragDropEffects.Move : DragDropEffects.None;
            if (e.Effects == DragDropEffects.Move && sender is ItemsControl list)
            {
                if (menuDropLine?.AdornedElement != list)
                {
                    ClearMenuDropLine();
                    menuDropLayer = AdornerLayer.GetAdornerLayer(list);
                    if (menuDropLayer != null)
                    {
                        menuDropLine = new MenuDropLine(list);
                        menuDropLayer.Add(menuDropLine);
                    }
                }
                var (_, edge) = GetMenuDropPosition(list, e.GetPosition(list).Y);
                menuDropLine?.MoveTo(Math.Clamp(edge, 1, Math.Max(1, list.ActualHeight - 1)));
            }
            e.Handled = true;
        }

        private void ContextMenuDrag_DragLeave(object sender, DragEventArgs e) => ClearMenuDropLine();

        private void ClearMenuDropLine()
        {
            if (menuDropLine == null) return;
            menuDropLayer.Remove(menuDropLine);
            menuDropLine = null;
            menuDropLayer = null;
        }

        private void ContextMenuDrag_Drop(object sender, DragEventArgs e)
        {
            if (sender is not ItemsControl list || e.Data.GetData(typeof(ContextMenuRow)) is not ContextMenuRow row) return;
            var from = contextMenuRows.IndexOf(row);
            if (from < 0) return;
            var insertion = GetMenuInsertionIndex(list, e.GetPosition(list).Y);
            ClearMenuDropLine();
            MoveContextMenuRow(from, insertion > from ? insertion - 1 : insertion);
            e.Handled = true;
        }

        private int GetMenuInsertionIndex(ItemsControl list, double pointerY) => GetMenuDropPosition(list, pointerY).Index;

        private (int Index, double EdgeY) GetMenuDropPosition(ItemsControl list, double pointerY)
        {
            var first = true;
            var edge = 0d;
            foreach (var item in list.Items)
            {
                var container = item as FrameworkElement ?? list.ItemContainerGenerator.ContainerFromItem(item) as FrameworkElement;
                var row = RowForMenuContainer(container);
                if (container == null || row == null) continue;
                var index = contextMenuRows.IndexOf(row);
                var rowTop = container.TranslatePoint(new Point(), list).Y;
                if (pointerY < rowTop + container.ActualHeight * 0.5) return (first ? 0 : index, rowTop);
                edge = rowTop + container.ActualHeight;
                first = false;
            }
            return (contextMenuRows.Count, edge);
        }

        private ContextMenuRow RowForMenuContainer(DependencyObject container) => container switch
        {
            ListBoxItem { DataContext: ContextMenuRow row } => row,
            MenuItem { Tag: string action } => contextMenuRows.FirstOrDefault(row => row.Action == action),
            _ => null
        };

        private void ContextMenuCommand_KeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.Modifiers != ModifierKeys.Alt || (e.SystemKey != Key.Up && e.SystemKey != Key.Down)) return;
            MoveContextMenuRow(e.SystemKey == Key.Up ? -1 : 1);
            e.Handled = true;
        }

        private void ContextMenuResetProfile_Click(object sender, RoutedEventArgs e)
        {
            if (ContextMenuProfilePicker.SelectedItem is not ExplorerMenuProfile profile) return;
            contextMenuDraft.Remove(profile.Id);
            LoadContextMenuProfile();
            MarkDirty();
        }

        private void ResetContextMenuEditor()
        {
            contextMenuDraft.Clear();
            LoadContextMenuProfile();
        }

        private sealed class MenuDropLine(FrameworkElement list) : Adorner(list)
        {
            private double y;

            public void MoveTo(double position)
            {
                y = position;
                IsHitTestVisible = false;
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext drawing)
            {
                var accent = (Brush)((FrameworkElement)AdornedElement).FindResource("Accent");
                drawing.DrawLine(new Pen(accent, 2), new Point(2, y), new Point(Math.Max(2, ActualWidth - 2), y));
            }
        }

        private sealed class ContextMenuRow(ExplorerMenuItemSetting item) : INotifyPropertyChanged
        {
            private ExplorerMenuItemSetting entry = item;

            public string DefaultTitle => ExplorerContextMenus.GetTitle(Enum.Parse<ExplorerMenuAction>(entry.Action));
            public string Action => entry.Action;
            public string Title => ExplorerContextMenus.NormalizeTitle(entry.Title) ?? DefaultTitle;
            public string CustomTitle
            {
                get => entry.Title ?? string.Empty;
                set
                {
                    if (value == CustomTitle) return;
                    entry = entry with { Title = value };
                    Notify(nameof(CustomTitle));
                    Notify(nameof(Title));
                }
            }
            public bool Visible
            {
                get => entry.Visible;
                set
                {
                    if (entry.Visible == value) return;
                    entry = entry with { Visible = value };
                    Notify(nameof(Visible));
                }
            }
            public bool SeparatorBefore
            {
                get => entry.SeparatorBefore;
                set
                {
                    if (entry.SeparatorBefore == value) return;
                    entry = entry with { SeparatorBefore = value };
                    Notify(nameof(SeparatorBefore));
                }
            }

            public ExplorerMenuItemSetting ToSetting() => entry with { Title = ExplorerContextMenus.NormalizeTitle(entry.Title) };

            public event PropertyChangedEventHandler PropertyChanged;
            private void Notify(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
    }
}
