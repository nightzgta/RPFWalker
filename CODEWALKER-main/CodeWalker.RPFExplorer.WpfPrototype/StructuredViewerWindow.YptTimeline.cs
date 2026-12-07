
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class StructuredViewerWindow
    {
        private const int YptDomainLayer = -1;
        private const int YptOriginLayer = -2;
        private const int YptFallbackLayer = -3;
        private static readonly Geometry YptPlayGeometry = Geometry.Parse("M4,2.5 L10,6.5 L4,10.5 Z");
        private static readonly Geometry YptPauseGeometry = Geometry.Parse("M4.5,2.5 V10.5 M8.5,2.5 V10.5");

        private readonly HashSet<int> disabledYptEmitters = new();
        private StructuredRow timelineEffect;
        private PtfxPreviewEngine.PtfxEffectDescriptor yptTimelineDescriptor;
        private int[] yptEmitterCounts = Array.Empty<int>();
        private int? yptSolo;
        private HashSet<int> yptSoloMask;
        private int yptSelectedLayer = -1;
        private bool yptShowDomain;
        private bool yptShowOrigin;
        private bool yptScrubbing;
        private bool yptPanning;
        private bool yptRendering;
        private TimeSpan? yptLastFrame;
        private double yptNextFrame;
        private Point yptPanStart;
        private double yptPanOffset;
        private double yptSpeed = 1;
        private bool yptFitScale = true;
        private bool filteringYptEffects;

        internal void ConfigureParticleWorkspace()
        {
            Title = TitleText.Text + " — Частицы · RPF Walker";
            ModeBadge.Text = "YPT";
            var badge = (FrameworkElement)ModeBadge.Parent;
            ResourceHeading.Children.Remove(badge);
            ResourceHeading.Children.Insert(0, badge);
            badge.Margin = new Thickness();
            TitleText.Margin = new Thickness(9, 0, 0, 0);

            MainTabs.Template = (ControlTemplate)Resources["ParticleWorkspaceHost"];
            MainTabs.SelectedItem = OverviewTab;
            ParticleOverviewButton.Tag = OverviewTab;
            ParticleTreeButton.Tag = XmlTreeTab;
            ParticleXmlButton.Tag = XmlEditorTab;
            ParticleContextButton.Tag = YptArchiveContextTab;
            ParticlePages.Visibility = Visibility.Visible;
            ExportXmlButton.Visibility = Visibility.Collapsed;

            OutlinerTitle.Text = "ЭФФЕКТЫ";
            ItemsList.ItemTemplate = (DataTemplate)Resources["ParticleEffectRow"];
            ItemsList.ItemContainerStyle = (Style)Resources["ParticleListItemStyle"];
            LeftListColumn.Width = new GridLength(260);
            RightInspectorColumn.Width = new GridLength(215);
            ShowAllItemsButton.Visibility = HideAllItemsButton.Visibility = Visibility.Collapsed;
            EffectSearchButton.Visibility = Visibility.Visible;

            StructuredInspectorScroll.Visibility = Visibility.Collapsed;
            ParticleInspector.Visibility = Visibility.Visible;
            ViewportToolbar.Visibility = ViewportStatusOverlay.Visibility = Visibility.Collapsed;
            ParticleViewportTools.Visibility = ParticleViewAxes.Visibility = Visibility.Visible;
            ParticleGridToggle.IsChecked = isGridVisible;
            ParticleViewAxes.AxisSelected += axis => renderer.AlignToViewAxis(axis);
            NativeViewport.Draw += (_, _) => ParticleViewAxes.Update(renderer.ViewBasis, renderer.AlignedViewAxis, renderer.IsOrthographic);

            ((Panel)FilterBox.Parent).Children.Remove(FilterBox);
            DockPanel.SetDock(FilterBox, Dock.Top);
            FilterBox.Width = double.NaN;
            FilterBox.Margin = new Thickness(8, 6, 8, 5);
            FilterBox.ToolTip = "Поиск по имени эффекта";
            FilterBox.Visibility = Visibility.Collapsed;
            OutlinerPanel.Children.Insert(1, FilterBox);

            YptTimeline.AllowSeekPastDuration = YptTimeline.PinTrackHeaders = true;
            YptTimeline.HeaderWidth = 188;
            YptTimelineArea.IsVisibleChanged += (_, _) => UpdatePreviewTimer();
        }

        private void ParticlePage_Click(object sender, RoutedEventArgs e)
        {
            if (sender is ToggleButton { Tag: TabItem page } button)
            {
                MainTabs.SelectedItem = page;
                button.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            }
        }

        private void FilterYptEffects(string query)
        {
            var selected = ItemsList.SelectedItem as StructuredRow;
            filteringYptEffects = true;
            try
            {
                visibleRows.Clear();
                foreach (var row in allRows)
                    if (query.Length == 0 || RowMatchesQuery(row, query)) visibleRows.Add(row);
                ItemsList.SelectedItem = visibleRows.Contains(selected) ? selected : visibleRows.FirstOrDefault();
            }
            finally { filteringYptEffects = false; }

            UpdateItemsCountBadge();
            DrawVisualization(preserveCamera: true);
        }

        private void EffectSearch_Click(object sender, RoutedEventArgs e)
        {
            if (EffectSearchButton.IsChecked == true)
            {
                FilterBox.Visibility = Visibility.Visible;
                FilterBox.Focus();
                FilterBox.SelectAll();
            }
            else
            {
                FilterBox.Clear();
                FilterBox.Visibility = Visibility.Collapsed;
            }
        }

        private void SetYptTimeline(StructuredRow effect, PtfxPreviewEngine.PtfxEffectDescriptor descriptor)
        {
            if (ReferenceEquals(timelineEffect, effect) && ReferenceEquals(yptTimelineDescriptor, descriptor)) return;
            timelineEffect = effect;
            yptTimelineDescriptor = descriptor;
            previewTime = 0;
            disabledYptEmitters.Clear();
            yptSolo = null;
            yptSoloMask = null;
            yptSelectedLayer = -1;
            yptEmitterCounts = new int[descriptor?.Emitters.Count ?? 0];
            ParticleEffectName.Text = effect?.Name ?? string.Empty;
            ParticleEmittersText.Text = yptEmitterCounts.Length.ToString("N0");
            ParticleCountText.Text = "0";
            YptTimelineArea.Visibility = effect == null ? Visibility.Collapsed : Visibility.Visible;
            if (effect == null)
            {
                UpdatePreviewTimer();
                return;
            }

            var duration = effect.ParticlePreviewDuration;
            YptTimeline.Duration = duration;
            BuildYptLayerButtons();
            RefreshYptLayers();
            YptTimelineScroll.ScrollToVerticalOffset(0);
            FitYptTimeline();
            UpdatePreviewTimer();
        }

        private void BuildYptLayerButtons()
        {
            YptLayerButtons.Children.Clear();
            for (var index = 0; index < yptEmitterCounts.Length; index++) AddButton(index, EmitterName(index));
            if (yptEmitterCounts.Length == 0) AddButton(YptFallbackLayer, "Частицы");
            AddButton(YptDomainLayer, "Область эмиссии");
            AddButton(YptOriginLayer, "Источник");

            void AddButton(int layer, string name)
            {
                var toggle = new ToggleButton
                {
                    Style = (Style)FindResource("OutlinerEyeToggleStyle"),
                    Width = 22,
                    Height = AnimationTimelineView.RowHeight,
                    Tag = layer,
                    ToolTip = layer >= 0 ? name + " · ПКМ для соло" : name
                };
                System.Windows.Automation.AutomationProperties.SetName(toggle, name);
                toggle.Click += YptLayer_Click;
                if (layer >= 0) toggle.MouseRightButtonUp += YptLayer_Solo;
                YptLayerButtons.Children.Add(toggle);
            }
        }

        private string EmitterName(int index)
        {
            var name = yptTimelineDescriptor.Emitters[index].Name;
            return string.IsNullOrWhiteSpace(name) ? $"Эмиттер {index + 1}" : name;
        }

        private void RefreshYptLayers()
        {
            if (timelineEffect == null) return;
            var duration = YptTimeline.Duration;
            var tracks = new List<AnimationTimelineView.Track>(YptLayerButtons.Children.Count);
            foreach (ToggleButton item in YptLayerButtons.Children)
            {
                var layer = (int)item.Tag;
                var enabled = layer switch
                {
                    YptDomainLayer => yptShowDomain,
                    YptOriginLayer => yptShowOrigin,
                    YptFallbackLayer => ParticleVisibilityToggle.IsChecked == true,
                    _ => (yptSoloMask ?? disabledYptEmitters).Contains(layer) == false && ParticleVisibilityToggle.IsChecked == true
                };
                item.IsChecked = enabled;
                if (layer >= 0)
                {
                    var emitter = yptTimelineDescriptor.Emitters[layer];
                    var effectDuration = Math.Max(0.4, yptTimelineDescriptor.Duration);
                    var start = Math.Clamp(emitter.StartRatio * effectDuration, 0, duration);
                    var emissionEnd = Math.Max(start + .12, emitter.EndRatio * effectDuration);
                    var end = Math.Clamp(emissionEnd + emitter.LifeMax, start, duration);
                    tracks.Add(new AnimationTimelineView.Track(EmitterName(layer), end - start, start) { Enabled = enabled });
                }
                else
                {
                    var name = System.Windows.Automation.AutomationProperties.GetName(item);
                    tracks.Add(new AnimationTimelineView.Track(name, duration) { Enabled = enabled, Guide = layer != YptFallbackLayer });
                }
            }

            YptTimeline.Tracks = tracks;
            YptTimeline.UpdateExtent(YptTimelineScroll.ViewportWidth);
            ParticleDurationText.Text = $"{duration:0.###} с";
            UpdateYptEmitterDetails();
        }

        private void YptLayer_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not ToggleButton { Tag: int layer } button) return;
            var enabled = button.IsChecked == true;
            switch (layer)
            {
                case YptDomainLayer: yptShowDomain = enabled; break;
                case YptOriginLayer: yptShowOrigin = enabled; break;
                case YptFallbackLayer: ParticleVisibilityToggle.IsChecked = enabled; break;
                default:
                    yptSelectedLayer = layer;
                    yptSolo = null;
                    yptSoloMask = null;
                    if (enabled)
                    {
                        disabledYptEmitters.Remove(layer);
                        ParticleVisibilityToggle.IsChecked = true;
                    }
                    else disabledYptEmitters.Add(layer);
                    break;
            }
            RefreshYptLayers();
            DrawVisualization(preserveCamera: true);
        }

        private void YptLayer_Solo(object sender, MouseButtonEventArgs e)
        {
            if (sender is not ToggleButton { Tag: int layer }) return;
            yptSelectedLayer = layer;
            yptSolo = yptSolo == layer ? null : layer;
            yptSoloMask = yptSolo == null ? null : Enumerable.Range(0, yptEmitterCounts.Length).Where(index => index != layer).ToHashSet();
            if (yptSolo != null) ParticleVisibilityToggle.IsChecked = true;
            RefreshYptLayers();
            DrawVisualization(preserveCamera: true);
            e.Handled = true;
        }

        private void UpdateYptEmitterDetails()
        {
            if (yptSelectedLayer < 0 || yptSelectedLayer >= yptEmitterCounts.Length)
            {
                ParticleEmitterDetails.Text = string.Empty;
                return;
            }
            var emitter = yptTimelineDescriptor.Emitters[yptSelectedLayer];
            var solo = yptSolo == yptSelectedLayer ? " · Соло" : string.Empty;
            ParticleEmitterDetails.Text = $"{EmitterName(yptSelectedLayer)}{solo}\n" +
                $"Время жизни {emitter.LifeMin:0.##}–{emitter.LifeMax:0.##} с" +
                (string.IsNullOrWhiteSpace(emitter.TextureName) ? string.Empty : "\n" + emitter.TextureName);
        }

        private void ParticleGrid_Click(object sender, RoutedEventArgs e)
        {
            isGridVisible = ParticleGridToggle.IsChecked == true;
            GridAxesToggle.IsChecked = isGridVisible;
            renderer.SetGrid(isGridVisible);
        }

        private void ParticleVisibility_Click(object sender, RoutedEventArgs e)
        {
            RefreshYptLayers();
            DrawVisualization(preserveCamera: true);
        }

        private void SetYptRendering(bool active)
        {
            if (active == yptRendering) return;
            yptRendering = active;
            yptLastFrame = null;
            if (active) NativeViewport.BeforeFrame += YptRenderTick;
            else NativeViewport.BeforeFrame -= YptRenderTick;
        }

        private void YptRenderTick(object sender, RenderingEventArgs frame)
        {
            if (yptLastFrame is not TimeSpan last || frame.RenderingTime < last)
            {
                yptLastFrame = frame.RenderingTime;
                yptNextFrame = frame.RenderingTime.TotalSeconds + 1d / 60;
                return;
            }

            var now = frame.RenderingTime.TotalSeconds;
            if (now + .001 < yptNextFrame || frame.RenderingTime == last) return;
            yptNextFrame = Math.Max(yptNextFrame + 1d / 60, now + .001);
            yptLastFrame = frame.RenderingTime;
            AdvanceYptPreview(Math.Min(.25, (frame.RenderingTime - last).TotalSeconds));
        }

        private void AdvanceYptPreview(double elapsed)
        {
            if (timelineEffect == null) return;
            previewTime += elapsed * yptSpeed;
            if (previewTime >= YptTimeline.Duration)
            {
                if (YptLoopToggle.IsChecked == true) previewTime %= YptTimeline.Duration;
                else
                {
                    previewTime = YptTimeline.Duration;
                    SetPreviewPlaying(false);
                }
            }
            RenderYptParticlesFrame();
            UpdateYptPlayhead();
        }

        private void UpdateYptPlayhead()
        {
            if (YptTimeline.Duration <= 0 || timelineEffect == null) return;
            var x = YptTimeline.PixelAt(previewTime);
            Canvas.SetLeft(YptPlayhead, x);
            Canvas.SetLeft(YptPlayheadCap, x - 5.5);
            YptTimecode.Text = $"{AnimationTimelineView.FormatTime(previewTime)} / {AnimationTimelineView.FormatTime(YptTimeline.Duration)}";
        }

        private void SeekYpt(double time)
        {
            if (timelineEffect == null) return;
            previewTime = Math.Clamp(time, 0, YptTimeline.SeekEnd);
            if (previewTime >= YptTimeline.Duration && playing)
                SetPreviewPlaying(false);
            RenderYptParticlesFrame();
            UpdateYptPlayhead();
        }

        private void FitYptTimeline()
        {
            yptFitScale = true;
            var width = Math.Max(YptTimelineScroll.ViewportWidth, YptTimelineScroll.ActualWidth);
            YptTimeline.PixelsPerSecond = Math.Clamp((width - YptTimeline.HeaderWidth - 74) / Math.Max(.25, YptTimeline.Duration), 6, 6000);
            YptTimeline.UpdateExtent(width);
            YptTimelineScroll.ScrollToHorizontalOffset(0);
            UpdateYptPlayhead();
        }

        private void ZoomYptTimeline(double scale, double offset)
        {
            if (timelineEffect == null) return;
            yptFitScale = false;
            var old = YptTimeline.PixelsPerSecond;
            var viewportAnchor = Math.Max(offset, YptTimeline.HeaderWidth);
            var pixel = YptTimelineScroll.HorizontalOffset + viewportAnchor;
            var origin = YptTimeline.PixelAt(0);
            YptTimeline.PixelsPerSecond = Math.Clamp(old * scale, 4, 9600);
            YptTimeline.UpdateExtent(YptTimelineScroll.ViewportWidth);
            YptTimelineScroll.ScrollToHorizontalOffset(Math.Max(0, origin + (pixel - origin) * YptTimeline.PixelsPerSecond / old - viewportAnchor));
            UpdateYptPlayhead();
        }

        private void YptViewportLayout_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (YptTimelineScroll != null) YptTimelineScroll.MaxHeight = AnimationTimelineView.HeightLimit(e.NewSize.Height);
        }

        private void YptTimelineScroll_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (timelineEffect == null || !e.WidthChanged) return;
            if (yptFitScale) FitYptTimeline();
            else YptTimeline.UpdateExtent(YptTimelineScroll.ViewportWidth);
        }

        private void YptTimelineScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
        {
            YptTimeline.UpdateVisibleRange(e.HorizontalOffset, e.ViewportWidth);
            YptLayersPin.X = e.HorizontalOffset;
            var graphStart = e.HorizontalOffset + YptTimeline.HeaderWidth;
            // Keep the triangle visible at the start of the ruler without covering the pinned layer buttons.
            YptPlayheadClip.Rect = new Rect(graphStart - 6, 0, Math.Max(0, e.ViewportWidth - YptTimeline.HeaderWidth + 7),
                Math.Max(0, e.ExtentHeight));
        }

        private void YptTimelineScroll_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
                ZoomYptTimeline(e.Delta > 0 ? 1.25 : .8, e.GetPosition(YptTimelineScroll).X);
            else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 || YptTimelineScroll.ScrollableHeight < 1)
                YptTimelineScroll.ScrollToHorizontalOffset(YptTimelineScroll.HorizontalOffset - e.Delta);
            else return;
            e.Handled = true;
        }

        private void YptTimelineScroll_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            yptPanStart = e.GetPosition(YptTimelineScroll);
            yptPanOffset = YptTimelineScroll.HorizontalOffset;
            yptPanning = YptTimelineScroll.CaptureMouse();
            e.Handled = yptPanning;
        }

        private void YptTimelineScroll_MouseMove(object sender, MouseEventArgs e)
        {
            if (!yptPanning || e.MiddleButton != MouseButtonState.Pressed) return;
            YptTimelineScroll.ScrollToHorizontalOffset(yptPanOffset + yptPanStart.X - e.GetPosition(YptTimelineScroll).X);
            e.Handled = true;
        }

        private void YptTimelineScroll_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!yptPanning || e.ChangedButton != MouseButton.Middle) return;
            YptTimelineScroll.ReleaseMouseCapture();
            e.Handled = true;
        }

        private void YptTimelineScroll_LostCapture(object sender, MouseEventArgs e) => yptPanning = false;

        private void YptTimeline_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (timelineEffect == null) return;
            var point = e.GetPosition(YptTimeline);
            var layer = YptTimeline.TrackAt(point.Y);
            if (layer >= 0 && layer < yptEmitterCounts.Length)
            {
                yptSelectedLayer = layer;
                UpdateYptEmitterDetails();
            }
            if (point.X >= YptTimeline.TrackHeaderLeft + YptTimeline.HeaderWidth)
            {
                yptScrubbing = YptTimeline.CaptureMouse();
                UpdatePreviewTimer();
                SeekYpt(YptTimeline.TimeAt(point.X));
            }
            e.Handled = true;
        }

        private void YptTimeline_MouseMove(object sender, MouseEventArgs e)
        {
            if (yptScrubbing && e.LeftButton == MouseButtonState.Pressed)
                SeekYpt(YptTimeline.TimeAt(e.GetPosition(YptTimeline).X));
        }

        private void YptTimeline_MouseUp(object sender, MouseButtonEventArgs e) => YptTimeline.ReleaseMouseCapture();
        private void YptTimeline_LostCapture(object sender, MouseEventArgs e) { yptScrubbing = false; UpdatePreviewTimer(); }
        private void YptStart_Click(object sender, RoutedEventArgs e) => SeekYpt(0);
        private void YptEnd_Click(object sender, RoutedEventArgs e) { SetPreviewPlaying(false); SeekYpt(YptTimeline.Duration); }
        private void YptLoop_Click(object sender, RoutedEventArgs e)
        {
            if (playing && timelineEffect != null && previewTime >= YptTimeline.Duration) SeekYpt(0);
        }
        private void YptSpeed_Changed(object sender, SelectionChangedEventArgs e)
        {
            if ((YptSpeedBox?.SelectedItem as ComboBoxItem)?.Tag is string rate)
                yptSpeed = double.Parse(rate, CultureInfo.InvariantCulture);
        }
        private void YptFit_Click(object sender, RoutedEventArgs e) => FitYptTimeline();
        private void YptZoomIn_Click(object sender, RoutedEventArgs e) => ZoomYptTimeline(1.25, YptTimelineScroll.ViewportWidth / 2);
        private void YptZoomOut_Click(object sender, RoutedEventArgs e) => ZoomYptTimeline(.8, YptTimelineScroll.ViewportWidth / 2);
    }
}
