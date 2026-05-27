using CodeWalker.GameFiles;
using CodeWalker.Rendering;
using CodeWalker.Utils;
using SharpDX.Direct3D11;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using WeifenLuo.WinFormsUI.Docking;

namespace CodeWalker.ModelViewer
{
    public sealed class ModelViewerForm : Form, DXForm, ITextureDependencyRefreshHost
    {
        private readonly ExploreForm exploreForm;
        private readonly ModelViewerSceneAdapter sceneAdapter;
        private readonly ModelViewerRendererHost rendererHost;
        private readonly Action<string> logInfo;
        private readonly ModelViewerSelectionController selectionController = new ModelViewerSelectionController();

        private readonly ToolStrip toolbar = new ToolStrip();
        private readonly StatusStrip statusStrip = new StatusStrip();
        private readonly ToolStripStatusLabel fileStatusLabel = new ToolStripStatusLabel();
        private readonly ToolStripStatusLabel selectionStatusLabel = new ToolStripStatusLabel();
        private readonly ToolStripStatusLabel lightingStatusLabel = new ToolStripStatusLabel();
        private readonly ToolStripStatusLabel statsStatusLabel = new ToolStripStatusLabel();
        private readonly Panel leftSidebar = new Panel();
        private readonly Label modelListHeaderLabel = new Label();
        private readonly TreeView structureTreeView = new TreeView();
        private readonly Label sidebarWatermarkLabel = new Label();
        private readonly Panel sidebarBottomPanel = new Panel();
        private readonly Button selectAllButton = new Button();
        private readonly Button clearSelectionButton = new Button();
        private readonly Panel rightSidebarShell = new Panel();
        private readonly Panel rightSidebarHeader = new Panel();
        private readonly Label rightSidebarTitleLabel = new Label();
        private readonly Button rightSidebarToggleButton = new ModelViewerButton();
        private readonly Splitter rightSidebarSplitter = new Splitter();
        private readonly Panel inspectorsHost = new Panel();
        private readonly FlowLayoutPanel inspectorsTabStrip = new FlowLayoutPanel();
        private readonly Panel inspectorsContentHost = new Panel();
        private readonly ModelViewerButton texturesInspectorButton = new ModelViewerButton();
        private readonly ModelViewerButton materialsInspectorButton = new ModelViewerButton();
        private readonly ModelViewerButton lightInspectorButton = new ModelViewerButton();
        private readonly ModelViewerButton diagnosticsInspectorButton = new ModelViewerButton();
        private readonly ModelViewerMeshPanel meshPanel = new ModelViewerMeshPanel();
        private readonly ModelViewerMaterialsPanel materialsPanel = new ModelViewerMaterialsPanel();
        private readonly ModelViewerTexturesPanel texturesPanel = new ModelViewerTexturesPanel();
        private readonly ModelViewerPropertiesPanel propertiesPanel = new ModelViewerPropertiesPanel();
        private readonly ModelViewerDiagnosticsPanel diagnosticsPanel = new ModelViewerDiagnosticsPanel();
        private readonly ModelViewerLightingPanel lightingPanel = new ModelViewerLightingPanel();
        private readonly Label viewportStatsLabel = new Label();
        private readonly LinkLabel viewportMoreInfoLink = new LinkLabel();
        private readonly FlowLayoutPanel viewportModeTabs = new FlowLayoutPanel();
        private readonly LinkLabel geometryModeLink = new LinkLabel();
        private readonly LinkLabel boundsModeLink = new LinkLabel();
        private readonly LinkLabel skeletonModeLink = new LinkLabel();
        private readonly LinkLabel viewportHelpLink = new LinkLabel();
        private readonly Label viewportStatusLabel = new Label();
        private readonly Label viewportTextureTitleLabel = new Label();
        private readonly FlowLayoutPanel viewportTextureActions = new FlowLayoutPanel();
        private readonly LinkLabel viewportAddTextureLink = new LinkLabel();
        private readonly LinkLabel viewportOpenTexturesLink = new LinkLabel();
        private readonly LinkLabel viewportExportTexturesLink = new LinkLabel();
        private readonly AxisGizmoPanel viewportAxisGizmo = new AxisGizmoPanel();
        private readonly Timer viewportStatsTimer = new Timer();
        private readonly ContextMenuStrip textureExportMenu = new ContextMenuStrip();
        private const string DiffuseHelpText = "Use existing YTD, selected texture, or add DDS/YTD";

        private bool syncingTreeChecks;
        private bool syncingMeshChecks;
        private bool syncingLightingControls;
        private string currentSessionIdentity;
        private string selectedExistingYtdIdentifier;
        private bool suppressAutomaticExistingYtd;
        private bool rightSidebarCollapsed;
        private bool resizingRightSidebar;
        private int rightSidebarResizeOriginX;
        private int rightSidebarResizeOriginWidth;
        private int rightSidebarExpandedWidth = 460;
        private const int RightSidebarMinWidth = 320;
        private const int RightSidebarMaxWidth = 720;
        private ViewportOverlayMode activeOverlayMode = ViewportOverlayMode.Geometry;
        private bool inspectorDataDirty = true;

        public Form Form => this;
        public ModelViewerSession Session { get; private set; }
        public ThemeBase Theme => exploreForm?.Theme;

        private enum ViewportOverlayMode
        {
            Geometry,
            Bounds,
            Skeleton
        }

        public ModelViewerForm(ExploreForm exploreForm, GameFileCache gameFileCache, ModelViewerSceneAdapter sceneAdapter, Action<string> logInfo = null)
        {
            this.exploreForm = exploreForm;
            this.sceneAdapter = sceneAdapter;
            this.logInfo = logInfo;
            rendererHost = new ModelViewerRendererHost(this, gameFileCache, text => exploreForm?.UpdateErrorLog(text), logInfo);

            InitializeUi();

            if (Theme != null)
            {
                FormTheme.SetTheme(this, Theme);
            }

            if (!rendererHost.Init())
            {
                throw new InvalidOperationException("Model viewer renderer initialization failed.");
            }

            rendererHost.Start();
            SyncLightingControlsFromRenderer();
        }

        public void LoadSession(ModelViewerSession session)
        {
            var totalSw = Stopwatch.StartNew();
            var nextIdentity = GetSessionIdentity(session);
            var sessionChanged = !string.Equals(currentSessionIdentity, nextIdentity, StringComparison.OrdinalIgnoreCase);
            if (sessionChanged)
            {
                currentSessionIdentity = nextIdentity;
                selectedExistingYtdIdentifier = null;
                suppressAutomaticExistingYtd = false;
                rendererHost.ClearDiffuseOverride();
            }

            Session = session;
            inspectorDataDirty = true;
            var sw = Stopwatch.StartNew();
            selectionController.Bind(session);
            sw.Stop();
            logInfo?.Invoke("LoadSession.selectionController.Bind: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            rendererHost.AttachSession(session);
            sw.Stop();
            logInfo?.Invoke("LoadSession.rendererHost.AttachSession: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            ApplyExistingYtdPreference();
            sw.Stop();
            logInfo?.Invoke("LoadSession.ApplyExistingYtdPreference: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            PopulateUi();
            sw.Stop();
            logInfo?.Invoke("LoadSession.PopulateUi: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            SyncLightingControlsFromRenderer();
            sw.Stop();
            logInfo?.Invoke("LoadSession.SyncLightingControlsFromRenderer: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            UpdateStatus();
            GTAFolder.UpdateEnhancedFormTitle(this);
            sw.Stop();
            logInfo?.Invoke("LoadSession.UpdateStatus+Title: " + sw.ElapsedMilliseconds.ToString() + " ms");
            totalSw.Stop();
            logInfo?.Invoke("LoadSession total: " + totalSw.ElapsedMilliseconds.ToString() + " ms");
        }

        public void RefreshTextureDependencies()
        {
            if (Session == null) return;
            LoadSession(sceneAdapter.Rebuild(Session));
        }

        public void InitScene(Device device)
        {
            rendererHost.InitScene(device);
        }

        public void CleanupScene()
        {
            rendererHost.CleanupScene();
        }

        public void RenderScene(DeviceContext context)
        {
            rendererHost.RenderScene(context);
        }

        public void BuffersResized(int width, int height)
        {
            rendererHost.BuffersResized(width, height);
            PositionViewportOverlay();
        }

        public bool ConfirmQuit()
        {
            return true;
        }

        private void InitializeUi()
        {
            ModelViewerTheme.ApplyToForm(this);
            MinimumSize = new Size(1180, 720);
            Text = "Model Viewer - RPFExplorer by nightz";
            KeyPreview = true;

            toolbar.Dock = DockStyle.Top;
            toolbar.GripStyle = ToolStripGripStyle.Hidden;
            toolbar.Items.Add(CreateToolbarButton("Frame All", (s, e) => rendererHost.FrameBounds(Session?.DocumentBounds)));
            toolbar.Items.Add(CreateToolbarButton("Focus Selected", (s, e) => rendererHost.FrameBounds(selectionController.CurrentSelection?.FocusBounds)));
            toolbar.Items.Add(CreateToolbarButton("Reset Camera", (s, e) => rendererHost.ResetCamera()));
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(CreateToolbarButton("Front", (s, e) => rendererHost.SetStandardView("front")));
            toolbar.Items.Add(CreateToolbarButton("Side", (s, e) => rendererHost.SetStandardView("side")));
            toolbar.Items.Add(CreateToolbarButton("Top", (s, e) => rendererHost.SetStandardView("top")));
            toolbar.Items.Add(new ToolStripSeparator());
            toolbar.Items.Add(CreateToolbarButton("Inspectors", (s, e) => ToggleRightSidebar()));
            ModelViewerTheme.ApplyToolStrip(toolbar);
            toolbar.Visible = false;

            statusStrip.Dock = DockStyle.Bottom;
            fileStatusLabel.Spring = true;
            selectionStatusLabel.Spring = true;
            lightingStatusLabel.Spring = true;
            statsStatusLabel.Spring = false;
            statusStrip.Items.AddRange(new ToolStripItem[] { fileStatusLabel, selectionStatusLabel, lightingStatusLabel, statsStatusLabel });
            ModelViewerTheme.ApplyStatusStrip(statusStrip);
            statusStrip.Visible = false;

            leftSidebar.Dock = DockStyle.Left;
            leftSidebar.Width = 228;
            leftSidebar.BackColor = Color.FromArgb(226, 228, 231);

            modelListHeaderLabel.Dock = DockStyle.Top;
            modelListHeaderLabel.Height = 31;
            modelListHeaderLabel.Text = "\u0421\u043F\u0438\u0441\u043E\u043A \u043C\u043E\u0434\u0435\u043B\u0435\u0439:";
            modelListHeaderLabel.Padding = new Padding(8, 0, 0, 0);
            modelListHeaderLabel.Font = new Font("Segoe UI", 10.5F, FontStyle.Regular);
            modelListHeaderLabel.ForeColor = Color.FromArgb(28, 28, 28);
            modelListHeaderLabel.BackColor = leftSidebar.BackColor;
            modelListHeaderLabel.TextAlign = ContentAlignment.MiddleLeft;

            structureTreeView.Dock = DockStyle.Fill;
            structureTreeView.CheckBoxes = true;
            structureTreeView.BorderStyle = BorderStyle.FixedSingle;
            structureTreeView.HideSelection = false;
            structureTreeView.FullRowSelect = true;
            structureTreeView.ShowLines = false;
            structureTreeView.ShowPlusMinus = false;
            structureTreeView.ShowRootLines = false;
            structureTreeView.Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            structureTreeView.BackColor = Color.FromArgb(238, 239, 241);
            structureTreeView.ForeColor = Color.FromArgb(36, 36, 36);

            sidebarWatermarkLabel.Visible = false;

            sidebarBottomPanel.Dock = DockStyle.Bottom;
            sidebarBottomPanel.Height = 76;
            sidebarBottomPanel.BackColor = leftSidebar.BackColor;
            sidebarBottomPanel.Padding = new Padding(10, 6, 10, 6);

            ConfigureSidebarActionButton(selectAllButton, "\u041E\u0442\u043C\u0435\u0442\u0438\u0442\u044C \u0432\u0441\u0435", "add.png");
            selectAllButton.Dock = DockStyle.Top;
            selectAllButton.Click += (s, e) => SetAllNodesVisible(true);

            ConfigureSidebarActionButton(clearSelectionButton, "\u0421\u043D\u044F\u0442\u044C \u0432\u044B\u0434\u0435\u043B\u0435\u043D\u0438\u0435", "remove2.png");
            clearSelectionButton.Dock = DockStyle.Bottom;
            clearSelectionButton.Click += (s, e) => SetAllNodesVisible(false);

            sidebarBottomPanel.Controls.Add(clearSelectionButton);
            sidebarBottomPanel.Controls.Add(selectAllButton);
            leftSidebar.Controls.Add(structureTreeView);
            leftSidebar.Controls.Add(sidebarBottomPanel);
            leftSidebar.Controls.Add(modelListHeaderLabel);

            rightSidebarShell.Dock = DockStyle.Right;
            rightSidebarShell.Width = rightSidebarExpandedWidth;
            rightSidebarShell.MinimumSize = new Size(42, 0);
            rightSidebarShell.BackColor = ModelViewerTheme.Panel;

            rightSidebarHeader.Dock = DockStyle.Top;
            rightSidebarHeader.Height = 36;
            rightSidebarHeader.Padding = new Padding(8, 6, 8, 6);
            rightSidebarHeader.BackColor = ModelViewerTheme.Panel;

            rightSidebarTitleLabel.Dock = DockStyle.Fill;
            rightSidebarTitleLabel.Text = "Inspectors";
            rightSidebarTitleLabel.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
            rightSidebarTitleLabel.ForeColor = ModelViewerTheme.Text;
            rightSidebarTitleLabel.TextAlign = ContentAlignment.MiddleLeft;
            rightSidebarTitleLabel.BackColor = ModelViewerTheme.Panel;

            rightSidebarToggleButton.Dock = DockStyle.Right;
            rightSidebarToggleButton.Width = 28;
            rightSidebarToggleButton.Text = "<";
            rightSidebarToggleButton.Click += (s, e) => ToggleRightSidebar();
            ModelViewerTheme.ApplyButton(rightSidebarToggleButton, ModelViewerTheme.Card);

            rightSidebarHeader.Controls.Add(rightSidebarTitleLabel);
            rightSidebarHeader.Controls.Add(rightSidebarToggleButton);

            inspectorsHost.Dock = DockStyle.Fill;
            inspectorsHost.Padding = new Padding(8);
            inspectorsHost.BackColor = ModelViewerTheme.Panel;

            inspectorsTabStrip.Dock = DockStyle.Top;
            inspectorsTabStrip.Height = 32;
            inspectorsTabStrip.FlowDirection = FlowDirection.LeftToRight;
            inspectorsTabStrip.WrapContents = false;
            inspectorsTabStrip.Padding = new Padding(0);
            inspectorsTabStrip.Margin = new Padding(0, 0, 0, 8);
            inspectorsTabStrip.BackColor = ModelViewerTheme.Panel;

            ConfigureInspectorTabButton(texturesInspectorButton, "Textures", texturesPanel);
            ConfigureInspectorTabButton(materialsInspectorButton, "Materials", materialsPanel);
            ConfigureInspectorTabButton(lightInspectorButton, "Light", lightingPanel);
            ConfigureInspectorTabButton(diagnosticsInspectorButton, "Diag", diagnosticsPanel);

            inspectorsTabStrip.Controls.Add(texturesInspectorButton);
            inspectorsTabStrip.Controls.Add(materialsInspectorButton);
            inspectorsTabStrip.Controls.Add(lightInspectorButton);
            inspectorsTabStrip.Controls.Add(diagnosticsInspectorButton);

            inspectorsContentHost.Dock = DockStyle.Fill;
            inspectorsContentHost.BackColor = ModelViewerTheme.Panel;
            inspectorsContentHost.Padding = new Padding(0);

            AttachInspectorContent(texturesPanel);
            AttachInspectorContent(materialsPanel);
            AttachInspectorContent(lightingPanel);
            AttachInspectorContent(diagnosticsPanel);

            inspectorsHost.Controls.Add(inspectorsContentHost);
            inspectorsHost.Controls.Add(inspectorsTabStrip);

            rightSidebarShell.Controls.Add(inspectorsHost);
            rightSidebarShell.Controls.Add(rightSidebarHeader);

            rightSidebarSplitter.Dock = DockStyle.Right;
            rightSidebarSplitter.Width = 6;
            rightSidebarSplitter.MinSize = 360;
            rightSidebarSplitter.MinExtra = 420;
            rightSidebarSplitter.BackColor = ModelViewerTheme.Card;
            rightSidebarSplitter.Cursor = Cursors.VSplit;
            rightSidebarSplitter.Paint += RightSidebarSplitter_Paint;
            rightSidebarSplitter.MouseDown += RightSidebarSplitter_MouseDown;
            rightSidebarSplitter.MouseMove += RightSidebarSplitter_MouseMove;
            rightSidebarSplitter.MouseUp += RightSidebarSplitter_MouseUp;
            rightSidebarSplitter.MouseCaptureChanged += RightSidebarSplitter_MouseCaptureChanged;
            rightSidebarShell.Visible = false;
            rightSidebarSplitter.Visible = false;

            viewportStatsLabel.AutoSize = true;
            viewportStatsLabel.Font = new Font("Consolas", 10.5F, FontStyle.Bold);
            viewportStatsLabel.ForeColor = Color.FromArgb(247, 206, 70);
            viewportStatsLabel.BackColor = Color.Transparent;
            viewportStatsLabel.TextAlign = ContentAlignment.TopLeft;
            viewportStatsLabel.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            viewportStatsLabel.Text = "FPS: -" + Environment.NewLine + "Polygons: -" + Environment.NewLine + "Vertices: -";

            viewportMoreInfoLink.Visible = false;
            viewportModeTabs.Visible = false;
            viewportHelpLink.Visible = false;
            viewportStatusLabel.Visible = false;
            viewportTextureTitleLabel.Visible = false;

            viewportTextureActions.AutoSize = true;
            viewportTextureActions.WrapContents = false;
            viewportTextureActions.BackColor = Color.Transparent;
            viewportTextureActions.Margin = new Padding(0);
            viewportTextureActions.Padding = new Padding(0);
            ConfigureHudLink(viewportAddTextureLink, "[+] Add", TexturesAddDiffuseButton_Click);
            ConfigureHudLink(viewportOpenTexturesLink, "[ Open Embedded Textures ]", TexturesOpenButton_Click);
            ConfigureHudLink(viewportExportTexturesLink, "[ Save Embedded Textures ]", TexturesExportAllButton_Click);
            viewportTextureActions.Controls.Add(viewportAddTextureLink);
            viewportTextureActions.Controls.Add(viewportOpenTexturesLink);
            viewportTextureActions.Controls.Add(viewportExportTexturesLink);

            viewportAxisGizmo.Size = new Size(72, 72);
            viewportAxisGizmo.Visible = false;

            viewportStatsTimer.Interval = 250;
            viewportStatsTimer.Tick += (s, e) => UpdateViewportStats();
            viewportStatsTimer.Start();

            Controls.Add(viewportTextureActions);
            Controls.Add(viewportStatsLabel);
            Controls.Add(rightSidebarShell);
            Controls.Add(rightSidebarSplitter);
            Controls.Add(leftSidebar);
            Controls.Add(statusStrip);
            Controls.Add(toolbar);

            structureTreeView.AfterSelect += HierarchyTreeView_AfterSelect;
            structureTreeView.AfterCheck += HierarchyTreeView_AfterCheck;
            meshPanel.ListView.ItemSelectionChanged += MeshListView_ItemSelectionChanged;
            meshPanel.ListView.ItemChecked += MeshListView_ItemChecked;
            materialsPanel.ListView.ItemSelectionChanged += MaterialsListView_ItemSelectionChanged;
            texturesPanel.ListView.ItemSelectionChanged += TexturesListView_ItemSelectionChanged;
            texturesPanel.OpenButton.Click += TexturesOpenButton_Click;
            texturesPanel.PreviewButton.Click += TexturesPreviewButton_Click;
            texturesPanel.RefreshButton.Click += (s, e) => RefreshTextureDependencies();
            texturesPanel.UseExistingYtdButton.Click += TexturesUseExistingYtdButton_Click;
            texturesPanel.UseSelectedButton.Click += TexturesUseSelectedButton_Click;
            texturesPanel.AddDiffuseButton.Click += TexturesAddDiffuseButton_Click;
            texturesPanel.ClearDiffuseButton.Click += TexturesClearDiffuseButton_Click;
            texturesPanel.ExportAllButton.Click += TexturesExportAllButton_Click;

            textureExportMenu.Items.Add("Export all as PNG", null, (s, e) => ExportAllTextures("png"));
            textureExportMenu.Items.Add("Export all as DDS", null, (s, e) => ExportAllTextures("dds"));
            textureExportMenu.Renderer = new ToolStripProfessionalRenderer(new ModelViewerContextColorTable());

            lightingPanel.ManualSunCheckBox.CheckedChanged += LightingPanel_Changed;
            lightingPanel.AzimuthTrackBar.Scroll += LightingPanel_Changed;
            lightingPanel.ElevationTrackBar.Scroll += LightingPanel_Changed;
            lightingPanel.TimeOfDayTrackBar.Scroll += LightingPanel_Changed;
            lightingPanel.DawnButton.Click += (s, e) => ApplyLightingPreset(true, 96, 12, 6.5f);
            lightingPanel.NoonButton.Click += (s, e) => ApplyLightingPreset(false, 180, 62, 12.0f);
            lightingPanel.SunsetButton.Click += (s, e) => ApplyLightingPreset(true, 255, 10, 19.0f);
            lightingPanel.StudioButton.Click += (s, e) => ApplyLightingPreset(true, 309, 37, 12.0f);

            Resize += (s, e) => PositionViewportOverlay();
            Shown += (s, e) => PositionViewportOverlay();
            rightSidebarShell.SizeChanged += (s, e) => PositionViewportOverlay();

            SelectInspectorPanel(texturesInspectorButton, texturesPanel);
            ApplyRightSidebarState();
        }

        protected override bool ProcessCmdKey(ref System.Windows.Forms.Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape)
            {
                Close();
                return true;
            }

            if ((keyData & Keys.KeyCode) == Keys.F)
            {
                rendererHost.ToggleEdgedFaces();
                UpdateStatus();
                return true;
            }

            return base.ProcessCmdKey(ref msg, keyData);
        }

        private void ConfigureSidebarActionButton(Button button, string text, string iconFileName = null)
        {
            button.Text = text;
            button.Height = 28;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            button.BackColor = leftSidebar.BackColor;
            button.ForeColor = Color.FromArgb(28, 28, 28);
            button.Font = new Font("Segoe UI", 10F, FontStyle.Regular);
            button.Cursor = Cursors.Hand;
            button.Image?.Dispose();
            button.Image = null;
            button.ImageAlign = ContentAlignment.MiddleLeft;
            button.TextImageRelation = TextImageRelation.ImageBeforeText;
            button.Padding = new Padding(8, 0, 8, 0);

            if (!string.IsNullOrWhiteSpace(iconFileName))
            {
                var fullPath = ResolveModelViewerIconPath(iconFileName);
                if (File.Exists(fullPath))
                {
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
            }
        }

        private static string ResolveModelViewerIconPath(string iconFileName)
        {
            if (string.IsNullOrWhiteSpace(iconFileName))
            {
                return null;
            }

            return PathUtil.GetFilePath(Path.Combine("icons", iconFileName));
        }

        private void ConfigureHudLink(LinkLabel link, string text, EventHandler click)
        {
            link.AutoSize = true;
            link.Text = text;
            link.BackColor = Color.Transparent;
            link.LinkColor = Color.FromArgb(214, 214, 214);
            link.ActiveLinkColor = Color.White;
            link.VisitedLinkColor = link.LinkColor;
            link.Font = new Font("Consolas", 10F, FontStyle.Regular);
            link.LinkBehavior = LinkBehavior.HoverUnderline;
            link.Margin = new Padding(0, 0, 10, 0);
            if (click != null)
            {
                link.Click += click;
            }
        }

        private void ConfigureHudModeLink(LinkLabel link, string text, EventHandler click)
        {
            ConfigureHudLink(link, text, click);
            link.Margin = new Padding(0);
            link.Font = new Font("Consolas", 10.5F, FontStyle.Regular);
        }

        private Label CreateHudSeparatorLabel(string text)
        {
            return new Label
            {
                AutoSize = true,
                Text = " " + text + " ",
                ForeColor = Color.FromArgb(148, 148, 148),
                BackColor = Color.Transparent,
                Font = new Font("Consolas", 10.5F, FontStyle.Regular),
                Margin = new Padding(0)
            };
        }

        private void SetAllNodesVisible(bool visible)
        {
            if (Session == null) return;

            syncingTreeChecks = true;
            try
            {
                SetAllNodesVisible(structureTreeView.Nodes, visible);
            }
            finally
            {
                syncingTreeChecks = false;
            }

            rendererHost.ApplyVisibilityFromSession();
            PopulateMeshes();
            UpdateStatus();
        }

        private void SetAllNodesVisible(TreeNodeCollection nodes, bool visible)
        {
            foreach (TreeNode treeNode in nodes)
            {
                treeNode.Checked = visible;
                if (treeNode.Tag is ModelViewerNode modelNode)
                {
                    modelNode.Visible = visible;
                }
                SetAllNodesVisible(treeNode.Nodes, visible);
            }

            if (Session?.Meshes != null)
            {
                foreach (var mesh in Session.Meshes)
                {
                    mesh.Visible = visible;
                }
            }
        }

        private void ApplySingleSelectionVisibility(TreeNode selectedNode)
        {
            if (Session == null || selectedNode == null) return;

            syncingTreeChecks = true;
            try
            {
                SetAllNodesVisible(structureTreeView.Nodes, false);
                var current = selectedNode;
                while (current != null)
                {
                    current.Checked = true;
                    if (current.Tag is ModelViewerNode modelNode)
                    {
                        modelNode.Visible = true;
                    }
                    current = current.Parent;
                }

                EnableChildNodes(selectedNode);
            }
            finally
            {
                syncingTreeChecks = false;
            }

            rendererHost.ApplyVisibilityFromSession();
            PopulateMeshes();
            UpdateStatus();
        }

        private void EnableChildNodes(TreeNode treeNode)
        {
            foreach (TreeNode child in treeNode.Nodes)
            {
                child.Checked = true;
                if (child.Tag is ModelViewerNode modelNode)
                {
                    modelNode.Visible = true;
                }
                EnableChildNodes(child);
            }

            var selectedModelNode = treeNode.Tag as ModelViewerNode;
            if (selectedModelNode?.Source is DrawableModel drawableModel && Session?.Meshes != null)
            {
                foreach (var mesh in Session.Meshes.Where(m => ReferenceEquals(m.Model, drawableModel)))
                {
                    mesh.Visible = true;
                }
            }
            else if (selectedModelNode?.Source is DrawableGeometry drawableGeometry && Session?.Meshes != null)
            {
                foreach (var mesh in Session.Meshes.Where(m => ReferenceEquals(m.Geometry, drawableGeometry)))
                {
                    mesh.Visible = true;
                }
            }
        }

        private void SetOverlayMode(ViewportOverlayMode mode)
        {
            activeOverlayMode = mode;
            geometryModeLink.LinkColor = mode == ViewportOverlayMode.Geometry ? Color.FromArgb(247, 206, 70) : Color.FromArgb(148, 148, 148);
            boundsModeLink.LinkColor = mode == ViewportOverlayMode.Bounds ? Color.FromArgb(247, 206, 70) : Color.FromArgb(148, 148, 148);
            skeletonModeLink.LinkColor = mode == ViewportOverlayMode.Skeleton ? Color.FromArgb(247, 206, 70) : Color.FromArgb(148, 148, 148);
            geometryModeLink.VisitedLinkColor = geometryModeLink.LinkColor;
            boundsModeLink.VisitedLinkColor = boundsModeLink.LinkColor;
            skeletonModeLink.VisitedLinkColor = skeletonModeLink.LinkColor;

            switch (mode)
            {
                case ViewportOverlayMode.Bounds:
                    rendererHost.SetRenderOptions(false, true, false, true);
                    break;
                case ViewportOverlayMode.Skeleton:
                    rendererHost.SetRenderOptions(true, false, true, true);
                    break;
                default:
                    rendererHost.SetRenderOptions(true, false, false, true);
                    break;
            }

            UpdateStatus();
        }

        private void ViewportMoreInfoLink_Click(object sender, EventArgs e)
        {
            var diagnostics = Session?.Diagnostics?.Items?.Count > 0
                ? string.Join(Environment.NewLine, Session.Diagnostics.Items)
                : "No additional diagnostics.";
            MessageBox.Show(this, diagnostics, "Model details", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void ViewportHelpLink_Click(object sender, EventArgs e)
        {
            var help = "Camera controls:\n- Left mouse: orbit\n- Middle mouse: pan\n- Mouse wheel: zoom\n\nModes:\n- F: edged faces\n- Geometry: model geometry\n- Bounds: collision/bounds\n- Skeleton: geometry + skeleton\n\nUse the left panel to toggle model parts.";
            MessageBox.Show(this, help, "Model Viewer help", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void PositionViewportOverlay()
        {
            var viewportBounds = GetViewportBounds();
            viewportStatsLabel.Location = new Point(viewportBounds.Left + 12, viewportBounds.Top + 10);
            viewportTextureActions.Location = new Point(viewportBounds.Right - viewportTextureActions.PreferredSize.Width - 14, viewportBounds.Bottom - viewportTextureActions.PreferredSize.Height - 10);

            viewportStatsLabel.BringToFront();
            viewportTextureActions.BringToFront();
        }

        private void PopulateUi()
        {
            var totalSw = Stopwatch.StartNew();
            var sw = Stopwatch.StartNew();
            PopulateHierarchy();
            sw.Stop();
            logInfo?.Invoke("PopulateUi.PopulateHierarchy: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            PopulateMeshes();
            sw.Stop();
            logInfo?.Invoke("PopulateUi.PopulateMeshes: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            PopulateInspectorPanelsIfNeeded(force: !rightSidebarCollapsed);
            sw.Stop();
            logInfo?.Invoke("PopulateUi.PopulateInspectorPanelsIfNeeded: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            propertiesPanel.PropertyGrid.SelectedObject = Session?.Selection?.PropertiesObject ?? Session?.SourceFile;
            UpdateViewportStats();
            PositionViewportOverlay();
            sw.Stop();
            logInfo?.Invoke("PopulateUi.Properties+Viewport: " + sw.ElapsedMilliseconds.ToString() + " ms");
            totalSw.Stop();
            logInfo?.Invoke("PopulateUi total: " + totalSw.ElapsedMilliseconds.ToString() + " ms");
        }

        private void PopulateInspectorPanelsIfNeeded(bool force = false)
        {
            if (!force && (rightSidebarCollapsed || !inspectorDataDirty))
            {
                return;
            }

            PopulateMaterials();
            PopulateTextures();
            PopulateDiagnostics();
            inspectorDataDirty = false;
        }

        private void PopulateHierarchy()
        {
            syncingTreeChecks = true;
            structureTreeView.BeginUpdate();
            try
            {
                structureTreeView.Nodes.Clear();
                if (Session == null) return;

                foreach (var root in Session.RootNodes)
                {
                    structureTreeView.Nodes.Add(CreateTreeNode(root));
                }
                if (structureTreeView.Nodes.Count > 0)
                {
                    foreach (TreeNode root in structureTreeView.Nodes)
                    {
                        root.Expand();
                    }
                    structureTreeView.SelectedNode = structureTreeView.Nodes[0];
                }
            }
            finally
            {
                structureTreeView.EndUpdate();
                syncingTreeChecks = false;
            }
        }

        private TreeNode CreateTreeNode(ModelViewerNode node)
        {
            var treeNode = new TreeNode(node.DisplayName)
            {
                Tag = node,
                Checked = node.Visible,
                ToolTipText = node.Details
            };
            foreach (var child in node.Children)
            {
                treeNode.Nodes.Add(CreateTreeNode(child));
            }
            return treeNode;
        }

        private void PopulateMeshes()
        {
            syncingMeshChecks = true;
            try
            {
                meshPanel.ListView.Items.Clear();
                if (Session == null) return;
                foreach (var mesh in Session.Meshes)
                {
                    var item = new ListViewItem(mesh.DisplayName)
                    {
                        Tag = mesh,
                        Checked = mesh.Visible
                    };
                    item.SubItems.Add(mesh.LodName);
                    item.SubItems.Add(mesh.VerticesCount.ToString());
                    item.SubItems.Add(mesh.TrianglesCount.ToString());
                    item.SubItems.Add(mesh.MaterialName ?? string.Empty);
                    meshPanel.ListView.Items.Add(item);
                }
            }
            finally
            {
                syncingMeshChecks = false;
            }
        }

        private void PopulateMaterials()
        {
            materialsPanel.ListView.Items.Clear();
            if (Session == null) return;
            foreach (var material in Session.Materials)
            {
                var item = new ListViewItem(material.DisplayName) { Tag = material };
                item.SubItems.Add(material.ShaderName ?? string.Empty);
                item.SubItems.Add(material.TextureReferences.Count.ToString());
                materialsPanel.ListView.Items.Add(item);
            }
        }

        private void PopulateTextures()
        {
            texturesPanel.ListView.Items.Clear();
            if (Session == null) return;
            var resolvedCount = Session.Textures.Count(texture => texture.ResolvedTexture != null);
            var missingCount = Session.Textures.Count(texture => texture.ResolvedTexture == null || string.Equals(texture.Status, "Missing", StringComparison.OrdinalIgnoreCase));
            logInfo?.Invoke("PopulateTextures: total=" + Session.Textures.Count.ToString() + " | resolved=" + resolvedCount.ToString() + " | missing=" + missingCount.ToString());
            foreach (var texture in Session.Textures)
            {
                var item = new ListViewItem(texture.DisplayName) { Tag = texture };
                item.SubItems.Add(texture.SourceName ?? string.Empty);
                item.SubItems.Add(texture.DimensionsText ?? "-");
                item.SubItems.Add(texture.Status ?? string.Empty);
                texturesPanel.ListView.Items.Add(item);
            }

            var hasDrawableContent = Session.EnumerateDrawables().Any();
            texturesPanel.OpenButton.Enabled = Session.TextureSets.Count > 0 || Session.Textures.Any(t => t.SourceYtd != null);
            texturesPanel.UseExistingYtdButton.Enabled = hasDrawableContent;
            texturesPanel.UseSelectedButton.Enabled = hasDrawableContent && Session.Textures.Any();
            texturesPanel.AddDiffuseButton.Enabled = hasDrawableContent;
            texturesPanel.ClearDiffuseButton.Enabled = hasDrawableContent && !string.IsNullOrEmpty(rendererHost.DiffuseOverrideName);
            texturesPanel.ExportAllButton.Enabled = Session.Textures.Any(t => t.ResolvedTexture != null);
            texturesPanel.DiffuseStatusLabel.Text = rendererHost.DiffuseOverrideName ?? DiffuseHelpText;
            UpdateTextureInspector(texturesPanel.IsPreviewVisible ? Session.Textures.FirstOrDefault() : null);
            inspectorDataDirty = false;
        }

        private void PopulateDiagnostics()
        {
            diagnosticsPanel.ListBox.Items.Clear();
            if (Session == null) return;
            if (Session.Diagnostics.Items.Count == 0)
            {
                diagnosticsPanel.ListBox.Items.Add("No dependency warnings.");
                return;
            }

            foreach (var item in Session.Diagnostics.Items)
            {
                diagnosticsPanel.ListBox.Items.Add(item);
            }
        }

        private void HierarchyTreeView_AfterSelect(object sender, TreeViewEventArgs e)
        {
            var node = e.Node?.Tag as ModelViewerNode;
            var selection = selectionController.SelectNode(node);
            propertiesPanel.PropertyGrid.SelectedObject = selection.PropertiesObject;
            UpdateStatus();
        }

        private void HierarchyTreeView_AfterCheck(object sender, TreeViewEventArgs e)
        {
            if (syncingTreeChecks) return;
            var node = e.Node?.Tag as ModelViewerNode;
            if (node == null) return;

            syncingTreeChecks = true;
            try
            {
                UpdateNodeVisibility(node, e.Node, e.Node.Checked);
                rendererHost.ApplyVisibilityFromSession();
                PopulateMeshes();
            }
            finally
            {
                syncingTreeChecks = false;
            }
        }

        private void UpdateNodeVisibility(ModelViewerNode modelNode, TreeNode treeNode, bool visible)
        {
            modelNode.Visible = visible;

            if (modelNode.Source is DrawableModel drawableModel)
            {
                foreach (var mesh in Session.Meshes.Where(m => ReferenceEquals(m.Model, drawableModel)))
                {
                    mesh.Visible = visible;
                }
            }
            else if (modelNode.Source is DrawableGeometry geometry)
            {
                foreach (var mesh in Session.Meshes.Where(m => ReferenceEquals(m.Geometry, geometry)))
                {
                    mesh.Visible = visible;
                }
            }

            foreach (TreeNode childTreeNode in treeNode.Nodes)
            {
                var child = childTreeNode.Tag as ModelViewerNode;
                childTreeNode.Checked = visible;
                if (child != null)
                {
                    UpdateNodeVisibility(child, childTreeNode, visible);
                }
            }
        }

        private void MeshListView_ItemSelectionChanged(object sender, ListViewItemSelectionChangedEventArgs e)
        {
            if (!e.IsSelected) return;
            var mesh = e.Item.Tag as ModelViewerMeshItem;
            var selection = selectionController.SelectMesh(mesh);
            propertiesPanel.PropertyGrid.SelectedObject = selection.PropertiesObject;
            UpdateStatus();
        }

        private void MeshListView_ItemChecked(object sender, ItemCheckedEventArgs e)
        {
            if (syncingMeshChecks) return;
            var mesh = e.Item.Tag as ModelViewerMeshItem;
            if (mesh == null) return;

            mesh.Visible = e.Item.Checked;
            var node = Session.TraverseNodes().FirstOrDefault(n => n.Key == mesh.Key);
            if (node != null) node.Visible = mesh.Visible;

            rendererHost.ApplyVisibilityFromSession();
            SyncTreeChecksFromMesh();
            UpdateStatus();
        }

        private void SyncTreeChecksFromMesh()
        {
            syncingTreeChecks = true;
            try
            {
                foreach (TreeNode root in structureTreeView.Nodes)
                {
                    SyncTreeChecks(root);
                }
            }
            finally
            {
                syncingTreeChecks = false;
            }
        }

        private void SyncTreeChecks(TreeNode treeNode)
        {
            var node = treeNode.Tag as ModelViewerNode;
            if (node != null)
            {
                treeNode.Checked = node.Visible;
            }
            foreach (TreeNode child in treeNode.Nodes)
            {
                SyncTreeChecks(child);
            }
        }

        private void MaterialsListView_ItemSelectionChanged(object sender, ListViewItemSelectionChangedEventArgs e)
        {
            if (!e.IsSelected) return;
            var material = e.Item.Tag as ModelViewerMaterialItem;
            var selection = selectionController.SelectMaterial(material);
            propertiesPanel.PropertyGrid.SelectedObject = selection.PropertiesObject;
            UpdateStatus();
        }

        private void TexturesListView_ItemSelectionChanged(object sender, ListViewItemSelectionChangedEventArgs e)
        {
            if (!e.IsSelected) return;
            var texture = e.Item.Tag as ModelViewerTextureItem;
            var selection = selectionController.SelectTexture(texture);
            propertiesPanel.PropertyGrid.SelectedObject = selection.PropertiesObject;
            if (texturesPanel.IsPreviewVisible)
            {
                UpdateTextureInspector(texture);
            }
            UpdateStatus();
        }

        private void TexturesPreviewButton_Click(object sender, EventArgs e)
        {
            var nextVisibleState = !texturesPanel.IsPreviewVisible;
            texturesPanel.SetPreviewVisible(nextVisibleState);
            var selected = nextVisibleState && texturesPanel.ListView.SelectedItems.Count > 0
                ? texturesPanel.ListView.SelectedItems[0].Tag as ModelViewerTextureItem
                : null;
            UpdateTextureInspector(selected);
        }

        private void TexturesExportAllButton_Click(object sender, EventArgs e)
        {
            var sourceControl = sender as Control;
            if (sourceControl != null)
            {
                textureExportMenu.Show(sourceControl, new Point(0, sourceControl.Height));
            }
            else
            {
                textureExportMenu.Show(this, PointToClient(Cursor.Position));
            }
        }

        private void TexturesOpenButton_Click(object sender, EventArgs e)
        {
            var selected = texturesPanel.ListView.SelectedItems.Count > 0 ? texturesPanel.ListView.SelectedItems[0].Tag as ModelViewerTextureItem : null;
            var set = selected != null
                ? Session.TextureSets.FirstOrDefault(t => ReferenceEquals(t.TextureDictionary, selected.SourceDictionary))
                : Session.TextureSets.FirstOrDefault();

            if (set?.TextureDictionary != null)
            {
                var ytdForm = new Forms.YtdForm(exploreForm, this);
                ytdForm.LoadYtd(set.YtdFile ?? new YtdFile
                {
                    Name = set.DisplayName,
                    TextureDict = set.TextureDictionary,
                    Loaded = true
                });
                FormPositioning.ShowCentered(ytdForm, this);
                return;
            }

            if (selected?.SourceYtd != null)
            {
                var ytdForm = new Forms.YtdForm(exploreForm, this);
                ytdForm.LoadYtd(selected.SourceYtd);
                FormPositioning.ShowCentered(ytdForm, this);
            }
        }

        private void TexturesUseSelectedButton_Click(object sender, EventArgs e)
        {
            var selected = texturesPanel.ListView.SelectedItems.Count > 0 ? texturesPanel.ListView.SelectedItems[0].Tag as ModelViewerTextureItem : null;
            if (selected?.ResolvedTexture == null) return;

            selectedExistingYtdIdentifier = null;
            suppressAutomaticExistingYtd = true;
            rendererHost.SetDiffuseOverride(selected.ResolvedTexture, selected.DisplayName + " (" + selected.SourceName + ")");
            PopulateTextures();
            UpdateStatus();
        }

        private void TexturesUseExistingYtdButton_Click(object sender, EventArgs e)
        {
            if (Session == null || !Session.EnumerateDrawables().Any()) return;

            var candidates = Session.ExistingYtdCandidates;
            if (candidates.Count == 0)
            {
                MessageBox.Show(this, "No matching sibling YTD files were found for this model variant.", "Model Viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var selectedCandidate = ModelViewerTextureImport.PickExistingYtd(this, candidates);
            if (selectedCandidate == null)
            {
                return;
            }

            selectedExistingYtdIdentifier = selectedCandidate.Identifier;
            suppressAutomaticExistingYtd = false;
            if (!TryApplyExistingYtd(selectedCandidate))
            {
                MessageBox.Show(this, "The selected YTD does not contain a usable diffuse texture.", "Model Viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void TexturesAddDiffuseButton_Click(object sender, EventArgs e)
        {
            try
            {
                if (Session?.ExistingYtdCandidates.Count > 0)
                {
                    ModelViewerExistingYtdCandidate selectedCandidate;
                    bool externalFile;
                    if (!ModelViewerTextureImport.TryPickExistingYtdOrExternal(this, Session.ExistingYtdCandidates, out selectedCandidate, out externalFile))
                    {
                        return;
                    }

            if (!externalFile)
            {
                selectedExistingYtdIdentifier = selectedCandidate.Identifier;
                suppressAutomaticExistingYtd = false;
                logInfo?.Invoke("Add Texture selected existing YTD: " + (selectedCandidate.DisplayName ?? selectedCandidate.Identifier ?? "(unknown)"));
                if (!TryApplyExistingYtd(selectedCandidate))
                {
                    MessageBox.Show(this, "The selected YTD does not contain a usable diffuse texture.", "Model Viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                        }
                        return;
                    }
                }

                Texture importedTexture;
                string sourceLabel;
                if (!ModelViewerTextureImport.TryImportDiffuse(this, out importedTexture, out sourceLabel))
                {
                    return;
                }

                selectedExistingYtdIdentifier = null;
                suppressAutomaticExistingYtd = true;
                logInfo?.Invoke("Add Texture selected external texture: " + sourceLabel);
                rendererHost.SetDiffuseOverride(importedTexture, sourceLabel);
                PopulateTextures();
                UpdateStatus();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Unable to import diffuse texture.\n" + ex.Message, "Model Viewer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void TexturesClearDiffuseButton_Click(object sender, EventArgs e)
        {
            selectedExistingYtdIdentifier = null;
            suppressAutomaticExistingYtd = true;
            rendererHost.ClearDiffuseOverride();
            PopulateTextures();
            UpdateStatus();
        }

        private void UpdateTextureInspector(ModelViewerTextureItem texture)
        {
            if (!texturesPanel.IsPreviewVisible)
            {
                texture = null;
            }

            var textureBitmap = texture?.ResolvedTexture != null
                ? ModelViewerTexturePreview.CreateBitmap(texture.ResolvedTexture)
                : null;

            var previousImage = texturesPanel.PreviewBox.Image;
            texturesPanel.PreviewBox.Image = textureBitmap;
            if (previousImage != null && !ReferenceEquals(previousImage, textureBitmap))
            {
                previousImage.Dispose();
            }

            texturesPanel.PreviewBox.Visible = textureBitmap != null;
            texturesPanel.PreviewPlaceholderLabel.Visible = textureBitmap == null;
            texturesPanel.PreviewPlaceholderLabel.Text = texture == null
                ? "Select a texture to preview"
                : (texture.Status == "Missing" ? "Texture is missing and could not be resolved" : "Preview unavailable");
        }

        private void ExportAllTextures(string format)
        {
            if (Session == null) return;

            var defaultExportFolder = GetDefaultExportFolder();
            using (var folderDialog = new FolderBrowserDialog())
            {
                folderDialog.Description = "Select folder for " + format.ToUpperInvariant() + " texture export";
                folderDialog.SelectedPath = defaultExportFolder;
                folderDialog.ShowNewFolderButton = true;

                if (folderDialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(folderDialog.SelectedPath))
                {
                    return;
                }

                var exported = 0;
                var skipped = new List<string>();
                foreach (var texture in Session.Textures.Where(t => t.ResolvedTexture != null))
                {
                    var safeName = SanitizeTextureFileName(texture.DisplayName);
                    var targetPath = Path.Combine(folderDialog.SelectedPath, safeName + "." + format);
                    try
                    {
                        if (string.Equals(format, "dds", StringComparison.OrdinalIgnoreCase))
                        {
                            ModelViewerTexturePreview.SaveAsDds(texture.ResolvedTexture, targetPath);
                            exported++;
                        }
                        else
                        {
                            using (var bitmap = ModelViewerTexturePreview.CreateBitmap(texture.ResolvedTexture))
                            {
                                if (bitmap == null)
                                {
                                    skipped.Add(texture.DisplayName);
                                    continue;
                                }

                                bitmap.Save(targetPath, System.Drawing.Imaging.ImageFormat.Png);
                                exported++;
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        skipped.Add(texture.DisplayName);
                        exploreForm?.UpdateErrorLog("Model viewer export skipped texture '" + texture.DisplayName + "': " + ex.Message);
                    }
                }

                var message = exported > 0
                    ? ("Exported " + exported.ToString() + " textures to:\n" + folderDialog.SelectedPath)
                    : "No resolved textures were available to export.";
                if (skipped.Count > 0)
                {
                    message += "\n\nSkipped " + skipped.Count.ToString() + " texture(s) with unsupported preview/export format.";
                }

                MessageBox.Show(this, message, "Model Viewer", MessageBoxButtons.OK, skipped.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
            }
        }

        private string GetDefaultExportFolder()
        {
            var entryPath = Session?.Entry?.Path;
            if (!string.IsNullOrWhiteSpace(entryPath))
            {
                try
                {
                    if (Path.IsPathRooted(entryPath))
                    {
                        var entryDirectory = Path.GetDirectoryName(entryPath);
                        if (!string.IsNullOrWhiteSpace(entryDirectory))
                        {
                            return entryDirectory;
                        }
                    }
                }
                catch
                {
                }
            }

            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        private void LightingPanel_Changed(object sender, EventArgs e)
        {
            if (syncingLightingControls) return;

            rendererHost.SetManualSun(lightingPanel.ManualSunCheckBox.Checked);
            rendererHost.SetSunAngles(lightingPanel.AzimuthTrackBar.Value, lightingPanel.ElevationTrackBar.Value);
            rendererHost.SetTimeOfDay(lightingPanel.TimeOfDayTrackBar.Value / 60.0f);
            UpdateLightingValueLabels();
            UpdateStatus();
        }

        private void ApplyLightingPreset(bool manualSun, int azimuth, int elevation, float timeOfDay)
        {
            syncingLightingControls = true;
            try
            {
                lightingPanel.ManualSunCheckBox.Checked = manualSun;
                lightingPanel.AzimuthTrackBar.Value = ClampTrackValue(lightingPanel.AzimuthTrackBar, azimuth);
                lightingPanel.ElevationTrackBar.Value = ClampTrackValue(lightingPanel.ElevationTrackBar, elevation);
                lightingPanel.TimeOfDayTrackBar.Value = ClampTrackValue(lightingPanel.TimeOfDayTrackBar, (int)(timeOfDay * 60.0f));
            }
            finally
            {
                syncingLightingControls = false;
            }

            LightingPanel_Changed(this, EventArgs.Empty);
        }

        private void SyncLightingControlsFromRenderer()
        {
            syncingLightingControls = true;
            try
            {
                lightingPanel.ManualSunCheckBox.Checked = rendererHost.ManualSunEnabled;
                lightingPanel.AzimuthTrackBar.Value = ClampTrackValue(lightingPanel.AzimuthTrackBar, (int)Math.Round(rendererHost.SunAzimuthDegrees));
                lightingPanel.ElevationTrackBar.Value = ClampTrackValue(lightingPanel.ElevationTrackBar, (int)Math.Round(rendererHost.SunElevationDegrees));
                lightingPanel.TimeOfDayTrackBar.Value = ClampTrackValue(lightingPanel.TimeOfDayTrackBar, (int)Math.Round(rendererHost.TimeOfDayHours * 60.0f));
                UpdateLightingValueLabels();
            }
            finally
            {
                syncingLightingControls = false;
            }
        }

        private void UpdateLightingValueLabels()
        {
            lightingPanel.AzimuthValueLabel.Text = lightingPanel.AzimuthTrackBar.Value + " deg";
            lightingPanel.ElevationValueLabel.Text = lightingPanel.ElevationTrackBar.Value + " deg";
            lightingPanel.TimeOfDayValueLabel.Text = FormatTimeOfDay(lightingPanel.TimeOfDayTrackBar.Value / 60.0f);
            lightingPanel.AzimuthTrackBar.Enabled = lightingPanel.ManualSunCheckBox.Checked;
            lightingPanel.ElevationTrackBar.Enabled = lightingPanel.ManualSunCheckBox.Checked;
            lightingPanel.TimeOfDayTrackBar.Enabled = !lightingPanel.ManualSunCheckBox.Checked;
        }

        private ToolStripButton CreateToolbarButton(string text, EventHandler click)
        {
            var button = new ToolStripButton(text)
            {
                DisplayStyle = ToolStripItemDisplayStyle.Text
            };
            button.Click += click;
            return button;
        }

        private void ConfigureInspectorTabButton(ModelViewerButton button, string text, Control panel)
        {
            button.Text = text;
            button.Width = text == "Materials" ? 96 : 76;
            button.Height = 28;
            button.Margin = new Padding(0, 0, 6, 0);
            button.AccentBorderColor = ModelViewerTheme.Separator;
            button.Click += (s, e) => SelectInspectorPanel(button, panel);
            ModelViewerTheme.ApplyButton(button, ModelViewerTheme.Separator);
        }

        private void AttachInspectorContent(Control panel)
        {
            panel.Dock = DockStyle.Fill;
            panel.Visible = false;
            inspectorsContentHost.Controls.Add(panel);
        }

        private void SelectInspectorPanel(ModelViewerButton selectedButton, Control selectedPanel)
        {
            foreach (Control control in inspectorsContentHost.Controls)
            {
                control.Visible = ReferenceEquals(control, selectedPanel);
            }

            texturesInspectorButton.IsSelected = ReferenceEquals(selectedButton, texturesInspectorButton);
            materialsInspectorButton.IsSelected = ReferenceEquals(selectedButton, materialsInspectorButton);
            lightInspectorButton.IsSelected = ReferenceEquals(selectedButton, lightInspectorButton);
            diagnosticsInspectorButton.IsSelected = ReferenceEquals(selectedButton, diagnosticsInspectorButton);

            selectedPanel?.BringToFront();
        }

        private void ToggleRightSidebar()
        {
            rightSidebarCollapsed = !rightSidebarCollapsed;
            ApplyRightSidebarState();
        }

        private void ApplyRightSidebarState()
        {
            if (rightSidebarCollapsed)
            {
                if (rightSidebarShell.Width > 80)
                {
                    rightSidebarExpandedWidth = rightSidebarShell.Width;
                }

                inspectorsHost.Visible = false;
                rightSidebarTitleLabel.Visible = false;
                rightSidebarShell.Width = 42;
                rightSidebarToggleButton.Text = ">";
                rightSidebarSplitter.Visible = false;
            }
            else
            {
                rightSidebarShell.Width = ClampRightSidebarWidth(rightSidebarExpandedWidth);
                inspectorsHost.Visible = true;
                rightSidebarTitleLabel.Visible = true;
                rightSidebarToggleButton.Text = "<";
                rightSidebarSplitter.Visible = true;
                PopulateInspectorPanelsIfNeeded(force: true);
            }

            PositionViewportOverlay();
            Invalidate();
        }

        private void RightSidebarSplitter_MouseDown(object sender, MouseEventArgs e)
        {
            if (rightSidebarCollapsed || e.Button != MouseButtons.Left) return;

            resizingRightSidebar = true;
            rightSidebarResizeOriginX = Control.MousePosition.X;
            rightSidebarResizeOriginWidth = rightSidebarShell.Width;
            rightSidebarSplitter.Capture = true;
        }

        private void RightSidebarSplitter_MouseMove(object sender, MouseEventArgs e)
        {
            if (!resizingRightSidebar || rightSidebarCollapsed) return;

            var delta = rightSidebarResizeOriginX - Control.MousePosition.X;
            var nextWidth = ClampRightSidebarWidth(rightSidebarResizeOriginWidth + delta);
            if (nextWidth == rightSidebarShell.Width) return;

            rightSidebarShell.Width = nextWidth;
            rightSidebarExpandedWidth = nextWidth;
            PositionViewportOverlay();
            Invalidate();
        }

        private void RightSidebarSplitter_MouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            FinishRightSidebarResize();
        }

        private void RightSidebarSplitter_MouseCaptureChanged(object sender, EventArgs e)
        {
            if (resizingRightSidebar && !rightSidebarSplitter.Capture)
            {
                FinishRightSidebarResize();
            }
        }

        private void FinishRightSidebarResize()
        {
            if (!resizingRightSidebar) return;

            resizingRightSidebar = false;
            rightSidebarSplitter.Capture = false;
            rightSidebarExpandedWidth = ClampRightSidebarWidth(rightSidebarShell.Width);
            rightSidebarShell.Width = rightSidebarExpandedWidth;
            PositionViewportOverlay();
            Invalidate();
        }

        private void RightSidebarSplitter_Paint(object sender, PaintEventArgs e)
        {
            var splitter = sender as Splitter;
            if (splitter == null) return;

            using (var brush = new SolidBrush(ModelViewerTheme.Separator))
            {
                var centerX = splitter.Width / 2;
                var startY = Math.Max(24, splitter.Height / 2 - 18);
                for (var i = 0; i < 5; i++)
                {
                    e.Graphics.FillRectangle(brush, centerX - 1, startY + (i * 8), 2, 4);
                }
            }
        }

        private int ClampRightSidebarWidth(int width)
        {
            var bounds = GetAvailableRightSidebarBounds();
            return Math.Max(bounds.Minimum, Math.Min(bounds.Maximum, width));
        }

        private (int Minimum, int Maximum) GetAvailableRightSidebarBounds()
        {
            var minimum = RightSidebarMinWidth;
            var maximum = Math.Min(
                RightSidebarMaxWidth,
                Math.Max(minimum, ClientSize.Width - leftSidebar.Width - 240));
            return (minimum, maximum);
        }

        private void PositionViewportStatsPanel()
        {
            PositionViewportOverlay();
        }

        private void UpdateViewportStatsLegacy()
        {
            if (viewportStatsLabel.IsDisposed) return;

            var fps = rendererHost.CurrentFps > 0.0f ? ((int)Math.Round(rendererHost.CurrentFps)).ToString() : "-";
            var visibleMeshes = Session?.Meshes?.Where(m => m.Visible).ToList();
            var triangles = visibleMeshes?.Sum(m => m.TrianglesCount) ?? 0;
            var vertices = visibleMeshes?.Sum(m => m.VerticesCount) ?? 0;

            viewportStatsLabel.Text =
                "FPS: " + fps
                + "\r\nПолигоны: " + triangles.ToString("N0")
                + "\r\nВертиксы: " + vertices.ToString("N0");

            viewportStatsLabel.Text =
                "FPS: " + fps
                + "\r\nПолигоны: " + triangles.ToString("N0")
                + "\r\nВертиксы: " + vertices.ToString("N0");
        }

        private static string SanitizeTextureFileName(string name)
        {
            var value = string.IsNullOrWhiteSpace(name) ? "texture" : name.Trim();
            foreach (var invalidChar in Path.GetInvalidFileNameChars())
            {
                value = value.Replace(invalidChar, '_');
            }
            return value;
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes <= 0) return "-";
            string[] suffixes = { "B", "KB", "MB", "GB" };
            double value = bytes;
            var suffixIndex = 0;
            while (value >= 1024.0 && suffixIndex < suffixes.Length - 1)
            {
                value /= 1024.0;
                suffixIndex++;
            }
            return value.ToString(value >= 10 ? "0" : "0.0") + " " + suffixes[suffixIndex];
        }

        private sealed class ModelViewerContextColorTable : ProfessionalColorTable
        {
            public override Color ToolStripGradientBegin => ModelViewerTheme.Card;
            public override Color ToolStripGradientMiddle => ModelViewerTheme.Card;
            public override Color ToolStripGradientEnd => ModelViewerTheme.Card;
            public override Color MenuItemSelected => ModelViewerTheme.AccentSoft;
            public override Color MenuItemSelectedGradientBegin => ModelViewerTheme.AccentSoft;
            public override Color MenuItemSelectedGradientEnd => ModelViewerTheme.AccentSoft;
            public override Color MenuBorder => ModelViewerTheme.Separator;
            public override Color ImageMarginGradientBegin => ModelViewerTheme.Card;
            public override Color ImageMarginGradientMiddle => ModelViewerTheme.Card;
            public override Color ImageMarginGradientEnd => ModelViewerTheme.Card;
        }

        private void UpdateViewportStats()
        {
            if (viewportStatsLabel.IsDisposed) return;

            var fps = rendererHost.CurrentFps > 0.0f ? rendererHost.CurrentFps.ToString("0.00") : "-";
            var visibleMeshes = Session?.Meshes?.Where(m => m.Visible).ToList();
            var triangles = visibleMeshes?.Sum(m => m.TrianglesCount) ?? 0;
            var vertices = visibleMeshes?.Sum(m => m.VerticesCount) ?? 0;

            viewportStatsLabel.Text = "FPS: " + fps
                + Environment.NewLine + "Polygons: " + triangles.ToString("N0")
                + Environment.NewLine + "Vertices: " + vertices.ToString("N0");
            PositionViewportOverlay();
        }

        private void UpdateStatus()
        {
            fileStatusLabel.Text = Session == null
                ? "No model loaded"
                : Session.FileName + "  " + Session.FileTypeName;

            selectionStatusLabel.Text = selectionController.CurrentSelection?.Summary ?? "Nothing selected";
            lightingStatusLabel.Text = rendererHost.ManualSunEnabled
                ? "Sun " + (int)Math.Round(rendererHost.SunAzimuthDegrees) + "/" + (int)Math.Round(rendererHost.SunElevationDegrees) + " deg"
                    + (string.IsNullOrEmpty(rendererHost.DiffuseOverrideName) ? string.Empty : "  Diffuse: " + rendererHost.DiffuseOverrideName)
                : "Time " + FormatTimeOfDay(rendererHost.TimeOfDayHours)
                    + (string.IsNullOrEmpty(rendererHost.DiffuseOverrideName) ? string.Empty : "  Diffuse: " + rendererHost.DiffuseOverrideName);

            statsStatusLabel.Text = Session == null
                ? string.Empty
                : Session.Meshes.Count + " meshes  "
                    + Session.Materials.Count + " materials  "
                    + Session.Textures.Count + " textures  "
                    + Session.LodCount + " LODs"
                    + (rendererHost.ShowWireframe ? "  Edges" : string.Empty);

            Text = (Session?.FileName ?? "Model Viewer") + " - Model Viewer - RPFExplorer by nightz";
            texturesPanel.DiffuseStatusLabel.Text = rendererHost.DiffuseOverrideName ?? DiffuseHelpText;
            texturesPanel.ClearDiffuseButton.Enabled = Session != null && Session.EnumerateDrawables().Any() && !string.IsNullOrEmpty(rendererHost.DiffuseOverrideName);

            viewportTextureActions.Visible = Session != null;
            PositionViewportOverlay();
        }

        private void ApplyExistingYtdPreference()
        {
            if (Session == null || !Session.EnumerateDrawables().Any())
            {
                return;
            }

            if (!string.IsNullOrEmpty(selectedExistingYtdIdentifier))
            {
                var selectedCandidate = FindExistingYtdCandidate(selectedExistingYtdIdentifier);
                if (selectedCandidate != null)
                {
                    TryApplyExistingYtd(selectedCandidate);
                    return;
                }

                selectedExistingYtdIdentifier = null;
            }

            if (suppressAutomaticExistingYtd)
            {
                return;
            }

            var defaultCandidate = Session.DefaultExistingYtd;
            if (defaultCandidate != null)
            {
                TryApplyExistingYtd(defaultCandidate);
            }
        }

        private bool TryApplyExistingYtd(ModelViewerExistingYtdCandidate candidate)
        {
            if (!sceneAdapter.TryResolveExistingYtdDiffuse(Session, candidate, out var texture, out var sourceLabel))
            {
                return false;
            }

            rendererHost.SetDiffuseOverride(texture, sourceLabel);
            PopulateTextures();
            UpdateStatus();
            return true;
        }

        private ModelViewerExistingYtdCandidate FindExistingYtdCandidate(string identifier)
        {
            if (Session == null || string.IsNullOrWhiteSpace(identifier))
            {
                return null;
            }

            return Session.ExistingYtdCandidates.FirstOrDefault(candidate =>
                string.Equals(candidate.Identifier, identifier, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.DisplayName, identifier, StringComparison.OrdinalIgnoreCase));
        }

        private static string GetSessionIdentity(ModelViewerSession session)
        {
            return session?.Entry?.Path ?? session?.FileName ?? string.Empty;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (IsViewportMouse(e.Location))
            {
                rendererHost.BeginMouseInteraction(e.Button, e.Location);
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left || e.Button == MouseButtons.Middle)
            {
                if (IsViewportMouse(e.Location))
                {
                    rendererHost.UpdateMouseInteraction(e.Location);
                }
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            rendererHost.EndMouseInteraction();
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (IsViewportMouse(e.Location))
            {
                rendererHost.Zoom(e.Delta);
            }
            base.OnMouseWheel(e);
        }

        private bool IsViewportMouse(Point point)
        {
            return GetViewportBounds().Contains(point);
        }

        private Rectangle GetViewportBounds()
        {
            var left = leftSidebar.Right;
            var right = ClientSize.Width;
            var top = 0;
            var bottom = ClientSize.Height;

            if (right < left)
            {
                right = left;
            }

            if (bottom < top)
            {
                bottom = top;
            }

            return Rectangle.FromLTRB(left, top, right, bottom);
        }

        private static int ClampTrackValue(TrackBar trackBar, int value)
        {
            return Math.Max(trackBar.Minimum, Math.Min(trackBar.Maximum, value));
        }

        private static string FormatTimeOfDay(float hour)
        {
            var normalized = hour;
            while (normalized >= 24.0f) normalized -= 24.0f;
            while (normalized < 0.0f) normalized += 24.0f;
            var wholeHours = (int)Math.Floor(normalized);
            var minutes = (int)Math.Round((normalized - wholeHours) * 60.0f);
            if (minutes >= 60)
            {
                wholeHours = (wholeHours + 1) % 24;
                minutes = 0;
            }
            return wholeHours.ToString("00") + ":" + minutes.ToString("00");
        }

        private sealed class AxisGizmoPanel : Panel
        {
            public AxisGizmoPanel()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);

                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                var origin = new Point(16, Height - 16);
                using (var xPen = new Pen(Color.FromArgb(220, 52, 52), 2F))
                using (var yPen = new Pen(Color.FromArgb(44, 196, 72), 2F))
                using (var zPen = new Pen(Color.FromArgb(72, 124, 255), 2F))
                using (var brushX = new SolidBrush(Color.FromArgb(220, 52, 52)))
                using (var brushY = new SolidBrush(Color.FromArgb(44, 196, 72)))
                using (var brushZ = new SolidBrush(Color.FromArgb(72, 124, 255)))
                using (var font = new Font("Consolas", 9F, FontStyle.Bold))
                {
                    e.Graphics.DrawLine(xPen, origin, new Point(origin.X + 18, origin.Y - 7));
                    e.Graphics.DrawLine(yPen, origin, new Point(origin.X - 18, origin.Y - 7));
                    e.Graphics.DrawLine(zPen, origin, new Point(origin.X, origin.Y - 24));
                    e.Graphics.FillEllipse(brushX, origin.X + 16, origin.Y - 9, 4, 4);
                    e.Graphics.FillEllipse(brushY, origin.X - 20, origin.Y - 9, 4, 4);
                    e.Graphics.FillEllipse(brushZ, origin.X - 2, origin.Y - 26, 4, 4);
                    e.Graphics.DrawString("x", font, brushX, origin.X + 22, origin.Y - 16);
                    e.Graphics.DrawString("y", font, brushY, origin.X - 22, origin.Y - 16);
                    e.Graphics.DrawString("z", font, brushZ, origin.X + 4, origin.Y - 34);
                }
            }
        }
    }
}
