using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class ModelViewerHostBridge
    {
        public static async Task ExportTextureThumbnailAsync(string ytdPath, string outputPath, CancellationToken cancellationToken)
        {
            var hostPath = ConverterExecutable.Modern;
            if (!File.Exists(hostPath))
                throw new FileNotFoundException("Не найден конвертер Texture Viewer.", hostPath);

            var startInfo = new ProcessStartInfo
            {
                FileName = hostPath,
                WorkingDirectory = Path.GetDirectoryName(hostPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            startInfo.ArgumentList.Add("--export-thumbnail");
            startInfo.ArgumentList.Add(ytdPath);
            startInfo.ArgumentList.Add(outputPath);

            using var process = new Process { StartInfo = startInfo };
            process.Start();
            var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                if (process.ExitCode != 0 || !File.Exists(outputPath))
                {
                    var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    throw new InvalidDataException(string.IsNullOrWhiteSpace(detail)
                        ? "Не удалось создать миниатюру YTD (код " + process.ExitCode + ")."
                        : detail.Trim());
                }
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                throw;
            }
        }
    }
}
