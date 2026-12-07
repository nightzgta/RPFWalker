using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed class RpfCliBackend : IDisposable
    {
        private readonly string executablePath;
        private readonly IRpfCliContextProvider contextProvider;
        private readonly ServeWorker readWorker = new ServeWorker("CLI SERVE");
        private readonly ServeWorker searchWorker = new ServeWorker("CLI SEARCH SERVE");
        private readonly EventHandler processExitHandler;
        private long requestId;
        private bool disposed;

        public RpfCliBackend(IRpfCliContextProvider contextProvider = null)
        {
            executablePath = ResolveExecutablePath();
            this.contextProvider = contextProvider ?? new ExplorerSettingsCliContextProvider(() => ExplorerSettings.Current);
            processExitHandler = (_, __) =>
            {
                readWorker.Reset(synchronous: true);
                searchWorker.Reset(synchronous: true);
            };
            AppDomain.CurrentDomain.ProcessExit += processExitHandler;
        }

        public string ExecutablePath => executablePath;

        public async Task WarmUpReadWorkerAsync()
        {
            if (disposed || string.IsNullOrEmpty(executablePath) || !File.Exists(executablePath)) return;
            try
            {
                await readWorker.Gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (disposed) return;
                    readWorker.EnsureStartedLocked(executablePath, disposed);
                    var id = NextRequestId();
                    await readWorker.Input.WriteLineAsync("PING\t" + id).ConfigureAwait(false);
                    await readWorker.Input.FlushAsync().ConfigureAwait(false);
                    await readWorker.Output.ReadLineAsync().ConfigureAwait(false);
                }
                finally
                {
                    readWorker.Gate.Release();
                }
            }
            catch
            {
                readWorker.Reset();
            }
        }

        public async Task InvalidateBrowseCacheAsync(string archivePath = null, CancellationToken cancellationToken = default)
        {
            if (disposed) return;
            RpfNativeBridge.InvalidateArchiveCache(archivePath);
            await InvalidateWorkerAsync(readWorker, archivePath, resetIfBusy: false, cancellationToken).ConfigureAwait(false);
            await InvalidateWorkerAsync(searchWorker, archivePath, resetIfBusy: true, cancellationToken).ConfigureAwait(false);
        }

        private async Task InvalidateWorkerAsync(ServeWorker worker, string archivePath, bool resetIfBusy, CancellationToken cancellationToken)
        {
            if (!worker.IsRunning) return;

            var entered = false;
            if (resetIfBusy)
            {
                entered = await worker.Gate.WaitAsync(0, cancellationToken).ConfigureAwait(false);
                if (!entered)
                {
                    worker.Reset();
                    return;
                }
            }
            else
            {
                await worker.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                entered = true;
            }

            try
            {
                if (disposed || !worker.IsRunning) return;
                var target = ContainsControlSeparator(archivePath) ? string.Empty : (archivePath ?? string.Empty);
                var id = NextRequestId();
                await worker.Input.WriteLineAsync("INVALIDATE\t" + id + "\t" + target).ConfigureAwait(false);
                await worker.Input.FlushAsync().ConfigureAwait(false);
                await worker.Output.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch
            {
                worker.Reset();
            }
            finally
            {
                if (entered) worker.Gate.Release();
            }
        }

        public async Task<RpfNode> ReadTreeAsync(string archivePath, CancellationToken cancellationToken)
        {
            var result = await RunAsync(new[] { "tree", archivePath, "--json" }, cancellationToken);
            using var document = JsonDocument.Parse(result);
            return RpfNode.FromJson(document.RootElement);
        }

        public async Task<RpfNode> BrowseAsync(string archivePath, string folderPath, IProgress<string> progress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            folderPath = NormalizeArchiveSubPath(archivePath, folderPath);
            var context = contextProvider.GetContext();
            if (RpfNativeBridge.IsAvailable)
            {
                var (ok, nativeNode, nativeError) = await Task.Run(() =>
                {
                    if (string.IsNullOrEmpty(folderPath))
                    {
                        RpfNativeBridge.RecoverPendingArchiveFix(archivePath, context?.GtaPath, context?.IsGen9 == true, cancellationToken);
                    }
                    var res = RpfNativeBridge.TryBrowseArchive(
                        archivePath,
                        folderPath,
                        context?.GtaPath,
                        context?.IsGen9 == true,
                        out var parsed,
                        out var err);
                    return (res, parsed, err);
                }, cancellationToken).ConfigureAwait(false);

                if (ok && nativeNode != null) return nativeNode;
                if (!string.IsNullOrWhiteSpace(nativeError))
                {
                    throw new InvalidOperationException(nativeError);
                }
            }

            if (string.IsNullOrEmpty(executablePath) || !File.Exists(executablePath))
            {
                throw new FileNotFoundException("Не найден rpfcli.exe. Сначала соберите CodeWalker.CLI или положите rpfcli.exe рядом с WPF приложением.", executablePath);
            }

            if (!ContainsControlSeparator(archivePath) &&
                !ContainsControlSeparator(folderPath) &&
                !ContainsControlSeparator(context?.GtaPath))
            {
                var served = await TryBrowseViaWorkerAsync(archivePath, folderPath, context, cancellationToken);
                if (served != null) return served;
            }

            var arguments = string.IsNullOrWhiteSpace(folderPath)
                ? new[] { "browse", archivePath, "--json" }
                : new[] { "browse", archivePath, folderPath, "--json" };
            var result = await RunAsync(arguments, cancellationToken, progress);
            using var document = JsonDocument.Parse(result);
            return RpfNode.FromJson(document.RootElement);
        }

        private async Task<RpfNode> TryBrowseViaWorkerAsync(string archivePath, string folderPath, RpfCliContext context, CancellationToken cancellationToken)
        {
            await readWorker.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    readWorker.EnsureStartedLocked(executablePath, disposed);

                    var id = NextRequestId();
                    var requestLine = string.Join("\t",
                        "BROWSE",
                        id,
                        archivePath ?? string.Empty,
                        folderPath ?? string.Empty,
                        context?.GtaPath ?? string.Empty,
                        context?.IsGen9 == true ? "1" : "0",
                        string.Empty);

                    string responseLine;
                    try
                    {
                        using var registration = cancellationToken.Register(() => readWorker.Reset());
                        await readWorker.Input.WriteLineAsync(requestLine).ConfigureAwait(false);
                        await readWorker.Input.FlushAsync().ConfigureAwait(false);
                        responseLine = await readWorker.Output.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        readWorker.Reset();
                        throw;
                    }
                    catch
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            readWorker.Reset();
                            throw new OperationCanceledException(cancellationToken);
                        }
                        readWorker.Reset();
                        if (attempt == 0) continue;
                        return null;
                    }

                    if (cancellationToken.IsCancellationRequested)
                    {
                        readWorker.Reset();
                        throw new OperationCanceledException(cancellationToken);
                    }

                    if (responseLine == null)
                    {
                        readWorker.Reset();
                        if (attempt == 0) continue;
                        return null;
                    }

                    using var document = JsonDocument.Parse(responseLine);
                    var root = document.RootElement;
                    var ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
                    if (!ok)
                    {
                        var error = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "rpfcli browse завершился с ошибкой" : error);
                    }

                    return RpfNode.FromJson(root.GetProperty("data"));
                }

                return null;
            }
            finally
            {
                readWorker.Gate.Release();
            }
        }

        internal static string NormalizeArchiveSubPath(string archivePath, string subPath)
        {
            if (string.IsNullOrWhiteSpace(subPath)) return string.Empty;
            var cleanSub = subPath.Trim().Replace('/', '\\').TrimEnd('\\');
            if (string.IsNullOrEmpty(cleanSub)) return string.Empty;

            if (!string.IsNullOrWhiteSpace(archivePath))
            {
                var cleanArch = archivePath.Trim().Replace('/', '\\').TrimEnd('\\');
                if (cleanSub.Equals(cleanArch, StringComparison.OrdinalIgnoreCase)) return string.Empty;
                if (cleanSub.StartsWith(cleanArch + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    cleanSub = cleanSub.Substring(cleanArch.Length + 1);
                }
                else
                {
                    try
                    {
                        var fullArch = Path.GetFullPath(cleanArch).TrimEnd('\\');
                        if (cleanSub.Equals(fullArch, StringComparison.OrdinalIgnoreCase)) return string.Empty;
                        if (cleanSub.StartsWith(fullArch + "\\", StringComparison.OrdinalIgnoreCase))
                        {
                            cleanSub = cleanSub.Substring(fullArch.Length + 1);
                        }
                    }
                    catch { }
                }
            }
            return cleanSub.TrimStart('\\');
        }

        private string NextRequestId() => Interlocked.Increment(ref requestId).ToString(CultureInfo.InvariantCulture);

        private static bool ContainsControlSeparator(string value) =>
            !string.IsNullOrEmpty(value) && value.IndexOfAny(new[] { '\t', '\r', '\n' }) >= 0;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            AppDomain.CurrentDomain.ProcessExit -= processExitHandler;
            readWorker.Dispose();
            searchWorker.Dispose();
        }

        private sealed class ServeWorker : IDisposable
        {
            private readonly string logPrefix;
            private readonly object lifecycleLock = new object();
            private Process process;
            private StreamWriter input;
            private StreamReader output;

            public ServeWorker(string logPrefix)
            {
                this.logPrefix = logPrefix;
            }

            public SemaphoreSlim Gate { get; } = new SemaphoreSlim(1, 1);
            public StreamWriter Input => input;
            public StreamReader Output => output;

            public bool IsRunning
            {
                get
                {
                    lock (lifecycleLock)
                    {
                        return process != null && !process.HasExited;
                    }
                }
            }

            public void EnsureStartedLocked(string executablePath, bool disposed)
            {
                lock (lifecycleLock)
                {
                    if (disposed) throw new ObjectDisposedException(nameof(RpfCliBackend));
                    if (process != null && !process.HasExited) return;

                    ResetNoLock(synchronous: false);

                    var utf8NoBom = new UTF8Encoding(false);
                    var startInfo = new ProcessStartInfo
                    {
                        FileName = executablePath,
                        WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardInputEncoding = utf8NoBom,
                        StandardOutputEncoding = utf8NoBom,
                        StandardErrorEncoding = utf8NoBom
                    };
                    startInfo.ArgumentList.Add("serve");

                    var started = new Process { StartInfo = startInfo };
                    started.Start();
                    var stderrReader = started.StandardError;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            while (await stderrReader.ReadLineAsync().ConfigureAwait(false) is string line)
                            {
                                if (!string.IsNullOrWhiteSpace(line)) AppLog.Write(logPrefix + " STDERR: " + line);
                            }
                        }
                        catch { }
                    });

                    process = started;
                    input = started.StandardInput;
                    output = started.StandardOutput;
                }
            }

            public void Reset(bool synchronous = false)
            {
                lock (lifecycleLock)
                {
                    ResetNoLock(synchronous);
                }
            }

            private void ResetNoLock(bool synchronous)
            {
                var currentProcess = process;
                var currentInput = input;
                var currentOutput = output;
                process = null;
                input = null;
                output = null;

                if (synchronous)
                {
                    CleanupProcess(currentProcess, currentInput, currentOutput);
                    return;
                }

                ThreadPool.QueueUserWorkItem(_ => CleanupProcess(currentProcess, currentInput, currentOutput));
            }

            private static void CleanupProcess(Process proc, StreamWriter writer, StreamReader reader)
            {
                try { writer?.Dispose(); } catch { }
                try { reader?.Dispose(); } catch { }
                if (proc != null)
                {
                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                    try { proc.Dispose(); } catch { }
                }
            }

            public void Dispose()
            {
                Reset(synchronous: true);
                Gate.Dispose();
            }
        }

        public async Task<string> ExtractAsync(string archivePath, string entryPath, string outputDirectory, CancellationToken cancellationToken)
        {
            entryPath = NormalizeArchiveSubPath(archivePath, entryPath);
            var nativeJson = await TryExtractNativeAsync(archivePath, entryPath, outputDirectory, rawMode: false, cancellationToken).ConfigureAwait(false);
            if (nativeJson != null) return nativeJson;
            return await RunAsync(new[] { "extract", archivePath, entryPath, "--out", outputDirectory, "--json" }, cancellationToken);
        }

        public async Task<string> ExtractForPreviewAsync(string archivePath, string entryPath, string outputDirectory, CancellationToken cancellationToken)
        {
            entryPath = NormalizeArchiveSubPath(archivePath, entryPath);
            var nativeFiles = await TryExtractNativeFilesAsync(archivePath, entryPath, outputDirectory, rawMode: false, cancellationToken).ConfigureAwait(false);
            if (nativeFiles != null && nativeFiles.Count > 0) return nativeFiles[0];

            var json = await ExtractAsync(archivePath, entryPath, outputDirectory, cancellationToken);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("files", out var files) || files.GetArrayLength() == 0)
                throw new InvalidDataException("CLI не вернул путь извлечённого файла.");
            return files[0].GetString() ?? throw new InvalidDataException("CLI вернул пустой путь файла.");
        }

        public async Task<string> ExtractRawAsync(string archivePath, string entryPath, string outputDirectory, CancellationToken cancellationToken)
        {
            entryPath = NormalizeArchiveSubPath(archivePath, entryPath);
            var nativeJson = await TryExtractNativeAsync(archivePath, entryPath, outputDirectory, rawMode: true, cancellationToken).ConfigureAwait(false);
            if (nativeJson != null) return nativeJson;
            return await RunAsync(new[] { "extract", archivePath, entryPath, "--out", outputDirectory, "--raw", "--json" }, cancellationToken);
        }

        private async Task<List<string>> TryExtractNativeFilesAsync(
            string archivePath,
            string selector,
            string outputDirectory,
            bool rawMode,
            CancellationToken cancellationToken)
        {
            if (!RpfNativeBridge.IsAvailable) return null;
            cancellationToken.ThrowIfCancellationRequested();
            var context = contextProvider.GetContext();
            var (ok, files, error) = await Task.Run(() =>
            {
                var res = RpfNativeBridge.TryExtractToDirectory(
                    archivePath,
                    selector,
                    outputDirectory,
                    rawMode,
                    context?.GtaPath,
                    context?.IsGen9 == true,
                    cancellationToken,
                    out var written,
                    out var err);
                return (res, written, err);
            }, cancellationToken).ConfigureAwait(false);

            if (ok && files != null) return files;
            if (!string.IsNullOrWhiteSpace(error)) throw new InvalidOperationException(error);
            return null;
        }

        private async Task<string> TryExtractNativeAsync(
            string archivePath,
            string selector,
            string outputDirectory,
            bool rawMode,
            CancellationToken cancellationToken)
        {
            var files = await TryExtractNativeFilesAsync(archivePath, selector, outputDirectory, rawMode, cancellationToken).ConfigureAwait(false);
            if (files == null) return null;
            return JsonSerializer.Serialize(new
            {
                matched = files.Count,
                extracted = files.Count,
                outDir = outputDirectory,
                files,
                errors = Array.Empty<string>()
            });
        }

        public Task<string> ExportXmlAsync(string archivePath, string entryPath, string outputDirectory, CancellationToken cancellationToken) =>
            RunAsync(new[] { "export-xml", archivePath, NormalizeArchiveSubPath(archivePath, entryPath), "--out", outputDirectory, "--json" }, cancellationToken);

        public Task<string> ExportAudioAsync(string archivePath, string entryPath, string outputDirectory, CancellationToken cancellationToken) =>
            RunAsync(new[] { "export-audio", archivePath, NormalizeArchiveSubPath(archivePath, entryPath), "--out", outputDirectory, "--json" }, cancellationToken);

        public Task<RpfArchiveInfo> ReadInfoAsync(string archivePath, CancellationToken cancellationToken) =>
            ReadInfoAsync(archivePath, null, cancellationToken);

        internal static string ReadPhysicalArchiveEncryption(string archivePath)
        {
            Span<byte> header = stackalloc byte[16];
            using var stream = File.Open(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.ReadAtLeast(header, header.Length, false) != header.Length ||
                BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x52504637) return null;
            return (CodeWalker.GameFiles.RpfEncryption)BinaryPrimitives.ReadUInt32LittleEndian(header[12..]) switch
            {
                CodeWalker.GameFiles.RpfEncryption.AES => "AES",
                CodeWalker.GameFiles.RpfEncryption.OPEN => "OPEN",
                CodeWalker.GameFiles.RpfEncryption.NG => "NG",
                _ => null
            };
        }

        public async Task<RpfArchiveInfo> ReadInfoAsync(string archivePath, string selector, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var normalizedSelector = string.IsNullOrWhiteSpace(selector)
                ? null
                : NormalizeArchiveSubPath(archivePath, selector);
            if (RpfNativeBridge.IsAvailable)
            {
                var context = contextProvider.GetContext();
                var (ok, nativeInfo, nativeError) = await Task.Run(() =>
                {
                    var res = RpfNativeBridge.TryReadArchiveInfo(
                        archivePath,
                        normalizedSelector,
                        context?.GtaPath,
                        context?.IsGen9 == true,
                        out var info,
                        out var err);
                    return (res, info, err);
                }, cancellationToken).ConfigureAwait(false);

                if (ok && nativeInfo != null) return nativeInfo;
                if (!string.IsNullOrWhiteSpace(nativeError)) throw new InvalidOperationException(nativeError);
            }

            if (!string.IsNullOrWhiteSpace(normalizedSelector))
            {
                throw new InvalidOperationException("Чтение информации для вложенного RPF требует активный нативный модуль rpf_native.");
            }

            var result = await RunAsync(new[] { "info", archivePath, "--json" }, cancellationToken);
            return JsonSerializer.Deserialize<RpfArchiveInfo>(result, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidDataException("rpfcli вернул пустую информацию об архиве.");
        }

        public Task<string> ImportAsync(string archivePath, string folderPath, string sourceFile, CancellationToken cancellationToken) =>
            ImportManyAsync(archivePath, folderPath, new[] { sourceFile }, "replace", null, cancellationToken);

        public Task<string> ImportDirectoryAsync(string archivePath, string folderPath, string sourceDirectory, CancellationToken cancellationToken) =>
            ImportManyAsync(archivePath, folderPath, new[] { sourceDirectory }, "replace", null, cancellationToken);

        public async Task<string> ImportManyAsync(string archivePath, string folderPath, IEnumerable<string> sources, string conflict, IProgress<string> progress, CancellationToken cancellationToken)
        {
            folderPath = NormalizeArchiveSubPath(archivePath, folderPath);
            var sourceList = sources?.Where(s => !string.IsNullOrWhiteSpace(s)).ToList() ?? new List<string>();
            if (RpfNativeBridge.IsAvailable && sourceList.Count > 0)
            {
                progress?.Report("Импорт через Rust-движок...");
                int status = RpfNativeBridge.NativeStatusFallbackRequired;
                int imported = 0, skipped = 0;
                long importedBytes = 0;
                string error = null;
                var ok = await Task.Run(() => RpfNativeBridge.TryRpfImportMany(
                    archivePath, folderPath, sourceList, conflict ?? "replace", cancellationToken,
                    out status, out imported, out skipped, out importedBytes, out error), cancellationToken);
                if (ok)
                {
                    await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
                    return JsonSerializer.Serialize(new { imported, skipped, bytes = importedBytes, engine = "rust" });
                }
                if (status != RpfNativeBridge.NativeStatusFallbackRequired)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Native import failed." : error);
                }
            }

            var arguments = new List<string> { "import-many", archivePath, folderPath };
            arguments.AddRange(sourceList); arguments.Add("--conflict"); arguments.Add(conflict ?? "replace"); arguments.Add("--json");
            return await RunArchiveMutationAsync(archivePath, arguments, cancellationToken, progress);
        }

        public async Task<string> CreateDirectoryAsync(string archivePath, string folderPath, string name, CancellationToken cancellationToken)
        {
            folderPath = NormalizeArchiveSubPath(archivePath, folderPath);
            if (RpfNativeBridge.IsAvailable)
            {
                int status = RpfNativeBridge.NativeStatusFallbackRequired;
                string error = null;
                var ok = await Task.Run(() => RpfNativeBridge.TryRpfMkdir(archivePath, folderPath, name, cancellationToken, out status, out error), cancellationToken);
                if (ok)
                {
                    await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
                    return JsonSerializer.Serialize(new { created = name, engine = "rust" });
                }
                if (status != RpfNativeBridge.NativeStatusFallbackRequired)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Native mkdir failed." : error);
                }
            }
            return await RunArchiveMutationAsync(archivePath, new[] { "mkdir", archivePath, folderPath, name, "--json" }, cancellationToken);
        }

        public async Task<string> RenameAsync(string archivePath, string entryPath, string newName, CancellationToken cancellationToken)
        {
            entryPath = NormalizeArchiveSubPath(archivePath, entryPath);
            if (RpfNativeBridge.IsAvailable)
            {
                int status = RpfNativeBridge.NativeStatusFallbackRequired;
                string error = null;
                var ok = await Task.Run(() => RpfNativeBridge.TryRpfRename(archivePath, entryPath, newName, cancellationToken, out status, out error), cancellationToken);
                if (ok)
                {
                    await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
                    return JsonSerializer.Serialize(new { renamed = newName, engine = "rust" });
                }
                if (status != RpfNativeBridge.NativeStatusFallbackRequired)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Native rename failed." : error);
                }
            }
            return await RunArchiveMutationAsync(archivePath, new[] { "rename", archivePath, entryPath, newName, "--json" }, cancellationToken);
        }

        public Task<string> DeleteAsync(string archivePath, string entryPath, CancellationToken cancellationToken) =>
            DeleteManyAsync(archivePath, new[] { entryPath }, null, cancellationToken);

        public async Task<string> DeleteManyAsync(string archivePath, IEnumerable<string> entryPaths, IProgress<string> progress, CancellationToken cancellationToken)
        {
            var pathList = entryPaths?.Select(p => NormalizeArchiveSubPath(archivePath, p)).Where(p => !string.IsNullOrWhiteSpace(p)).ToList() ?? new List<string>();
            if (RpfNativeBridge.IsAvailable && pathList.Count > 0)
            {
                progress?.Report("Удаление через Rust-движок...");
                int status = RpfNativeBridge.NativeStatusFallbackRequired;
                int deleted = 0;
                string error = null;
                var ok = await Task.Run(() => RpfNativeBridge.TryRpfDeleteMany(archivePath, pathList, cancellationToken, out status, out deleted, out error), cancellationToken);
                if (ok)
                {
                    await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
                    return JsonSerializer.Serialize(new { deleted, engine = "rust" });
                }
                if (status != RpfNativeBridge.NativeStatusFallbackRequired)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Native delete failed." : error);
                }
                if (!string.IsNullOrWhiteSpace(error) && error.StartsWith("AES-encrypted RPF", StringComparison.Ordinal))
                    throw new InvalidOperationException("Архив зашифрован. Для удаления откройте разблокированную копию RPF (OPEN).");
            }

            var arguments = new List<string> { "delete-many", archivePath };
            arguments.AddRange(pathList); arguments.Add("--json");
            return await RunArchiveMutationAsync(archivePath, arguments, cancellationToken, progress);
        }

        public async Task<string> TryMoveManyInProcessAsync(string sourceArchive, string destinationArchive, string destinationFolder,
            IReadOnlyList<string> entryPaths, string conflict, IProgress<string> progress, CancellationToken token)
        {
            if (!RpfNativeBridge.IsAvailable || entryPaths.Count == 0) return null;
            var mode = (conflict ?? "replace").ToLowerInvariant() switch
            {
                "replace" => (byte)0, "skip" => (byte)1, "error" => (byte)2,
                _ => throw new ArgumentException("Unknown move conflict policy.", nameof(conflict))
            };
            progress?.Report("Перемещение через Rust-движок...");
            var folder = NormalizeArchiveSubPath(destinationArchive, destinationFolder);
            var entries = entryPaths.Select(path => NormalizeArchiveSubPath(sourceArchive, path)).ToArray();
            var result = await Task.Run(() =>
            {
                using var mutex = new Mutex(false, "Local\\RpfExplorerWrite_Global");
                int signaled;
                try { signaled = WaitHandle.WaitAny(new WaitHandle[] { mutex, token.WaitHandle }, TimeSpan.FromSeconds(2)); }
                catch (AbandonedMutexException) { signaled = 0; }
                if (signaled == 1) token.ThrowIfCancellationRequested();
                if (signaled != 0) throw new IOException("Другой процесс уже изменяет архив RPF.");
                try
                {
                    var ok = RpfNativeBridge.TryRpfMoveMany(sourceArchive, destinationArchive, folder, entries, mode, token,
                        out var status, out var moved, out var skipped, out var error);
                    return (ok, status, moved, skipped, error);
                }
                finally { mutex.ReleaseMutex(); }
            }, token).ConfigureAwait(false);
            if (!result.ok)
            {
                if (result.status == RpfNativeBridge.NativeStatusFallbackRequired) return null;
                throw new IOException(result.error ?? "Не удалось переместить записи RPF.");
            }
            if (result.moved > 0)
            {
                await InvalidateBrowseCacheAsync(sourceArchive, CancellationToken.None);
                if (!string.Equals(sourceArchive, destinationArchive, StringComparison.OrdinalIgnoreCase))
                    await InvalidateBrowseCacheAsync(destinationArchive, CancellationToken.None);
            }
            return JsonSerializer.Serialize(new { ok = true, moved = result.moved, skipped = result.skipped, engine = "rust" });
        }

        public async Task<string> MoveManyAsync(string sourceArchive, string destinationArchive, string destinationFolder,
            IReadOnlyList<string> entryPaths, IReadOnlyList<string> stagedSources, string conflict, IProgress<string> progress, CancellationToken cancellationToken)
        {
            if (entryPaths.Count != stagedSources.Count) throw new ArgumentException("Move entry/source counts do not match.");
            destinationFolder = CliMoveSelector(destinationArchive, destinationFolder);
            var arguments = new List<string> { "move-many", sourceArchive, destinationArchive, destinationFolder, "--conflict", conflict ?? "replace", "--json" };
            for (var index = 0; index < entryPaths.Count; index++)
            {
                arguments.Add("--move-entry"); arguments.Add(CliMoveSelector(sourceArchive, entryPaths[index]));
                arguments.Add("--move-source"); arguments.Add(stagedSources[index]);
            }
            try
            {
                return await RunAsync(arguments, cancellationToken, progress);
            }
            finally
            {
                await InvalidateBrowseCacheAsync(sourceArchive, CancellationToken.None);
                if (!string.Equals(sourceArchive, destinationArchive, StringComparison.OrdinalIgnoreCase))
                {
                    await InvalidateBrowseCacheAsync(destinationArchive, CancellationToken.None);
                }
            }

            static string CliMoveSelector(string archivePath, string path)
            {
                var name = Path.GetFileName(archivePath);
                var selector = NormalizeArchiveSubPath(archivePath, path);
                if (selector.Length == 0) return name;
                if (selector.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    selector.StartsWith(name + "\\", StringComparison.OrdinalIgnoreCase))
                    return selector;
                return name + "\\" + selector;
            }
        }

        public async Task<string> ReplaceAsync(string archivePath, string entryPath, string sourceFile, CancellationToken cancellationToken)
        {
            entryPath = NormalizeArchiveSubPath(archivePath, entryPath);
            if (RpfNativeBridge.IsAvailable)
            {
                int status = RpfNativeBridge.NativeStatusFallbackRequired;
                string error = null;
                var ok = await Task.Run(() => RpfNativeBridge.TryRpfReplace(archivePath, entryPath, sourceFile, cancellationToken, out status, out error), cancellationToken);
                if (ok)
                {
                    await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
                    return JsonSerializer.Serialize(new { replaced = entryPath, engine = "rust" });
                }
                if (status != RpfNativeBridge.NativeStatusFallbackRequired)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Native replace failed." : error);
                }
            }
            return await RunArchiveMutationAsync(archivePath, new[] { "replace", archivePath, entryPath, sourceFile, "--json" }, cancellationToken);
        }

        public async Task<string> CreateRpfAsync(string outputPath, CancellationToken cancellationToken)
        {
            if (RpfNativeBridge.IsAvailable)
            {
                int status = RpfNativeBridge.NativeStatusFallbackRequired;
                string error = null;
                var ok = await Task.Run(() => RpfNativeBridge.TryRpfCreate(outputPath, out status, out error), cancellationToken);
                if (ok)
                {
                    await InvalidateBrowseCacheAsync(outputPath, CancellationToken.None);
                    return JsonSerializer.Serialize(new { created = outputPath, engine = "rust" });
                }
                if (status != RpfNativeBridge.NativeStatusFallbackRequired)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Native create-rpf failed." : error);
                }
            }
            return await RunArchiveMutationAsync(outputPath, new[] { "create-rpf", outputPath, "--json" }, cancellationToken);
        }

        public Task<string> ImportXmlAsync(string archivePath, string folderPath, string sourceXml, CancellationToken cancellationToken) =>
            RunArchiveMutationAsync(archivePath, new[] { "import-xml", archivePath, NormalizeArchiveSubPath(archivePath, folderPath), sourceXml, "--json" }, cancellationToken);

        public async Task<string> ConvertXmlAsync(string sourceXml, string outputDirectory, CancellationToken cancellationToken)
        {
            var json = await RunAsync(new[] { "convert-xml", sourceXml, outputDirectory, "--json" }, cancellationToken);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("converted", out var converted) || string.IsNullOrWhiteSpace(converted.GetString()))
                throw new InvalidDataException("CLI не вернул путь преобразованного XML.");
            return converted.GetString();
        }

        public Task<string> CreateYtdAsync(string archivePath, string folderPath, string name, CancellationToken cancellationToken) =>
            RunArchiveMutationAsync(archivePath, new[] { "new-ytd", archivePath, NormalizeArchiveSubPath(archivePath, folderPath), name, "--json" }, cancellationToken);

        public Task<string> CreateYtdFileAsync(string outputPath, CancellationToken cancellationToken) =>
            RunAsync(new[] { "new-ytd-file", outputPath, "--json" }, cancellationToken);

        public async Task<string> DefragmentAsync(string archivePath, IProgress<string> progress, CancellationToken cancellationToken)
        {
            if (RpfNativeBridge.IsAvailable)
            {
                progress?.Report("Дефрагментация через Rust-движок...");
                int status = RpfNativeBridge.NativeStatusFallbackRequired;
                long origLen = 0, newLen = 0, filesWritten = 0;
                string[] preservedNested = null;
                string error = null;
                var ok = await Task.Run(() => RpfNativeBridge.TryRpfDefragment(
                    archivePath, cancellationToken, out status, out origLen, out newLen, out filesWritten, out preservedNested, out error), cancellationToken);
                if (ok)
                {
                    await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
                    return JsonSerializer.Serialize(new { originalSize = origLen, newSize = newLen, files = filesWritten, preservedNested, engine = "rust" });
                }
                if (status != RpfNativeBridge.NativeStatusFallbackRequired)
                {
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "Native defrag failed." : error);
                }
            }
            return await RunArchiveMutationAsync(archivePath, new[] { "defrag", archivePath, "--json" }, cancellationToken, progress);
        }

        public async Task<int> RecoverArchiveAsync(string archivePath, CancellationToken cancellationToken)
        {
            var changed = await Task.Run(() => RpfNativeBridge.RecoverArchive(archivePath, cancellationToken),
                cancellationToken).ConfigureAwait(false);
            if (changed > 0) await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None).ConfigureAwait(false);
            return changed;
        }

        internal readonly record struct ArchiveFixResult(int? Scanned, int? Fixed, int? AlreadyEncrypted)
        {
            internal bool Changed => Fixed != 0;
        }

        public async Task<ArchiveFixResult> FullFixAsync(string archivePath, CancellationToken cancellationToken)
        {
            if (RpfNativeBridge.IsAvailable)
            {
                var data = await Task.Run(() =>
                {
                    var ok = RpfNativeBridge.TryNativeArchiveFullFix(archivePath, cancellationToken, out var scanned, out var fixedCount, out var alreadyEncrypted, out var error);
                    return (ok, scanned, fixedCount, alreadyEncrypted, error);
                }, cancellationToken).ConfigureAwait(false);
                if (data.ok)
                {
                    if (data.fixedCount > 0) await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None).ConfigureAwait(false);
                    return new ArchiveFixResult(data.scanned, data.fixedCount, data.alreadyEncrypted);
                }
                if (!string.IsNullOrWhiteSpace(data.error))
                {
                    throw new InvalidOperationException(data.error);
                }
            }
            await RunArchiveMutationAsync(archivePath, new[] { "fullfix", archivePath, "--json" }, cancellationToken);
            return default;
        }

        private async Task<string> RunArchiveMutationAsync(string archivePath, IReadOnlyList<string> arguments, CancellationToken cancellationToken, IProgress<string> progress = null)
        {
            try
            {
                return await RunAsync(arguments, cancellationToken, progress);
            }
            finally
            {
                await InvalidateBrowseCacheAsync(archivePath, CancellationToken.None);
            }
        }

        public async Task<List<RpfSearchResult>> SearchAsync(string root, string query, string extension, string pathFilter,
            long? minSize, long? maxSize, IProgress<string> progress, CancellationToken cancellationToken)
        {
            var collected = new List<RpfSearchResult>();
            await SearchStreamAsync(
                root,
                query,
                extension,
                pathFilter,
                minSize,
                maxSize,
                batch => collected.AddRange(batch),
                progress,
                cancellationToken).ConfigureAwait(false);
            return collected;
        }

        public async Task<int> SearchStreamAsync(
            string root,
            string query,
            string extension,
            string pathFilter,
            long? minSize,
            long? maxSize,
            Action<IReadOnlyList<RpfSearchResult>> onBatch,
            IProgress<string> progress,
            CancellationToken cancellationToken,
            int batchSize = 64)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var context = contextProvider.GetContext();
            var effectiveBatchSize = batchSize <= 0 ? 64 : batchSize;

            if (RpfNativeBridge.IsAvailable)
            {
                var nativeCount = await TrySearchNativeAsync(
                    root,
                    query,
                    extension,
                    pathFilter,
                    minSize,
                    maxSize,
                    context,
                    effectiveBatchSize,
                    onBatch,
                    progress,
                    cancellationToken).ConfigureAwait(false);
                if (nativeCount.HasValue) return nativeCount.Value;
            }

            if (string.IsNullOrEmpty(executablePath) || !File.Exists(executablePath))
            {
                throw new FileNotFoundException("Не найден rpfcli.exe. Сначала соберите CodeWalker.CLI или положите rpfcli.exe рядом с WPF приложением.", executablePath);
            }

            if (!ContainsControlSeparator(root) &&
                !ContainsControlSeparator(query) &&
                !ContainsControlSeparator(extension) &&
                !ContainsControlSeparator(pathFilter) &&
                !ContainsControlSeparator(context?.GtaPath))
            {
                var streamedCount = await TrySearchViaWorkerAsync(
                    root,
                    query,
                    extension,
                    pathFilter,
                    minSize,
                    maxSize,
                    context,
                    batchSize,
                    onBatch,
                    progress,
                    cancellationToken).ConfigureAwait(false);
                if (streamedCount.HasValue) return streamedCount.Value;
            }

            var arguments = new List<string> { "search", root, query ?? string.Empty, "--json" };
            if (!string.IsNullOrWhiteSpace(extension)) { arguments.Add("--ext"); arguments.Add(extension); }
            if (!string.IsNullOrWhiteSpace(pathFilter)) { arguments.Add("--path-filter"); arguments.Add(pathFilter); }
            if (minSize.HasValue) { arguments.Add("--min-size"); arguments.Add(minSize.Value.ToString(CultureInfo.InvariantCulture)); }
            if (maxSize.HasValue) { arguments.Add("--max-size"); arguments.Add(maxSize.Value.ToString(CultureInfo.InvariantCulture)); }
            var json = await RunAsync(arguments, cancellationToken, progress).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("results", out var results)) return 0;
            var parsed = ParseSearchResults(results);
            if (parsed.Count > 0) onBatch?.Invoke(parsed);
            return parsed.Count;
        }

        private async Task<int?> TrySearchNativeAsync(
            string rootPath,
            string query,
            string extension,
            string pathFilter,
            long? minSize,
            long? maxSize,
            RpfCliContext context,
            int batchSize,
            Action<IReadOnlyList<RpfSearchResult>> onBatch,
            IProgress<string> progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(rootPath)) return null;

            if (File.Exists(rootPath))
            {
                progress?.Report("[search] scanning " + rootPath);
                var (ok, rows, error) = await Task.Run(() =>
                {
                    var res = RpfNativeBridge.TrySearchArchives(
                        new[] { rootPath },
                        query,
                        extension,
                        pathFilter,
                        minSize,
                        maxSize,
                        context?.GtaPath,
                        context?.IsGen9 == true,
                        cancellationToken,
                        out var parsed,
                        out var err);
                    return (res, parsed, err);
                }, cancellationToken).ConfigureAwait(false);

                if (ok && rows != null)
                {
                    RpfNativeBridge.EmitBatches(rows, batchSize, onBatch, cancellationToken);
                    return rows.Count;
                }
                if (!string.IsNullOrWhiteSpace(error)) throw new InvalidOperationException(error);
                return null;
            }

            if (Directory.Exists(rootPath))
            {
                List<(string Name, string Path, long Size)> physHits = null;
                List<string> rpfArchives = null;
                var physOk = await Task.Run(() => RpfNativeBridge.TrySearchPhysical(
                    rootPath, query, extension, pathFilter, minSize, maxSize, cancellationToken, out physHits, out rpfArchives),
                    cancellationToken).ConfigureAwait(false);
                if (!physOk) return null;

                var totalCount = 0;
                if (physHits != null && physHits.Count > 0)
                {
                    var mapped = new List<RpfSearchResult>(physHits.Count);
                    for (var i = 0; i < physHits.Count; i++)
                    {
                        var h = physHits[i];
                        mapped.Add(new RpfSearchResult
                        {
                            Type = "file",
                            Name = h.Name,
                            Path = h.Path,
                            Archive = h.Path,
                            Size = h.Size
                        });
                    }
                    RpfNativeBridge.EmitBatches(mapped, batchSize, onBatch, cancellationToken);
                    totalCount += mapped.Count;
                }

                if (rpfArchives != null && rpfArchives.Count > 0)
                {
                    const int chunkSize = 48;
                    for (var start = 0; start < rpfArchives.Count; start += chunkSize)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var count = Math.Min(chunkSize, rpfArchives.Count - start);
                        var chunk = rpfArchives.GetRange(start, count);
                        progress?.Report($"[search] archive {start + count}/{rpfArchives.Count}: {chunk[^1]}");

                        var (ok, archiveRows, archiveErr) = await Task.Run(() =>
                        {
                            var res = RpfNativeBridge.TrySearchArchives(
                                chunk,
                                query,
                                extension,
                                pathFilter,
                                minSize,
                                maxSize,
                                context?.GtaPath,
                                context?.IsGen9 == true,
                                cancellationToken,
                                out var parsed,
                                out var err);
                            return (res, parsed, err);
                        }, cancellationToken).ConfigureAwait(false);

                        if (ok && archiveRows != null)
                        {
                            RpfNativeBridge.EmitBatches(archiveRows, batchSize, onBatch, cancellationToken);
                            totalCount += archiveRows.Count;
                        }
                        else if (!string.IsNullOrWhiteSpace(archiveErr))
                        {
                            progress?.Report("[search-error] " + chunk[0] + ": " + archiveErr);
                        }
                    }
                }

                return totalCount;
            }

            return null;
        }

        private async Task<int?> TrySearchViaWorkerAsync(
            string rootPath,
            string query,
            string extension,
            string pathFilter,
            long? minSize,
            long? maxSize,
            RpfCliContext context,
            int batchSize,
            Action<IReadOnlyList<RpfSearchResult>> onBatch,
            IProgress<string> progress,
            CancellationToken cancellationToken)
        {
            await searchWorker.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    searchWorker.EnsureStartedLocked(executablePath, disposed);

                    var id = NextRequestId();
                    var requestLine = string.Join("\t",
                        "SEARCH",
                        id,
                        rootPath ?? string.Empty,
                        query ?? string.Empty,
                        extension ?? string.Empty,
                        pathFilter ?? string.Empty,
                        minSize.HasValue ? minSize.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
                        maxSize.HasValue ? maxSize.Value.ToString(CultureInfo.InvariantCulture) : string.Empty,
                        context?.GtaPath ?? string.Empty,
                        context?.IsGen9 == true ? "1" : "0",
                        string.Empty,
                        (batchSize <= 0 ? 64 : batchSize).ToString(CultureInfo.InvariantCulture));

                    var emittedAnyBatch = false;
                    try
                    {
                        using var registration = cancellationToken.Register(() => searchWorker.Reset());
                        await searchWorker.Input.WriteLineAsync(requestLine).ConfigureAwait(false);
                        await searchWorker.Input.FlushAsync().ConfigureAwait(false);

                        while (true)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var responseLine = await searchWorker.Output.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                            if (responseLine == null)
                            {
                                searchWorker.Reset();
                                if (!emittedAnyBatch && attempt == 0) break;
                                return null;
                            }

                            using var document = JsonDocument.Parse(responseLine);
                            var root = document.RootElement;
                            var kind = root.TryGetProperty("kind", out var kindProp) ? kindProp.GetString() : null;
                            if (kind == "progress")
                            {
                                var message = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() : null;
                                if (!string.IsNullOrEmpty(message)) progress?.Report(message);
                                continue;
                            }

                            if (kind == "batch")
                            {
                                if (root.TryGetProperty("results", out var resultsProp))
                                {
                                    var batch = ParseSearchResults(resultsProp);
                                    if (batch.Count > 0)
                                    {
                                        emittedAnyBatch = true;
                                        onBatch?.Invoke(batch);
                                    }
                                }
                                continue;
                            }

                            if (kind == "done")
                            {
                                var ok = root.TryGetProperty("ok", out var okProp) && okProp.ValueKind == JsonValueKind.True;
                                if (!ok)
                                {
                                    var error = root.TryGetProperty("error", out var errProp) ? errProp.GetString() : null;
                                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(error) ? "rpfcli search завершился с ошибкой" : error);
                                }
                                return root.TryGetProperty("count", out var countProp) ? countProp.GetInt32() : 0;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        searchWorker.Reset();
                        throw;
                    }
                    catch (InvalidOperationException)
                    {
                        throw;
                    }
                    catch
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            searchWorker.Reset();
                            throw new OperationCanceledException(cancellationToken);
                        }
                        searchWorker.Reset();
                        if (!emittedAnyBatch && attempt == 0) continue;
                        return null;
                    }
                }

                return null;
            }
            finally
            {
                searchWorker.Gate.Release();
            }
        }

        private static List<RpfSearchResult> ParseSearchResults(JsonElement results)
        {
            var list = new List<RpfSearchResult>();
            foreach (var item in results.EnumerateArray())
            {
                list.Add(new RpfSearchResult
                {
                    Type = item.GetProperty("type").GetString() ?? string.Empty,
                    Name = item.GetProperty("name").GetString() ?? string.Empty,
                    Path = item.GetProperty("path").GetString() ?? string.Empty,
                    Archive = item.GetProperty("archive").GetString() ?? string.Empty,
                    Size = item.TryGetProperty("size", out var size) ? size.GetInt64() : 0
                });
            }
            return list;
        }

        private async Task<string> RunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, IProgress<string> progress = null)
        {
            if (string.IsNullOrEmpty(executablePath) || !File.Exists(executablePath))
            {
                throw new FileNotFoundException("Не найден rpfcli.exe. Сначала соберите CodeWalker.CLI или положите rpfcli.exe рядом с WPF приложением.", executablePath);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var actualArguments = arguments.ToList();
            // Resolve the context for every invocation so a newly selected GTA
            // folder takes effect immediately, without rebuilding the backend.
            contextProvider.GetContext()?.AppendArguments(actualArguments);
            var cooperativeMutation = actualArguments.Count > 0 && (actualArguments[0] == "import-many" || actualArguments[0] == "delete-many" || actualArguments[0] == "move-many");
            var cancelFile = cooperativeMutation ? Path.Combine(Path.GetTempPath(), "rpfcli-cancel-" + Guid.NewGuid().ToString("N") + ".flag") : null;
            if (cooperativeMutation) { actualArguments.Add("--cancel-file"); actualArguments.Add(cancelFile); }
            if (actualArguments.Count > 0 && actualArguments[0] == "delete-many" &&
                executablePath.Length + actualArguments.Sum(argument => (long)argument.Length + argument.Count(c => c == '"' || c == '\\') + 3) >= 32765)
            {
                throw new InvalidOperationException("Список удаления превышает лимит командной строки резервного движка. Откройте копию архива в формате OPEN с включённым Rust-движком или уменьшите выделение.");
            }
            var executionToken = cooperativeMutation ? CancellationToken.None : cancellationToken;
            var startInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in actualArguments) startInfo.ArgumentList.Add(argument);

            AppLog.Write("CLI START: " + executablePath + " " + string.Join(" ", actualArguments));
            try
            {
                using var process = new Process { StartInfo = startInfo };
                process.Start();
                using var cancellationRegistration = cancellationToken.Register(() =>
                {
                    if (cooperativeMutation)
                    {
                        try { File.WriteAllText(cancelFile, "cancel"); } catch { }
                    }
                    else
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            try { if (!process.HasExited) process.Kill(true); } catch { }
                        });
                    }
                });
                var stdoutTask = process.StandardOutput.ReadToEndAsync(executionToken);
                var stderrTask = Task.Run(async () =>
                {
                    var lines = new List<string>();
                    while (await process.StandardError.ReadLineAsync(executionToken) is string line)
                    {
                        lines.Add(line);
                        progress?.Report(line);
                    }
                    return string.Join(Environment.NewLine, lines);
                }, executionToken);
                await process.WaitForExitAsync(executionToken);
                var stdout = await stdoutTask;
                var stderr = await stderrTask;
                if (cooperativeMutation && cancellationToken.IsCancellationRequested) throw new OperationCanceledException(cancellationToken);
                if (process.ExitCode != 0)
                {
                    var detail = BuildFailureMessage(process.ExitCode, stdout, stderr);
                    AppLog.Write("CLI FAIL " + process.ExitCode + ": " + detail +
                        (string.IsNullOrWhiteSpace(stdout) ? string.Empty : Environment.NewLine + "STDOUT: " + stdout.Trim()));
                    throw new InvalidOperationException(detail);
                }
                AppLog.Write("CLI OK: " + arguments[0] + ", stdout=" + stdout.Length + " chars");
                return stdout;
            }
            finally { if (!string.IsNullOrWhiteSpace(cancelFile)) try { File.Delete(cancelFile); } catch { } }
        }

        private static string BuildFailureMessage(int exitCode, string stdout, string stderr)
        {
            if (!string.IsNullOrWhiteSpace(stderr)) return stderr.Trim();
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                try
                {
                    using var document = JsonDocument.Parse(stdout);
                    var root = document.RootElement;
                    if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                    {
                        var messages = errors.EnumerateArray().Select(value => value.ToString()).Where(value => !string.IsNullOrWhiteSpace(value)).Take(6);
                        return "Не удалось обработать часть файлов:" + Environment.NewLine + string.Join(Environment.NewLine, messages);
                    }
                    if (root.TryGetProperty("matched", out var matched) && matched.GetInt32() == 0)
                        return "По выбранному пути файлы не найдены.";
                }
                catch (JsonException) { }
                var compact = stdout.Trim();
                if (compact.Length <= 800) return compact;
            }
            return "rpfcli завершился с кодом " + exitCode;
        }

        private static string ResolveExecutablePath()
        {
            var fromEnvironment = Environment.GetEnvironmentVariable("RPFCLI_PATH");
            if (!string.IsNullOrWhiteSpace(fromEnvironment) && File.Exists(fromEnvironment)) return Path.GetFullPath(fromEnvironment);

            var besideApplication = ConverterExecutable.Cli;
            if (File.Exists(besideApplication)) return besideApplication;

            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                var candidate = Path.Combine(directory.FullName, "CodeWalker.CLI", "bin", "Debug", "net10.0-windows", "rpfcli.exe");
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(directory.FullName, "CODEWALKER-main", "CodeWalker.CLI", "bin", "Debug", "net10.0-windows", "rpfcli.exe");
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(directory.FullName, "CodeWalker.CLI", "bin", "Debug", "net48", "rpfcli.exe");
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(directory.FullName, "CODEWALKER-main", "CodeWalker.CLI", "bin", "Debug", "net48", "rpfcli.exe");
                if (File.Exists(candidate)) return candidate;
                directory = directory.Parent;
            }
            return besideApplication;
        }
    }

    internal sealed class RpfSearchResult
    {
        public string Type { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string Archive { get; set; } = string.Empty;
        public long Size { get; set; }
        public string SizeText => Size <= 0 ? "—" : Size >= 1073741824 ? (Size / 1073741824d).ToString("0.##") + " GB" :
            Size >= 1048576 ? (Size / 1048576d).ToString("0.##") + " MB" : Size >= 1024 ? (Size / 1024d).ToString("0.##") + " KB" : Size + " B";
    }

    internal sealed class RpfArchiveInfo
    {
        public string Name { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public long FileSize { get; set; }
        public long Version { get; set; }
        public string Encryption { get; set; } = string.Empty;
        public long EntryCount { get; set; }
        public long FileCount { get; set; }
        public long FolderCount { get; set; }
        public long ResourceCount { get; set; }
        public long GrandTotalRpf { get; set; }
        public long GrandTotalFiles { get; set; }
        public long GrandTotalFolders { get; set; }
    }

    internal sealed class RpfNode
    {
        internal sealed class ChildEntries
        {
            public List<RpfNode> Directories { get; } = new List<RpfNode>();
            public List<RpfNode> Files { get; } = new List<RpfNode>();
        }

        private ChildEntries children = new ChildEntries();
        internal ChildEntries ChildrenSnapshot => Volatile.Read(ref children);
        public string Name { get; internal set; } = string.Empty;
        public string Path { get; internal set; } = string.Empty;
        public string Type { get; internal set; } = "dir";
        public long Size { get; internal set; }
        public List<RpfNode> Directories => ChildrenSnapshot.Directories;
        public List<RpfNode> Files => ChildrenSnapshot.Files;
        public RpfNode Parent { get; internal set; }
        public string SourcePath { get; private set; } = string.Empty;
        public DateTime? LastWriteTimeUtc { get; private set; }
        public bool HasChildren { get; internal set; }
        public bool IsLoaded { get; internal set; }
        public bool IsContainer => Type == "dir" || Type == "physical-dir" || Type == "rpf" ||
            (Type == "physical-file" && Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase));
        public bool IsPhysicalDirectory => Type == "physical-dir";
        public bool IsPhysicalFile => Type == "physical-file";

        public static RpfNode FromPhysicalDirectory(string directoryPath, string displayName = null)
        {
            var fullPath = System.IO.Path.GetFullPath(directoryPath);
            var folderName = displayName ?? System.IO.Path.GetFileName(fullPath.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar));
            if (string.IsNullOrEmpty(folderName)) folderName = fullPath;

            var node = new RpfNode
            {
                Name = folderName,
                Path = fullPath,
                SourcePath = fullPath,
                Type = "physical-dir",
                IsLoaded = true
            };

            if (RpfNativeBridge.TryListDirectory(fullPath, out var nativeDirs, out var nativeFiles))
            {
                var basePrefix = fullPath.EndsWith("\\", StringComparison.Ordinal) ? fullPath : fullPath + "\\";
                node.Directories.Capacity = nativeDirs.Count;
                foreach (var dir in nativeDirs)
                {
                    var childPath = basePrefix + dir.Name;
                    node.Directories.Add(new RpfNode
                    {
                        Name = dir.Name,
                        Path = childPath,
                        SourcePath = childPath,
                        LastWriteTimeUtc = dir.LastWriteTimeUtc,
                        Type = "physical-dir",
                        HasChildren = true,
                        IsLoaded = false,
                        Parent = node
                    });
                }

                node.Files.Capacity = nativeFiles.Count;
                foreach (var file in nativeFiles)
                {
                    var childPath = basePrefix + file.Name;
                    var isRpf = file.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase);
                    node.Files.Add(new RpfNode
                    {
                        Name = file.Name,
                        Path = childPath,
                        SourcePath = childPath,
                        LastWriteTimeUtc = file.LastWriteTimeUtc,
                        Type = "physical-file",
                        Size = file.Size,
                        HasChildren = isRpf,
                        IsLoaded = !isRpf,
                        Parent = node
                    });
                }

                node.HasChildren = node.Directories.Count > 0 || node.Files.Count > 0;
                return node;
            }

            try
            {
                var info = new DirectoryInfo(fullPath);
                var entries = info.EnumerateFileSystemInfos()
                    .OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(value => value.Name, StringComparer.Ordinal);
                foreach (var entry in entries)
                {
                    var file = entry as FileInfo;
                    var isDirectory = file == null;
                    var isRpf = !isDirectory && entry.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase);
                    var child = new RpfNode
                    {
                        Name = entry.Name,
                        Path = entry.FullName,
                        SourcePath = entry.FullName,
                        LastWriteTimeUtc = entry.LastWriteTimeUtc,
                        Type = isDirectory ? "physical-dir" : "physical-file",
                        Size = file?.Length ?? 0,
                        HasChildren = isDirectory || isRpf,
                        IsLoaded = !isDirectory && !isRpf,
                        Parent = node
                    };
                    (isDirectory ? node.Directories : node.Files).Add(child);
                }
            }
            catch (UnauthorizedAccessException) { }
            node.HasChildren = node.Directories.Count > 0 || node.Files.Count > 0;
            return node;
        }

        public static RpfNode FromJson(JsonElement element)
        {
            var node = new RpfNode
            {
                Name = ReadString(element, "name"),
                Path = ReadString(element, "path"),
                Type = ReadString(element, "type", "dir"),
                Size = ReadInt64(element, "size"),
                HasChildren = ReadBool(element, "hasChildren")
            };
            node.IsLoaded = element.TryGetProperty("directories", out _) || element.TryGetProperty("files", out _);
            if (element.TryGetProperty("directories", out var directories))
            {
                foreach (var child in directories.EnumerateArray())
                {
                    var parsed = FromJson(child);
                    parsed.Parent = node;
                    node.Directories.Add(parsed);
                }
            }
            if (element.TryGetProperty("files", out var files))
            {
                foreach (var child in files.EnumerateArray())
                {
                    var parsed = FromJson(child);
                    parsed.Parent = node;
                    node.Files.Add(parsed);
                }
            }
            if (!node.HasChildren) node.HasChildren = node.Directories.Count > 0 || node.Files.Count > 0;
            return node;
        }

        public void ApplyChildrenFrom(RpfNode loaded)
        {
            // Background readers may still be enumerating the previous projection.
            var next = loaded.ChildrenSnapshot;
            foreach (var child in next.Directories) child.Parent = this;
            foreach (var child in next.Files) child.Parent = this;
            Volatile.Write(ref children, next);
            HasChildren = next.Directories.Count > 0 || next.Files.Count > 0;
            IsLoaded = true;
        }

        private static string ReadString(JsonElement element, string property, string fallback = "")
        {
            return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? fallback
                : fallback;
        }

        private static long ReadInt64(JsonElement element, string property)
        {
            return element.TryGetProperty(property, out var value) && value.TryGetInt64(out var result) ? result : 0;
        }

        private static bool ReadBool(JsonElement element, string property) =>
            element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;
    }
}
