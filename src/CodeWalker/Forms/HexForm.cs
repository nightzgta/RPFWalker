using CodeWalker.WinForms;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CodeWalker.Forms
{
    public partial class HexForm : Form
    {

        private const int EmbeddedHexPreviewLimit = 1048576 * 5;

        private bool largeFileOpenedExternally;
        private byte[] data;
        public byte[] Data
        {
            get { return data; }
            set
            {
                data = value;
                UpdateTextBoxFromData();
            }
        }

        private string fileName;
        public string FileName
        {
            get { return fileName; }
            set
            {
                fileName = value;
                UpdateFormTitle();
            }
        }
        public string FilePath { get; set; }


        public HexForm(ExploreForm owner = null)
        {
            InitializeComponent();
            if (owner?.Theme != null) FormTheme.SetTheme(this, owner.Theme);

            LineSizeDropDown.Text = "16";
        }


        public void LoadData(string filename, string filepath, byte[] data)
        {
            FileName = filename;
            FilePath = filepath;
            Data = data;
        }

        private void UpdateFormTitle()
        {
            Text = fileName + " - Hex Viewer - RPFExplorer by nightz";
        }

        private void OpenLargeFileExternally()
        {
            if (largeFileOpenedExternally) return;
            largeFileOpenedExternally = true;

            try
            {
                var openPath = FilePath;
                if (string.IsNullOrEmpty(openPath) || !File.Exists(openPath))
                {
                    var tempRoot = Path.Combine(Path.GetTempPath(), "CodeWalkerRpfExplorer");
                    Directory.CreateDirectory(tempRoot);

                    var safeName = string.IsNullOrWhiteSpace(FileName) ? "large-file.bin" : FileName;
                    foreach (var invalidChar in Path.GetInvalidFileNameChars())
                    {
                        safeName = safeName.Replace(invalidChar, '_');
                    }

                    openPath = Path.Combine(tempRoot, Guid.NewGuid().ToString("N") + "_" + safeName);
                    File.WriteAllBytes(openPath, data);
                }

                HexTextBox.Text = "Opening large file externally...";
                Process.Start(new ProcessStartInfo(openPath) { UseShellExecute = true });
                Close();
            }
            catch (Exception ex)
            {
                HexTextBox.Text = "Unable to open file externally: " + ex.Message;
            }
        }

        private void UpdateTextBoxFromData()
        {
            if (data == null)
            {
                HexTextBox.Text = "";
                return;
            }
            if (data.Length > EmbeddedHexPreviewLimit)
            {
                OpenLargeFileExternally();
                return;
            }


            Cursor = Cursors.WaitCursor;

            //int selline = -1;
            //int selstartc = -1;
            //int selendc = -1;

            bool ishex = (LineSizeDropDown.Text != "Text");


            if (ishex)
            {
                int charsperln = int.Parse(LineSizeDropDown.Text);
                int lines = (data.Length / charsperln) + (((data.Length % charsperln) > 0) ? 1 : 0);
                StringBuilder hexb = new StringBuilder();
                StringBuilder texb = new StringBuilder();
                StringBuilder finb = new StringBuilder();

                //if (offset > 0)
                //{
                //    selline = offset / charsperln;
                //}
                for (int i = 0; i < lines; i++)
                {
                    int pos = i * charsperln;
                    int poslim = pos + charsperln;
                    hexb.Clear();
                    texb.Clear();
                    hexb.AppendFormat("{0:X4}: ", pos);
                    for (int c = pos; c < poslim; c++)
                    {
                        if (c < data.Length)
                        {
                            byte b = data[c];
                            hexb.AppendFormat("{0:X2} ", b);
                            if (char.IsControl((char)b))
                            {
                                texb.Append(".");
                            }
                            else
                            {
                                texb.Append(Encoding.ASCII.GetString(data, c, 1));
                            }
                        }
                        else
                        {
                            hexb.Append("   ");
                            texb.Append(" ");
                        }
                    }

                    //if (i == selline) selstartc = finb.Length;
                    finb.AppendLine(hexb.ToString() + "| " + texb.ToString());
                    //if (i == selline) selendc = finb.Length - 1;
                }

                HexTextBox.Text = finb.ToString();

            }
            else
            {

                string text = Encoding.UTF8.GetString(data);


                HexTextBox.Text = text;

                //if (offset > 0)
                //{
                //    selstartc = offset;
                //    selendc = offset + length;
                //}
            }

            Cursor = Cursors.Default;
        }

        private void LineSizeDropDown_SelectedIndexChanged(object sender, EventArgs e)
        {
            UpdateTextBoxFromData();
        }
    }
}
