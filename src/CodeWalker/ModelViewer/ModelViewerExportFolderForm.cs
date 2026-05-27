using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace CodeWalker.ModelViewer
{
    internal sealed class ModelViewerExportFolderForm : Form
    {
        private readonly TextBox folderTextBox = new TextBox();
        private readonly Button modelFolderButton = new ModelViewerButton();
        private readonly Button desktopButton = new ModelViewerButton();
        private readonly Button cancelActionButton = new ModelViewerButton();
        private readonly Button exportButton = new ModelViewerButton();
        private readonly string modelFolder;

        public string SelectedFolder { get; private set; }

        public ModelViewerExportFolderForm(string formatLabel, string initialFolder, string modelFolder)
        {
            this.modelFolder = modelFolder;

            ModelViewerTheme.ApplyToForm(this);
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            KeyPreview = true;
            ClientSize = new Size(540, 174);
            Text = "Export " + formatLabel + " textures";

            var root = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14),
                BackColor = ModelViewerTheme.Canvas
            };

            var titleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 24,
                Text = "Export folder",
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = ModelViewerTheme.Text,
                BackColor = ModelViewerTheme.Canvas
            };

            var hintLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 22,
                Text = "Paste a path or use a quick location below.",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                ForeColor = ModelViewerTheme.SecondaryText,
                BackColor = ModelViewerTheme.Canvas
            };

            folderTextBox.Dock = DockStyle.Top;
            folderTextBox.Height = 30;
            folderTextBox.BorderStyle = BorderStyle.FixedSingle;
            folderTextBox.BackColor = ModelViewerTheme.Input;
            folderTextBox.ForeColor = ModelViewerTheme.Text;
            folderTextBox.Text = string.IsNullOrWhiteSpace(initialFolder) ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : initialFolder;

            var quickActions = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 38,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = ModelViewerTheme.Canvas,
                Margin = new Padding(0, 10, 0, 0)
            };

            ConfigureButton(modelFolderButton, "Model folder", 116, ModelViewerTheme.Separator);
            ConfigureButton(desktopButton, "Desktop", 88, ModelViewerTheme.Separator);
            modelFolderButton.Enabled = !string.IsNullOrWhiteSpace(modelFolder);
            modelFolderButton.Click += (s, e) => folderTextBox.Text = this.modelFolder;
            desktopButton.Click += (s, e) => folderTextBox.Text = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            quickActions.Controls.Add(modelFolderButton);
            quickActions.Controls.Add(desktopButton);

            var actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 38,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                BackColor = ModelViewerTheme.Canvas
            };

            ConfigureButton(exportButton, "Export", 96, ModelViewerTheme.Accent);
            ConfigureButton(cancelActionButton, "Cancel", 96, ModelViewerTheme.Separator);
            exportButton.Click += ExportButton_Click;
            cancelActionButton.Click += (s, e) => Close();
            actions.Controls.Add(exportButton);
            actions.Controls.Add(cancelActionButton);

            root.Controls.Add(actions);
            root.Controls.Add(quickActions);
            root.Controls.Add(folderTextBox);
            root.Controls.Add(hintLabel);
            root.Controls.Add(titleLabel);
            Controls.Add(root);

            AcceptButton = exportButton;
            CancelButton = cancelActionButton;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            CodeWalker.ListViewExtensions.UseImmersiveDarkMode(Handle, true);
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ExportButton_Click(object sender, EventArgs e)
        {
            var folder = (folderTextBox.Text ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(folder))
            {
                MessageBox.Show(this, "Specify an export folder.", "Model Viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try
            {
                Directory.CreateDirectory(folder);
                SelectedFolder = folder;
                DialogResult = DialogResult.OK;
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Unable to use that export folder.\n" + ex.Message, "Model Viewer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static void ConfigureButton(Button button, string text, int width, Color borderColor)
        {
            button.Text = text;
            button.Width = width;
            button.Height = 30;
            button.Margin = new Padding(0, 0, 8, 0);
            ModelViewerTheme.ApplyButton(button, borderColor);
        }
    }
}
