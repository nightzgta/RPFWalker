using System;
using System.IO;
using System.Text.Json;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class ToolPreferences
    {
        public string TextureLabOutput { get; set; }
        public string BatchRenderOutput { get; set; }
        public string BatchRenderFormat { get; set; } = "png";
        public bool BatchTransparent { get; set; }
        public string WeatherOutput { get; set; }
        public string ArmorOutput { get; set; }
        public string BatchExtractRoot { get; set; }
        public string BatchExtractOutput { get; set; }
        public string ConvertInput { get; set; }
        public string ConvertOutput { get; set; }
        public bool ConvertSubfolders { get; set; } = true;
        public bool ConvertOverwrite { get; set; } = true;
        public bool ConvertCopyUnconverted { get; set; } = true;
        public string SpriteSheetSource { get; set; }
        public int SpriteSheetColumns { get; set; } = 4;
        public int SpriteSheetRows { get; set; } = 4;
        public int SpriteSheetFps { get; set; } = 12;
        public bool SpriteSheetFillEmpty { get; set; } = true;
        public bool SpriteSheetAutoDetect { get; set; } = true;
        private static string FilePath => Path.Combine(ExplorerSettings.SettingsFolderPath, "tool-preferences.json");
        public static ToolPreferences Load()
        {
            try
            {
                var source = ExplorerSettings.ResolveSettingsForRead("tool-preferences.json");
                return File.Exists(source)
                    ? JsonSerializer.Deserialize<ToolPreferences>(File.ReadAllText(source)) ?? new ToolPreferences()
                    : new ToolPreferences();
            }
            catch { return new ToolPreferences(); }
        }
        public void Save() { try { Directory.CreateDirectory(Path.GetDirectoryName(FilePath)); var temporary = FilePath + ".tmp"; File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); File.Move(temporary, FilePath, true); } catch { } }
    }
}
