using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class FileListMeasuredCell : Decorator
    {
        public string ColumnKey { get; set; }
        public double RequiredColumnWidth { get; private set; }

        public event EventHandler WidthNeeded;

        protected override Size MeasureOverride(Size constraint)
        {
            if (Child == null) return default;

            // An auto-sized GridView only considers the rows on the first page.
            Child.Measure(new Size(double.PositiveInfinity, constraint.Height));
            var desired = Child.DesiredSize;
            if (desired.Width > constraint.Width + 0.5)
            {
                var cellMargin = (VisualTreeHelper.GetParent(this) as FrameworkElement)?.Margin ?? default;
                RequiredColumnWidth = Math.Ceiling(desired.Width + cellMargin.Left + cellMargin.Right);
                WidthNeeded?.Invoke(this, EventArgs.Empty);
            }

            return desired;
        }
    }
}
