using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class WpfTreeHelper
    {
        /// <summary>
        /// Safely resolves the parent of both Visual/Visual3D nodes and ContentElements
        /// (such as System.Windows.Documents.Run inside TextBlock) without throwing InvalidOperationException.
        /// </summary>
        public static DependencyObject GetParent(DependencyObject obj)
        {
            if (obj == null) return null;
            if (obj is Visual || obj is Visual3D)
            {
                return VisualTreeHelper.GetParent(obj);
            }
            if (obj is FrameworkContentElement fce)
            {
                return fce.Parent ?? LogicalTreeHelper.GetParent(fce);
            }
            if (obj is ContentElement ce)
            {
                return ContentOperations.GetParent(ce) ?? LogicalTreeHelper.GetParent(ce);
            }
            return LogicalTreeHelper.GetParent(obj);
        }

        public static T FindParent<T>(DependencyObject value) where T : DependencyObject
        {
            while (value != null)
            {
                if (value is T match) return match;
                value = GetParent(value);
            }
            return null;
        }
    }
}
