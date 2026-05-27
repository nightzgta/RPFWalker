using CodeWalker.WinForms;
using System.Drawing;
using System.Windows.Forms;

namespace CodeWalker.ModelViewer
{
    internal sealed class ModelViewerButton : Button
    {
        private bool hovered;
        private bool pressed;
        private bool selected;

        public Color AccentBorderColor { get; set; } = ModelViewerTheme.Separator;
        public bool IsSelected
        {
            get => selected;
            set
            {
                if (selected == value) return;
                selected = value;
                Invalidate();
            }
        }

        public ModelViewerButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.UserPaint, true);
            FlatStyle = FlatStyle.Flat;
            UseVisualStyleBackColor = false;
            BackColor = ModelViewerTheme.Input;
            ForeColor = ModelViewerTheme.Text;
            FlatAppearance.BorderSize = 0;
            TabStop = false;
        }

        protected override void OnMouseEnter(System.EventArgs e)
        {
            hovered = true;
            Invalidate();
            base.OnMouseEnter(e);
        }

        protected override void OnMouseLeave(System.EventArgs e)
        {
            hovered = false;
            pressed = false;
            Invalidate();
            base.OnMouseLeave(e);
        }

        protected override void OnMouseDown(MouseEventArgs mevent)
        {
            if (mevent.Button == MouseButtons.Left)
            {
                pressed = true;
                Invalidate();
            }
            base.OnMouseDown(mevent);
        }

        protected override void OnMouseUp(MouseEventArgs mevent)
        {
            pressed = false;
            Invalidate();
            base.OnMouseUp(mevent);
        }

        protected override void OnEnabledChanged(System.EventArgs e)
        {
            Invalidate();
            base.OnEnabledChanged(e);
        }

        protected override void OnPaint(PaintEventArgs pevent)
        {
            var bounds = ClientRectangle;
            var backgroundColor = !Enabled
                ? ModelViewerTheme.Card
                : selected
                    ? ModelViewerTheme.AccentSoft
                    : pressed
                    ? ModelViewerTheme.AccentSoft
                    : hovered
                        ? Color.FromArgb(56, 64, 77)
                        : ModelViewerTheme.Input;
            var textColor = Enabled ? ModelViewerTheme.Text : ModelViewerTheme.SecondaryText;
            var borderColor = Enabled ? AccentBorderColor : ModelViewerTheme.Separator;

            using (var background = new SolidBrush(backgroundColor))
            using (var border = new Pen(borderColor))
            {
                pevent.Graphics.FillRectangle(background, bounds);
                pevent.Graphics.DrawRectangle(border, 0, 0, bounds.Width - 1, bounds.Height - 1);
            }

            var textBounds = new Rectangle(8, 0, System.Math.Max(0, bounds.Width - 16), bounds.Height);
            TextRenderer.DrawText(
                pevent.Graphics,
                Text,
                Font,
                textBounds,
                textColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }

    internal static class ModelViewerPanelChrome
    {
        public static Label BuildHeader(string text, int height = 24)
        {
            return new Label
            {
                Dock = DockStyle.Top,
                Height = height,
                Text = text,
                Font = new Font("Segoe UI", height > 24 ? 10F : 9.5F, FontStyle.Bold),
                ForeColor = ModelViewerTheme.Text,
                BackColor = ModelViewerTheme.Panel
            };
        }
    }

    internal sealed class ModelViewerTabControl : TabControl
    {
        public ModelViewerTabControl()
        {
            Dock = DockStyle.Fill;
            Padding = new Point(8, 4);
            ModelViewerTheme.ApplyTabControl(this);
        }
    }

    internal sealed class ModelViewerHierarchyPanel : Panel
    {
        public TreeViewFix TreeView { get; } = new TreeViewFix();

        public ModelViewerHierarchyPanel()
        {
            Dock = DockStyle.Left;
            Width = 320;
            BackColor = ModelViewerTheme.Panel;
            Padding = new Padding(10, 10, 10, 10);

            var label = ModelViewerPanelChrome.BuildHeader("Structure", 28);
            TreeView.CheckBoxes = true;
            TreeView.Dock = DockStyle.Fill;
            ModelViewerTheme.ApplyTree(TreeView);

            Controls.Add(TreeView);
            Controls.Add(label);
        }
    }

    internal sealed class ModelViewerMeshPanel : Panel
    {
        public ListView ListView { get; } = new ListView();

        public ModelViewerMeshPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = ModelViewerTheme.Panel;
            Padding = new Padding(8);

            var label = ModelViewerPanelChrome.BuildHeader("Meshes and LODs");
            ListView.Dock = DockStyle.Fill;
            ListView.CheckBoxes = true;
            ListView.View = View.Details;
            ListView.Columns.Add("Mesh", 160);
            ListView.Columns.Add("LOD", 70);
            ListView.Columns.Add("Verts", 60);
            ListView.Columns.Add("Tris", 60);
            ListView.Columns.Add("Material", 170);
            ModelViewerTheme.ApplyList(ListView);

            Controls.Add(ListView);
            Controls.Add(label);
        }
    }

    internal sealed class ModelViewerMaterialsPanel : Panel
    {
        public ListView ListView { get; } = new ListView();

        public ModelViewerMaterialsPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = ModelViewerTheme.Panel;
            Padding = new Padding(8);

            var label = ModelViewerPanelChrome.BuildHeader("Materials");
            ListView.Dock = DockStyle.Fill;
            ListView.View = View.Details;
            ListView.Columns.Add("Material", 220);
            ListView.Columns.Add("Shader", 180);
            ListView.Columns.Add("Textures", 70);
            ModelViewerTheme.ApplyList(ListView);

            Controls.Add(ListView);
            Controls.Add(label);
        }
    }

    internal sealed class ModelViewerTexturesPanel : Panel
    {
        private readonly Panel previewHost = new Panel();
        public ListView ListView { get; } = new ListView();
        public Button OpenButton { get; } = new ModelViewerButton();
        public Button PreviewButton { get; } = new ModelViewerButton();
        public Button RefreshButton { get; } = new ModelViewerButton();
        public Button UseExistingYtdButton { get; } = new ModelViewerButton();
        public Button UseSelectedButton { get; } = new ModelViewerButton();
        public Button AddDiffuseButton { get; } = new ModelViewerButton();
        public Button ClearDiffuseButton { get; } = new ModelViewerButton();
        public Button ExportAllButton { get; } = new ModelViewerButton();
        public Label DiffuseStatusLabel { get; } = new Label();
        public PictureBox PreviewBox { get; } = new PictureBox();
        public Label PreviewPlaceholderLabel { get; } = new Label();
        public bool IsPreviewVisible => previewHost.Visible;

        public ModelViewerTexturesPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = ModelViewerTheme.Panel;
            Padding = new Padding(8);

            var label = ModelViewerPanelChrome.BuildHeader("Textures");
            var infoCard = new Panel
            {
                Dock = DockStyle.Top,
                Height = 48,
                Padding = new Padding(10, 8, 10, 8),
                BackColor = ModelViewerTheme.Card
            };
            var infoTitle = new Label
            {
                Dock = DockStyle.Left,
                Width = 96,
                Text = "Diffuse",
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = ModelViewerTheme.Text,
                BackColor = ModelViewerTheme.Card,
                TextAlign = ContentAlignment.MiddleLeft
            };
            DiffuseStatusLabel.Dock = DockStyle.Fill;
            DiffuseStatusLabel.Text = "Use existing YTD, selected texture, or add DDS/YTD";
            DiffuseStatusLabel.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            DiffuseStatusLabel.ForeColor = ModelViewerTheme.SecondaryText;
            DiffuseStatusLabel.BackColor = ModelViewerTheme.Card;
            DiffuseStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            infoCard.Controls.Add(DiffuseStatusLabel);
            infoCard.Controls.Add(infoTitle);

            var actions = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 76,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = true,
                BackColor = ModelViewerTheme.Panel,
                Padding = new Padding(0)
            };

            ConfigureActionButton(OpenButton, "Open texture set", 140);
            ConfigureActionButton(PreviewButton, "Preview", 92);
            ConfigureActionButton(UseExistingYtdButton, "Use existing YTD", 124);
            ConfigureActionButton(UseSelectedButton, "Use selected", 116);
            ConfigureActionButton(AddDiffuseButton, "Add diffuse...", 116);
            ConfigureActionButton(ClearDiffuseButton, "Clear diffuse", 110);
            ConfigureActionButton(ExportAllButton, "Export all...", 108);
            ConfigureActionButton(RefreshButton, "Refresh", 90);

            actions.Controls.Add(OpenButton);
            actions.Controls.Add(PreviewButton);
            actions.Controls.Add(UseExistingYtdButton);
            actions.Controls.Add(UseSelectedButton);
            actions.Controls.Add(AddDiffuseButton);
            actions.Controls.Add(ClearDiffuseButton);
            actions.Controls.Add(ExportAllButton);
            actions.Controls.Add(RefreshButton);

            ListView.Dock = DockStyle.Fill;
            ListView.View = View.Details;
            ListView.Columns.Add("Texture", 180);
            ListView.Columns.Add("Source", 120);
            ListView.Columns.Add("Size", 80);
            ListView.Columns.Add("Status", 80);
            ModelViewerTheme.ApplyList(ListView);

            previewHost.Dock = DockStyle.Bottom;
            previewHost.Height = 208;
            previewHost.Padding = new Padding(0, 8, 0, 0);
            previewHost.BackColor = ModelViewerTheme.Panel;
            previewHost.Visible = false;

            previewHost.Controls.Add(BuildPreviewPanel());

            Controls.Add(ListView);
            Controls.Add(previewHost);
            Controls.Add(actions);
            Controls.Add(infoCard);
            Controls.Add(label);
        }

        public void SetPreviewVisible(bool visible)
        {
            previewHost.Visible = visible;
            PreviewButton.Text = visible ? "Hide preview" : "Preview";
        }

        private Control BuildPreviewPanel()
        {
            var panel = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = ModelViewerTheme.Panel,
                Padding = new Padding(0)
            };

            var previewCard = new Panel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(10),
                BackColor = ModelViewerTheme.Card
            };

            PreviewBox.Dock = DockStyle.Fill;
            PreviewBox.SizeMode = PictureBoxSizeMode.Zoom;
            PreviewBox.BackColor = ModelViewerTheme.Card;
            PreviewBox.Visible = false;

            PreviewPlaceholderLabel.Dock = DockStyle.Fill;
            PreviewPlaceholderLabel.Text = "Select a texture to preview";
            PreviewPlaceholderLabel.TextAlign = ContentAlignment.MiddleCenter;
            PreviewPlaceholderLabel.ForeColor = ModelViewerTheme.SecondaryText;
            PreviewPlaceholderLabel.BackColor = ModelViewerTheme.Card;

            previewCard.Controls.Add(PreviewBox);
            previewCard.Controls.Add(PreviewPlaceholderLabel);
            panel.Controls.Add(previewCard);
            return panel;
        }

        private static void ConfigureActionButton(Button button, string text, int width)
        {
            button.Text = text;
            button.Width = width;
            button.Height = 30;
            button.Margin = new Padding(0, 0, 8, 8);
            ModelViewerTheme.ApplyButton(button, ModelViewerTheme.Accent);
        }
    }

    internal sealed class ModelViewerPropertiesPanel : Panel
    {
        public ReadOnlyPropertyGrid PropertyGrid { get; } = new ReadOnlyPropertyGrid();

        public ModelViewerPropertiesPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = ModelViewerTheme.Panel;
            Padding = new Padding(8);

            var label = ModelViewerPanelChrome.BuildHeader("Properties");
            PropertyGrid.Dock = DockStyle.Fill;
            PropertyGrid.HelpVisible = false;
            PropertyGrid.ToolbarVisible = false;
            PropertyGrid.CommandsVisibleIfAvailable = false;
            ModelViewerTheme.ApplyPropertyGrid(PropertyGrid);

            Controls.Add(PropertyGrid);
            Controls.Add(label);
        }
    }

    internal sealed class ModelViewerDiagnosticsPanel : Panel
    {
        public ListBox ListBox { get; } = new ListBox();

        public ModelViewerDiagnosticsPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = ModelViewerTheme.Panel;
            Padding = new Padding(8);

            var label = ModelViewerPanelChrome.BuildHeader("Diagnostics");
            ListBox.Dock = DockStyle.Fill;
            ListBox.BackColor = ModelViewerTheme.Card;
            ListBox.ForeColor = ModelViewerTheme.Warning;
            ListBox.BorderStyle = BorderStyle.None;

            Controls.Add(ListBox);
            Controls.Add(label);
        }
    }

    internal sealed class ModelViewerLightingPanel : Panel
    {
        public CheckBox ManualSunCheckBox { get; } = new CheckBox();
        public TrackBar AzimuthTrackBar { get; } = new TrackBar();
        public TrackBar ElevationTrackBar { get; } = new TrackBar();
        public TrackBar TimeOfDayTrackBar { get; } = new TrackBar();
        public Label AzimuthValueLabel { get; } = new Label();
        public Label ElevationValueLabel { get; } = new Label();
        public Label TimeOfDayValueLabel { get; } = new Label();
        public Button DawnButton { get; } = new ModelViewerButton();
        public Button NoonButton { get; } = new ModelViewerButton();
        public Button SunsetButton { get; } = new ModelViewerButton();
        public Button StudioButton { get; } = new ModelViewerButton();

        public ModelViewerLightingPanel()
        {
            Dock = DockStyle.Fill;
            BackColor = ModelViewerTheme.Panel;
            Padding = new Padding(8);

            var label = ModelViewerPanelChrome.BuildHeader("Lighting");
            var scroll = new Panel
            {
                Dock = DockStyle.Fill,
                BackColor = ModelViewerTheme.Panel,
                AutoScroll = true
            };
            var stack = new FlowLayoutPanel
            {
                Dock = DockStyle.Top,
                Height = 420,
                FlowDirection = FlowDirection.TopDown,
                WrapContents = false,
                AutoSize = false,
                BackColor = ModelViewerTheme.Panel,
                Padding = new Padding(0)
            };

            ManualSunCheckBox.Text = "Manual sun direction";
            ManualSunCheckBox.Width = 240;
            ManualSunCheckBox.Checked = true;
            ModelViewerTheme.ApplyCheckBox(ManualSunCheckBox);

            ConfigureTrackBar(AzimuthTrackBar, 0, 360, 129);
            ConfigureTrackBar(ElevationTrackBar, -20, 89, 37);
            ConfigureTrackBar(TimeOfDayTrackBar, 0, 1440, 720);

            stack.Controls.Add(ManualSunCheckBox);
            stack.Controls.Add(BuildTrackCard("Sun azimuth", AzimuthTrackBar, AzimuthValueLabel));
            stack.Controls.Add(BuildTrackCard("Sun elevation", ElevationTrackBar, ElevationValueLabel));
            stack.Controls.Add(BuildTrackCard("Time of day", TimeOfDayTrackBar, TimeOfDayValueLabel));
            stack.Controls.Add(BuildPresetRow());

            scroll.Controls.Add(stack);
            Controls.Add(scroll);
            Controls.Add(label);
        }

        private Control BuildTrackCard(string title, TrackBar trackBar, Label valueLabel)
        {
            var card = new Panel
            {
                Width = 408,
                Height = 100,
                Margin = new Padding(0, 0, 0, 10),
                Padding = new Padding(10, 8, 10, 0),
                BackColor = ModelViewerTheme.Card
            };

            var titleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 22,
                Text = title,
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = ModelViewerTheme.Text,
                BackColor = ModelViewerTheme.Card
            };
            valueLabel.Dock = DockStyle.Top;
            valueLabel.Height = 22;
            valueLabel.Font = new Font("Segoe UI", 9F);
            valueLabel.ForeColor = ModelViewerTheme.SecondaryText;
            valueLabel.BackColor = ModelViewerTheme.Card;
            trackBar.Dock = DockStyle.Bottom;

            card.Controls.Add(trackBar);
            card.Controls.Add(valueLabel);
            card.Controls.Add(titleLabel);
            return card;
        }

        private Control BuildPresetRow()
        {
            var card = new Panel
            {
                Width = 408,
                Height = 76,
                Margin = new Padding(0, 0, 0, 10),
                Padding = new Padding(10, 8, 10, 8),
                BackColor = ModelViewerTheme.Card
            };

            var titleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 22,
                Text = "Quick presets",
                Font = new Font("Segoe UI", 9F, FontStyle.Bold),
                ForeColor = ModelViewerTheme.Text,
                BackColor = ModelViewerTheme.Card
            };
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                WrapContents = false,
                BackColor = ModelViewerTheme.Card
            };

            ConfigurePresetButton(DawnButton, "Dawn");
            ConfigurePresetButton(NoonButton, "Noon");
            ConfigurePresetButton(SunsetButton, "Sunset");
            ConfigurePresetButton(StudioButton, "Studio");

            buttons.Controls.Add(DawnButton);
            buttons.Controls.Add(NoonButton);
            buttons.Controls.Add(SunsetButton);
            buttons.Controls.Add(StudioButton);

            card.Controls.Add(buttons);
            card.Controls.Add(titleLabel);
            return card;
        }

        private static void ConfigureTrackBar(TrackBar trackBar, int min, int max, int value)
        {
            trackBar.Minimum = min;
            trackBar.Maximum = max;
            trackBar.Value = value;
            trackBar.TickFrequency = max > 500 ? 60 : 10;
            trackBar.Width = 380;
            ModelViewerTheme.ApplyTrackBar(trackBar);
        }

        private static void ConfigurePresetButton(Button button, string text)
        {
            button.Text = text;
            button.Width = 88;
            button.Height = 28;
            button.Margin = new Padding(0, 0, 8, 0);
            ModelViewerTheme.ApplyButton(button, ModelViewerTheme.Accent);
        }
    }

}
