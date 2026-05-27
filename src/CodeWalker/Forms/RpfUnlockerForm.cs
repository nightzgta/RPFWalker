using CodeWalker.Tools;
using System;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CodeWalker.Forms
{
    public class RpfUnlockerForm : Form
    {
        private readonly TextBox archivePathTextBox;
        private readonly Button browseButton;
        private readonly Button analyzeButton;
        private readonly Button unlockButton;
        private readonly Button forceMirzButton;
        private readonly Button forceNgButton;
        private readonly Label summaryValueLabel;
        private readonly Label typeValueLabel;
        private readonly TextBox detailsTextBox;
        private readonly Label statusLabel;

        private static readonly Color BaseColor = Color.FromArgb(24, 24, 24);
        private static readonly Color LayerColor = Color.FromArgb(31, 31, 31);
        private static readonly Color ControlColor = Color.FromArgb(38, 38, 38);
        private static readonly Color ControlHoverColor = Color.FromArgb(48, 48, 48);
        private static readonly Color ControlPressedColor = Color.FromArgb(30, 30, 30);
        private static readonly Color SeparatorColor = Color.FromArgb(55, 55, 55);
        private static readonly Color TextColor = Color.FromArgb(242, 242, 242);
        private static readonly Color SecondaryTextColor = Color.FromArgb(166, 166, 166);
        private static readonly Color AccentColor = Color.FromArgb(96, 205, 255);
        private static readonly Color AccentSoftColor = Color.FromArgb(40, 96, 205, 255);
        private static readonly Color SuccessColor = Color.FromArgb(126, 211, 132);
        private static readonly Color WarningColor = Color.FromArgb(255, 205, 90);

        public RpfUnlockerForm(string initialArchivePath = null)
        {
            Text = "RPF Unlocker";
            StartPosition = FormStartPosition.CenterParent;
            MinimumSize = new Size(760, 520);
            Size = new Size(860, 620);
            BackColor = BaseColor;
            ForeColor = TextColor;
            Font = new Font("Segoe UI", 9F);

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 5,
                Padding = new Padding(16),
                BackColor = BaseColor
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            Controls.Add(root);

            var titlePanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.TopDown,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0)
            };
            titlePanel.Controls.Add(new Label
            {
                Text = "RPF Unlocker",
                AutoSize = true,
                Font = new Font("Segoe UI Semibold", 14F, FontStyle.Bold),
                ForeColor = TextColor,
                Margin = new Padding(0, 0, 0, 4)
            });
            titlePanel.Controls.Add(new Label
            {
                Text = "Анализ и снятие защиты RPF через ONYX backend.",
                AutoSize = true,
                ForeColor = SecondaryTextColor,
                Margin = new Padding(0, 0, 0, 14)
            });
            root.Controls.Add(titlePanel, 0, 0);

            var pathPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 3,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 12)
            };
            pathPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            pathPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            pathPanel.Controls.Add(new Label
            {
                Text = "RPF архив:",
                AutoSize = true,
                ForeColor = SecondaryTextColor,
                Margin = new Padding(0, 8, 10, 0)
            }, 0, 0);

            archivePathTextBox = new TextBox
            {
                Dock = DockStyle.Top,
                Margin = new Padding(0, 0, 10, 0),
                BackColor = ControlColor,
                ForeColor = TextColor,
                BorderStyle = BorderStyle.FixedSingle
            };
            pathPanel.Controls.Add(archivePathTextBox, 1, 0);

            browseButton = CreateActionButton("Обзор...");
            browseButton.Click += BrowseButton_Click;
            pathPanel.Controls.Add(browseButton, 2, 0);
            root.Controls.Add(pathPanel, 0, 1);

            var actionsPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 14)
            };

            analyzeButton = CreatePrimaryButton("Анализ");
            analyzeButton.Click += async (s, e) => await AnalyzeAsync();
            unlockButton = CreatePrimaryButton("Unlock");
            unlockButton.Click += async (s, e) => await UnlockAsync();
            forceMirzButton = CreateActionButton("Force MIRZ");
            forceMirzButton.Click += async (s, e) => await ForceUnlockAsync("MIRZ");
            forceNgButton = CreateActionButton("Force NG");
            forceNgButton.Click += async (s, e) => await ForceUnlockAsync("NG");

            actionsPanel.Controls.Add(analyzeButton);
            actionsPanel.Controls.Add(unlockButton);
            actionsPanel.Controls.Add(forceMirzButton);
            actionsPanel.Controls.Add(forceNgButton);
            root.Controls.Add(actionsPanel, 0, 2);

            var infoLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                BackColor = BaseColor,
                Margin = new Padding(0)
            };
            infoLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            infoLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

            var summaryPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                ColumnCount = 4,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 12),
                BackColor = BaseColor
            };
            summaryPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            summaryPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            summaryPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            summaryPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));

            summaryPanel.Controls.Add(CreateMetaLabel("Защита:"), 0, 0);
            summaryValueLabel = CreateValueLabel("-");
            summaryPanel.Controls.Add(summaryValueLabel, 1, 0);
            summaryPanel.Controls.Add(CreateMetaLabel("Тип:"), 2, 0);
            typeValueLabel = CreateValueLabel("-");
            summaryPanel.Controls.Add(typeValueLabel, 3, 0);
            infoLayout.Controls.Add(summaryPanel, 0, 0);

            detailsTextBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ScrollBars = ScrollBars.Vertical,
                ReadOnly = true,
                BackColor = LayerColor,
                ForeColor = TextColor,
                BorderStyle = BorderStyle.FixedSingle,
                Font = new Font("Consolas", 9.5F)
            };
            infoLayout.Controls.Add(detailsTextBox, 0, 1);
            root.Controls.Add(infoLayout, 0, 3);

            statusLabel = new Label
            {
                AutoSize = true,
                ForeColor = SecondaryTextColor,
                Margin = new Padding(0, 10, 0, 0)
            };
            root.Controls.Add(statusLabel, 0, 4);

            archivePathTextBox.Text = initialArchivePath ?? string.Empty;
            UpdateAvailabilityStatus();
        }

        private Button CreatePrimaryButton(string text)
        {
            return CreateButton(text, AccentSoftColor, AccentColor, new Padding(12, 6, 12, 6));
        }

        private Button CreateActionButton(string text)
        {
            return CreateButton(text, ControlColor, SeparatorColor, new Padding(10, 5, 10, 5));
        }

        private Button CreateButton(string text, Color backColor, Color borderColor, Padding padding)
        {
            var button = new Button
            {
                Text = text,
                AutoSize = true,
                FlatStyle = FlatStyle.Flat,
                BackColor = backColor,
                ForeColor = TextColor,
                Margin = new Padding(0, 0, 10, 0),
                Padding = padding,
                UseVisualStyleBackColor = false
            };
            button.FlatAppearance.BorderSize = 1;
            button.FlatAppearance.BorderColor = borderColor;
            button.FlatAppearance.MouseOverBackColor = ControlHoverColor;
            button.FlatAppearance.MouseDownBackColor = ControlPressedColor;
            return button;
        }

        private Label CreateMetaLabel(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = SecondaryTextColor,
                Margin = new Padding(0, 4, 10, 0)
            };
        }

        private Label CreateValueLabel(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                ForeColor = TextColor,
                Margin = new Padding(0, 4, 18, 0)
            };
        }

        private void BrowseButton_Click(object sender, EventArgs e)
        {
            using (var dialog = new OpenFileDialog())
            {
                dialog.Filter = "RPF archive (*.rpf)|*.rpf|All files (*.*)|*.*";
                dialog.Title = "Выбери RPF архив";
                if (File.Exists(archivePathTextBox.Text))
                {
                    dialog.FileName = archivePathTextBox.Text;
                }

                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    archivePathTextBox.Text = dialog.FileName;
                }
            }
        }

        private async Task AnalyzeAsync()
        {
            var archivePath = archivePathTextBox.Text.Trim();
            if (!ValidatePath(archivePath)) return;

            await RunBusyAsync("Анализируем архив...", async () =>
            {
                var result = await Task.Run(() => OnyxRpfUtilityBridge.Analyze(archivePath));
                ApplyAnalysisResult(result);
                statusLabel.Text = "Анализ завершен.";
            });
        }

        private async Task UnlockAsync()
        {
            var archivePath = archivePathTextBox.Text.Trim();
            if (!ValidatePath(archivePath)) return;

            var confirm = MessageBox.Show(
                this,
                "Unlock изменит архив на диске. Продолжаем?",
                "RPF Unlocker",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (confirm != DialogResult.Yes) return;

            await RunBusyAsync("Снимаем защиту архива...", async () =>
            {
                await Task.Run(() => OnyxRpfUtilityBridge.Unlock(archivePath));
                var result = await Task.Run(() => OnyxRpfUtilityBridge.Analyze(archivePath));
                ApplyAnalysisResult(result);
                statusLabel.Text = "Unlock завершен.";
            });
        }

        private async Task ForceUnlockAsync(string mode)
        {
            var archivePath = archivePathTextBox.Text.Trim();
            if (!ValidatePath(archivePath)) return;

            var confirm = MessageBox.Show(
                this,
                "Force unlock обходит авто-детект ONYX и пытается снять защиту напрямую.\nИспользуй только если обычный Unlock ошибается.\n\nПродолжаем?",
                "RPF Unlocker",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (confirm != DialogResult.Yes) return;

            await RunBusyAsync("Выполняем Force " + mode + "...", async () =>
            {
                if (string.Equals(mode, "MIRZ", StringComparison.OrdinalIgnoreCase))
                {
                    await Task.Run(() => OnyxRpfUtilityBridge.ForceUnlockMirz(archivePath));
                }
                else
                {
                    await Task.Run(() => OnyxRpfUtilityBridge.ForceUnlockNg(archivePath));
                }

                var result = await Task.Run(() => OnyxRpfUtilityBridge.Analyze(archivePath));
                ApplyAnalysisResult(result);
                statusLabel.Text = "Force " + mode + " завершен.";
            });
        }

        private async Task RunBusyAsync(string busyText, Func<Task> action)
        {
            try
            {
                SetBusy(true, busyText);
                await action();
            }
            catch (Exception ex)
            {
                statusLabel.Text = "Ошибка: " + ex.Message;
                AppendDetails("ERROR", ex.ToString());
                MessageBox.Show(this, ex.Message, "RPF Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, statusLabel.Text);
            }
        }

        private bool ValidatePath(string archivePath)
        {
            if (!OnyxRpfUtilityBridge.IsAvailable(out var reason))
            {
                statusLabel.Text = "ONYX backend недоступен.";
                MessageBox.Show(this, reason, "RPF Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            {
                MessageBox.Show(this, "Выбери существующий .rpf архив.", "RPF Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            if (!archivePath.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "RPF Unlocker работает только с .rpf файлами.", "RPF Unlocker", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }

            return true;
        }

        private void ApplyAnalysisResult(OnyxProtectionAnalysisResult result)
        {
            summaryValueLabel.Text = result.IsProtected ? "Да" : "Нет";
            summaryValueLabel.ForeColor = result.IsProtected ? WarningColor : SuccessColor;
            typeValueLabel.Text = string.IsNullOrWhiteSpace(result.ProtectionTypeName)
                ? result.ProtectionType
                : result.ProtectionTypeName;

            var sb = new StringBuilder();
            sb.AppendLine("RPF Unlocker result");
            sb.AppendLine(new string('-', 48));
            sb.AppendLine("Protected: " + (result.IsProtected ? "Yes" : "No"));
            sb.AppendLine("Type: " + (string.IsNullOrWhiteSpace(result.ProtectionTypeName) ? result.ProtectionType : result.ProtectionTypeName));

            if (result.InvalidDirectoryNames.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Invalid directories:");
                foreach (var item in result.InvalidDirectoryNames)
                {
                    sb.AppendLine(" - " + item);
                }
            }

            if (result.InvalidFileNames.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Invalid files:");
                foreach (var item in result.InvalidFileNames)
                {
                    sb.AppendLine(" - " + item);
                }
            }

            if (result.LogMessages.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Analysis log:");
                foreach (var item in result.LogMessages)
                {
                    sb.AppendLine(" - " + item);
                }
            }

            detailsTextBox.Text = sb.ToString().TrimEnd();
            detailsTextBox.SelectionStart = 0;
            detailsTextBox.SelectionLength = 0;
        }

        private void AppendDetails(string header, string text)
        {
            if (detailsTextBox.TextLength > 0)
            {
                detailsTextBox.AppendText(Environment.NewLine + Environment.NewLine);
            }

            detailsTextBox.AppendText(header + Environment.NewLine + text);
        }

        private void SetBusy(bool busy, string text)
        {
            analyzeButton.Enabled = !busy;
            unlockButton.Enabled = !busy;
            forceMirzButton.Enabled = !busy;
            forceNgButton.Enabled = !busy;
            browseButton.Enabled = !busy;
            archivePathTextBox.Enabled = !busy;
            statusLabel.Text = text;
            UseWaitCursor = busy;
        }

        private void UpdateAvailabilityStatus()
        {
            if (OnyxRpfUtilityBridge.IsAvailable(out var reason))
            {
                statusLabel.Text = "ONYX backend готов.";
            }
            else
            {
                statusLabel.Text = reason;
            }
        }
    }
}
