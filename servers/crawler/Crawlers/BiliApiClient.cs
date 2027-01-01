using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Mikibot.Crawler.Http.Bilibili;
using Mikibot.Crawler.Http.Bilibili.Model;

namespace Z.Vtuber.Crawler.Crawlers;

public sealed class SpaceDynamicItem
{
    public string DynamicId { get; set; } = string.Empty;
    public JsonElement Data { get; set; }
}

public sealed class SpaceDynamicsPage
{
    public bool HasMore { get; set; }
    public string Offset { get; set; } = string.Empty;
    public IReadOnlyList<SpaceDynamicItem> Items { get; set; } = [];
}

public sealed record AccountBasicInfo(long Mid, long RoomId, string Uname);

internal static class AccountBasicInfoParser
{
    public static AccountBasicInfo Parse(JsonElement data, long requestedMid)
    {
        var mid = data.TryGetProperty("mid", out var midElement) && midElement.ValueKind == JsonValueKind.Number && midElement.TryGetInt64(out var parsedMid)
            ? parsedMid
            : requestedMid;
        var uname = data.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? nameElement.GetString() ?? string.Empty
            : string.Empty;

        var roomId = 0L;
        if (data.TryGetProperty("live_room", out var liveRoom) && liveRoom.ValueKind == JsonValueKind.Object
            && liveRoom.TryGetProperty("roomid", out var roomElement) && roomElement.ValueKind == JsonValueKind.Number
            && roomElement.TryGetInt64(out var parsedRoomId))
        {
            roomId = parsedRoomId;
        }

        return new AccountBasicInfo(mid, roomId, uname);
    }
}

public interface IBiliApiClient
{
    Task<AccountBasicInfo> GetAccountBasicInfoAsync(string cookieId, string cookie, long mid, CancellationToken ct = default);
    Task<LiveRoomInfo> GetLiveRoomInfoAsync(string cookieId, string cookie, long roomId, CancellationToken ct = default);
    Task<NavInfo> GetNavInfoV2Async(string cookieId, string cookie, CancellationToken ct = default);
    Task<SpaceDynamicsPage> GetSpaceDynamicsAsync(string cookieId, string cookie, long mid, string offset, CancellationToken ct = default);
    Task<GuardInfo> GetRoomGuardListAsync(string cookieId, string cookie, long roomId, long bId, int page = 1, CancellationToken ct = default);

    /// <summary>
    /// 解析视频取流信息：x/web-interface/view 取标题与目标分 P 的 cid，x/player/wbi/playurl 取流地址（DASH 优先、flv 回退）。
    /// 不在此处做下载模式过滤；输入合法但视频不可访问/分 P 越界/取流受限分别抛领域异常。
    /// </summary>
    Task<VideoPlayInfo> GetVideoPlayInfoAsync(string cookieId, string cookie, string bvid, int page, CancellationToken ct = default);
}

public sealed class BiliApiClient(IBilibiliAccountProvider accountProvider) : IBiliApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public async Task<AccountBasicInfo> GetAccountBasicInfoAsync(string cookieId, string cookie, long mid, CancellationToken ct = default)
    {
        var provider = await accountProvider.GetProviderAsync(cookieId, cookie, ct);
        var crawler = provider.GetRequiredService<BiliUserCrawler>();
        var data = await crawler.GetRawPersonalInfo(mid, ct);
        return AccountBasicInfoParser.Parse(data, mid);
    }

    public async Task<LiveRoomInfo> GetLiveRoomInfoAsync(string cookieId, string cookie, long roomId, CancellationToken ct = default)
    {
        var provider = await accountProvider.GetProviderAsync(cookieId, cookie, ct);
        var crawler = provider.GetRequiredService<BiliLiveCrawler>();
        return await crawler.GetLiveRoomInfo(roomId, ct);
    }

    public async Task<NavInfo> GetNavInfoV2Async(string cookieId, string cookie, CancellationToken ct = default)
    {
        var provider = await accountProvider.GetProviderAsync(cookieId, cookie, ct);
        var basic = provider.GetRequiredService<BiliBasicInfoCrawler>();
        return await basic.GetNavInfoV2(ct);
    }

    public async Task<SpaceDynamicsPage> GetSpaceDynamicsAsync(string cookieId, string cookie, long mid, string offset, CancellationToken ct = default)
    {
        var provider = await accountProvider.GetProviderAsync(cookieId, cookie, ct);
        var account = provider.GetRequiredService<BilibiliAccount>();

        var parameters = new List<KeyValuePair<string, string>>
        {
            new("host_mid", $"{mid}"),
            new("platform", "web"),
            new("features", "itemOpusStyle,listOnlyfans,opusBigCover,onlyfansVote,forwardListHidden,decorationCard,commentsNewVersion,onlyfansAssetsV2,ugcDelete,onlyfansQaCard,avatarAutoTheme,sunflowerStyle,cardsEnhance,eva3CardOpus,eva3CardVideo,eva3CardComment,eva3CardUser"),
            new("web_location", "0.0"),
        };
        if (!string.IsNullOrEmpty(offset))
        {
            parameters.Add(new("offset", offset));
        }

        var query = account.Sign(parameters);
        var http = provider.GetRequiredService<BiliLiveCrawler>();
        var raw = await http.Client.GetAsync($"https://api.bilibili.com/x/polymer/web-dynamic/v1/feed/space?{query}", ct);
        raw.EnsureSuccessStatusCode();
        using var stream = await raw.Content.ReadAsStreamAsync(ct);
        var response = await JsonSerializer.DeserializeAsync<BilibiliApiResponse<JsonElement>>(stream, JsonOptions, ct);
        var root = EnsureSuccess(response!).Data;

        var hasMore = root.TryGetProperty("has_more", out var hasMoreElement) && hasMoreElement.ValueKind == JsonValueKind.True;
        var nextOffset = root.TryGetProperty("offset", out var offsetElement) && offsetElement.ValueKind == JsonValueKind.String
            ? offsetElement.GetString() ?? string.Empty
            : string.Empty;

        var items = new List<SpaceDynamicItem>();
        if (root.TryGetProperty("items", out var itemsElement) && itemsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsElement.EnumerateArray())
            {
                var dynamicId = item.TryGetProperty("id_str", out var idElement)
                    ? idElement.GetString() ?? string.Empty
                    : string.Empty;
                items.Add(new SpaceDynamicItem { DynamicId = dynamicId, Data = item.Clone() });
            }
        }

        return new SpaceDynamicsPage { HasMore = hasMore, Offset = nextOffset, Items = items };
    }

    public async Task<GuardInfo> GetRoomGuardListAsync(string cookieId, string cookie, long roomId, long bId, int page = 1, CancellationToken ct = default)
    {
        var provider = await accountProvider.GetProviderAsync(cookieId, cookie, ct);
        var crawler = provider.GetRequiredService<BiliLiveCrawler>();
        return await crawler.GetRoomGuardList(roomId, bId, page, ct);
    }

    public async Task<VideoPlayInfo> GetVideoPlayInfoAsync(string cookieId, string cookie, string bvid, int page, CancellationToken ct = default)
    {
        var provider = await accountProvider.GetProviderAsync(cookieId, cookie, ct);
        var account = provider.GetRequiredService<BilibiliAccount>();
        var client = provider.GetRequiredService<BiliLiveCrawler>().Client;

        return await BiliVideoResponseParser.FetchAsync(account, url => GetJsonAsync(client, url, ct), bvid, page, ct);
    }

    internal static async Task<JsonElement> GetJsonAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        return doc.RootElement.Clone();
    }

    private static BilibiliApiResponse<T> EnsureSuccess<T>(BilibiliApiResponse<T> response)
    {
        if (response.Code != 0)
        {
            throw new InvalidOperationException($"bilibili api returned code {response.Code}");
        }
        return response;
    }
}
