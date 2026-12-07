using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal static class ModelViewerHostBridge
    {
        public static Task ExportTextureThumbnailAsync(string ytdPath, string outputPath, CancellationToken cancellationToken) =>
            RunConverterAsync("--export-thumbnail", ytdPath, outputPath, cancellationToken, verifyOutputFile: true);

        public static Task ExportFileXmlAsync(string sourcePath, string outputDirectory, CancellationToken cancellationToken) =>
            RunConverterAsync("--export-file-xml-directory", sourcePath, outputDirectory, cancellationToken);

        private static async Task RunConverterAsync(string command, string sourcePath, string outputPath,
            CancellationToken cancellationToken, bool verifyOutputFile = false)
        {
            var hostPath = ConverterExecutable.Modern;
            if (!File.Exists(hostPath))
                throw new FileNotFoundException("Не найден CodeWalker.ModelConverter.", hostPath);

            var startInfo = new ProcessStartInfo
            {
                FileName = hostPath,
                WorkingDirectory = Path.GetDirectoryName(hostPath),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            startInfo.ArgumentList.Add(command);
            startInfo.ArgumentList.Add(sourcePath);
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
                if (process.ExitCode != 0 || (verifyOutputFile && !File.Exists(outputPath)))
                {
                    var detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    throw new InvalidDataException(string.IsNullOrWhiteSpace(detail)
                        ? "Ошибка конвертера (код " + process.ExitCode + ")."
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
