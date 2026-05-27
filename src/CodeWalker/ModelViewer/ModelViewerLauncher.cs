using CodeWalker.GameFiles;
using CodeWalker.Utils;
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace CodeWalker.ModelViewer
{
    public static class ModelViewerLauncher
    {
        public static ModelViewerForm Open(ExploreForm owner, RpfFileEntry entry, byte[] data)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            var totalSw = Stopwatch.StartNew();
            var fileCache = owner?.GetFileCache();
            Action<string> logError = owner != null ? new Action<string>(owner.UpdateErrorLog) : null;
            var extension = Path.GetExtension(entry.NameLower ?? entry.Name ?? string.Empty)?.ToLowerInvariant();
            var sessionId = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " | " + (entry.Name ?? "(unknown)");
            Action<string> logInfo = CreateOpenLogger(owner, extension == ".ydd", sessionId);
            logInfo?.Invoke("Open start: " + (entry.Name ?? "(unknown)") + ", bytes=" + (data?.Length ?? 0).ToString());

            WaitForGameFileCache(owner, fileCache, logInfo);

            var adapter = new ModelViewerSceneAdapter(fileCache, logError, logInfo);
            var sw = Stopwatch.StartNew();
            var session = adapter.Open(entry, data);
            sw.Stop();
            logInfo?.Invoke("SceneAdapter.Open: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            var form = new ModelViewerForm(owner, fileCache, adapter);
            sw.Stop();
            logInfo?.Invoke("ModelViewerForm ctor: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            FormPositioning.ShowCentered(form, owner);
            sw.Stop();
            logInfo?.Invoke("form.Show: " + sw.ElapsedMilliseconds.ToString() + " ms");

            sw.Restart();
            form.LoadSession(session);
            sw.Stop();
            logInfo?.Invoke("form.LoadSession: " + sw.ElapsedMilliseconds.ToString() + " ms");
            totalSw.Stop();
            logInfo?.Invoke("Open total: " + totalSw.ElapsedMilliseconds.ToString() + " ms");
            return form;
        }

        private static Action<string> CreateOpenLogger(ExploreForm owner, bool writeToFile, string sessionId)
        {
            if ((owner == null) && !writeToFile)
            {
                return null;
            }

            string logPath = null;
            if (writeToFile)
            {
                var appDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "CodeWalker",
                    "RpfExplorer");
                Directory.CreateDirectory(appDataFolder);
                logPath = Path.Combine(appDataFolder, "ydd-open-profile.log");
            }

            return text =>
            {
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }

                owner?.LogDebug("YDDOPEN", text);

                if (logPath == null)
                {
                    return;
                }

                try
                {
                    File.AppendAllText(logPath, "[" + sessionId + "] " + text + Environment.NewLine);
                }
                catch
                {
                }
            };
        }

        private static void WaitForGameFileCache(ExploreForm owner, GameFileCache fileCache, Action<string> logInfo)
        {
            if ((owner == null) || (fileCache == null) || fileCache.IsInited)
            {
                return;
            }

            logInfo?.Invoke("Waiting for GameFileCache...");
            using (var loadingForm = new ModelViewerLoadingForm(fileCache))
            {
                loadingForm.ShowDialog(owner);
            }
            logInfo?.Invoke("GameFileCache ready: " + fileCache.IsInited.ToString());
        }

        private sealed class ModelViewerLoadingForm : Form
        {
            private readonly GameFileCache fileCache;
            private readonly Timer pollTimer;
            private readonly Stopwatch stopwatch = Stopwatch.StartNew();
            private readonly Label titleLabel;
            private readonly Label statusLabel;

            public ModelViewerLoadingForm(GameFileCache fileCache)
            {
                this.fileCache = fileCache;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                StartPosition = FormStartPosition.CenterParent;
                ShowInTaskbar = false;
                MaximizeBox = false;
                MinimizeBox = false;
                ControlBox = false;
                Width = 360;
                Height = 132;
                BackColor = Color.FromArgb(32, 32, 36);
                ForeColor = Color.FromArgb(235, 235, 238);
                Text = "Model Viewer";

                titleLabel = new Label
                {
                    Dock = DockStyle.Top,
                    Height = 44,
                    Text = "Loading...",
                    TextAlign = ContentAlignment.BottomCenter,
                    Font = new Font("Segoe UI", 14F, FontStyle.Bold),
                    ForeColor = ForeColor
                };

                statusLabel = new Label
                {
                    Dock = DockStyle.Fill,
                    Text = "[ ждем пока грузится GameFileCache ]",
                    TextAlign = ContentAlignment.TopCenter,
                    Font = new Font("Segoe UI", 10F, FontStyle.Regular),
                    ForeColor = Color.FromArgb(196, 196, 202)
                };

                Controls.Add(statusLabel);
                Controls.Add(titleLabel);

                pollTimer = new Timer { Interval = 120 };
                pollTimer.Tick += PollTimer_Tick;
                Shown += (s, e) => pollTimer.Start();
                FormClosed += (s, e) => pollTimer.Dispose();
            }

            private void PollTimer_Tick(object sender, EventArgs e)
            {
                if (fileCache == null)
                {
                    Close();
                    return;
                }

                if (fileCache.IsInited)
                {
                    DialogResult = DialogResult.OK;
                    Close();
                    return;
                }

                var dots = 1 + ((int)(stopwatch.ElapsedMilliseconds / 350) % 3);
                titleLabel.Text = "Loading" + new string('.', dots);
            }
        }
    }
}
