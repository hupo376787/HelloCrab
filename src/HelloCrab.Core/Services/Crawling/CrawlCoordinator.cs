using HelloCrab.Core.Services.Localization;
using System.Text.Json;
using System.Threading.Channels;
using HelloCrab.Core.Models;
using HelloCrab.Core.Services.Browser;
using HelloCrab.Core.Services.Downloading;
using HelloCrab.Core.Services.History;
using HelloCrab.Core.Services.Images;
using HelloCrab.Core.Sites;
using HelloCrab.Core.Utilities;

namespace HelloCrab.Core.Services.Crawling;

public sealed class CrawlCoordinator : IAsyncDisposable
{
    private readonly IBrowserAutomationService _browser;
    private readonly SiteAdapterRegistry _registry;
    private readonly MediaDownloadService _downloader;
    private readonly DownloadHistoryService _history;
    private readonly JsonDownloadIndex _index = new();
    private readonly object _downloadProgressGate = new();
    private readonly HashSet<string> _sessionSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _persistedAuthorMetadata = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string PlatformId, string UserId, string Folder)> _touchedAuthors = new(StringComparer.Ordinal);

    // 每一页（一次列表响应）中的所有作品处理完毕后，再按用户设置随机等待，
    // 然后才允许滚动或请求下一页。作品之间、详情解析前和媒体下载前均不等待。

    private const string CursorFetchScript = """
        async request => {
            const forbiddenHeaders = new Set([
                'accept-encoding', 'connection', 'content-length', 'cookie', 'host',
                'origin', 'referer', 'user-agent', ':authority', ':method', ':path', ':scheme'
            ]);
            const requestHeaders = request.headers || request.Headers || {};
            const headers = new Headers();
            for (const [name, value] of Object.entries(requestHeaders)) {
                const lower = name.toLowerCase();
                if (forbiddenHeaders.has(lower) || lower.startsWith('sec-')) continue;
                try { headers.set(name, value); } catch { }
            }

            const url = request.url || request.Url;
            const body = request.body ?? request.Body ?? null;
            const method = String(request.method || request.Method || (body ? 'POST' : 'GET')).toUpperCase();
            const controller = new AbortController();
            const timeoutId = setTimeout(() => controller.abort(), 30000);
            const options = {
                method,
                headers,
                credentials: 'include',
                cache: 'no-store',
                redirect: 'follow',
                signal: controller.signal
            };
            if (body && method !== 'GET' && method !== 'HEAD')
                options.body = body;

            try {
                const response = await fetch(url, options);
                const text = await response.text();
                const compactPreview = text.replace(/[\r\n\t]+/g, ' ').trim().slice(0, 180);
                const trimmed = text.trimStart();
                const bodyKind = trimmed.startsWith('{') || trimmed.startsWith('[')
                    ? 'json'
                    : trimmed.startsWith('<')
                        ? 'html'
                        : 'text';
                return {
                    ok: response.ok,
                    status: response.status,
                    statusText: response.statusText || '',
                    requestedUrl: url || '',
                    url: response.url,
                    redirected: response.redirected,
                    responseType: response.type || '',
                    contentType: response.headers.get('content-type') || '',
                    bodyLength: text.length,
                    bodyKind,
                    pageUrl: location.href,
                    documentReferrer: document.referrer || '',
                    sentHeaderNames: [...headers.keys()].sort(),
                    body: response.ok ? text : '',
                    preview: compactPreview
                };
            } finally {
                clearTimeout(timeoutId);
            }
        }
        """;

    private CancellationTokenSource? _captureCts;
    private Channel<CapturedResponse>? _channel;
    private ISiteAdapter? _activeAdapter;
    private string _downloadRoot = string.Empty;
    private string _platformDownloadRoot = string.Empty;
    private string _capturePageUrl = string.Empty;
    private CrawlerDownloadOptions _downloadOptions = new();
    private int _responseCount;
    private int? _totalWorkCount;
    private int _discoveredCount;
    private int _downloadedCount;
    private int _skippedCount;
    private int _failedCount;
    private int _processingCount;
    private int _parsedResponseCount;
    private long _responseVersion;
    private bool? _hasMore;
    private string? _nextCursor;
    private BrowserRequestSnapshot? _lastPaginationRequest;
    private string? _directFetchResponseUrl;
    private string? _douyinProfileResponseUrl;
    private DateTimeOffset _lastResponseAt;
    private DateTimeOffset _lastNewWorkAt;
    private string? _currentWork;
    private int _consecutiveCompletedDuplicates;
    private bool _duplicateStopRequested;
    private string? _currentAuthorId;
    private string? _currentAuthorName;
    private string? _currentAuthorAvatarUrl;
    private string? _currentAuthorDirectory;
    private string? _currentCoverUrl;
    private string? _currentSourceUrl;
    private bool _isDownloading;
    private bool _isDownloadIndeterminate;
    private double _downloadProgressPercent;
    private string? _downloadProgressText;
    private string? _sessionAuthorId;
    private string? _sessionAuthorName;
    private Guid? _personDetectionSessionId;

    public CrawlCoordinator(
        IBrowserAutomationService browser,
        SiteAdapterRegistry registry,
        MediaDownloadService downloader,
        DownloadHistoryService history)
    {
        _browser = browser;
        _registry = registry;
        _downloader = downloader;
        _history = history;
        _downloader.Log += (_, message) => RaiseLog(message);
        _downloader.ProgressChanged += OnDownloadProgressChanged;
    }

    public bool IsCapturing => _captureCts is not null;

    public event EventHandler<string>? Log;
    public event EventHandler<CrawlProgressSnapshot>? ProgressChanged;
    public event EventHandler<string>? Completed;

    /// <summary>磁盘空间不足时等待用户决定是否重试当前作品；没有可用界面时终止采集。</summary>
    public Func<CancellationToken, Task<bool>>? DiskSpaceRetryRequested { get; set; }

    public async Task<CrawlSessionResult> StartAsync(
        string platformId,
        string downloadRoot,
        CrawlerDownloadOptions downloadOptions,
        CancellationToken cancellationToken = default)
    {
        if (_captureCts is not null)
            throw new InvalidOperationException(RuntimeLocalization.Get("Error.Crawl.AlreadyRunning", "采集任务已经在运行。"));

        var adapter = _registry.GetRequired(platformId);

        if (!_browser.IsStarted)
            throw new InvalidOperationException(RuntimeLocalization.Get("Error.Browser.NotStarted", "请先打开浏览器。"));

        var foregroundPageUrl = await _browser.SelectForegroundPageAsync(cancellationToken);
        if (!adapter.CanHandlePage(foregroundPageUrl))
            throw new InvalidOperationException(RuntimeLocalization.Get("Error.Crawl.WrongAuthorPage", "当前活动标签页不是该平台的作者主页。请切换到作者主页标签，再点击开始采集。"));

        Directory.CreateDirectory(downloadRoot);
        ResetState();

        _activeAdapter = adapter;
        _capturePageUrl = foregroundPageUrl;
        _downloadRoot = downloadRoot;
        _platformDownloadRoot = Path.Combine(
            downloadRoot,
            PlatformFolderHelper.GetFolderName(platformId));
        Directory.CreateDirectory(_platformDownloadRoot);
        _downloadOptions = downloadOptions;
        _downloader.BeginDownloadSession(downloadOptions.DownloadSpeedLimitMBps);
        if (downloadOptions.EnablePersonDetection)
        {
            _personDetectionSessionId = Guid.NewGuid();
            _downloader.BeginPersonDetectionSession(_personDetectionSessionId.Value);
        }

        _captureCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _channel = Channel.CreateUnbounded<CapturedResponse>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _browser.ResponseReceived += OnBrowserResponse;

        var token = _captureCts.Token;
        var completionMessage = RuntimeLocalization.Get("Status.CaptureCompleted", "采集完成");
        var personDetectionTicket = PersonDetectionSessionTicket.Empty(Guid.Empty);
        string? completedAuthorId = null;
        string? completedAuthorName = null;
        string? completedAuthorFolder = null;
        var completedDownloadedCount = 0;

        RaiseLog(RuntimeLocalization.Format("Log.Crawl.Start", "开始采集：{0}", adapter.DisplayName));
        RaiseLog(RuntimeLocalization.Get("Log.Crawl.RefreshHome", "将刷新当前作者主页，以重新触发第一页作品接口。"));
        PublishProgress();

        var consumerTask = ConsumeResponsesAsync(_channel.Reader, token);
        var pageLocked = false;
        try
        {
            await _browser.SetCaptureLockAsync(true, token);
            pageLocked = true;
            _capturePageUrl = _browser.CurrentUrl;
            if (!adapter.CanHandlePage(_capturePageUrl))
            {
                throw new InvalidOperationException(
                    RuntimeLocalization.Get("Error.Crawl.LockedWrongPage", "锁定的当前标签页不是该平台的作者主页。请停止后切换到作者主页标签再试。"));
            }

            RaiseLog(RuntimeLocalization.Format("Log.Crawl.CurrentTab", "当前采集标签页：{0}", _capturePageUrl));
            RaiseLog(RuntimeLocalization.Get("Log.Crawl.TabLocked", "采集标签页已锁定：页面操作、新标签页和误导航将被阻止。"));
            await TryRecoverDouyinTotalWorkCountAsync(adapter, token);
            await _browser.ReloadAsync(token);
            await HandleVerificationChallengeIfNeededAsync(token);
            RaiseLog(RuntimeLocalization.Get("Log.Crawl.WaitFirstPage", "等待第一页作品接口和作品列表完成加载……"));
            await WaitForResponseOrNewWorkAsync(0, 0, TimeSpan.FromSeconds(20), token);
            if (!_totalWorkCount.HasValue)
                await TryRecoverDouyinTotalWorkCountAsync(adapter, token);
            await WaitUntilPipelineIdleAsync(token);
            completionMessage = await RunScrollLoopAsync(adapter, token);
            _channel.Writer.TryComplete();
            await consumerTask;
            Completed?.Invoke(this, completionMessage);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _channel.Writer.TryComplete();
            try { await consumerTask; } catch (OperationCanceledException) { }
            completionMessage = RuntimeLocalization.Get("Status.CaptureStopped", "采集已停止");
            Completed?.Invoke(this, completionMessage);
        }
        catch (OperationCanceledException ex)
        {
            try { _captureCts?.Cancel(); } catch (ObjectDisposedException) { }
            _channel.Writer.TryComplete();
            try { await consumerTask; } catch (OperationCanceledException) { }
            throw new InvalidOperationException(
                RuntimeLocalization.Get(
                    "Error.Browser.OperationCanceled",
                    "浏览器操作被意外取消。请确认采集期间作者页面没有被关闭，或重新打开作者主页后再试。"),
                ex);
        }
        catch
        {
            try { _captureCts?.Cancel(); } catch (ObjectDisposedException) { }
            _channel.Writer.TryComplete();
            try
            {
                await consumerTask;
            }
            catch (OperationCanceledException)
            {
            }
            catch (ChannelClosedException)
            {
            }

            throw;
        }
        finally
        {
            completedAuthorId = _sessionAuthorId ?? _currentAuthorId;
            completedAuthorName = _sessionAuthorName ?? _currentAuthorName;
            completedAuthorFolder = _currentAuthorDirectory;
            if (string.IsNullOrWhiteSpace(completedAuthorFolder))
                completedAuthorFolder = _touchedAuthors.Values.FirstOrDefault().Folder;
            completedDownloadedCount = _downloadedCount;

            if (_personDetectionSessionId.HasValue)
            {
                personDetectionTicket = _downloader.CompletePersonDetectionSession(
                    _personDetectionSessionId.Value);
                if (personDetectionTicket.PendingCount > 0)
                {
                    RaiseLog(RuntimeLocalization.Format("Log.Person.DownloadStageDone", "作者资源下载阶段已完成，后台仍有 {0} 张图片等待人像检测。现在可以开始采集其他作者。", personDetectionTicket.PendingCount));
                }
            }

            try
            {
                await RefreshTouchedAuthorStatsAsync();
            }
            catch (Exception ex)
            {
                RaiseLog(RuntimeLocalization.Format("Log.History.UpdateStatsFailed", "更新下载历史统计失败：{0}", ex.Message));
            }

            if (pageLocked)
            {
                try
                {
                    await _browser.SetCaptureLockAsync(false, CancellationToken.None);
                    RaiseLog(RuntimeLocalization.Get("Log.Crawl.TabUnlocked", "采集标签页已解锁。"));
                }
                catch (Exception ex)
                {
                    RaiseLog(RuntimeLocalization.Format("Log.Crawl.UnlockFailed", "解除标签页锁定失败：{0}", ex.Message));
                }
            }

            CleanupCapture();
            PublishProgress();
        }

        return new CrawlSessionResult(
            platformId,
            completionMessage,
            completedAuthorId,
            completedAuthorName,
            completedAuthorFolder,
            completedDownloadedCount,
            downloadOptions.EnablePersonDetection,
            personDetectionTicket);
    }

    public Task<PersonDetectionSessionResult> RecoverPendingPersonDetectionAsync(
        string downloadRoot,
        double confidence,
        CancellationToken cancellationToken = default)
        => _downloader.RecoverPendingPersonDetectionAsync(
            downloadRoot,
            confidence,
            cancellationToken);

    public void Stop() => _captureCts?.Cancel();

    private async void OnBrowserResponse(object? sender, BrowserResponseReceivedEventArgs response)
    {
        var adapter = _activeAdapter;
        var channel = _channel;
        var cts = _captureCts;
        if (adapter is null || channel is null || cts is null || cts.IsCancellationRequested)
            return;

        var directFetchUrl = Volatile.Read(ref _directFetchResponseUrl);
        if (!string.IsNullOrWhiteSpace(directFetchUrl)
            && string.Equals(response.Url, directFetchUrl, StringComparison.Ordinal))
        {
            // 游标直连的响应正文由 EvaluatePageAsync 直接回传并入队，避免同一响应
            // 又经过 Playwright ResponseReceived 重复解析一次。
            return;
        }

        try
        {
            if (!adapter.IsTargetResponse(
                    response.Url,
                    response.ResourceType,
                    response.StatusCode,
                    response.RequestPostData))
                return;

            if (adapter.Id.Equals("douyin", StringComparison.OrdinalIgnoreCase)
                && response.Url.Contains(
                    "/aweme/v1/web/user/profile/other",
                    StringComparison.OrdinalIgnoreCase))
            {
                _douyinProfileResponseUrl = response.Url;
            }

            var text = await response.ReadBodyAsync(cts.Token);
            if (string.IsNullOrWhiteSpace(text))
                return;

            var totalWorkCount = adapter.TryReadTotalWorkCount(
                response.Url,
                text,
                _capturePageUrl,
                response.RequestPostData);
            if (totalWorkCount.HasValue)
                SetTotalWorkCount(totalWorkCount.Value);

            if (adapter.TryHandleAuxiliaryResponse(
                    response.Url,
                    text,
                    _capturePageUrl,
                    response.RequestPostData,
                    out var auxiliaryDiagnostic))
            {
                if (!string.IsNullOrWhiteSpace(auxiliaryDiagnostic))
                    RaiseLog(auxiliaryDiagnostic);
                PublishProgress();
                return;
            }

            Interlocked.Increment(ref _responseCount);
            Interlocked.Increment(ref _responseVersion);
            _lastResponseAt = DateTimeOffset.Now;
            await channel.Writer.WriteAsync(
                new CapturedResponse(
                    response.Url,
                    text,
                    response.PageUrl,
                    response.RequestPostData,
                    new BrowserRequestSnapshot(
                        response.Url,
                        response.RequestMethod,
                        response.RequestPostData,
                        response.RequestHeaders)),
                cts.Token);
            RaiseLog(
                RuntimeLocalization.Format(
                    "Log.Crawl.ResponseCaptured",
                    "捕获作品响应：第 {0} 页",
                    _responseCount)
                + Environment.NewLine
                + $"URL: {response.Url}");
            PublishProgress();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
        catch (Exception ex)
        {
            RaiseLog(RuntimeLocalization.Format("Log.Crawl.ResponseReadFailed", "读取接口响应失败：{0}", ex.Message));
        }
    }

    private async Task ConsumeResponsesAsync(ChannelReader<CapturedResponse> reader, CancellationToken cancellationToken)
    {
        await foreach (var captured in reader.ReadAllAsync(cancellationToken))
        {
            if (_duplicateStopRequested)
                break;

            var adapter = _activeAdapter;
            if (adapter is null)
                continue;

            Interlocked.Increment(ref _processingCount);
            PublishProgress();
            try
            {
                ParsedWorkBatch batch;
                try
                {
                    batch = adapter.ParseResponse(
                        captured.ResponseUrl,
                        captured.Json,
                        _capturePageUrl,
                        captured.RequestBody);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _parsedResponseCount);
                    RaiseLog(RuntimeLocalization.Format("Log.Crawl.ResponseParseFailed", "解析作品响应失败：{0}", ex.Message));
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(batch.Diagnostic))
                    RaiseLog(batch.Diagnostic);

                if (batch.TotalWorkCount.HasValue)
                    _totalWorkCount = batch.TotalWorkCount;

                if (batch.HasMore.HasValue)
                    _hasMore = batch.HasMore;
                if (batch.HasMore.HasValue || batch.Cursor is not null)
                    _nextCursor = batch.Cursor;
                if (batch.HasMore.HasValue || batch.Cursor is not null || batch.Works.Count > 0)
                    _lastPaginationRequest = captured.Request;
                Interlocked.Increment(ref _parsedResponseCount);

                foreach (var listedWork in batch.Works)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var work = listedWork;

                    try
                    {
                        work = await adapter.EnrichWorkMetadataAsync(
                            work,
                            _browser,
                            cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        RaiseLog(RuntimeLocalization.Format("Log.Crawl.AuthorProfileFallback", "补充作者资料失败，将继续使用列表信息：{0}", ex.Message));
                    }

                    if (_sessionAuthorId is null)
                    {
                        _sessionAuthorId = work.AuthorId;
                        _sessionAuthorName = work.AuthorName;
                        RaiseLog(RuntimeLocalization.Format("Log.Crawl.AuthorBound", "本次采集已绑定作者：{0}（UID {1}）", work.AuthorName, work.AuthorId));
                    }
                    else if (!string.Equals(_sessionAuthorId, work.AuthorId, StringComparison.Ordinal))
                    {
                        RaiseLog(RuntimeLocalization.Format(
                            "Log.Crawl.OtherAuthorBlocked",
                            "已阻止其他作者作品进入下载队列：{0}（UID {1}），当前目标为 {2}（UID {3}）。",
                            work.AuthorName, work.AuthorId, _sessionAuthorName, _sessionAuthorId));
                        continue;
                    }

                    var sessionKey = $"{work.PlatformId}:{work.WorkId}";
                    if (!_sessionSeen.Add(sessionKey))
                        continue;

                    var completionKey = JsonDownloadIndex.BuildKey(work, _downloadOptions);

                    Interlocked.Increment(ref _discoveredCount);
                    _lastNewWorkAt = DateTimeOffset.Now;
                    _currentWork = FormatCurrentWork(work);
                    var authorFolder = GetAuthorFolder(_platformDownloadRoot, work);
                    _currentAuthorId = work.AuthorId;
                    _currentAuthorName = work.AuthorName;
                    _currentAuthorAvatarUrl = work.AuthorAvatarUrl;
                    _currentAuthorDirectory = authorFolder;
                    _currentCoverUrl = work.Assets
                        .FirstOrDefault(x => x.Type == MediaAssetType.Cover)?
                        .CandidateUrls.FirstOrDefault();
                    _currentSourceUrl = work.SourceUrl;
                    PublishProgress();

                    if (await _index.IsCompletedAsync(
                            authorFolder,
                            work,
                            _downloadOptions,
                            cancellationToken))
                    {
                        await RegisterTouchedAuthorAsync(work, authorFolder);

                        if (RegisterCompletedDuplicate(work.WorkId))
                            break;
                        continue;
                    }

                    try
                    {
                        var resolvedWork = await adapter.ResolveWorkAsync(
                            work,
                            _browser,
                            cancellationToken);
                        if (resolvedWork is null)
                        {
                            _consecutiveCompletedDuplicates = 0;
                            Interlocked.Increment(ref _failedCount);
                            RaiseLog(RuntimeLocalization.Format("Log.Crawl.NoMediaDetail", "作品详情未返回有效媒体，跳过：{0}", work.WorkId));
                            PublishProgress();
                            continue;
                        }

                        if (!string.Equals(
                                resolvedWork.AuthorId,
                                _sessionAuthorId,
                                StringComparison.Ordinal))
                        {
                            _consecutiveCompletedDuplicates = 0;
                            Interlocked.Increment(ref _failedCount);
                            RaiseLog(RuntimeLocalization.Format(
                                "Log.Crawl.DetailAuthorMismatch",
                                "作品详情作者不一致，已阻止下载：{0}，详情作者 UID {1}，目标 UID {2}。",
                                resolvedWork.WorkId, resolvedWork.AuthorId, _sessionAuthorId));
                            PublishProgress();
                            continue;
                        }

                        if (!resolvedWork.Assets.Any(asset =>
                                asset.Type is MediaAssetType.Video or MediaAssetType.Image))
                        {
                            _consecutiveCompletedDuplicates = 0;
                            Interlocked.Increment(ref _failedCount);
                            RaiseLog(RuntimeLocalization.Format("Log.Crawl.DetailNoMedia", "作品详情中没有可下载的视频或图片：{0}", resolvedWork.WorkId));
                            PublishProgress();
                            continue;
                        }

                        work = resolvedWork;
                        _currentWork = FormatCurrentWork(work);
                        _currentAuthorName = work.AuthorName;
                        _currentAuthorAvatarUrl = work.AuthorAvatarUrl;
                        _currentCoverUrl = work.Assets
                            .FirstOrDefault(x => x.Type == MediaAssetType.Cover)?
                            .CandidateUrls.FirstOrDefault();
                        _currentSourceUrl = work.SourceUrl;
                        PublishProgress();
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _consecutiveCompletedDuplicates = 0;
                        Interlocked.Increment(ref _failedCount);
                        RaiseLog(RuntimeLocalization.Format("Log.Crawl.DetailReadFailed", "读取作品详情失败 {0}：{1}", work.WorkId, ex.Message));
                        PublishProgress();
                        continue;
                    }

                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        try
                        {
                            await RegisterTouchedAuthorAsync(work, authorFolder);
                            var downloadResult = await _downloader.DownloadWorkAsync(
                                work,
                                authorFolder,
                                _downloadOptions,
                                _personDetectionSessionId,
                                cancellationToken);
                            if (downloadResult.CreatedOutputCount == 0
                                && downloadResult.ExistingOutputCount == 0)
                            {
                                // 例如只选图片而当前作品只有视频：没有执行下载，不能落完成索引。
                                // 否则以后启用对应类型时，该作品也会被当成历史作品跳过。
                                _consecutiveCompletedDuplicates = 0;
                                Interlocked.Increment(ref _skippedCount);
                                RaiseLog(RuntimeLocalization.Format(
                                    "Log.Crawl.NoSelectedOutputs",
                                    "当前下载选项未产生文件，未标记完成：{0}（媒体类型：{1}）。",
                                    work.WorkId,
                                    string.Join(", ", work.Assets.Select(asset => asset.Type).Distinct())));
                                break;
                            }
                            await _index.MarkCompletedAsync(authorFolder, completionKey, cancellationToken);
                            if (downloadResult.AllSelectedOutputsAlreadyExisted)
                            {
                                RegisterCompletedDuplicate(work.WorkId);
                            }
                            else
                            {
                                _consecutiveCompletedDuplicates = 0;
                                Interlocked.Increment(ref _downloadedCount);
                            }

                            break;
                        }
                        catch (Exception ex) when (DiskSpaceFailure.IsDiskFull(ex))
                        {
                            ResetDownloadProgress();
                            PublishProgress();
                            RaiseLog(RuntimeLocalization.Format(
                                "Log.Crawl.DiskSpacePaused",
                                "磁盘空间不足，已暂停作品 {0} 的下载，等待用户选择。",
                                work.WorkId));
                            var retry = DiskSpaceRetryRequested is { } prompt
                                && await prompt(cancellationToken);
                            if (retry)
                            {
                                RaiseLog(RuntimeLocalization.Get(
                                    "Log.Crawl.DiskSpaceRetry",
                                    "用户选择继续重试当前作品。"));
                                continue;
                            }

                            Stop();
                            cancellationToken.ThrowIfCancellationRequested();
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            _consecutiveCompletedDuplicates = 0;
                            Interlocked.Increment(ref _failedCount);
                            RaiseLog(RuntimeLocalization.Format("Log.Crawl.WorkDownloadFailed", "作品下载失败 {0}：{1}", work.WorkId, ex.Message));
                            break;
                        }
                        finally
                        {
                            ResetDownloadProgress();
                            PublishProgress();
                        }
                    }

                    if (_duplicateStopRequested)
                        break;
                }

                if (batch.Works.Count > 0 && !_duplicateStopRequested && _hasMore != false)
                {
                    const int minimumSeconds = 2;
                    var maximumSeconds = Math.Max(minimumSeconds, _downloadOptions.PageDelaySeconds);
                    var pageDelaySeconds = maximumSeconds == minimumSeconds
                        ? minimumSeconds
                        : Random.Shared.NextInt64(minimumSeconds, (long)maximumSeconds + 1);
                    RaiseLog(RuntimeLocalization.Format("Log.Crawl.PageDoneDelay", "本页 {0} 个作品处理完成，随机等待 {1} 秒后加载下一页。", batch.Works.Count, pageDelaySeconds));
                    await DelaySecondsAsync(pageDelaySeconds, cancellationToken);
                }
            }
            finally
            {
                _currentWork = null;
                Interlocked.Decrement(ref _processingCount);
                PublishProgress();
            }
        }
    }

    private async Task<string> RunScrollLoopAsync(ISiteAdapter adapter, CancellationToken cancellationToken)
    {
        const int regularStagnantLimit = 10;
        const int bottomStagnantLimit = 2;
        var stagnantRounds = 0;
        var bottomStagnantRounds = 0;
        var lastHeight = 0d;
        var firstResponseDeadline = DateTimeOffset.Now.AddSeconds(25);
        var directPaginationDisabled = false;
        var directPaginationAnnounced = false;

        while (!cancellationToken.IsCancellationRequested)
        {
            await WaitUntilPipelineIdleAsync(cancellationToken);

            if (await HandleVerificationChallengeIfNeededAsync(cancellationToken))
            {
                stagnantRounds = 0;
                bottomStagnantRounds = 0;
                firstResponseDeadline = DateTimeOffset.Now.AddSeconds(25);
                continue;
            }

            if (_duplicateStopRequested)
                return RuntimeLocalization.Format("Completion.DuplicateThreshold", "已连续发现 {0} 个历史作品，达到设置阈值，采集完成。", _consecutiveCompletedDuplicates);

            if (_responseCount == 0 && DateTimeOffset.Now > firstResponseDeadline)
                return RuntimeLocalization.Get("Completion.NoResponse", "未捕获到作品接口。请确认已登录、当前是作者作品主页，并检查网页是否能正常加载。");

            if (_hasMore == false && DateTimeOffset.Now - _lastResponseAt > TimeSpan.FromSeconds(3))
                return RuntimeLocalization.Get("Completion.NoMore", "接口已返回无更多作品，采集完成。");

            if (!directPaginationDisabled)
            {
                var directOutcome = await TryFetchCursorPageAsync(adapter, cancellationToken);
                if (directOutcome == CursorFetchOutcome.Success)
                {
                    if (!directPaginationAnnounced)
                    {
                        directPaginationAnnounced = true;
                        RaiseLog(RuntimeLocalization.Get(
                            "Log.Crawl.CursorFetchEnabled",
                            "游标直连分页已启用：后续页将跳过页面渲染，直接复用当前登录态请求作品接口。"));
                    }

                    stagnantRounds = 0;
                    bottomStagnantRounds = 0;
                    continue;
                }

                if (directOutcome == CursorFetchOutcome.Failed)
                {
                    directPaginationDisabled = true;
                    RaiseLog(RuntimeLocalization.Get(
                        "Log.Crawl.CursorFetchFallback",
                        "游标直连请求未通过接口校验，可能需要动态签名；本次采集已自动回退页面滚动。"));
                }
            }

            var beforeVersion = Interlocked.Read(ref _responseVersion);
            var beforeDiscovered = _discoveredCount;
            var before = await adapter.GetScrollStateAsync(_browser, cancellationToken);
            await adapter.ScrollNextAsync(_browser, cancellationToken);

            // 页面只要确实向下移动，就不应该在每个滚动步长后空等 18 秒。
            // 已到底部或滚动位置已经前进时使用短观察窗口；只有页面完全没动且尚未到底时
            // 才保留原来的 18 秒等待，用来兼容真正缓慢的懒加载。
            var afterScroll = await adapter.GetScrollStateAsync(_browser, cancellationToken);
            var fastBottomCheck = afterScroll.IsNearBottom();
            var scrollMovedImmediately = afterScroll.ScrollY > before.ScrollY + 5;
            var fastProgressCheck = fastBottomCheck || scrollMovedImmediately;
            var receivedSomething = await WaitForResponseOrNewWorkAsync(
                beforeVersion,
                beforeDiscovered,
                fastProgressCheck ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(18),
                cancellationToken);

            var after = await adapter.GetScrollStateAsync(_browser, cancellationToken);
            var heightGrew = after.DocumentHeight > Math.Max(lastHeight, before.DocumentHeight) + 20;
            var positionMoved = after.ScrollY > before.ScrollY + 5;
            var domWorksGrew = after.WorkItemCount > before.WorkItemCount;
            lastHeight = Math.Max(lastHeight, after.DocumentHeight);

            if (receivedSomething || heightGrew || domWorksGrew)
            {
                stagnantRounds = 0;
                bottomStagnantRounds = 0;
                continue;
            }

            if (positionMoved && !after.IsNearBottom())
            {
                stagnantRounds = 0;
                bottomStagnantRounds = 0;
                RaiseLog(RuntimeLocalization.Format("Log.Crawl.Scrolled", "页面已向下滚动：{0}，{1}->{2}/{3}，继续寻找下一页触发点。", after.ContainerName, $"{before.ScrollY:0}", $"{after.ScrollY:0}", $"{after.MaxScrollTop:0}"));
                await Task.Delay(350, cancellationToken);
                continue;
            }

            var atBottom = after.IsNearBottom();
            if (atBottom)
            {
                bottomStagnantRounds++;
                stagnantRounds = 0;
            }
            else
            {
                stagnantRounds++;
                bottomStagnantRounds = 0;
            }

            var currentRounds = atBottom ? bottomStagnantRounds : stagnantRounds;
            var currentLimit = atBottom ? bottomStagnantLimit : regularStagnantLimit;
            var noNewContentLog = RuntimeLocalization.Format(
                "Log.Crawl.NoNewContent",
                "本轮滚动没有新增内容（{0}/10）：容器={1}，位置={2}->{3}/{4}，页面作品节点={5}->{6}，是否到底={7}",
                currentRounds, after.ContainerName, $"{before.ScrollY:0}", $"{after.ScrollY:0}",
                $"{after.MaxScrollTop:0}", before.WorkItemCount, after.WorkItemCount, atBottom);
            if (currentLimit != regularStagnantLimit)
            {
                noNewContentLog = noNewContentLog.Replace(
                    $"/{regularStagnantLimit}",
                    $"/{currentLimit}",
                    StringComparison.Ordinal);
            }
            RaiseLog(noNewContentLog);

            var bottomQuietLongEnough = DateTimeOffset.Now - _lastResponseAt >= TimeSpan.FromSeconds(4)
                                        && DateTimeOffset.Now - _lastNewWorkAt >= TimeSpan.FromSeconds(4);
            if (atBottom
                && bottomStagnantRounds >= bottomStagnantLimit
                && bottomQuietLongEnough)
            {
                return RuntimeLocalization.Get("Completion.PageBottom", "页面已到底部并连续多轮无新增作品，已自动判断采集结束。");
            }

            await Task.Delay(atBottom ? 250 : 1_500, cancellationToken);
        }

        return RuntimeLocalization.Get("Status.CaptureStopped", "采集已停止");
    }

    private async Task<bool> WaitForParsedResponseAsync(
        int beforeParsedCount,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.Now + timeout;
        while (DateTimeOffset.Now < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Volatile.Read(ref _parsedResponseCount) > beforeParsedCount)
                return true;
            await Task.Delay(50, cancellationToken);
        }

        return Volatile.Read(ref _parsedResponseCount) > beforeParsedCount;
    }

    private static async Task DelaySecondsAsync(long seconds, CancellationToken cancellationToken)
    {
        while (seconds > 0)
        {
            var chunkSeconds = Math.Min(seconds, 86_400);
            await Task.Delay(TimeSpan.FromSeconds(chunkSeconds), cancellationToken);
            seconds -= chunkSeconds;
        }
    }

    private async Task<CursorFetchOutcome> TryFetchCursorPageAsync(
        ISiteAdapter adapter,
        CancellationToken cancellationToken)
    {
        var previousRequest = _lastPaginationRequest;
        var previousCursor = _nextCursor;
        if (previousRequest is null
            || string.IsNullOrWhiteSpace(previousCursor)
            || _hasMore == false
            || !adapter.TryCreateCursorRequest(previousRequest, previousCursor, out var nextRequest))
        {
            return CursorFetchOutcome.NotAvailable;
        }

        var beforeParsedCount = Volatile.Read(ref _parsedResponseCount);
        var beforeDiscovered = _discoveredCount;
        var previousHasMore = _hasMore;
        Volatile.Write(ref _directFetchResponseUrl, nextRequest.Url);

        try
        {
            RaiseLog(
                RuntimeLocalization.Format(
                    "Log.Crawl.CursorFetchPage",
                    "正在使用游标直接请求下一页：预计第 {0} 页",
                    _responseCount + 1)
                + Environment.NewLine
                + $"URL: {nextRequest.Url}");

            if (adapter.Id.Equals("weibo", StringComparison.OrdinalIgnoreCase))
            {
                string? Header(string name)
                    => nextRequest.Headers.FirstOrDefault(pair =>
                        pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

                static string DisplayHeader(string? value)
                {
                    if (string.IsNullOrWhiteSpace(value))
                        return "(none)";
                    var compact = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
                    return compact.Length <= 160 ? compact : compact[..160] + "…";
                }

                var headerNames = nextRequest.Headers.Count == 0
                    ? "(empty)"
                    : string.Join(", ", nextRequest.Headers.Keys
                        .OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
                var secFetchHeaders = nextRequest.Headers.Keys
                    .Where(name => name.StartsWith("sec-fetch-", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var accept = Header("accept");
                var requestedWith = Header("x-requested-with");
                var referer = Header("referer");
                var origin = Header("origin");
                var cookie = Header("cookie");
                var userAgent = Header("user-agent");

                RaiseLog(
                    $"微博游标请求模板诊断：method={nextRequest.Method}，bodyLength={nextRequest.Body?.Length ?? 0}，Header数量={nextRequest.Headers.Count}，" +
                    $"Cookie={cookie is not null}，Referer={referer is not null}，Origin={origin is not null}，User-Agent={userAgent is not null}，" +
                    $"Accept={accept is not null}，X-Requested-With={requestedWith is not null}，Sec-Fetch-*={secFetchHeaders.Length > 0}。" +
                    Environment.NewLine + $"原始请求模板Header名称: {headerNames}" +
                    Environment.NewLine + $"Sec-Fetch Header名称: {(secFetchHeaders.Length == 0 ? "(none)" : string.Join(", ", secFetchHeaders))}" +
                    Environment.NewLine + $"安全Header值: Accept={DisplayHeader(accept)}；X-Requested-With={DisplayHeader(requestedWith)}；Referer={DisplayHeader(referer)}；Origin={DisplayHeader(origin)}");
            }

            var result = await _browser.EvaluatePageAsync(
                CursorFetchScript,
                nextRequest,
                cancellationToken);

            var ok = result.ValueKind == JsonValueKind.Object
                     && result.TryGetProperty("ok", out var okElement)
                     && okElement.ValueKind == JsonValueKind.True;
            var statusCode = result.ValueKind == JsonValueKind.Object
                             && result.TryGetProperty("status", out var statusElement)
                             && statusElement.TryGetInt32(out var parsedStatusCode)
                ? parsedStatusCode
                : 0;
            var statusText = ReadStringProperty(result, "statusText");
            var responseUrl = ReadStringProperty(result, "url");
            if (string.IsNullOrWhiteSpace(responseUrl))
                responseUrl = nextRequest.Url;
            var redirected = result.ValueKind == JsonValueKind.Object
                             && result.TryGetProperty("redirected", out var redirectedElement)
                             && redirectedElement.ValueKind == JsonValueKind.True;
            var responseType = ReadStringProperty(result, "responseType") ?? "(unknown)";
            var contentType = ReadStringProperty(result, "contentType") ?? "(empty)";
            var bodyKind = ReadStringProperty(result, "bodyKind") ?? "(unknown)";
            var pageUrl = ReadStringProperty(result, "pageUrl") ?? "(unknown)";
            var documentReferrer = ReadStringProperty(result, "documentReferrer") ?? "(empty)";
            var preview = ReadStringProperty(result, "preview") ?? "(empty)";
            var bodyLength = result.ValueKind == JsonValueKind.Object
                             && result.TryGetProperty("bodyLength", out var bodyLengthElement)
                             && bodyLengthElement.TryGetInt32(out var parsedBodyLength)
                ? parsedBodyLength
                : -1;
            var sentHeaderNames = result.ValueKind == JsonValueKind.Object
                                  && result.TryGetProperty("sentHeaderNames", out var sentHeadersElement)
                                  && sentHeadersElement.ValueKind == JsonValueKind.Array
                ? string.Join(", ", sentHeadersElement.EnumerateArray()
                    .Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString())
                    .Where(x => !string.IsNullOrWhiteSpace(x)))
                : "(unknown)";

            var recognized = adapter.IsTargetResponse(
                responseUrl,
                "fetch",
                statusCode > 0 ? statusCode : 200,
                nextRequest.Body);
            var urlChanged = !string.Equals(nextRequest.Url, responseUrl, StringComparison.Ordinal);
            var diagnostic =
                $"游标直连响应诊断：HTTP {(statusCode > 0 ? statusCode.ToString() : "unknown")}" +
                (string.IsNullOrWhiteSpace(statusText) ? string.Empty : $" {statusText}") +
                $"，接口识别={(recognized ? "通过" : "失败")}，redirected={redirected}，URL变化={urlChanged}，" +
                $"response.type={responseType}，Content-Type={contentType}，正文类型={bodyKind}，响应长度={bodyLength}。" +
                Environment.NewLine + $"请求URL: {nextRequest.Url}" +
                Environment.NewLine + $"最终URL: {responseUrl}" +
                Environment.NewLine + $"执行页面: {pageUrl}" +
                Environment.NewLine + $"document.referrer: {documentReferrer}" +
                Environment.NewLine + $"实际设置的请求头名称: {sentHeaderNames}";
            if (!ok || !recognized || redirected || urlChanged || !bodyKind.Equals("json", StringComparison.OrdinalIgnoreCase))
                diagnostic += Environment.NewLine + $"内容前180字符: {preview}";
            RaiseLog(diagnostic);

            if (!ok)
            {
                RaiseLog(RuntimeLocalization.Format(
                    "Log.Crawl.CursorFetchHttpFailed",
                    "游标直连接口返回 HTTP {0}。",
                    statusCode > 0 ? statusCode : "unknown"));
                return CursorFetchOutcome.Failed;
            }

            var responseBody = result.TryGetProperty("body", out var bodyElement)
                               && bodyElement.ValueKind == JsonValueKind.String
                ? bodyElement.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                RaiseLog(RuntimeLocalization.Get(
                    "Log.Crawl.CursorFetchEmptyBody",
                    "游标直连接口已返回成功状态，但响应正文为空，已回退页面滚动。"));
                return CursorFetchOutcome.Failed;
            }

            // 直连 fetch 已经拿到了完整响应正文，直接交给现有解析/下载流水线。
            // 不再依赖 Playwright 的 ResponseReceived 事件来确认成功，否则某些站点
            // 会出现 HTTP 200 已返回、却因为事件未转发而空等 30 秒后误判失败。
            if (!recognized)
            {
                RaiseLog(RuntimeLocalization.Get(
                    "Log.Crawl.CursorFetchUnexpectedResponse",
                    "游标直连接口已返回，但响应未通过站点接口识别，已回退页面滚动。"));
                return CursorFetchOutcome.Failed;
            }

            var channel = _channel;
            if (channel is null)
                return CursorFetchOutcome.Failed;

            var totalWorkCount = adapter.TryReadTotalWorkCount(
                responseUrl,
                responseBody,
                _capturePageUrl,
                nextRequest.Body);
            if (totalWorkCount.HasValue)
                SetTotalWorkCount(totalWorkCount.Value);

            Interlocked.Increment(ref _responseCount);
            Interlocked.Increment(ref _responseVersion);
            _lastResponseAt = DateTimeOffset.Now;
            await channel.Writer.WriteAsync(
                new CapturedResponse(
                    responseUrl,
                    responseBody,
                    _capturePageUrl,
                    nextRequest.Body,
                    new BrowserRequestSnapshot(
                        responseUrl,
                        nextRequest.Method,
                        nextRequest.Body,
                        nextRequest.Headers)),
                cancellationToken);
            RaiseLog(
                RuntimeLocalization.Format(
                    "Log.Crawl.ResponseCaptured",
                    "捕获作品响应：第 {0} 页",
                    _responseCount)
                + Environment.NewLine
                + $"URL: {responseUrl}");
            PublishProgress();

            var responseParsed = await WaitForParsedResponseAsync(
                beforeParsedCount,
                TimeSpan.FromSeconds(30),
                cancellationToken);
            if (responseParsed)
                await WaitUntilPipelineIdleAsync(cancellationToken);

            var cursorAdvanced = !string.IsNullOrWhiteSpace(_nextCursor)
                                 && !string.Equals(
                                     _nextCursor,
                                     previousCursor,
                                     StringComparison.Ordinal);
            var reachedEnd = _hasMore == false;
            var discoveredNewWork = _discoveredCount > beforeDiscovered;
            if (responseParsed && (cursorAdvanced || reachedEnd || discoveredNewWork))
                return CursorFetchOutcome.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            RaiseLog(RuntimeLocalization.Format(
                "Log.Crawl.CursorFetchError",
                "游标直连请求失败：{0}",
                ex.Message));
        }
        finally
        {
            Volatile.Write(ref _directFetchResponseUrl, null);
        }

        _nextCursor = previousCursor;
        _hasMore = previousHasMore;
        _lastPaginationRequest = previousRequest;
        return CursorFetchOutcome.Failed;
    }

    private static string? ReadStringProperty(JsonElement element, string propertyName)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(propertyName, out var property)
           && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

    private async Task WaitUntilPipelineIdleAsync(CancellationToken cancellationToken)
    {
        while (Volatile.Read(ref _processingCount) > 0)
            await Task.Delay(250, cancellationToken);
    }

    private async Task<bool> WaitForResponseOrNewWorkAsync(
        long beforeVersion,
        int beforeDiscovered,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.Now + timeout;
        var nextVerificationCheck = DateTimeOffset.MinValue;

        while (DateTimeOffset.Now < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Interlocked.Read(ref _responseVersion) > beforeVersion || _discoveredCount > beforeDiscovered)
                return true;

            if (DateTimeOffset.Now >= nextVerificationCheck)
            {
                if (await HandleVerificationChallengeIfNeededAsync(cancellationToken))
                {
                    // 人工验证耗时不计入原页面响应超时。
                    deadline = DateTimeOffset.Now + timeout;
                }

                nextVerificationCheck = DateTimeOffset.Now.AddSeconds(1);
            }

            await Task.Delay(250, cancellationToken);
        }

        return false;
    }

    private async Task<bool> HandleVerificationChallengeIfNeededAsync(
        CancellationToken cancellationToken)
    {
        if (!await _browser.HandleVerificationChallengeAsync(cancellationToken))
            return false;

        // 浏览器上下文可能在 headless/visible 之间重建。旧游标模板可能包含已失效的
        // 动态签名，恢复后等待页面重新产生最新作品接口再继续分页。
        _lastPaginationRequest = null;
        _nextCursor = null;
        _directFetchResponseUrl = null;
        _capturePageUrl = _browser.CurrentUrl;
        _lastResponseAt = DateTimeOffset.Now;
        _lastNewWorkAt = DateTimeOffset.Now;

        RaiseLog(RuntimeLocalization.Get(
            "Log.Crawl.VerificationRecovered",
            "安全验证已完成，采集任务已自动恢复。"));

        return true;
    }

    private void ResetState()
    {
        _sessionSeen.Clear();
        _persistedAuthorMetadata.Clear();
        _touchedAuthors.Clear();
        _responseCount = 0;
        _totalWorkCount = null;
        _discoveredCount = 0;
        _downloadedCount = 0;
        _skippedCount = 0;
        _failedCount = 0;
        _processingCount = 0;
        _parsedResponseCount = 0;
        _responseVersion = 0;
        _hasMore = null;
        _nextCursor = null;
        _lastPaginationRequest = null;
        _directFetchResponseUrl = null;
        _douyinProfileResponseUrl = null;
        _currentWork = null;
        _lastResponseAt = DateTimeOffset.Now;
        _lastNewWorkAt = DateTimeOffset.Now;
        _consecutiveCompletedDuplicates = 0;
        _duplicateStopRequested = false;
        _currentAuthorId = null;
        _currentAuthorName = null;
        _currentAuthorAvatarUrl = null;
        _currentAuthorDirectory = null;
        _currentCoverUrl = null;
        _currentSourceUrl = null;
        ResetDownloadProgress();
        _sessionAuthorId = null;
        _sessionAuthorName = null;
        _personDetectionSessionId = null;
        _capturePageUrl = string.Empty;
        _platformDownloadRoot = string.Empty;
    }

    private void CleanupCapture()
    {
        _browser.ResponseReceived -= OnBrowserResponse;
        _activeAdapter = null;
        _sessionAuthorId = null;
        _sessionAuthorName = null;
        _personDetectionSessionId = null;
        _capturePageUrl = string.Empty;
        _downloadOptions = new CrawlerDownloadOptions();
        _directFetchResponseUrl = null;
        _channel = null;
        _captureCts?.Dispose();
        _captureCts = null;
    }

    private void PublishProgress()
    {
        bool isDownloading;
        bool isDownloadIndeterminate;
        double downloadProgressPercent;
        string? downloadProgressText;
        lock (_downloadProgressGate)
        {
            isDownloading = _isDownloading;
            isDownloadIndeterminate = _isDownloadIndeterminate;
            downloadProgressPercent = _downloadProgressPercent;
            downloadProgressText = _downloadProgressText;
        }

        ProgressChanged?.Invoke(this, new CrawlProgressSnapshot(
            _responseCount,
            _totalWorkCount,
            _discoveredCount,
            _downloadedCount,
            _skippedCount,
            _failedCount,
            _currentWork,
            Volatile.Read(ref _processingCount) > 0,
            _currentAuthorId,
            _currentAuthorName,
            _currentAuthorAvatarUrl,
            _currentAuthorDirectory,
            _currentCoverUrl,
            _currentSourceUrl)
        {
            IsDownloading = isDownloading,
            IsDownloadIndeterminate = isDownloadIndeterminate,
            DownloadProgressPercent = downloadProgressPercent,
            DownloadProgressText = downloadProgressText
        });
    }

    private async Task TryRecoverDouyinTotalWorkCountAsync(
        ISiteAdapter adapter,
        CancellationToken cancellationToken)
    {
        if (_totalWorkCount.HasValue
            || !adapter.Id.Equals("douyin", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var pageCountResult = await _browser.EvaluatePageAsync(
                """
                () => {
                    const parseCount = value => {
                        const text = String(value || '').trim().replaceAll(',', '');
                        const match = text.match(/^(\d+(?:\.\d+)?)(万|w)?$/i);
                        if (!match)
                            return null;
                        const number = Number(match[1]);
                        if (!Number.isFinite(number))
                            return null;
                        return Math.round(number * (match[2] ? 10000 : 1));
                    };

                    for (const element of document.querySelectorAll('span, a, div')) {
                        if (element.childElementCount !== 0)
                            continue;
                        const match = (element.textContent || '').trim().match(/^作品\s*([\d,.]+(?:万|w)?)/i);
                        if (!match)
                            continue;
                        const count = parseCount(match[1]);
                        if (count !== null)
                            return count;
                    }

                    const bodyMatch = (document.body?.innerText || '')
                        .match(/(?:^|\n)\s*作品\s*([\d,.]+(?:万|w)?)/i);
                    if (bodyMatch) {
                        const count = parseCount(bodyMatch[1]);
                        if (count !== null)
                            return count;
                    }

                    const pathParts = location.pathname.split('/').filter(Boolean);
                    const secUserId = pathParts[0] === 'user' && pathParts.length > 1
                        ? decodeURIComponent(pathParts[1])
                        : '';
                    if (secUserId) {
                        for (const script of document.scripts) {
                            const text = script.textContent || '';
                            let index = text.indexOf(secUserId);
                            while (index >= 0) {
                                const nearby = text.slice(Math.max(0, index - 4000), index + secUserId.length + 4000);
                                const match = nearby.match(/(?:\\?["'])aweme_count(?:\\?["'])\s*:\s*(\d+)/)
                                    || nearby.match(/(?:\\?["'])awemeCount(?:\\?["'])\s*:\s*(\d+)/);
                                if (match)
                                    return Number(match[1]);
                                index = text.indexOf(secUserId, index + secUserId.length);
                            }
                        }
                    }

                    return null;
                }
                """,
                cancellationToken);
            if (pageCountResult.ValueKind == JsonValueKind.Number
                && pageCountResult.TryGetInt32(out var pageCount)
                && pageCount >= 0)
            {
                SetTotalWorkCount(pageCount);
                PublishProgress();
                return;
            }

            var resourceUrl = _douyinProfileResponseUrl;
            if (string.IsNullOrWhiteSpace(resourceUrl))
            {
                var resourceUrlResult = await _browser.EvaluatePageAsync(
                    """
                    () => {
                        const matches = performance
                            .getEntriesByType('resource')
                            .map(entry => String(entry.name || ''))
                            .filter(url => url.includes('/aweme/v1/web/user/profile/other'));
                        return matches.length === 0 ? '' : matches[matches.length - 1];
                    }
                    """,
                    cancellationToken);
                resourceUrl = resourceUrlResult.ValueKind == JsonValueKind.String
                    ? resourceUrlResult.GetString()
                    : null;
            }

            if (string.IsNullOrWhiteSpace(resourceUrl))
                return;

            var responseJson = await _browser.FetchTextAsync(resourceUrl, cancellationToken);
            var totalWorkCount = adapter.TryReadTotalWorkCount(
                resourceUrl,
                responseJson,
                _capturePageUrl,
                requestBody: null);
            if (totalWorkCount.HasValue)
            {
                SetTotalWorkCount(totalWorkCount.Value);
                PublishProgress();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            RaiseLog(RuntimeLocalization.Format(
                "Log.Crawl.TotalWorkCountRecoveryFailed",
                "补读抖音作者作品数失败，将继续正常采集：{0}",
                ex.Message));
        }
    }

    private void SetTotalWorkCount(int totalWorkCount)
    {
        if (_totalWorkCount == totalWorkCount)
            return;

        _totalWorkCount = totalWorkCount;
        RaiseLog(RuntimeLocalization.Format(
            "Log.Crawl.TotalWorkCountRead",
            "已读取作者作品数：{0}",
            totalWorkCount));
    }

    private void OnDownloadProgressChanged(object? sender, MediaTransferProgress progress)
    {
        lock (_downloadProgressGate)
        {
            if (!progress.IsActive)
            {
                _isDownloading = false;
                _isDownloadIndeterminate = false;
                _downloadProgressPercent = 0;
                _downloadProgressText = null;
            }
            else
            {
                _isDownloading = true;
                _isDownloadIndeterminate = !progress.Percent.HasValue;
                _downloadProgressPercent = Math.Clamp(progress.Percent ?? 0, 0, 100);
                _downloadProgressText = FormatDownloadProgress(progress);
            }
        }

        PublishProgress();
    }

    private void ResetDownloadProgress()
    {
        lock (_downloadProgressGate)
        {
            _isDownloading = false;
            _isDownloadIndeterminate = false;
            _downloadProgressPercent = 0;
            _downloadProgressText = null;
        }
    }

    private static string FormatDownloadProgress(MediaTransferProgress progress)
    {
        var parts = new List<string> { progress.FileName };
        if (!string.IsNullOrWhiteSpace(progress.Stage))
            parts.Add(progress.Stage);

        if (progress.Percent.HasValue)
            parts.Add($"{progress.Percent.Value:0.0}%");

        if (progress.TotalBytes is > 0)
        {
            parts.Add($"{FormatBytes(progress.BytesReceived)} / {FormatBytes(progress.TotalBytes.Value)}");
        }
        else if (progress.BytesReceived > 0)
        {
            parts.Add(FormatBytes(progress.BytesReceived));
        }

        if (progress.BytesPerSecond > 0)
            parts.Add($"{FormatBytes((long)progress.BytesPerSecond)}/s");

        return string.Join(" · ", parts);
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var value = Math.Max(0, bytes);
        var unitIndex = 0;
        var displayValue = (double)value;
        while (displayValue >= 1024 && unitIndex < units.Length - 1)
        {
            displayValue /= 1024;
            unitIndex++;
        }

        return unitIndex == 0
            ? $"{displayValue:0} {units[unitIndex]}"
            : $"{displayValue:0.##} {units[unitIndex]}";
    }

    private async Task RegisterTouchedAuthorAsync(
        WorkItem work,
        string authorFolder)
    {
        var touchedAuthorKey = $"{work.PlatformId}:{work.AuthorId}";
        var firstTouch = _touchedAuthors.TryAdd(
            touchedAuthorKey,
            (work.PlatformId, work.AuthorId, authorFolder));
        var metadataFingerprint = string.Join(
            "\n",
            work.AuthorName,
            work.AuthorAvatarUrl ?? string.Empty,
            work.AuthorPageUrl ?? work.SourceUrl,
            authorFolder);
        var metadataChanged = !_persistedAuthorMetadata.TryGetValue(
                                  touchedAuthorKey,
                                  out var persistedFingerprint)
                              || !persistedFingerprint.Equals(
                                  metadataFingerprint,
                                  StringComparison.Ordinal);

        if (!firstTouch && !metadataChanged)
            return;

        try
        {
            await _history.UpsertAuthorMetadataAsync(
                work,
                authorFolder,
                _downloadOptions.UpdateAuthorNickname
                && Path.GetFileName(authorFolder).Equals(
                    FileNameHelper.BuildAuthorFolderName(work.AuthorName, work.AuthorId),
                    StringComparison.Ordinal),
                CancellationToken.None);
            _persistedAuthorMetadata[touchedAuthorKey] = metadataFingerprint;
        }
        catch (Exception ex)
        {
            RaiseLog(RuntimeLocalization.Format("Log.History.RegisterFailed", "登记作者下载历史失败：{0}", ex.Message));
        }
    }

    private async Task RefreshTouchedAuthorStatsAsync()
    {
        foreach (var author in _touchedAuthors.Values)
        {
            await _history.RefreshAuthorStatsAsync(
                author.PlatformId,
                author.UserId,
                author.Folder,
                CancellationToken.None);
        }
    }

    private static string FormatCurrentWork(WorkItem work)
        => string.IsNullOrWhiteSpace(work.Description)
            ? "-"
            : work.Description;

    private string GetAuthorFolder(string downloadRoot, WorkItem work)
    {
        if (string.Equals(_currentAuthorId, work.AuthorId, StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(_currentAuthorDirectory))
        {
            return _currentAuthorDirectory;
        }

        var preferredFolder = Path.Combine(
            downloadRoot,
            FileNameHelper.BuildAuthorFolderName(work.AuthorName, work.AuthorId));
        var resolution = AuthorFolderResolver.ResolveDetailed(
            downloadRoot,
            work.AuthorName,
            work.AuthorId,
            _downloadOptions.UpdateAuthorNickname);
        if (resolution.Renamed)
        {
            RaiseLog(RuntimeLocalization.Format(
                "Log.Download.AuthorFolderRenamed",
                "检测到作者昵称变化，已将下载目录重命名：{0} → {1}",
                resolution.PreviousFolderPath ?? string.Empty,
                resolution.FolderPath));
        }
        else if (!string.IsNullOrWhiteSpace(resolution.RenameError))
        {
            RaiseLog(RuntimeLocalization.Format(
                "Log.Download.AuthorFolderRenameFailed",
                "更新作者目录名称失败，将继续使用旧目录并保留历史昵称：{0}",
                resolution.RenameError));
        }
        else if (!resolution.FolderPath.Equals(preferredFolder, StringComparison.Ordinal))
        {
            RaiseLog(RuntimeLocalization.Format(
                "Log.Download.ExistingAuthorFolderReused",
                "已按作者 ID 找到原下载目录，将继续使用：{0}",
                resolution.FolderPath));
        }

        return resolution.FolderPath;
    }

    private bool RegisterCompletedDuplicate(string workId)
    {
        Interlocked.Increment(ref _skippedCount);
        _consecutiveCompletedDuplicates++;
        RaiseLog(RuntimeLocalization.Format(
            "Log.Download.DuplicateSkipped",
            "已下载过，跳过：{0}（连续重复 {1}）",
            workId,
            _consecutiveCompletedDuplicates));
        PublishProgress();

        if (!_downloadOptions.StopOnDuplicateThreshold
            || _consecutiveCompletedDuplicates < Math.Max(1, _downloadOptions.DuplicateStopThreshold))
        {
            return false;
        }

        _duplicateStopRequested = true;
        RaiseLog(RuntimeLocalization.Format(
            "Log.Crawl.DuplicateThresholdReached",
            "已连续发现 {0} 个历史作品，达到停止阈值。",
            _consecutiveCompletedDuplicates));
        return true;
    }

    private void RaiseLog(string message)
        => Log?.Invoke(this, $"[{DateTime.Now:HH:mm:ss}] {message}");

    public async ValueTask DisposeAsync()
    {
        Stop();
        CleanupCapture();
        _downloader.ProgressChanged -= OnDownloadProgressChanged;
        await _downloader.DisposeAsync();
    }

    private sealed record CapturedResponse(
        string ResponseUrl,
        string Json,
        string PageUrl,
        string? RequestBody,
        BrowserRequestSnapshot Request);

    private enum CursorFetchOutcome
    {
        NotAvailable,
        Success,
        Failed
    }
}
