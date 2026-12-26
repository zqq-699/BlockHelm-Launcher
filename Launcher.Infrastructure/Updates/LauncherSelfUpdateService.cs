using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Minecraft;
using Microsoft.Extensions.Logging;

namespace Launcher.Infrastructure.Updates;

public sealed class LauncherSelfUpdateService : ILauncherSelfUpdateService, IDisposable
{
    private readonly object stateLock = new();
    private readonly HttpClient httpClient;
    private readonly bool ownsHttpClient;
    private readonly ILogger<LauncherSelfUpdateService>? logger;
    private readonly string baseDirectory;
    private readonly string? currentExecutablePath;
    private readonly int currentProcessId;
    private readonly Func<ProcessStartInfo, bool> startProcess;
    private readonly LauncherUpdateCacheCleaner cacheCleaner;
    private readonly ISettingsService? settingsService;
    private readonly IDownloadSpeedLimitState? downloadSpeedLimitState;
    private readonly IImportConcurrencyLimiter? limiter;
    private readonly long minimumSegmentedDownloadSize;
    private ActiveDownload? activeDownload;
    private ActiveDownload? retiringDownload;
    private StagedUpdate? stagedUpdate;
    private bool immediateUpdateApplied;

    public LauncherSelfUpdateService(
        HttpClient? httpClient = null,
        ILogger<LauncherSelfUpdateService>? logger = null,
        LauncherUpdateCacheCleaner? cacheCleaner = null,
        ISettingsService? settingsService = null,
        IDownloadSpeedLimitState? downloadSpeedLimitState = null,
        IImportConcurrencyLimiter? limiter = null)
        : this(
            httpClient,
            logger,
            AppContext.BaseDirectory,
            Environment.ProcessPath,
            Environment.ProcessId,
            StartProcess,
            cacheCleaner,
            settingsService,
            downloadSpeedLimitState,
            limiter,
            MinecraftDownloadRequestExecutor.MinimumSegmentedDownloadSize)
    {
    }

    public LauncherSelfUpdateService(
        HttpClient? httpClient,
        ILogger<LauncherSelfUpdateService>? logger,
        string baseDirectory,
        string? currentExecutablePath,
        int currentProcessId,
        Func<ProcessStartInfo, bool> startProcess,
        LauncherUpdateCacheCleaner? cacheCleaner = null,
        ISettingsService? settingsService = null,
        IDownloadSpeedLimitState? downloadSpeedLimitState = null,
        IImportConcurrencyLimiter? limiter = null,
        long minimumSegmentedDownloadSize = MinecraftDownloadRequestExecutor.MinimumSegmentedDownloadSize)
    {
        this.httpClient = LauncherHttpUserAgent.Apply(
            httpClient ?? MinecraftHttpClientFactory.CreateTransportClient());
        ownsHttpClient = httpClient is null;
        this.logger = logger;
        this.baseDirectory = baseDirectory;
        this.currentExecutablePath = currentExecutablePath;
        this.currentProcessId = currentProcessId;
        this.startProcess = startProcess;
        this.cacheCleaner = cacheCleaner ?? new LauncherUpdateCacheCleaner(baseDirectory);
        this.settingsService = settingsService;
        this.downloadSpeedLimitState = downloadSpeedLimitState;
        this.limiter = limiter;
        this.minimumSegmentedDownloadSize = minimumSegmentedDownloadSize;
    }

    public bool IsUpdateStaged(LauncherUpdateInfo update)
    {
        ArgumentNullException.ThrowIfNull(update);
        var key = BuildUpdateKey(update);
        lock (stateLock)
        {
            return stagedUpdate is { } staged
                && string.Equals(staged.Key, key, StringComparison.Ordinal)
                && File.Exists(staged.DownloadedPath);
        }
    }

    public async Task<bool> VerifyStagedUpdateAsync(
        LauncherUpdateInfo update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        var key = BuildUpdateKey(update);
        StagedUpdate? staged;
        lock (stateLock)
        {
            staged = stagedUpdate is { } current
                && string.Equals(current.Key, key, StringComparison.Ordinal)
                ? current
                : null;
        }

        if (staged is null)
            return false;

        return await VerifyStagedCandidateAsync(staged, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LauncherSelfUpdateStartResult> StageUpdateAsync(
        LauncherUpdateInfo update,
        IProgress<LauncherUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var diagnosticOperation = DownloadDiagnostics.BeginOperation(logger, "LauncherUpdateStage");
        if (!update.CanAutoInstall)
            return LauncherSelfUpdateStartResult.Failed("The update asset metadata is incomplete.");

        try
        {
            var downloadPath = await EnsureDownloadedAsync(update, progress, cancellationToken)
                .ConfigureAwait(false);
            return LauncherSelfUpdateStartResult.Success(downloadPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(
                exception,
                "Background launcher update staging failed. Version={Version} ErrorType={ErrorType} HResult={HResult}",
                update.Version,
                exception.GetType().Name,
                exception.HResult);
            return LauncherSelfUpdateStartResult.Failed("The launcher update could not be staged.");
        }
    }

    public async Task<LauncherSelfUpdateStartResult> StartUpdateAsync(
        LauncherUpdateInfo update,
        IProgress<LauncherUpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var diagnosticOperation = DownloadDiagnostics.BeginOperation(logger, "LauncherUpdate");
        if (!update.CanAutoInstall)
            return LauncherSelfUpdateStartResult.Failed("The update asset metadata is incomplete.");
        if (string.IsNullOrWhiteSpace(currentExecutablePath))
            return LauncherSelfUpdateStartResult.Failed("Current launcher executable path is unavailable.");

        string? downloadPath = null;
        try
        {
            downloadPath = await EnsureDownloadedAsync(update, progress, cancellationToken)
                .ConfigureAwait(false);
            var startInfo = CreateApplyProcessStartInfo(downloadPath, restart: true);
            if (!startProcess(startInfo))
            {
                ClearStagedIfPathMatches(downloadPath);
                cacheCleaner.CleanupCachedUpdater(downloadPath);
                return LauncherSelfUpdateStartResult.Failed("Failed to start update apply mode.");
            }

            lock (stateLock)
            {
                immediateUpdateApplied = true;
                stagedUpdate = null;
            }

            logger?.LogInformation(
                "Launcher update apply mode started. Version={Version}",
                update.Version);
            return LauncherSelfUpdateStartResult.Success(downloadPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (downloadPath is not null)
            {
                ClearStagedIfPathMatches(downloadPath);
                cacheCleaner.CleanupCachedUpdater(downloadPath);
            }
            logger?.LogWarning(exception, "Launcher self update verification or startup failed. ErrorType={ErrorType} HResult={HResult}", exception.GetType().Name, exception.HResult);
            return LauncherSelfUpdateStartResult.Failed("The launcher update could not be verified or started.");
        }
    }

    public void CancelStagedUpdate()
    {
        ActiveDownload? activeToCancel;
        lock (stateLock)
        {
            activeToCancel = activeDownload;
            if (activeDownload is not null)
                retiringDownload = activeDownload;
            activeDownload = null;
            stagedUpdate = null;
        }

        activeToCancel?.Cancel();
    }

    public bool TryApplyStagedUpdateOnExit(string currentVersion, bool restart = false)
    {
        ActiveDownload? activeToCancel;
        StagedUpdate? staged;
        lock (stateLock)
        {
            activeToCancel = activeDownload;
            if (activeDownload is not null)
                retiringDownload = activeDownload;
            activeDownload = null;
            if (immediateUpdateApplied)
            {
                staged = null;
            }
            else
            {
                staged = stagedUpdate;
                stagedUpdate = null;
            }
        }

        activeToCancel?.Cancel();

        if (staged is null || string.IsNullOrWhiteSpace(currentExecutablePath))
            return false;

        try
        {
            if (staged.Update.VersionCode > 0
                && RemoteManifestLauncherUpdateService.TryCalculateVersionCode(currentVersion, out var currentVersionCode)
                && staged.Update.VersionCode <= currentVersionCode)
            {
                logger?.LogInformation(
                    "Skipping staged launcher update on exit because current version is up to date. CurrentVersionCode={CurrentVersionCode} StagedVersionCode={StagedVersionCode}",
                    currentVersionCode,
                    staged.Update.VersionCode);
                return false;
            }

            if (!File.Exists(staged.DownloadedPath))
            {
                logger?.LogWarning("Staged launcher update file was missing during exit. Version={Version}", staged.Update.Version);
                return false;
            }

            var integrity = new DownloadIntegrityExpectation(
                staged.Update.SizeBytes,
                [(HashAlgorithmName.SHA256, staged.Update.Sha256)]);
            if (!integrity.VerifyFile(staged.DownloadedPath, CancellationToken.None))
            {
                logger?.LogWarning("Staged launcher update failed integrity verification during exit. Version={Version}", staged.Update.Version);
                cacheCleaner.CleanupCachedUpdater(staged.DownloadedPath);
                return false;
            }

            var startInfo = CreateApplyProcessStartInfo(
                staged.DownloadedPath,
                restart: restart);
            if (!startProcess(startInfo))
            {
                logger?.LogWarning(
                    "Failed to start launcher update apply mode on exit. Version={Version} Restart={Restart}",
                    staged.Update.Version,
                    restart);
                return false;
            }

            logger?.LogInformation(
                "Launcher update apply mode started on exit. Version={Version} Restart={Restart}",
                staged.Update.Version,
                restart);
            return true;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Failed to apply staged launcher update on exit. Version={Version}", staged.Update.Version);
            return false;
        }
    }

    public void Dispose()
    {
        CancelStagedUpdate();
        if (ownsHttpClient)
            httpClient.Dispose();
    }

    private async Task<string> EnsureDownloadedAsync(
        LauncherUpdateInfo update,
        IProgress<LauncherUpdateDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        var key = BuildUpdateKey(update);
        StagedUpdate? stagedCandidate;
        lock (stateLock)
        {
            stagedCandidate = stagedUpdate is { } current
                && string.Equals(current.Key, key, StringComparison.Ordinal)
                ? current
                : null;
        }

        if (stagedCandidate is not null
            && await VerifyStagedCandidateAsync(stagedCandidate, cancellationToken).ConfigureAwait(false))
        {
            progress?.Report(new LauncherUpdateDownloadProgress(update.SizeBytes, update.SizeBytes));
            return stagedCandidate.DownloadedPath;
        }

        ActiveDownload? download = null;
        ActiveDownload? obsoleteDownload = null;
        string? alreadyReadyPath = null;

        lock (stateLock)
        {
            if (stagedUpdate is { } staged
                && string.Equals(staged.Key, key, StringComparison.Ordinal)
                && File.Exists(staged.DownloadedPath))
            {
                alreadyReadyPath = staged.DownloadedPath;
            }
            else if (activeDownload is not null
                && string.Equals(activeDownload.Key, key, StringComparison.Ordinal)
                && !activeDownload.Task.IsCompleted)
            {
                download = activeDownload;
            }
            else
            {
                obsoleteDownload = activeDownload ?? retiringDownload;
                retiringDownload = null;
                stagedUpdate = null;
                download = CreateActiveDownload(key, update, obsoleteDownload);
                activeDownload = download;
            }
        }

        if (alreadyReadyPath is not null)
        {
            progress?.Report(new LauncherUpdateDownloadProgress(update.SizeBytes, update.SizeBytes));
            return alreadyReadyPath;
        }

        download!.AddListener(progress);
        obsoleteDownload?.Cancel();

        try
        {
            return await download.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            download.RemoveListener(progress);
        }
    }

    private async Task<bool> VerifyStagedCandidateAsync(
        StagedUpdate staged,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(staged.DownloadedPath))
        {
            ClearStagedIfSame(staged);
            return false;
        }

        try
        {
            var integrity = new DownloadIntegrityExpectation(
                staged.Update.SizeBytes,
                [(HashAlgorithmName.SHA256, staged.Update.Sha256)]);
            if (await integrity.VerifyFileAsync(staged.DownloadedPath, cancellationToken).ConfigureAwait(false))
                return true;

            logger?.LogWarning(
                "Staged launcher update failed integrity verification and will be discarded. Version={Version}",
                staged.Update.Version);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(
                exception,
                "Failed to read staged launcher update for integrity verification; discarding cached package. Version={Version}",
                staged.Update.Version);
        }

        ClearStagedIfSame(staged, deleteFileIfIdle: true);
        return false;
    }

    private ActiveDownload CreateActiveDownload(
        string key,
        LauncherUpdateInfo update,
        ActiveDownload? previousDownload)
    {
        var cts = new CancellationTokenSource();
        ActiveDownload? created = null;
        var task = Task.Run(async () =>
        {
            try
            {
                if (previousDownload is not null)
                {
                    previousDownload.Cancel();
                    await ObserveBackgroundTaskAsync(previousDownload.Task).ConfigureAwait(false);
                }

                cts.Token.ThrowIfCancellationRequested();
                cacheCleaner.CleanupStaleCache(currentExecutablePath);
                var path = await DownloadUpdateExecutableAsync(
                    update,
                    update.EffectiveDownloadUrls,
                    (downloaded, total) => created?.ReportProgress(new LauncherUpdateDownloadProgress(downloaded, total)),
                    cts.Token).ConfigureAwait(false);
                created?.ReportProgress(new LauncherUpdateDownloadProgress(update.SizeBytes, update.SizeBytes));
                bool committed;
                lock (stateLock)
                {
                    if (ReferenceEquals(activeDownload, created))
                    {
                        stagedUpdate = new StagedUpdate(key, update, path);
                        activeDownload = null;
                        committed = true;
                    }
                    else
                    {
                        committed = false;
                    }
                }

                if (!committed)
                    throw new OperationCanceledException("The launcher update download was canceled or superseded before completion.");

                return path;
            }
            catch
            {
                lock (stateLock)
                {
                    if (ReferenceEquals(activeDownload, created))
                        activeDownload = null;
                }
                throw;
            }
            finally
            {
                lock (stateLock)
                {
                    if (ReferenceEquals(retiringDownload, created))
                        retiringDownload = null;
                }
                cts.Dispose();
            }
        });
        created = new ActiveDownload(key, task, cts);
        _ = ObserveBackgroundTaskAsync(task);
        return created;
    }

    private static async Task ObserveBackgroundTaskAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Callers observe exceptions via WaitAsync; swallow unobserved background failures.
        }
    }

    private ProcessStartInfo CreateApplyProcessStartInfo(string downloadPath, bool restart)
    {
        var logDirectory = Path.Combine(baseDirectory, LauncherApplicationIdentity.StorageDirectoryName, "log");
        Directory.CreateDirectory(logDirectory);
        var startInfo = new ProcessStartInfo
        {
            FileName = downloadPath,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        if (DownloadDiagnostics.Capture().TryGetValue("OperationId", out var operationId) && operationId is string id)
            startInfo.Environment["BLOCKHELM_UPDATE_OPERATION_ID"] = id;
        startInfo.ArgumentList.Add("--apply-update");
        startInfo.ArgumentList.Add("--pid");
        startInfo.ArgumentList.Add(currentProcessId.ToString());
        startInfo.ArgumentList.Add("--source");
        startInfo.ArgumentList.Add(downloadPath);
        startInfo.ArgumentList.Add("--target");
        startInfo.ArgumentList.Add(currentExecutablePath!);
        startInfo.ArgumentList.Add("--log-dir");
        startInfo.ArgumentList.Add(logDirectory);
        if (restart)
            startInfo.ArgumentList.Add("--restart");
        return startInfo;
    }

    private bool ClearStagedIfSame(StagedUpdate expected, bool deleteFileIfIdle = false)
    {
        lock (stateLock)
        {
            if (ReferenceEquals(stagedUpdate, expected))
            {
                stagedUpdate = null;
                if (deleteFileIfIdle && activeDownload is null && File.Exists(expected.DownloadedPath))
                {
                    try
                    {
                        File.Delete(expected.DownloadedPath);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                    }
                }
                return true;
            }

            return false;
        }
    }

    private void ClearStagedIfPathMatches(string downloadPath)
    {
        lock (stateLock)
        {
            if (stagedUpdate is not null
                && string.Equals(stagedUpdate.DownloadedPath, downloadPath, StringComparison.OrdinalIgnoreCase))
            {
                stagedUpdate = null;
            }
        }
    }

    private async Task<string> DownloadUpdateExecutableAsync(
        LauncherUpdateInfo update,
        IReadOnlyList<LauncherUpdateDownloadUrl> downloadUrls,
        Action<long, long?> reportProgress,
        CancellationToken cancellationToken)
    {
        var candidateUrls = new List<string>(downloadUrls.Count);
        string? fileName = null;
        foreach (var source in downloadUrls.OrderBy(url => url.Priority))
        {
            if (!TryValidateDownloadUrl(source.Url, update.DownloadFileName, out var uri, out var resolvedFileName))
            {
                logger?.LogWarning(
                    "Skipping invalid launcher update executable URL. Source={Source}",
                    string.IsNullOrWhiteSpace(source.Name) ? "<missing>" : source.Name);
                continue;
            }

            fileName ??= resolvedFileName;
            candidateUrls.Add(uri.AbsoluteUri);
        }

        if (candidateUrls.Count == 0 || string.IsNullOrWhiteSpace(fileName))
        {
            throw SafeExceptionLog.Describe(
                new UpdateSecurityException("The update contains no valid HTTPS download URLs."),
                "ComponentValidation",
                ("Reason", "The update contains no valid HTTPS download URLs."));
        }

        var updateDirectory = Path.Combine(
            baseDirectory,
            LauncherApplicationIdentity.StorageDirectoryName,
            "cache",
            "updates",
            SanitizePathSegment(update.Version));
        Directory.CreateDirectory(updateDirectory);
        var downloadPath = Path.Combine(updateDirectory, fileName);

        var bandwidthLimiter = await TryCreateBandwidthLimiterAsync(cancellationToken).ConfigureAwait(false);
        var executor = new MinecraftDownloadRequestExecutor(
            httpClient,
            logger,
            bandwidthLimiter,
            limiter,
            DownloadConcurrencyCategory.Modpack,
            DownloadRetryOptions.LauncherUpdate,
            minimumSegmentedDownloadSize: minimumSegmentedDownloadSize);
        var integrity = new DownloadIntegrityExpectation(
            update.SizeBytes,
            [(HashAlgorithmName.SHA256, update.Sha256)]);
        var options = new DownloadFileOptions(
            PersistenceMode: DownloadPersistenceMode.TaskScopedResumable,
            ManagedRoot: updateDirectory,
            RejectHtmlContent: true);

        var resolution = await executor.DownloadFileAsync(
            candidateUrls,
            DownloadSourcePreference.Official,
            categoryHint: "ThirdParty",
            downloadPath,
            integrity,
            cancellationToken,
            reportAttemptProgress: (_, transferredBytes, totalBytes) =>
                reportProgress(transferredBytes, totalBytes ?? update.SizeBytes),
            options: options).ConfigureAwait(false);

        logger?.LogInformation(
            "Launcher update executable downloaded and verified. Version={Version} ActualUrl={ActualUrl} SizeBytes={SizeBytes} FallbackUsed={FallbackUsed} NetworkAttempts={NetworkAttempts}",
            update.Version,
            DownloadUriLogSanitizer.Sanitize(resolution.ActualUrl),
            update.SizeBytes,
            resolution.FallbackUsed,
            resolution.NetworkAttempts);
        return downloadPath;
    }

    private async Task<DownloadBandwidthLimiter?> TryCreateBandwidthLimiterAsync(CancellationToken cancellationToken)
    {
        if (settingsService is null)
            return null;

        try
        {
            var settings = await settingsService.LoadAsync(cancellationToken).ConfigureAwait(false);
            return DownloadBandwidthLimiter.Create(settings.DownloadSpeedLimitMbPerSecond, downloadSpeedLimitState);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger?.LogWarning(exception, "Failed to load download speed limit settings for launcher self update; continuing without speed limit.");
            return null;
        }
    }

    private static string BuildUpdateKey(LauncherUpdateInfo update) =>
        $"{update.Version.Trim()}|{update.SizeBytes}|{update.Sha256.Trim().ToLowerInvariant()}";

    private static bool TryValidateDownloadUrl(
        string? downloadUrl,
        string? downloadFileName,
        out Uri downloadUri,
        out string fileName)
    {
        downloadUri = default!;
        fileName = string.Empty;
        if (!Uri.TryCreate(downloadUrl?.Trim(), UriKind.Absolute, out var parsedUri))
            return false;
        try
        {
            OfficialUpdateHttp.ValidateInitialUri(parsedUri, OfficialUpdateUriKind.Executable);
        }
        catch (UpdateSecurityException)
        {
            return false;
        }
        var candidate = downloadFileName;
        if (string.IsNullOrWhiteSpace(candidate)) candidate = Path.GetFileName(parsedUri.LocalPath);
        if (string.IsNullOrWhiteSpace(candidate) || !candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(Path.GetFileName(candidate), candidate, StringComparison.Ordinal))
            return false;
        downloadUri = parsedUri;
        fileName = candidate;
        return true;
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray())
            .Trim()
            .TrimEnd('.');
        return string.IsNullOrWhiteSpace(sanitized) || sanitized is "." or ".."
            ? "unknown"
            : sanitized;
    }

    private static bool StartProcess(ProcessStartInfo startInfo)
    {
        using var process = Process.Start(startInfo);
        return process is not null;
    }

    private sealed record StagedUpdate(string Key, LauncherUpdateInfo Update, string DownloadedPath);

    private sealed class ActiveDownload(string key, Task<string> task, CancellationTokenSource cts)
    {
        private readonly object listenerLock = new();
        private readonly List<IProgress<LauncherUpdateDownloadProgress>> listeners = [];
        private LauncherUpdateDownloadProgress? lastProgress;

        public string Key { get; } = key;
        public Task<string> Task { get; } = task;

        public void AddListener(IProgress<LauncherUpdateDownloadProgress>? progress)
        {
            if (progress is null)
                return;
            LauncherUpdateDownloadProgress? snapshot;
            lock (listenerLock)
            {
                listeners.Add(progress);
                snapshot = lastProgress;
            }
            if (snapshot is not null)
                progress.Report(snapshot);
        }

        public void RemoveListener(IProgress<LauncherUpdateDownloadProgress>? progress)
        {
            if (progress is null)
                return;
            lock (listenerLock)
                listeners.Remove(progress);
        }

        public void ReportProgress(LauncherUpdateDownloadProgress progress)
        {
            IProgress<LauncherUpdateDownloadProgress>[] snapshot;
            lock (listenerLock)
            {
                lastProgress = progress;
                if (listeners.Count == 0)
                    return;
                snapshot = listeners.ToArray();
            }

            foreach (var listener in snapshot)
                listener.Report(progress);
        }

        public void Cancel()
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }
}
