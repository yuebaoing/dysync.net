using System.Collections.Concurrent;
using dy.net.job;
using dy.net.model.entity;
using dy.net.repository;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using SqlSugar;

namespace dy.net.service
{
    /// <summary>
    /// 消费 dy_rd_video 重下队列：按 awemeId 调作品详情取回完整作品，
    /// 复用对应同步 Job 的下载/图文/入库管线，替代原先“只入队、无消费者”的断链。
    /// 单实例串行处理，由 <see cref="DouyinRedownloadWorker"/> 周期驱动。
    /// </summary>
    public class DouyinRedownloadProcessor
    {
        // Status=2 失败项的重试冷却，避免作品删除/私密/cookie 失效时高频请求抖音。
        private static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(10);

        // 暂不支持自动重下的类型（自定义收藏/合集/短剧等需要分类上下文）告警节流。
        private static readonly TimeSpan UnsupportedWarnInterval = TimeSpan.FromHours(1);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly DouyinVideoRepository _videoRepository;
        private readonly DouyinCookieService _cookieService;
        private readonly DouyinCommonService _commonService;
        private readonly DouyinHttpClientService _httpClient;
        private readonly ISqlSugarClient _db;

        private readonly ConcurrentDictionary<string, DateTime> _unsupportedWarnedAt = new();

        public DouyinRedownloadProcessor(
            IServiceScopeFactory scopeFactory,
            DouyinVideoRepository videoRepository,
            DouyinCookieService cookieService,
            DouyinCommonService commonService,
            DouyinHttpClientService httpClient,
            ISqlSugarClient db)
        {
            _scopeFactory = scopeFactory;
            _videoRepository = videoRepository;
            _cookieService = cookieService;
            _commonService = commonService;
            _httpClient = httpClient;
            _db = db;
        }

        /// <summary>
        /// 处理一轮待下载队列。失败项在冷却期内跳过；不支持的类型保留原状态并节流告警。
        /// </summary>
        public async Task ProcessPendingAsync(int maxBatch = 3)
        {
            List<DouyinReDownload> pending;
            try
            {
                pending = await _videoRepository.GetViedoReDowns();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "读取重下队列失败");
                return;
            }

            if (pending == null || pending.Count == 0) return;

            var now = DateTime.Now;
            var handled = 0;
            foreach (var row in pending)
            {
                if (handled >= maxBatch) break;
                if (row == null || string.IsNullOrWhiteSpace(row.ViedoId) || string.IsNullOrWhiteSpace(row.CookieId))
                    continue;

                // GetViedoReDowns 会同时捞出 Status=0/2，失败项在内存/时间侧退避，避免空转打接口。
                if (row.Status == 2 && row.UpdateTime != default && now - row.UpdateTime < FailureCooldown)
                    continue;

                try
                {
                    await ProcessOneAsync(row);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "处理重下队列项异常：rdId={RdId} aweme={AwemeId}", row.Id, row.ViedoId);
                    await SafeUpdateStatus(row.Id, StatusFailed);
                }
                handled++;

                // 每条之间留出间隔，降低风控概率（下载管线内部本身也有随机延迟）。
                await Task.Delay(Random.Shared.Next(2000, 5000));
            }
        }

        private async Task ProcessOneAsync(DouyinReDownload row)
        {
            // 1) 永久删除屏蔽优先：RealDeleteVideos 也会写重下队列，不能把用户明确“以后都不要”的作品下回来。
            var blocked = await _db.Queryable<DouyinVideoDelete>()
                .Where(x => x.ViedoId == row.ViedoId)
                .AnyAsync();
            if (blocked)
            {
                Log.Information("重下队列项命中永久删除屏蔽，标记取消：rdId={RdId} aweme={AwemeId}", row.Id, row.ViedoId);
                // 3=已取消（命中删除屏蔽）。仓储待处理查询只捞 0/2，置 3 后不再被消费。
                await SafeUpdateStatus(row.Id, StatusCancelled);
                return;
            }

            // 2) 目前仅支持可由存储根直接确定 Job 类型的点赞/关注作品；其余类型需要分类/合集上下文，暂不自动消费。
            var jobKind = ResolveJobKind(row.SavePath);
            if (jobKind == null)
            {
                WarnUnsupportedOnce(row);
                return; // 保留原状态，不标记失败，避免误伤；仅节流日志。
            }

            var cookie = await _cookieService.GetByIdAsync(row.CookieId);
            if (cookie == null || string.IsNullOrWhiteSpace(cookie.Cookies))
            {
                Log.Warning("重下失败：cookie 不存在或为空，rdId={RdId} cookieId={CookieId}", row.Id, row.CookieId);
                await SafeUpdateStatus(row.Id, StatusFailed);
                return;
            }

            var config = _commonService.GetConfig();
            if (config == null)
            {
                Log.Warning("重下失败：应用配置为空，rdId={RdId}", row.Id);
                await SafeUpdateStatus(row.Id, StatusFailed);
                return;
            }

            // 3) 按 awemeId 直取完整作品，绕开增量翻页与 OnlySyncNew。
            var aweme = await _httpClient.GetAwemeDetailAsync(row.ViedoId, cookie.Cookies);
            if (aweme == null)
            {
                Log.Warning("重下失败：作品详情为空（可能已删除/私密或触发风控），rdId={RdId} aweme={AwemeId}",
                    row.Id, row.ViedoId);
                await SafeUpdateStatus(row.Id, StatusFailed);
                return;
            }

            // 4) 在独立 DI 作用域解析对应 Scoped Job，执行下载与入库。
            using var scope = _scopeFactory.CreateScope();
            DouyinBasicSyncJob job = jobKind == JobKind.Favorite
                ? scope.ServiceProvider.GetRequiredService<DouyinFavoritSyncJob>()
                : scope.ServiceProvider.GetRequiredService<DouyinFollowedSyncJob>();

            var video = await job.ForceRedownloadAwemeAsync(cookie, aweme, config);
            if (video == null)
            {
                await SafeUpdateStatus(row.Id, StatusFailed);
                return;
            }

            await SafeUpdateStatus(row.Id, StatusSuccess);
            Log.Information("重下队列项完成：rdId={RdId} aweme={AwemeId} savePath={Path}",
                row.Id, row.ViedoId, video.VideoSavePath);
        }

        private static JobKind? ResolveJobKind(string savePath)
        {
            var p = (savePath ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
            if (p.Contains("/favorite/")) return JobKind.Favorite;
            // 主存储关注根为 uper，扩展存储根目录名为 followed，两者都兼容。
            if (p.Contains("/uper/") || p.Contains("/followed/")) return JobKind.Followed;
            return null;
        }

        private void WarnUnsupportedOnce(DouyinReDownload row)
        {
            var key = string.IsNullOrWhiteSpace(row.ViedoId) ? row.Id : row.ViedoId;
            var now = DateTime.Now;
            if (_unsupportedWarnedAt.TryGetValue(key, out var last) && now - last < UnsupportedWarnInterval)
                return;
            _unsupportedWarnedAt[key] = now;
            Log.Warning("重下队列项类型暂不支持自动消费（需分类/合集上下文），保持等待：rdId={RdId} aweme={AwemeId} savePath={Path}",
                row.Id, row.ViedoId, row.SavePath);
        }

        private async Task SafeUpdateStatus(string id, int status)
        {
            try
            {
                await _videoRepository.UpdateReDownStatus(id, status);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "回写重下队列状态失败：rdId={RdId} status={Status}", id, status);
            }
        }

        // dy_rd_video.Status：0=待下载，1=成功，2=失败；3 为本地扩展的“已取消/不再消费”。
        private const int StatusSuccess = 1;
        private const int StatusFailed = 2;
        private const int StatusCancelled = 3;

        private enum JobKind { Favorite, Followed }
    }
}
