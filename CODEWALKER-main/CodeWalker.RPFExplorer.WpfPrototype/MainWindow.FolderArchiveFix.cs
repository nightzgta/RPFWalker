using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class MainWindow
    {
        private MenuItem MakeFolderArchiveFixMenuItem(RpfNode folder) =>
            MakeContextMenuItem("Archive Fix для всех RPF…",
                async (_, _) => await ExecuteFolderArchiveFixAsync(folder.SourcePath),
                BuildArchiveFixMenuIcon());

        private Task ExecuteFolderArchiveFixAsync(string directory) =>
            RunPhysicalArchiveOperationAsync("Archive Fix для папки", async token =>
            {
                var (archives, errors) = await Task.Run(() => FindFolderArchives(directory, token), token);
                var processed = 0;
                var cancelled = false;
                try
                {
                    for (var index = 0; index < archives.Count; index++)
                    {
                        token.ThrowIfCancellationRequested();
                        var archive = archives[index];
                        var relativePath = Path.GetRelativePath(directory, archive);
                        SetBusy(true, $"Archive Fix · {index + 1}/{archives.Count} · {relativePath}");
                        try
                        {
                            await ApplyPhysicalArchiveMutationAsync("Archive Fix", archive, backend.FullFixAsync, token);
                            processed++;
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            errors.Add(relativePath + " — " + ex.Message);
                            AppLog.Write("Folder Archive Fix FAILED: " + archive + " · " + ex);
                            continue;
                        }

                        if (string.Equals(currentArchivePath, archive, StringComparison.OrdinalIgnoreCase) ||
                            rootArchivePaths.Values.Contains(archive, StringComparer.OrdinalIgnoreCase))
                        {
                            try { await RefreshAfterPhysicalArchiveMutationAsync(archive); }
                            catch (Exception ex) { AppLog.Write("Folder Archive Fix view refresh FAILED: " + archive + " · " + ex); }
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    cancelled = true;
                }

                if (processed > 0 && currentNode?.IsPhysicalDirectory == true)
                {
                    try { await RefreshPhysicalProjectionAsync((FileList.SelectedItem as FileRow)?.Name); }
                    catch (Exception ex) { AppLog.Write("Folder Archive Fix view refresh FAILED: " + ex); }
                }

                var result = cancelled ? "Archive Fix остановлен" : "Archive Fix завершён";
                StatusText.Text = archives.Count == 0 && errors.Count == 0
                    ? "В папке и подпапках нет файлов .rpf"
                    : $"{result} · обработано файлов RPF: {processed}/{archives.Count} · ошибок: {errors.Count}";
                if (errors.Count > 0)
                {
                    var details = string.Join(Environment.NewLine, errors.Take(5));
                    if (errors.Count > 5) details += Environment.NewLine + $"Ещё ошибок: {errors.Count - 5}.";
                    MessageBox.Show(this, StatusText.Text + "\n\n" + details + "\n\nЛог:\n" + AppLog.Path,
                        "Archive Fix для папки", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }, cancellable: true);

        private static (List<string> Archives, List<string> Errors) FindFolderArchives(string root, CancellationToken token)
        {
            var archives = new List<string>();
            var errors = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);
            var options = new EnumerationOptions
            {
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            };
            while (pending.TryPop(out var directory))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry is DirectoryInfo child)
                            pending.Push(child.FullName);
                        else if (string.Equals(entry.Extension, ".rpf", StringComparison.OrdinalIgnoreCase))
                            archives.Add(entry.FullName);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    errors.Add(Path.GetRelativePath(root, directory) + " — " + ex.Message);
                    AppLog.Write("Folder Archive Fix scan FAILED: " + directory + " · " + ex);
                }
            }
            archives.Sort(StringComparer.OrdinalIgnoreCase);
            return (archives, errors);
        }
    }
}
