using CodeWalker.GameFiles;
using CodeWalker.Utils;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace CodeWalker.ModelViewer
{
    internal static class ModelViewerTextureImport
    {
        public static ModelViewerExistingYtdCandidate PickExistingYtd(IWin32Window owner, IEnumerable<ModelViewerExistingYtdCandidate> candidates)
        {
            using (var picker = new ModelViewerExistingYtdPickerForm(candidates))
            {
                return picker.ShowDialog(owner) == DialogResult.OK ? picker.SelectedCandidate : null;
            }
        }

        public static bool TryPickExistingYtdOrExternal(IWin32Window owner, IEnumerable<ModelViewerExistingYtdCandidate> candidates, out ModelViewerExistingYtdCandidate candidate, out bool externalFile)
        {
            candidate = null;
            externalFile = false;

            using (var picker = new ModelViewerExistingYtdPickerForm(candidates, true))
            {
                var result = picker.ShowDialog(owner);
                if (result != DialogResult.OK)
                {
                    return false;
                }

                if (picker.ExternalFileRequested)
                {
                    externalFile = true;
                    return true;
                }

                candidate = picker.SelectedCandidate;
                return candidate != null;
            }
        }

        public static bool TryImportDiffuse(IWin32Window owner, out Texture texture, out string sourceLabel)
        {
            texture = null;
            sourceLabel = null;

            using (var dialog = new OpenFileDialog())
            {
                dialog.Filter = "Texture files|*.dds;*.png;*.jpg;*.jpeg;*.ytd|DDS files|*.dds|YTD files|*.ytd|Image files|*.png;*.jpg;*.jpeg|All files|*.*";
                dialog.Multiselect = false;
                dialog.Title = "Select diffuse texture";
                if (dialog.ShowDialog(owner) != DialogResult.OK)
                {
                    return false;
                }

                var path = dialog.FileName;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return false;
                }

                var ext = Path.GetExtension(path)?.ToLowerInvariant();
                switch (ext)
                {
                    case ".dds":
                        texture = DDSIO.GetTexture(File.ReadAllBytes(path));
                        break;
                    case ".png":
                    case ".jpg":
                    case ".jpeg":
                        texture = CreateA8R8G8B8TextureFromImage(path);
                        break;
                    case ".ytd":
                        texture = LoadTextureFromYtd(path, owner);
                        break;
                }

                if (texture == null)
                {
                    return false;
                }

                if (string.IsNullOrWhiteSpace(texture.Name))
                {
                    texture.Name = Path.GetFileNameWithoutExtension(path);
                }

                sourceLabel = Path.GetFileName(path);
                return true;
            }
        }

        private static Texture LoadTextureFromYtd(string path, IWin32Window owner)
        {
            var ytd = new YtdFile
            {
                Name = Path.GetFileName(path)
            };
            ytd.Load(File.ReadAllBytes(path));

            var textures = ytd.TextureDict?.Textures?.data_items;
            if (textures == null || textures.Length == 0)
            {
                MessageBox.Show(owner, "The selected YTD does not contain any textures.", "Model Viewer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return null;
            }

            if (textures.Length == 1)
            {
                return textures[0];
            }

            using (var picker = new ModelViewerTexturePickerForm(textures))
            {
                return picker.ShowDialog(owner) == DialogResult.OK ? picker.SelectedTexture : null;
            }
        }

        private static Texture CreateA8R8G8B8TextureFromImage(string filename)
        {
            const int targetMipLevels = 9;
            using (var source = new Bitmap(filename))
            using (var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format32bppArgb))
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.Clear(Color.Transparent);
                graphics.DrawImage(source, 0, 0, source.Width, source.Height);

                var mipLevels = Math.Min(targetMipLevels, CalculateAvailableMipLevels(bitmap.Width, bitmap.Height));
                var fullData = BuildA8R8G8B8MipChain(bitmap, mipLevels);
                var rowBytes = bitmap.Width * 4;

                return new Texture
                {
                    Name = Path.GetFileNameWithoutExtension(filename),
                    Width = (ushort)bitmap.Width,
                    Height = (ushort)bitmap.Height,
                    Depth = 1,
                    Levels = (byte)mipLevels,
                    Format = TextureFormat.D3DFMT_A8R8G8B8,
                    Stride = (ushort)rowBytes,
                    Data = new TextureData { FullData = fullData }
                };
            }
        }

        private static int CalculateAvailableMipLevels(int width, int height)
        {
            var levels = 1;
            var maxDimension = Math.Max(width, height);
            while (maxDimension > 1)
            {
                maxDimension /= 2;
                levels++;
            }
            return levels;
        }

        private static byte[] BuildA8R8G8B8MipChain(Bitmap source, int mipLevels)
        {
            var mipData = new List<byte[]>();
            var width = source.Width;
            var height = source.Height;
            var working = new Bitmap(source);
            try
            {
                for (var level = 0; level < mipLevels; level++)
                {
                    mipData.Add(ReadArgbBytes(working));
                    if (level == mipLevels - 1) break;

                    var nextWidth = Math.Max(1, width / 2);
                    var nextHeight = Math.Max(1, height / 2);
                    var next = new Bitmap(nextWidth, nextHeight, PixelFormat.Format32bppArgb);
                    using (var g = Graphics.FromImage(next))
                    {
                        g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                        g.DrawImage(working, new Rectangle(0, 0, nextWidth, nextHeight));
                    }

                    working.Dispose();
                    working = next;
                    width = nextWidth;
                    height = nextHeight;
                }
            }
            finally
            {
                working.Dispose();
            }

            var totalLength = mipData.Sum(b => b.Length);
            var fullData = new byte[totalLength];
            var offset = 0;
            foreach (var bytes in mipData)
            {
                Buffer.BlockCopy(bytes, 0, fullData, offset, bytes.Length);
                offset += bytes.Length;
            }
            return fullData;
        }

        private static byte[] ReadArgbBytes(Bitmap bitmap)
        {
            var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var byteCount = Math.Abs(data.Stride) * bitmap.Height;
                var bytes = new byte[byteCount];
                System.Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, byteCount);
                return bytes;
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }
    }

    internal sealed class ModelViewerTexturePickerForm : Form
    {
        private readonly ListView texturesList = new ListView();
        private readonly Button okButton = new Button();
        private readonly Button cancelButton = new Button();

        public Texture SelectedTexture => texturesList.SelectedItems.Count > 0 ? texturesList.SelectedItems[0].Tag as Texture : null;

        public ModelViewerTexturePickerForm(IEnumerable<Texture> textures)
        {
            Text = "Select YTD Texture";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ClientSize = new Size(520, 360);
            ModelViewerTheme.ApplyToForm(this);

            texturesList.Dock = DockStyle.Fill;
            texturesList.View = View.Details;
            texturesList.FullRowSelect = true;
            texturesList.HideSelection = false;
            texturesList.Columns.Add("Texture", 220);
            texturesList.Columns.Add("Size", 120);
            texturesList.Columns.Add("Format", 120);
            ModelViewerTheme.ApplyList(texturesList);

            foreach (var texture in textures ?? Enumerable.Empty<Texture>())
            {
                var item = new ListViewItem(texture.Name ?? "(unnamed)") { Tag = texture };
                item.SubItems.Add(texture.Width + " x " + texture.Height);
                item.SubItems.Add(texture.Format.ToString());
                texturesList.Items.Add(item);
            }
            if (texturesList.Items.Count > 0)
            {
                texturesList.Items[0].Selected = true;
            }
            texturesList.DoubleClick += (s, e) =>
            {
                if (SelectedTexture != null)
                {
                    DialogResult = DialogResult.OK;
                    Close();
                }
            };

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 46,
                FlowDirection = FlowDirection.RightToLeft,
                BackColor = ModelViewerTheme.Panel,
                Padding = new Padding(8)
            };

            okButton.Text = "Use texture";
            okButton.DialogResult = DialogResult.OK;
            okButton.Width = 110;
            ModelViewerTheme.ApplyButton(okButton, ModelViewerTheme.Accent);

            cancelButton.Text = "Cancel";
            cancelButton.DialogResult = DialogResult.Cancel;
            cancelButton.Width = 90;
            ModelViewerTheme.ApplyButton(cancelButton);

            buttons.Controls.Add(okButton);
            buttons.Controls.Add(cancelButton);

            Controls.Add(texturesList);
            Controls.Add(buttons);

            AcceptButton = okButton;
            CancelButton = cancelButton;
        }
    }

    internal sealed class ModelViewerExistingYtdPickerForm : Form
    {
        private readonly ListView ytdList = new ListView();
        private readonly Button okButton = new Button();
        private readonly Button externalFileButton = new Button();
        private readonly Button cancelButton = new Button();
        private readonly bool allowExternalFile;
        public bool ExternalFileRequested { get; private set; }

        public ModelViewerExistingYtdCandidate SelectedCandidate => ytdList.SelectedItems.Count > 0 ? ytdList.SelectedItems[0].Tag as ModelViewerExistingYtdCandidate : null;

        public ModelViewerExistingYtdPickerForm(IEnumerable<ModelViewerExistingYtdCandidate> candidates, bool allowExternalFile = false)
        {
            this.allowExternalFile = allowExternalFile;
            Text = allowExternalFile ? "Select YTD Texture Source" : "Select Existing YTD";
            StartPosition = FormStartPosition.CenterParent;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ClientSize = new Size(640, 380);
            ModelViewerTheme.ApplyToForm(this);

            ytdList.Dock = DockStyle.Fill;
            ytdList.View = View.Details;
            ytdList.FullRowSelect = true;
            ytdList.HideSelection = false;
            ytdList.Columns.Add("YTD", 360);
            ytdList.Columns.Add("Variant", 90);
            ytdList.Columns.Add("Default", 80);
            ModelViewerTheme.ApplyList(ytdList);

            foreach (var candidate in candidates ?? Enumerable.Empty<ModelViewerExistingYtdCandidate>())
            {
                var item = new ListViewItem(candidate.DisplayName ?? "(unnamed)") { Tag = candidate };
                item.SubItems.Add(candidate.VariantLabel ?? string.Empty);
                item.SubItems.Add(candidate.IsDefault ? "Yes" : string.Empty);
                ytdList.Items.Add(item);
            }

            if (ytdList.Items.Count > 0)
            {
                ytdList.Items[0].Selected = true;
            }

            ytdList.DoubleClick += (s, e) =>
            {
                if (SelectedCandidate != null)
                {
                    DialogResult = DialogResult.OK;
                    Close();
                }
            };

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 46,
                FlowDirection = FlowDirection.RightToLeft,
                BackColor = ModelViewerTheme.Panel,
                Padding = new Padding(8)
            };

            okButton.Text = "Use YTD";
            okButton.DialogResult = DialogResult.OK;
            okButton.Width = 100;
            ModelViewerTheme.ApplyButton(okButton, ModelViewerTheme.Accent);

            externalFileButton.Text = "Загрузить из внешнего файла";
            externalFileButton.Width = 190;
            externalFileButton.Visible = allowExternalFile;
            externalFileButton.Click += (s, e) =>
            {
                ExternalFileRequested = true;
                DialogResult = DialogResult.OK;
                Close();
            };
            ModelViewerTheme.ApplyButton(externalFileButton);

            cancelButton.Text = "Cancel";
            cancelButton.DialogResult = DialogResult.Cancel;
            cancelButton.Width = 90;
            ModelViewerTheme.ApplyButton(cancelButton);

            buttons.Controls.Add(okButton);
            if (allowExternalFile)
            {
                buttons.Controls.Add(externalFileButton);
            }
            buttons.Controls.Add(cancelButton);

            Controls.Add(ytdList);
            Controls.Add(buttons);

            AcceptButton = okButton;
            CancelButton = cancelButton;
        }
    }
}
