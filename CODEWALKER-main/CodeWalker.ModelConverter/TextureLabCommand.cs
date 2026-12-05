using CodeWalker.Tools;
using CodeWalker.Utils;
using CodeWalker.ModernImaging;
using System;
using System.IO;

namespace CodeWalker.ModelConverter
{
    internal static class TextureLabCommand
    {
        public static void Process(string inputPath, string outputPath, string operation,
            int width, int height, float parameter1, float parameter2, string ddsFormat)
        {
            using var source = Load(inputPath);
            using var result = Transform(source, operation, width, height, parameter1, parameter2);
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath) ?? ".");

            if (outputPath.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
            {
                if (!Enum.TryParse(ddsFormat, true, out TextureLabFormat format)) format = TextureLabFormat.Dxt5;
                File.WriteAllBytes(outputPath, TextureLabDds.BuildDdsFile(result, format));
            }
            else if (outputPath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            {
                result.SaveWebp(outputPath);
            }
            else
            {
                result.SavePng(outputPath);
            }
        }

        private static RasterImage Load(string path)
        {
            if (path.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
                return TextureLabDds.ToImage(DDSIO.GetTexture(File.ReadAllBytes(path)));
            return RasterImage.Load(path);
        }

        private static RasterImage Transform(RasterImage source, string operation,
            int width, int height, float parameter1, float parameter2)
        {
            switch ((operation ?? string.Empty).ToLowerInvariant())
            {
                case "bump": return TextureLab.GenerateBumpMap(source, parameter1, true);
                case "spec": return TextureLab.GenerateSpecMap(source, parameter1, parameter2);
                case "background": return TextureLab.RemoveBackground(source, (int)parameter1, parameter2);
                case "resize": return height > 0 ? TextureLab.ResizeBox(source, width, height) : TextureLab.ResizeKeepAspect(source, width);
                default: return source.Clone();
            }
        }
    }
}
