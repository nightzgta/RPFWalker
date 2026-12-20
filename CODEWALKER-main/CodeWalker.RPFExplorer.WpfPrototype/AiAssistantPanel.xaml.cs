// CodeWalker.RPFExplorer.WpfPrototype/AiAssistantPanel.xaml.cs
using CodeWalker.AI;
using CodeWalker.AI.Bridge;
using CodeWalker.AI.Mcp;
using CodeWalker.AI.Security;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class AiAssistantPanel : UserControl
    {
        private RpfWalkerAiRuntime runtime;
        private NamedPipeApplicationBridgeServer pipeServer;
        private LocalHttpMcpServer httpServer;
        private IReadOnlyList<McpToolDefinition> cachedTools = Array.Empty<McpToolDefinition>();
        private List<PendingOperationPlan> displayedPlans = new List<PendingOperationPlan>();
        private bool suppressReadOnlyEvent;

        public AiAssistantPanel()
        {
            InitializeComponent();
        }

        internal void AttachRuntime(RpfWalkerAiRuntime aiRuntime, NamedPipeApplicationBridgeServer namedPipeServer, LocalHttpMcpServer localHttpServer = null)
        {
            runtime = aiRuntime;
            pipeServer = namedPipeServer;
            httpServer = localHttpServer;
            if (runtime == null) return;

            cachedTools = runtime.Mcp.GetTools();
            runtime.OperationLog.OperationRecorded += _ => Dispatcher.BeginInvoke(RefreshOperationsList);
            runtime.Confirmations.PlanChanged += _ => Dispatcher.BeginInvoke(RefreshPendingPlansList);

            LoadSettingsIntoUi();
            PopulateQuickCommands();
            RefreshBlenderStatus();
            RefreshToolsList();
            RefreshOperationsList();
            RefreshPendingPlansList();
            _ = RefreshLivePanelsAsync();
        }

        private void LoadSettingsIntoUi()
        {
            HttpEnabledCheckBox.IsChecked = httpServer?.IsRunning == true;
            suppressReadOnlyEvent = true;
            try
            {
                ReadOnlyModeCheckBox.IsChecked = runtime?.Security.ReadOnlyMode ?? true;
            }
            finally
            {
                suppressReadOnlyEvent = false;
            }
            AllowedRootsBox.Text = string.Join(Environment.NewLine, runtime.Security.AllowedRoots);
            BlenderPathBox.Text = ExplorerSettings.Current.BlenderPath ?? string.Empty;
            UpdateBadges();
        }

        private void PopulateQuickCommands()
        {
            var selfExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RPF Walker.exe");
            var endpoint = httpServer?.IsRunning == true ? httpServer.EndpointUrl : null;
            CopyHttpButton.IsEnabled = CopyTokenButton.IsEnabled = endpoint != null;
            ClaudeHttpCmdBox.Text = endpoint ?? "HTTP выключен";
            ClaudeStdioCmdBox.Text = $"claude mcp add rpfwalker -- \"{selfExe}\" --mcp";
            HttpEndpointBadge.Text = endpoint?.Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase) ?? "HTTP выкл.";
        }

        private void RefreshBlenderStatus()
        {
            if (runtime == null) return;
            try
            {
                var customPath = BlenderPathBox?.Text?.Trim();
                runtime.ModelWorkshop.CustomBlenderPath = string.IsNullOrWhiteSpace(customPath) ? null : customPath;
                var env = runtime.ModelWorkshop.DetectBlenderEnvironment();
                if (!env.Installed)
                {
                    BlenderStatusText.Text = "Blender: не найден (укажи путь к blender.exe через «Обзор…»)";
                    BlenderStatusText.Foreground = (Brush)FindResource("ArchiveEncryptionRed");
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(BlenderPathBox.Text) && !string.IsNullOrWhiteSpace(env.ExecutablePath))
                        BlenderPathBox.Text = env.ExecutablePath;
                    if (!env.SollumzInstalled)
                    {
                        BlenderStatusText.Text = $"Blender: {env.DetectedVersion} ({env.ExecutablePath})\nSollumz: не найден";
                        BlenderStatusText.Foreground = (Brush)FindResource("ArchiveEncryptionBlue");
                    }
                    else
                    {
                        BlenderStatusText.Text = $"Blender: {env.DetectedVersion} ({env.ExecutablePath})\nSollumz: установлен (готово к работе)";
                        BlenderStatusText.Foreground = (Brush)FindResource("ArchiveEncryptionBlue");
                    }
                }
            }
            catch (Exception ex)
            {
                BlenderStatusText.Text = "Ошибка проверки Blender: " + ex.Message;
            }
        }

        internal void ShowLiveActivity(McpActivityEvent ev, string label, bool running)
        {
            if (LiveActivityStrip == null || LiveActivityText == null) return;
            LiveActivityStrip.Visibility = Visibility.Visible;
            if (LiveActivityBar != null)
                LiveActivityBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
            LiveActivityText.Text = label;
            LiveActivityText.Foreground = (Brush)FindResource(
                running ? "ArchiveEncryptionBlue" : ev.Success ? "Text" : "ArchiveEncryptionRed");
            if (!running)
                RefreshOperationsList();
        }

        private void UpdateBadges()
        {
            if (runtime == null) return;
            var ro = runtime.Security.ReadOnlyMode;
            ModeBadgeText.Text = ro ? "READ-ONLY" : "WRITE (CONFIRMED)";
            ModeBadgeText.Foreground = (Brush)FindResource(ro ? "ArchiveEncryptionBlue" : "ArchiveEncryptionRed");
            McpStatusSummaryText.Text =
                $"STDIO {(pipeServer?.IsRunning == true ? "ONLINE" : "OFF")} · Tools: {cachedTools.Count} · Resources: {runtime.Mcp.GetResources().Count} · Prompts: {runtime.Mcp.GetPrompts().Count}";
        }

        internal async Task RefreshLivePanelsAsync()
        {
            if (runtime == null) return;
            try
            {
                await runtime.SharedContext.RefreshLiveContextAsync(runtime.Bridge, runtime.Workspace, runtime.OperationLog);
                var archive = await runtime.Bridge.GetActiveArchiveAsync();
                var viewer = await runtime.Bridge.GetViewerStateAsync();
                var modelInfo = viewer?.IsOpen == true ? await runtime.Bridge.GetViewerModelInfoAsync() : null;

                ArchiveContextBox.Text = archive?.HasActiveArchive == true
                    ? $"Archive: {archive.ArchivePath}\nFolder: {archive.CurrentFolderPath ?? "/"}\nSelected: {archive.SelectedEntryName ?? "—"}\nVisible items: {archive.VisibleRowCount}\nOpen roots: {archive.OpenRootPaths.Count}"
                    : $"Активный RPF не выбран.\nОткрытых корней: {archive?.OpenRootPaths?.Count ?? 0}";

                ViewerContextBox.Text = viewer?.IsOpen == true
                    ? $"Model: {viewer.DisplayName} ({viewer.AssetFormat})\nSource: {viewer.SourcePath}\nLOD: {viewer.ActiveLod} · Lighting: {viewer.LightingMode}\n" +
                      (modelInfo != null
                          ? $"Meshes: {modelInfo.MeshCount} · Verts: {modelInfo.VertexCount:N0} · Tris: {modelInfo.TriangleCount:N0}\nMaterials: {modelInfo.MaterialCount} · Textures: {modelInfo.UniqueTextureCount} (missing: {modelInfo.MissingTextureCount}) · Bones: {modelInfo.BoneCount}"
                          : "Сцена загружается…")
                    : "Model Viewer не открыт.";

                var selfExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "RPF Walker.exe");
                McpBridgeInfoBox.Text =
                    $"HTTP MCP: {(httpServer?.IsRunning == true ? httpServer.EndpointUrl : "Stopped")}\n" +
                    $"STDIO MCP: \"{selfExe}\" --mcp\n" +
                    $"Bridge Pipe: {pipeServer?.PipeName ?? "stopped"} ({(pipeServer?.IsRunning == true ? "Listening" : "Stopped")})\n" +
                    $"Tools: {cachedTools.Count} · Resources: {runtime.Mcp.GetResources().Count} · Prompts: {runtime.Mcp.GetPrompts().Count}\n" +
                    $"Mode: headless=false · {(runtime.Security.ReadOnlyMode ? "READ-ONLY (в приложении)" : "WRITE WITH CONFIRMATION (в приложении)")}";

                PopulateQuickCommands();
                UpdateBadges();
                RefreshToolsList();
                RefreshOperationsList();
                RefreshPendingPlansList();
            }
            catch (Exception ex)
            {
                McpStatusSummaryText.Text = "Refresh error: " + ex.Message;
            }
        }

        private void RefreshToolsList()
        {
            var filter = ToolFilterBox?.Text?.Trim() ?? string.Empty;
            var filtered = cachedTools.Where(t =>
                string.IsNullOrEmpty(filter) ||
                t.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                t.Category.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                (t.Description?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)).ToList();

            ToolsHeaderLabel.Text = $"MCP TOOLS ({filtered.Count}/{cachedTools.Count})";
            ToolsListBox.ItemsSource = filtered.Select(t =>
                $"[{(t.AccessLevel == ToolAccessLevel.ReadOnly ? "RO" : t.AccessLevel == ToolAccessLevel.UiAction ? "UI" : "RW")}] {t.Name} ({t.Category}) — {t.Description}").ToList();
        }

        private void RefreshOperationsList()
        {
            if (runtime == null) return;
            var recent = runtime.OperationLog.GetRecent(60);
            OperationsListBox.ItemsSource = recent.Select(r =>
                $"{r.TimestampUtc.ToLocalTime():HH:mm:ss} [{(r.Success ? "OK" : "ERR")}] {r.Name} ({r.DurationMs}ms){(string.IsNullOrEmpty(r.Summary) ? string.Empty : " — " + r.Summary)}").ToList();
        }

        private void RefreshPendingPlansList()
        {
            if (runtime == null) return;
            displayedPlans = runtime.Confirmations.ListPlans(includeCompleted: false).ToList();
            PendingPlansListBox.ItemsSource = displayedPlans.Count == 0
                ? new[] { "Нет планов, ожидающих подтверждения." }
                : displayedPlans.Select(p => $"[{p.Status}] {p.PlanId[..8]} · {p.OperationType} · {p.Summary} ({p.AffectedEntries.Count} items)").ToList();
        }

        private void ReadOnlyModeCheckBox_Changed(object sender, RoutedEventArgs e)
        {
            if (suppressReadOnlyEvent || runtime == null) return;
            var ro = ReadOnlyModeCheckBox.IsChecked != false;
            runtime.Security.ReadOnlyMode = ro;

            UpdateBadges();
            SettingsStatusText.Text = ro
                ? "Включён режим READ-ONLY."
                : "Разрешены экспорт и запись. Для изменения архива подтвердите план.";
        }

        private void HttpEnabled_Click(object sender, RoutedEventArgs e)
        {
            if (runtime == null || Window.GetWindow(this) is not MainWindow mw) return;
            try
            {
                httpServer = mw.SetHttpEnabled(HttpEnabledCheckBox.IsChecked == true);
                SettingsStatusText.Text = httpServer == null ? "HTTP выключен." : "HTTP включён. Для подключения нужен токен.";
            }
            catch (Exception ex)
            {
                httpServer = mw.McpHttpServer;
                SettingsStatusText.Text = ex.Message;
            }
            HttpEnabledCheckBox.IsChecked = httpServer?.IsRunning == true;
            PopulateQuickCommands();
            _ = RefreshLivePanelsAsync();
        }

        private void CopyToken_Click(object sender, RoutedEventArgs e)
        {
            if (httpServer?.IsRunning != true) return;
            Clipboard.SetText(httpServer.AccessToken);
            SettingsStatusText.Text = "Токен скопирован. Не публикуйте его.";
        }

        private void CopyClaudeHttpCmd_Click(object sender, RoutedEventArgs e)
        {
            if (httpServer?.IsRunning != true) return;
            Clipboard.SetText($"claude mcp add --transport http rpfwalker {httpServer.EndpointUrl} --header \"Authorization: Bearer {httpServer.AccessToken}\"");
            SettingsStatusText.Text = "Команда с секретным токеном скопирована. Не публикуйте её.";
        }

        private void CopyClaudeStdioCmd_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(ClaudeStdioCmdBox.Text);
            SettingsStatusText.Text = "Команда Claude Code (STDIO) скопирована.";
        }

        private void CopyBlenderCmd_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText("claude mcp add blender -- uvx blender-mcp");
            SettingsStatusText.Text = "Команда подключения Blender MCP скопирована.";
        }

        private void CopyMcpConfig_Click(object sender, RoutedEventArgs e)
        {
            Clipboard.SetText(EmbeddedMcpCliHost.BuildConfig());
            SettingsStatusText.Text = "JSON для RPF Walker скопирован.";
        }

        private void CopyPhotoCraftConfig_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                bool toml = sender is Button { Tag: "toml" };
                Clipboard.SetText(toml ? EmbeddedMcpCliHost.BuildPhotoCraftToml() : EmbeddedMcpCliHost.BuildConfig(includePhotoCraft: true));
                SettingsStatusText.Text = (toml ? "TOML" : "JSON") + " для RPF Walker и PhotoCraft скопирован. Папка обмена: " +
                    Path.Combine(ExplorerSettings.SettingsFolderPath, "PhotoCraft");
            }
            catch (Exception ex) { SettingsStatusText.Text = ex.Message; }
        }

        private void BrowseBlender_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Выберите blender.exe",
                Filter = "Blender (blender.exe)|blender.exe|Executable (*.exe)|*.exe",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() == true)
            {
                BlenderPathBox.Text = dlg.FileName;
                ExplorerSettings.Current.BlenderPath = dlg.FileName;
                ExplorerSettings.Current.Save();
                RefreshBlenderStatus();
                SettingsStatusText.Text = "Путь к Blender сохранён.";
            }
        }

        private void CheckBlender_Click(object sender, RoutedEventArgs e)
        {
            var typed = BlenderPathBox?.Text?.Trim();
            ExplorerSettings.Current.BlenderPath = string.IsNullOrWhiteSpace(typed) ? null : typed;
            ExplorerSettings.Current.Save();
            RefreshBlenderStatus();
        }

        private async void RefreshAll_Click(object sender, RoutedEventArgs e)
        {
            RefreshBlenderStatus();
            await RefreshLivePanelsAsync();
        }

        private void ClosePanel_Click(object sender, RoutedEventArgs e)
        {
            if (Window.GetWindow(this) is MainWindow mw)
            {
                mw.SetAiPanelVisible(false);
            }
        }

        private void ToolFilterBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshToolsList();

        private PendingOperationPlan GetSelectedPendingPlan()
        {
            var idx = PendingPlansListBox.SelectedIndex;
            if (idx < 0 || idx >= displayedPlans.Count) return null;
            return displayedPlans[idx];
        }

        private void ApprovePlanOnly_Click(object sender, RoutedEventArgs e)
        {
            var plan = GetSelectedPendingPlan();
            if (plan == null || runtime == null) return;
            try
            {
                if (MessageBox.Show(plan.DescribeForApproval(), "RPF Walker MCP", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                runtime.Confirmations.Approve(plan.PlanId, Environment.UserName);
                RefreshPendingPlansList();
                SettingsStatusText.Text = $"План {plan.PlanId[..8]} одобрен.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Подтверждение плана", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private async void ApproveAndApplyPlan_Click(object sender, RoutedEventArgs e)
        {
            var plan = GetSelectedPendingPlan();
            if (plan == null || runtime == null) return;

            if (runtime.Security.ReadOnlyMode)
            {
                MessageBox.Show("Включён режим READ-ONLY. Снимите галочку READ-ONLY во вкладке «Настройка и гайд» для применения изменений в архив.",
                    "READ-ONLY режим", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var confirm = MessageBox.Show(
                plan.DescribeForApproval() + "\n\nПеред изменением будет создана резервная копия.",
                "Подтверждение изменения RPF",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning, MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes) return;

            try
            {
                if (plan.Status == ConfirmationStatus.Pending)
                    runtime.Confirmations.Approve(plan.PlanId, Environment.UserName);

                if (string.Equals(plan.OperationType, "archive_repair", StringComparison.OrdinalIgnoreCase))
                {
                    var result = await runtime.Diagnostics.ExecuteConfirmedRepairAsync(plan.PlanId);
                    await runtime.Bridge.RefreshArchiveInGuiAsync(plan.ArchivePath);
                    MessageBox.Show($"Ремонт выполнен.\nБэкап: {result.BackupPath}", "Ремонт RPF", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                else
                {
                    var (_, validation, backup, finalEnc, _, _) = await runtime.Workspace.ApplyConfirmedPlanAsync(plan.PlanId);
                    await runtime.Bridge.RefreshArchiveInGuiAsync(plan.ArchivePath);
                    MessageBox.Show($"Изменения применены ({finalEnc}).\nВалидация: {(validation.IsValid ? "OK" : "Предупреждения")}\nБэкап: {backup.BackupFilePath}", "Изменение RPF", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                await RefreshLivePanelsAsync();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка применения плана: " + ex.Message, "Ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RejectPlan_Click(object sender, RoutedEventArgs e)
        {
            var plan = GetSelectedPendingPlan();
            if (plan == null || runtime == null) return;
            try
            {
                runtime.Confirmations.Reject(plan.PlanId, "Отклонено пользователем в UI");
                RefreshPendingPlansList();
                SettingsStatusText.Text = $"План {plan.PlanId[..8]} отклонён.";
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "Отклонение плана", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void SaveAiSettings_Click(object sender, RoutedEventArgs e)
        {
            if (runtime == null) return;
            var ro = ReadOnlyModeCheckBox.IsChecked != false;
            var roots = (AllowedRootsBox.Text ?? string.Empty)
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            try
            {
                runtime.Security.SetAllowedRoots(roots);
            }
            catch (Exception ex)
            {
                SettingsStatusText.Text = ex.Message;
                return;
            }
            ExplorerSettings.Current.McpAllowedRoots = roots;
            runtime.Security.ReadOnlyMode = ro;

            var blenderPath = BlenderPathBox?.Text?.Trim();
            ExplorerSettings.Current.BlenderPath = string.IsNullOrWhiteSpace(blenderPath) ? null : blenderPath;
            ExplorerSettings.Current.Save();
            runtime.ModelWorkshop.CustomBlenderPath = ExplorerSettings.Current.BlenderPath;
            RefreshBlenderStatus();

            UpdateBadges();
            SettingsStatusText.Text = "Настройки сохранены.";
        }
    }
}
