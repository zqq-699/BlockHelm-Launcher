/*
 * BlockHelm Launcher
 * Copyright (C) 2026 Quan Zhou
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation, version 3.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU General Public License for more details.
 *
 * You should have received a copy of the GNU General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * SPDX-License-Identifier: GPL-3.0-only
 */

using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Xml;
using Launcher.Application.Services;
using Launcher.Domain.Models;
using Launcher.Infrastructure.Modpacks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Launcher.Infrastructure.Minecraft;

/// <summary>
/// 按下载源优先级执行请求，并统一处理并发租约、重试、源切换和“确实不存在”的查询结果。
/// </summary>
internal sealed partial class MinecraftDownloadRequestExecutor
{
    internal const long MinimumSegmentedDownloadSize = 1024L * 1024;
    internal const long SegmentedSplitThreshold = 256L * 1024;
    private const long SegmentedProbeSize = 1024L * 1024;
    private const long LargeSingleStreamRecoverySize = 8L * 1024 * 1024;
    private const double SmallFileRecoverySeconds = 25;
    private const double SegmentedRecoverySeconds = 30;
    private const double LastSegmentRecoverySeconds = 15;
    internal const int MaximumSegmentedWorkersPerFile = 16;
    internal static readonly TimeSpan SegmentedExpansionScanInterval = TimeSpan.FromMilliseconds(50);
    private static readonly SemaphoreSlim InteractiveVersionSlots = new(2, 2);

    private readonly MinecraftDownloadTransport transport;
    private readonly ILogger logger;
    private readonly DownloadBandwidthLimiter? bandwidthLimiter;
    private readonly IImportConcurrencyLimiter limiter;
    private readonly DownloadConcurrencyCategory category;
    private readonly DownloadRetryOptions retryOptions;
    private readonly DownloadHostHealthTracker hostHealthTracker;
    private readonly DownloadHostConcurrencyController hostConcurrencyController;
    private readonly BmclApiRequestRateLimiter bmclApiRequestRateLimiter;
    private readonly Func<double> nextRetryJitter;
    private readonly TimeProvider timeProvider;
    private readonly SegmentedDownloadCoordinator segmentedDownloadCoordinator;
    private readonly long minimumSegmentedDownloadSize;
    private readonly AutomaticDownloadSourceSelector automaticSourceSelector;

    public MinecraftDownloadRequestExecutor(
        HttpClient httpClient,
        ILogger? logger = null,
        DownloadBandwidthLimiter? bandwidthLimiter = null,
        IImportConcurrencyLimiter? limiter = null,
        DownloadConcurrencyCategory category = DownloadConcurrencyCategory.Metadata,
        DownloadRetryOptions? retryOptions = null,
        DownloadHostHealthTracker? hostHealthTracker = null,
        DownloadHostConcurrencyController? hostConcurrencyController = null,
        Func<double>? nextRetryJitter = null,
        BmclApiRequestRateLimiter? bmclApiRequestRateLimiter = null,
        TimeProvider? timeProvider = null,
        SegmentedDownloadCoordinator? segmentedDownloadCoordinator = null,
        long minimumSegmentedDownloadSize = MinimumSegmentedDownloadSize,
        AutomaticDownloadSourceSelector? automaticSourceSelector = null)
    {
        if (minimumSegmentedDownloadSize <= SegmentedSplitThreshold)
            throw new ArgumentOutOfRangeException(nameof(minimumSegmentedDownloadSize));

        this.logger = logger ?? NullLogger.Instance;
        this.bandwidthLimiter = bandwidthLimiter;
        this.limiter = limiter ?? ImportConcurrencyLimiter.Shared;
        this.category = category;
        this.retryOptions = retryOptions ?? DownloadRetryOptions.Default;
        // A batch may provide a shared tracker; the default remains executor
        // scoped so unrelated operations never inherit a stale cooldown.
        this.hostHealthTracker = hostHealthTracker ?? new DownloadHostHealthTracker();
        this.hostConcurrencyController = hostConcurrencyController ?? DownloadHostConcurrencyController.Shared;
        this.bmclApiRequestRateLimiter = bmclApiRequestRateLimiter ?? BmclApiRequestRateLimiter.Shared;
        this.nextRetryJitter = nextRetryJitter ?? Random.Shared.NextDouble;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.segmentedDownloadCoordinator = segmentedDownloadCoordinator ?? SegmentedDownloadCoordinator.Shared;
        this.minimumSegmentedDownloadSize = minimumSegmentedDownloadSize;
        this.automaticSourceSelector = automaticSourceSelector ?? AutomaticDownloadSourceSelector.Shared;
        transport = new MinecraftDownloadTransport(
            httpClient,
            this.retryOptions,
            AcquireAdmissionAsync,
            TryAcquireOpportunisticAdmission,
            this.logger);
    }

    public async Task<T> ExecuteAsync<T>(
        string originalUrl,
        DownloadSourcePreference preference,
        string? categoryHint,
        Func<DownloadAttemptContext, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken,
        bool logExhaustion = true)
    {
        var result = await ExecuteCoreAsync(
            originalUrl,
            preference,
            categoryHint,
            operation,
            noResultStatus: null,
            lookupMode: false,
            configureRequest: null,
            allowResponseStatus: null,
            sensitiveHeaders: null,
            speedMeter: null,
            executionMode: DownloadExecutionMode.PerSourceRetries,
            fileCandidates: null,
            cancellationToken: cancellationToken, logExhaustion: logExhaustion).ConfigureAwait(false);
        return result.Value!;
    }

    public Task<DownloadLookupResult<T>> ExecuteLookupAsync<T>(
        string originalUrl,
        DownloadSourcePreference preference,
        string? categoryHint,
        Func<DownloadAttemptContext, CancellationToken, Task<T>> operation,
        Func<HttpStatusCode, bool> noResultStatus,
        CancellationToken cancellationToken,
        bool logExhaustion = true)
    {
        return ExecuteCoreAsync(
            originalUrl,
            preference,
            categoryHint,
            operation,
            noResultStatus,
            lookupMode: true,
            configureRequest: null,
            allowResponseStatus: null,
            sensitiveHeaders: null,
            speedMeter: null,
            executionMode: DownloadExecutionMode.PerSourceRetries,
            fileCandidates: null,
            cancellationToken: cancellationToken, logExhaustion: logExhaustion);
    }

    /// <summary>Starts the next lookup source when the preferred source is slow or fails. The operation must not publish shared state.</summary>
    internal async Task<DownloadLookupResult<T>> ExecuteStaggeredLookupAsync<T>(
        string originalUrl,
        DownloadSourcePreference preference,
        string? categoryHint,
        Func<DownloadAttemptContext, CancellationToken, Task<T>> operation,
        Func<HttpStatusCode, bool> noResultStatus,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? fallbackDelay = null,
        IReadOnlyList<ResolvedDownloadRequest>? sourceCandidates = null,
        SpeedMeter? speedMeter = null,
        bool logExhaustion = true)
    {
        var candidates = sourceCandidates?.ToArray()
            ?? (await PrepareCandidatesAsync(ResolveFileCandidates([originalUrl], preference, categoryHint), preference, cancellationToken).ConfigureAwait(false)).ToArray();
        candidates = candidates.OrderBy(GetCandidateCooldown).ThenBy(IsCandidateDegraded).ToArray();
        if (candidates.Length == 0)
            throw new ArgumentException("At least one lookup source is required.", nameof(sourceCandidates));
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = pending.Token;
        var firstFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = new List<(ResolvedDownloadRequest Source, Task<DownloadLookupResult<T>> Task)>();
        var failures = new List<(ResolvedDownloadRequest Source, DownloadSourceRequestException Error)>();
        var noResults = 0;

        Task<DownloadLookupResult<T>> Start(ResolvedDownloadRequest source, Action? onFailure = null) =>
            ExecuteCoreAsync(originalUrl, preference, categoryHint, operation, noResultStatus,
                lookupMode: true, configureRequest: null, allowResponseStatus: null,
                sensitiveHeaders: null, speedMeter: speedMeter, executionMode: DownloadExecutionMode.PerSourceRetries,
                fileCandidates: null, cancellationToken: token, singleCandidate: source,
                onRecoverableFailure: onFailure, logExhaustion: false);

        var primary = Start(candidates[0], () => firstFailure.TrySetResult());
        tasks.Add((candidates[0], primary));
        var delay = candidates.Length > 1
            ? (fallbackDelay ?? (ct => Task.Delay(TimeSpan.FromMilliseconds(1500), ct)))(token)
            : Task.Delay(Timeout.InfiniteTimeSpan, token);
        var canceled = Task.Delay(Timeout.InfiniteTimeSpan, token);
        var nextCandidate = 1;
        try
        {
            while (tasks.Count > 0)
            {
                var wait = tasks.Select(item => (Task)item.Task).ToList();
                if (nextCandidate < candidates.Length)
                {
                    wait.Add(delay);
                    wait.Add(firstFailure.Task);
                }
                wait.Add(canceled);
                await Task.WhenAny(wait).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                // In a tie, process the preferred source first.
                for (var index = 0; index < tasks.Count;)
                {
                    var item = tasks[index];
                    if (!item.Task.IsCompleted)
                    {
                        index++;
                        continue;
                    }
                    tasks.RemoveAt(index);
                    try
                    {
                        var result = await item.Task.ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (result.Found)
                        {
                            logger.LogInformation("Download lookup completed. ResourceCategory={ResourceCategory} FinalSource={FinalSource}",
                                item.Source.ResourceCategory, item.Source.ResolvedSourceKind);
                            return result;
                        }
                        noResults++;
                        firstFailure.TrySetResult();
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (DownloadSourceRequestException exception)
                    {
                        failures.Add((item.Source, exception));
                        firstFailure.TrySetResult();
                    }
                }

                if (nextCandidate < candidates.Length && (delay.IsCompleted || firstFailure.Task.IsCompleted))
                {
                    logger.LogInformation("Starting fallback download lookup source. ResourceCategory={ResourceCategory} Source={Source} Trigger={Trigger}",
                        candidates[nextCandidate].ResourceCategory, candidates[nextCandidate].ResolvedSourceKind,
                        firstFailure.Task.IsCompleted ? "PreferredSourceFailedOrEmpty" : "PreferredSourceSlow");
                    tasks.Add((candidates[nextCandidate], Start(candidates[nextCandidate])));
                    nextCandidate++;
                }
            }

            if (noResults == candidates.Length)
                return DownloadLookupResult<T>.NotFound();

            var last = failures[^1];
            var allFailures = failures.SelectMany(item => item.Error.Failures).ToArray();
            if (logExhaustion)
                LogExhaustedRequest(last.Source, failures.SelectMany(item =>
                item.Error.Failures.OfType<DownloadAttemptException>()
                    .Select(error => new SourceFailure(item.Source.ResolvedSourceKind, error.Reason, error.StatusCode))).ToArray());
            throw new DownloadSourceRequestException(last.Source, last.Error, allFailures);
        }
        finally
        {
            logger.LogInformation("Remaining download lookup requests canceled. CancellationOrigin={CancellationOrigin}", cancellationToken.IsCancellationRequested ? "CallerCancellation" : "SupersededRequest");
            pending.Cancel();
            foreach (var item in tasks)
                _ = ObserveCompletionAsync(item.Task);
            _ = ObserveCompletionAsync(delay);
        }
    }

    private static async Task ObserveCompletionAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception) { /* A canceled or losing source must not leak an unobserved exception. */ }
    }

    public Task<ResolvedDownloadRequest> DownloadFileAsync(
        string originalUrl,
        DownloadSourcePreference preference,
        string? categoryHint,
        string destinationPath,
        string? expectedSha1,
        long? expectedSize,
        CancellationToken cancellationToken,
        Action<int, long, long?>? reportAttemptProgress = null,
        DownloadRequestHeaders? sensitiveHeaders = null,
        DownloadFileOptions? options = null,
        SpeedMeter? speedMeter = null,
        Action<long>? reportTransferredBytes = null) =>
        DownloadFileAsync(
            [originalUrl],
            preference,
            categoryHint,
            destinationPath,
            expectedSha1,
            expectedSize,
            cancellationToken,
            reportAttemptProgress,
            sensitiveHeaders,
            options,
            speedMeter,
            reportTransferredBytes);

    public Task<ResolvedDownloadRequest> DownloadFileAsync(
        IReadOnlyList<string> originalUrls,
        DownloadSourcePreference preference,
        string? categoryHint,
        string destinationPath,
        string? expectedSha1,
        long? expectedSize,
        CancellationToken cancellationToken,
        Action<int, long, long?>? reportAttemptProgress = null,
        DownloadRequestHeaders? sensitiveHeaders = null,
        DownloadFileOptions? options = null,
        SpeedMeter? speedMeter = null,
        Action<long>? reportTransferredBytes = null)
    {
        var fileCandidates = ResolveFileCandidates(originalUrls, preference, categoryHint);
        var originalUrl = fileCandidates[0].OriginalUrl;

        // Some legacy installer metadata has no trusted hash. Preserve its existing
        // atomic one-shot behavior, but never persist it as a resumable part.
        if (string.IsNullOrWhiteSpace(expectedSha1))
        {
            var managedRoot = options?.ResolveManagedRoot(destinationPath);
            MinecraftDownloadFileWriter.PrepareDestination(destinationPath, expectedSha1, managedRoot);
            return DownloadUnverifiedAsync();

            async Task<ResolvedDownloadRequest> DownloadUnverifiedAsync()
            {
                fileCandidates = await PrepareCandidatesAsync(fileCandidates, preference, cancellationToken).ConfigureAwait(false);
            using var diagnosticFile = DownloadDiagnostics.BeginFile(logger);
            using var network = new DownloadNetworkObservation();
                var result = await ExecuteCoreAsync(
                    originalUrl,
                    preference,
                    categoryHint,
                    async (context, token) =>
                    {
                        await MinecraftDownloadFileWriter.WriteAsync(
                            context.Response,
                            destinationPath,
                            expectedSha1,
                            expectedSize,
                            context.ProgressAttemptNumber,
                            reportAttemptProgress,
                            token,
                            managedRoot,
                            reportTransferredBytes,
                            options?.ValidateUnverifiedFile).ConfigureAwait(false);
                        return context.Resolution;
                    },
                    noResultStatus: null,
                    lookupMode: false,
                    configureRequest: null,
                    allowResponseStatus: null,
                    sensitiveHeaders,
                    speedMeter: speedMeter,
                    executionMode: DownloadExecutionMode.FileSourceRounds,
                    fileCandidates: fileCandidates,
                    cancellationToken: cancellationToken, expectedFileSize: expectedSize).ConfigureAwait(false);
                return result.Value! with { NetworkAttempts = network.Sends, RetryCount = network.Retries, FallbackUsed = result.Value!.ActualUrl != fileCandidates[0].ActualUrl };
            }
        }

        return DownloadFileCoreAsync();

        async Task<ResolvedDownloadRequest> DownloadFileCoreAsync()
        {
            using var diagnosticFile = DownloadDiagnostics.BeginFile(logger);
            using var network = new DownloadNetworkObservation();
            var integrity = DownloadIntegrityExpectation.Sha1(expectedSha1, expectedSize);
            await using var session = await DownloadDiagnostics.RunStageAsync(logger, "DownloadSessionAcquire", () => ResumableDownloadFileSession.AcquireAsync(
                destinationPath,
                integrity,
                cancellationToken,
                options), quiet: true).ConfigureAwait(false);
            if (session.IsComplete)
                return fileCandidates[0] with { NetworkAttempts = 0, RetryCount = 0, FallbackUsed = false };

            fileCandidates = await PrepareCandidatesAsync(fileCandidates, preference, cancellationToken).ConfigureAwait(false);
            var recovery = new FileDownloadRecovery();
            var segmented = await TryDownloadSegmentedAsync(
                fileCandidates,
                integrity,
                options,
                session,
                reportAttemptProgress,
                sensitiveHeaders,
                speedMeter,
                reportTransferredBytes,
                recovery,
                cancellationToken).ConfigureAwait(false);
            if (segmented.Resolution is not null)
                return segmented.Resolution with { NetworkAttempts = network.Sends, RetryCount = network.Retries, FallbackUsed = recovery.UsedAlternateRange || segmented.Resolution.ActualUrl != fileCandidates[0].ActualUrl };

            var sequentialProgress = OffsetAttemptProgress(reportAttemptProgress, segmented.AttemptCount);

            var result = await ExecuteCoreAsync(
                originalUrl,
                preference,
                categoryHint,
                async (context, token) =>
                {
                    await WriteSequentialFileAsync(context, session, integrity, recovery, segmented.AttemptCount == 0,
                        sequentialProgress, sensitiveHeaders, speedMeter, reportTransferredBytes, token).ConfigureAwait(false);
                    return context.Resolution;
                },
                noResultStatus: null,
                lookupMode: false,
                configureRequest: (request, resolution) => session.ConfigureRequest(request, resolution),
                allowResponseStatus: status => status == HttpStatusCode.RequestedRangeNotSatisfiable,
                sensitiveHeaders: sensitiveHeaders,
                speedMeter: speedMeter,
                executionMode: DownloadExecutionMode.FileSourceRounds,
                fileCandidates: PrioritizeSequentialCandidate(fileCandidates, segmented.SequentialFirst),
                cancellationToken: cancellationToken, expectedFileSize: expectedSize, fileRecovery: recovery).ConfigureAwait(false);
            return result.Value! with { NetworkAttempts = network.Sends, RetryCount = network.Retries, FallbackUsed = result.Value!.ActualUrl != fileCandidates[0].ActualUrl };
        }
    }

    public Task<ResolvedDownloadRequest> DownloadFileAsync(
        string originalUrl,
        DownloadSourcePreference preference,
        string? categoryHint,
        string destinationPath,
        DownloadIntegrityExpectation integrity,
        CancellationToken cancellationToken,
        DownloadRequestHeaders? sensitiveHeaders = null,
        Action<int, long, long?>? reportAttemptProgress = null,
        DownloadFileOptions? options = null,
        SpeedMeter? speedMeter = null,
        Action<long>? reportTransferredBytes = null) =>
        DownloadFileAsync(
            [originalUrl],
            preference,
            categoryHint,
            destinationPath,
            integrity,
            cancellationToken,
            sensitiveHeaders,
            reportAttemptProgress,
            options,
            speedMeter,
            reportTransferredBytes);

    public Task<ResolvedDownloadRequest> DownloadFileAsync(
        IReadOnlyList<string> originalUrls,
        DownloadSourcePreference preference,
        string? categoryHint,
        string destinationPath,
        DownloadIntegrityExpectation integrity,
        CancellationToken cancellationToken,
        DownloadRequestHeaders? sensitiveHeaders = null,
        Action<int, long, long?>? reportAttemptProgress = null,
        DownloadFileOptions? options = null,
        SpeedMeter? speedMeter = null,
        Action<long>? reportTransferredBytes = null)
    {
        var fileCandidates = ResolveFileCandidates(originalUrls, preference, categoryHint);
        var originalUrl = fileCandidates[0].OriginalUrl;
        return DownloadCoreAsync();

        async Task<ResolvedDownloadRequest> DownloadCoreAsync()
        {
            using var diagnosticFile = DownloadDiagnostics.BeginFile(logger);
            using var network = new DownloadNetworkObservation();
            await using var session = await DownloadDiagnostics.RunStageAsync(logger, "DownloadSessionAcquire", () => ResumableDownloadFileSession.AcquireAsync(
                destinationPath,
                integrity,
                cancellationToken,
                options), quiet: true).ConfigureAwait(false);
            if (session.IsComplete)
                return fileCandidates[0] with { NetworkAttempts = 0, RetryCount = 0, FallbackUsed = false };

            fileCandidates = await PrepareCandidatesAsync(fileCandidates, preference, cancellationToken).ConfigureAwait(false);
            var recovery = new FileDownloadRecovery();
            var segmented = await TryDownloadSegmentedAsync(
                fileCandidates,
                integrity,
                options,
                session,
                reportAttemptProgress,
                sensitiveHeaders,
                speedMeter,
                reportTransferredBytes,
                recovery,
                cancellationToken).ConfigureAwait(false);
            if (segmented.Resolution is not null)
                return segmented.Resolution with { NetworkAttempts = network.Sends, RetryCount = network.Retries, FallbackUsed = recovery.UsedAlternateRange || segmented.Resolution.ActualUrl != fileCandidates[0].ActualUrl };

            var sequentialProgress = OffsetAttemptProgress(reportAttemptProgress, segmented.AttemptCount);

            var result = await ExecuteCoreAsync(
                originalUrl,
                preference,
                categoryHint,
                async (context, token) =>
                {
                    await WriteSequentialFileAsync(context, session, integrity, recovery, segmented.AttemptCount == 0,
                        sequentialProgress, sensitiveHeaders, speedMeter, reportTransferredBytes, token).ConfigureAwait(false);
                    return context.Resolution;
                },
                noResultStatus: null,
                lookupMode: false,
                configureRequest: (request, resolution) => session.ConfigureRequest(request, resolution),
                allowResponseStatus: status => status == HttpStatusCode.RequestedRangeNotSatisfiable,
                sensitiveHeaders,
                speedMeter: speedMeter,
                executionMode: DownloadExecutionMode.FileSourceRounds,
                fileCandidates: PrioritizeSequentialCandidate(fileCandidates, segmented.SequentialFirst),
                cancellationToken: cancellationToken, expectedFileSize: integrity.ExpectedSize, fileRecovery: recovery).ConfigureAwait(false);
            return result.Value! with { NetworkAttempts = network.Sends, RetryCount = network.Retries, FallbackUsed = result.Value!.ActualUrl != fileCandidates[0].ActualUrl };
        }
    }

    public Task<ResolvedDownloadRequest> DownloadUnverifiedFileAsync(
        string originalUrl,
        string destinationPath,
        CancellationToken cancellationToken,
        Action<int, long, long?>? reportAttemptProgress = null,
        SpeedMeter? speedMeter = null,
        Action<long>? reportTransferredBytes = null)
    {
        return DownloadFileAsync(
            originalUrl,
            DownloadSourcePreference.Official,
            "ThirdParty",
            destinationPath,
            DownloadIntegrityExpectation.Unverified(),
            cancellationToken,
            reportAttemptProgress: reportAttemptProgress,
            options: new DownloadFileOptions(
                AllowUnverifiedSegmentedDownload: true,
                UseHiddenTemporaryFile: false),
            speedMeter: speedMeter,
            reportTransferredBytes: reportTransferredBytes);
    }

    private async Task<SegmentedDownloadAttemptResult> TryDownloadSegmentedAsync(
        IReadOnlyList<ResolvedDownloadRequest> candidates,
        DownloadIntegrityExpectation integrity,
        DownloadFileOptions? options,
        ResumableDownloadFileSession session,
        Action<int, long, long?>? reportAttemptProgress,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        Action<long>? reportTransferredBytes,
        FileDownloadRecovery recovery,
        CancellationToken cancellationToken)
    {
        if (!ShouldUseSegmentedDownload(candidates, integrity, options))
            return default;

        var attemptCount = 0;
        var failures = new List<DownloadAttemptException>();
        ResolvedDownloadRequest? sequentialFirst = null;
        for (var index = 0; index < candidates.Count; index++)
        {
            var resolution = candidates[index];
            var alternatives = candidates.Skip(index + 1);
            var sourceAttempt = new FileSourceAttempt(recovery, () => HasReadyAlternativeHost(resolution, alternatives),
                integrity.IsVerifiable && index + 1 < candidates.Count ? finalHost => FindReadyAlternative(resolution, alternatives.Where(
                    candidate => !string.Equals(GetCandidateHost(candidate), finalHost, StringComparison.OrdinalIgnoreCase))) : null);
            attemptCount++;
            session.ResetSegmentedDownload();
            try
            {
                var completed = await TryDownloadSegmentedSourceAsync(
                    resolution,
                    integrity,
                    session,
                    OffsetAttemptProgress(reportAttemptProgress, attemptCount - 1),
                    sensitiveHeaders,
                    speedMeter,
                    reportTransferredBytes,
                    sourceAttempt,
                    cancellationToken).ConfigureAwait(false);
                if (completed)
                    return new SegmentedDownloadAttemptResult(attemptCount, resolution);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                session.ResetSegmentedDownload();
                throw;
            }
            catch (Exception exception)
            {
                var failure = ClassifyException(exception);
                CaptureNetworkCounts(failure);
                failures.Add(failure);
                session.ResetSegmentedDownload();
                logger.LogWarning(
                    exception,
                    "Segmented source stopped. ResolvedSourceKind={ResolvedSourceKind} ActualUrl={ActualUrl} FailureReason={FailureReason} FailureDisposition={FailureDisposition} StatusCode={StatusCode} FinalHost={FinalHost}",
                    resolution.ResolvedSourceKind,
                    DownloadUriLogSanitizer.Sanitize(resolution.ActualUrl),
                    failure.Reason,
                    failure.Disposition,
                    failure.StatusCode is null ? null : (int)failure.StatusCode.Value,
                    failure.FinalHost);
                if (failure.Disposition is DownloadFailureDisposition.Abort)
                    throw failure;
                // A server that cannot serve this range may still be the best
                // sequential source. Preserve source preference before trying
                // segmented downloads from a different candidate.
                if (failure is SegmentedDownloadNotSupportedException
                    || failure.StatusCode is HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    sequentialFirst = resolution;
                    break;
                }
            }
        }

        if (attemptCount > 0)
        {
            logger.LogInformation(
                "Segmented download will use the existing single-stream path. CandidateCount={CandidateCount} FailureReasons={FailureReasons} FinalFailureReason={FinalFailureReason} FinalStatusCode={FinalStatusCode} FinalHost={FinalHost}",
                attemptCount,
                failures.Select(failure => failure.Reason).Distinct().Order().ToArray(),
                failures.LastOrDefault()?.Reason,
                failures.LastOrDefault()?.StatusCode is { } status ? (int)status : null,
                failures.LastOrDefault()?.FinalHost);
        }
        return new SegmentedDownloadAttemptResult(attemptCount, null, sequentialFirst);
    }

    private static IReadOnlyList<ResolvedDownloadRequest> PrioritizeSequentialCandidate(
        IReadOnlyList<ResolvedDownloadRequest> candidates, ResolvedDownloadRequest? preferred) =>
        preferred is null ? candidates : candidates.OrderBy(candidate => ReferenceEquals(candidate, preferred) ? 0 : 1).ToArray();

    private async Task<bool> TryDownloadSegmentedSourceAsync(
        ResolvedDownloadRequest resolution,
        DownloadIntegrityExpectation integrity,
        ResumableDownloadFileSession session,
        Action<int, long, long?>? reportAttemptProgress,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        Action<long>? reportTransferredBytes,
        FileSourceAttempt sourceAttempt,
        CancellationToken cancellationToken)
    {
        using var segmentCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var probeAccepted = new TaskCompletionSource<SegmentedProbeResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Func<bool>? canSplitProbe = null;
        var probeTask = DownloadSegmentedProbeAsync(
            resolution,
            integrity,
            session,
            reportAttemptProgress,
            sensitiveHeaders,
            speedMeter,
            reportTransferredBytes,
            sourceAttempt,
            probeAccepted,
            () => canSplitProbe?.Invoke() == true,
            segmentCancellation.Token);

        await Task.WhenAny(probeAccepted.Task, probeTask).ConfigureAwait(false);
        if (!probeAccepted.Task.IsCompletedSuccessfully)
            await probeTask.ConfigureAwait(false);

        var probe = await probeAccepted.Task.ConfigureAwait(false);
        if (probe.IsSequential)
        {
            await probeTask.ConfigureAwait(false);
            logger.LogDebug(
                "Segmented probe was ignored and the same HTTP 200 response completed the file. ResolvedSourceKind={ResolvedSourceKind} FinalHost={FinalHost}",
                resolution.ResolvedSourceKind,
                probe.FinalHost);
            return true;
        }

        var firstRange = probe.Range
            ?? throw SafeExceptionLog.Describe(new InvalidOperationException("The segmented probe did not provide a validated range."), "DownloadValidation", ("Reason", "The segmented probe did not provide a validated range."));
        var totalLength = firstRange.TotalLength;
        var remainingStart = firstRange.End + 1;
        if (remainingStart >= totalLength)
        {
            await probeTask.ConfigureAwait(false);
            await session.CompleteSegmentedDownloadAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }

        var adaptiveSession = new AdaptiveSegmentDownloadSession(
            remainingStart,
            totalLength,
            SegmentedSplitThreshold);
        var probeSegment = probe.Segment
            ?? throw SafeExceptionLog.Describe(new InvalidOperationException("The segmented probe did not provide its active range."), "DownloadValidation", ("Reason", "The segmented probe did not provide its active range."));
        adaptiveSession.TrackProbe(probeSegment);
        var probeCompleted = false;
        var pinnedResolution = PinFinalHttpsResolution(resolution, probe.FinalUri);
        var strongETag = probe.StrongETag;
        var usefulWorkerCount = CalculateUsefulSegmentedWorkers(totalLength - remainingStart);
        var scheduling = segmentedDownloadCoordinator.Register(
            usefulWorkerCount,
            () =>
            {
                var snapshot = GetGlobalConcurrencySnapshot();
                return new SegmentedGlobalConcurrencySnapshot(
                    snapshot.ActiveCount,
                    snapshot.WaitingCount,
                    snapshot.CurrentTarget);
            });
        canSplitProbe = () =>
        {
            var snapshot = scheduling.Snapshot;
            return snapshot.LiveWorkerCount < snapshot.TargetWorkerCount
                && snapshot.Global.ActiveCount < snapshot.Global.CurrentTarget
                && snapshot.Global.WaitingCount == 0;
        };
        const int initialWorkerCount = 1;
        var workerTasks = new List<Task>(usefulWorkerCount + 1) { probeTask };
        var liveWorkers = 0;
        var peakWorkers = 0;
        var expansionCount = 0;
        var reportedExpansionSkipReasons = new HashSet<string>(StringComparer.Ordinal);

        int SpawnWorker(
            bool additional,
            AdaptiveDownloadSegment initialSegment,
            DownloadHostConcurrencyController.DownloadAdmissionLease? preacquiredAdmission = null)
        {
            var current = Interlocked.Increment(ref liveWorkers);
            UpdateMaximum(ref peakWorkers, current + (probeTask.IsCompleted ? 0 : 1));
            workerTasks.Add(RunAdaptiveSegmentWorkerLaneAsync(
                pinnedResolution,
                adaptiveSession,
                initialSegment,
                session,
                reportAttemptProgress,
                reportTransferredBytes,
                strongETag,
                sensitiveHeaders,
                speedMeter,
                additional,
                scheduling,
                preacquiredAdmission,
                sourceAttempt,
                probe.SlowSourceRecovery,
                retirementReserved =>
                {
                    Interlocked.Decrement(ref liveWorkers);
                    if (additional)
                        scheduling.ReleaseAdditionalWorker(retirementReserved);
                    else
                        scheduling.ReleaseBaselineWorker();
                },
                segmentCancellation.Token));
            return current;
        }

        var initialGlobalSnapshot = GetGlobalConcurrencySnapshot();
        var initialSchedulingSnapshot = scheduling.Snapshot;
        logger.LogDebug(
            "Segmented download registered. SessionId={SessionId} ResolvedSourceKind={ResolvedSourceKind} FileSize={FileSize} InitialWorkerCount={InitialWorkerCount} InitialTargetWorkerCount={InitialTargetWorkerCount} ActiveFileCount={ActiveFileCount} InitialChunkCount={InitialChunkCount} SplitThreshold={SplitThreshold} GlobalActive={GlobalActive} GlobalWaiting={GlobalWaiting} GlobalTarget={GlobalTarget} FinalHost={FinalHost} StrongETag={HasStrongETag}",
            scheduling.SessionId,
            resolution.ResolvedSourceKind,
            totalLength,
            initialWorkerCount,
            initialSchedulingSnapshot.TargetWorkerCount,
            initialSchedulingSnapshot.ActiveSessionCount,
            adaptiveSession.TotalChunkCount + 1,
            SegmentedSplitThreshold,
            initialGlobalSnapshot.ActiveCount,
            initialGlobalSnapshot.WaitingCount,
            initialGlobalSnapshot.CurrentTarget,
            probe.FinalHost,
            strongETag is not null);

        try
        {
            if (!adaptiveSession.TryTake(out var baselineSegment))
                throw SafeExceptionLog.Describe(new InvalidOperationException("The adaptive segmented session did not contain baseline work."), "DownloadValidation", ("Reason", "The adaptive segmented session did not contain baseline work."));
            SpawnWorker(additional: false, baselineSegment!);

            while (!adaptiveSession.IsComplete || workerTasks.Any(task => !task.IsCompleted))
            {
                var failedWorker = workerTasks.FirstOrDefault(task => task.IsFaulted);
                if (failedWorker is not null)
                    await failedWorker.ConfigureAwait(false);

                if (!probeCompleted && probeTask.IsCompletedSuccessfully)
                {
                    adaptiveSession.Complete(probeSegment);
                    probeCompleted = true;
                }

                if (!adaptiveSession.IsComplete)
                {
                    var addedWorker = false;
                    string? expansionBlockReason = null;
                    // The open probe still occupies one lane while the scheduler
                    // manages the remaining ranges.
                    while ((probeTask.IsCompleted || Volatile.Read(ref liveWorkers) + 1 < MaximumSegmentedWorkersPerFile)
                           && scheduling.TryReserveAdditionalWorker(out var schedule))
                    {
                        var opportunityAdmission = TryAcquireOpportunisticAdmission(probe.FinalUri!);
                        if (opportunityAdmission is null)
                        {
                            scheduling.CancelAdditionalWorkerReservation();
                            expansionBlockReason = "NoIdleAdmission";
                            break;
                        }

                        if (!adaptiveSession.TryTakeQueuedOrSplit(
                                out var workerSegment,
                                out var split))
                        {
                            opportunityAdmission.Dispose();
                            scheduling.CancelAdditionalWorkerReservation();
                            expansionBlockReason = "NoAvailableOrSplittableRange";
                            break;
                        }
                        if (split is { } createdSplit)
                        {
                            logger.LogDebug(
                                "Segmented range dynamically split. SessionId={SessionId} SourceChunkId={SourceChunkId} SourceStart={SourceStart} SourceOriginalEnd={SourceOriginalEnd} SourceRetainedEnd={SourceRetainedEnd} NewChunkId={NewChunkId} NewStart={NewStart} NewEnd={NewEnd} SplitKind={SplitKind}",
                                scheduling.SessionId,
                                createdSplit.SourceChunkId,
                                createdSplit.SourceStart,
                                createdSplit.SourceOriginalEnd,
                                createdSplit.SourceRetainedEnd,
                                createdSplit.NewChunkId,
                                createdSplit.NewStart,
                                createdSplit.NewEnd,
                                createdSplit.SourceWasActive ? "InFlightTail" : "QueuedRange");
                        }

                        var previousWorkers = Volatile.Read(ref liveWorkers);
                        int currentWorkers;
                        scheduling.ConfirmAdditionalWorkerActivated();
                        try
                        {
                            currentWorkers = SpawnWorker(
                                additional: true,
                                workerSegment!,
                                opportunityAdmission);
                            opportunityAdmission = null;
                        }
                        catch
                        {
                            adaptiveSession.Return(workerSegment!);
                            opportunityAdmission?.Dispose();
                            scheduling.CancelAdditionalWorkerReservation(activated: true);
                            throw;
                        }
                        schedule = scheduling.Snapshot;
                        addedWorker = true;
                        expansionCount++;
                        logger.LogDebug(
                            "Segmented download worker activated by fair scheduler. SessionId={SessionId} PreviousWorkerCount={PreviousWorkerCount} CurrentWorkerCount={CurrentWorkerCount} TargetWorkerCount={TargetWorkerCount} ActiveFileCount={ActiveFileCount} GlobalSegmentedWorkerCount={GlobalSegmentedWorkerCount} GlobalPeakSegmentedWorkerCount={GlobalPeakSegmentedWorkerCount} WorkSource={WorkSource} QueuedChunkCount={QueuedChunkCount} ActiveChunkCount={ActiveChunkCount} ExpansionCount={ExpansionCount} FairnessRounds={FairnessRounds} GlobalActive={GlobalActive} GlobalWaiting={GlobalWaiting} GlobalTarget={GlobalTarget} FinalHost={FinalHost}",
                            scheduling.SessionId,
                            previousWorkers,
                            currentWorkers,
                            schedule.TargetWorkerCount,
                            schedule.ActiveSessionCount,
                            schedule.GlobalSegmentedWorkerCount,
                            schedule.GlobalPeakSegmentedWorkerCount,
                            split.HasValue ? "SplitRange" : "QueuedRange",
                            adaptiveSession.QueuedCount,
                            adaptiveSession.ActiveCount,
                            expansionCount,
                            schedule.FairnessRounds,
                            schedule.Global.ActiveCount,
                            schedule.Global.WaitingCount,
                            schedule.Global.CurrentTarget,
                            probe.FinalHost);
                    }

                    if (!addedWorker)
                    {
                        var schedule = scheduling.Snapshot;
                        var reason = expansionBlockReason
                            ?? (schedule.Global.WaitingCount > 0
                                ? "GlobalOrdinaryWaiter"
                                : schedule.LiveWorkerCount >= schedule.TargetWorkerCount
                                    ? "FairTargetReached"
                                    : "NoAvailableOrSplittableRange");
                        if (reportedExpansionSkipReasons.Add(reason))
                        {
                            logger.LogTrace(
                                "Segmented fair scheduler did not add a worker. SessionId={SessionId} Reason={Reason} LiveWorkerCount={LiveWorkerCount} TargetWorkerCount={TargetWorkerCount} ActiveFileCount={ActiveFileCount} GlobalActive={GlobalActive} GlobalWaiting={GlobalWaiting} GlobalTarget={GlobalTarget} FinalHost={FinalHost}",
                                scheduling.SessionId,
                                reason,
                                schedule.LiveWorkerCount,
                                schedule.TargetWorkerCount,
                                schedule.ActiveSessionCount,
                                schedule.Global.ActiveCount,
                                schedule.Global.WaitingCount,
                                schedule.Global.CurrentTarget,
                                probe.FinalHost);
                        }
                    }
                }

                if (!adaptiveSession.IsComplete || workerTasks.Any(task => !task.IsCompleted))
                {
                    await Task.Delay(
                        SegmentedExpansionScanInterval,
                        timeProvider,
                        segmentCancellation.Token).ConfigureAwait(false);
                }
            }

            await Task.WhenAll(workerTasks).ConfigureAwait(false);
            await session.CompleteSegmentedDownloadAsync(cancellationToken).ConfigureAwait(false);
            var completedSchedulingSnapshot = scheduling.Snapshot;
            logger.LogDebug(
                "Segmented download completed. SessionId={SessionId} ResolvedSourceKind={ResolvedSourceKind} FileSize={FileSize} InitialWorkerCount={InitialWorkerCount} PeakWorkerCount={PeakWorkerCount} ExpansionCount={ExpansionCount} CompletedChunkCount={CompletedChunkCount} ActiveFileCount={ActiveFileCount} GlobalPeakSegmentedWorkerCount={GlobalPeakSegmentedWorkerCount} AdditionalWorkersGranted={AdditionalWorkersGranted} AdditionalWorkersReturned={AdditionalWorkersReturned} FairnessRounds={FairnessRounds} FinalHost={FinalHost}",
                scheduling.SessionId,
                resolution.ResolvedSourceKind,
                totalLength,
                initialWorkerCount,
                Volatile.Read(ref peakWorkers),
                expansionCount,
                adaptiveSession.CompletedChunks,
                completedSchedulingSnapshot.ActiveSessionCount,
                completedSchedulingSnapshot.GlobalPeakSegmentedWorkerCount,
                completedSchedulingSnapshot.AdditionalWorkersGranted,
                completedSchedulingSnapshot.AdditionalWorkersReturned,
                completedSchedulingSnapshot.FairnessRounds,
                probe.FinalHost);
            return true;
        }
        catch
        {
            segmentCancellation.Cancel();
            await ObserveSegmentTasksAsync(workerTasks).ConfigureAwait(false);
            throw;
        }
        finally
        {
            var finalSchedulingSnapshot = scheduling.Snapshot;
            scheduling.Dispose();
            logger.LogTrace(
                "Segmented download unregistered. SessionId={SessionId} RemainingActiveFileCount={ActiveFileCount} LiveWorkerCount={LiveWorkerCount} TargetWorkerCount={TargetWorkerCount} AdditionalWorkersGranted={AdditionalWorkersGranted} AdditionalWorkersReturned={AdditionalWorkersReturned} FinalHost={FinalHost}",
                scheduling.SessionId,
                Math.Max(0, finalSchedulingSnapshot.ActiveSessionCount - 1),
                finalSchedulingSnapshot.LiveWorkerCount,
                finalSchedulingSnapshot.TargetWorkerCount,
                finalSchedulingSnapshot.AdditionalWorkersGranted,
                finalSchedulingSnapshot.AdditionalWorkersReturned,
                probe.FinalHost);
        }
    }

    private async Task DownloadSegmentedProbeAsync(
        ResolvedDownloadRequest resolution,
        DownloadIntegrityExpectation integrity,
        ResumableDownloadFileSession session,
        Action<int, long, long?>? reportAttemptProgress,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        Action<long>? reportTransferredBytes,
        FileSourceAttempt sourceAttempt,
        TaskCompletionSource<SegmentedProbeResult> probeAccepted,
        Func<bool> canSplitProbe,
        CancellationToken cancellationToken)
    {
        var probeRange = new DownloadSegmentRange(
            0,
            (integrity.ExpectedSize is { } size && size <= SegmentedProbeSize
                ? Math.Max(1, size - SegmentedSplitThreshold)
                : SegmentedProbeSize) - 1,
            integrity.ExpectedSize,
            ChunkId: 0,
            OpenEnded: true);
        AdaptiveDownloadSegment? probeSegment = null;
        string? strongETag = null;
        Uri? finalUri = null;
        string? originalHost = null;
        ResolvedDownloadRequest? backup = null;
        SegmentedSlowSourceRecovery? slowSourceRecovery = null;
        var slowSplitRequested = false;
        var readProgress = new SegmentedReadProgress(
            () => probeSegment!.RemainingLength,
            (estimatedRemainingSeconds, rangeRemaining) =>
            {
                if (slowSplitRequested || backup is not null || bandwidthLimiter?.IsEnabled == true
                    || rangeRemaining < SegmentedSplitThreshold || estimatedRemainingSeconds <= SegmentedRecoverySeconds
                    || probeSegment is null)
                    return false;
                slowSplitRequested = probeSegment.TryPreferSplitting(SegmentedSplitThreshold);
                if (!slowSplitRequested)
                    return false;
                logger.LogDebug("Slow probe range prioritized for splitting. ChunkId={ChunkId} RemainingBytes={RemainingBytes} EstimatedRemainingSeconds={EstimatedRemainingSeconds}",
                    probeSegment.ChunkId, rangeRemaining, estimatedRemainingSeconds);
                return canSplitProbe();
            },
            () => slowSourceRecovery);

        do
        {
            try
            {
                await ExecuteSegmentAttemptWithRetriesAsync(
                    backup ?? PinFinalHttpsResolution(resolution, finalUri),
                    () => probeSegment is null ? probeRange : GetRemainingSegmentRange(probeSegment),
                    async (context, requestedRange, token) =>
                    {
                        if (probeSegment is null && context.Response.StatusCode == HttpStatusCode.OK)
                        {
                            await session.WriteAsync(
                                context.Response,
                                context.Resolution,
                                attemptNumber: 1,
                                reportAttemptProgress,
                                token,
                                reportTransferredBytes).ConfigureAwait(false);
                            // A failed 200 can retry as 206. Publish its mode only after the file is committed.
                            probeAccepted.TrySetResult(SegmentedProbeResult.Sequential(context.Transport.FinalHost));
                            return true;
                        }

                        var validated = ValidateSegmentResponse(
                            context.Response,
                            requestedRange,
                            backup is null ? strongETag : null,
                            session.RejectHtmlContent);
                        if (backup is null)
                            originalHost = context.Transport.FinalHost;
                        else if (string.Equals(context.Transport.FinalHost, originalHost, StringComparison.OrdinalIgnoreCase))
                            throw new SegmentedDownloadNotSupportedException("The alternate range source resolved to the original node.");

                        if (probeSegment is null)
                        {
                            strongETag = GetStrongETag(context.Response);
                            if (!integrity.IsVerifiable
                                && (validated.TotalLength < minimumSegmentedDownloadSize || strongETag is null))
                            {
                                throw new SegmentedDownloadNotSupportedException(
                                    "An unverified segmented download requires a sufficiently large response with a strong ETag.");
                            }

                            session.PrepareSegmentedDownload(validated.TotalLength);
                            probeSegment = new AdaptiveDownloadSegment(0, validated.Start, validated.End, validated.TotalLength);
                            finalUri = context.Transport.FinalUri;
                            slowSourceRecovery = CreateSegmentedSlowSourceRecovery(
                                sourceAttempt, session, validated.TotalLength, context.Transport.FinalHost);
                            probeAccepted.TrySetResult(new SegmentedProbeResult(
                                false, validated, finalUri, context.Transport.FinalHost, strongETag, slowSourceRecovery, probeSegment));
                        }

                        await session.WriteSegmentAsync(
                            context.Response.Content,
                            validated.Start,
                            validated.End,
                            attemptNumber: 1,
                            reportAttemptProgress,
                            token,
                            allowTrailingContent: true,
                            adaptiveSegment: probeSegment,
                            reportTransferredBytes: reportTransferredBytes).ConfigureAwait(false);
                        return true;
                    },
                    strongETagProvider: () => backup is null ? strongETag : null,
                    sensitiveHeaders,
                    speedMeter,
                    cancellationToken,
                    sourceAttempt: backup is null ? sourceAttempt : new FileSourceAttempt(sourceAttempt.Recovery, null),
                    readProgress: backup is null ? readProgress : readProgress with { GetSlowSourceRecovery = null }).ConfigureAwait(false);
                if (backup is not null && sourceAttempt.Recovery is { } recovery)
                    recovery.UsedAlternateRange = true;
            }
            catch (AdaptiveSegmentAlreadyCompleteException)
            {
                return;
            }
            catch (SegmentedRangeSourceSwitchException change)
            {
                backup = change.Backup;
                ReportSlowRangeSwitch(probeSegment!, backup);
            }
            catch (DownloadAttemptException failure) when (backup is not null && failure.Disposition is not DownloadFailureDisposition.Abort)
            {
                slowSourceRecovery?.RejectBackup();
                logger.LogDebug("Alternate range source failed; continuing the original range. FailureReason={FailureReason}", failure.Reason);
                backup = null;
            }
        } while (probeSegment is { IsComplete: false });
    }

    private SegmentedSlowSourceRecovery? CreateSegmentedSlowSourceRecovery(
        FileSourceAttempt sourceAttempt, ResumableDownloadFileSession session, long totalLength, string finalHost)
    {
        if (sourceAttempt.RangeBackup is not { } findBackup
            || sourceAttempt.Recovery is not { } recovery
            || retryOptions.SlowBodyReadThreshold is not { } window
            || window <= TimeSpan.Zero)
            return null;

        return new SegmentedSlowSourceRecovery(
            timeProvider,
            window,
            Math.Min(retryOptions.MaximumEstimatedRemainingTime.TotalSeconds, SegmentedRecoverySeconds),
            Math.Min(retryOptions.MaximumEstimatedRemainingTime.TotalSeconds, LastSegmentRecoverySeconds),
            totalLength,
            () => session.SegmentedBytesWritten,
            () => bandwidthLimiter?.IsEnabled != true,
            () => findBackup(finalHost),
            recovery.TrySwitchSlowRangeSource,
            (backup, activeBodies, remaining, estimatedSeconds, thresholdSeconds) => logger.LogInformation(
                "Slow segmented file will try another source. Host={Host} BackupHost={BackupHost} ActiveBodies={ActiveBodies} RemainingBytes={RemainingBytes} EstimatedRemainingSeconds={EstimatedRemainingSeconds} RecoveryThresholdSeconds={RecoveryThresholdSeconds}",
                finalHost, GetCandidateHost(backup), activeBodies, remaining, estimatedSeconds, thresholdSeconds));
    }

    private async Task RunAdaptiveSegmentWorkerLaneAsync(
        ResolvedDownloadRequest resolution,
        AdaptiveSegmentDownloadSession adaptiveSession,
        AdaptiveDownloadSegment initialSegment,
        ResumableDownloadFileSession session,
        Action<int, long, long?>? reportAttemptProgress,
        Action<long>? reportTransferredBytes,
        string? strongETag,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        bool additional,
        SegmentedDownloadCoordinator.Registration scheduling,
        DownloadHostConcurrencyController.DownloadAdmissionLease? preacquiredAdmission,
        FileSourceAttempt sourceAttempt,
        SegmentedSlowSourceRecovery? slowSourceRecovery,
        Action<bool> workerCompleted,
        CancellationToken cancellationToken)
    {
        var retirementReserved = false;
        try
        {
            retirementReserved = await DownloadAdaptiveSegmentWorkerAsync(
                resolution,
                adaptiveSession,
                initialSegment,
                session,
                reportAttemptProgress,
                reportTransferredBytes,
                strongETag,
                sensitiveHeaders,
                speedMeter,
                additional,
                scheduling,
                preacquiredAdmission,
                sourceAttempt,
                slowSourceRecovery,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            workerCompleted(retirementReserved);
        }
    }

    private async Task<bool> DownloadAdaptiveSegmentWorkerAsync(
        ResolvedDownloadRequest resolution,
        AdaptiveSegmentDownloadSession adaptiveSession,
        AdaptiveDownloadSegment initialSegment,
        ResumableDownloadFileSession session,
        Action<int, long, long?>? reportAttemptProgress,
        Action<long>? reportTransferredBytes,
        string? strongETag,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        bool additional,
        SegmentedDownloadCoordinator.Registration scheduling,
        DownloadHostConcurrencyController.DownloadAdmissionLease? preacquiredAdmission,
        FileSourceAttempt sourceAttempt,
        SegmentedSlowSourceRecovery? slowSourceRecovery,
        CancellationToken cancellationToken)
    {
        AdaptiveDownloadSegment? segment = initialSegment;
        try
        {
            while (segment is not null || adaptiveSession.TryTake(out segment))
            {
                var attemptedRequest = false;
                ResolvedDownloadRequest? backup = null;
                string? originalRangeHost = null;
                var currentSegment = segment!;
                var slowSplitRequested = false;
                var readProgress = new SegmentedReadProgress(
                    () => currentSegment.RemainingLength,
                    (estimatedRemainingSeconds, rangeRemaining) =>
                    {
                        if (slowSplitRequested || backup is not null || bandwidthLimiter?.IsEnabled == true
                            || rangeRemaining < SegmentedSplitThreshold || estimatedRemainingSeconds <= SegmentedRecoverySeconds)
                            return false;

                        // Prefer this tail in the next fair scheduler scan. The original lane keeps writing
                        // until a worker can be admitted and the two logical ranges have been separated.
                        slowSplitRequested = currentSegment.TryPreferSplitting(SegmentedSplitThreshold);
                        if (!slowSplitRequested)
                            return false;

                        logger.LogDebug("Slow range prioritized for splitting. ChunkId={ChunkId} RemainingBytes={RemainingBytes} EstimatedRemainingSeconds={EstimatedRemainingSeconds}",
                            currentSegment.ChunkId, rangeRemaining, estimatedRemainingSeconds);
                        var snapshot = scheduling.Snapshot;
                        return snapshot.LiveWorkerCount < snapshot.TargetWorkerCount
                            && snapshot.Global.ActiveCount < snapshot.Global.CurrentTarget
                            && snapshot.Global.WaitingCount == 0;
                    },
                    () => slowSourceRecovery);
                while (segment!.TryGetAttemptRange(out _))
                {
                    if (additional
                        && attemptedRequest
                        && scheduling.TryBeginAdditionalWorkerRetirement(out _))
                    {
                        adaptiveSession.Return(segment);
                        return true;
                    }

                    (DownloadSegmentRange Requested, ValidatedSegmentRange Validated) result;
                    try
                    {
                        var reservedAdmission = preacquiredAdmission;
                        preacquiredAdmission = null;
                        result = await ExecuteSegmentAttemptWithRetriesAsync(
                            backup ?? resolution,
                            () => GetRemainingSegmentRange(currentSegment),
                            async (context, requestedRange, token) =>
                            {
                                if (backup is null)
                                    originalRangeHost = context.Transport.FinalHost;
                                else if (string.Equals(context.Transport.FinalHost, originalRangeHost, StringComparison.OrdinalIgnoreCase))
                                    throw new SegmentedDownloadNotSupportedException("The alternate range source resolved to the original node.");
                                var responseRange = ValidateSegmentResponse(
                                    context.Response,
                                    requestedRange,
                                    backup is null ? strongETag : null,
                                    session.RejectHtmlContent) with
                                {
                                    FinalHost = context.Transport.FinalHost
                                };
                                await session.WriteSegmentAsync(
                                    context.Response.Content,
                                    responseRange.Start,
                                    responseRange.End,
                                    attemptNumber: 1,
                                    reportAttemptProgress,
                                    token,
                                    allowTrailingContent: true,
                                    adaptiveSegment: segment,
                                    reportTransferredBytes: reportTransferredBytes).ConfigureAwait(false);
                                return (Requested: requestedRange, Validated: responseRange);
                            },
                            () => backup is null ? strongETag : null,
                            sensitiveHeaders,
                            speedMeter,
                            cancellationToken,
                            opportunisticAdmission: additional && backup is null,
                            preacquiredAdmission: reservedAdmission,
                            sourceAttempt: backup is not null
                                ? new FileSourceAttempt(sourceAttempt.Recovery, null)
                                : sourceAttempt.Recovery?.SlowHost is null ? sourceAttempt : default,
                            readProgress: backup is null ? readProgress : readProgress with { GetSlowSourceRecovery = null }).ConfigureAwait(false);
                    }
                    catch (OpportunisticDownloadAdmissionUnavailableException)
                    {
                        adaptiveSession.Return(segment);
                        return false;
                    }
                    catch (AdaptiveSegmentAlreadyCompleteException)
                    {
                        break;
                    }
                    catch (SegmentedRangeSourceSwitchException change)
                    {
                        backup = change.Backup;
                        ReportSlowRangeSwitch(currentSegment, backup);
                        continue;
                    }
                    catch (DownloadAttemptException failure) when (backup is not null && failure.Disposition is not DownloadFailureDisposition.Abort)
                    {
                        slowSourceRecovery?.RejectBackup();
                        logger.LogDebug("Alternate range source failed; continuing the original range. FailureReason={FailureReason}", failure.Reason);
                        backup = null;
                        continue;
                    }
                    attemptedRequest = true;
                    if (backup is not null && sourceAttempt.Recovery is { } recovery)
                        recovery.UsedAlternateRange = true;

                    if (result.Validated.End < result.Requested.End && !segment.IsComplete)
                    {
                        logger.LogTrace(
                            "Segmented response returned a legal short range; the remaining suffix will continue from the adaptive cursor. ChunkId={ChunkId} RangeStart={RangeStart} RequestedEnd={RequestedEnd} ReturnedEnd={ReturnedEnd} NextOffset={NextOffset} LogicalEnd={LogicalEnd} FinalHost={FinalHost}",
                            segment.ChunkId,
                            result.Requested.Start,
                            result.Requested.End,
                            result.Validated.End,
                            segment.NextOffset,
                            segment.LogicalEnd,
                            result.Validated.FinalHost);
                    }
                }

                adaptiveSession.Complete(segment);
                segment = null;
                if (additional
                    && scheduling.TryBeginAdditionalWorkerRetirement(out _))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            preacquiredAdmission?.Dispose();
        }
    }

    private async Task<T> ExecuteSegmentAttemptWithRetriesAsync<T>(
        ResolvedDownloadRequest resolution,
        Func<DownloadSegmentRange> rangeProvider,
        Func<DownloadAttemptContext, DownloadSegmentRange, CancellationToken, Task<T>> operation,
        Func<string?> strongETagProvider,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        CancellationToken cancellationToken,
        bool opportunisticAdmission = false,
        DownloadHostConcurrencyController.DownloadAdmissionLease? preacquiredAdmission = null,
        FileSourceAttempt sourceAttempt = default,
        SegmentedReadProgress? readProgress = null)
    {
        await using var ownedAdmission = preacquiredAdmission;
        for (var attempt = 1; attempt <= retryOptions.MaxAttemptsPerSource; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var range = rangeProvider();
            if (attempt > 1) DownloadNetworkObservation.Retried();
            try
            {
                var reservedAdmission = attempt == 1 ? ownedAdmission : null;
                return await ExecuteAttemptAsync(
                    resolution,
                    attempt,
                    (context, token) => operation(context, range, token),
                    noResultStatus: null,
                    cancellationToken,
                    configureRequest: (request, _) => ConfigureSegmentRequest(request, range, strongETagProvider()),
                    allowResponseStatus: null,
                    sensitiveHeaders,
                    speedMeter,
                    enableSlowBodyWatchdog: true,
                    opportunisticAdmission,
                    preacquiredAdmission: reservedAdmission,
                    expectedFileSize: range.TotalLength,
                    sourceAttempt: sourceAttempt,
                    readProgress: readProgress).ConfigureAwait(false);
            }
            catch (OpportunisticDownloadAdmissionUnavailableException)
            {
                throw;
            }
            catch (SegmentedRangeSourceSwitchException)
            {
                throw;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var failure = ClassifyException(exception);
                if (failure.IsHostThrottled)
                    failure.WithDisposition(DownloadFailureDisposition.SwitchSource);
                RecordHostResult(resolution, failure);
                RecordCandidateFailure(resolution, failure);
                var retry = failure.Disposition is DownloadFailureDisposition.RetryCurrentSource
                    && attempt < retryOptions.MaxAttemptsPerSource;
                logger.LogWarning(
                    failure,
                    "Segmented range attempt failed. ResolvedSourceKind={ResolvedSourceKind} ChunkId={ChunkId} RangeStart={RangeStart} RangeEnd={RangeEnd} TotalLength={TotalLength} Attempt={Attempt} FailureReason={FailureReason} FailureDisposition={FailureDisposition} StatusCode={StatusCode} FinalHost={FinalHost} FailureHop={FailureHop} Action={Action}",
                    resolution.ResolvedSourceKind,
                    range.ChunkId,
                    range.Start,
                    range.End,
                    range.TotalLength,
                    attempt,
                    failure.Reason,
                    failure.Disposition,
                    failure.StatusCode is null ? null : (int)failure.StatusCode.Value,
                    failure.FinalHost,
                    failure.Details.GetValueOrDefault("FailureHop"),
                    retry ? "RetryRange" : failure.Disposition is DownloadFailureDisposition.Abort ? "Abort" : "StopSource");
                if (!retry)
                    throw failure;
                await Task.Delay(GetRetryDelay(failure, attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        throw SafeExceptionLog.Describe(new InvalidOperationException("The segmented range retry loop exited unexpectedly."), "DownloadValidation", ("Reason", "The segmented range retry loop exited unexpectedly."));
    }

    private bool ShouldUseSegmentedDownload(
        IReadOnlyList<ResolvedDownloadRequest> candidates,
        DownloadIntegrityExpectation integrity,
        DownloadFileOptions? options)
    {
        if (!integrity.HasStrongHash
            && !(options?.AllowUnverifiedSegmentedDownload == true && !integrity.IsVerifiable)
            || integrity.ExpectedSize.HasValue && integrity.ExpectedSize.Value < minimumSegmentedDownloadSize)
            return false;
        if ((options?.PersistenceMode ?? DownloadPersistenceMode.TaskScopedResumable)
            is not DownloadPersistenceMode.TaskScopedResumable)
            return false;
        if (GetGlobalConcurrencySnapshot().CurrentTarget < 2)
            return false;
        return candidates.Count > 0;
    }

    private static int CalculateUsefulSegmentedWorkers(long remainingLength) =>
        (int)Math.Min(
            MaximumSegmentedWorkersPerFile,
            Math.Max(
                1d,
                Math.Ceiling(
                    remainingLength
                    / (SegmentedSplitThreshold * AdaptiveSegmentDownloadSession.TailSplitFraction))));

    private sealed class AdaptiveSegmentAlreadyCompleteException : Exception;

    private static DownloadSegmentRange GetRemainingSegmentRange(AdaptiveDownloadSegment segment)
    {
        if (!segment.TryGetAttemptRange(out var range))
            throw new AdaptiveSegmentAlreadyCompleteException();
        return new DownloadSegmentRange(range.Start, range.End, range.TotalLength, range.ChunkId);
    }

    private void ReportSlowRangeSwitch(AdaptiveDownloadSegment segment, ResolvedDownloadRequest backup)
    {
        logger.LogDebug(
            "Slow range will continue from the alternate source. ChunkId={ChunkId} NextOffset={NextOffset} BackupHost={BackupHost}",
            segment.ChunkId, segment.NextOffset, GetCandidateHost(backup));
        DownloadNetworkObservation.Retried();
    }

    private static void UpdateMaximum(ref int maximum, int value)
    {
        while (true)
        {
            var current = Volatile.Read(ref maximum);
            if (current >= value
                || Interlocked.CompareExchange(ref maximum, value, current) == current)
            {
                return;
            }
        }
    }

    private static void ConfigureSegmentRequest(
        HttpRequestMessage request,
        DownloadSegmentRange range,
        string? strongETag)
    {
        request.Headers.Range = new RangeHeaderValue(
            range.Start,
            range.OpenEnded ? null : range.End);
        request.Headers.AcceptEncoding.Clear();
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (!string.IsNullOrWhiteSpace(strongETag))
            request.Headers.TryAddWithoutValidation("If-Range", strongETag);
    }

    private static ValidatedSegmentRange ValidateSegmentResponse(
        HttpResponseMessage response,
        DownloadSegmentRange expected,
        string? strongETag,
        bool rejectHtmlContent = false)
    {
        if (rejectHtmlContent && ResumableDownloadFileSession.IsHtmlResponse(response))
        {
            throw SafeExceptionLog.Describe(
                new DownloadContentValidationException("The server returned an HTML document instead of the expected binary file."),
                "DownloadContentValidationException",
                ("Reason", "UnexpectedHtmlContent"),
                ("ContentType", response.Content.Headers.ContentType?.MediaType));
        }

        var contentRange = response.Content.Headers.ContentRange;
        if (response.StatusCode == HttpStatusCode.PartialContent
            && contentRange is not null
            && contentRange.Length.HasValue
            && expected.TotalLength.HasValue
            && contentRange.Length.Value != expected.TotalLength.Value)
        {
            throw SafeExceptionLog.Describe(
                new DownloadContentValidationException("The partial response total length did not match the expected file size."),
                "DownloadContentValidationException",
                ("Reason", "PartialResponseTotalLengthMismatch"),
                ("ExpectedBytes", expected.TotalLength.Value),
                ("ActualBytes", contentRange.Length.Value));
        }

        if (response.StatusCode != HttpStatusCode.PartialContent
            || response.Content.Headers.ContentEncoding.Count != 0
            || contentRange is null
            || !string.Equals(contentRange.Unit, "bytes", StringComparison.OrdinalIgnoreCase)
            || contentRange.From != expected.Start
            || !contentRange.To.HasValue
            || contentRange.To.Value < expected.Start
            || !expected.OpenEnded && contentRange.To.Value > expected.End
            || !contentRange.Length.HasValue
            || contentRange.Length.Value <= contentRange.To.Value)
        {
            throw new SegmentedDownloadNotSupportedException("The partial response did not describe the requested byte range.");
        }

        var actualLength = contentRange.To.Value - expected.Start + 1;
        if (response.Content.Headers.ContentLength.HasValue
            && response.Content.Headers.ContentLength.Value != actualLength)
        {
            throw new SegmentedDownloadNotSupportedException("The partial response Content-Length did not match Content-Range.");
        }

        var responseETag = GetStrongETag(response);
        if (strongETag is not null
            && !string.Equals(strongETag, responseETag, StringComparison.Ordinal))
        {
            throw new SegmentedDownloadNotSupportedException("The source representation changed during segmented download.");
        }

        return new ValidatedSegmentRange(
            expected.Start,
            expected.OpenEnded ? Math.Min(contentRange.To.Value, expected.End) : contentRange.To.Value,
            contentRange.Length.Value,
            null);
    }

    private static string? GetStrongETag(HttpResponseMessage response)
    {
        var entityTag = response.Headers.ETag;
        return entityTag is not null && !entityTag.IsWeak ? entityTag.ToString() : null;
    }

    private static ResolvedDownloadRequest PinFinalHttpsResolution(
        ResolvedDownloadRequest resolution,
        Uri? finalUri)
    {
        if (finalUri is null
            || !finalUri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return resolution;
        }
        if (Uri.TryCreate(resolution.ActualUrl, UriKind.Absolute, out var originalUri) && originalUri == finalUri)
            return resolution;
        return resolution with { ActualUrl = finalUri.AbsoluteUri, HealthCandidateHost = GetCandidateHost(resolution) };
    }

    private static async Task ObserveSegmentTasksAsync(IEnumerable<Task> tasks)
    {
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static Action<int, long, long?>? OffsetAttemptProgress(
        Action<int, long, long?>? progress,
        int offset)
    {
        if (progress is null || offset == 0)
            return progress;
        return (attempt, progressedBytes, totalBytes) =>
            progress(attempt + offset, progressedBytes, totalBytes);
    }

    private readonly record struct DownloadSegmentRange(
        long Start,
        long End,
        long? TotalLength,
        int ChunkId,
        bool OpenEnded = false);
    private readonly record struct ValidatedSegmentRange(
        long Start,
        long End,
        long TotalLength,
        string? FinalHost);
    private readonly record struct SegmentedProbeResult(
        bool IsSequential,
        ValidatedSegmentRange? Range,
        Uri? FinalUri,
        string FinalHost,
        string? StrongETag = null,
        SegmentedSlowSourceRecovery? SlowSourceRecovery = null,
        AdaptiveDownloadSegment? Segment = null)
    {
        public static SegmentedProbeResult Sequential(string finalHost) =>
            new(true, null, null, finalHost);
    }
    private readonly record struct SegmentedDownloadAttemptResult(
        int AttemptCount,
        ResolvedDownloadRequest? Resolution,
        ResolvedDownloadRequest? SequentialFirst = null);

    private sealed class FileDownloadRecovery
    {
        private int nodeRedispatched;
        private int slowRangeSourceSwitched;
        private int tailStarted;
        private volatile string? slowHost;
        public string? SlowHost { get => slowHost; set => slowHost = value; }
        public bool UsedAlternateRange { get; set; }
        public bool TryRedispatchNode() => Interlocked.CompareExchange(ref nodeRedispatched, 1, 0) == 0;
        public void ReleaseNodeRedispatch() => Volatile.Write(ref nodeRedispatched, 0);
        public bool TrySwitchSlowRangeSource() => Interlocked.CompareExchange(ref slowRangeSourceSwitched, 1, 0) == 0;
        public bool TryStartTail() => Interlocked.CompareExchange(ref tailStarted, 1, 0) == 0;
    }

    private readonly record struct FileSourceAttempt(
        FileDownloadRecovery? Recovery,
        Func<bool>? BackupIsReady,
        Func<string, ResolvedDownloadRequest?>? RangeBackup = null);

    private sealed class SegmentedDownloadNotSupportedException(string message)
        : DownloadAttemptException(
            DownloadFailureDisposition.SwitchSource,
            DownloadFailureReason.InvalidContent,
            message);

    /// <summary>
    /// 按解析后的候选源和每源重试次数执行操作，并汇总所有可恢复失败用于最终诊断。
    /// </summary>
    private async Task<DownloadLookupResult<T>> ExecuteCoreAsync<T>(
        string originalUrl,
        DownloadSourcePreference preference,
        string? categoryHint,
        Func<DownloadAttemptContext, CancellationToken, Task<T>> operation,
        Func<HttpStatusCode, bool>? noResultStatus,
        bool lookupMode,
        Action<HttpRequestMessage, ResolvedDownloadRequest>? configureRequest,
        Func<HttpStatusCode, bool>? allowResponseStatus,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        DownloadExecutionMode executionMode,
        IReadOnlyList<ResolvedDownloadRequest>? fileCandidates,
        CancellationToken cancellationToken,
        ResolvedDownloadRequest? singleCandidate = null,
        Action? onRecoverableFailure = null,
        bool logExhaustion = true,
        long? expectedFileSize = null,
        FileDownloadRecovery? fileRecovery = null)
    {
        using var networkObservation = DownloadNetworkObservation.Current is null ? new DownloadNetworkObservation() : null;
        if (executionMode is DownloadExecutionMode.FileSourceRounds)
        {
            if (lookupMode || noResultStatus is not null)
                throw SafeExceptionLog.Describe(new InvalidOperationException("File source rounds do not support lookup requests."), "DownloadValidation", ("Reason", "File source rounds do not support lookup requests."));

            return await ExecuteFileSourceRoundsAsync(
                originalUrl,
                fileCandidates ?? throw new InvalidOperationException("File source rounds require resolved candidates."),
                operation,
                configureRequest,
                allowResponseStatus,
                sensitiveHeaders,
                speedMeter,
                cancellationToken,
                expectedFileSize,
                fileRecovery ?? new FileDownloadRecovery()).ConfigureAwait(false);
        }

        using var diagnosticRequest = DownloadDiagnostics.BeginRequest(logger);
        // 候选顺序已经包含用户偏好和镜像回退策略；每个源内部重试耗尽后才切换下一源。
        var candidates = singleCandidate is null
            ? (await PrepareCandidatesAsync(ResolveFileCandidates([originalUrl], preference, categoryHint), preference, cancellationToken).ConfigureAwait(false)).ToList()
            : [singleCandidate];
        candidates = candidates.OrderBy(GetCandidateCooldown).ThenBy(IsCandidateDegraded).ToList();
        var failures = new List<Exception>();
        var sourceFailures = new List<SourceFailure>();
        var noResultSourceCount = 0;
        ResolvedDownloadRequest? lastResolution = null;

        for (var candidateIndex = 0; candidateIndex < candidates.Count; candidateIndex++)
        {
            var resolution = candidates[candidateIndex];
            DownloadNetworkObservation.SelectCandidate(resolution.ActualUrl);
            lastResolution = resolution;
            var sourceReportedNoResult = false;
            var mirrorForbiddenRetried = false;

            for (var attempt = 1; attempt <= retryOptions.MaxAttemptsPerSource; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (attempt > 1) DownloadNetworkObservation.Retried();

                try
                {
                    var value = await ExecuteAttemptAsync(
                        resolution,
                        attempt,
                        operation,
                        noResultStatus,
                        cancellationToken,
                        configureRequest,
                        allowResponseStatus,
                        sensitiveHeaders,
                        speedMeter,
                        enableSlowBodyWatchdog: category is not (DownloadConcurrencyCategory.Metadata or DownloadConcurrencyCategory.InteractiveVersionCatalog)).ConfigureAwait(false);
                    LogRecoveredRequest(resolution, attempt, failures);
                    return DownloadLookupResult<T>.Success(value);
                }
                catch (DownloadNoResultException exception)
                {
                    sourceReportedNoResult = true;
                    onRecoverableFailure?.Invoke();
                    logger.LogDebug(
                        exception,
                        "Download source explicitly reported no result. RequestedSourcePreference={RequestedSourcePreference} ResourceCategory={ResourceCategory} OriginalUrl={OriginalUrl} ActualUrl={ActualUrl} ResolvedSourceKind={ResolvedSourceKind} Attempt={Attempt}",
                        preference,
                        resolution.ResourceCategory,
                        DownloadUriLogSanitizer.Sanitize(resolution.OriginalUrl),
                        DownloadUriLogSanitizer.Sanitize(resolution.ActualUrl),
                        resolution.ResolvedSourceKind,
                        attempt);
                    break;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    var failure = ClassifyException(exception);
                    if (failure.IsTransientMirrorForbidden)
                    {
                        if (mirrorForbiddenRetried) failure.WithDisposition(DownloadFailureDisposition.SwitchSource);
                        mirrorForbiddenRetried = true;
                    }
                    RecordHostResult(resolution, failure);
                    RecordCandidateFailure(resolution, failure);
                    // Abort 表示请求本身或本地写入不可通过换源修复；其余分类决定重试当前源还是直接换源。
                    if (failure.Disposition is DownloadFailureDisposition.Abort)
                    {
                        LogFailure(resolution, attempt, failure, retryCurrentSource: false);
                        throw failure;
                    }

                    onRecoverableFailure?.Invoke();
                    failures.Add(failure);
                    sourceFailures.Add(new SourceFailure(resolution.ResolvedSourceKind, failure.Reason, failure.StatusCode));
                    var retryCurrentSource = failure.Disposition is DownloadFailureDisposition.RetryCurrentSource
                        && attempt < retryOptions.MaxAttemptsPerSource
                        && !(failure.StatusCode is HttpStatusCode.TooManyRequests
                            && candidates.Skip(candidateIndex + 1).Any(candidate => GetCandidateCooldown(candidate) <= TimeSpan.Zero));
                    LogFailure(resolution, attempt, failure, retryCurrentSource);

                    if (!retryCurrentSource)
                        break;

                    var retryDelay = GetRetryDelay(failure, attempt);
                    logger.LogInformation("Download retry scheduled. RetryDelay={RetryDelay} Attempt={Attempt}", retryDelay, attempt);
                    if (!failure.IsHostThrottled)
                        await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                }
            }

            if (sourceReportedNoResult)
                noResultSourceCount++;
        }

        if (lookupMode && noResultSourceCount == candidates.Count)
            return DownloadLookupResult<T>.NotFound();

        var finalResolution = lastResolution
            ?? throw new InvalidOperationException($"No download candidates were available for {originalUrl}.");
        var finalException = failures.LastOrDefault()
            ?? new InvalidOperationException($"No download source returned a usable result for {originalUrl}.");
        if (logExhaustion)
            LogExhaustedRequest(finalResolution, sourceFailures);
        throw new DownloadSourceRequestException(finalResolution, finalException, failures);
    }

    private async Task<DownloadLookupResult<T>> ExecuteFileSourceRoundsAsync<T>(
        string originalUrl,
        IReadOnlyList<ResolvedDownloadRequest> candidates,
        Func<DownloadAttemptContext, CancellationToken, Task<T>> operation,
        Action<HttpRequestMessage, ResolvedDownloadRequest>? configureRequest,
        Func<HttpStatusCode, bool>? allowResponseStatus,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        CancellationToken cancellationToken,
        long? expectedFileSize,
        FileDownloadRecovery recovery)
    {
        using var diagnosticRequest = DownloadDiagnostics.BeginRequest(logger);
        var activeCandidateIndexes = Enumerable.Range(0, candidates.Count).ToList();
        var failures = new List<Exception>();
        var sourceFailures = new List<SourceFailure>();
        var maxAttemptsPerFileSource = Math.Max(1, retryOptions.MaxFileAttemptsPerSource);
        var attempts = new int[candidates.Count];
        var fileAttemptCount = 0;
        var mirrorForbiddenRetried = new HashSet<int>();
        ResolvedDownloadRequest? lastResolution = null;

        for (var round = 1; activeCandidateIndexes.Count > 0; round++)
        {
            activeCandidateIndexes = activeCandidateIndexes.OrderBy(index => GetCandidateCooldown(candidates[index]))
                .ThenBy(index => IsCandidateDegraded(candidates[index])).ToList();
            var nextRoundCandidateIndexes = new List<int>();
            var nextRoundFailures = new List<DownloadAttemptException>();

            for (var position = 0; position < activeCandidateIndexes.Count; position++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var candidateIndex = activeCandidateIndexes[position];
                var resolution = candidates[candidateIndex];
                var cooldown = GetCandidateCooldown(resolution);
                if (cooldown > TimeSpan.Zero && activeCandidateIndexes.Any(index => index != candidateIndex
                    && GetCandidateCooldown(candidates[index]) <= TimeSpan.Zero))
                {
                    // Defer this candidate without spending its attempt budget.
                    nextRoundCandidateIndexes.Add(candidateIndex);
                    logger.LogInformation("Download source deferred during host cooldown. SourceKind={SourceKind} CooldownMs={CooldownMs}",
                        resolution.ResolvedSourceKind, cooldown.TotalMilliseconds);
                    continue;
                }
                var sourceAttempt = default(FileSourceAttempt);
                if (round == 1 && candidates.Count > 1)
                {
                    var alternatives = activeCandidateIndexes.Skip(position + 1).Select(index => candidates[index]);
                    sourceAttempt = new FileSourceAttempt(recovery, () => HasReadyAlternativeHost(resolution, alternatives));
                }
                DownloadNetworkObservation.SelectCandidate(resolution.ActualUrl);
                lastResolution = resolution;

                try
                {
                    var attempt = ++attempts[candidateIndex];
                    if (attempt > 1) DownloadNetworkObservation.Retried();
                    var value = await ExecuteAttemptAsync(
                        resolution,
                        attempt,
                        operation,
                        noResultStatus: null,
                        cancellationToken: cancellationToken,
                        configureRequest: configureRequest,
                        allowResponseStatus: allowResponseStatus,
                        sensitiveHeaders: sensitiveHeaders,
                        speedMeter: speedMeter,
                        enableSlowBodyWatchdog: true,
                        expectedFileSize: expectedFileSize,
                        sourceAttempt: sourceAttempt,
                        progressAttemptNumber: ++fileAttemptCount).ConfigureAwait(false);
                    LogRecoveredRequest(resolution, attempt, failures);
                    return DownloadLookupResult<T>.Success(value);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    var failure = ClassifyException(exception);
                    if (failure.IsTransientMirrorForbidden && !mirrorForbiddenRetried.Add(candidateIndex))
                        failure.WithDisposition(DownloadFailureDisposition.SwitchSource);
                    RecordHostResult(resolution, failure);
                    RecordCandidateFailure(resolution, failure);
                    if (failure.Disposition is DownloadFailureDisposition.Abort)
                    {
                        LogFailure(resolution, attempts[candidateIndex], failure, retryCurrentSource: false);
                        throw failure;
                    }

                    failures.Add(failure);
                    sourceFailures.Add(new SourceFailure(resolution.ResolvedSourceKind, failure.Reason, failure.StatusCode));
                    var retryAllowed = failure.Disposition is DownloadFailureDisposition.RetryCurrentSource
                        && attempts[candidateIndex] < maxAttemptsPerFileSource;
                    var retryCurrentSource = retryAllowed && failure.Reason is DownloadFailureReason.BodyTooSlow;
                    // Avoidance is a first-round preference. If alternatives fail,
                    // the next round can still use the original node.
                    var retryInLaterRound = (retryAllowed && !retryCurrentSource)
                        || failure is DownloadSourceAvoidedException
                        || (attempts[candidateIndex] < maxAttemptsPerFileSource
                            && failure is DownloadBodyTooSlowException { EstimatedRemainingSeconds: not null });
                    if (retryInLaterRound)
                    {
                        nextRoundCandidateIndexes.Add(candidateIndex);
                        nextRoundFailures.Add(failure);
                    }

                    LogFailure(
                        resolution,
                        attempts[candidateIndex],
                        failure,
                        retryCurrentSource: retryCurrentSource,
                        sourceRound: round,
                        retryInLaterRound: retryInLaterRound,
                        remainingCandidateCount: activeCandidateIndexes.Count - position - 1);

                    if (retryCurrentSource)
                    {
                        // Re-enter the same candidate (and its redirect entry)
                        // without creating a separate low-speed retry budget.
                        await Task.Delay(GetRetryDelay(failure, attempts[candidateIndex]), cancellationToken).ConfigureAwait(false);
                        position--;
                    }
                }
            }

            if (nextRoundCandidateIndexes.Count == 0)
                break;

            var retryDelay = nextRoundFailures
                .Where(failure => !failure.IsHostThrottled)
                .Select(failure => GetRetryDelay(failure, round))
                .DefaultIfEmpty(TimeSpan.Zero)
                .Min();
            logger.LogInformation(
                "File download source round exhausted. OriginalUrl={OriginalUrl} CompletedRound={CompletedRound} MaxFileAttemptsPerSource={MaxFileAttemptsPerSource} RetryCandidateCount={RetryCandidateCount} RetryDelay={RetryDelay}",
                DownloadUriLogSanitizer.Sanitize(originalUrl),
                round,
                maxAttemptsPerFileSource,
                nextRoundCandidateIndexes.Count,
                retryDelay);
            if (retryDelay > TimeSpan.Zero)
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
            activeCandidateIndexes = nextRoundCandidateIndexes;
        }

        var finalResolution = lastResolution
            ?? throw new InvalidOperationException($"No download candidates were available for {originalUrl}.");
        var finalException = failures.LastOrDefault()
            ?? new InvalidOperationException($"No download source returned a usable result for {originalUrl}.");
        LogExhaustedRequest(finalResolution, sourceFailures);
        throw new DownloadSourceRequestException(finalResolution, finalException, failures);
    }

    private static IReadOnlyList<ResolvedDownloadRequest> ResolveFileCandidates(
        IReadOnlyList<string> originalUrls,
        DownloadSourcePreference preference,
        string? categoryHint)
    {
        ArgumentNullException.ThrowIfNull(originalUrls);
        var candidates = new List<ResolvedDownloadRequest>();
        var seenActualUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var originalUrl in originalUrls.Where(url => !string.IsNullOrWhiteSpace(url)))
        {
            foreach (var candidate in MinecraftDownloadSourceResolver.EnumerateRequests(originalUrl,
                preference is DownloadSourcePreference.Auto ? DownloadSourcePreference.Official : preference, categoryHint))
            {
                if (seenActualUrls.Add(candidate.ActualUrl))
                    candidates.Add(candidate with { RequestedSourcePreference = preference });
            }
        }

        if (candidates.Count == 0)
            throw new ArgumentException("At least one file download URL is required.", nameof(originalUrls));
        return candidates;
    }

    private async Task<IReadOnlyList<ResolvedDownloadRequest>> PrepareCandidatesAsync(
        IReadOnlyList<ResolvedDownloadRequest> candidates, DownloadSourcePreference preference, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (preference is DownloadSourcePreference.Auto && candidates.Count > 1
            && candidates.Any(candidate => candidate.ResolvedSourceKind.StartsWith("BmclApi", StringComparison.Ordinal)))
        {
            var selected = await automaticSourceSelector.SelectAsync(logger, token).ConfigureAwait(false);
            candidates = candidates.OrderBy(candidate =>
                candidate.ResolvedSourceKind.StartsWith("BmclApi", StringComparison.Ordinal) != (selected.Preference is DownloadSourcePreference.BmclApi)).ToArray();
        }
        return candidates.OrderBy(GetCandidateCooldown).ThenBy(IsCandidateDegraded).ToArray();
    }

    /// <summary>
    /// 在并发租约内完成单次 HTTP 响应和调用方操作，并把状态码转换为统一失败类型。
    /// </summary>
    private async Task<T> ExecuteAttemptAsync<T>(
        ResolvedDownloadRequest resolution,
        int attempt,
        Func<DownloadAttemptContext, CancellationToken, Task<T>> operation,
        Func<HttpStatusCode, bool>? noResultStatus,
        CancellationToken cancellationToken,
        Action<HttpRequestMessage, ResolvedDownloadRequest>? configureRequest,
        Func<HttpStatusCode, bool>? allowResponseStatus,
        DownloadRequestHeaders? sensitiveHeaders,
        SpeedMeter? speedMeter,
        bool enableSlowBodyWatchdog,
        bool opportunisticAdmission = false,
        DownloadHostConcurrencyController.DownloadAdmissionLease? preacquiredAdmission = null,
        long? expectedFileSize = null,
        FileSourceAttempt sourceAttempt = default,
        SegmentedReadProgress? readProgress = null,
        int? progressAttemptNumber = null)
    {
        DownloadNetworkObservation.SelectCandidate(resolution.ActualUrl);
        using var requestScope = DownloadDiagnostics.BeginRequest(logger);
        using var attemptScope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["Attempt"] = attempt, ["SourceKind"] = resolution.ResolvedSourceKind,
            ["ResourceCategory"] = resolution.ResourceCategory
        });
        // 租约覆盖响应处理，而不只是发送请求，防止大量响应体同时占用网络与磁盘。
        await using var reservedAdmission = preacquiredAdmission;
        var isBmclApi = resolution.ResolvedSourceKind.StartsWith("BmclApi", StringComparison.Ordinal);
        await using var transportResult = await transport.SendAsync(
            resolution.ActualUrl,
            cancellationToken,
            configureRequest is null ? null : request => configureRequest(request, resolution),
            sensitiveHeaders,
            opportunisticAdmission,
            preacquiredAdmission: reservedAdmission,
            entryRedirected: resolution.HealthCandidateHost is null
                ? () => hostHealthTracker.RecordSuccess(resolution.ResolvedSourceKind, GetCandidateHost(resolution))
                : null,
            shouldAvoidHost: sourceAttempt.Recovery is { } fileRecovery ? uri =>
                fileRecovery.SlowHost is { } slowHost && (string.Equals(uri.Host, slowHost, StringComparison.OrdinalIgnoreCase)
                    || hostConcurrencyController.GetRemainingCooldown(uri) > TimeSpan.Zero)
                || isBmclApi && hostHealthTracker.ShouldAvoidNode(uri.Host)
                    && sourceAttempt.BackupIsReady?.Invoke() == true : null,
            tryAcquireRedispatch: isBmclApi && resolution.HealthCandidateHost is null && sourceAttempt.Recovery is { } nodeRecovery
                ? (entry, node) =>
                {
                    if (!hostHealthTracker.ShouldAvoidNode(node.Host) || !nodeRecovery.TryRedispatchNode())
                        return null;
                    var lease = hostHealthTracker.TryAcquireRedispatch(entry, node);
                    if (lease is null)
                    {
                        nodeRecovery.ReleaseNodeRedispatch();
                        logger.LogDebug("Skipping mirror entry redispatch due to shared quota. EntryHost={EntryHost} NodeHost={NodeHost}",
                            entry.Host, node.Host);
                    }
                    return lease;
                }
                : null,
            logResponse: false).ConfigureAwait(false);
        using var response = transportResult.Response;
        var globalConcurrency = GetGlobalConcurrencySnapshot();
        var redirectedMirrorNode = isBmclApi
            && (transportResult.RedirectCount > 0 || resolution.HealthCandidateHost is not null);

        if (noResultStatus?.Invoke(response.StatusCode) is true)
        {
            LogResponse("NotFound", null);
            throw new DownloadNoResultException(
                $"The source returned HTTP {(int)response.StatusCode} for a lookup request.");
        }

        if (!response.IsSuccessStatusCode && allowResponseStatus?.Invoke(response.StatusCode) is not true)
        {
            var origin = transportResult.AdmissionOrigin ?? DownloadHostConcurrencyController.NormalizeOrigin(transportResult.FinalUri);
            var failure = transportResult.DescribeFailure(CreateStatusFailure(response, transportResult.FinalUri)).WithFinalOrigin(origin);
            // Publish cooldown before releasing this response's admission lease,
            // so queued requests recheck it before sending more traffic.
            if (failure.IsHostThrottled)
                hostConcurrencyController.DeferRequests(origin, failure.RetryAfter ?? retryOptions.ThrottleRetryDelay);
            throw failure;
        }

        var telemetry = new DownloadAttemptTelemetry();
        using var heartbeat = new Timer(_ => logger.LogInformation("Download body still running. Host={Host} Attempt={Attempt} DownloadedBytes={DownloadedBytes} BodyDuration={BodyDuration}", transportResult.FinalHost, attempt, telemetry.BodyBytes, telemetry.BodyDuration), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        try
        {
            telemetry.StartBody();
            var expectedBodyLength = response.StatusCode is HttpStatusCode.PartialContent
                && response.Content.Headers.ContentRange is { From: { } rangeStart, To: { } rangeEnd }
                && rangeEnd >= rangeStart
                    ? rangeEnd - rangeStart + 1
                    : response.StatusCode is HttpStatusCode.OK ? expectedFileSize : null;
            await DownloadResponseThrottler.ApplyAsync(
                response,
                bandwidthLimiter,
                cancellationToken,
                bodyIdleTimeout: retryOptions.BodyIdleTimeout,
                firstByteTimeout: retryOptions.FirstByteTimeout,
                slowBodyReadThreshold: enableSlowBodyWatchdog ? retryOptions.SlowBodyReadThreshold : null,
                minimumBodyBytesPerSecond: retryOptions.MinimumBodyBytesPerSecond,
                timeProvider: timeProvider,
                reportBodyBytes: telemetry.ReportBodyBytes,
                speedMeter: speedMeter,
                expectedContentLength: expectedBodyLength,
                shouldSwitchSlowSource: sourceAttempt.BackupIsReady is { } backupIsReady && expectedBodyLength is > 0
                        ? seconds => sourceAttempt.Recovery?.SlowHost is null && bandwidthLimiter?.IsEnabled != true
                            && response.StatusCode is HttpStatusCode.OK
                            && seconds > Math.Min(retryOptions.MaximumEstimatedRemainingTime.TotalSeconds,
                                expectedFileSize >= LargeSingleStreamRecoverySize ? double.PositiveInfinity : SmallFileRecoverySeconds)
                            && backupIsReady()
                        : null,
                rangeProgress: response.StatusCode is HttpStatusCode.PartialContent ? readProgress : null).ConfigureAwait(false);
            var value = await operation(
                new DownloadAttemptContext(resolution, response, transportResult, progressAttemptNumber ?? attempt)
                {
                    HasReadyAlternative = sourceAttempt.BackupIsReady
                },
                cancellationToken).ConfigureAwait(false);
            LogResponse("Completed", telemetry);
            if (resolution.HealthCandidateHost is null && transportResult.RedirectCount == 0)
                hostHealthTracker.RecordSuccess(resolution.ResolvedSourceKind, GetCandidateHost(resolution));
            if (redirectedMirrorNode)
                hostHealthTracker.RecordValidNodeResponse(transportResult.FinalHost);
            return value;
        }
        catch (DownloadNoResultException)
        {
            LogResponse("NotFound", telemetry);
            throw;
        }
        catch (DownloadAttemptException exception)
        {
            var slowFailure = exception as DownloadBodyTooSlowException;
            if (slowFailure?.EstimatedRemainingSeconds is { } estimatedSeconds && sourceAttempt.Recovery is { } recovery)
            {
                recovery.SlowHost = transportResult.FinalHost;
                logger.LogInformation("Slow file transfer will try another source. Host={Host} EstimatedRemainingSeconds={EstimatedRemainingSeconds}",
                    transportResult.FinalHost, estimatedSeconds);
            }
            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (redirectedMirrorNode && exception.Reason is DownloadFailureReason.InvalidContent
                && (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase)))
            {
                hostHealthTracker.RecordInvalidContentNode(transportResult.FinalHost);
            }
            DescribeBodyFailure(exception);
            logger.LogWarning(
                exception,
                "Download transport failed after response headers. FinalHost={FinalHost} Attempt={Attempt} FailureReason={FailureReason} StatusCode={StatusCode} ResponseHeadersDuration={ResponseHeadersDuration} ResponseBodyDuration={ResponseBodyDuration} DownloadedBytes={DownloadedBytes} AverageBytesPerSecond={AverageBytesPerSecond} SlowReadDuration={SlowReadDuration} SlowReadBytes={SlowReadBytes} SlowReadBytesPerSecond={SlowReadBytesPerSecond} GlobalActive={GlobalActive} GlobalWaiting={GlobalWaiting} GlobalTarget={GlobalTarget} HostOrigin={HostOrigin}",
                transportResult.FinalHost,
                attempt,
                exception.Reason,
                (int)response.StatusCode,
                transportResult.ResponseHeadersDuration,
                telemetry.BodyDuration,
                telemetry.BodyBytes,
                telemetry.AverageBytesPerSecond,
                slowFailure?.ReadDuration,
                slowFailure?.BytesRead,
                slowFailure?.BytesPerSecond,
                globalConcurrency.ActiveCount,
                globalConcurrency.WaitingCount,
                globalConcurrency.CurrentTarget,
                transportResult.AdmissionOrigin);
            throw;
        }
        catch (SegmentedRangeSourceSwitchException)
        {
            LogResponse("SwitchedSource", telemetry);
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            LogResponse("Canceled", telemetry);
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw DescribeBodyFailure(new DownloadBodyInterruptedException("The response body read timed out.", exception));
        }
        catch (JsonException exception)
        {
            throw DescribeBodyFailure(new DownloadContentValidationException("The response body is not valid JSON.", exception)
                .WithDetail("ExpectedFormat", "JSON"));
        }
        catch (XmlException exception)
        {
            throw DescribeBodyFailure(new DownloadContentValidationException("The response body is not valid XML.", exception)
                .WithDetail("ExpectedFormat", "XML"));
        }
        catch (HttpRequestException exception)
        {
            throw DescribeBodyFailure(new DownloadBodyInterruptedException("The response body network read failed.", exception));
        }
        catch (IOException exception)
        {
            throw DescribeBodyFailure(new DownloadBodyInterruptedException("The response body ended unexpectedly.", exception));
        }
        catch
        {
            LogResponse("Failed", telemetry);
            throw;
        }

        DownloadAttemptException DescribeBodyFailure(DownloadAttemptException failure) => transportResult.DescribeFailure(failure)
            .WithDetail("FirstBodyByteMs", telemetry.FirstBodyByteMs)
            .WithDetail("ResponseBodyMs", telemetry.BodyDuration.TotalMilliseconds)
            .WithDetail("DownloadedBytes", telemetry.BodyBytes);

        void LogResponse(string outcome, DownloadAttemptTelemetry? body)
        {
            if (!logger.IsEnabled(LogLevel.Debug))
                return;
            logger.LogDebug(
                "Download HTTP attempt finished. Outcome={Outcome} EntryHost={EntryHost} FinalUrl={FinalUrl} RedirectHosts={RedirectHosts} StatusCode={StatusCode} HttpVersion={HttpVersion} RequestedRange={RequestedRange} ContentRange={ContentRange} QueueMs={QueueMs} HeadersMs={HeadersMs} FirstBodyByteMs={FirstBodyByteMs} BodyMs={BodyMs} Bytes={Bytes}",
                outcome, transportResult.OriginalUri.Host, DownloadUriLogSanitizer.Sanitize(transportResult.FinalUri),
                transportResult.RedirectHosts, (int)response.StatusCode, response.Version, transportResult.RequestedRange,
                response.Content.Headers.ContentRange?.ToString(), (long)transportResult.QueueDuration.TotalMilliseconds,
                (long)transportResult.ResponseHeadersDuration.TotalMilliseconds, body?.FirstBodyByteMs,
                (long?)body?.BodyDuration.TotalMilliseconds, body?.BodyBytes);
        }
    }

    private DownloadAttemptException CreateStatusFailure(HttpResponseMessage response, Uri finalUri)
    {
        var statusCode = response.StatusCode;
        var value = (int)statusCode;
        var mirrorForbidden = statusCode is HttpStatusCode.Forbidden
            && finalUri.Host.Equals("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase);
        var retry = statusCode is HttpStatusCode.RequestTimeout
            or HttpStatusCode.TooManyRequests
            || mirrorForbidden
            || value is >= 500 and <= 599
            || value is < 400 or > 499;
        return new DownloadAttemptException(
            retry
                ? DownloadFailureDisposition.RetryCurrentSource
                : DownloadFailureDisposition.SwitchSource,
            DownloadFailureReason.HttpStatus,
            $"The source returned HTTP {value} ({statusCode}).",
            statusCode: statusCode,
            retryAfter: statusCode is HttpStatusCode.TooManyRequests || mirrorForbidden
                ? ParseRetryAfter(response) ?? retryOptions.ThrottleRetryDelay : null)
        { IsTransientMirrorForbidden = mirrorForbidden };
    }

    internal TimeSpan GetRetryDelay(DownloadAttemptException failure, int attempt)
    {
        if (failure.IsHostThrottled && failure.RetryAfter.HasValue)
            return failure.RetryAfter.Value;

        var multiplier = Math.Pow(2, Math.Max(attempt - 1, 0));
        var milliseconds = Math.Min(
            retryOptions.RetryDelay.TotalMilliseconds * multiplier,
            retryOptions.MaximumRetryDelay.TotalMilliseconds);
        var jitterMilliseconds = 300 * Math.Clamp(nextRetryJitter(), 0, 1);
        return TimeSpan.FromMilliseconds(Math.Min(
            retryOptions.MaximumRetryDelay.TotalMilliseconds,
            milliseconds + jitterMilliseconds));
    }

    private static TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Delta is { } delta)
            return delta < TimeSpan.Zero ? TimeSpan.Zero : delta;
        if (retryAfter?.Date is { } date)
        {
            var delay = date - DateTimeOffset.UtcNow;
            return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
        }
        return null;
    }

    /// <summary>
    /// 将网络、响应体、本地文件和内容校验异常分类为终止、重试当前源或切换源。
    /// </summary>
    private static DownloadAttemptException ClassifyException(Exception exception)
    {
        if (exception is DownloadAttemptException downloadAttemptException)
            return downloadAttemptException;

        if (exception is JsonException or XmlException)
        {
            return new DownloadContentValidationException(
                "The response content could not be parsed.",
                exception);
        }

        if (exception is HttpRequestException or IOException or OperationCanceledException)
        {
            return new DownloadAttemptException(
                DownloadFailureDisposition.RetryCurrentSource,
                DownloadFailureReason.Network,
                "The download attempt failed due to a transient network error.",
                exception);
        }

        return new DownloadAttemptException(
            DownloadFailureDisposition.Abort,
            DownloadFailureReason.LocalFileSystem,
            "The download attempt failed due to a non-network error.",
            exception);
    }

    private ValueTask<IImportConcurrencyLease> AcquireLeaseAsync(CancellationToken cancellationToken)
    {
        return category switch
        {
            DownloadConcurrencyCategory.Metadata => limiter.AcquireMetadataSlotAsync(cancellationToken),
            DownloadConcurrencyCategory.Modpack => limiter.AcquireModpackDownloadSlotAsync(cancellationToken),
            DownloadConcurrencyCategory.Runtime => limiter.AcquireRuntimeDownloadSlotAsync(cancellationToken),
            DownloadConcurrencyCategory.InteractiveVersionCatalog => AcquireInteractiveVersionSlotAsync(cancellationToken),
            _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unsupported download concurrency category.")
        };
    }

    private async ValueTask<IImportConcurrencyLease> AcquireInteractiveVersionSlotAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.StartNew();
        await InteractiveVersionSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        logger.LogDebug("Interactive version request admission acquired. QueueDurationMs={QueueDurationMs}", started.ElapsedMilliseconds);
        return new InteractiveVersionLease();
    }

    private sealed class InteractiveVersionLease : IImportConcurrencyLease
    {
        private int released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0)
                InteractiveVersionSlots.Release();
        }
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private ValueTask<DownloadHostConcurrencyController.DownloadAdmissionLease> AcquireAdmissionAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        return hostConcurrencyController.AcquireAsync(
            uri,
            token => AcquireRateLimitedLeaseAsync(uri, token),
            cancellationToken);
    }

    private DownloadHostConcurrencyController.DownloadAdmissionLease?
        TryAcquireOpportunisticAdmission(Uri uri)
    {
        return hostConcurrencyController.TryAcquireAvailable(
            uri,
            () => limiter.TryAcquireAvailableDownloadSlot(out var lease)
                ? lease
                : null);
    }

    private async ValueTask<IImportConcurrencyLease> AcquireRateLimitedLeaseAsync(
        Uri uri,
        CancellationToken cancellationToken)
    {
        await bmclApiRequestRateLimiter.WaitAsync(uri, cancellationToken).ConfigureAwait(false);
        return await AcquireLeaseAsync(cancellationToken).ConfigureAwait(false);
    }

    private void RecordHostResult(
        ResolvedDownloadRequest resolution,
        DownloadAttemptException failure)
    {
        if (failure is DownloadCooldownWaitException)
        {
            logger.LogWarning(failure,
                "Download source cooldown wait budget exceeded; trying another source if available. HostOrigin={HostOrigin} RemainingCooldownMs={RemainingCooldownMs}",
                failure.FinalOrigin, failure.RetryAfter?.TotalMilliseconds);
            return; // No new HTTP response: do not extend cooldown again.
        }
        var origin = failure.FinalOrigin;
        if (string.IsNullOrWhiteSpace(origin)
            && Uri.TryCreate(resolution.ActualUrl, UriKind.Absolute, out var uri))
        {
            origin = DownloadHostConcurrencyController.NormalizeOrigin(uri);
        }
        if (failure.IsHostThrottled && !string.IsNullOrWhiteSpace(origin))
        {
            var delay = failure.RetryAfter ?? retryOptions.ThrottleRetryDelay;
            hostConcurrencyController.DeferRequests(origin, delay);
            if (delay > DownloadHostConcurrencyController.MaximumCooldownWait)
            {
                failure.WithDisposition(DownloadFailureDisposition.SwitchSource)
                    .WithDetail("Reason", "HostCooldownWaitBudgetExceeded")
                    .WithDetail("CooldownWaitBudgetMs", DownloadHostConcurrencyController.MaximumCooldownWait.TotalMilliseconds);
                logger.LogWarning("Download host cooldown exceeds wait budget; trying another source if available. HostOrigin={HostOrigin} StatusCode={StatusCode} ServerRetryAfterMs={ServerRetryAfterMs} CooldownWaitBudgetMs={CooldownWaitBudgetMs}",
                    origin, (int?)failure.StatusCode, delay.TotalMilliseconds, DownloadHostConcurrencyController.MaximumCooldownWait.TotalMilliseconds);
            }
            else
                logger.LogInformation("Download host cooldown applied. HostOrigin={HostOrigin} StatusCode={StatusCode} CooldownMs={CooldownMs}",
                    origin, (int?)failure.StatusCode, delay.TotalMilliseconds);
        }
    }

    private (int ActiveCount, int WaitingCount, int CurrentTarget) GetGlobalConcurrencySnapshot()
    {
        var snapshot = limiter.DownloadSnapshot;
        return (snapshot.ActiveCount, snapshot.WaitingCount, snapshot.CurrentTarget);
    }

    private sealed class DownloadAttemptTelemetry
    {
        private readonly Stopwatch bodyStopwatch = new();
        private long bodyBytes;
        private long firstBodyByteMs = -1;

        public long BodyBytes => Interlocked.Read(ref bodyBytes);
        public TimeSpan BodyDuration => bodyStopwatch.Elapsed;
        public long? FirstBodyByteMs
        {
            get
            {
                var elapsed = Interlocked.Read(ref firstBodyByteMs);
                return elapsed >= 0 ? elapsed : null;
            }
        }
        public double AverageBytesPerSecond => BodyDuration.TotalSeconds <= 0
            ? 0
            : BodyBytes / BodyDuration.TotalSeconds;

        public void StartBody() => bodyStopwatch.Start();
        public void ReportBodyBytes(long bytes)
        {
            if (Interlocked.Add(ref bodyBytes, bytes) == bytes)
                Interlocked.Exchange(ref firstBodyByteMs, bodyStopwatch.ElapsedMilliseconds);
        }
    }

    private static string GetCandidateHost(ResolvedDownloadRequest resolution) => resolution.HealthCandidateHost ??
        (Uri.TryCreate(resolution.ActualUrl, UriKind.Absolute, out var uri) ? uri.Host : string.Empty);

    private bool HasReadyAlternativeHost(ResolvedDownloadRequest resolution, IEnumerable<ResolvedDownloadRequest> remaining)
        => FindReadyAlternative(resolution, remaining) is not null;

    private ResolvedDownloadRequest? FindReadyAlternative(ResolvedDownloadRequest resolution, IEnumerable<ResolvedDownloadRequest> remaining)
    {
        var host = GetCandidateHost(resolution);
        return remaining.FirstOrDefault(other => !string.Equals(GetCandidateHost(other), host, StringComparison.OrdinalIgnoreCase)
            && GetCandidateCooldown(other) <= TimeSpan.Zero && !IsCandidateDegraded(other));
    }

    private TimeSpan GetCandidateCooldown(ResolvedDownloadRequest resolution) =>
        Uri.TryCreate(resolution.ActualUrl, UriKind.Absolute, out var uri)
            ? hostConcurrencyController.GetRemainingCooldown(uri) : TimeSpan.Zero;

    // Health only affects ordering. Even a degraded or redirected host may be
    // the last working source, so it must still receive a real request.
    private bool IsCandidateDegraded(ResolvedDownloadRequest resolution) =>
        hostHealthTracker.ShouldAvoid(resolution.ResolvedSourceKind, GetCandidateHost(resolution));

    private void RecordCandidateFailure(ResolvedDownloadRequest resolution, DownloadAttemptException failure)
    {
        var failureHop = failure.RedirectCount is null ? "Unknown"
            : resolution.HealthCandidateHost is not null || failure.RedirectCount > 0 ? "Node" : "Entry";
        failure.WithDetail("FailureHop", failureHop);
        if (failureHop == "Entry")
            hostHealthTracker.RecordFailure(resolution.ResolvedSourceKind, GetCandidateHost(resolution), failure.Reason, failure.StatusCode);
        else if (failureHop == "Node" && failure.FinalHost is { } node
            && resolution.ResolvedSourceKind.StartsWith("BmclApi", StringComparison.Ordinal))
            hostHealthTracker.RecordNodeNetworkFailure(node, failure.Reason, failure.StatusCode);
    }

    private static void CaptureNetworkCounts(DownloadAttemptException failure)
    {
        if (DownloadNetworkObservation.Current is { } network)
            failure.WithDetail("HttpRequestCount", network.Sends).WithDetail("RetryCount", network.Retries);
    }

    private void LogRecoveredRequest(
        ResolvedDownloadRequest resolution,
        int attempt,
        IReadOnlyList<Exception> failures)
    {
        if (failures.Count == 0)
            return;

        var failureReasons = failures
            .OfType<DownloadAttemptException>()
            .Select(failure => failure.Reason)
            .Distinct()
            .Order()
            .ToArray();
        logger.LogWarning(
            "Download recovered after retry or source fallback. ResourceCategory={ResourceCategory} FinalSource={FinalSource} Attempt={Attempt} RecoveredFailureCount={RecoveredFailureCount} FailureReasons={FailureReasons}",
            resolution.ResourceCategory,
            resolution.ResolvedSourceKind,
            attempt,
            failures.Count,
            failureReasons);
    }

    private void LogExhaustedRequest(
        ResolvedDownloadRequest resolution,
        IReadOnlyList<SourceFailure> failures)
    {
        var summary = string.Join("; ", failures
            .GroupBy(failure => (failure.SourceKind, failure.Reason, failure.StatusCode))
            .Select(group =>
                $"{group.Key.SourceKind}: {group.Key.Reason}"
                + (group.Key.StatusCode is { } status ? $" (HTTP {(int)status})" : string.Empty)
                + $" x{group.Count()}"));
        logger.LogError(
            "Download exhausted all sources. ResourceCategory={ResourceCategory} OriginalUrl={OriginalUrl} FailureCount={FailureCount} FailureSummary={FailureSummary}",
            resolution.ResourceCategory,
            DownloadUriLogSanitizer.Sanitize(resolution.OriginalUrl),
            failures.Count,
            summary);
    }

    private readonly record struct SourceFailure(
        string SourceKind,
        DownloadFailureReason Reason,
        HttpStatusCode? StatusCode);

    private void LogFailure(
        ResolvedDownloadRequest resolution,
        int attempt,
        DownloadAttemptException failure,
        bool retryCurrentSource,
        int? sourceRound = null,
        bool retryInLaterRound = false,
        int remainingCandidateCount = 0)
    {
        failure.WithDetail("NetworkAttempts", DownloadNetworkObservation.Current?.Sends);
        CaptureNetworkCounts(failure);
        var concurrency = GetGlobalConcurrencySnapshot();
        failure.WithDetail("GlobalActive", concurrency.ActiveCount).WithDetail("GlobalWaiting", concurrency.WaitingCount)
            .WithDetail("GlobalTarget", concurrency.CurrentTarget);
        var slowFailure = failure as DownloadBodyTooSlowException;
        logger.LogWarning(
            failure,
            "Download resource attempt failed. RequestedSourcePreference={RequestedSourcePreference} ResourceCategory={ResourceCategory} OriginalUrl={OriginalUrl} ActualUrl={ActualUrl} ResolvedSourceKind={ResolvedSourceKind} FinalHost={FinalHost} FailureHop={FailureHop} Attempt={Attempt} SourceRound={SourceRound} FailureReason={FailureReason} FailureDisposition={FailureDisposition} StatusCode={StatusCode} RetryCurrentSource={RetryCurrentSource} RetryInLaterRound={RetryInLaterRound} RemainingCandidateCount={RemainingCandidateCount} SlowReadDuration={SlowReadDuration} SlowReadBytes={SlowReadBytes} SlowReadBytesPerSecond={SlowReadBytesPerSecond}",
            resolution.RequestedSourcePreference,
            resolution.ResourceCategory,
            DownloadUriLogSanitizer.Sanitize(resolution.OriginalUrl),
            DownloadUriLogSanitizer.Sanitize(resolution.ActualUrl),
            resolution.ResolvedSourceKind,
            failure.FinalHost,
            failure.Details.GetValueOrDefault("FailureHop"),
            attempt,
            sourceRound,
            failure.Reason,
            failure.Disposition,
            failure.StatusCode is null ? null : (int)failure.StatusCode.Value,
            retryCurrentSource,
            retryInLaterRound,
            remainingCandidateCount,
            slowFailure?.ReadDuration,
            slowFailure?.BytesRead,
            slowFailure?.BytesPerSecond);
    }

    private enum DownloadExecutionMode
    {
        PerSourceRetries,
        FileSourceRounds
    }

    internal sealed class DownloadSourceRequestException : Exception, ISafeDiagnosticException
    {
        public DownloadSourceRequestException(
            ResolvedDownloadRequest resolution,
            Exception innerException,
            IReadOnlyList<Exception>? failures = null)
            : base($"Download request failed for {DownloadUriLogSanitizer.Sanitize(resolution.ActualUrl)}", innerException)
        {
            Resolution = resolution;
            Failures = failures ?? [innerException];
        }

        public string DiagnosticCode => "DownloadSourcesExhausted";
        public IReadOnlyDictionary<string, object?> DiagnosticFields => new Dictionary<string, object?>
        {
            ["SourceKind"] = Resolution.ResolvedSourceKind,
            ["NetworkAttempts"] = NetworkAttempts,
            ["RetryCount"] = RetryCount,
            ["FallbackUsed"] = FallbackUsed,
            ["AttemptFailures"] = Failures.Select(exception => SafeExceptionLog.Format(exception, includeStack: false)).ToArray()
        };
        public int NetworkAttempts { get; } = DownloadNetworkObservation.Current?.Sends ?? 0;
        public int RetryCount { get; } = DownloadNetworkObservation.Current?.Retries ?? 0;
        public bool FallbackUsed { get; } = DownloadNetworkObservation.Current?.CandidateCount > 1;
        public ResolvedDownloadRequest Resolution { get; }
        public IReadOnlyList<Exception> Failures { get; }
    }

}
