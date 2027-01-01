using System.Text.Json;
using Z.Vtuber.Crawler.Crawlers;
using Z.Vtuber.Crawler.Jobs;
using Z.Vtuber.Common.Persistence;
using Z.Vtuber.Common.Persistence.Entities;
using Z.Vtuber.Common.Services;

namespace Z.Vtuber.Crawler.Services;

public interface IAccountInfoCrawler
{
    Task CrawlAsync(long mid, CancellationToken ct = default);
}

public sealed class AccountInfoCrawler(
    IBiliApiClient bili,
    ICookieServiceClient cookieServiceClient,
    AccountBasicInfoRepository accountRepository,
    CrawlLockProvider locks,
    ILogger<AccountInfoCrawler> logger) : IAccountInfoCrawler
{
    public async Task CrawlAsync(long mid, CancellationToken ct = default)
    {
        await using var gate = await locks.AcquireAsync($"account:{mid}", ct);
        await CrawlCoreAsync(mid, ct);
    }

    private async Task CrawlCoreAsync(long mid, CancellationToken ct)
    {
        try
        {
            var checkout = await cookieServiceClient.CheckoutAsync(ct);
            var info = await bili.GetAccountBasicInfoAsync(checkout.CookieId, checkout.Cookie, mid, ct);
            if (info.RoomId <= 0)
            {
                logger.LogWarning("Account basic info for mid {Mid} has no live room; skipping upsert.", mid);
                return;
            }

            var data = JsonSerializer.Serialize(new
            {
                uId = mid,
                roomId = info.RoomId,
                uName = info.Uname,
            });

            await accountRepository.UpsertAsync(new AccountBasicInfoRecord
            {
                Mid = mid,
                RoomId = info.RoomId,
                Data = data,
                FetchedAt = DateTime.UtcNow,
            }, ct);
        }
        catch (NoAvailableCookieException)
        {
            logger.LogWarning("Account info crawl skipped for mid {Mid}: no active cookie.", mid);
        }
        catch (CrawlBackoffActiveException ex)
        {
            logger.LogInformation(ex, "Account info crawl skipped for mid {Mid}: backoff active.", mid);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Account info crawl failed for mid {Mid}.", mid);
        }
    }
}
