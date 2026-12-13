using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MoodleCourseDownloader.Core;

namespace MoodleCourseDownloader;

internal sealed class CourseFilePreview : UserControl
{
    private readonly WebView2 _browser = new() { Dock = DockStyle.Fill };
    private readonly CancellationTokenSource _disposeCancellation = new();

    private Task? _initializationTask;
    private Task? _activeShowTask;
    private TaskCompletionSource<bool>? _navigationCompletion;
    private ulong? _navigationId;
    private string? _temporaryDirectory;
    private string? _allowedFilePath;
    private bool _showInProgress;
    private bool _disposed;

    private readonly string _language;
    private string T(string key) => UiStrings.Render(UiMessage.L(key), _language);
    internal string FailureMessage { get; private set; }
    internal event EventHandler? ViewerFailed;

    internal CourseFilePreview(string language = UiStrings.Chinese)
    {
        _language = language;
        FailureMessage = T("preview.unsupported");
        Controls.Add(_browser);
    }

    internal Task ShowFileAsync(
        byte[] content,
        string extension,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(extension);

        if (_disposed || IsDisposed)
            throw new ObjectDisposedException(nameof(CourseFilePreview));
        if (_showInProgress)
            throw new InvalidOperationException("A file preview is already in progress.");

        string safeExtension = NormalizeExtension(extension);
        _showInProgress = true;

        CancellationTokenSource linkedCancellation =
            CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken,
                _disposeCancellation.Token);
        Task showTask = ShowFileCoreAsync(content, safeExtension, linkedCancellation.Token);
        _activeShowTask = showTask;
        return CompleteShowAsync(showTask, linkedCancellation);
    }

    private async Task ShowFileCoreAsync(
        byte[] content,
        string extension,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        FailureMessage = T("preview.cannotWriteTemp");
        string temporaryDirectory = GetTemporaryDirectory();
        string filePath = Path.Combine(temporaryDirectory, "content", $"preview-{Guid.NewGuid():N}{extension}");
        await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            await File.WriteAllBytesAsync(filePath, content, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        FailureMessage = T("preview.viewerFailed");
        await EnsureBrowserInitializedAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        FailureMessage = T("preview.cannotDisplay");
        _allowedFilePath = filePath;
        await NavigateToPreviewAsync(new Uri(filePath), cancellationToken);
    }

    private async Task CompleteShowAsync(Task showTask, CancellationTokenSource linkedCancellation)
    {
        try
        {
            await showTask;
        }
        finally
        {
            linkedCancellation.Dispose();
            _showInProgress = false;
            if (ReferenceEquals(_activeShowTask, showTask))
                _activeShowTask = null;
        }
    }

    private string GetTemporaryDirectory() => _temporaryDirectory ??= Path.GetFullPath(Path.Combine(
        Path.GetTempPath(), "MoodleCourseDownloader", $"Preview-{Guid.NewGuid():N}"));

    private Task EnsureBrowserInitializedAsync(CancellationToken cancellationToken)
    {
        if (_initializationTask is null)
        {
            string profileDirectory = Path.Combine(GetTemporaryDirectory(), "profile");
            _browser.CreationProperties = new CoreWebView2CreationProperties
            {
                IsInPrivateModeEnabled = true,
                UserDataFolder = profileDirectory
            };

            _initializationTask = InitializeBrowserAsync();
            _ = _initializationTask.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        return WaitForCompletionAsync(
            _initializationTask,
            cancellationToken,
            "WebView2 initialization");
    }

    private async Task InitializeBrowserAsync()
    {
        await _browser.EnsureCoreWebView2Async();
        if (_disposed || IsDisposed)
            throw new ObjectDisposedException(nameof(CourseFilePreview));

        CoreWebView2 core = _browser.CoreWebView2
            ?? throw new InvalidOperationException("WebView2 did not create a browser core.");
        if (!core.Profile.IsInPrivateModeEnabled)
            throw new InvalidOperationException("The preview browser profile is not InPrivate.");

        CoreWebView2Settings settings = core.Settings;
        settings.AreDevToolsEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsWebMessageEnabled = false;

        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.DownloadStarting += OnDownloadStarting;
        core.ProcessFailed += OnProcessFailed;
    }

    private async Task NavigateToPreviewAsync(Uri fileUri, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        _navigationCompletion = completion;
        _navigationId = null;

        using CancellationTokenRegistration stopRegistration = cancellationToken.Register(() =>
        {
            completion.TrySetCanceled(cancellationToken);
            StopBrowserForCancellation();
        });

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CoreWebView2 core = _browser.CoreWebView2
                ?? throw new InvalidOperationException("WebView2 is not initialized.");
            core.Navigate(fileUri.AbsoluteUri);
            await WaitForCompletionAsync(
                completion.Task,
                cancellationToken,
                "local preview navigation");
        }
        catch (TimeoutException)
        {
            StopBrowserForCancellation();
            throw;
        }
        finally
        {
            if (ReferenceEquals(_navigationCompletion, completion))
            {
                _navigationCompletion = null;
                _navigationId = null;
            }
        }
    }

    private static async Task WaitForCompletionAsync(
        Task operation,
        CancellationToken cancellationToken,
        string operationName)
    {
        using var timeoutCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutCancellation.Token);

        try
        {
            await operation.WaitAsync(linkedCancellation.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException exception) when (timeoutCancellation.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"{operationName} did not complete within 20 seconds.",
                exception);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (_disposed || !IsAllowedFileNavigation(e.Uri))
        {
            e.Cancel = true;
            _navigationCompletion?.TrySetException(
                new InvalidOperationException("The preview browser blocked navigation outside the current file."));
            return;
        }

        if (_navigationCompletion is not null)
            _navigationId = e.NavigationId;
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_disposed || e.ProcessFailedKind is not (CoreWebView2ProcessFailedKind.BrowserProcessExited or
            CoreWebView2ProcessFailedKind.RenderProcessExited or CoreWebView2ProcessFailedKind.RenderProcessUnresponsive))
            return;
        FailureMessage = T("preview.viewerStopped");
        _navigationCompletion?.TrySetException(new InvalidOperationException(FailureMessage));
        ViewerFailed?.Invoke(this, EventArgs.Empty);
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (_navigationCompletion is not { } completion || _navigationId != e.NavigationId)
            return;

        if (e.IsSuccess)
        {
            completion.TrySetResult(true);
        }
        else
        {
            completion.TrySetException(new InvalidOperationException(
                $"The local preview could not be loaded ({e.WebErrorStatus})."));
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
    }

    private void OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        e.Cancel = true;
        _navigationCompletion?.TrySetException(
            new InvalidOperationException("Downloads are disabled in the file preview."));
    }

    private bool IsAllowedFileNavigation(string address)
    {
        if (_allowedFilePath is null ||
            !Uri.TryCreate(address, UriKind.Absolute, out Uri? target) ||
            !target.IsFile ||
            !string.IsNullOrEmpty(target.Query))
        {
            return false;
        }

        try
        {
            return string.Equals(
                Path.GetFullPath(target.LocalPath),
                _allowedFilePath,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void StopBrowserForCancellation()
    {
        if (_disposed || IsDisposed)
            return;

        void Stop()
        {
            try
            {
                _browser.CoreWebView2?.Stop();
            }
            catch (Exception)
            {
                // A closing WebView may already have stopped or released its core.
            }
        }

        try
        {
            if (_browser.InvokeRequired)
                _browser.BeginInvoke((Action)Stop);
            else
                Stop();
        }
        catch (Exception)
        {
            // Cancellation must complete even if the control is already closing.
        }
    }

    private static string NormalizeExtension(string extension) =>
        extension.ToLowerInvariant() switch
        {
            ".pdf" => ".pdf",
            ".png" => ".png",
            ".jpg" => ".jpg",
            ".gif" => ".gif",
            ".bmp" => ".bmp",
            ".webp" => ".webp",
            _ => throw new ArgumentException("Unsupported preview file extension.", nameof(extension))
        };

    protected override void Dispose(bool disposing)
    {
        Task? activeShowTask = null;
        Task? initializationTask = null;
        string? temporaryDirectory = null;

        if (disposing && !_disposed)
        {
            _disposed = true;
            try
            {
                _disposeCancellation.Cancel();
            }
            catch (Exception)
            {
                // Disposal continues even if an in-flight cancellation callback fails.
            }

            activeShowTask = _activeShowTask;
            initializationTask = _initializationTask;
            temporaryDirectory = Interlocked.Exchange(ref _temporaryDirectory, null);
            DetachBrowserEvents();
        }

        try
        {
            base.Dispose(disposing);
        }
        finally
        {
            if (disposing)
            {
                _disposeCancellation.Dispose();
                if (temporaryDirectory is not null)
                    _ = CleanupTemporaryDataAsync(temporaryDirectory, activeShowTask, initializationTask);
            }
        }
    }

    private void DetachBrowserEvents()
    {
        try
        {
            if (_browser.CoreWebView2 is { } core)
            {
                core.NavigationStarting -= OnNavigationStarting;
                core.NavigationCompleted -= OnNavigationCompleted;
                core.NewWindowRequested -= OnNewWindowRequested;
                core.DownloadStarting -= OnDownloadStarting;
                core.ProcessFailed -= OnProcessFailed;
                core.Stop();
            }
        }
        catch (Exception)
        {
            // The base control still needs to release WebView2 during shutdown.
        }
    }

    private static async Task CleanupTemporaryDataAsync(
        string temporaryDirectory,
        Task? activeShowTask,
        Task? initializationTask)
    {
        try
        {
            if (activeShowTask is not null)
            {
                try
                {
                    await activeShowTask.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // A failed or canceled preview still needs its temporary files removed.
                }
            }

            await TryDeleteDirectoryAsync(Path.Combine(temporaryDirectory, "content"))
                .ConfigureAwait(false);

            if (initializationTask is not null)
            {
                try
                {
                    await initializationTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // WebView2 may still be unwinding initialization after disposal.
                }
            }

            await TryDeleteDirectoryAsync(Path.Combine(temporaryDirectory, "profile"))
                .ConfigureAwait(false);
            await TryDeleteDirectoryAsync(temporaryDirectory).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Temporary cleanup must not escape from control disposal.
        }
    }

    private static async Task TryDeleteDirectoryAsync(string directory)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await Task.Run(() => Directory.Delete(directory, recursive: true))
                    .ConfigureAwait(false);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            }
            catch (IOException)
            {
                return;
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
        }
    }
}
