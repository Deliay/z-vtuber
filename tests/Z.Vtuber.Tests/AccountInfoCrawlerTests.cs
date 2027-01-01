using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Z.Vtuber.Crawler.Crawlers;
using Z.Vtuber.Crawler.Jobs;
using Z.Vtuber.Common.Locking;
using Z.Vtuber.Common.Persistence;
using Z.Vtuber.Common.Persistence.Entities;
using Z.Vtuber.Common.Services;
using Z.Vtuber.Crawler.Services;

namespace Z.Vtuber.Tests;

public class AccountInfoCrawlerTests(MongoDbFixture fixture) : IClassFixture<MongoDbFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    private const long Mid = 1001;
    private const long RoomId = 123456;

    private AccountInfoCrawler CreateCrawler(FakeBiliApiClient bili, ICookieServiceClient? cookieServiceClient = null) =>
        new(
            bili,
            cookieServiceClient ?? new FakeCookieServiceClient(),
            new AccountBasicInfoRepository(fixture.Database),
            new CrawlLockProvider(new FakeDistributedLockProvider()),
            NullLogger<AccountInfoCrawler>.Instance);

    [Fact]
    public async Task Crawl_PersistsBasicInfo_WithCompatibleChannelShape()
    {
        var bili = new FakeBiliApiClient
        {
            AccountInfoProvider = _ => new AccountBasicInfo(Mid, RoomId, "主播昵称"),
        };
        var crawler = CreateCrawler(bili);

        await crawler.CrawlAsync(Mid);

        var record = await new AccountBasicInfoRepository(fixture.Database).GetLatestByMidAsync(Mid);
        Assert.NotNull(record);
        Assert.Equal(RoomId, record!.RoomId);
        Assert.Equal(DateTimeKind.Utc, record.FetchedAt.Kind);

        using var doc = JsonDocument.Parse(record.Data);
        Assert.Equal(Mid, doc.RootElement.GetProperty("uId").GetInt64());
        Assert.Equal(RoomId, doc.RootElement.GetProperty("roomId").GetInt64());
        Assert.Equal("主播昵称", doc.RootElement.GetProperty("uName").GetString());
    }

    [Fact]
    public async Task Crawl_DoesNotWriteLiveSessions()
    {
        var bili = new FakeBiliApiClient
        {
            AccountInfoProvider = _ => new AccountBasicInfo(Mid, RoomId, "主播昵称"),
        };
        var crawler = CreateCrawler(bili);

        await crawler.CrawlAsync(Mid);

        var (total, _) = await new LiveSessionRepository(fixture.Database).GetPageAsync(RoomId, 1, 100);
        Assert.Equal(0, total);
    }

    [Fact]
    public async Task Crawl_MissingLiveRoom_SkipsUpsert_AndKeepsExistingRecord()
    {
        var accounts = fixture.Database.GetCollection<AccountBasicInfoRecord>(LiveCollectionNames.AccountBasicInfo);
        await accounts.InsertOneAsync(new AccountBasicInfoRecord
        {
            Mid = Mid,
            RoomId = RoomId,
            Data = """{"uId":1001,"roomId":123456,"uName":"old"}""",
            FetchedAt = DateTime.UtcNow.AddHours(-1),
        });
        var bili = new FakeBiliApiClient
        {
            AccountInfoProvider = _ => new AccountBasicInfo(Mid, 0, "new-name"),
        };
        var crawler = CreateCrawler(bili);

        await crawler.CrawlAsync(Mid);

        var record = await new AccountBasicInfoRepository(fixture.Database).GetLatestByMidAsync(Mid);
        Assert.NotNull(record);
        Assert.Equal(RoomId, record!.RoomId);
        Assert.Contains("\"old\"", record.Data);
    }

    [Fact]
    public async Task Crawl_NoAvailableCookie_SkipsWithoutThrowing()
    {
        var bili = new FakeBiliApiClient
        {
            AccountInfoProvider = _ => new AccountBasicInfo(Mid, RoomId, "主播昵称"),
        };
        var cookieClient = new FakeCookieServiceClient
        {
            CheckoutFunc = _ => throw new NoAvailableCookieException(),
        };
        var crawler = CreateCrawler(bili, cookieClient);

        await crawler.CrawlAsync(Mid);

        var record = await new AccountBasicInfoRepository(fixture.Database).GetLatestByMidAsync(Mid);
        Assert.Null(record);
    }
}
