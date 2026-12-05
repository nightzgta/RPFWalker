using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class UiAnimations
    {
        private static bool initialized;

        private static readonly CubicEase EaseOut = CreateEase(new CubicEase { EasingMode = EasingMode.EaseOut });
        private static readonly CubicEase EaseInOut = CreateEase(new CubicEase { EasingMode = EasingMode.EaseInOut });
        private static readonly QuinticEase EaseOutQuint = CreateEase(new QuinticEase { EasingMode = EasingMode.EaseOut });

        private static T CreateEase<T>(T ease) where T : EasingFunctionBase
        {
            ease.Freeze();
            return ease;
        }

        public static bool IsEnabled => ExplorerSettings.Current?.EnableAnimations == true;
        public static bool ShouldAnimateGroups => IsEnabled && (ExplorerSettings.Current?.AnimateGroups ?? true);
        public static bool ShouldAnimateNavigation => IsEnabled && (ExplorerSettings.Current?.AnimateNavigation ?? true);
        public static bool ShouldAnimateTree => IsEnabled && (ExplorerSettings.Current?.AnimateTree ?? true);
        public static bool ShouldAnimateWindows => IsEnabled && (ExplorerSettings.Current?.AnimateWindows ?? true);
        public static bool ShouldAnimateMenus => IsEnabled && (ExplorerSettings.Current?.AnimateMenusAndPopups ?? true);
        public static bool ShouldAnimateMicro => IsEnabled && (ExplorerSettings.Current?.AnimateMicroInteractions ?? true);

        public static double SpeedMultiplier(string speedOverride = null)
        {
            var mode = speedOverride ?? ExplorerSettings.Current?.AnimationSpeed ?? "Fast";
            if (string.Equals(mode, "UltraFast", StringComparison.OrdinalIgnoreCase)) return 0.65;
            if (string.Equals(mode, "Smooth", StringComparison.OrdinalIgnoreCase)) return 1.45;
            return 1.0;
        }

        public static TimeSpan GetDuration(double baseMs, string speedOverride = null)
        {
            var ms = Math.Clamp(baseMs * SpeedMultiplier(speedOverride), 45.0, 500.0);
            return TimeSpan.FromMilliseconds(ms);
        }

        // =========================================================================
        // Attached Properties
        // =========================================================================

        public static readonly DependencyProperty SmoothExpanderProperty = DependencyProperty.RegisterAttached(
            "SmoothExpander", typeof(bool), typeof(UiAnimations), new PropertyMetadata(false, OnSmoothExpanderChanged));

        public static bool GetSmoothExpander(DependencyObject obj) => (bool)obj.GetValue(SmoothExpanderProperty);
        public static void SetSmoothExpander(DependencyObject obj, bool value) => obj.SetValue(SmoothExpanderProperty, value);

        public static readonly DependencyProperty PreviewEnabledOverrideProperty = DependencyProperty.RegisterAttached(
            "PreviewEnabledOverride", typeof(bool?), typeof(UiAnimations), new PropertyMetadata(null));

        public static bool? GetPreviewEnabledOverride(DependencyObject obj) => (bool?)obj.GetValue(PreviewEnabledOverrideProperty);
        public static void SetPreviewEnabledOverride(DependencyObject obj, bool? value) => obj.SetValue(PreviewEnabledOverrideProperty, value);

        public static readonly DependencyProperty PreviewSpeedOverrideProperty = DependencyProperty.RegisterAttached(
            "PreviewSpeedOverride", typeof(string), typeof(UiAnimations), new PropertyMetadata(null));

        public static string GetPreviewSpeedOverride(DependencyObject obj) => (string)obj.GetValue(PreviewSpeedOverrideProperty);
        public static void SetPreviewSpeedOverride(DependencyObject obj, string value) => obj.SetValue(PreviewSpeedOverrideProperty, value);

        private static readonly DependencyProperty AnimGenProperty = DependencyProperty.RegisterAttached(
            "AnimGen", typeof(int), typeof(UiAnimations), new PropertyMetadata(0));

        private static readonly DependencyProperty HookedDataContextProperty = DependencyProperty.RegisterAttached(
            "HookedDataContext", typeof(bool), typeof(UiAnimations), new PropertyMetadata(false));

        private static readonly DependencyProperty MicroPressedProperty = DependencyProperty.RegisterAttached(
            "MicroPressed", typeof(bool), typeof(UiAnimations), new PropertyMetadata(false));

        private static int NextGen(DependencyObject obj)
        {
            var next = (int)obj.GetValue(AnimGenProperty) + 1;
            obj.SetValue(AnimGenProperty, next);
            return next;
        }

        private static int CurrentGen(DependencyObject obj) => (int)obj.GetValue(AnimGenProperty);

        // =========================================================================
        // Global Initialization
        // =========================================================================

        public static void Initialize()
        {
            if (initialized) return;
            initialized = true;

            EventManager.RegisterClassHandler(typeof(TreeViewItem), FrameworkElement.LoadedEvent,
                new RoutedEventHandler(TreeViewItem_Loaded));
            EventManager.RegisterClassHandler(typeof(TreeViewItem), TreeViewItem.ExpandedEvent,
                new RoutedEventHandler(TreeViewItem_Expanded));
            EventManager.RegisterClassHandler(typeof(TreeViewItem), TreeViewItem.CollapsedEvent,
                new RoutedEventHandler(TreeViewItem_Collapsed));

            EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.OpenedEvent,
                new RoutedEventHandler(ContextMenu_Opened));
            EventManager.RegisterClassHandler(typeof(MenuItem), MenuItem.SubmenuOpenedEvent,
                new RoutedEventHandler(MenuItem_SubmenuOpened));

            EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.PreviewMouseLeftButtonDownEvent,
                new MouseButtonEventHandler(ButtonBase_PreviewMouseLeftButtonDown), handledEventsToo: true);
            EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.PreviewMouseLeftButtonUpEvent,
                new MouseButtonEventHandler(ButtonBase_PreviewMouseLeftButtonUp), handledEventsToo: true);
            EventManager.RegisterClassHandler(typeof(ButtonBase), UIElement.MouseLeaveEvent,
                new MouseEventHandler(ButtonBase_MouseLeave), handledEventsToo: true);
        }

        // =========================================================================
        // Expander (File List Category Groups + Demo Expander)
        // =========================================================================

        private static void OnSmoothExpanderChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (!(d is Expander exp)) return;
            if ((bool)e.NewValue)
            {
                exp.Loaded -= SmoothExpander_Loaded;
                exp.Loaded += SmoothExpander_Loaded;
                exp.DataContextChanged -= SmoothExpander_DataContextChanged;
                exp.DataContextChanged += SmoothExpander_DataContextChanged;
                exp.Expanded -= SmoothExpander_Expanded;
                exp.Expanded += SmoothExpander_Expanded;
                exp.Collapsed -= SmoothExpander_Collapsed;
                exp.Collapsed += SmoothExpander_Collapsed;
                if (exp.IsLoaded) SnapExpanderState(exp);
            }
            else
            {
                exp.Loaded -= SmoothExpander_Loaded;
                exp.DataContextChanged -= SmoothExpander_DataContextChanged;
                exp.Expanded -= SmoothExpander_Expanded;
                exp.Collapsed -= SmoothExpander_Collapsed;
            }
        }

        private static void SmoothExpander_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Expander exp) SnapExpanderState(exp);
        }

        private static void SmoothExpander_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is Expander exp) SnapExpanderState(exp);
        }

        private static (Border Host, TranslateTransform Translate, RotateTransform Chevron) ResolveExpanderParts(Expander exp)
        {
            if (exp?.Template == null) return (null, null, null);
            var host = exp.Template.FindName("ExpandHost", exp) as Border;
            var translate = exp.Template.FindName("ExpandTranslate", exp) as TranslateTransform;
            var chev = exp.Template.FindName("ChevRotate", exp) as RotateTransform;
            return (host, translate, chev);
        }

        private static void SnapExpanderState(Expander exp)
        {
            if (exp == null) return;
            exp.ApplyTemplate();
            NextGen(exp);
            var (host, translate, chev) = ResolveExpanderParts(exp);
            var expanded = exp.IsExpanded;

            if (chev != null)
            {
                chev.BeginAnimation(RotateTransform.AngleProperty, null);
                chev.Angle = expanded ? 0.0 : 180.0;
            }
            if (translate != null)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0.0;
            }
            if (host != null)
            {
                host.BeginAnimation(UIElement.OpacityProperty, null);
                host.Opacity = expanded ? 1.0 : 0.0;
                host.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private static void SmoothExpander_Expanded(object sender, RoutedEventArgs e)
        {
            if (!(sender is Expander exp) || !ReferenceEquals(sender, e.OriginalSource)) return;
            var animate = GetPreviewEnabledOverride(exp) ?? ShouldAnimateGroups;
            if (!animate)
            {
                SnapExpanderState(exp);
                return;
            }

            exp.ApplyTemplate();
            var (host, translate, chev) = ResolveExpanderParts(exp);
            if (host == null)
            {
                SnapExpanderState(exp);
                return;
            }

            var gen = NextGen(exp);
            var speed = GetPreviewSpeedOverride(exp);
            var durSlide = GetDuration(155, speed);
            var durFade = GetDuration(135, speed);
            var durChev = GetDuration(155, speed);

            if (host.Visibility != Visibility.Visible)
            {
                if (translate != null) translate.Y = -8.0;
                host.Opacity = 0.0;
                host.Visibility = Visibility.Visible;
            }

            if (chev != null)
            {
                var chevAnim = new DoubleAnimation(chev.Angle, 0.0, durChev) { EasingFunction = EaseOut };
                chevAnim.Completed += (_, __) => { if (CurrentGen(exp) == gen) ClearLock(chev, RotateTransform.AngleProperty, 0.0); };
                chev.BeginAnimation(RotateTransform.AngleProperty, chevAnim);
            }

            var fadeAnim = new DoubleAnimation(host.Opacity, 1.0, durFade) { EasingFunction = EaseOut };
            fadeAnim.Completed += (_, __) => { if (CurrentGen(exp) == gen) ClearLock(host, UIElement.OpacityProperty, 1.0); };
            host.BeginAnimation(UIElement.OpacityProperty, fadeAnim);

            if (translate != null)
            {
                var slideAnim = new DoubleAnimation(translate.Y, 0.0, durSlide) { EasingFunction = EaseOutQuint };
                slideAnim.Completed += (_, __) =>
                {
                    if (CurrentGen(exp) == gen)
                    {
                        ClearLock(translate, TranslateTransform.YProperty, 0.0);
                    }
                };
                translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
            }
        }

        private static void SmoothExpander_Collapsed(object sender, RoutedEventArgs e)
        {
            if (!(sender is Expander exp) || !ReferenceEquals(sender, e.OriginalSource)) return;
            var animate = GetPreviewEnabledOverride(exp) ?? ShouldAnimateGroups;
            if (!animate)
            {
                SnapExpanderState(exp);
                return;
            }

            exp.ApplyTemplate();
            var (host, translate, chev) = ResolveExpanderParts(exp);
            if (host == null)
            {
                SnapExpanderState(exp);
                return;
            }

            var gen = NextGen(exp);
            var speed = GetPreviewSpeedOverride(exp);
            var durFade = GetDuration(95, speed);
            var durChev = GetDuration(155, speed);

            if (chev != null)
            {
                var chevAnim = new DoubleAnimation(chev.Angle, 180.0, durChev) { EasingFunction = EaseOut };
                chevAnim.Completed += (_, __) => { if (CurrentGen(exp) == gen) ClearLock(chev, RotateTransform.AngleProperty, 180.0); };
                chev.BeginAnimation(RotateTransform.AngleProperty, chevAnim);
            }

            if (translate != null)
            {
                var slideAnim = new DoubleAnimation(translate.Y, -6.0, durFade) { EasingFunction = EaseOut };
                slideAnim.Completed += (_, __) =>
                {
                    if (CurrentGen(exp) == gen) ClearLock(translate, TranslateTransform.YProperty, 0.0);
                };
                translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
            }

            var fadeAnim = new DoubleAnimation(host.Opacity, 0.0, durFade) { EasingFunction = EaseOut };
            fadeAnim.Completed += (_, __) =>
            {
                if (CurrentGen(exp) == gen)
                {
                    ClearLock(host, UIElement.OpacityProperty, 0.0);
                    if (translate != null) ClearLock(translate, TranslateTransform.YProperty, 0.0);
                    if (!exp.IsExpanded) host.Visibility = Visibility.Collapsed;
                }
            };
            host.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        }

        // =========================================================================
        // TreeViewItem Expand / Collapse & Chevron Rotation
        // =========================================================================

        private static void TreeViewItem_Loaded(object sender, RoutedEventArgs e)
        {
            if (!(sender is TreeViewItem tvi)) return;
            if (!(bool)tvi.GetValue(HookedDataContextProperty))
            {
                tvi.SetValue(HookedDataContextProperty, true);
                tvi.DataContextChanged += (_, __) => SnapTreeViewItemState(tvi);
            }
            SnapTreeViewItemState(tvi);
        }

        private static (Border Host, TranslateTransform Translate, RotateTransform Arrow) ResolveTreeParts(TreeViewItem tvi)
        {
            if (tvi?.Template == null) return (null, null, null);
            var host = tvi.Template.FindName("ItemsHostWrap", tvi) as Border;
            var translate = tvi.Template.FindName("ItemsHostTranslate", tvi) as TranslateTransform;
            var arrow = tvi.Template.FindName("TreeArrowRotate", tvi) as RotateTransform;
            return (host, translate, arrow);
        }

        private static void SnapTreeViewItemState(TreeViewItem tvi)
        {
            if (tvi == null) return;
            tvi.ApplyTemplate();
            NextGen(tvi);
            var (host, translate, arrow) = ResolveTreeParts(tvi);
            var expanded = tvi.IsExpanded;

            if (arrow != null)
            {
                arrow.BeginAnimation(RotateTransform.AngleProperty, null);
                arrow.Angle = expanded ? 90.0 : 0.0;
            }
            if (translate != null)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0.0;
            }
            if (host != null)
            {
                host.BeginAnimation(UIElement.OpacityProperty, null);
                host.Opacity = expanded ? 1.0 : 0.0;
                host.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private static void TreeViewItem_Expanded(object sender, RoutedEventArgs e)
        {
            if (!(sender is TreeViewItem tvi) || !ReferenceEquals(sender, e.OriginalSource)) return;
            if (!ShouldAnimateTree)
            {
                SnapTreeViewItemState(tvi);
                return;
            }

            tvi.ApplyTemplate();
            var (host, translate, arrow) = ResolveTreeParts(tvi);
            if (host == null)
            {
                SnapTreeViewItemState(tvi);
                return;
            }

            var gen = NextGen(tvi);
            var durSlide = GetDuration(135);
            var durFade = GetDuration(115);
            var durArrow = GetDuration(130);

            if (host.Visibility != Visibility.Visible)
            {
                if (translate != null) translate.Y = -6.0;
                host.Opacity = 0.0;
                host.Visibility = Visibility.Visible;
            }

            if (arrow != null)
            {
                var arrowAnim = new DoubleAnimation(arrow.Angle, 90.0, durArrow) { EasingFunction = EaseOut };
                arrowAnim.Completed += (_, __) => { if (CurrentGen(tvi) == gen) ClearLock(arrow, RotateTransform.AngleProperty, 90.0); };
                arrow.BeginAnimation(RotateTransform.AngleProperty, arrowAnim);
            }

            var fadeAnim = new DoubleAnimation(host.Opacity, 1.0, durFade) { EasingFunction = EaseOut };
            fadeAnim.Completed += (_, __) => { if (CurrentGen(tvi) == gen) ClearLock(host, UIElement.OpacityProperty, 1.0); };
            host.BeginAnimation(UIElement.OpacityProperty, fadeAnim);

            if (translate != null)
            {
                var slideAnim = new DoubleAnimation(translate.Y, 0.0, durSlide) { EasingFunction = EaseOutQuint };
                slideAnim.Completed += (_, __) => { if (CurrentGen(tvi) == gen) ClearLock(translate, TranslateTransform.YProperty, 0.0); };
                translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
            }
        }

        private static void TreeViewItem_Collapsed(object sender, RoutedEventArgs e)
        {
            if (!(sender is TreeViewItem tvi) || !ReferenceEquals(sender, e.OriginalSource)) return;
            if (!ShouldAnimateTree)
            {
                SnapTreeViewItemState(tvi);
                return;
            }

            tvi.ApplyTemplate();
            var (host, translate, arrow) = ResolveTreeParts(tvi);
            if (host == null)
            {
                SnapTreeViewItemState(tvi);
                return;
            }

            var gen = NextGen(tvi);
            var durFade = GetDuration(90);
            var durArrow = GetDuration(130);

            if (arrow != null)
            {
                var arrowAnim = new DoubleAnimation(arrow.Angle, 0.0, durArrow) { EasingFunction = EaseOut };
                arrowAnim.Completed += (_, __) => { if (CurrentGen(tvi) == gen) ClearLock(arrow, RotateTransform.AngleProperty, 0.0); };
                arrow.BeginAnimation(RotateTransform.AngleProperty, arrowAnim);
            }

            if (translate != null)
            {
                var slideAnim = new DoubleAnimation(translate.Y, -5.0, durFade) { EasingFunction = EaseOut };
                slideAnim.Completed += (_, __) =>
                {
                    if (CurrentGen(tvi) == gen) ClearLock(translate, TranslateTransform.YProperty, 0.0);
                };
                translate.BeginAnimation(TranslateTransform.YProperty, slideAnim);
            }

            var fadeAnim = new DoubleAnimation(host.Opacity, 0.0, durFade) { EasingFunction = EaseOut };
            fadeAnim.Completed += (_, __) =>
            {
                if (CurrentGen(tvi) == gen)
                {
                    ClearLock(host, UIElement.OpacityProperty, 0.0);
                    if (translate != null) ClearLock(translate, TranslateTransform.YProperty, 0.0);
                    if (!tvi.IsExpanded) host.Visibility = Visibility.Collapsed;
                }
            };
            host.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        }

        // =========================================================================
        // ContextMenu & Submenu Popup Animations
        // =========================================================================

        private static void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (!ShouldAnimateMenus || !(sender is ContextMenu menu)) return;
            var target = (VisualTreeHelper.GetChildrenCount(menu) > 0
                ? VisualTreeHelper.GetChild(menu, 0) as UIElement
                : null) ?? menu;
            AnimatePopupVisual(target, offsetY: -6.0, baseMs: 120.0);
        }

        private static void MenuItem_SubmenuOpened(object sender, RoutedEventArgs e)
        {
            if (!ShouldAnimateMenus || !(sender is MenuItem item) || !ReferenceEquals(sender, e.OriginalSource)) return;
            item.ApplyTemplate();
            if (item.Template?.FindName("PART_Popup", item) is Popup popup && popup.Child != null)
            {
                AnimatePopupVisual(popup.Child, offsetY: -4.0, baseMs: 110.0);
            }
        }

        private static void AnimatePopupVisual(UIElement target, double offsetY, double baseMs)
        {
            if (target == null) return;
            var gen = NextGen(target);
            var durMove = GetDuration(baseMs);
            var durFade = GetDuration(baseMs * 0.85);

            var tt = new TranslateTransform(0, offsetY);
            var st = new ScaleTransform(1.0, 0.96);
            var group = new TransformGroup();
            group.Children.Add(st);
            group.Children.Add(tt);
            target.RenderTransformOrigin = new Point(0.5, 0.0);
            target.RenderTransform = group;
            target.Opacity = 0.0;

            var fade = new DoubleAnimation(0.0, 1.0, durFade) { EasingFunction = EaseOut };
            fade.Completed += (_, __) => { if (CurrentGen(target) == gen) ClearLock(target, UIElement.OpacityProperty, 1.0); };

            var moveY = new DoubleAnimation(offsetY, 0.0, durMove) { EasingFunction = EaseOutQuint };
            var scaleY = new DoubleAnimation(0.96, 1.0, durMove) { EasingFunction = EaseOutQuint };
            moveY.Completed += (_, __) =>
            {
                if (CurrentGen(target) == gen)
                {
                    ClearLock(tt, TranslateTransform.YProperty, 0.0);
                    ClearLock(st, ScaleTransform.ScaleYProperty, 1.0);
                }
            };

            target.BeginAnimation(UIElement.OpacityProperty, fade);
            tt.BeginAnimation(TranslateTransform.YProperty, moveY);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        }

        // =========================================================================
        // Micro-Interactions: Tactile Button Press Feedback
        // =========================================================================

        private static bool IsMicroButtonEligible(ButtonBase btn)
        {
            if (btn == null || !btn.IsEnabled) return false;
            if (btn is CheckBox || btn is RadioButton || btn is RepeatButton || btn is GridViewColumnHeader) return false;
            if (btn.ActualWidth <= 0 || btn.ActualHeight <= 0) return false;
            // Skip window caption min/max/close buttons
            if (Math.Abs(btn.ActualWidth - 40.0) < 0.5 && Math.Abs(btn.ActualHeight - 33.0) < 0.5) return false;
            if (btn.RenderTransform != null && !btn.RenderTransform.Value.IsIdentity && !(btn.RenderTransform is ScaleTransform))
                return false;
            return true;
        }

        private static ScaleTransform EnsureButtonScale(ButtonBase btn)
        {
            if (btn.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
            {
                btn.RenderTransformOrigin = new Point(0.5, 0.5);
                return existing;
            }
            var st = new ScaleTransform(1.0, 1.0);
            btn.RenderTransformOrigin = new Point(0.5, 0.5);
            btn.RenderTransform = st;
            return st;
        }

        private static void ButtonBase_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!ShouldAnimateMicro || !(sender is ButtonBase btn) || !IsMicroButtonEligible(btn)) return;
            btn.SetValue(MicroPressedProperty, true);
            var st = EnsureButtonScale(btn);
            var dur = GetDuration(60);
            var ax = new DoubleAnimation(st.ScaleX, 0.965, dur) { EasingFunction = EaseOut };
            var ay = new DoubleAnimation(st.ScaleY, 0.965, dur) { EasingFunction = EaseOut };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
        }

        private static void ButtonBase_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is ButtonBase btn && (bool)btn.GetValue(MicroPressedProperty))
            {
                ReleaseMicroButton(btn);
            }
        }

        private static void ButtonBase_MouseLeave(object sender, MouseEventArgs e)
        {
            if (sender is ButtonBase btn && (bool)btn.GetValue(MicroPressedProperty))
            {
                ReleaseMicroButton(btn);
            }
        }

        private static void ReleaseMicroButton(ButtonBase btn)
        {
            btn.SetValue(MicroPressedProperty, false);
            if (!(btn.RenderTransform is ScaleTransform st) || st.IsFrozen) return;
            if (!ShouldAnimateMicro)
            {
                ClearLock(st, ScaleTransform.ScaleXProperty, 1.0);
                ClearLock(st, ScaleTransform.ScaleYProperty, 1.0);
                return;
            }
            var dur = GetDuration(115);
            var ax = new DoubleAnimation(st.ScaleX, 1.0, dur) { EasingFunction = EaseOut };
            var ay = new DoubleAnimation(st.ScaleY, 1.0, dur) { EasingFunction = EaseOut };
            ay.Completed += (_, __) =>
            {
                if (!(bool)btn.GetValue(MicroPressedProperty))
                {
                    ClearLock(st, ScaleTransform.ScaleXProperty, 1.0);
                    ClearLock(st, ScaleTransform.ScaleYProperty, 1.0);
                }
            };
            st.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
        }

        // =========================================================================
        // Public Explicit Transition Methods
        // =========================================================================

        public static void AnimateWindowEntrance(Window window)
        {
            if (!ShouldAnimateWindows || window == null) return;
            if (!(window.Content is UIElement root)) return;
            AnimateContentReveal(root, offsetY: 8.0, offsetX: 0.0, baseMs: 165.0, startOpacity: 0.0);
        }

        public static void AnimateContentReveal(
            UIElement element,
            double offsetY = 7.0,
            double offsetX = 0.0,
            double baseMs = 145.0,
            double startOpacity = 0.25,
            bool force = false,
            string speedOverride = null)
        {
            if (element == null) return;
            if (!force && !IsEnabled) return;

            var gen = NextGen(element);
            var durFade = GetDuration(baseMs * 0.9, speedOverride);
            var durMove = GetDuration(baseMs, speedOverride);

            element.Opacity = Math.Clamp(startOpacity, 0.0, 1.0);
            var fade = new DoubleAnimation(element.Opacity, 1.0, durFade) { EasingFunction = EaseOut };
            fade.Completed += (_, __) =>
            {
                if (CurrentGen(element) == gen) ClearLock(element, UIElement.OpacityProperty, 1.0);
            };
            element.BeginAnimation(UIElement.OpacityProperty, fade);

            if (Math.Abs(offsetX) > 0.1 || Math.Abs(offsetY) > 0.1)
            {
                TranslateTransform tt = null;
                if (element.RenderTransform == null || element.RenderTransform.Value.IsIdentity)
                {
                    tt = new TranslateTransform(offsetX, offsetY);
                    element.RenderTransform = tt;
                }
                else if (element.RenderTransform is TranslateTransform existing && !existing.IsFrozen)
                {
                    tt = existing;
                    tt.X = offsetX;
                    tt.Y = offsetY;
                }

                if (tt != null)
                {
                    if (Math.Abs(offsetX) > 0.1)
                    {
                        var animX = new DoubleAnimation(offsetX, 0.0, durMove) { EasingFunction = EaseOutQuint };
                        animX.Completed += (_, __) => { if (CurrentGen(element) == gen) ClearLock(tt, TranslateTransform.XProperty, 0.0); };
                        tt.BeginAnimation(TranslateTransform.XProperty, animX);
                    }
                    if (Math.Abs(offsetY) > 0.1)
                    {
                        var animY = new DoubleAnimation(offsetY, 0.0, durMove) { EasingFunction = EaseOutQuint };
                        animY.Completed += (_, __) => { if (CurrentGen(element) == gen) ClearLock(tt, TranslateTransform.YProperty, 0.0); };
                        tt.BeginAnimation(TranslateTransform.YProperty, animY);
                    }
                }
            }
        }

        public static void AnimateFadeIn(
            UIElement element,
            double baseMs = 125.0,
            double startOpacity = 0.3,
            bool force = false,
            string speedOverride = null)
        {
            if (element == null) return;
            if (!force && !IsEnabled) return;

            var gen = NextGen(element);
            var dur = GetDuration(baseMs, speedOverride);
            element.Opacity = Math.Clamp(startOpacity, 0.0, 1.0);
            var fade = new DoubleAnimation(element.Opacity, 1.0, dur) { EasingFunction = EaseOut };
            fade.Completed += (_, __) =>
            {
                if (CurrentGen(element) == gen) ClearLock(element, UIElement.OpacityProperty, 1.0);
            };
            element.BeginAnimation(UIElement.OpacityProperty, fade);
        }

        public static void AnimatePopIn(
            UIElement element,
            double baseMs = 140.0,
            double startScale = 0.92,
            bool force = false,
            string speedOverride = null)
        {
            if (element == null) return;
            if (!force && !IsEnabled) return;

            var gen = NextGen(element);
            var dur = GetDuration(baseMs, speedOverride);

            element.Opacity = 0.0;
            var fade = new DoubleAnimation(0.0, 1.0, GetDuration(baseMs * 0.85, speedOverride)) { EasingFunction = EaseOut };
            fade.Completed += (_, __) => { if (CurrentGen(element) == gen) ClearLock(element, UIElement.OpacityProperty, 1.0); };
            element.BeginAnimation(UIElement.OpacityProperty, fade);

            if (element.RenderTransform == null || element.RenderTransform.Value.IsIdentity || element.RenderTransform is ScaleTransform)
            {
                var st = element.RenderTransform as ScaleTransform;
                if (st == null || st.IsFrozen)
                {
                    st = new ScaleTransform(startScale, startScale);
                    element.RenderTransformOrigin = new Point(0.5, 0.5);
                    element.RenderTransform = st;
                }
                else
                {
                    st.ScaleX = startScale;
                    st.ScaleY = startScale;
                    element.RenderTransformOrigin = new Point(0.5, 0.5);
                }

                var sx = new DoubleAnimation(startScale, 1.0, dur) { EasingFunction = EaseOutQuint };
                var sy = new DoubleAnimation(startScale, 1.0, dur) { EasingFunction = EaseOutQuint };
                sy.Completed += (_, __) =>
                {
                    if (CurrentGen(element) == gen)
                    {
                        ClearLock(st, ScaleTransform.ScaleXProperty, 1.0);
                        ClearLock(st, ScaleTransform.ScaleYProperty, 1.0);
                    }
                };
                st.BeginAnimation(ScaleTransform.ScaleXProperty, sx);
                st.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
            }
        }

        public static void AnimateOverlayVisibility(UIElement overlay, bool show, UIElement card = null)
        {
            if (overlay == null) return;
            var gen = NextGen(overlay);

            if (!ShouldAnimateWindows)
            {
                ClearLock(overlay, UIElement.OpacityProperty, 1.0);
                overlay.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                if (card != null)
                {
                    ClearLock(card, UIElement.OpacityProperty, 1.0);
                    if (card.RenderTransform is ScaleTransform cs && !cs.IsFrozen)
                    {
                        ClearLock(cs, ScaleTransform.ScaleXProperty, 1.0);
                        ClearLock(cs, ScaleTransform.ScaleYProperty, 1.0);
                    }
                }
                return;
            }

            if (show)
            {
                overlay.Visibility = Visibility.Visible;
                overlay.Opacity = 0.0;
                var fadeIn = new DoubleAnimation(0.0, 1.0, GetDuration(130)) { EasingFunction = EaseOut };
                fadeIn.Completed += (_, __) =>
                {
                    if (CurrentGen(overlay) == gen) ClearLock(overlay, UIElement.OpacityProperty, 1.0);
                };
                overlay.BeginAnimation(UIElement.OpacityProperty, fadeIn);

                if (card != null) AnimatePopIn(card, baseMs: 155.0, startScale: 0.94);
            }
            else
            {
                if (overlay.Visibility != Visibility.Visible) return;
                var fadeOut = new DoubleAnimation(overlay.Opacity, 0.0, GetDuration(110)) { EasingFunction = EaseOut };
                fadeOut.Completed += (_, __) =>
                {
                    if (CurrentGen(overlay) == gen)
                    {
                        overlay.Visibility = Visibility.Collapsed;
                        ClearLock(overlay, UIElement.OpacityProperty, 1.0);
                    }
                };
                overlay.BeginAnimation(UIElement.OpacityProperty, fadeOut);
            }
        }

        public static void AnimateScaleTo(ScaleTransform scale, double target, double baseMs = 115.0)
        {
            if (scale == null || scale.IsFrozen) return;
            var gen = NextGen(scale);
            if (!ShouldAnimateMicro)
            {
                ClearLock(scale, ScaleTransform.ScaleXProperty, target);
                ClearLock(scale, ScaleTransform.ScaleYProperty, target);
                return;
            }

            var dur = GetDuration(baseMs);
            var ax = new DoubleAnimation(scale.ScaleX, target, dur) { EasingFunction = EaseOutQuint };
            var ay = new DoubleAnimation(scale.ScaleY, target, dur) { EasingFunction = EaseOutQuint };
            ay.Completed += (_, __) =>
            {
                if (CurrentGen(scale) == gen)
                {
                    ClearLock(scale, ScaleTransform.ScaleXProperty, target);
                    ClearLock(scale, ScaleTransform.ScaleYProperty, target);
                }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, ax);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, ay);
        }

        private static void ClearLock(IAnimatable target, DependencyProperty dp, double finalValue)
        {
            target.BeginAnimation(dp, null);
            if (target is DependencyObject d) d.SetValue(dp, finalValue);
        }
    }
}
