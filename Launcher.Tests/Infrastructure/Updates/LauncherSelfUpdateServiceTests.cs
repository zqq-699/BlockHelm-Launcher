using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Launcher.Application;
using Launcher.Application.Services;
using Launcher.Infrastructure.Minecraft;
using Launcher.Infrastructure.Updates;

namespace Launcher.Tests.Infrastructure.Updates;

public sealed class LauncherSelfUpdateServiceTests : IDisposable
{
    private const string GiteeUrl = "https://gitee.com/zqq-699/BlockHelm-Launcher/releases/download/v1.0.1/BlockHelm_Launcher_x64.exe";
    private const string GitHubUrl = "https://github.com/zqq-699/BlockHelm-Launcher/releases/download/v1.0.1/BlockHelm_Launcher_x64.exe";
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("new launcher");
    private static readonly string PayloadHash = Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();
    private readonly string tempRoot = Path.Combine(Path.GetTempPath(), "launcher-self-update-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task VerifiedExecutableStartsUpdateMode()
    {
        ProcessStartInfo? startedProcess = null;
        var handler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        using var service = CreateService(handler, startInfo => { startedProcess = startInfo; return true; });

        var result = await service.StartUpdateAsync(CreateUpdate());

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(result.DownloadedFilePath!));
        Assert.NotNull(startedProcess);
        Assert.Contains("--apply-update", startedProcess.ArgumentList);
        Assert.Contains("--pid", startedProcess.ArgumentList);
        Assert.Contains("1234", startedProcess.ArgumentList);
        Assert.Contains("--target", startedProcess.ArgumentList);
        Assert.Contains(Path.Combine(tempRoot, "BlockHelm-Launcher.exe"), startedProcess.ArgumentList);
        Assert.Contains("--restart", startedProcess.ArgumentList);
    }

    [Fact]
    public async Task HtmlLoginPageOnPrimarySourceFallsBackToSecondaryMirror()
    {
        ProcessStartInfo? startedProcess = null;
        var handler = new DownloadHandler()
            .RespondHtml(GiteeUrl, "<html><body>Please sign in to Gitee</body></html>")
            .Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate([
            new LauncherUpdateDownloadUrl("gitee", GiteeUrl, 1),
            new LauncherUpdateDownloadUrl("github", GitHubUrl, 2)]);

        using var service = CreateService(handler, startInfo => { startedProcess = startInfo; return true; });
        var result = await service.StartUpdateAsync(update);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.NotNull(startedProcess);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(result.DownloadedFilePath!));
        Assert.Contains(GiteeUrl, handler.Requests);
        Assert.Contains(GitHubUrl, handler.Requests);
    }

    [Fact]
    public async Task HashMismatchFallsBackToNextMirrorAndFailsCleanlyWhenAllMirrorsMismatch()
    {
        var corruptPayload = Encoding.UTF8.GetBytes("bad launcher");
        var fallbackHandler = new DownloadHandler()
            .Respond(GiteeUrl, HttpStatusCode.OK, corruptPayload)
            .Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate([
            new LauncherUpdateDownloadUrl("gitee", GiteeUrl, 1),
            new LauncherUpdateDownloadUrl("github", GitHubUrl, 2)]);

        using var fallbackService = CreateService(fallbackHandler, _ => true);
        var fallbackResult = await fallbackService.StartUpdateAsync(update);
        Assert.True(fallbackResult.Succeeded, fallbackResult.ErrorMessage);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(fallbackResult.DownloadedFilePath!));
        Assert.Contains(GiteeUrl, fallbackHandler.Requests);
        Assert.Contains(GitHubUrl, fallbackHandler.Requests);

        var starts = 0;
        var allBadHandler = new DownloadHandler()
            .Respond(GiteeUrl, HttpStatusCode.OK, corruptPayload)
            .Respond(GitHubUrl, HttpStatusCode.OK, corruptPayload);
        using var allBadService = CreateService(allBadHandler, _ => { starts++; return true; });
        var allBadResult = await allBadService.StartUpdateAsync(update with { Version = "1.0.2" });

        Assert.False(allBadResult.Succeeded);
        Assert.Contains(GiteeUrl, allBadHandler.Requests);
        Assert.Contains(GitHubUrl, allBadHandler.Requests);
        Assert.Equal(0, starts);
        Assert.Empty(Directory.EnumerateFiles(tempRoot, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task SegmentedRangeMirrorDownloadsSuccessfullyAfterPrimaryHtmlLoginPage()
    {
        var largePayload = CreateDeterministicPayload(512 * 1024);
        var largeHash = Convert.ToHexString(SHA256.HashData(largePayload)).ToLowerInvariant();
        var handler = new DownloadHandler()
            .RespondHtml(GiteeUrl, "<html><body>Login required</body></html>")
            .RespondRange(GitHubUrl, largePayload);
        var update = CreateUpdate([
            new LauncherUpdateDownloadUrl("gitee", GiteeUrl, 1),
            new LauncherUpdateDownloadUrl("github", GitHubUrl, 2)]) with
        {
            SizeBytes = largePayload.Length,
            Sha256 = largeHash,
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };

        using var service = CreateService(handler, _ => true, minimumSegmentedDownloadSize: 300 * 1024);
        var result = await service.StartUpdateAsync(update);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(largePayload, await File.ReadAllBytesAsync(result.DownloadedFilePath!));
        Assert.True(handler.RangeRequestCount >= 1);
    }

    [Fact]
    public async Task NonRangeMirrorReturningFull200StreamSucceedsWithoutFallingBack()
    {
        var largePayload = CreateDeterministicPayload(512 * 1024);
        var largeHash = Convert.ToHexString(SHA256.HashData(largePayload)).ToLowerInvariant();
        var handler = new DownloadHandler()
            .Respond(GiteeUrl, HttpStatusCode.OK, largePayload)
            .RespondRange(GitHubUrl, largePayload);
        var update = CreateUpdate([
            new LauncherUpdateDownloadUrl("gitee", GiteeUrl, 1),
            new LauncherUpdateDownloadUrl("github", GitHubUrl, 2)]) with
        {
            SizeBytes = largePayload.Length,
            Sha256 = largeHash,
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };

        using var service = CreateService(handler, _ => true, minimumSegmentedDownloadSize: 300 * 1024);
        var result = await service.StartUpdateAsync(update);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(largePayload, await File.ReadAllBytesAsync(result.DownloadedFilePath!));
        Assert.Equal([GiteeUrl], handler.Requests);
    }

    [Theory]
    [InlineData(0, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData(12, "abcd")]
    public async Task MissingIntegrityMetadataNeverDownloads(long size, string sha256)
    {
        var handler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate() with { SizeBytes = size, Sha256 = sha256 };

        using var service = CreateService(handler, _ => true);
        var result = await service.StartUpdateAsync(update);

        Assert.False(result.Succeeded);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ArbitraryHttpsMirrorWithValidIntegrityStartsUpdateMode()
    {
        const string cdnUrl = "https://cdn.example.test/releases/v1.0.1/BlockHelm_Launcher_arm64.exe";
        ProcessStartInfo? startedProcess = null;
        var handler = new DownloadHandler().Respond(cdnUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate([new LauncherUpdateDownloadUrl("cdn", cdnUrl, 1)]) with
        {
            DownloadUrl = cdnUrl,
            DownloadFileName = "BlockHelm_Launcher_arm64.exe",
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };

        using var service = CreateService(handler, startInfo => { startedProcess = startInfo; return true; });
        var result = await service.StartUpdateAsync(update);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.NotNull(startedProcess);
        Assert.Equal([cdnUrl], handler.Requests);
    }

    [Fact]
    public async Task HttpsRedirectsUpToLimitSucceedAndExceedingTenOrDowngradingToHttpFail()
    {
        var okHandler = new DownloadHandler();
        for (var i = 0; i < 6; i++)
            okHandler.Redirect($"https://mirror{i}.example.test/app.exe", $"https://mirror{i + 1}.example.test/app.exe");
        okHandler.Respond("https://mirror6.example.test/app.exe", HttpStatusCode.OK, Payload);
        var okUpdate = CreateUpdate([new LauncherUpdateDownloadUrl("cdn", "https://mirror0.example.test/app.exe", 1)]) with
        {
            DownloadUrl = "https://mirror0.example.test/app.exe",
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };
        using var okService = CreateService(okHandler, _ => true);
        var okResult = await okService.StartUpdateAsync(okUpdate);
        Assert.True(okResult.Succeeded, okResult.ErrorMessage);

        var downgradeHandler = new DownloadHandler()
            .Redirect("https://cdn.example.test/app.exe", "http://cdn.example.test/app.exe");
        var downgradeUpdate = CreateUpdate([new LauncherUpdateDownloadUrl("cdn", "https://cdn.example.test/app.exe", 1)]) with
        {
            DownloadUrl = "https://cdn.example.test/app.exe",
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };
        using var downgradeService = CreateService(downgradeHandler, _ => true);
        var downgradeResult = await downgradeService.StartUpdateAsync(downgradeUpdate);
        Assert.False(downgradeResult.Succeeded);

        var loopHandler = new DownloadHandler();
        for (var i = 0; i <= 10; i++)
            loopHandler.Redirect($"https://hop{i}.example.test/app.exe", $"https://hop{i + 1}.example.test/app.exe");
        loopHandler.Respond("https://hop11.example.test/app.exe", HttpStatusCode.OK, Payload);
        var loopUpdate = CreateUpdate([new LauncherUpdateDownloadUrl("cdn", "https://hop0.example.test/app.exe", 1)]) with
        {
            DownloadUrl = "https://hop0.example.test/app.exe",
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };
        using var loopService = CreateService(loopHandler, _ => true);
        var loopResult = await loopService.StartUpdateAsync(loopUpdate);
        Assert.False(loopResult.Succeeded);
    }

    [Fact]
    public async Task StageUpdateAppliesDeferredOnExitAndImmediateStartReusesStagedFileWithoutDuplicateRequests()
    {
        ProcessStartInfo? deferredStart = null;
        var exitHandler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate() with { VersionCode = 1000199 };
        using (var exitService = CreateService(exitHandler, startInfo => { deferredStart = startInfo; return true; }))
        {
            var stageResult = await exitService.StageUpdateAsync(update);
            Assert.True(stageResult.Succeeded, stageResult.ErrorMessage);
            Assert.True(exitService.IsUpdateStaged(update));
            Assert.Null(deferredStart);

            var appliedOnExit = exitService.TryApplyStagedUpdateOnExit("1.0.0");
            Assert.True(appliedOnExit);
            Assert.NotNull(deferredStart);
            Assert.Contains("--apply-update", deferredStart.ArgumentList);
            Assert.DoesNotContain("--restart", deferredStart.ArgumentList);
            Assert.False(exitService.TryApplyStagedUpdateOnExit("1.0.0"));
        }

        ProcessStartInfo? restartOnExitStart = null;
        var restartHandler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        using (var restartService = CreateService(restartHandler, startInfo => { restartOnExitStart = startInfo; return true; }))
        {
            var stageResult = await restartService.StageUpdateAsync(update with { Version = "1.0.5" });
            Assert.True(stageResult.Succeeded, stageResult.ErrorMessage);
            Assert.True(restartService.TryApplyStagedUpdateOnExit("1.0.0", restart: true));
            Assert.NotNull(restartOnExitStart);
            Assert.Contains("--apply-update", restartOnExitStart.ArgumentList);
            Assert.Contains("--restart", restartOnExitStart.ArgumentList);
        }

        ProcessStartInfo? immediateStart = null;
        var reuseHandler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        using var reuseService = CreateService(reuseHandler, startInfo => { immediateStart = startInfo; return true; });
        var staged = await reuseService.StageUpdateAsync(update with { Version = "1.0.3" });
        Assert.True(staged.Succeeded);
        Assert.Single(reuseHandler.Requests);

        var started = await reuseService.StartUpdateAsync(update with { Version = "1.0.3" });
        Assert.True(started.Succeeded, started.ErrorMessage);
        Assert.Single(reuseHandler.Requests);
        Assert.NotNull(immediateStart);
        Assert.Contains("--restart", immediateStart.ArgumentList);
        Assert.False(reuseService.TryApplyStagedUpdateOnExit("1.0.0"));
    }

    [Fact]
    public async Task CancelingForegroundWaitKeepsBackgroundDownloadRunningForExitApply()
    {
        var releaseDownload = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DownloadHandler().RespondDelayed(GitHubUrl, Payload, requestStarted, releaseDownload.Task);
        var update = CreateUpdate() with { Version = "1.0.4", VersionCode = 1000499 };
        ProcessStartInfo? deferredStart = null;

        using var service = CreateService(handler, startInfo => { deferredStart = startInfo; return true; });
        using var callerCts = new CancellationTokenSource();
        var startTask = service.StartUpdateAsync(update, progress: null, callerCts.Token);

        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startTask);

        releaseDownload.SetResult();
        var stageResult = await service.StageUpdateAsync(update);
        Assert.True(stageResult.Succeeded, stageResult.ErrorMessage);
        Assert.True(service.IsUpdateStaged(update));
        Assert.Single(handler.Requests);

        Assert.True(service.TryApplyStagedUpdateOnExit("1.0.0"));
        Assert.NotNull(deferredStart);
        Assert.Contains("--apply-update", deferredStart.ArgumentList);
        Assert.DoesNotContain("--restart", deferredStart.ArgumentList);
    }

    [Fact]
    public async Task PartialHtml206OnPrimaryFallsBackToSegmentedDownloadOnSecondaryMirror()
    {
        var largePayload = CreateDeterministicPayload(512 * 1024);
        var largeHash = Convert.ToHexString(SHA256.HashData(largePayload)).ToLowerInvariant();
        var handler = new DownloadHandler()
            .RespondPartialHtml(GiteeUrl, "<html>login</html>", largePayload.Length)
            .RespondRange(GitHubUrl, largePayload);
        var update = CreateUpdate([
            new LauncherUpdateDownloadUrl("gitee", GiteeUrl, 1),
            new LauncherUpdateDownloadUrl("github", GitHubUrl, 2)]) with
        {
            Version = "1.0.8",
            SizeBytes = largePayload.Length,
            Sha256 = largeHash,
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };

        using var service = CreateService(handler, _ => true, minimumSegmentedDownloadSize: 300 * 1024);
        var result = await service.StageUpdateAsync(update);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(largePayload, await File.ReadAllBytesAsync(result.DownloadedFilePath!));
        Assert.True(handler.RangeRequestCount >= 1);
    }

    [Fact]
    public async Task TryApplyStagedUpdateOnExitSkipsDowngradeAndCorruptedDiskFile()
    {
        var starts = 0;
        var handler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate() with { Version = "1.0.9", VersionCode = 1000999 };
        using (var downgradeService = CreateService(handler, _ => { starts++; return true; }))
        {
            Assert.True((await downgradeService.StageUpdateAsync(update)).Succeeded);
            Assert.False(downgradeService.TryApplyStagedUpdateOnExit("1.0.9"));
            Assert.Equal(0, starts);
        }

        using var corruptService = CreateService(handler, _ => { starts++; return true; });
        var staged = await corruptService.StageUpdateAsync(update with { Version = "1.0.10" });
        Assert.True(staged.Succeeded);
        await File.WriteAllBytesAsync(staged.DownloadedFilePath!, Encoding.UTF8.GetBytes("corrupt"));
        Assert.False(corruptService.TryApplyStagedUpdateOnExit("1.0.0"));
        Assert.Equal(0, starts);
    }

    [Fact]
    public async Task CancelStagedUpdateFailsSupersededDownloadAndSerializesSubsequentDownload()
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;
        var handler = new DownloadHandler().RespondCustom(GitHubUrl, async (request, ct) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(ct);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(Payload)
            };
        });
        var update = CreateUpdate() with { Version = "1.0.11", VersionCode = 1001199 };
        using var service = CreateService(handler, _ => true);

        var firstTask = service.StageUpdateAsync(update);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        service.CancelStagedUpdate();

        var firstResult = await firstTask;
        Assert.False(firstResult.Succeeded);
        Assert.False(service.IsUpdateStaged(update));

        var secondResult = await service.StageUpdateAsync(update);
        Assert.True(secondResult.Succeeded, secondResult.ErrorMessage);
        Assert.True(service.IsUpdateStaged(update));
    }

    [Fact]
    public async Task CorruptedStagedPackageFailsVerificationAndRedownloadsCleanly()
    {
        var handler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate() with { Version = "1.0.6", VersionCode = 1000699 };
        using var service = CreateService(handler, _ => true);

        var firstStage = await service.StageUpdateAsync(update);
        Assert.True(firstStage.Succeeded, firstStage.ErrorMessage);
        Assert.True(await service.VerifyStagedUpdateAsync(update));

        await File.WriteAllBytesAsync(firstStage.DownloadedFilePath!, Encoding.UTF8.GetBytes("tampered"));

        Assert.False(await service.VerifyStagedUpdateAsync(update));
        Assert.False(service.IsUpdateStaged(update));

        var redownload = await service.StageUpdateAsync(update);
        Assert.True(redownload.Succeeded, redownload.ErrorMessage);
        Assert.Equal(Payload, await File.ReadAllBytesAsync(redownload.DownloadedFilePath!));
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task CustomMirrorPathResemblingLoaderRouteIsNotRewritten()
    {
        const string customUrl = "https://cdn.example.test/forge/releases/BlockHelm_Launcher_x64.exe";
        var handler = new DownloadHandler().Respond(customUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate([new LauncherUpdateDownloadUrl("cdn", customUrl, 1)]) with
        {
            Version = "1.0.7",
            DownloadUrl = customUrl,
            AssetKind = LauncherUpdateAssetKind.WindowsExecutable
        };
        using var service = CreateService(handler, _ => true);

        var result = await service.StageUpdateAsync(update);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal([customUrl], handler.Requests);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("...")]
    public async Task DotOnlyVersionNameCannotEscapeUpdatesCacheDirectory(string maliciousVersion)
    {
        var handler = new DownloadHandler().Respond(GitHubUrl, HttpStatusCode.OK, Payload);
        var update = CreateUpdate() with { Version = maliciousVersion };
        using var service = CreateService(handler, _ => true);

        var result = await service.StageUpdateAsync(update);

        Assert.True(result.Succeeded, result.ErrorMessage);
        var updatesRoot = Path.GetFullPath(Path.Combine(tempRoot, LauncherApplicationIdentity.StorageDirectoryName, "cache", "updates"));
        var downloadedFullPath = Path.GetFullPath(result.DownloadedFilePath!);
        Assert.StartsWith(updatesRoot + Path.DirectorySeparatorChar, downloadedFullPath, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("unknown", Path.GetFileName(Path.GetDirectoryName(downloadedFullPath)));
    }

    [Theory]
    [InlineData("http://github.com/zqq-699/BlockHelm-Launcher/test.exe")]
    [InlineData("ftp://cdn.example.test/BlockHelm_Launcher_x64.exe")]
    [InlineData("not-a-valid-url")]
    public async Task InvalidExecutableUrlNeverDownloads(string url)
    {
        var handler = new DownloadHandler();
        using var service = CreateService(handler, _ => true);
        var result = await service.StartUpdateAsync(CreateUpdate() with
        {
            DownloadUrl = url,
            DownloadUrls = [new LauncherUpdateDownloadUrl("invalid", url, 1)]
        });

        Assert.False(result.Succeeded);
        Assert.Empty(handler.Requests);
    }

    private LauncherSelfUpdateService CreateService(
        DownloadHandler handler,
        Func<ProcessStartInfo, bool> startProcess,
        long minimumSegmentedDownloadSize = MinecraftDownloadRequestExecutor.MinimumSegmentedDownloadSize)
    {
        Directory.CreateDirectory(tempRoot);
        return new LauncherSelfUpdateService(
            new HttpClient(handler),
            null,
            tempRoot,
            Path.Combine(tempRoot, "BlockHelm-Launcher.exe"),
            1234,
            startProcess,
            minimumSegmentedDownloadSize: minimumSegmentedDownloadSize);
    }

    private static LauncherUpdateInfo CreateUpdate(IReadOnlyList<LauncherUpdateDownloadUrl>? urls = null) => new(
        "1.0.1", "1.0.1", "https://github.com/zqq-699/BlockHelm-Launcher/releases/tag/v1.0.1",
        GitHubUrl, null, "BlockHelm_Launcher_x64.exe", LauncherUpdateAssetKind.WindowsExecutable,
        Payload.Length, PayloadHash, DownloadUrls: urls);

    private static byte[] CreateDeterministicPayload(int size)
    {
        var data = new byte[size];
        data[0] = (byte)'M';
        data[1] = (byte)'Z';
        for (var i = 2; i < data.Length; i++)
            data[i] = (byte)((i * 31 + 17) & 0xFF);
        return data;
    }

    public void Dispose()
    {
        if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
    }

    private sealed class DownloadHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> responses = new(StringComparer.OrdinalIgnoreCase);
        private readonly object sync = new();
        public List<string> Requests { get; } = [];
        public int RangeRequestCount => Volatile.Read(ref rangeRequestCount);
        private int rangeRequestCount;

        public DownloadHandler Respond(string url, HttpStatusCode status, byte[] content)
        {
            responses[url] = (request, _) => Task.FromResult(new HttpResponseMessage(status)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(content)
            });
            return this;
        }

        public DownloadHandler RespondDelayed(
            string url,
            byte[] content,
            TaskCompletionSource requestStarted,
            Task releaseGate)
        {
            responses[url] = async (request, cancellationToken) =>
            {
                requestStarted.TrySetResult();
                await releaseGate.WaitAsync(cancellationToken).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new ByteArrayContent(content)
                };
            };
            return this;
        }

        public DownloadHandler RespondHtml(string url, string html)
        {
            responses[url] = (request, _) =>
            {
                var content = new StringContent(html, Encoding.UTF8, "text/html");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = content
                });
            };
            return this;
        }

        public DownloadHandler RespondPartialHtml(string url, string html, long advertisedTotalLength)
        {
            responses[url] = (request, _) =>
            {
                var bytes = Encoding.UTF8.GetBytes(html);
                var content = new ByteArrayContent(bytes);
                content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
                content.Headers.ContentRange = new ContentRangeHeaderValue(0, bytes.Length - 1, advertisedTotalLength);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    RequestMessage = request,
                    Content = content
                });
            };
            return this;
        }

        public DownloadHandler RespondCustom(string url, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> factory)
        {
            responses[url] = factory;
            return this;
        }

        public DownloadHandler RespondRange(string url, byte[] fullContent)
        {
            responses[url] = (request, _) =>
            {
                var range = request.Headers.Range?.Ranges.FirstOrDefault();
                if (range?.From is long from)
                {
                    Interlocked.Increment(ref rangeRequestCount);
                    var to = Math.Min(range.To ?? (fullContent.Length - 1), fullContent.Length - 1);
                    var slice = fullContent[(int)from..((int)to + 1)];
                    var content = new ByteArrayContent(slice);
                    content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, fullContent.Length);
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        RequestMessage = request,
                        Content = content
                    };
                    response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                    return Task.FromResult(response);
                }

                var full = new ByteArrayContent(fullContent);
                full.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = full
                });
            };
            return this;
        }

        public DownloadHandler Redirect(string url, string location)
        {
            responses[url] = (request, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Redirect) { RequestMessage = request };
                response.Headers.Location = new Uri(location);
                return Task.FromResult(response);
            };
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (sync)
                Requests.Add(url);
            return responses.TryGetValue(url, out var factory)
                ? factory(request, cancellationToken)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }
    }
}
