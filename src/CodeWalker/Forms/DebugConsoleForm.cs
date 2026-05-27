using System;
using System.Drawing;
using System.Windows.Forms;

namespace CodeWalker.Forms
{
    public class DebugConsoleForm : Form
    {
        private readonly TextBox logTextBox;

        public DebugConsoleForm()
        {
            Text = "RPF Explorer Debug Console";
            Width = 900;
            Height = 420;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Color.FromArgb(24, 24, 27);
            ForeColor = Color.FromArgb(235, 235, 238);

            logTextBox = new TextBox
            {
                Dock = DockStyle.Fill,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(18, 18, 20),
                ForeColor = Color.FromArgb(220, 220, 224),
                Font = new Font("Consolas", 9.0f)
            };

            Controls.Add(logTextBox);
        }

        public void AppendLog(string text)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                BeginInvoke(new Action(() => AppendLog(text)));
                return;
            }

            logTextBox.AppendText("[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + text + Environment.NewLine);
        }
    }
}
