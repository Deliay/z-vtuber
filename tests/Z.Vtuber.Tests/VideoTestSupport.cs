using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Mikibot.Crawler.Http.Bilibili.Model;
using Z.Vtuber.Crawler.Configuration;
using Z.Vtuber.Crawler.Crawlers;
using Z.Vtuber.Crawler.Services;
using Z.Vtuber.Crawler.Video;

namespace Z.Vtuber.Tests;

/// <summary>视频下载测试共用桩：B 站取流客户端、Cookie 客户端、HttpClient 工厂与消息处理器。</summary>
internal static class VideoTestSupport
{
    internal sealed class StubBiliApi : IBiliApiClient
    {
        public Func<string, string, string, int, CancellationToken, Task<VideoPlayInfo>>? OnGetVideoPlayInfo { get; set; }

        public string? LastBvid { get; private set; }
        public int LastPage { get; private set; }

        public Task<VideoPlayInfo> GetVideoPlayInfoAsync(string cookieId, string cookie, string bvid, int page, CancellationToken ct = default)
        {
            LastBvid = bvid;
            LastPage = page;
            if (OnGetVideoPlayInfo is null)
            {
                throw new NotSupportedException();
            }

            return OnGetVideoPlayInfo(cookieId, cookie, bvid, page, ct);
        }

        public Task<AccountBasicInfo> GetAccountBasicInfoAsync(string cookieId, string cookie, long mid, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<LiveRoomInfo> GetLiveRoomInfoAsync(string cookieId, string cookie, long roomId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<NavInfo> GetNavInfoV2Async(string cookieId, string cookie, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SpaceDynamicsPage> GetSpaceDynamicsAsync(string cookieId, string cookie, long mid, string offset, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GuardInfo> GetRoomGuardListAsync(string cookieId, string cookie, long roomId, long bId, int page = 1, CancellationToken ct = default) => throw new NotSupportedException();
    }

    internal sealed class StubCookieClient : ICookieServiceClient
    {
        public Func<CookieCheckoutResult> OnCheckout { get; set; } = () => new CookieCheckoutResult { CookieId = "cid", Cookie = "cookie" };

        public Task<CookieCheckoutResult> CheckoutAsync(CancellationToken ct = default) => Task.FromResult(OnCheckout());

        public Task<ReportInvalidResult> ReportInvalidAsync(string cookieId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CooldownAsync(string cookieId, TimeSpan duration, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WeiboCookieCheckoutResult> CheckoutWeiboAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<ReportInvalidResult> ReportWeiboInvalidAsync(string cookieId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CooldownWeiboAsync(string cookieId, TimeSpan duration, CancellationToken ct = default) => throw new NotSupportedException();
    }

    internal sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    /// <summary>可控视频缓存桩：记录读/写调用，读命中/未命中与上传行为可注入。</summary>
    internal sealed class FakeVideoObjectCache : IVideoObjectCache
    {
        public bool Enabled { get; set; } = true;
        public Func<VideoCacheKey, string?, string?, VideoCacheRead?>? OnRead { get; set; }
        public Func<VideoCacheKey, VideoCacheObjectMetadata, IVideoCacheUpload>? OnBeginUpload { get; set; }

        public List<(VideoCacheKey Key, string? Range, string? IfRange)> Reads { get; } = [];
        public List<(VideoCacheKey Key, VideoCacheObjectMetadata Metadata)> Uploads { get; } = [];

        public Task<VideoCacheRead?> TryReadAsync(VideoCacheKey key, string? range, string? ifRange, CancellationToken ct)
        {
            Reads.Add((key, range, ifRange));
            return Task.FromResult(OnRead?.Invoke(key, range, ifRange));
        }

        public Task<IVideoCacheUpload> BeginUploadAsync(VideoCacheKey key, VideoCacheObjectMetadata metadata, CancellationToken ct)
        {
            Uploads.Add((key, metadata));
            if (OnBeginUpload is null)
            {
                throw new NotSupportedException();
            }

            return Task.FromResult(OnBeginUpload(key, metadata));
        }
    }

    /// <summary>内存视频缓存上传桩：记录写入字节与完成/中止状态。</summary>
    internal sealed class FakeVideoCacheUpload : IVideoCacheUpload
    {
        private readonly MemoryStream _buffer = new();

        public bool FailWrites { get; set; }
        public bool Completed { get; private set; }
        public bool Aborted { get; private set; }
        public byte[] Bytes => _buffer.ToArray();

        public ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct)
        {
            if (FailWrites)
            {
                throw new IOException("s3 write failed");
            }

            _buffer.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public Task CompleteAsync(CancellationToken ct)
        {
            Completed = true;
            return Task.CompletedTask;
        }

        public Task AbortAsync(CancellationToken ct)
        {
            Aborted = true;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _buffer.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class StubHttpHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Handler { get; set; }
        public List<string> Requests { get; } = [];
        public List<string?> RangeHeaders { get; } = [];
        public List<string?> IfRangeHeaders { get; } = [];
        public List<string?> Referers { get; } = [];
        public List<string?> UserAgents { get; } = [];
        public List<CancellationToken> CancellationTokens { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.PathAndQuery);
            RangeHeaders.Add(GetHeader(request, "Range"));
            IfRangeHeaders.Add(GetHeader(request, "If-Range"));
            Referers.Add(request.Headers.Referrer?.ToString());
            UserAgents.Add(GetHeader(request, "User-Agent"));
            CancellationTokens.Add(cancellationToken);

            // 模拟真实 HttpClient：调用方在发送阶段取消时抛 OperationCanceledException
            cancellationToken.ThrowIfCancellationRequested();

            return Task.FromResult(Handler?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK));
        }

        private static string? GetHeader(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
    }

    internal static VideoStreamService CreateService(
        IBiliApiClient bili,
        ICookieServiceClient cookieClient,
        HttpClient streamClient,
        IVideoObjectCache? cache = null) =>
        new(
            bili,
            cookieClient,
            new StubHttpClientFactory(streamClient),
            new BilibiliCrawlerOptions(),
            cache ?? new NoOpVideoObjectCache(),
            NullLogger<VideoStreamService>.Instance);

    internal static VideoPlayInfo DashInfo(
        string title = "标题",
        string videoUrl = "https://cdn.example/video.m4v",
        string audioUrl = "https://cdn.example/audio.m4a",
        int pageCount = 1)
        => new()
        {
            Title = title,
            Cid = 111,
            PageCount = pageCount,
            VideoStreams = [new VideoStreamCandidate { Url = videoUrl, QualityId = 80, Bandwidth = 1000 }],
            AudioStreams = [new VideoStreamCandidate { Url = audioUrl, QualityId = 30280, Bandwidth = 200 }],
            IsFlvFallback = false,
        };

    internal static VideoPlayInfo FlvInfo(string title = "标题", string url = "https://cdn.example/video.flv")
        => new()
        {
            Title = title,
            Cid = 222,
            PageCount = 1,
            VideoStreams = [new VideoStreamCandidate { Url = url }],
            AudioStreams = [],
            IsFlvFallback = true,
        };

    internal static HttpResponseMessage BinaryResponse(byte[] payload, string contentType = "video/mp4")
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        response.Headers.AcceptRanges.Add("bytes");
        return response;
    }

    /// <summary>可控慢速流：首读返回少量字节后阻塞直至取消；<see cref="Disposed"/> 记录释放。</summary>
    internal sealed class ControlledStream : Stream
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public Task Started => _started.Task;
        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _reads) == 1)
            {
                _started.TrySetResult();
                var count = Math.Min(buffer.Length, 4);
                for (var i = 0; i < count; i++)
                {
                    buffer.Span[i] = 1;
                }

                return count;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count)
            => ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>返回 <see cref="ControlledStream"/> 且不缓冲的自定义 HttpContent；<see cref="Disposed"/> 记录释放。</summary>
    internal sealed class ControlledContent(ControlledStream stream) : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(stream);

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
