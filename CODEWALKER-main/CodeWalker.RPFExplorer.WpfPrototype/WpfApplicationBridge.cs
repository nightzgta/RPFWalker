// CodeWalker.RPFExplorer.WpfPrototype/WpfApplicationBridge.cs
using CodeWalker.AI.Bridge;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    /// <summary>
    /// Phase 2 & Phase 5: Non-blocking Application Bridge connecting MCP tools and Named Pipe clients
    /// to the live WPF MainWindow and ModelViewerWindow instances via a bounded async task queue
    /// and Dispatcher.InvokeAsync (never blocking the main UI thread).
    /// </summary>
    internal sealed class WpfApplicationBridge : IApplicationBridge, IDisposable
    {
        private readonly MainWindow mainWindow;
        private readonly Channel<Func<Task>> queue = Channel.CreateBounded<Func<Task>>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        private readonly CancellationTokenSource cts = new CancellationTokenSource();
        private readonly Task workerTask;
        private volatile bool disposed;

        public WpfApplicationBridge(MainWindow mainWindow)
        {
            this.mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
            workerTask = Task.Run(ProcessQueueAsync);
        }

        public bool IsGuiConnected => !disposed && !mainWindow.Dispatcher.HasShutdownStarted;

        private async Task ProcessQueueAsync()
        {
            try
            {
                await foreach (var work in queue.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
                {
                    try
                    {
                        await work().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Individual work item exceptions are propagated through their TaskCompletionSource.
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private Task<T> EnqueueUiAsync<T>(Func<T> uiAction, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (disposed || mainWindow.Dispatcher.HasShutdownStarted)
            {
                tcs.TrySetException(new InvalidOperationException("RPF Walker GUI is shutting down."));
                return tcs.Task;
            }

            // The registration must live until the work completes (a `using var` here was disposed as soon as
            // this method returned, so cancelling a queued call never released the caller).
            var reg = ct.CanBeCanceled ? ct.Register(() => tcs.TrySetCanceled(ct)) : default;
            _ = tcs.Task.ContinueWith(_ => reg.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            async Task ExecuteAsync()
            {
                if (tcs.Task.IsCompleted) return;
                if (disposed || ct.IsCancellationRequested || mainWindow.Dispatcher.HasShutdownStarted)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }

                try
                {
                    var result = await mainWindow.Dispatcher.InvokeAsync(uiAction, DispatcherPriority.Normal, ct);
                    tcs.TrySetResult(result);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(ct);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }

            Enqueue(ExecuteAsync, tcs, ct);
            return tcs.Task;
        }

        internal Task<T> EnqueueUiTaskAsync<T>(Func<Task<T>> uiAsyncAction, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (disposed || mainWindow.Dispatcher.HasShutdownStarted)
            {
                tcs.TrySetException(new InvalidOperationException("RPF Walker GUI is shutting down."));
                return tcs.Task;
            }

            var reg = ct.CanBeCanceled ? ct.Register(() => tcs.TrySetCanceled(ct)) : default;
            _ = tcs.Task.ContinueWith(_ => reg.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            async Task ExecuteAsync()
            {
                if (tcs.Task.IsCompleted) return;
                if (disposed || ct.IsCancellationRequested || mainWindow.Dispatcher.HasShutdownStarted)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }

                Task<T> innerTask;
                try
                {
                    // Only the synchronous part (starting the UI operation) is serialized through the queue.
                    innerTask = await mainWindow.Dispatcher.InvokeAsync(uiAsyncAction, DispatcherPriority.Normal, ct);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                    return;
                }

                // Do NOT await the inner task here: it may run for a long time (opening/refreshing a 2 GB archive,
                // waiting up to 25 s for a model scene). Awaiting it blocked the single-reader queue, so every other
                // bridge call - including app.status used as a liveness check - hung and the GUI looked unreachable.
                _ = CompleteFromAsync(innerTask, tcs, ct);
            }

            Enqueue(ExecuteAsync, tcs, ct);
            return tcs.Task;
        }

        private static async Task CompleteFromAsync<T>(Task<T> innerTask, TaskCompletionSource<T> tcs, CancellationToken ct)
        {
            try
            {
                var result = await innerTask.ConfigureAwait(false);
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException)
            {
                tcs.TrySetCanceled(ct);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }

        private void Enqueue<T>(Func<Task> work, TaskCompletionSource<T> tcs, CancellationToken ct)
        {
            if (queue.Writer.TryWrite(work)) return;

            _ = Task.Run(async () =>
            {
                try
                {
                    await queue.Writer.WriteAsync(work, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetCanceled(ct);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
        }

        public Task<AppStatusSnapshot> GetStatusAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeStatusSnapshot(), ct);

        public Task<IReadOnlyList<OpenDocumentInfo>> GetOpenDocumentsAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeOpenDocumentsSnapshot(), ct);

        public Task<ActiveArchiveSnapshot> GetActiveArchiveAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeActiveArchiveSnapshot(), ct);

        public Task<ApplicationSettingsSnapshot> GetSettingsAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.GetBridgeSettingsSnapshot(), ct);

        public Task<bool> OpenArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            EnqueueUiTaskAsync(() => mainWindow.OpenArchiveFromBridgeAsync(archivePath), ct);

        public Task<bool> CloseArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            EnqueueUiAsync(() => mainWindow.CloseArchiveFromBridge(archivePath), ct);

        public Task<bool> RefreshArchiveInGuiAsync(string archivePath, CancellationToken ct = default) =>
            EnqueueUiTaskAsync(() => mainWindow.RefreshArchiveFromBridgeAsync(archivePath), ct);

        public Task<ViewerStateSnapshot> GetViewerStateAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() =>
            {
                var viewer = ModelViewerRegistry.GetActive();
                if (viewer == null)
                {
                    return new ViewerStateSnapshot
                    {
                        IsOpen = false,
                        IsSceneLoaded = false,
                        ActiveViewerCount = 0,
                        StatusText = "No Model Viewer window is currently open."
                    };
                }
                return viewer.GetAiStateSnapshot();
            }, ct);

        public Task<ViewerModelInfoSnapshot> GetViewerModelInfoAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiModelInfoSnapshot(), ct);

        public Task<ViewerGeometryInfoSnapshot> GetViewerGeometryInfoAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiGeometryInfoSnapshot(), ct);

        public Task<IReadOnlyList<ViewerMaterialInfoSnapshot>> GetViewerMaterialsAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiMaterialsSnapshot() ?? Array.Empty<ViewerMaterialInfoSnapshot>(), ct);

        public Task<IReadOnlyList<ViewerTextureRefSnapshot>> GetViewerTexturesAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiTexturesSnapshot() ?? Array.Empty<ViewerTextureRefSnapshot>(), ct);

        public Task<IReadOnlyList<ViewerShaderInfoSnapshot>> GetViewerShaderInfoAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiShadersSnapshot() ?? Array.Empty<ViewerShaderInfoSnapshot>(), ct);

        public Task<ViewerCameraStateSnapshot> GetViewerCameraStateAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() => ModelViewerRegistry.GetActive()?.GetAiCameraStateSnapshot(), ct);

        public Task<ViewerScreenshotResult> TakeViewerScreenshotAsync(string outputPath, int width, int height, bool includeBase64, CancellationToken ct = default) =>
            EnqueueUiAsync(() =>
            {
                var viewer = ModelViewerRegistry.GetActive();
                if (viewer == null)
                {
                    return new ViewerScreenshotResult
                    {
                        Success = false,
                        Error = "No Model Viewer window is currently open."
                    };
                }
                return viewer.CaptureAiScreenshot(outputPath, width, height, includeBase64);
            }, ct);

        public Task<ViewerStateSnapshot> LoadAssetInViewerAsync(string archivePath, string entryPath, string localFilePath, CancellationToken ct = default) =>
            EnqueueUiTaskAsync(() => mainWindow.LoadAssetInViewerFromBridgeAsync(archivePath, entryPath, localFilePath, ct), ct);

        public Task<bool> UnloadViewerAssetAsync(CancellationToken ct = default) =>
            EnqueueUiAsync(() =>
            {
                var viewer = ModelViewerRegistry.GetActive();
                if (viewer == null) return false;
                viewer.Close();
                return true;
            }, ct);

        public Task<bool> ConfirmAsync(string message, CancellationToken ct) =>
            EnqueueUiAsync(() => System.Windows.MessageBox.Show(mainWindow, message, "RPF Walker MCP",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes, ct);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            queue.Writer.TryComplete();
            try { cts.Cancel(); } catch { }
            // Work still sitting in the queue: run each item so its TaskCompletionSource is completed
            // (it sees HasShutdownStarted/cancellation and cancels) instead of leaving pipe clients hanging.
            while (queue.Reader.TryRead(out var pending))
            {
                try { _ = pending(); } catch { }
            }
        }
    }
}
