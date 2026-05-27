using CodeWalker.GameFiles;
using CodeWalker.Rendering;
using CodeWalker.World;
using SharpDX;
using SharpDX.Direct3D11;
using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Threading;
using System.Windows.Forms;

namespace CodeWalker.ModelViewer
{
    public sealed class ModelViewerRendererHost
    {
        private readonly DXForm dxForm;
        private readonly GameFileCache gameFileCache;
        private readonly Action<string> logError;
        private readonly Action<string> logInfo;
        private readonly Stopwatch frameTimer = new Stopwatch();
        private readonly Entity cameraEntity = new Entity();
        private volatile bool renderingOpen;
        private System.Drawing.Point lastMousePoint;
        private MouseButtons activeMouseButton = MouseButtons.None;
        private Texture diffuseOverride;
        private string diffuseOverrideName;
        private bool manualSunEnabled = true;
        private float sunAzimuthDegrees = 309.0f;
        private float sunElevationDegrees = 37.0f;
        private float timeOfDayHours = 12.0f;
        private float currentFps;
        private bool showGeometry = true;
        private bool showGrid = true;
        private bool showEdgedFaces;
        private Vector3 orbitCenter = Vector3.Zero;
        private readonly List<VertexTypePC> gridLines = new List<VertexTypePC>(512);
        private readonly List<VertexTypePC> originAxisLines = new List<VertexTypePC>(4);
        private readonly List<VertexTypePC> edgeLines = new List<VertexTypePC>(8192);

        public Renderer Renderer { get; }
        public Camera Camera => Renderer.camera;
        public ModelViewerSession Session { get; private set; }
        public string DiffuseOverrideName => diffuseOverrideName;
        public bool ManualSunEnabled => manualSunEnabled;
        public float SunAzimuthDegrees => sunAzimuthDegrees;
        public float SunElevationDegrees => sunElevationDegrees;
        public float TimeOfDayHours => timeOfDayHours;
        public float CurrentFps => currentFps;
        public bool ShowGeometry => showGeometry;
        public bool ShowGrid => showGrid;
        public bool ShowWireframe => showEdgedFaces;

        public ModelViewerRendererHost(DXForm dxForm, GameFileCache gameFileCache, Action<string> logError, Action<string> logInfo = null)
        {
            this.dxForm = dxForm;
            this.gameFileCache = gameFileCache;
            this.logError = logError;
            this.logInfo = logInfo;

            Renderer = new Renderer(dxForm, gameFileCache);
            Renderer.controllightdir = true;
            Renderer.controltimeofday = false;
            Renderer.rendercollisionmeshes = false;
            Renderer.renderclouds = false;
            Renderer.rendermoon = false;
            Renderer.renderskeletons = false;
            Renderer.renderfragwindows = false;
            Renderer.SelectionFlagsTestAll = true;
        }

        public bool Init()
        {
            return Renderer.Init();
        }

        public void Start()
        {
            Renderer.Start();
        }

        public void AttachSession(ModelViewerSession session)
        {
            var totalSw = Stopwatch.StartNew();
            Session = session;
            Renderer.shaders.deferred = session?.HasLights ?? false;
            var sw = Stopwatch.StartNew();
            ApplyLightingState();
            sw.Stop();
            logInfo?.Invoke("Renderer.AttachSession.ApplyLightingState: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            FrameBounds(session?.DocumentBounds);
            sw.Stop();
            logInfo?.Invoke("Renderer.AttachSession.FrameBounds: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            ApplyVisibilityFromSession();
            sw.Stop();
            logInfo?.Invoke("Renderer.AttachSession.ApplyVisibilityFromSession: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            InvalidateSessionRenderables();
            sw.Stop();
            logInfo?.Invoke("Renderer.AttachSession.InvalidateSessionRenderables: " + sw.ElapsedMilliseconds.ToString() + " ms");
            totalSw.Stop();
            logInfo?.Invoke("Renderer.AttachSession total: " + totalSw.ElapsedMilliseconds.ToString() + " ms");
        }

        public void InitScene(Device device)
        {
            Renderer.DeviceCreated(device, dxForm.Form.ClientSize.Width, dxForm.Form.ClientSize.Height);
            Camera.FollowEntity = cameraEntity;
            Camera.FollowEntity.Position = Vector3.Zero;
            Camera.FollowEntity.Orientation = Quaternion.LookAtLH(Vector3.Zero, Vector3.Up, Vector3.ForwardLH);
            Camera.TargetRotation = new Vector3(0.5f * (float)Math.PI, 0.2f, 0.0f);
            Camera.CurrentRotation = Camera.TargetRotation;
            Camera.TargetDistance = 5.0f;
            Camera.CurrentDistance = 5.0f;
            Camera.ZoomSpeed = 1.0f;

            renderingOpen = true;
            new Thread(ContentThread) { IsBackground = true, Name = "ModelViewerContentThread" }.Start();
            frameTimer.Start();
        }

        public void CleanupScene()
        {
            renderingOpen = false;
            Renderer.DeviceDestroyed();
            frameTimer.Stop();
        }

        public void RenderScene(DeviceContext context)
        {
            if (Session == null) return;

            var elapsed = (float)frameTimer.Elapsed.TotalSeconds;
            frameTimer.Restart();
            if (elapsed > 0.0001f)
            {
                var instantFps = 1.0f / elapsed;
                currentFps = currentFps <= 0.0f ? instantFps : ((currentFps * 0.85f) + (instantFps * 0.15f));
            }

            if (!Monitor.TryEnter(Renderer.RenderSyncRoot, 10)) return;
            try
            {
                Renderer.Update(elapsed, 0, 0);
                Renderer.BeginRender(context);
                Renderer.RenderSkyAndClouds();
                RenderReferenceGrid();
                RenderCurrentSession();
                Renderer.RenderQueued();
                RenderEdgedFacesOverlay();
                Renderer.RenderFinalPass();
                Renderer.EndRender();
            }
            catch (Exception ex)
            {
                logError?.Invoke("Model viewer render failed: " + ex.Message);
            }
            finally
            {
                Monitor.Exit(Renderer.RenderSyncRoot);
            }
        }

        public void BuffersResized(int width, int height)
        {
            Renderer.BuffersResized(width, height);
        }

        public void ApplyVisibilityFromSession()
        {
            if (Session == null) return;

            lock (Renderer.RenderSyncRoot)
            {
                Renderer.SelectionDrawableDrawFlags.Clear();
                Renderer.SelectionModelDrawFlags.Clear();
                Renderer.SelectionGeometryDrawFlags.Clear();

                foreach (var root in Session.RootNodes)
                {
                    ApplyVisibility(root, root.Visible);
                }
            }
        }

        public void SetStandardView(string view)
        {
            switch ((view ?? string.Empty).ToLowerInvariant())
            {
                case "front":
                    Camera.TargetRotation = new Vector3((float)Math.PI, 0.0f, 0.0f);
                    break;
                case "side":
                    Camera.TargetRotation = new Vector3(0.5f * (float)Math.PI, 0.0f, 0.0f);
                    break;
                case "top":
                    Camera.TargetRotation = new Vector3((float)Math.PI, 1.3f, 0.0f);
                    break;
                default:
                    Camera.TargetRotation = new Vector3(0.5f * (float)Math.PI, 0.2f, 0.0f);
                    break;
            }
            Camera.CurrentRotation = Camera.TargetRotation;
        }

        public void SetManualSun(bool enabled)
        {
            manualSunEnabled = enabled;
            ApplyLightingState();
        }

        public void SetSunAngles(float azimuthDegrees, float elevationDegrees)
        {
            sunAzimuthDegrees = Clamp(azimuthDegrees, 0.0f, 360.0f);
            sunElevationDegrees = Clamp(elevationDegrees, -20.0f, 89.0f);
            ApplyLightingState();
        }

        public void SetTimeOfDay(float hour)
        {
            timeOfDayHours = Clamp(hour, 0.0f, 24.0f);
            ApplyLightingState();
        }

        public void SetDiffuseOverride(Texture texture, string sourceLabel)
        {
            diffuseOverride = texture;
            diffuseOverrideName = texture != null ? (sourceLabel ?? texture.Name ?? "Diffuse override") : null;
            logInfo?.Invoke("Diffuse override set: " + (diffuseOverrideName ?? "(none)")
                + (texture != null ? " | texture=" + (texture.Name ?? "(unnamed)") + " | size=" + texture.Width + "x" + texture.Height + " | format=" + texture.Format : string.Empty));
            InvalidateSessionRenderables();
        }

        public void ClearDiffuseOverride()
        {
            diffuseOverride = null;
            diffuseOverrideName = null;
            logInfo?.Invoke("Diffuse override cleared.");
            InvalidateSessionRenderables();
        }

        public void ResetCamera()
        {
            SetStandardView("default");
            FrameBounds(Session?.DocumentBounds);
        }

        public void FrameBounds(ModelViewerFocusBounds bounds)
        {
            if (bounds == null || !bounds.IsValid) return;
            orbitCenter = bounds.Center;
            cameraEntity.Position = orbitCenter;
            var distance = Math.Max(bounds.Radius * 2.7f, 0.25f);
            Camera.TargetDistance = distance;
            Camera.CurrentDistance = distance;
            Camera.UpdateProj = true;
        }

        public void BeginMouseInteraction(MouseButtons button, System.Drawing.Point point)
        {
            activeMouseButton = button;
            lastMousePoint = point;
        }

        public void UpdateMouseInteraction(System.Drawing.Point point)
        {
            var dx = point.X - lastMousePoint.X;
            var dy = point.Y - lastMousePoint.Y;
            lastMousePoint = point;

            if (activeMouseButton == MouseButtons.Left)
            {
                Camera.MouseRotate(dx, dy);
                SyncCameraRotationInstant();
                cameraEntity.Position = orbitCenter;
            }
            else if (activeMouseButton == MouseButtons.Middle)
            {
                PanCamera(dx, dy);
            }
        }

        public void EndMouseInteraction()
        {
            activeMouseButton = MouseButtons.None;
        }

        public void Zoom(int delta)
        {
            Camera.MouseZoom(delta);
            SyncCameraDistanceInstant();
        }

        public void SetRenderOptions(bool geometryVisible, bool boundsVisible, bool skeletonVisible, bool gridVisible)
        {
            showGeometry = geometryVisible;
            showGrid = gridVisible;
            Renderer.rendercollisionmeshes = boundsVisible;
            Renderer.renderskeletons = skeletonVisible;
        }

        public void ToggleEdgedFaces()
        {
            showEdgedFaces = !showEdgedFaces;
            logInfo?.Invoke("Model viewer edged faces: " + (showEdgedFaces ? "on" : "off"));
        }

        private void PanCamera(int dx, int dy)
        {
            var scale = Math.Max(Camera.CurrentDistance, 1.0f) * 0.0025f;
            var delta = new Vector3(-dx * scale, dy * scale, 0.0f);
            var worldDelta = Camera.ViewInvQuaternion.Multiply(delta);
            orbitCenter += worldDelta;
            cameraEntity.Position = orbitCenter;
        }

        private void SyncCameraRotationInstant()
        {
            Camera.CurrentRotation = Camera.TargetRotation;
        }

        private void SyncCameraDistanceInstant()
        {
            Camera.CurrentDistance = Camera.TargetDistance;
            Camera.OrthographicSize = Camera.OrthographicTargetSize;
        }

        private void ApplyLightingState()
        {
            Renderer.controllightdir = manualSunEnabled;
            Renderer.controltimeofday = false;

            if (manualSunEnabled)
            {
                Renderer.lightdirx = MathUtil.DegreesToRadians(sunAzimuthDegrees);
                Renderer.lightdiry = MathUtil.DegreesToRadians(sunElevationDegrees);
            }
            else
            {
                Renderer.SetTimeOfDay(timeOfDayHours);
            }
        }

        private void InvalidateSessionRenderables()
        {
            if (Session == null) return;

            var invalidatedCount = 0;
            lock (Renderer.RenderSyncRoot)
            {
                foreach (var drawable in Session.EnumerateDrawables())
                {
                    Renderer.RenderableCache.Invalidate(drawable);
                    invalidatedCount++;
                }
            }

            logInfo?.Invoke("Renderer.InvalidateSessionRenderables: drawables=" + invalidatedCount.ToString());
        }

        private void ApplyVisibility(ModelViewerNode node, bool inheritedVisible)
        {
            var visible = inheritedVisible && node.Visible;

            if (node.Source is DrawableModel model && !visible)
            {
                Renderer.SelectionModelDrawFlags[model] = false;
            }
            else if (node.Source is DrawableGeometry geometry && !visible)
            {
                Renderer.SelectionGeometryDrawFlags[geometry] = false;
            }

            foreach (var child in node.Children)
            {
                ApplyVisibility(child, visible);
            }
        }

        private void ContentThread()
        {
            while (renderingOpen && !dxForm.Form.IsDisposed)
            {
                var workPending = Renderer.ContentThreadProc();
                if (!workPending)
                {
                    Thread.Sleep(20);
                }
            }
        }

        private void RenderCurrentSession()
        {
            if (!showGeometry && Session.Kind != ModelViewerDocumentKind.Bounds && Session.Kind != ModelViewerDocumentKind.NavMesh)
            {
                return;
            }

            switch (Session.Kind)
            {
                case ModelViewerDocumentKind.Drawable:
                    if (Session.Ydr?.Drawable != null)
                    {
                        Renderer.RenderDrawable(Session.Ydr.Drawable, Session.PrimaryArchetype, null, Session.PrimaryHash, null, diffuseOverride, null);
                    }
                    break;
                case ModelViewerDocumentKind.DrawableDictionary:
                    if (Session.Ydd?.Dict != null)
                    {
                        foreach (var kvp in Session.Ydd.Dict)
                        {
                            Renderer.RenderDrawable(kvp.Value, gameFileCache?.GetArchetype(kvp.Key), null, Session.Ydd.RpfFileEntry?.ShortNameHash ?? kvp.Key, null, diffuseOverride, null);
                        }
                    }
                    break;
                case ModelViewerDocumentKind.Fragment:
                    if (Session.Yft?.Fragment != null)
                    {
                        Renderer.RenderFragment(Session.PrimaryArchetype, null, Session.Yft.Fragment, Session.PrimaryHash, null, diffuseOverride);
                    }
                    break;
                case ModelViewerDocumentKind.Bounds:
                    if (Session.Ybn?.Bounds != null)
                    {
                        Renderer.RenderCollisionMesh(Session.Ybn.Bounds, null);
                    }
                    break;
                case ModelViewerDocumentKind.Particles:
                    if (Session.Ypt?.DrawableDict != null)
                    {
                        foreach (var kvp in Session.Ypt.DrawableDict)
                        {
                            Renderer.RenderDrawable(kvp.Value, gameFileCache?.GetArchetype(kvp.Key), null, kvp.Key, null, diffuseOverride, null);
                        }
                    }
                    break;
                case ModelViewerDocumentKind.NavMesh:
                    if (Session.Ynv != null)
                    {
                        Renderer.RenderNavMesh(Session.Ynv);
                    }
                    break;
            }
        }

        private void RenderEdgedFacesOverlay()
        {
            if (!showEdgedFaces || Renderer.shaders == null) return;
            if (!showGeometry && Session.Kind != ModelViewerDocumentKind.Bounds && Session.Kind != ModelViewerDocumentKind.NavMesh) return;

            BuildDrawableEdgeLines();
            if (edgeLines.Count > 0)
            {
                Renderer.RenderLines(edgeLines, DepthStencilMode.DisableWrite);
            }
        }

        private void BuildDrawableEdgeLines()
        {
            edgeLines.Clear();
            if (Session?.Meshes == null) return;

            var edgeColor = (uint)new Color4(0.0f, 0.0f, 0.0f, 1.0f).ToRgba();
            foreach (var mesh in Session.Meshes)
            {
                if (mesh == null || !mesh.Visible) continue;
                if (mesh.Model != null && Renderer.SelectionModelDrawFlags.ContainsKey(mesh.Model)) continue;
                if (mesh.Geometry != null && Renderer.SelectionGeometryDrawFlags.ContainsKey(mesh.Geometry)) continue;

                AddGeometryEdges(mesh.Geometry, edgeColor);
            }
        }

        private void AddGeometryEdges(DrawableGeometry geometry, uint color)
        {
            if (geometry?.IndexBuffer?.Indices == null || geometry.VertexData == null) return;

            var indices = geometry.IndexBuffer.Indices;
            for (var i = 0; i + 2 < indices.Length; i += 3)
            {
                var p0 = geometry.VertexData.GetVector3(indices[i], 0);
                var p1 = geometry.VertexData.GetVector3(indices[i + 1], 0);
                var p2 = geometry.VertexData.GetVector3(indices[i + 2], 0);

                AddEdgeLine(p0, p1, color);
                AddEdgeLine(p1, p2, color);
                AddEdgeLine(p2, p0, color);
            }
        }

        private void AddEdgeLine(Vector3 p0, Vector3 p1, uint color)
        {
            edgeLines.Add(new VertexTypePC { Position = p0, Colour = color });
            edgeLines.Add(new VertexTypePC { Position = p1, Colour = color });
        }

        private void RenderReferenceGrid()
        {
            if (Session == null || !showGrid)
            {
                return;
            }

            var gridExtent = GetReferenceGridExtent();
            if (gridExtent <= 0.0f)
            {
                return;
            }

            var gridStep = GetReferenceGridStep(gridExtent);
            BuildReferenceGrid(gridExtent, gridStep);

            originAxisLines.Clear();
            AddOriginAxis(Vector3.UnitX, gridExtent, new Color4(0.90f, 0.18f, 0.18f, 1.0f));
            AddOriginAxis(Vector3.UnitY, gridExtent, new Color4(0.22f, 0.78f, 0.28f, 1.0f));

            if (gridLines.Count > 0)
            {
                Renderer.RenderLines(gridLines, DepthStencilMode.DisableAll);
            }
            Renderer.RenderLines(originAxisLines, DepthStencilMode.DisableAll);
        }

        private void BuildReferenceGrid(float gridExtent, float gridStep)
        {
            gridLines.Clear();

            var minorColor = (uint)new Color4(0.33f, 0.36f, 0.40f, 0.55f).ToRgba();
            var majorColor = (uint)new Color4(0.45f, 0.49f, 0.55f, 0.75f).ToRgba();
            var majorStep = gridStep * 5.0f;
            var epsilon = gridStep * 0.25f;

            for (var position = -gridExtent; position <= gridExtent + epsilon; position += gridStep)
            {
                if (Math.Abs(position) <= epsilon)
                {
                    continue;
                }

                var isMajor = Math.Abs(position % majorStep) <= epsilon || Math.Abs(Math.Abs(position % majorStep) - majorStep) <= epsilon;
                var color = isMajor ? majorColor : minorColor;

                gridLines.Add(new VertexTypePC { Position = new Vector3(-gridExtent, position, 0.0f), Colour = color });
                gridLines.Add(new VertexTypePC { Position = new Vector3(gridExtent, position, 0.0f), Colour = color });
                gridLines.Add(new VertexTypePC { Position = new Vector3(position, -gridExtent, 0.0f), Colour = color });
                gridLines.Add(new VertexTypePC { Position = new Vector3(position, gridExtent, 0.0f), Colour = color });
            }
        }

        private void AddOriginAxis(Vector3 axis, float axisLength, Color4 color)
        {
            var packedColor = (uint)color.ToRgba();
            originAxisLines.Add(new VertexTypePC
            {
                Position = axis * -axisLength,
                Colour = packedColor
            });
            originAxisLines.Add(new VertexTypePC
            {
                Position = axis * axisLength,
                Colour = packedColor
            });
        }

        private float GetReferenceGridExtent()
        {
            var boundsRadius = Session?.DocumentBounds?.Radius ?? 0.0f;
            var distance = Math.Max(Camera.CurrentDistance, Camera.TargetDistance);
            var extent = Math.Max(boundsRadius * 8.0f, distance * 6.0f);
            return Clamp(extent, 40.0f, 2000.0f);
        }

        private static float GetReferenceGridStep(float extent)
        {
            var targetStep = Math.Max(1.0f, extent / 18.0f);
            var magnitude = (float)Math.Pow(10.0, Math.Floor(Math.Log10(targetStep)));
            var normalized = targetStep / magnitude;

            if (normalized <= 1.0f) return 1.0f * magnitude;
            if (normalized <= 2.0f) return 2.0f * magnitude;
            if (normalized <= 5.0f) return 5.0f * magnitude;
            return 10.0f * magnitude;
        }

        private static float Clamp(float value, float min, float max)
        {
            return Math.Max(min, Math.Min(max, value));
        }
    }
}
