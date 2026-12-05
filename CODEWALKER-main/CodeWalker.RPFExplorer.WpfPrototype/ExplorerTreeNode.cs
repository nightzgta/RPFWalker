using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class ExplorerIconCache
    {
        private static readonly ConcurrentDictionary<string, ImageSource> Cache =
            new ConcurrentDictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        public static ImageSource Get(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) key = "file";
            return Cache.GetOrAdd(key, LoadFrozenIcon);
        }

        private static ImageSource LoadFrozenIcon(string key)
        {
            var path = Path.Combine(PackagedAssets.DirectoryPath, "ExplorerIcons", key + ".ico");
            if (!File.Exists(path)) return null;
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
        }
    }

    internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        public void ReplaceAll(IEnumerable<T> items)
        {
            CheckReentrancy();
            Items.Clear();
            if (items != null)
            {
                foreach (var item in items) Items.Add(item);
            }
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }

        public void AddRange(IEnumerable<T> items)
        {
            if (items == null) return;
            CheckReentrancy();
            var added = false;
            foreach (var item in items)
            {
                Items.Add(item);
                added = true;
            }
            if (!added) return;
            OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
        }
    }

    internal sealed class ExplorerTreeNode : INotifyPropertyChanged
    {
        private readonly Action<ExplorerTreeNode> onExpanded;
        private bool isExpanded;
        private bool isSelected;
        private bool suppressExpandNotification;
        private Visibility visibility = Visibility.Visible;

        private ExplorerTreeNode()
        {
            IsPlaceholder = true;
            DisplayName = "Загрузка…";
        }

        public ExplorerTreeNode(RpfNode node, string displayName, ImageSource icon, Action<ExplorerTreeNode> onExpanded)
        {
            Node = node ?? throw new ArgumentNullException(nameof(node));
            DisplayName = displayName ?? string.Empty;
            Icon = icon;
            this.onExpanded = onExpanded;
            SyncPlaceholder();
        }

        public RpfNode Node { get; }
        public ExplorerTreeNode Parent { get; internal set; }
        public bool IsPlaceholder { get; }
        public string DisplayName { get; }
        public ImageSource Icon { get; }
        public BulkObservableCollection<ExplorerTreeNode> Children { get; } = new BulkObservableCollection<ExplorerTreeNode>();
        public bool HasMaterializedChildren { get; private set; }

        public bool IsExpanded
        {
            get => isExpanded;
            set
            {
                if (isExpanded == value) return;
                isExpanded = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
                if (value && !suppressExpandNotification && !IsPlaceholder)
                {
                    onExpanded?.Invoke(this);
                }
            }
        }

        public bool IsSelected
        {
            get => isSelected;
            set
            {
                if (isSelected == value) return;
                isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        public Visibility Visibility
        {
            get => visibility;
            set
            {
                if (visibility == value) return;
                visibility = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Visibility)));
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;

        public static ExplorerTreeNode CreatePlaceholder() => new ExplorerTreeNode();

        public static bool IsTreeChild(RpfNode child) =>
            child != null &&
            (child.Type == "dir" ||
             child.IsPhysicalDirectory ||
             child.Type == "rpf" ||
             (child.IsPhysicalFile && child.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase)));

        public static bool CanHaveTreeChildren(RpfNode node)
        {
            if (node == null) return false;
            return node.IsLoaded
                ? (node.Directories.Count > 0 || node.Files.Any(IsTreeChild))
                : node.HasChildren;
        }

        public void SyncPlaceholder()
        {
            if (IsPlaceholder || HasMaterializedChildren) return;
            var needsPlaceholder = CanHaveTreeChildren(Node);
            if (needsPlaceholder && Children.Count == 0)
            {
                Children.Add(CreatePlaceholder());
            }
            else if (!needsPlaceholder && Children.Count > 0)
            {
                Children.Clear();
            }
        }

        public List<ExplorerTreeNode> BuildDirectChildren(
            Func<RpfNode, string> displayNameSelector,
            Func<RpfNode, string> iconKeySelector)
        {
            if (Node == null) return new List<ExplorerTreeNode>();
            var snapshot = Node.ChildrenSnapshot;
            var nestedFiles = snapshot.Files.Where(IsTreeChild).ToList();
            var children = new List<ExplorerTreeNode>(snapshot.Directories.Count + nestedFiles.Count);

            foreach (var directory in snapshot.Directories)
            {
                var child = new ExplorerTreeNode(
                    directory,
                    displayNameSelector(directory),
                    ExplorerIconCache.Get(iconKeySelector(directory)),
                    onExpanded)
                {
                    Parent = this
                };
                children.Add(child);
            }

            foreach (var nested in nestedFiles)
            {
                var child = new ExplorerTreeNode(
                    nested,
                    displayNameSelector(nested),
                    ExplorerIconCache.Get(iconKeySelector(nested)),
                    onExpanded)
                {
                    Parent = this
                };
                children.Add(child);
            }

            return children;
        }

        public void ApplyMaterializedChildren(IReadOnlyList<ExplorerTreeNode> children)
        {
            if (children != null)
            {
                foreach (var child in children) child.Parent = this;
            }
            Children.ReplaceAll(children);
            HasMaterializedChildren = true;
        }

        public void ResetToLazyPlaceholder()
        {
            HasMaterializedChildren = false;
            Children.Clear();
            SyncPlaceholder();
        }

        public void SetExpandedSilently(bool expanded)
        {
            if (isExpanded == expanded) return;
            suppressExpandNotification = true;
            try
            {
                IsExpanded = expanded;
            }
            finally
            {
                suppressExpandNotification = false;
            }
        }

        public void SetSelectedSilently(bool selected)
        {
            if (isSelected == selected) return;
            isSelected = selected;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }
}
