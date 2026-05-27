using CodeWalker.GameFiles;
using CodeWalker.WinForms;
using CodeWalker.ModelViewer;
using CodeWalker.Utils;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CodeWalker.Forms
{
    public partial class YtdForm : Form
    {
        private const int LvmFirst = 0x1000;
        private const int LvmGetHeader = LvmFirst + 31;
        private string FileName;
        private const float MinTextureZoom = 0.05f;
        private const float MaxTextureZoom = 32.0f;
        private const float TextureZoomStep = 1.15f;
        private YtdFile Ytd { get; set; }
        private TextureDictionary TexDict { get; set; }
        private Texture CurrentTexture = null;
        private float CurrentZoom = 0.0f; //1.0 = 100%, 0.0 = stretch
        private PointF TexturePanOffset = PointF.Empty;
        private bool IsPanningTexture = false;
        private Point TexturePanStartCursor = Point.Empty;
        private PointF TexturePanStartOffset = PointF.Empty;
        private bool Modified = false;
        private ExploreForm ExploreForm = null;
        private ITextureDependencyRefreshHost TextureRefreshHost = null;
        private SplitContainer TextureViewerOuterSplit;
        private SplitContainer TextureViewerInnerSplit;
        private readonly ImageList TextureListRowImageList = new ImageList();
        private readonly Dictionary<Texture, Bitmap> TextureListThumbnailCache = new Dictionary<Texture, Bitmap>();
        private Panel TextureBrowserPanel;
        private Panel TextureActionsPanel;
        private Panel TexturePreviewPanel;
        private Panel TextureInspectorPanel;
        private Panel TextureInspectorContentPanel;
        private Panel TextureInspectorFooterPanel;
        private Button ExportTextureButton;
        private Button SaveYtdInPlaceButton;
        private Button CancelYtdChangesButton;
        private ContextMenuStrip ExportTextureMenu;
        private ContextMenuStrip TextureListItemMenu;
        private Label TextureInspectorHeaderLabel;
        private Label TexturePreviewPlaceholderLabel;
        private Label InspectorNameLabel;
        private Label InspectorSizeLabel;
        private Label InspectorFormatLabel;
        private Label InspectorCompressionLabel;
        private Label InspectorAlphaLabel;
        private Label InspectorMipMapsLabel;
        private const int TextureListCardHeight = 78;
        private const int TextureListThumbnailSize = 40;


        public YtdForm(ExploreForm exploreForm = null, ITextureDependencyRefreshHost textureRefreshHost = null)
        {
            ExploreForm = exploreForm;
            TextureRefreshHost = textureRefreshHost;
            StartPosition = FormStartPosition.Manual;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            InitializeComponent();
            KeyPreview = true;
            if (ExploreForm?.Theme != null) FormTheme.SetTheme(this, ExploreForm.Theme);
            try
            {
                ApplyTextureViewerLayout();
            }
            catch (Exception ex)
            {
                ExploreForm?.UpdateErrorLog("YTD viewer rework layout failed: " + ex.Message);
            }
            ApplyTextureViewerTheme();
            ApplySafeTextureViewerSplitterLayout();
            FormPositioning.PrepareCentered(this, ExploreForm);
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

        private void ApplyTextureViewerLayout()
        {
            SuspendLayout();
            try
            {
                Controls.Remove(MainSplitContainer);
                HideLegacyYtdChrome();

                TextureViewerOuterSplit = new SplitContainer
                {
                    Dock = DockStyle.Fill,
                    Orientation = Orientation.Vertical,
                    SplitterWidth = 1,
                    BackColor = TextureViewerPalette.Separator
                };
                TextureViewerInnerSplit = new SplitContainer
                {
                    Dock = DockStyle.Fill,
                    Orientation = Orientation.Vertical,
                    SplitterWidth = 1,
                    BackColor = TextureViewerPalette.Separator
                };
                BuildTextureBrowserPanel();
                BuildTexturePreviewPanel();
                BuildTextureInspectorPanel();
                TextureViewerOuterSplit.Panel1.Controls.Add(TextureBrowserPanel);
                TextureViewerInnerSplit.Panel1.Controls.Add(TexturePreviewPanel);
                TextureViewerInnerSplit.Panel2.Controls.Add(TextureInspectorPanel);
                TextureViewerOuterSplit.Panel2.Controls.Add(TextureViewerInnerSplit);

                Controls.Add(TextureViewerOuterSplit);
                TextureViewerOuterSplit.BringToFront();
                Shown -= YtdForm_ShownApplyTextureViewerLayout;
                Shown += YtdForm_ShownApplyTextureViewerLayout;
                Resize -= YtdForm_ResizeApplyTextureViewerLayout;
                Resize += YtdForm_ResizeApplyTextureViewerLayout;
            }
            finally
            {
                ResumeLayout(true);
            }
        }

        private void HideLegacyYtdChrome()
        {
            menuStrip1.Visible = false;
            toolStrip1.Visible = false;
            MainToolbar.Visible = false;
            MainMenuStrip = null;
        }

        private void YtdForm_ShownApplyTextureViewerLayout(object sender, EventArgs e)
        {
            ApplySafeTextureViewerSplitterLayout();
        }

        private void YtdForm_ResizeApplyTextureViewerLayout(object sender, EventArgs e)
        {
            ApplySafeTextureViewerSplitterLayout();
        }

        private void ApplySafeTextureViewerSplitterLayout()
        {
            ConfigureSafeTextureViewerSplit(TextureViewerOuterSplit, 180, 260, 250);
            ConfigureSafeTextureViewerSplit(TextureViewerInnerSplit, 220, 220, Math.Max(260, (TextureViewerOuterSplit?.Panel2?.ClientSize.Width ?? 0) - 280));
        }

        private static void ConfigureSafeTextureViewerSplit(SplitContainer splitContainer, int preferredPanel1Min, int preferredPanel2Min, int desiredDistance)
        {
            if (splitContainer == null || splitContainer.IsDisposed) return;
            var size = splitContainer.Orientation == Orientation.Vertical ? splitContainer.ClientSize.Width : splitContainer.ClientSize.Height;
            if (size <= 0) return;
            var splitterWidth = splitContainer.SplitterWidth;
            var maxDistanceWithoutMins = Math.Max(1, size - splitterWidth - 1);
            var safePanel1Min = Math.Min(preferredPanel1Min, Math.Max(0, maxDistanceWithoutMins - 1));
            var safePanel2Min = Math.Min(preferredPanel2Min, Math.Max(0, size - splitterWidth - safePanel1Min));
            var maxDistance = Math.Max(safePanel1Min, size - safePanel2Min - splitterWidth);
            if (maxDistance < safePanel1Min)
            {
                safePanel1Min = 0;
                safePanel2Min = 0;
                maxDistance = Math.Max(1, size - splitterWidth - 1);
            }

            var safeDistance = Math.Min(Math.Max(desiredDistance, safePanel1Min), maxDistance);

            if (splitContainer.Panel1MinSize != 0) splitContainer.Panel1MinSize = 0;
            if (splitContainer.Panel2MinSize != 0) splitContainer.Panel2MinSize = 0;

            if (splitContainer.SplitterDistance != safeDistance)
            {
                splitContainer.SplitterDistance = safeDistance;
            }

            splitContainer.Panel1MinSize = safePanel1Min;
            splitContainer.Panel2MinSize = safePanel2Min;
        }

        private void BuildTextureBrowserPanel()
        {
            TextureBrowserPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0), BackColor = TextureViewerPalette.Sidebar };
            var browserHeader = CreateSectionHeader("Textures");
            TextureActionsPanel = new Panel { Dock = DockStyle.Bottom, Height = 92, Padding = new Padding(12, 8, 12, 12), BackColor = TextureViewerPalette.Sidebar };
            ConfigureTextureActionButton(AddTextureButton, "Добавить", "add.png");
            ConfigureTextureActionButton(ReplaceTextureButton, "Заменить", "replace.png");
            ConfigureTextureActionButton(RemoveTextureButton, "Удалить", "remove.png");
            ExportTextureButton = CreateTextureActionButton("Экспорт", "export.png");
            ExportTextureButton.Click += ExportTextureButton_Click;
            ExportTextureMenu = new ContextMenuStrip();
            ExportTextureMenu.Items.Add("DDS", null, (s, e) => ExportCurrentTextureAsDds());
            ExportTextureMenu.Items.Add("PNG", null, (s, e) => ExportCurrentTextureAsPng());
            TextureListItemMenu = new ContextMenuStrip();
            TextureListItemMenu.Items.Add("Экспортировать", null, (s, e) => ShowTextureListExportMenu());
            TextureListItemMenu.Items.Add("Заменить", null, (s, e) => ReplaceTexture());
            TextureListItemMenu.Items.Add("Удалить", null, (s, e) => RemoveTexture());
            TextureListItemMenu.Items.Add(new ToolStripSeparator());
            TextureListItemMenu.Items.Add("Свойства", null, (s, e) => ShowTexturePropertiesDialog());
            var actionsLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 2,
                BackColor = TextureViewerPalette.Sidebar,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            actionsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            actionsLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            actionsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            actionsLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 50F));
            actionsLayout.Controls.Add(AddTextureButton, 0, 0);
            actionsLayout.Controls.Add(ReplaceTextureButton, 1, 0);
            actionsLayout.Controls.Add(RemoveTextureButton, 0, 1);
            actionsLayout.Controls.Add(ExportTextureButton, 1, 1);
            TextureActionsPanel.Controls.Add(actionsLayout);

            TexturesListView.Dock = DockStyle.Fill;
            TexturesListView.HeaderStyle = ColumnHeaderStyle.None;
            TexturesListView.MultiSelect = false;
            TextureListRowImageList.ColorDepth = ColorDepth.Depth32Bit;
            TextureListRowImageList.ImageSize = new Size(1, TextureListCardHeight);
            if (TextureListRowImageList.Images.Count == 0)
            {
                TextureListRowImageList.Images.Add(new Bitmap(1, TextureListCardHeight));
            }
            TexturesListView.SmallImageList = TextureListRowImageList;
            TexturesListView.MouseUp -= TexturesListView_MouseUpShowContextMenu;
            TexturesListView.MouseUp += TexturesListView_MouseUpShowContextMenu;
            EnsureTextureListColumns();
            FitTextureListColumns();

            TextureBrowserPanel.Controls.Add(TexturesListView);
            TextureBrowserPanel.Controls.Add(TextureActionsPanel);
            TextureBrowserPanel.Controls.Add(browserHeader);
        }

        private void BuildTexturePreviewPanel()
        {
            TexturePreviewPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12), BackColor = TextureViewerPalette.Canvas };

            label5.Visible = false;
            SelTextureNameTextBox.Visible = false;
            label4.Visible = false;
            SelTextureMipLabel.Visible = false;
            SelTextureMipTrackBar.Visible = false;
            SelTextureDimensionsLabel.Visible = false;
            label1.Visible = false;
            SelTextureZoomCombo.Visible = false;

            SelTexturePanel.Dock = DockStyle.Fill;
            SelTexturePanel.BorderStyle = BorderStyle.None;
            SelTexturePanel.AutoScroll = false;
            SelTexturePanel.BackgroundImage = null;
            SelTexturePanel.BackgroundImageLayout = ImageLayout.None;
            SelTexturePanel.BackColor = TextureViewerPalette.Canvas;
            SelTexturePanel.Visible = false;
            SelTexturePanel.TabStop = true;
            SelTexturePictureBox.BackColor = TextureViewerPalette.Canvas;
            SelTexturePanel.Resize -= SelTexturePanel_Resize;
            SelTexturePanel.Resize += SelTexturePanel_Resize;
            SelTexturePanel.MouseWheel -= SelTexturePanel_MouseWheel;
            SelTexturePanel.MouseWheel += SelTexturePanel_MouseWheel;
            SelTexturePanel.MouseDown -= SelTextureInteractiveSurface_MouseDown;
            SelTexturePanel.MouseDown += SelTextureInteractiveSurface_MouseDown;
            SelTexturePanel.MouseMove -= SelTextureInteractiveSurface_MouseMove;
            SelTexturePanel.MouseMove += SelTextureInteractiveSurface_MouseMove;
            SelTexturePanel.MouseUp -= SelTextureInteractiveSurface_MouseUp;
            SelTexturePanel.MouseUp += SelTextureInteractiveSurface_MouseUp;
            SelTexturePanel.MouseEnter -= SelTextureInteractiveSurface_MouseEnter;
            SelTexturePanel.MouseEnter += SelTextureInteractiveSurface_MouseEnter;
            SelTexturePictureBox.MouseWheel -= SelTexturePanel_MouseWheel;
            SelTexturePictureBox.MouseWheel += SelTexturePanel_MouseWheel;
            SelTexturePictureBox.MouseDown -= SelTextureInteractiveSurface_MouseDown;
            SelTexturePictureBox.MouseDown += SelTextureInteractiveSurface_MouseDown;
            SelTexturePictureBox.MouseMove -= SelTextureInteractiveSurface_MouseMove;
            SelTexturePictureBox.MouseMove += SelTextureInteractiveSurface_MouseMove;
            SelTexturePictureBox.MouseUp -= SelTextureInteractiveSurface_MouseUp;
            SelTexturePictureBox.MouseUp += SelTextureInteractiveSurface_MouseUp;
            SelTexturePictureBox.MouseEnter -= SelTextureInteractiveSurface_MouseEnter;
            SelTexturePictureBox.MouseEnter += SelTextureInteractiveSurface_MouseEnter;
            SelTexturePanel.Parent?.Controls.Remove(SelTexturePanel);
            TexturePreviewPlaceholderLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "Выберите текстуру",
                Font = new Font("Segoe UI", 11F, FontStyle.Regular),
                ForeColor = TextureViewerPalette.SecondaryText,
                BackColor = TextureViewerPalette.Canvas,
                TextAlign = ContentAlignment.MiddleCenter
            };
            TexturePreviewPanel.Controls.Add(SelTexturePanel);
            TexturePreviewPanel.Controls.Add(TexturePreviewPlaceholderLabel);
            TexturePreviewPlaceholderLabel.BringToFront();
        }

        private void BuildTextureInspectorPanel()
        {
            TextureInspectorPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0), BackColor = TextureViewerPalette.Sidebar };
            TextureInspectorHeaderLabel = CreateSectionHeader("Параметры");
            TextureInspectorContentPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12), BackColor = TextureViewerPalette.Sidebar };
            TextureInspectorFooterPanel = new Panel { Dock = DockStyle.Bottom, Height = 56, Padding = new Padding(12, 8, 12, 12), BackColor = TextureViewerPalette.Sidebar };

            SaveYtdInPlaceButton = CreateTextureActionButton("Сохранить", "save.png");
            CancelYtdChangesButton = CreateTextureActionButton("Отменить", "reset.png");
            SaveYtdInPlaceButton.Click += SaveYtdInPlaceButton_Click;
            CancelYtdChangesButton.Click += CancelYtdChangesButton_Click;

            var footerLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                BackColor = TextureViewerPalette.Sidebar,
                Margin = Padding.Empty,
                Padding = Padding.Empty
            };
            footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            footerLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50F));
            footerLayout.Controls.Add(CancelYtdChangesButton, 0, 0);
            footerLayout.Controls.Add(SaveYtdInPlaceButton, 1, 0);
            TextureInspectorFooterPanel.Controls.Add(footerLayout);

            var inspectorLayout = new TableLayoutPanel
            {
                Dock = DockStyle.Top,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                ColumnCount = 2,
                RowCount = 6,
                BackColor = TextureViewerPalette.Sidebar,
                Padding = Padding.Empty,
                Margin = Padding.Empty
            };
            inspectorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116F));
            inspectorLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));

            InspectorNameLabel = AddInspectorValueRow(inspectorLayout, 0, "Имя:");
            InspectorSizeLabel = AddInspectorValueRow(inspectorLayout, 1, "Размер:");
            InspectorFormatLabel = AddInspectorValueRow(inspectorLayout, 2, "Формат:");
            InspectorCompressionLabel = AddInspectorValueRow(inspectorLayout, 3, "Сжатие:");
            InspectorAlphaLabel = AddInspectorValueRow(inspectorLayout, 4, "Альфа-канал:");
            InspectorMipMapsLabel = AddInspectorValueRow(inspectorLayout, 5, "MipMaps:");

            TextureInspectorContentPanel.Controls.Add(inspectorLayout);
            TextureInspectorContentPanel.Controls.Add(CreateInspectorHintLabel());

            TextureInspectorPanel.Controls.Add(TextureInspectorFooterPanel);
            TextureInspectorPanel.Controls.Add(TextureInspectorContentPanel);
            TextureInspectorPanel.Controls.Add(TextureInspectorHeaderLabel);
        }

        private Button CreateTextureActionButton(string text, string iconFileName = null)
        {
            var button = new Button
            {
                Text = text,
                Dock = DockStyle.Fill,
                Height = 34,
                FlatStyle = FlatStyle.Flat,
                Margin = new Padding(0),
                Font = new Font("Segoe UI", 9F, FontStyle.Regular),
                TextAlign = ContentAlignment.MiddleCenter,
                UseVisualStyleBackColor = false,
                TabStop = false
            };
            ApplyTextureActionButtonIcon(button, iconFileName);
            return button;
        }

        private void ConfigureTextureActionButton(Button button, string text, string iconFileName = null)
        {
            if (button == null) return;
            button.Text = text;
            button.Dock = DockStyle.Fill;
            button.Height = 34;
            button.FlatStyle = FlatStyle.Flat;
            button.Margin = new Padding(0);
            button.Font = new Font("Segoe UI", 9F, FontStyle.Regular);
            button.TextAlign = ContentAlignment.MiddleCenter;
            button.UseVisualStyleBackColor = false;
            button.TabStop = false;
            ApplyTextureActionButtonIcon(button, iconFileName);
        }

        private void ApplyTextureActionButtonIcon(Button button, string iconFileName)
        {
            if (button == null)
            {
                return;
            }

            button.Image?.Dispose();
            button.Image = null;
            button.Text = button.AccessibleDescription ?? button.Text;
            button.AccessibleDescription = button.Text;
            button.ImageAlign = ContentAlignment.MiddleLeft;
            button.TextImageRelation = TextImageRelation.ImageBeforeText;
            button.Padding = new Padding(10, 0, 10, 0);
            if (string.IsNullOrWhiteSpace(iconFileName))
            {
                return;
            }

            var iconsFolder = ResolveTextureViewerIconsFolder();
            if (string.IsNullOrEmpty(iconsFolder))
            {
                return;
            }

            var fullPath = Path.Combine(iconsFolder, iconFileName);
            if (!File.Exists(fullPath))
            {
                return;
            }

            try
            {
                using (var stream = File.OpenRead(fullPath))
                using (var original = Image.FromStream(stream))
                {
                    button.Image = new Bitmap(original, new Size(16, 16));
                }
            }
            catch
            {
            }
        }

        private static string ResolveTextureViewerIconsFolder()
        {
            var candidates = new[]
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icons"),
                Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "..", "..", "..", "..", "icons")),
                Path.Combine(Environment.CurrentDirectory, "icons"),
                PathUtil.GetFilePath("icons")
            };

            foreach (var candidate in candidates)
            {
                try
                {
                    if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "add.png")))
                    {
                        return candidate;
                    }
                }
                catch
                {
                }
            }

            return null;
        }

        private Label CreateSectionHeader(string text)
        {
            return new Label
            {
                Dock = DockStyle.Top,
                Height = 40,
                Text = text,
                Font = new Font("Segoe UI", 10F, FontStyle.Bold),
                ForeColor = TextureViewerPalette.Text,
                BackColor = TextureViewerPalette.Sidebar,
                Padding = new Padding(12, 0, 0, 0),
                TextAlign = ContentAlignment.MiddleLeft
            };
        }

        private Label CreateInspectorHeader(string text)
        {
            return new Label
            {
                Dock = DockStyle.Top,
                Height = 34,
                Text = text,
                Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = TextureViewerPalette.Text,
                BackColor = TextureViewerPalette.Card,
                TextAlign = ContentAlignment.MiddleLeft
            };
        }

        private Label AddInspectorValueRow(TableLayoutPanel layout, int rowIndex, string caption)
        {
            var captionLabel = CreateInspectorCaptionLabel(caption);
            var valueLabel = CreateInspectorValueLabel();
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
            layout.Controls.Add(captionLabel, 0, rowIndex);
            layout.Controls.Add(valueLabel, 1, rowIndex);
            return valueLabel;
        }

        private Label CreateInspectorCaptionLabel(string text)
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                Text = text,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
                ForeColor = TextureViewerPalette.Text,
                BackColor = TextureViewerPalette.Sidebar,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = Padding.Empty,
                Padding = new Padding(0, 0, 8, 0)
            };
        }

        private Label CreateInspectorValueLabel()
        {
            return new Label
            {
                Dock = DockStyle.Fill,
                AutoEllipsis = true,
                Font = new Font("Segoe UI", 9.5F, FontStyle.Regular),
                ForeColor = TextureViewerPalette.Text,
                BackColor = TextureViewerPalette.Card,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = Padding.Empty,
                Padding = new Padding(10, 0, 10, 0)
            };
        }

        private Control CreateInspectorHintLabel()
        {
            return new Label
            {
                Dock = DockStyle.Bottom,
                Height = 28,
                Text = "Изменения сохраняются кнопкой «Сохранить».",
                Font = new Font("Segoe UI", 8.5F, FontStyle.Regular),
                ForeColor = TextureViewerPalette.SecondaryText,
                BackColor = TextureViewerPalette.Sidebar,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(0, 8, 0, 0)
            };
        }

        private Control CreateInspectorChip(string title, out Label valueLabel)
        {
            var panel = new Panel { Dock = DockStyle.Left, Width = 96, BackColor = TextureViewerPalette.Card, Padding = new Padding(6, 2, 6, 0) };
            var titleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 18,
                Text = title,
                Font = new Font("Segoe UI", 8.25F, FontStyle.Bold),
                ForeColor = TextureViewerPalette.SecondaryText,
                BackColor = TextureViewerPalette.Card
            };
            valueLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "-",
                Font = new Font("Segoe UI", 9F),
                ForeColor = TextureViewerPalette.Text,
                BackColor = TextureViewerPalette.Card,
                AutoEllipsis = true
            };
            panel.Controls.Add(valueLabel);
            panel.Controls.Add(titleLabel);
            return panel;
        }

        private Control CreateInspectorRow(string title, out Label valueLabel)
        {
            var panel = new Panel { Dock = DockStyle.Top, Height = 50, BackColor = TextureViewerPalette.Card, Padding = new Padding(0, 6, 0, 0) };
            var titleLabel = new Label
            {
                Dock = DockStyle.Top,
                Height = 18,
                Text = title,
                Font = new Font("Segoe UI", 8.25F, FontStyle.Bold),
                ForeColor = TextureViewerPalette.SecondaryText,
                BackColor = TextureViewerPalette.Card
            };
            valueLabel = new Label
            {
                Dock = DockStyle.Fill,
                Text = "-",
                Font = new Font("Segoe UI", 9F),
                ForeColor = TextureViewerPalette.Text,
                BackColor = TextureViewerPalette.Card,
                AutoEllipsis = true
            };
            panel.Controls.Add(valueLabel);
            panel.Controls.Add(titleLabel);
            return panel;
        }

        private void ApplyTextureViewerTheme()
        {
            BackColor = TextureViewerPalette.Canvas;
            ForeColor = TextureViewerPalette.Text;

            MainSplitContainer.BackColor = TextureViewerPalette.Separator;
            MainSplitContainer.Panel1.BackColor = TextureViewerPalette.Sidebar;
            MainSplitContainer.Panel2.BackColor = TextureViewerPalette.Canvas;
            if (TextureViewerOuterSplit != null)
            {
                TextureViewerOuterSplit.BackColor = TextureViewerPalette.Separator;
                TextureViewerOuterSplit.Panel1.BackColor = TextureViewerPalette.Sidebar;
                TextureViewerOuterSplit.Panel2.BackColor = TextureViewerPalette.Canvas;
            }
            if (TextureViewerInnerSplit != null)
            {
                TextureViewerInnerSplit.BackColor = TextureViewerPalette.Separator;
                TextureViewerInnerSplit.Panel1.BackColor = TextureViewerPalette.Canvas;
                TextureViewerInnerSplit.Panel2.BackColor = TextureViewerPalette.Sidebar;
            }

            ApplyDarkToolStrip(menuStrip1);
            ApplyDarkToolStrip(toolStrip1);
            ApplyDarkToolStrip(MainToolbar);

            TexturesListView.BackColor = TextureViewerPalette.Canvas;
            TexturesListView.ForeColor = TextureViewerPalette.Text;
            TexturesListView.BorderStyle = BorderStyle.None;
            TexturesListView.GridLines = false;
            TexturesListView.FullRowSelect = true;
            TexturesListView.HideSelection = false;
            TexturesListView.Font = new Font("Segoe UI", 9F);
            TexturesListView.OwnerDraw = true;
            TexturesListView.View = View.Details;
            ApplyDarkNativeScrollBars(TexturesListView);
            EnsureTextureListColumns();
            FitTextureListColumns();
            TexturesListView.DrawColumnHeader -= TexturesListView_DrawColumnHeaderModern;
            TexturesListView.DrawItem -= TexturesListView_DrawItemModern;
            TexturesListView.DrawSubItem -= TexturesListView_DrawSubItemModern;
            TexturesListView.SizeChanged -= TexturesListView_SizeChangedModern;
            TexturesListView.ColumnWidthChanged -= TexturesListView_ColumnWidthChangedModern;
            TexturesListView.DrawColumnHeader += TexturesListView_DrawColumnHeaderModern;
            TexturesListView.DrawItem += TexturesListView_DrawItemModern;
            TexturesListView.DrawSubItem += TexturesListView_DrawSubItemModern;
            TexturesListView.SizeChanged += TexturesListView_SizeChangedModern;
            TexturesListView.ColumnWidthChanged += TexturesListView_ColumnWidthChangedModern;

            TextureTabControl.Visible = false;
            TextureTabPage.BackColor = TextureViewerPalette.Canvas;
            TextureTabPage.ForeColor = TextureViewerPalette.Text;
            DetailsTabPage.BackColor = TextureViewerPalette.Canvas;
            DetailsTabPage.ForeColor = TextureViewerPalette.Text;

            SelTexturePanel.BackColor = TextureViewerPalette.PreviewCanvas;
            SelTexturePanel.BackgroundImage = null;
            ApplyDarkNativeScrollBars(SelTexturePanel);
            SelTexturePictureBox.BackColor = Color.Transparent;
            SelTextureNameTextBox.BackColor = TextureViewerPalette.Input;
            SelTextureNameTextBox.ForeColor = TextureViewerPalette.Text;
            SelTextureNameTextBox.BorderStyle = BorderStyle.FixedSingle;
            SelTextureZoomCombo.BackColor = TextureViewerPalette.Input;
            SelTextureZoomCombo.ForeColor = TextureViewerPalette.Text;
            SelTextureMipTrackBar.BackColor = TextureViewerPalette.Canvas;

            DetailsPropertyGrid.Visible = false;

            ApplyDarkButton(AddTextureButton, true);
            ApplyDarkButton(RemoveTextureButton, false);
            ApplyDarkButton(ReplaceTextureButton, true);
            if (ExportTextureButton != null) ApplyDarkButton(ExportTextureButton, false);
            if (SaveYtdInPlaceButton != null) ApplyDarkButton(SaveYtdInPlaceButton, true);
            if (CancelYtdChangesButton != null) ApplyDarkButton(CancelYtdChangesButton, false);
            if (ExportTextureMenu != null) ExportTextureMenu.Renderer = new TextureViewerToolStripRenderer();
            if (TextureListItemMenu != null) TextureListItemMenu.Renderer = new TextureViewerToolStripRenderer();
            ApplyDarkLabels(this);
        }

        private void ApplyDarkToolStrip(ToolStrip toolStrip)
        {
            toolStrip.BackColor = TextureViewerPalette.Blur;
            toolStrip.ForeColor = TextureViewerPalette.Text;
            toolStrip.Renderer = new TextureViewerToolStripRenderer();
            foreach (ToolStripItem item in toolStrip.Items)
            {
                ApplyDarkToolStripItem(item);
            }
        }

        private void ApplyDarkToolStripItem(ToolStripItem item)
        {
            item.BackColor = TextureViewerPalette.Blur;
            item.ForeColor = TextureViewerPalette.Text;
            if (item is ToolStripMenuItem menuItem)
            {
                menuItem.DropDown.BackColor = TextureViewerPalette.Card;
                menuItem.DropDown.ForeColor = TextureViewerPalette.Text;
                menuItem.DropDown.Renderer = new TextureViewerToolStripRenderer();
                foreach (ToolStripItem child in menuItem.DropDownItems)
                {
                    ApplyDarkToolStripItem(child);
                }
            }
            else if (item is ToolStripSplitButton splitButton)
            {
                splitButton.DropDown.BackColor = TextureViewerPalette.Card;
                splitButton.DropDown.ForeColor = TextureViewerPalette.Text;
                splitButton.DropDown.Renderer = new TextureViewerToolStripRenderer();
                foreach (ToolStripItem child in splitButton.DropDownItems)
                {
                    ApplyDarkToolStripItem(child);
                }
            }
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int SetWindowTheme(IntPtr hwnd, string pszSubAppName, string pszSubIdList);

        private static void ApplyDarkNativeScrollBars(Control control)
        {
            if (control == null || control.IsDisposed) return;

            try
            {
                if (control.IsHandleCreated)
                {
                    SetWindowTheme(control.Handle, "DarkMode_Explorer", null);
                }
                else
                {
                    control.HandleCreated -= Control_HandleCreatedApplyDarkScrollBars;
                    control.HandleCreated += Control_HandleCreatedApplyDarkScrollBars;
                }
            }
            catch
            {
                // Native scrollbar theming is best-effort and OS-version dependent.
            }
        }

        private static void Control_HandleCreatedApplyDarkScrollBars(object sender, EventArgs e)
        {
            ApplyDarkNativeScrollBars(sender as Control);
        }

        private void TexturesListView_SizeChangedModern(object sender, EventArgs e)
        {
            FitTextureListColumns();
        }

        private void TexturesListView_ColumnWidthChangedModern(object sender, ColumnWidthChangedEventArgs e)
        {
            FitTextureListColumns();
        }

        private void EnsureTextureListColumns()
        {
            while (TexturesListView.Columns.Count < 1)
            {
                TexturesListView.Columns.Add(string.Empty);
            }
            while (TexturesListView.Columns.Count > 1)
            {
                TexturesListView.Columns.RemoveAt(TexturesListView.Columns.Count - 1);
            }

            TexturesListView.Columns[0].Text = string.Empty;
        }

        private void FitTextureListColumns()
        {
            if ((TexturesListView == null) || TexturesListView.IsDisposed || (TexturesListView.Columns.Count < 1)) return;

            var available = Math.Max(120, GetTexturesListHeaderClientWidth() - 4);
            SetColumnWidthIfNeeded(TexturesListView.Columns[0], available);
        }

        private int GetTexturesListHeaderClientWidth()
        {
            if ((TexturesListView == null) || TexturesListView.IsDisposed)
            {
                return 0;
            }

            if (TexturesListView.IsHandleCreated)
            {
                var headerHandle = SendMessage(TexturesListView.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
                if ((headerHandle != IntPtr.Zero) && GetClientRect(headerHandle, out var rect))
                {
                    return Math.Max(0, rect.Right - rect.Left);
                }
            }

            return Math.Max(0, TexturesListView.ClientSize.Width);
        }

        private static void SetColumnWidthIfNeeded(ColumnHeader column, int width)
        {
            if ((column != null) && (column.Width != width))
            {
                column.Width = width;
            }
        }

        private void TexturesListView_DrawColumnHeaderModern(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            using (var background = new SolidBrush(TextureViewerPalette.Blur))
            using (var separator = new Pen(TextureViewerPalette.Separator))
            {
                e.Graphics.FillRectangle(background, e.Bounds);
                e.Graphics.DrawLine(separator, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                var headerText = e.Header.Text;
                var textBounds = new Rectangle(e.Bounds.Left + 10, e.Bounds.Top, e.Bounds.Width - 16, e.Bounds.Height);
                TextRenderer.DrawText(e.Graphics, headerText, new Font(TexturesListView.Font, FontStyle.Bold), textBounds, TextureViewerPalette.SecondaryText, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        private void TexturesListView_DrawItemModern(object sender, DrawListViewItemEventArgs e)
        {
            e.DrawDefault = false;
        }

        private void TexturesListView_DrawSubItemModern(object sender, DrawListViewSubItemEventArgs e)
        {
            if (TexturesListView.View != View.Details)
            {
                e.DrawDefault = true;
                return;
            }

            var texture = e.Item.Tag as Texture;
            var selected = e.Item.Selected;
            var backgroundColor = selected ? TextureViewerPalette.AccentSoft : TextureViewerPalette.Canvas;
            var primaryTextColor = TextureViewerPalette.Text;
            var secondaryTextColor = selected ? TextureViewerPalette.Text : TextureViewerPalette.SecondaryText;
            using (var background = new SolidBrush(backgroundColor))
            {
                e.Graphics.FillRectangle(background, e.Bounds);
            }

            if (texture != null)
            {
                var cardBounds = new Rectangle(e.Bounds.Left, e.Bounds.Top, TexturesListView.Columns[0].Width, TextureListCardHeight);
                var thumbnailBounds = new Rectangle(cardBounds.Left + 10, cardBounds.Top + 10, TextureListThumbnailSize, TextureListThumbnailSize);
                using (var thumbnailBackBrush = new SolidBrush(TextureViewerPalette.Input))
                {
                    e.Graphics.FillRectangle(thumbnailBackBrush, thumbnailBounds);
                }

                var thumbnail = GetTextureListThumbnail(texture);
                if (thumbnail != null)
                {
                    var drawRect = GetCenteredThumbnailBounds(thumbnailBounds, thumbnail.Size);
                    e.Graphics.DrawImage(thumbnail, drawRect);
                }

                var textLeft = thumbnailBounds.Right + 12;
                var textWidth = Math.Max(80, cardBounds.Right - textLeft - 10);
                var lineHeight = 16;
                var top = cardBounds.Top + 8;
                DrawTextureListLine(e.Graphics, "Name: " + (texture.Name ?? "-"), new Rectangle(textLeft, top, textWidth, lineHeight), primaryTextColor);
                DrawTextureListLine(e.Graphics, "Size: " + texture.Width + "x" + texture.Height + "px", new Rectangle(textLeft, top + lineHeight, textWidth, lineHeight), secondaryTextColor);
                DrawTextureListLine(e.Graphics, "Has alpha: " + GetTextureAlphaFlag(texture), new Rectangle(textLeft, top + (lineHeight * 2), textWidth, lineHeight), secondaryTextColor);
                DrawTextureListLine(e.Graphics, "Compression: " + GetTextureCompressionLabel(texture), new Rectangle(textLeft, top + (lineHeight * 3), textWidth, lineHeight), secondaryTextColor);
            }

            using (var separator = new Pen(TextureViewerPalette.Card))
            {
                e.Graphics.DrawLine(separator, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
            }
        }

        private void TextureTabControl_DrawItemModern(object sender, DrawItemEventArgs e)
        {
            var tabControl = (TabControl)sender;
            var selected = e.Index == tabControl.SelectedIndex;
            var bounds = tabControl.GetTabRect(e.Index);
            var background = selected ? TextureViewerPalette.Card : TextureViewerPalette.Blur;
            var textColor = selected ? TextureViewerPalette.Text : TextureViewerPalette.SecondaryText;

            using (var brush = new SolidBrush(background))
            using (var fillerBrush = new SolidBrush(TextureViewerPalette.Canvas))
            {
                if (e.Index == 0)
                {
                    e.Graphics.FillRectangle(fillerBrush, new Rectangle(0, 0, tabControl.Width, bounds.Bottom + 2));
                }
                e.Graphics.FillRectangle(brush, bounds);
                e.Graphics.FillRectangle(fillerBrush, new Rectangle(0, bounds.Bottom, tabControl.Width, Math.Max(0, tabControl.Height - bounds.Bottom)));
            }

            TextRenderer.DrawText(e.Graphics, tabControl.TabPages[e.Index].Text, tabControl.Font, bounds, textColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }

        private void ApplyDarkButton(Button button, bool primary)
        {
            if (button == null) return;
            button.UseVisualStyleBackColor = false;
            button.TabStop = false;
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = primary ? TextureViewerPalette.ButtonPrimary : TextureViewerPalette.ButtonSecondary;
            button.ForeColor = TextureViewerPalette.Text;
            button.FlatAppearance.BorderSize = 0;
            button.FlatAppearance.BorderColor = button.BackColor;
            button.FlatAppearance.MouseOverBackColor = primary ? TextureViewerPalette.ButtonPrimaryHover : TextureViewerPalette.ButtonSecondaryHover;
            button.FlatAppearance.MouseDownBackColor = primary ? TextureViewerPalette.ButtonPrimaryPressed : TextureViewerPalette.ButtonSecondaryHover;
            button.FlatAppearance.CheckedBackColor = button.BackColor;
        }

        private void ApplyDarkLabels(Control root)
        {
            foreach (Control child in root.Controls)
            {
                if (child is Label label)
                {
                    label.ForeColor = TextureViewerPalette.SecondaryText;
                    label.BackColor = Color.Transparent;
                }
                ApplyDarkLabels(child);
            }
        }


        public void LoadYtd(YtdFile ytd)
        {
            Ytd = ytd;

            FileName = ytd?.Name;
            if (string.IsNullOrEmpty(FileName))
            {
                FileName = ytd?.RpfFileEntry?.Name;
            }

            LoadTexDict(ytd.TextureDict, FileName);
        }
        public void LoadTexDict(TextureDictionary texdict, string filename)
        {
            TexDict = texdict;
            FileName = filename;

            ClearTextureListThumbnailCache();
            TexturesListView.Items.Clear();
            SelTexturePictureBox.Image = null;
            SelTextureNameTextBox.Text = string.Empty;
            SelTextureDimensionsLabel.Text = "-";
            SelTextureMipLabel.Text = "0";
            SelTextureMipTrackBar.Value = 0;
            SelTextureMipTrackBar.Maximum = 0;

            if (TexDict == null)
            {
                return;
            }


            if ((TexDict.Textures == null) || (TexDict.Textures.data_items == null)) return;
            var texs = TexDict.Textures.data_items;
            List<Texture> texlist = new List<Texture>(texs);
            texlist.Sort((a, b) => { return a.Name?.CompareTo(b.Name) ?? 0; });

            foreach (var tex in texlist)
            {
                AddTextureListItem(tex);
            }
            RebuildTextureList();

            if (TexturesListView.Items.Count > 0)
            {
                TexturesListView.Items[0].Selected = true;
                TexturesListView.Items[0].Focused = true;
                ShowTextureMip(TexturesListView.Items[0].Tag as Texture, 0, false);
            }
            else
            {
                ShowTextureMip(null, 0, false);
            }
            UpdateStatus(GetTexCountStr());


            UpdateFormTitle();
            UpdateSaveYTDAs();
        }

        private string GetTexCountStr()
        {
            var texs = TexDict?.Textures?.data_items;
            if (texs == null) return "";
            return texs.Length.ToString() + " texture" + ((texs.Length != 1) ? "s" : "");
        }


        private void SelectTexture(Texture tex)
        {
            TexturesListView.SelectedItems.Clear();
            if (tex == null) return;
            foreach (ListViewItem lvi in TexturesListView.Items)
            {
                if (lvi.Tag == tex)
                {
                    lvi.Selected = true;
                    break;
                }
            }
        }

        private void ShowTextureMip(Texture tex, int mip, bool mipchange)
        {
            CurrentTexture = tex;
            UpdateSaveTextureAs();
            if (TexturePreviewPlaceholderLabel != null)
            {
                TexturePreviewPlaceholderLabel.Visible = tex == null;
                if (tex == null)
                {
                    TexturePreviewPlaceholderLabel.BringToFront();
                }
                else
                {
                    SelTexturePanel.BringToFront();
                }
            }

            if (tex == null)
            {
                TexturePanOffset = PointF.Empty;
                IsPanningTexture = false;
                SelTexturePanel.Visible = false;
                SelTexturePictureBox.Image = null;
                SelTextureNameTextBox.Text = string.Empty;
                SelTextureDimensionsLabel.Text = "-";
                SelTextureMipLabel.Text = "0";
                SelTextureMipTrackBar.Value = 0;
                SelTextureMipTrackBar.Maximum = 0;
                RemoveTextureButton.Enabled = false;
                ReplaceTextureButton.Enabled = false;
                if (ExportTextureButton != null) ExportTextureButton.Enabled = false;
                UpdateTextureInspector(null);
                UpdateStatus(GetTexCountStr());
                return;
            }

            RemoveTextureButton.Enabled = true;
            ReplaceTextureButton.Enabled = true;
            SelTexturePanel.Visible = true;
            if (ExportTextureButton != null) ExportTextureButton.Enabled = true;
            if (!mipchange)
            {
                TexturePanOffset = PointF.Empty;
                if (CurrentZoom > 0.0f)
                {
                    CurrentZoom = 0.0f;
                }
            }


            if (mipchange)
            {
                if (mip >= tex.Levels) mip = tex.Levels - 1;
            }
            else
            {
                SelTextureMipTrackBar.Maximum = tex.Levels - 1;
            }

            SelTextureNameTextBox.Text = tex.Name;
            UpdateTextureInspector(tex);


            try
            {
                int cmip = Math.Min(Math.Max(mip, 0), tex.Levels - 1);
                byte[] pixels = DDSIO.GetPixels(tex, cmip);
                int w = tex.Width >> cmip;
                int h = tex.Height >> cmip;
                Bitmap bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);

                if (pixels != null)
                {
                    var BoundsRect = new System.Drawing.Rectangle(0, 0, w, h);
                    BitmapData bmpData = bmp.LockBits(BoundsRect, ImageLockMode.WriteOnly, bmp.PixelFormat);
                    IntPtr ptr = bmpData.Scan0;
                    int bytes = bmpData.Stride * bmp.Height;
                    Marshal.Copy(pixels, 0, ptr, bytes);
                    bmp.UnlockBits(bmpData);
                }

                var dimstr = w.ToString() + " x " + h.ToString();

                SelTexturePictureBox.Image = bmp;
                SelTextureDimensionsLabel.Text = dimstr;

                var str1 = GetTexCountStr();
                var str2 = tex.Name + ", mip " + cmip.ToString() + ", " + dimstr;
                if (!string.IsNullOrEmpty(str1))
                {
                    UpdateStatus(str1 + ". " + str2);
                }
                else
                {
                    UpdateStatus(str2);
                }
            }
            catch (Exception ex)
            {
                UpdateStatus("Error reading texture mip: " + ex.ToString());
                SelTexturePictureBox.Image = null;
            }

            UpdateZoom();
        }

        private void SelTexturePanel_Resize(object sender, EventArgs e)
        {
            if (SelTexturePictureBox?.Image != null)
            {
                UpdateZoom();
            }
        }

        private void SelTextureInteractiveSurface_MouseEnter(object sender, EventArgs e)
        {
            SelTexturePanel.Focus();
        }

        private void SelTexturePanel_MouseWheel(object sender, MouseEventArgs e)
        {
            if ((ModifierKeys & Keys.Control) != Keys.Control)
            {
                return;
            }

            var source = sender as Control ?? SelTexturePanel;
            var panelPoint = GetTexturePanelPoint(source, e.Location);
            var factor = e.Delta > 0 ? TextureZoomStep : (1.0f / TextureZoomStep);
            ZoomTextureAt(panelPoint, factor);
        }

        private void SelTextureInteractiveSurface_MouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || (ModifierKeys & Keys.Control) != Keys.Control)
            {
                return;
            }

            var source = sender as Control ?? SelTexturePanel;
            BeginTexturePan(GetTexturePanelPoint(source, e.Location));
        }

        private void SelTextureInteractiveSurface_MouseMove(object sender, MouseEventArgs e)
        {
            if (!IsPanningTexture)
            {
                return;
            }

            var source = sender as Control ?? SelTexturePanel;
            UpdateTexturePan(GetTexturePanelPoint(source, e.Location));
        }

        private void SelTextureInteractiveSurface_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                EndTexturePan();
            }
        }


        private void AddTextures(string[] filenames = null)
        {
            if (TexDict.Textures?.data_items == null) return;

            var texs = (filenames != null) ? OpenDDSFiles(filenames) : OpenDDSFiles();
            if (texs == null) return;

            var textures = new List<Texture>();
            if (TexDict.Textures.data_items != null)
            {
                textures.AddRange(TexDict.Textures.data_items);
            }
            var errors = new List<string>();
            var anyok = false;
            foreach (var tex in texs)
            {
                var txn = tex?.Name;
                if (string.IsNullOrEmpty(txn)) continue;
                var found = textures.Any(t => txn.Equals(t.Name, StringComparison.InvariantCultureIgnoreCase));
                if (found)
                {
                    errors.Add(tex.Name);
                }
                else
                {
                    textures.Add(tex);
                    anyok = true;
                }
            }
            if (errors.Count > 0)
            {
                var errstr = string.Join("\n", errors);
                MessageBox.Show($"The following texture(s) already exist in this YTD:\n{errstr}\nAll textures must have unique names in a YTD.");
            }
            if (anyok == false) return;

            Modified = true;

            TexDict.BuildFromTextureList(textures);
            LoadTexDict(TexDict, FileName);

            SelectTexture(textures.Last());

            UpdateModelFormTextures();
        }

        private void RemoveTexture()
        {
            if (TexDict?.Textures?.data_items == null) return;
            if (CurrentTexture == null) return;

            var textures = new List<Texture>();
            foreach (var tex in TexDict.Textures.data_items)
            {
                if (tex != CurrentTexture)
                {
                    textures.Add(tex);
                }
            }

            TexDict.BuildFromTextureList(textures);

            Modified = true;

            LoadTexDict(TexDict, FileName);

            SelectTexture(null);

            UpdateModelFormTextures();
        }

        private void ReplaceTexture()
        {
            if (TexDict?.Textures?.data_items == null) return;
            if (CurrentTexture == null) return;

            var tex = OpenDDSFiles(true)?.FirstOrDefault();
            if (tex == null) return;

            tex.Name = CurrentTexture.Name;
            tex.NameHash = CurrentTexture.NameHash;
            tex.Usage = CurrentTexture.Usage;
            tex.UsageFlags = CurrentTexture.UsageFlags;
            tex.Unknown_32h = CurrentTexture.Unknown_32h;

            var textures = new List<Texture>();
            foreach (var t in TexDict.Textures.data_items)
            {
                if (t != CurrentTexture)
                {
                    textures.Add(t);
                }
            }
            textures.Add(tex);

            TexDict.BuildFromTextureList(textures);

            Modified = true;

            LoadTexDict(TexDict, FileName);

            SelectTexture(tex);

            UpdateModelFormTextures();
        }

        private void RenameTexture(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (TexDict?.Textures?.data_items == null) return;
            if (CurrentTexture == null) return;
            if (CurrentTexture.Name == name) return;

            var tex = CurrentTexture;

            tex.Name = name;
            tex.NameHash = JenkHash.GenHash(name.ToLowerInvariant());

            var textures = new List<Texture>();
            textures.AddRange(TexDict.Textures.data_items);

            TexDict.BuildFromTextureList(textures);

            Modified = true;

            foreach (ListViewItem lvi in TexturesListView.Items)
            {
                if (lvi.Tag == tex)
                {
                    lvi.Text = tex.Name;
                    lvi.ToolTipText = tex.Name;
                    break;
                }
            }

            UpdateFormTitle();
            UpdateSaveYTDAs();
            UpdateModelFormTextures();
        }


        private List<Texture> OpenDDSFiles(bool single = false)
        {
            OpenDDSFileDialog.Multiselect = !single;

            if (OpenDDSFileDialog.ShowDialog() != DialogResult.OK) return null;

            return OpenDDSFiles(OpenDDSFileDialog.FileNames);
        }
        private List<Texture> OpenDDSFiles(string[] filenames)
        {
            var textures = new List<Texture>();

            foreach (var fn in filenames)
            {
                if (string.IsNullOrEmpty(fn)) continue;
                if (!File.Exists(fn)) continue; //couldn't find file?
                try
                {
                    Texture tex;
                    if (fn.EndsWith(".dds", StringComparison.InvariantCultureIgnoreCase))
                    {
                        var dds = File.ReadAllBytes(fn);
                        tex = DDSIO.GetTexture(dds);
                    }
                    else if (IsSupportedImageTextureFile(fn))
                    {
                        tex = CreateA8R8G8B8TextureFromImage(fn);
                    }
                    else
                    {
                        continue;
                    }

                    tex.Name = Path.GetFileNameWithoutExtension(fn);
                    tex.NameHash = JenkHash.GenHash(tex.Name?.ToLowerInvariant());
                    JenkIndex.Ensure(tex.Name?.ToLowerInvariant());

                    textures.Add(tex);
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Unable to load " + fn + ".\n" + ex.Message);
                }
            }

            return textures;
        }

        private static bool IsSupportedImageTextureFile(string filename)
        {
            return filename.EndsWith(".png", StringComparison.InvariantCultureIgnoreCase) ||
                   filename.EndsWith(".jpg", StringComparison.InvariantCultureIgnoreCase) ||
                   filename.EndsWith(".jpeg", StringComparison.InvariantCultureIgnoreCase);
        }

        private static Texture CreateA8R8G8B8TextureFromImage(string filename)
        {
            const int targetMipLevels = 9;
            using (var source = new Bitmap(filename))
            using (var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.DrawImage(source, 0, 0, source.Width, source.Height);

                var mipLevels = Math.Min(targetMipLevels, CalculateAvailableMipLevels(bitmap.Width, bitmap.Height));
                var fullData = BuildA8R8G8B8MipChain(bitmap, mipLevels);
                var rowBytes = bitmap.Width * 4;

                return new Texture
                {
                    Width = (ushort)bitmap.Width,
                    Height = (ushort)bitmap.Height,
                    Depth = 1,
                    Levels = (byte)mipLevels,
                    Format = TextureFormat.D3DFMT_A8R8G8B8,
                    Stride = (ushort)rowBytes,
                    Data = new TextureData { FullData = fullData }
                };
            }
        }

        private static int CalculateAvailableMipLevels(int width, int height)
        {
            var levels = 1;
            while ((width > 1 || height > 1) && levels < 32)
            {
                width = Math.Max(width >> 1, 1);
                height = Math.Max(height >> 1, 1);
                levels++;
            }
            return levels;
        }

        private static byte[] BuildA8R8G8B8MipChain(Bitmap source, int mipLevels)
        {
            var result = new List<byte>();
            for (int mip = 0; mip < mipLevels; mip++)
            {
                var width = Math.Max(source.Width >> mip, 1);
                var height = Math.Max(source.Height >> mip, 1);
                using (var mipBitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
                using (var graphics = Graphics.FromImage(mipBitmap))
                {
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                    graphics.DrawImage(source, 0, 0, width, height);
                    result.AddRange(ReadBitmapBgraBytes(mipBitmap));
                }
            }
            return result.ToArray();
        }

        private static byte[] ReadBitmapBgraBytes(Bitmap bitmap)
        {
            var bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var rowBytes = bitmap.Width * 4;
                var pixels = new byte[rowBytes * bitmap.Height];
                for (int y = 0; y < bitmap.Height; y++)
                {
                    var sourcePtr = IntPtr.Add(data.Scan0, y * data.Stride);
                    Marshal.Copy(sourcePtr, pixels, y * rowBytes, rowBytes);
                }
                return pixels;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }


        private void UpdateModelFormTextures()
        {
            TextureRefreshHost?.RefreshTextureDependencies();
        }

        private void UpdateFormTitle()
        {
            Text = FileName + (Modified ? "*" : "") + " - Texture Dictionary - RPFExplorer by nightz";
            GTAFolder.UpdateEnhancedFormTitle(this);
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
        }

        private void UpdateStatus(string text)
        {
            StatusLabel.Text = text;
        }

        private void ClearTextureListThumbnailCache()
        {
            foreach (var thumbnail in TextureListThumbnailCache.Values)
            {
                thumbnail?.Dispose();
            }
            TextureListThumbnailCache.Clear();
        }

        private Bitmap GetTextureListThumbnail(Texture texture)
        {
            if (texture == null) return null;
            if (TextureListThumbnailCache.TryGetValue(texture, out var cached))
            {
                return cached;
            }

            try
            {
                using (var bitmap = CreateTextureBitmap(texture, 0))
                {
                    var scaled = ScaleTextureThumbnail(bitmap, TextureListThumbnailSize, TextureListThumbnailSize);
                    TextureListThumbnailCache[texture] = scaled;
                    return scaled;
                }
            }
            catch
            {
                return null;
            }
        }

        private static Bitmap ScaleTextureThumbnail(Bitmap source, int maxWidth, int maxHeight)
        {
            var ratio = Math.Min((float)maxWidth / Math.Max(1, source.Width), (float)maxHeight / Math.Max(1, source.Height));
            ratio = Math.Min(ratio, 1.0f);
            var width = Math.Max(1, (int)Math.Round(source.Width * ratio));
            var height = Math.Max(1, (int)Math.Round(source.Height * ratio));
            var scaled = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(scaled))
            {
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                graphics.Clear(Color.Transparent);
                graphics.DrawImage(source, 0, 0, width, height);
            }
            return scaled;
        }

        private static Rectangle GetCenteredThumbnailBounds(Rectangle hostBounds, Size imageSize)
        {
            var x = hostBounds.Left + Math.Max(0, (hostBounds.Width - imageSize.Width) / 2);
            var y = hostBounds.Top + Math.Max(0, (hostBounds.Height - imageSize.Height) / 2);
            return new Rectangle(x, y, imageSize.Width, imageSize.Height);
        }

        private void DrawTextureListLine(Graphics graphics, string text, Rectangle bounds, Color color)
        {
            TextRenderer.DrawText(graphics, text, TexturesListView.Font, bounds, color, TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }

        private static string GetTextureAlphaFlag(Texture texture)
        {
            return GuessTextureHasAlpha(texture) ? "Y" : "N";
        }

        private static string GetTextureCompressionLabel(Texture texture)
        {
            if (texture == null) return "Unknown";
            var format = texture.Format.ToString();
            if (format.IndexOf("DXT1", StringComparison.OrdinalIgnoreCase) >= 0 || format.IndexOf("BC1", StringComparison.OrdinalIgnoreCase) >= 0) return "DXT1";
            if (format.IndexOf("DXT3", StringComparison.OrdinalIgnoreCase) >= 0 || format.IndexOf("BC2", StringComparison.OrdinalIgnoreCase) >= 0) return "DXT3";
            if (format.IndexOf("DXT5", StringComparison.OrdinalIgnoreCase) >= 0 || format.IndexOf("BC3", StringComparison.OrdinalIgnoreCase) >= 0) return "DXT5";
            return format;
        }

        private static string GetReadableTextureFormat(Texture texture)
        {
            if (texture == null) return "-";
            var format = texture.Format.ToString();
            var compression = GetTextureCompressionLabel(texture);
            return string.Equals(format, compression, StringComparison.OrdinalIgnoreCase)
                ? format
                : (format + " / " + compression);
        }

        private void AddTextureListItem(Texture tex)
        {
            if (tex == null) return;
            var item = TexturesListView.Items.Add(tex.Name);
            item.ToolTipText = tex.Name;
            item.Tag = tex;
            item.ImageIndex = 0;
        }

        private void RebuildTextureList()
        {
            if (TexDict?.Textures?.data_items == null) return;

            var selectedName = CurrentTexture?.Name;
            TexturesListView.BeginUpdate();
            try
            {
                ClearTextureListThumbnailCache();
                TexturesListView.Items.Clear();
                var textures = new List<Texture>(TexDict.Textures.data_items);
                textures.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.InvariantCultureIgnoreCase));
                foreach (var tex in textures)
                {
                    AddTextureListItem(tex);
                }
            }
            finally
            {
                TexturesListView.EndUpdate();
            }

            if (!string.IsNullOrEmpty(selectedName))
            {
                foreach (ListViewItem item in TexturesListView.Items)
                {
                    if ((item.Tag as Texture)?.Name == selectedName)
                    {
                        item.Selected = true;
                        item.EnsureVisible();
                        return;
                    }
                }
            }
            if (TexturesListView.Items.Count > 0)
            {
                TexturesListView.Items[0].Selected = true;
            }
        }

        private void UpdateTextureInspector(Texture tex)
        {
            if (TextureInspectorHeaderLabel == null) return;
            TextureInspectorHeaderLabel.Text = "Параметры";
            if (tex == null)
            {
                InspectorNameLabel.Text = "-";
                InspectorSizeLabel.Text = "-";
                InspectorFormatLabel.Text = "-";
                InspectorCompressionLabel.Text = "-";
                InspectorAlphaLabel.Text = "-";
                InspectorMipMapsLabel.Text = "-";
                return;
            }

            var levels = Math.Max(1, (int)tex.Levels);
            InspectorNameLabel.Text = tex.Name ?? "-";
            InspectorSizeLabel.Text = tex.Width + " x " + tex.Height + " px";
            InspectorFormatLabel.Text = GetReadableTextureFormat(tex);
            InspectorCompressionLabel.Text = GetTextureCompressionLabel(tex);
            InspectorAlphaLabel.Text = GuessTextureHasAlpha(tex) ? "Есть" : "Нет";
            InspectorMipMapsLabel.Text = levels.ToString();
        }

        private static long EstimateTextureMemory(Texture tex)
        {
            if (tex == null) return 0;
            long total = 0;
            for (var i = 0; i < Math.Max(1, (int)tex.Levels); i++)
            {
                var width = Math.Max(1, (int)tex.Width >> i);
                var height = Math.Max(1, (int)tex.Height >> i);
                total += width * height * 4L;
            }
            return total;
        }

        private static string GuessTextureUsage(string name)
        {
            if (string.IsNullOrEmpty(name)) return "Unknown";
            var n = name.ToLowerInvariant();
            if (n.EndsWith("_n") || n.Contains("normal")) return "Normal";
            if (n.EndsWith("_s") || n.Contains("spec")) return "Specular";
            if (n.EndsWith("_m") || n.Contains("mask")) return "Mask";
            if (n.EndsWith("_d") || n.Contains("diff")) return "Diffuse";
            return "Texture";
        }

        private static bool GuessTextureHasAlpha(Texture tex)
        {
            if (tex == null) return false;
            var format = tex.Format.ToString().ToLowerInvariant();
            return format.Contains("dxt5") || format.Contains("bc3") || format.Contains("a8") || format.Contains("argb") || format.Contains("rgba");
        }

        private static class TextureViewerPalette
        {
            public static readonly Color Canvas = Color.FromArgb(255, 23, 23, 23);
            public static readonly Color Blur = Color.FromArgb(255, 31, 31, 31);
            public static readonly Color Sidebar = Color.FromArgb(255, 23, 23, 23);
            public static readonly Color Card = Color.FromArgb(255, 43, 43, 43);
            public static readonly Color Input = Color.FromArgb(255, 31, 31, 31);
            public static readonly Color PreviewCanvas = Color.FromArgb(255, 96, 96, 96);
            public static readonly Color Separator = Color.FromArgb(255, 118, 118, 118);
            public static readonly Color Text = Color.FromArgb(255, 255, 255, 255);
            public static readonly Color SecondaryText = Color.FromArgb(204, 255, 255, 255);
            public static readonly Color Accent = Color.FromArgb(255, 255, 255, 255);
            public static readonly Color AccentSoft = Color.FromArgb(51, 255, 255, 255);
            public static readonly Color Danger = Color.FromArgb(255, 133, 133, 133);
            public static readonly Color ButtonPrimary = Color.FromArgb(255, 43, 43, 43);
            public static readonly Color ButtonPrimaryHover = Color.FromArgb(255, 57, 57, 57);
            public static readonly Color ButtonPrimaryPressed = Color.FromArgb(255, 31, 31, 31);
            public static readonly Color ButtonSecondary = Color.FromArgb(255, 31, 31, 31);
            public static readonly Color ButtonSecondaryHover = Color.FromArgb(255, 43, 43, 43);
        }

        private sealed class TextureViewerColorTable : ProfessionalColorTable
        {
            public override Color ToolStripGradientBegin => TextureViewerPalette.Blur;
            public override Color ToolStripGradientMiddle => TextureViewerPalette.Blur;
            public override Color ToolStripGradientEnd => TextureViewerPalette.Blur;
            public override Color MenuStripGradientBegin => TextureViewerPalette.Blur;
            public override Color MenuStripGradientEnd => TextureViewerPalette.Blur;
            public override Color ImageMarginGradientBegin => TextureViewerPalette.Card;
            public override Color ImageMarginGradientMiddle => TextureViewerPalette.Card;
            public override Color ImageMarginGradientEnd => TextureViewerPalette.Card;
            public override Color MenuItemSelected => TextureViewerPalette.AccentSoft;
            public override Color MenuItemSelectedGradientBegin => TextureViewerPalette.AccentSoft;
            public override Color MenuItemSelectedGradientEnd => TextureViewerPalette.AccentSoft;
            public override Color MenuItemBorder => TextureViewerPalette.AccentSoft;
            public override Color ToolStripBorder => TextureViewerPalette.Separator;
        }

        private sealed class TextureViewerToolStripRenderer : ToolStripProfessionalRenderer
        {
            public TextureViewerToolStripRenderer() : base(new TextureViewerColorTable())
            {
                RoundedEdges = false;
            }

            protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
            {
                using (var brush = new SolidBrush(e.ToolStrip is ToolStripDropDown ? TextureViewerPalette.Card : TextureViewerPalette.Blur))
                {
                    e.Graphics.FillRectangle(brush, e.AffectedBounds);
                }
            }

            protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
            {
                e.TextColor = e.Item.Selected ? TextureViewerPalette.Accent : TextureViewerPalette.Text;
                base.OnRenderItemText(e);
            }
        }

        private void UpdateZoom()
        {
            var img = SelTexturePictureBox.Image;
            if (img == null || SelTexturePanel == null || SelTexturePanel.IsDisposed)
            {
                return;
            }

            var bounds = GetTextureDisplayBounds(img, GetEffectiveZoom(img));

            SelTexturePictureBox.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            SelTexturePictureBox.SizeMode = PictureBoxSizeMode.StretchImage;
            SelTexturePictureBox.Location = bounds.Location;
            SelTexturePictureBox.Size = bounds.Size;
        }

        private float GetEffectiveZoom(Image image)
        {
            if (image == null || SelTexturePanel == null)
            {
                return 1.0f;
            }

            if (CurrentZoom > 0.0f)
            {
                return CurrentZoom;
            }

            var viewportWidth = Math.Max(1, SelTexturePanel.ClientSize.Width);
            var viewportHeight = Math.Max(1, SelTexturePanel.ClientSize.Height);
            var scaleX = (float)viewportWidth / Math.Max(1, image.Width);
            var scaleY = (float)viewportHeight / Math.Max(1, image.Height);
            return Math.Max(MinTextureZoom, Math.Min(scaleX, scaleY));
        }

        private Rectangle GetTextureDisplayBounds(Image image, float zoom)
        {
            var viewportWidth = Math.Max(1, SelTexturePanel.ClientSize.Width);
            var viewportHeight = Math.Max(1, SelTexturePanel.ClientSize.Height);
            var width = Math.Max(1, (int)Math.Round(image.Width * zoom));
            var height = Math.Max(1, (int)Math.Round(image.Height * zoom));

            float x;
            float y;

            if (width <= viewportWidth)
            {
                x = (viewportWidth - width) * 0.5f;
                TexturePanOffset.X = 0.0f;
            }
            else
            {
                var minX = viewportWidth - width;
                x = Clamp(TexturePanOffset.X, minX, 0.0f);
                TexturePanOffset.X = x;
            }

            if (height <= viewportHeight)
            {
                y = (viewportHeight - height) * 0.5f;
                TexturePanOffset.Y = 0.0f;
            }
            else
            {
                var minY = viewportHeight - height;
                y = Clamp(TexturePanOffset.Y, minY, 0.0f);
                TexturePanOffset.Y = y;
            }

            return new Rectangle((int)Math.Round(x), (int)Math.Round(y), width, height);
        }

        private void ZoomTextureAt(Point cursor, float zoomFactor)
        {
            var image = SelTexturePictureBox.Image;
            if (image == null) return;

            var oldZoom = GetEffectiveZoom(image);
            var oldBounds = GetTextureDisplayBounds(image, oldZoom);
            var imageX = (cursor.X - oldBounds.Left) / oldZoom;
            var imageY = (cursor.Y - oldBounds.Top) / oldZoom;

            var newZoom = Clamp(oldZoom * zoomFactor, MinTextureZoom, MaxTextureZoom);
            CurrentZoom = newZoom;

            var newWidth = image.Width * newZoom;
            var newHeight = image.Height * newZoom;
            TexturePanOffset = new PointF(
                cursor.X - (imageX * newZoom),
                cursor.Y - (imageY * newZoom));

            if (newWidth <= SelTexturePanel.ClientSize.Width)
            {
                TexturePanOffset.X = 0.0f;
            }
            if (newHeight <= SelTexturePanel.ClientSize.Height)
            {
                TexturePanOffset.Y = 0.0f;
            }

            UpdateZoom();
        }

        private void BeginTexturePan(Point cursor)
        {
            if (SelTexturePictureBox.Image == null) return;
            IsPanningTexture = true;
            TexturePanStartCursor = cursor;
            TexturePanStartOffset = TexturePanOffset;
            SelTexturePanel.Cursor = Cursors.SizeAll;
            SelTexturePictureBox.Cursor = Cursors.SizeAll;
        }

        private void UpdateTexturePan(Point cursor)
        {
            if (!IsPanningTexture) return;
            TexturePanOffset = new PointF(
                TexturePanStartOffset.X + (cursor.X - TexturePanStartCursor.X),
                TexturePanStartOffset.Y + (cursor.Y - TexturePanStartCursor.Y));
            UpdateZoom();
        }

        private void EndTexturePan()
        {
            IsPanningTexture = false;
            SelTexturePanel.Cursor = Cursors.Default;
            SelTexturePictureBox.Cursor = Cursors.Default;
        }

        private Point GetTexturePanelPoint(Control source, Point location)
        {
            return SelTexturePanel.PointToClient(source.PointToScreen(location));
        }

        private static float Clamp(float value, float min, float max)
        {
            if (value < min) return min;
            if (value > max) return max;
            return value;
        }



        private void UpdateSaveYTDAs()
        {
            if (Ytd == null)
            {
                FileSaveMenu.Text = "Save YTD";
                FileSaveAsMenu.Text = "Save YTD As...";
                ToolbarSaveMenu.Text = "Save YTD";
                ToolbarSaveAsMenu.Text = "Save YTD As...";
                FileSaveMenu.Enabled = false;
                FileSaveAsMenu.Enabled = false;
                ToolbarSaveMenu.Enabled = false;
                ToolbarSaveAsMenu.Enabled = false;
            }
            else
            {
                var cansave = (ExploreForm?.EditMode ?? false);
                var s = "Save " + FileName;
                var sas = "Save " + FileName + " As...";
                FileSaveMenu.Text = s;
                FileSaveAsMenu.Text = sas;
                ToolbarSaveMenu.Text = s;
                ToolbarSaveAsMenu.Text = sas;
                FileSaveMenu.Enabled = cansave;
                FileSaveAsMenu.Enabled = true;
                ToolbarSaveMenu.Enabled = cansave;
                ToolbarSaveAsMenu.Enabled = true;
            }
        }

        private void UpdateSaveTextureAs()
        {
            if (CurrentTexture == null)
            {
                FileSaveTextureAsMenu.Text = "Save Texture As...";
                ToolbarSaveTextureAsMenu.Text = "Save Texture As...";
                FileSaveTextureAsMenu.Enabled = false;
                ToolbarSaveTextureAsMenu.Enabled = false;
            }
            else
            {
                string fname = CurrentTexture.Name + ".dds";
                string sas = "Save " + fname + " As...";
                FileSaveTextureAsMenu.Text = sas;
                ToolbarSaveTextureAsMenu.Text = sas;
                FileSaveTextureAsMenu.Enabled = true;
                ToolbarSaveTextureAsMenu.Enabled = true;
            }
        }



        private void SaveYTD(bool saveas = false)
        {
            if (Ytd == null) return;
            if (!(ExploreForm?.EditMode ?? false))
            {
                saveas = true;
            }

            var isinrpf = false;
            var rpfFileEntry = Ytd.RpfFileEntry;
            if (rpfFileEntry == null)
            {
                saveas = true;
            }
            else
            {
                if (rpfFileEntry?.Parent != null)
                {
                    if (!saveas)
                    {
                        isinrpf = true;
                        if (!rpfFileEntry.Path.ToLowerInvariant().StartsWith("mods"))
                        {
                            if (MessageBox.Show("This file is NOT located in the mods folder - Are you SURE you want to save this file?\r\nWARNING: This could cause permanent damage to your game!!!", "WARNING: Are you sure about this?", MessageBoxButtons.YesNo) != DialogResult.Yes)
                            {
                                saveas = true;//that was a close one
                                isinrpf = false;
                            }
                        }
                    }
                }
                else if (!string.IsNullOrEmpty(rpfFileEntry?.Path))
                {
                    isinrpf = false; //saving direct to filesystem in RPF explorer...
                }
                else
                {
                    saveas = true;//this probably shouldn't happen
                }
            }

            var data = Ytd.Save();

            if (saveas) //save direct to filesystem in external location
            {
                SaveYTDFileDialog.FileName = FileName;
                if (SaveYTDFileDialog.ShowDialog() != DialogResult.OK) return;
                string fpath = SaveYTDFileDialog.FileName;
                File.WriteAllBytes(fpath, data);
            }
            else if (!isinrpf) //save direct to filesystem in RPF explorer
            {
                File.WriteAllBytes(rpfFileEntry.Path, data);
                ExploreForm?.RefreshMainListViewInvoke(); //update the file details in explorer...
            }
            else //save to RPF...
            {
                if (!(ExploreForm?.EnsureRpfValidEncryption(rpfFileEntry.File) ?? false))
                {
                    MessageBox.Show("Unable to save file, RPF encryption needs to be OPEN for this operation!");
                    return;
                }

                Ytd.RpfFileEntry = RpfFile.CreateFile(rpfFileEntry.Parent, rpfFileEntry.Name, data);
                ExploreForm?.RefreshMainListViewInvoke(); //update the file details in explorer...
            }

            Modified = false;
            UpdateStatus("YTD file saved successfully at " + DateTime.Now.ToString());
            UpdateFormTitle();
        }

        private void SaveTextureAs()
        {
            ExportCurrentTextureAsDds();
        }

        private void SaveYtdInPlaceButton_Click(object sender, EventArgs e)
        {
            SaveYtdInPlace();
        }

        private void CancelYtdChangesButton_Click(object sender, EventArgs e)
        {
            Modified = false;
            Close();
        }

        private void SaveYtdInPlace()
        {
            if (Ytd == null) return;
            var rpfFileEntry = Ytd.RpfFileEntry;
            if (rpfFileEntry == null)
            {
                SaveYTD(false);
                return;
            }

            var data = Ytd.Save();
            if (rpfFileEntry.Parent != null)
            {
                if (!(ExploreForm?.EnsureRpfValidEncryption(rpfFileEntry.File) ?? false))
                {
                    MessageBox.Show("Unable to save file, RPF encryption needs to be OPEN for this operation!");
                    return;
                }
                Ytd.RpfFileEntry = RpfFile.CreateFile(rpfFileEntry.Parent, rpfFileEntry.Name, data);
            }
            else if (!string.IsNullOrEmpty(rpfFileEntry.Path))
            {
                File.WriteAllBytes(rpfFileEntry.Path, data);
            }
            else
            {
                SaveYTD(false);
                return;
            }

            Modified = false;
            ExploreForm?.RefreshMainListViewInvoke();
            UpdateStatus("YTD file saved successfully at " + DateTime.Now.ToString());
            UpdateFormTitle();
            Close();
        }

        private void ExportTextureButton_Click(object sender, EventArgs e)
        {
            if (ExportTextureMenu == null || ExportTextureButton == null) return;
            ExportTextureMenu.Show(ExportTextureButton, new Point(0, ExportTextureButton.Height));
        }

        private void ShowTextureListExportMenu()
        {
            if (ExportTextureMenu == null || TexturesListView == null || TexturesListView.SelectedItems.Count != 1)
            {
                return;
            }

            var selectedBounds = TexturesListView.SelectedItems[0].Bounds;
            var location = new Point(Math.Max(8, selectedBounds.Left + 24), Math.Max(8, selectedBounds.Top + 24));
            ExportTextureMenu.Show(TexturesListView, location);
        }

        private void ShowTexturePropertiesDialog()
        {
            if (CurrentTexture == null)
            {
                return;
            }

            using (var dialog = new TexturePropertiesEditForm(CurrentTexture))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK)
                {
                    return;
                }

                var oldName = CurrentTexture.Name;
                var oldLevels = CurrentTexture.Levels;
                var oldFormat = CurrentTexture.Format;

                if (!string.Equals(oldName, dialog.TextureName, StringComparison.Ordinal))
                {
                    RenameTexture(dialog.TextureName);
                }

                if (CurrentTexture != null && oldLevels != dialog.MipLevels)
                {
                    CurrentTexture.Levels = dialog.MipLevels;
                    Modified = true;
                }

                if (CurrentTexture != null && oldFormat != dialog.TextureFormat)
                {
                    CurrentTexture.Format = dialog.TextureFormat;
                    Modified = true;
                }

                if (Modified)
                {
                    UpdateTextureInspector(CurrentTexture);
                    RebuildTextureList();
                    SelectTexture(CurrentTexture);
                    var mip = Math.Min(SelTextureMipTrackBar.Value, Math.Max(0, CurrentTexture.Levels - 1));
                    ShowTextureMip(CurrentTexture, mip, true);
                    UpdateFormTitle();
                    UpdateSaveYTDAs();
                    UpdateModelFormTextures();
                }
            }
        }

        private void TexturesListView_MouseUpShowContextMenu(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Right || TextureListItemMenu == null)
            {
                return;
            }

            var hitItem = TexturesListView.GetItemAt(e.X, e.Y);
            if (hitItem == null)
            {
                return;
            }

            if (!hitItem.Selected)
            {
                TexturesListView.SelectedItems.Clear();
                hitItem.Selected = true;
            }

            TextureListItemMenu.Show(TexturesListView, e.Location);
        }

        private void ExportCurrentTextureAsDds()
        {
            if (CurrentTexture == null) return;
            string fname = CurrentTexture.Name + ".dds";
            SaveDDSFileDialog.FileName = fname;
            if (SaveDDSFileDialog.ShowDialog() != DialogResult.OK) return;
            string fpath = SaveDDSFileDialog.FileName;
            byte[] dds = DDSIO.GetDDSFile(CurrentTexture);
            File.WriteAllBytes(fpath, dds);
        }

        private void ExportCurrentTextureAsPng()
        {
            if (CurrentTexture == null) return;
            using (var saveDialog = new SaveFileDialog())
            {
                saveDialog.Title = "Export texture as PNG";
                saveDialog.Filter = "PNG Image|*.png";
                saveDialog.FileName = CurrentTexture.Name + ".png";
                if (saveDialog.ShowDialog() != DialogResult.OK) return;
                using (var bitmap = CreateTextureBitmap(CurrentTexture, 0))
                {
                    bitmap.Save(saveDialog.FileName, ImageFormat.Png);
                }
            }
        }

        private static Bitmap CreateTextureBitmap(Texture texture, int mip)
        {
            int cmip = Math.Min(Math.Max(mip, 0), Math.Max(texture.Levels - 1, 0));
            byte[] pixels = DDSIO.GetPixels(texture, cmip);
            int width = Math.Max(texture.Width >> cmip, 1);
            int height = Math.Max(texture.Height >> cmip, 1);
            var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            if (pixels == null) return bitmap;
            var bounds = new Rectangle(0, 0, width, height);
            var data = bitmap.LockBits(bounds, ImageLockMode.WriteOnly, bitmap.PixelFormat);
            try
            {
                Marshal.Copy(pixels, 0, data.Scan0, data.Stride * bitmap.Height);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
            return bitmap;
        }

        private void SaveAllTextures()
        {
            if (TexDict?.Textures?.data_items == null) return;
            if (FolderBrowserDialog.ShowDialogNew() != DialogResult.OK) return;
            var folder = FolderBrowserDialog.SelectedPath;
            foreach (var tex in TexDict.Textures.data_items)
            {
                byte[] dds = DDSIO.GetDDSFile(tex);
                string bpath = folder + "\\" + tex.Name;
                string fpath = bpath + ".dds";
                int c = 1;
                while (File.Exists(fpath))
                {
                    fpath = bpath + "_Copy" + c.ToString() + ".dds";
                    c++;
                }
                File.WriteAllBytes(fpath, dds);
            }
        }



        private void TexturesListView_SelectedIndexChanged(object sender, EventArgs e)
        {
            Texture tex = null;
            if (TexturesListView.SelectedItems.Count == 1)
            {
                tex = TexturesListView.SelectedItems[0].Tag as Texture;
            }
            ShowTextureMip(tex, 0, false);
        }

        private void TexturesListView_DragEnter(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.None;
                return;
            }

            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null)
            {
                e.Effect = DragDropEffects.None;
                return;
            }

            e.Effect = DragDropEffects.Copy;
        }

        private void TexturesListView_DragDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                return;
            }
            if (TexDict.Textures?.data_items == null)
            {
                return;
            }

            var filePaths = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (filePaths == null)
            {
                return;// Couldn't get files paths?
            }

            AddTextures(filePaths);

        }

        private void SelTextureMipTrackBar_Scroll(object sender, EventArgs e)
        {
            Texture tex = null;
            if (TexturesListView.SelectedItems.Count == 1)
            {
                tex = TexturesListView.SelectedItems[0].Tag as Texture;
            }
            SelTextureMipLabel.Text = SelTextureMipTrackBar.Value.ToString();
            ShowTextureMip(tex, SelTextureMipTrackBar.Value, true);
        }

        private void SelTextureZoomCombo_TextChanged(object sender, EventArgs e)
        {
            string s = SelTextureZoomCombo.Text;
            if (s.EndsWith("%")) s = s.Substring(0, s.Length - 1);

            float f;
            if (!float.TryParse(s, out f))
            {
                CurrentZoom = 0.0f;
            }
            else
            {
                CurrentZoom = Math.Min(Math.Max(f, 0.0f), 5000.0f) * 0.01f;
            }
            UpdateZoom();
        }

        private void FileSaveMenu_Click(object sender, EventArgs e)
        {
            SaveYTD();
        }

        private void FileSaveAsMenu_Click(object sender, EventArgs e)
        {
            SaveYTD(true);
        }

        private void FileSaveTextureAsMenu_Click(object sender, EventArgs e)
        {
            SaveTextureAs();
        }

        private void FileSaveAllTexturesMenu_Click(object sender, EventArgs e)
        {
            SaveAllTextures();
        }

        private void SaveButton_ButtonClick(object sender, EventArgs e)
        {
            if (Ytd != null)
            {
                SaveYTD();
            }
            else
            {
                SaveTextureAs();
            }
        }

        private void ToolbarSaveMenu_Click(object sender, EventArgs e)
        {
            SaveYTD();
        }

        private void ToolbarSaveAsMenu_Click(object sender, EventArgs e)
        {
            SaveYTD(true);
        }

        private void ToolbarSaveTextureAsMenu_Click(object sender, EventArgs e)
        {
            SaveTextureAs();
        }

        private void ToolbarSaveAllTexturesMenu_Click(object sender, EventArgs e)
        {
            SaveAllTextures();
        }

        private void AddTextureButton_Click(object sender, EventArgs e)
        {
            AddTextures();
        }

        private void RemoveTextureButton_Click(object sender, EventArgs e)
        {
            RemoveTexture();
        }

        private void ReplaceTextureButton_Click(object sender, EventArgs e)
        {
            ReplaceTexture();
        }

        private void SelTextureNameTextBox_TextChanged(object sender, EventArgs e)
        {
            RenameTexture(SelTextureNameTextBox.Text);
        }

        private sealed class TexturePropertiesEditForm : Form
        {
            private readonly TextBox nameTextBox = new TextBox();
            private readonly ComboBox formatComboBox = new ComboBox();
            private readonly NumericUpDown mipMapsInput = new NumericUpDown();
            private readonly Button okButton = new Button();
            private readonly Button cancelButton = new Button();

            public string TextureName => nameTextBox.Text.Trim();
            public TextureFormat TextureFormat => ((FormatOption)formatComboBox.SelectedItem).Format;
            public byte MipLevels => (byte)mipMapsInput.Value;

            public TexturePropertiesEditForm(Texture texture)
            {
                Text = "Свойства текстуры";
                FormBorderStyle = FormBorderStyle.FixedDialog;
                StartPosition = FormStartPosition.CenterParent;
                MaximizeBox = false;
                MinimizeBox = false;
                ShowInTaskbar = false;
                ClientSize = new Size(360, 184);
                BackColor = TextureViewerPalette.Canvas;
                ForeColor = TextureViewerPalette.Text;

                var layout = new TableLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    ColumnCount = 2,
                    RowCount = 4,
                    Padding = new Padding(12),
                    BackColor = TextureViewerPalette.Canvas
                };
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 88F));
                layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
                layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 36F));
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

                layout.Controls.Add(CreateDialogLabel("Имя:"), 0, 0);
                layout.Controls.Add(CreateDialogLabel("Формат:"), 0, 1);
                layout.Controls.Add(CreateDialogLabel("MipMaps:"), 0, 2);

                nameTextBox.Dock = DockStyle.Fill;
                nameTextBox.Text = texture?.Name ?? string.Empty;
                nameTextBox.BackColor = TextureViewerPalette.Input;
                nameTextBox.ForeColor = TextureViewerPalette.Text;
                nameTextBox.BorderStyle = BorderStyle.FixedSingle;

                formatComboBox.Dock = DockStyle.Fill;
                formatComboBox.DropDownStyle = ComboBoxStyle.DropDownList;
                formatComboBox.BackColor = TextureViewerPalette.Input;
                formatComboBox.ForeColor = TextureViewerPalette.Text;
                formatComboBox.Items.Add(new FormatOption("A8R8G8B8", TextureFormat.D3DFMT_A8R8G8B8));
                formatComboBox.Items.Add(new FormatOption("DXT1", TextureFormat.D3DFMT_DXT1));
                formatComboBox.Items.Add(new FormatOption("DXT3", TextureFormat.D3DFMT_DXT3));
                formatComboBox.Items.Add(new FormatOption("DXT5", TextureFormat.D3DFMT_DXT5));
                var selected = formatComboBox.Items.Cast<FormatOption>().FirstOrDefault(x => x.Format == (texture?.Format ?? TextureFormat.D3DFMT_A8R8G8B8));
                formatComboBox.SelectedItem = selected ?? formatComboBox.Items[0];

                mipMapsInput.Dock = DockStyle.Left;
                mipMapsInput.Width = 88;
                mipMapsInput.Minimum = 1;
                mipMapsInput.Maximum = 255;
                mipMapsInput.Value = Math.Max(1, (decimal)(texture?.Levels ?? 1));
                mipMapsInput.BackColor = TextureViewerPalette.Input;
                mipMapsInput.ForeColor = TextureViewerPalette.Text;
                mipMapsInput.BorderStyle = BorderStyle.FixedSingle;

                layout.Controls.Add(nameTextBox, 1, 0);
                layout.Controls.Add(formatComboBox, 1, 1);
                layout.Controls.Add(mipMapsInput, 1, 2);

                var buttonPanel = new FlowLayoutPanel
                {
                    Dock = DockStyle.Fill,
                    FlowDirection = FlowDirection.RightToLeft,
                    BackColor = TextureViewerPalette.Canvas,
                    Margin = Padding.Empty
                };

                okButton.Text = "OK";
                okButton.Width = 92;
                okButton.Height = 30;
                okButton.DialogResult = DialogResult.OK;
                okButton.BackColor = TextureViewerPalette.ButtonPrimary;
                okButton.ForeColor = TextureViewerPalette.Text;
                okButton.FlatStyle = FlatStyle.Flat;
                okButton.FlatAppearance.BorderSize = 0;
                okButton.Click += OkButton_Click;

                cancelButton.Text = "Отмена";
                cancelButton.Width = 92;
                cancelButton.Height = 30;
                cancelButton.DialogResult = DialogResult.Cancel;
                cancelButton.BackColor = TextureViewerPalette.ButtonSecondary;
                cancelButton.ForeColor = TextureViewerPalette.Text;
                cancelButton.FlatStyle = FlatStyle.Flat;
                cancelButton.FlatAppearance.BorderSize = 0;

                buttonPanel.Controls.Add(cancelButton);
                buttonPanel.Controls.Add(okButton);
                layout.Controls.Add(buttonPanel, 1, 3);

                Controls.Add(layout);
                AcceptButton = okButton;
                CancelButton = cancelButton;
            }

            private void OkButton_Click(object sender, EventArgs e)
            {
                if (string.IsNullOrWhiteSpace(TextureName))
                {
                    MessageBox.Show(this, "Имя текстуры не может быть пустым.", "Свойства", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    DialogResult = DialogResult.None;
                }
            }

            private static Label CreateDialogLabel(string text)
            {
                return new Label
                {
                    Dock = DockStyle.Fill,
                    Text = text,
                    TextAlign = ContentAlignment.MiddleLeft,
                    ForeColor = TextureViewerPalette.Text,
                    BackColor = TextureViewerPalette.Canvas,
                    Font = new Font("Segoe UI", 9.5F, FontStyle.Regular)
                };
            }

            private sealed class FormatOption
            {
                public string Name { get; }
                public TextureFormat Format { get; }

                public FormatOption(string name, TextureFormat format)
                {
                    Name = name;
                    Format = format;
                }

                public override string ToString()
                {
                    return Name;
                }
            }
        }

    }
}
