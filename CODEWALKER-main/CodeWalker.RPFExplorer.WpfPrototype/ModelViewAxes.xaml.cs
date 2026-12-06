using System;
using System.Numerics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    public partial class ModelViewAxes : UserControl
    {
        private const double Center = 50;
        private const double Radius = 32;
        private readonly Axis[] axes;
        private (Vector3 Right, Vector3 Up, Vector3 Back) lastBasis;
        private int lastView = int.MinValue;
        private bool orthographic;

        internal event Action<int> AxisSelected;

        public ModelViewAxes()
        {
            InitializeComponent();
            axes = new[]
            {
                CreateAxis(1, "X", Vector3.UnitX, Color.FromRgb(239, 106, 125)),
                CreateAxis(2, "Y", -Vector3.UnitZ, Color.FromRgb(151, 209, 98)),
                CreateAxis(3, "Z", Vector3.UnitY, Color.FromRgb(110, 169, 255))
            };
        }

        internal void Update((Vector3 Right, Vector3 Up, Vector3 Back) basis, int alignedAxis, bool isOrthographic)
        {
            if (basis == lastBasis && alignedAxis == lastView && orthographic == isOrthographic) return;
            lastBasis = basis;
            lastView = alignedAxis;
            orthographic = isOrthographic;
            Span<Vector2> points = stackalloc Vector2[6];
            Span<float> depths = stackalloc float[6];
            Span<bool> obscured = stackalloc bool[6];
            for (var index = 0; index < axes.Length; index++)
            {
                var axis = axes[index];
                var point = new Vector2((float)Radius * Vector3.Dot(axis.Direction, basis.Right),
                    -(float)Radius * Vector3.Dot(axis.Direction, basis.Up));
                var depth = Vector3.Dot(axis.Direction, basis.Back);
                var overlapsOpposite = point.LengthSquared() < 64;
                points[index * 2] = point;
                points[index * 2 + 1] = -point;
                depths[index * 2] = depth;
                depths[index * 2 + 1] = -depth;
                obscured[index * 2] = overlapsOpposite && depth < 0;
                obscured[index * 2 + 1] = overlapsOpposite && depth >= 0;
            }

            SeparateButtons(points, obscured);
            for (var index = 0; index < axes.Length; index++)
            {
                var axis = axes[index];
                var positive = index * 2;
                var negative = positive + 1;
                axis.Spoke.X2 = Center + points[positive].X;
                axis.Spoke.Y2 = Center + points[positive].Y;
                axis.Spoke.Opacity = depths[positive] < 0 ? .5 : .85;
                Position(axis.Positive, points[positive], depths[positive], obscured[positive]);
                Position(axis.Negative, points[negative], depths[negative], obscured[negative]);
            }

            var view = alignedAxis switch
            {
                1 => "+X",
                -1 => "−X",
                2 => "+Y",
                -2 => "−Y",
                3 => "+Z",
                -3 => "−Z",
                _ => null
            };
            ViewBadge.Visibility = orthographic ? Visibility.Visible : Visibility.Collapsed;
            ViewName.Text = view == null ? "ОРТО" : "ОРТО  " + view;
        }

        private static void SeparateButtons(Span<Vector2> points, ReadOnlySpan<bool> obscured)
        {
            const float spacing = 21f;
            const float edge = 39f;
            for (var pass = 0; pass < 5; pass++)
            {
                for (var first = 0; first < points.Length; first++)
                {
                    if (obscured[first]) continue;
                    for (var second = first + 1; second < points.Length; second++)
                    {
                        if (obscured[second]) continue;
                        var delta = points[second] - points[first];
                        var distance = delta.Length();
                        if (distance >= spacing) continue;
                        var direction = distance > 0.001f ? delta / distance : Vector2.UnitY;
                        var shift = direction * ((spacing - distance) / 2f);
                        points[first] = Vector2.Clamp(points[first] - shift, new Vector2(-edge), new Vector2(edge));
                        points[second] = Vector2.Clamp(points[second] + shift, new Vector2(-edge), new Vector2(edge));
                    }
                }
            }
        }

        private static void Position(Button button, Vector2 point, float depth, bool obscured)
        {
            Canvas.SetLeft(button, Center + point.X - button.Width / 2);
            Canvas.SetTop(button, Center + point.Y - button.Height / 2);
            Panel.SetZIndex(button, 101 + (int)(100 * depth));
            button.Visibility = obscured ? Visibility.Hidden : Visibility.Visible;
        }

        private Axis CreateAxis(int index, string label, Vector3 direction, Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            var line = new Line { X1 = Center, Y1 = Center, Stroke = brush, StrokeThickness = 1.5, IsHitTestVisible = false };
            AxisCanvas.Children.Add(line);
            return new Axis(direction, line, AddButton(index, label, true, brush), AddButton(-index, label, false, brush));
        }

        private Button AddButton(int axis, string label, bool positive, Brush brush)
        {
            var name = (positive ? "+" : "−") + label;
            var button = new Button
            {
                Style = (Style)FindResource("AxisButton"),
                Background = positive ? brush : Brushes.Transparent,
                BorderBrush = brush,
                Foreground = new SolidColorBrush(Color.FromRgb(22, 24, 31)),
                Padding = new Thickness(positive ? 2 : 5),
                Content = positive ? label : null,
                ToolTip = $"Вид со стороны {name} · повторное нажатие меняет сторону"
            };
            AutomationProperties.SetName(button, $"Вид {name}");
            button.Click += (_, _) => AxisSelected?.Invoke(axis);
            AxisCanvas.Children.Add(button);
            return button;
        }

        private sealed record Axis(Vector3 Direction, Line Spoke, Button Positive, Button Negative);
    }
}
