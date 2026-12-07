using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class MainWindow
    {
        private void FileListContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu menu) return;
            var selected = FileList.SelectedItems.OfType<FileRow>().ToList();
            var single = selected.Count == 1 ? selected[0] : null;
            var inArchive = single?.GlobalSearchResult is { } hit ? hit.Type != "physical" : !string.IsNullOrEmpty(currentArchivePath);
            var profile = GetFileMenuProfile(single, selected.Count, inArchive);

            var items = ExplorerContextMenus.GetItems(profile, settings.ContextMenus);
            var fromSearch = selected.Any(row => row.GlobalSearchResult != null);
            PopulateExplorerMenu(menu.Items, items, tree: false, action => action switch
            {
                ExplorerMenuAction.ExportXml => selected.Any(CanExportXml),
                _ when fromSearch => action is ExplorerMenuAction.Open or ExplorerMenuAction.FileInfo or
                    ExplorerMenuAction.ArchiveInfo or ExplorerMenuAction.CopyName or ExplorerMenuAction.CopyPath,
                ExplorerMenuAction.Replace => editMode,
                ExplorerMenuAction.Paste => HasFilePasteSource(),
                _ => true
            }, action => GetExplorerMenuHandler(action, tree: false, single?.Node));
        }

        private static ExplorerMenuProfile GetFileMenuProfile(FileRow row, int selectionCount, bool insideArchive)
        {
            if (selectionCount == 0)
                return ExplorerContextMenus.GetProfile(insideArchive ? "list.empty.archive" : "list.empty.disk");
            if (row == null) return ExplorerContextMenus.GetProfile("list.multiple");
            if (row.Node?.IsPhysicalDirectory == true) return ExplorerContextMenus.GetProfile("list.folder.disk");
            if (row.Node?.Type == "rpf" || IsRpfName(row.Name)) return ExplorerContextMenus.GetProfile("list.archive");
            if (row.IsContainer || row.Node?.Type == "dir") return ExplorerContextMenus.GetProfile("list.folder.archive");
            return ExplorerContextMenus.ForFile(row.Name, insideArchive);
        }

        private bool HasFilePasteSource()
        {
            if (copiedEntries.Count > 0) return true;
            try { return Clipboard.ContainsFileDropList(); }
            catch (ExternalException) { return false; }
        }

        private void ArchiveTreeContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (sender is not ContextMenu menu) return;
            menu.Items.Clear();
            var node = GetSelectedTreeNode()?.Node;
            if (node == null) return;

            var physicalFolder = node.IsPhysicalDirectory;
            var physicalArchive = node.IsPhysicalFile && IsRpfName(node.Name);
            var nestedArchive = !physicalFolder && !physicalArchive && (node.Type == "rpf" || IsRpfName(node.Name));
            var root = node.Parent == null;
            string profileId;
            if (IsSearchNode(node)) profileId = "tree.search";
            else if (ReferenceEquals(node, gtaRootNode)) profileId = "tree.root.gta";
            else if (root) profileId = physicalFolder ? "tree.root.disk" : "tree.root.archive";
            else if (physicalFolder) profileId = "tree.folder.disk";
            else if (physicalArchive) profileId = "tree.archive.disk";
            else if (nestedArchive) profileId = "tree.archive.nested";
            else profileId = "tree.folder.archive";

            var enclosingArchive = physicalArchive ? node.SourcePath : GetArchivePath(node);
            var archiveAvailable = !string.IsNullOrEmpty(enclosingArchive) && File.Exists(enclosingArchive);
            var items = ExplorerContextMenus.GetItems(ExplorerContextMenus.GetProfile(profileId), settings.ContextMenus);
            PopulateExplorerMenu(menu.Items, items, tree: true, action => action switch
            {
                ExplorerMenuAction.Defragment or ExplorerMenuAction.ArchiveFix => archiveAvailable,
                ExplorerMenuAction.RecoverArchive => archiveAvailable && RpfNativeBridge.IsAvailable,
                _ => true
            }, action => GetExplorerMenuHandler(action, tree: true, node));
        }

        private RoutedEventHandler GetExplorerMenuHandler(ExplorerMenuAction action, bool tree, RpfNode node) => action switch
        {
            ExplorerMenuAction.Open => tree ? TreeOpen_Click : OpenSelected_Click,
            ExplorerMenuAction.FileInfo => ShowInfo_Click,
            ExplorerMenuAction.ArchiveInfo => tree ? TreeShowInfo_Click : ShowInfo_Click,
            ExplorerMenuAction.Export => tree ? TreeExportNode_Click : ExtractSelected_Click,
            ExplorerMenuAction.ExportXml => ExportXmlSelected_Click,
            ExplorerMenuAction.ExportArchive => tree ? TreeExtractAllFromArchive_Click : ExtractAllFromSelectedArchive_Click,
            ExplorerMenuAction.ExportFolder => ExtractAll_Click,
            ExplorerMenuAction.Import => tree ? TreeImportFile_Click : ImportFile_Click,
            ExplorerMenuAction.Replace => ReplaceSelected_Click,
            ExplorerMenuAction.NewFolder => tree ? TreeCreateDirectory_Click : CreateDirectory_Click,
            ExplorerMenuAction.NewArchive => CreateRpf_Click,
            ExplorerMenuAction.Paste => PasteEntries_Click,
            ExplorerMenuAction.CopyName => tree ? TreeCopyName_Click : CopyName_Click,
            ExplorerMenuAction.CopyPath => tree ? TreeCopyPath_Click : CopyPath_Click,
            ExplorerMenuAction.OpenInExplorer => TreeOpenInExplorer_Click,
            ExplorerMenuAction.Rename => tree ? TreeRename_Click : RenameSelected_Click,
            ExplorerMenuAction.Delete => tree ? TreeDelete_Click : DeleteSelected_Click,
            ExplorerMenuAction.Defragment => tree ? TreeDefragmentArchive_Click : DefragmentArchive_Click,
            ExplorerMenuAction.ArchiveFix => tree ? TreeFullFix_Click : FullFix_Click,
            ExplorerMenuAction.FolderArchiveFix => async (_, _) => await ExecuteFolderArchiveFixAsync(node.SourcePath),
            ExplorerMenuAction.RecoverArchive => TreeOnyxUnlock_Click,
            ExplorerMenuAction.PinRoot => AddFavorite_Click,
            ExplorerMenuAction.CloseRoot => CloseRoot_Click,
            ExplorerMenuAction.CloseSearch => (_, _) => CloseSpecificRoot(node),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        internal static void PopulateExplorerMenu(ItemCollection menu,
            IReadOnlyList<ExplorerMenuItemSetting> items, bool tree,
            Func<ExplorerMenuAction, bool> available = null,
            Func<ExplorerMenuAction, RoutedEventHandler> getHandler = null)
        {
            menu.Clear();
            var separator = false;
            foreach (var item in items)
            {
                separator |= item.SeparatorBefore;
                if (!item.Visible || !Enum.TryParse<ExplorerMenuAction>(item.Action, out var action) ||
                    available?.Invoke(action) == false)
                    continue;

                if (separator && menu.Count > 0) menu.Add(new Separator());
                separator = false;
                var header = item.Title ?? ExplorerContextMenus.GetTitle(action);
                var gesture = tree ? null : action switch
                {
                    ExplorerMenuAction.Open => "Enter",
                    ExplorerMenuAction.Paste => "Ctrl+V",
                    ExplorerMenuAction.Rename => "F2",
                    ExplorerMenuAction.Delete => "Del",
                    _ => null
                };
                var entry = MakeContextMenuItem(header, getHandler?.Invoke(action), MakeExplorerActionIcon(action), gesture);
                entry.Tag = item.Action;
                menu.Add(entry);
            }
            if (menu.Count == 0)
                menu.Add(new MenuItem { Header = "Нет доступных команд", IsEnabled = false });
        }

        private static UIElement MakeExplorerActionIcon(ExplorerMenuAction action) => action switch
        {
            ExplorerMenuAction.Open => BuildContextPathIcon(CtxIconOpen, "AccentHover"),
            ExplorerMenuAction.FileInfo or ExplorerMenuAction.ArchiveInfo => BuildContextPathIcon(CtxIconInfo, "AccentHover"),
            ExplorerMenuAction.Export => BuildContextPathIcon(CtxIconExport),
            ExplorerMenuAction.ExportXml => BuildContextPathIcon(CtxIconXml, "AccentHover"),
            ExplorerMenuAction.ExportArchive or ExplorerMenuAction.ExportFolder => BuildContextPathIcon(CtxIconExportAll, "AccentHover"),
            ExplorerMenuAction.Import => BuildContextPathIcon(CtxIconImport, "AccentHover"),
            ExplorerMenuAction.Replace => BuildContextPathIcon(CtxIconReplace),
            ExplorerMenuAction.NewFolder or ExplorerMenuAction.NewArchive => BuildContextPathIcon(CtxIconFolderNew),
            ExplorerMenuAction.Paste => BuildContextPathIcon(CtxIconPaste),
            ExplorerMenuAction.CopyName => BuildContextPathIcon(CtxIconCopy),
            ExplorerMenuAction.CopyPath => BuildContextPathIcon(CtxIconPath),
            ExplorerMenuAction.OpenInExplorer => BuildContextPathIcon(CtxIconExplorer),
            ExplorerMenuAction.Rename => BuildContextPathIcon(CtxIconRename),
            ExplorerMenuAction.Delete => BuildContextPathIcon(CtxIconDelete, "Danger"),
            ExplorerMenuAction.Defragment => BuildContextPathIcon(CtxIconDefrag),
            ExplorerMenuAction.ArchiveFix or ExplorerMenuAction.FolderArchiveFix => BuildArchiveFixMenuIcon(),
            ExplorerMenuAction.RecoverArchive => BuildContextPathIcon(CtxIconUnlock, "AccentHover"),
            ExplorerMenuAction.PinRoot => BuildContextPathIcon(CtxIconPin, "AccentHover"),
            ExplorerMenuAction.CloseRoot or ExplorerMenuAction.CloseSearch => BuildContextPathIcon(CtxIconClose),
            _ => null
        };
    }
}
