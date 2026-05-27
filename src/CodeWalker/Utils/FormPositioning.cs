using System;
using System.Drawing;
using System.Reflection;
using System.Windows.Forms;

namespace CodeWalker.Utils
{
    public static class FormPositioning
    {
        public static void PrepareCentered(Form form, IWin32Window owner = null)
        {
            if (form == null) return;

            EnableStablePainting(form);
            form.StartPosition = FormStartPosition.Manual;
            form.Load -= CenterOnLoad;
            form.Load += CenterOnLoad;
            form.Shown -= CenterOnShown;
            form.Shown += CenterOnShown;
            Center(form, owner);
        }

        public static void ShowCentered(Form form, IWin32Window owner = null)
        {
            if (form == null) return;

            PrepareCentered(form, owner);
            if (owner == null)
            {
                form.Show();
            }
            else
            {
                form.Show(owner);
            }
        }

        private static void CenterOnLoad(object sender, EventArgs e)
        {
            Center(sender as Form, (sender as Form)?.Owner);
        }

        private static void CenterOnShown(object sender, EventArgs e)
        {
            Center(sender as Form, (sender as Form)?.Owner);
        }

        private static void Center(Form form, IWin32Window owner)
        {
            if (form == null || form.IsDisposed) return;
            if (form.WindowState != FormWindowState.Normal) return;

            var bounds = GetTargetBounds(form, owner);
            var width = Math.Min(Math.Max(form.Width, form.MinimumSize.Width), bounds.Width);
            var height = Math.Min(Math.Max(form.Height, form.MinimumSize.Height), bounds.Height);
            if (width <= 0) width = form.Width;
            if (height <= 0) height = form.Height;

            var x = bounds.Left + ((bounds.Width - width) / 2);
            var y = bounds.Top + ((bounds.Height - height) / 2);
            x = Math.Max(bounds.Left, Math.Min(x, bounds.Right - width));
            y = Math.Max(bounds.Top, Math.Min(y, bounds.Bottom - height));

            form.Size = new Size(width, height);
            form.Location = new Point(x, y);
        }

        private static Rectangle GetTargetBounds(Form form, IWin32Window owner)
        {
            var ownerControl = owner as Control;
            if (ownerControl != null && !ownerControl.IsDisposed && ownerControl.Visible)
            {
                var ownerForm = ownerControl as Form ?? ownerControl.FindForm();
                if (ownerForm != null && ownerForm.Visible && ownerForm.WindowState == FormWindowState.Normal)
                {
                    var ownerBounds = ownerForm.Bounds;
                    if (ownerBounds.Width > 0 && ownerBounds.Height > 0)
                    {
                        return ownerBounds;
                    }
                }

                return Screen.FromControl(ownerControl).WorkingArea;
            }

            if (form.IsHandleCreated)
            {
                return Screen.FromControl(form).WorkingArea;
            }

            return Screen.FromPoint(Cursor.Position).WorkingArea;
        }

        private static void EnableStablePainting(Control root)
        {
            if (root == null) return;

            EnableDoubleBuffer(root);
            root.HandleCreated -= Control_HandleCreatedEnableStablePainting;
            root.HandleCreated += Control_HandleCreatedEnableStablePainting;

            foreach (Control child in root.Controls)
            {
                EnableStablePainting(child);
            }
        }

        private static void Control_HandleCreatedEnableStablePainting(object sender, EventArgs e)
        {
            EnableDoubleBuffer(sender as Control);
        }

        private static void EnableDoubleBuffer(Control control)
        {
            if (control == null) return;

            try
            {
                var property = typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);
                property?.SetValue(control, true, null);
            }
            catch
            {
            }
        }
    }
}
