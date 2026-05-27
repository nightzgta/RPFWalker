using CodeWalker.WinForms;
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CodeWalker.ModelViewer
{
    internal static class ModelViewerTheme
    {
        private const string FillerColumnTag = "__cw_filler__";
        private const int LvmFirst = 0x1000;
        private const int LvmGetHeader = LvmFirst + 31;
        public static readonly Color Canvas = Color.FromArgb(18, 21, 27);
        public static readonly Color Panel = Color.FromArgb(28, 32, 39);
        public static readonly Color Card = Color.FromArgb(33, 38, 46);
        public static readonly Color Input = Color.FromArgb(42, 48, 58);
        public static readonly Color Accent = Color.FromArgb(103, 172, 255);
        public static readonly Color AccentSoft = Color.FromArgb(53, 78, 107);
        public static readonly Color Text = Color.FromArgb(236, 240, 246);
        public static readonly Color SecondaryText = Color.FromArgb(154, 165, 181);
        public static readonly Color Separator = Color.FromArgb(53, 59, 69);
        public static readonly Color Warning = Color.FromArgb(235, 177, 63);

        public static void ApplyToForm(Form form)
        {
            form.BackColor = Canvas;
            form.ForeColor = Text;
        }

        public static void ApplyTree(TreeView tree)
        {
            tree.BackColor = Card;
            tree.ForeColor = Text;
            tree.BorderStyle = BorderStyle.None;
            tree.LineColor = Separator;
            tree.HideSelection = false;
            ApplyDarkNativeScrollBars(tree);
        }

        public static void ApplyList(ListView list, bool ownerDraw = true)
        {
            list.BackColor = Card;
            list.ForeColor = Text;
            list.BorderStyle = BorderStyle.None;
            list.FullRowSelect = true;
            list.HideSelection = false;
            list.OwnerDraw = ownerDraw;
            list.GridLines = false;
            ApplyDarkNativeScrollBars(list);
            if (ownerDraw)
            {
                list.DrawColumnHeader -= DrawListColumnHeader;
                list.DrawItem -= DrawListItem;
                list.DrawSubItem -= DrawListSubItem;
                list.DrawColumnHeader += DrawListColumnHeader;
                list.DrawItem += DrawListItem;
                list.DrawSubItem += DrawListSubItem;
            }
            EnsureListFillerColumn(list);
            list.SizeChanged -= List_SizeChangedUpdateFillerColumn;
            list.SizeChanged += List_SizeChangedUpdateFillerColumn;
            list.ColumnWidthChanged -= List_ColumnWidthChangedUpdateFillerColumn;
            list.ColumnWidthChanged += List_ColumnWidthChangedUpdateFillerColumn;
            UpdateListFillerColumn(list);
        }

        public static void ApplyButton(Button button, Color? border = null)
        {
            if (button is ModelViewerButton darkButton)
            {
                darkButton.AccentBorderColor = border ?? Separator;
                darkButton.BackColor = Input;
                darkButton.ForeColor = Text;
                darkButton.Font = button.Font ?? new Font("Segoe UI", 9F);
                darkButton.Invalidate();
                return;
            }

            button.UseVisualStyleBackColor = false;
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = Input;
            button.ForeColor = Text;
            button.FlatAppearance.BorderColor = border ?? Separator;
            button.FlatAppearance.MouseOverBackColor = AccentSoft;
            button.FlatAppearance.MouseDownBackColor = AccentSoft;
        }

        public static void ApplyCheckBox(CheckBox checkBox)
        {
            checkBox.BackColor = Panel;
            checkBox.ForeColor = Text;
            checkBox.FlatStyle = FlatStyle.Flat;
        }

        public static void ApplyTrackBar(TrackBar trackBar)
        {
            trackBar.BackColor = Panel;
        }

        public static void ApplyPropertyGrid(ReadOnlyPropertyGrid grid)
        {
            grid.BackColor = Card;
            grid.ViewBackColor = Card;
            grid.ViewForeColor = Text;
            grid.HelpBackColor = Card;
            grid.HelpForeColor = SecondaryText;
            grid.LineColor = Separator;
            grid.CategoryForeColor = Text;
            grid.CommandsBackColor = Panel;
            grid.CommandsForeColor = SecondaryText;
            ApplyDarkNativeScrollBars(grid);
        }

        public static void ApplyTabControl(TabControl tabs)
        {
            tabs.BackColor = Panel;
            tabs.ForeColor = Text;
            tabs.Appearance = TabAppearance.FlatButtons;
            tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
            tabs.ItemSize = new Size(74, 28);
            tabs.SizeMode = TabSizeMode.Fixed;
            tabs.DrawItem -= DrawTabItem;
            tabs.DrawItem += DrawTabItem;
        }

        public static void ApplyToolStrip(ToolStrip strip)
        {
            strip.BackColor = Panel;
            strip.ForeColor = Text;
            strip.Renderer = new ToolStripProfessionalRenderer(new ModelViewerColorTable());
            foreach (ToolStripItem item in strip.Items)
            {
                item.ForeColor = Text;
            }
        }

        public static void ApplyStatusStrip(StatusStrip strip)
        {
            strip.BackColor = Panel;
            strip.ForeColor = Text;
            strip.Renderer = new ToolStripProfessionalRenderer(new ModelViewerColorTable());
        }

        private static void DrawTabItem(object sender, DrawItemEventArgs e)
        {
            var tabControl = sender as TabControl;
            if (tabControl == null || e.Index < 0 || e.Index >= tabControl.TabPages.Count) return;

            var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
            var bounds = e.Bounds;
            if (e.Index == 0)
            {
                using (var strip = new SolidBrush(Panel))
                using (var page = new SolidBrush(Panel))
                {
                    e.Graphics.FillRectangle(strip, new Rectangle(0, 0, tabControl.Width, bounds.Bottom + 2));
                    e.Graphics.FillRectangle(page, tabControl.DisplayRectangle);
                }
            }
            using (var back = new SolidBrush(selected ? AccentSoft : Card))
            using (var separator = new Pen(Separator))
            {
                e.Graphics.FillRectangle(back, bounds);
                e.Graphics.DrawRectangle(separator, bounds.Left, bounds.Top, bounds.Width - 1, bounds.Height - 1);
                TextRenderer.DrawText(
                    e.Graphics,
                    tabControl.TabPages[e.Index].Text,
                    new Font("Segoe UI", 8.25F, selected ? FontStyle.Bold : FontStyle.Regular),
                    bounds,
                    Text,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
            }
        }

        private static void DrawListColumnHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            var list = sender as ListView;
            using (var background = new SolidBrush(Panel))
            using (var separator = new Pen(Separator))
            {
                e.Graphics.FillRectangle(background, e.Bounds);
                e.Graphics.DrawLine(separator, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(separator, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 4);
                var textBounds = new Rectangle(e.Bounds.Left + 10, e.Bounds.Top, e.Bounds.Width - 16, e.Bounds.Height);
                TextRenderer.DrawText(
                    e.Graphics,
                    e.Header.Text,
                    new Font(list?.Font ?? SystemFonts.MessageBoxFont, FontStyle.Bold),
                    textBounds,
                    SecondaryText,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
        }

        private static void DrawListItem(object sender, DrawListViewItemEventArgs e)
        {
            var list = sender as ListView;
            if (list == null || list.View != View.Details)
            {
                e.DrawDefault = true;
            }
        }

        private static void DrawListSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            var list = sender as ListView;
            if (list == null || list.View != View.Details)
            {
                e.DrawDefault = true;
                return;
            }

            var selected = e.Item.Selected;
            var backgroundColor = selected ? AccentSoft : Card;
            var textColor = selected ? Text : (e.ColumnIndex == 0 ? Text : SecondaryText);
            using (var background = new SolidBrush(backgroundColor))
            using (var separator = new Pen(Input))
            {
                e.Graphics.FillRectangle(background, e.Bounds);
                var textBounds = new Rectangle(e.Bounds.Left + 10, e.Bounds.Top + 1, Math.Max(0, e.Bounds.Width - 18), e.Bounds.Height - 2);
                TextRenderer.DrawText(
                    e.Graphics,
                    e.SubItem.Text,
                    list.Font,
                    textBounds,
                    textColor,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
                e.Graphics.DrawLine(separator, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                e.Graphics.DrawLine(separator, e.Bounds.Right - 1, e.Bounds.Top + 2, e.Bounds.Right - 1, e.Bounds.Bottom - 2);
            }
        }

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
            }
        }

        private static void Control_HandleCreatedApplyDarkScrollBars(object sender, System.EventArgs e)
        {
            ApplyDarkNativeScrollBars(sender as Control);
        }

        private static void List_SizeChangedUpdateFillerColumn(object sender, EventArgs e)
        {
            UpdateListFillerColumn(sender as ListView);
        }

        private static void List_ColumnWidthChangedUpdateFillerColumn(object sender, ColumnWidthChangedEventArgs e)
        {
            UpdateListFillerColumn(sender as ListView);
        }

        private static void EnsureListFillerColumn(ListView list)
        {
            if (list == null || list.Columns == null) return;
            foreach (ColumnHeader column in list.Columns)
            {
                if (string.Equals(column.Tag as string, FillerColumnTag, StringComparison.Ordinal))
                {
                    return;
                }
            }

            var filler = new ColumnHeader
            {
                Text = string.Empty,
                Width = 0,
                Tag = FillerColumnTag
            };
            list.Columns.Add(filler);
        }

        private static void UpdateListFillerColumn(ListView list)
        {
            if (list == null || list.IsDisposed || list.View != View.Details || list.Columns.Count == 0) return;

            ColumnHeader fillerColumn = null;
            var occupiedWidth = 0;
            foreach (ColumnHeader column in list.Columns)
            {
                if (string.Equals(column.Tag as string, FillerColumnTag, StringComparison.Ordinal))
                {
                    fillerColumn = column;
                    continue;
                }

                occupiedWidth += Math.Max(0, column.Width);
            }

            if (fillerColumn == null) return;

            var availableWidth = GetListHeaderClientWidth(list);
            var fillerWidth = Math.Max(0, availableWidth - occupiedWidth);
            if (fillerColumn.Width != fillerWidth)
            {
                fillerColumn.Width = fillerWidth;
            }
        }

        private static int GetListHeaderClientWidth(ListView list)
        {
            if (list == null || list.IsDisposed)
            {
                return 0;
            }

            if (list.IsHandleCreated)
            {
                var headerHandle = SendMessage(list.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
                if (headerHandle != IntPtr.Zero && GetClientRect(headerHandle, out var rect))
                {
                    return Math.Max(0, rect.Right - rect.Left);
                }
            }

            return Math.Max(0, list.ClientSize.Width);
        }

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int SetWindowTheme(System.IntPtr hWnd, string pszSubAppName, string pszSubIdList);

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

        private sealed class ModelViewerColorTable : ProfessionalColorTable
        {
            public override Color ToolStripGradientBegin => Panel;
            public override Color ToolStripGradientMiddle => Panel;
            public override Color ToolStripGradientEnd => Panel;
            public override Color MenuStripGradientBegin => Panel;
            public override Color MenuStripGradientEnd => Panel;
            public override Color ImageMarginGradientBegin => Card;
            public override Color ImageMarginGradientMiddle => Card;
            public override Color ImageMarginGradientEnd => Card;
            public override Color MenuItemSelected => AccentSoft;
            public override Color MenuItemSelectedGradientBegin => AccentSoft;
            public override Color MenuItemSelectedGradientEnd => AccentSoft;
            public override Color MenuItemBorder => AccentSoft;
            public override Color ToolStripBorder => Separator;
            public override Color SeparatorDark => Separator;
            public override Color SeparatorLight => Separator;
            public override Color ButtonSelectedHighlight => AccentSoft;
            public override Color ButtonSelectedHighlightBorder => Accent;
            public override Color ButtonPressedHighlight => AccentSoft;
            public override Color ButtonPressedHighlightBorder => Accent;
            public override Color CheckBackground => AccentSoft;
            public override Color CheckSelectedBackground => AccentSoft;
            public override Color CheckPressedBackground => AccentSoft;
        }
    }
}
