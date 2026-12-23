using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace dy.net.service
{
    /// <summary>
    /// 后台轮询 dy_rd_video 重下队列。单循环串行执行，处理完一轮后等待固定间隔；
    /// 启动延迟以避开应用启动与 Quartz 定时任务初始化高峰。
    /// </summary>
    public class DouyinRedownloadWorker : BackgroundService
    {
        private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

        private readonly IServiceScopeFactory _scopeFactory;

        public DouyinRedownloadWorker(IServiceScopeFactory scopeFactory)
        {
            _scopeFactory = scopeFactory;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try
            {
                await Task.Delay(StartupDelay, stoppingToken);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            Log.Information("重下队列后台消费者已启动，轮询间隔 {Seconds}s", Interval.TotalSeconds);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    var processor = scope.ServiceProvider.GetRequiredService<DouyinRedownloadProcessor>();
                    await processor.ProcessPendingAsync();
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "重下队列后台循环异常");
                }

                try
                {
                    await Task.Delay(Interval, stoppingToken);
                }
                catch (TaskCanceledException)
                {
                    break;
                }
            }
        }
    }
}
