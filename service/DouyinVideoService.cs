using ClockSnowFlake;
using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.model.response;
using dy.net.repository;
using dy.net.utils;
using Newtonsoft.Json;
using Serilog;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace dy.net.service
{
    public class DouyinVideoService
    {

        private readonly ISqlSugarClient sqlSugarClient;

        private readonly DouyinVideoRepository _dyCollectVideoRepository;
        private readonly DouyinCookieRepository douyinCookieRepository;
        private readonly DouyinVideoStatisticsService videoStatisticsService;
        private readonly DouyinHttpClientService douyinHttpClientService;
        private readonly DouyinFollowService douyinFollowService;
        private readonly DouyinCommonService douyinCommonService;
        private readonly IServiceProvider serviceProvider;

        // 根容器（应用级单例，Program 启动时挂载）。后台长任务必须从根容器新建 scope，
        // 不能用请求作用域 provider：请求结束后作用域被释放，后台再 CreateScope 会抛
        // "Cannot access a disposed object. Object name: 'IServiceProvider'"。
        internal static IServiceProvider RootServices { get; set; }
        private static readonly SemaphoreSlim VideoMutationLock = new(1, 1);
        private static readonly Random _random = new();

        // 回填为后台长任务：进度用静态状态跨请求共享，前端轮询读取。
        private static readonly object BackfillLock = new();
        private static BackfillProgressDto _backfillState = new();

        /// <summary>
        /// 串行请求之间的随机退避，避免短时间连续打接口触发风控（3170/参数无效）。
        /// 回填全程保持单线程串行，不并发。
        /// </summary>
        private static Task DelayBetweenRequestsAsync(int minSeconds = 2, int maxSeconds = 4)
            => Task.Delay(TimeSpan.FromSeconds(_random.Next(minSeconds, maxSeconds + 1)));

        public DouyinVideoService(
            DouyinVideoRepository dyCollectVideoRepository,
            DouyinCookieRepository douyinCookieRepository,
            ISqlSugarClient sqlSugarClient,
            DouyinVideoStatisticsService videoStatisticsService,
            DouyinHttpClientService douyinHttpClientService = null,
            DouyinFollowService douyinFollowService = null,
            DouyinCommonService douyinCommonService = null,
            IServiceProvider serviceProvider = null)
        {
            // 后四个依赖带默认值仅为兼容单元测试的窄构造；生产 DI 仍注入全部已注册服务。
            _dyCollectVideoRepository = dyCollectVideoRepository;
            this.douyinCookieRepository = douyinCookieRepository;
            this.sqlSugarClient = sqlSugarClient;
            this.videoStatisticsService = videoStatisticsService;
            this.douyinHttpClientService = douyinHttpClientService;
            this.douyinFollowService = douyinFollowService;
            this.douyinCommonService = douyinCommonService;
            this.serviceProvider = serviceProvider;
        }


        public Task<int> QueueAutomaticAudioExportsAsync(DouyinCollectCate category, IEnumerable<string> awemeIds)
            => AudioExportQueue.EnqueueAutomaticAsync(sqlSugarClient, category, awemeIds);

        public async Task<bool> DeleteById(string Id)
        {
            return await WithVideoMutationLockAsync(async () =>
            {
                var video = await _dyCollectVideoRepository.GetByIdAsync(Id);
                if (video == null)
                    return false;

                return await _dyCollectVideoRepository.UseTranAsync(async () =>
                {
                    if (!await _dyCollectVideoRepository.DeleteByIdAsync(Id))
                        throw new InvalidOperationException($"视频删除失败：{Id}");
                    await videoStatisticsService.ApplyChangesAsync(new[] { video }, Array.Empty<DouyinVideo>());
                }, ex => Log.Error(ex, "删除视频及更新统计失败：VideoId={VideoId}", Id));
            });
        }

        public async Task<bool> BatchInsertOrUpdate(List<DouyinVideo> videos)
        {
            // 边界处理：传入列表为空直接返回成功
            if (videos == null || !videos.Any())
                return true;

            return await WithVideoMutationLockAsync(async () =>
            {
                // 1. 提取所有AwemeId（无需去重，用户保证无重复）
                videos = videos.GroupBy(v => v.AwemeId).Select(g => g.Last()).ToList();
                var allAwemeIds = videos.Select(v => v.AwemeId).ToList();

            // 2. 查询数据库中已存在的视频记录（用于后续更新）
                var existingVideos = await _dyCollectVideoRepository
                    .Query(x => allAwemeIds.Contains(x.AwemeId))
                    .ToListAsync();
                var oldStatisticSnapshots = existingVideos.Select(CloneStatisticFields).ToList();

                // 历史同业务键重复收敛（作品+账号+类型+自定义分类）。
                // 必须按“覆盖更新前”的原始键分组：下方更新会把同 AwemeId 的跨类型行刷成同一类型，
                // 若按更新后的值分组，会误删合法的喜欢/关注多记录（归类模型见 #19）。
                var duplicateIdsToDelete = BuildSafeDuplicateDeleteIds(existingVideos);
                var retainedExisting = existingVideos
                    .Where(v => !duplicateIdsToDelete.Contains(v.Id))
                    .ToList();

            // 3. 分拆数据集：不存在的（插入）、已存在的（更新）
                var existingAwemeIdSet = existingVideos.Select(v => v.AwemeId).ToHashSet();
                var videosToInsert = videos
                    .Where(v => !existingAwemeIdSet.Contains(v.AwemeId))
                    .ToList();
                var videosToUpdate = videos
                    .Where(v => existingAwemeIdSet.Contains(v.AwemeId))
                    .ToList();

            // 4. 事务包裹：确保插入/更新原子性
                var transaction = await _dyCollectVideoRepository.UseTranAsync(async () =>
                {
                    int insertedCount = 0;
                    int updatedCount = 0;

               // 5. 批量插入新记录
                    if (videosToInsert.Any())
                    {
                        insertedCount = await _dyCollectVideoRepository.InsertRangeAsync(videosToInsert);
                        if (insertedCount != videosToInsert.Count)
                            throw new InvalidOperationException($"视频批量新增数量不一致：期望 {videosToInsert.Count}，实际 {insertedCount}");
                    }

               // 6. 批量更新已存在记录（核心逻辑）
                    if (videosToUpdate.Any())
                    {
                   // 建立AwemeId与待更新数据的映射（O(1)匹配效率）
                        var updateMap = videosToUpdate.ToDictionary(v => v.AwemeId);

                   // 遍历已存在实体，赋值需要更新的字段
                        foreach (var existingVideo in existingVideos)
                        {
                            if (updateMap.TryGetValue(existingVideo.AwemeId, out var updateData))
                            {
                                existingVideo.VideoSavePath = updateData.VideoSavePath;
                                existingVideo.VideoCoverSavePath = updateData.VideoCoverSavePath;
                                existingVideo.ViedoType = updateData.ViedoType;
                                existingVideo.FileHash = updateData.FileHash;
                                existingVideo.FileSize = updateData.FileSize;
                                existingVideo.SavedFiles = updateData.SavedFiles;
                                existingVideo.FileSizeStatus = updateData.FileSizeStatus;
                                existingVideo.OnlyImgOrOnlyMp3 = updateData.OnlyImgOrOnlyMp3;
                                existingVideo.IsMergeVideo = updateData.IsMergeVideo;
                                existingVideo.DynamicVideos = updateData.DynamicVideos;
                                existingVideo.VideoTitle = updateData.VideoTitle;
                                existingVideo.CateId = updateData.CateId;
                                existingVideo.CateXId = updateData.CateXId;
                                existingVideo.CookieId = updateData.CookieId;
                                existingVideo.SyncTime = updateData.SyncTime;
                            }
                        }
                    // 批量更新数据库（将作为历史重复删除的行不再无意义更新）
                        updatedCount = await _dyCollectVideoRepository.UpdateRangeAsync(retainedExisting);
                    }

                    // 同业务键历史重复收敛：仅删除“冗余存活文件已被主行覆盖”的安全行；
                    // 仍持有独有文件的组在 BuildSafeDuplicateDeleteIds 内跳过并告警，留待磁盘对账/人工合并。
                    if (duplicateIdsToDelete.Count > 0)
                    {
                        var deletedCount = await _dyCollectVideoRepository
                            .DeleteByIdsAsync(duplicateIdsToDelete.Cast<object>());
                        Log.Information("同业务键重复视频收敛删除 {Deleted}/{Expected} 行，AwemeIds={AwemeIds}",
                            deletedCount, duplicateIdsToDelete.Count, string.Join(",", allAwemeIds));
                    }

                    // old 快照含全部更新前行（含被删冗余），new 只含插入行与保留行，
                    // 被删行只参与 -1 差量，避免统计虚高。
                    await videoStatisticsService.ApplyChangesAsync(
                        oldStatisticSnapshots,
                        videosToInsert.Concat(retainedExisting));
                }, ex =>
                {
                    Serilog.Log.Error(ex, "批量插入/更新抖音视频失败，AwemeIds：{AwemeIds}", string.Join(",", allAwemeIds));
                });
                return transaction;
            });
        }

        public async Task<bool> UpdateOne(DouyinVideo video)
        {
            if (video == null)
                return false;

            return await WithVideoMutationLockAsync(async () =>
            {
                var oldVideo = await _dyCollectVideoRepository.GetByIdAsync(video.Id);
                if (oldVideo == null)
                    return false;

                return await _dyCollectVideoRepository.UseTranAsync(async () =>
                {
                    // MySQL 对“值未变化”的 UPDATE 可能返回 0，不能据此判断事务失败。
                    await _dyCollectVideoRepository.UpdateAsync(video);
                    await videoStatisticsService.ApplyChangesAsync(new[] { oldVideo }, new[] { video });
                }, ex => Log.Error(ex, "更新视频及统计失败：VideoId={VideoId}", video.Id));
            });
        }

        public async Task<VideoStaticsDto> GetStatics()
        {
            return await videoStatisticsService.GetStaticsAsync();
        }

        public async Task<(List<VideoStaticsItemDto> list, int totalCount)> GetAuthorStaticsPagedAsync(
            int pageIndex,
            int pageSize,
            string keyword = null)
        {
            pageIndex = Math.Max(1, pageIndex);
            pageSize = Math.Clamp(pageSize, 10, 100);
            return await videoStatisticsService.GetAuthorsPagedAsync(pageIndex, pageSize, keyword?.Trim());
        }

        public async Task<(List<VideoStaticsItemDto> list, int totalCount)> SearchAuthorOptionsAsync(
            string keyword,
            int take = 10)
        {
            take = Math.Clamp(take, 1, 10);
            return await videoStatisticsService.GetAuthorsPagedAsync(1, take, keyword?.Trim());
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="awemeId"></param>
        /// <returns></returns>
        public async Task<DouyinVideo> GetByAwemeId(string awemeId)
        {
            return await _dyCollectVideoRepository.GetFirstAsync(x => x.AwemeId == awemeId);
        }

        internal async Task<List<DouyinVideo>> GetByAwemeIds(IEnumerable<string> awemeIds)
        {
            var ids = awemeIds?
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList() ?? new List<string>();

            if (!ids.Any())
            {
                return new List<DouyinVideo>();
            }

            return await _dyCollectVideoRepository.GetListAsync(x => ids.Contains(x.AwemeId));
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        public async Task<(List<DouyinVideo> list, int totalCount)> GetPagedAsync(DouyinVideoPageRequestDto dto)
        {
            var (list, totalCount) = await _dyCollectVideoRepository.GetPagedAsync(dto);
            // 附带上运行时图文判定与图片数量，供后台记录弹窗按图文/视频分流渲染
            foreach (var v in list)
            {
                var isImage = IsImagePost(v);
                v.IsImagePost = isImage;
                v.ImageCount = isImage ? Math.Max(RealImageFiles(v).Count, 1) : 0;
            }
            return (list, totalCount);
        }

        public async Task<(List<DouyinVideo> list, int totalCount)> GetAuthorVideosPagedAsync(
            string authorId,
            string authorName,
            int pageIndex,
            int pageSize,
            string title = null,
            string tag1 = null)
        {
            pageIndex = Math.Max(1, pageIndex);
            pageSize = Math.Clamp(pageSize, 1, 100);
            return await _dyCollectVideoRepository.GetAuthorVideosPagedAsync(
                authorId, authorName, pageIndex, pageSize, title, tag1);
        }

        public async Task<List<AuthorVideoTagDto>> GetAuthorVideoTagsAsync(string authorId, string authorName)
        {
            return await _dyCollectVideoRepository.GetAuthorVideoTagsAsync(authorId, authorName);
        }

        public async Task<List<DouyinVideo>> GetAllAsync()
        {
            return await _dyCollectVideoRepository.GetAllAsync();
        }

        /// <summary>
        /// 「我的抖音」信息流
        /// </summary>
        public async Task<(List<DouyinFeedItemDto> list, int totalCount)> GetFeedAsync(DouyinFeedRequestDto dto)
        {
            dto ??= new DouyinFeedRequestDto();
            dto.PageIndex = Math.Max(1, dto.PageIndex);
            dto.PageSize = Math.Clamp(dto.PageSize, 1, 60);
            dto.Keyword = dto.Keyword?.Trim();

            var (videos, totalCount) = await _dyCollectVideoRepository.GetFeedPagedAsync(dto);
            var list = videos.Select(video =>
            {
                var type = DouyinFeedTypes.FromVideoType(video.ViedoType);
                // poster 派生封面不计入图文；存在真实图片才判图文，否则按视频处理
                var isImage = IsImagePost(video);
                // 多图作品里可能混入图文动态小视频(mp4)，轮播只统计图片文件，避免序号错位
                var imageFiles = isImage ? RealImageFiles(video) : new List<string>();
                var imageCount = Math.Max(imageFiles.Count, isImage ? 1 : 0);
                return new DouyinFeedItemDto
                {
                    Id = video.Id,
                    Title = VideoTitleGenerator.CleanDisplayTitle(video.VideoTitle, video.Author, video.AuthorId),
                    Author = video.Author,
                    AuthorId = video.AuthorId,
                    Type = type,
                    TypeName = DouyinFeedTypes.GetName(type),
                    CreateTime = video.CreateTime,
                    SyncTime = video.SyncTime,
                    Resolution = video.Resolution,
                    FileSize = video.FileSize,
                    IsImagePost = isImage,
                    ImageCount = imageCount
                };
            }).ToList();
            return (list, totalCount);
        }

        /// <summary>
        /// 「我的抖音」页头部的账号列表和各分类数量
        /// </summary>
        public async Task<DouyinFeedSummaryDto> GetFeedSummaryAsync(string cookieId, string authorId = null)
        {
            var counts = await _dyCollectVideoRepository.GetFeedTypeCountsAsync(cookieId, authorId);
            int Count(string type) => counts
                .Where(x => DouyinFeedTypes.FromVideoType(x.Key) == type)
                .Sum(x => x.Value);

            var cookies = await douyinCookieRepository.GetAllAsync();
            return new DouyinFeedSummaryDto
            {
                Accounts = cookies
                    .Select(x => new DouyinFeedAccountDto { Id = x.Id, Name = x.UserName })
                    .ToList(),
                Total = counts.Values.Sum(),
                Favorite = Count(DouyinFeedTypes.Favorite),
                Collect = Count(DouyinFeedTypes.Collect),
                Follow = Count(DouyinFeedTypes.Follow),
                Mix = Count(DouyinFeedTypes.Mix),
                Series = Count(DouyinFeedTypes.Series),
                Authors = await _dyCollectVideoRepository.GetFeedAuthorCountAsync(cookieId)
            };
        }

        /// <summary>
        /// 「我的抖音」博主列表：每个博主本地有多少个可播放的视频
        /// </summary>
        public async Task<(List<DouyinFeedAuthorDto> list, int totalCount)> GetFeedAuthorsAsync(DouyinFeedAuthorRequestDto dto)
        {
            dto ??= new DouyinFeedAuthorRequestDto();
            dto.PageIndex = Math.Max(1, dto.PageIndex);
            dto.PageSize = Math.Clamp(dto.PageSize, 1, 60);

            IEnumerable<DouyinFeedAuthorDto> authors = await _dyCollectVideoRepository.GetFeedAuthorsAsync(dto.CookieId);

            var keyword = dto.Keyword?.Trim();
            if (!string.IsNullOrEmpty(keyword))
            {
                authors = authors.Where(x =>
                    x.Name != null && x.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            }

            switch ((dto.Order ?? string.Empty).ToLowerInvariant())
            {
                case "latest":
                    authors = authors.OrderByDescending(x => x.LatestSyncTime).ThenBy(x => x.AuthorId, StringComparer.Ordinal);
                    break;
                case "name":
                    authors = authors.OrderBy(x => x.Name ?? string.Empty, StringComparer.CurrentCulture).ThenBy(x => x.AuthorId, StringComparer.Ordinal);
                    break;
                default:
                    authors = authors.OrderByDescending(x => x.Count).ThenBy(x => x.AuthorId, StringComparer.Ordinal);
                    break;
            }

            var all = authors.ToList();
            var page = all.Skip((dto.PageIndex - 1) * dto.PageSize).Take(dto.PageSize).ToList();
            return (page, all.Count);
        }

        /// <summary>
        /// 关注的博主的视频如果配置为视频标题作为文件名，生成文件名
        /// </summary>
        /// <param name="AuthorId"></param>
        /// <param name="ViedoNameSimplify"></param>
        /// <returns></returns>
        public (string, string) GetUperLastViedoFileName(string AuthorId, string ViedoNameSimplify)
        {

            return _dyCollectVideoRepository.GetUperLastViedoFileName(AuthorId, ViedoNameSimplify);
        }

        /// <summary>
        /// 根据ID获取视频信息
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public async Task<DouyinVideo> GetById(string id)
        {
            return await _dyCollectVideoRepository.GetByIdAsync(id);
        }

        /// <summary>
        /// 记录当前存活（磁盘上真实存在）的媒体文件路径，按稳定顺序返回；供信息流图文轮播取用。
        /// </summary>
        public async Task<List<string>> GetAliveFilesAsync(string id)
        {
            var video = await _dyCollectVideoRepository.GetByIdAsync(id);
            return video == null ? new List<string>() : AliveFiles(video);
        }

        /// <summary>图文轮播取用的本地存活图片（已排除 mp4 等非图片文件）。</summary>
        public async Task<List<string>> GetImageFilesAsync(string id)
        {
            var video = await _dyCollectVideoRepository.GetByIdAsync(id);
            return video == null ? new List<string>() : ImageFiles(video);
        }

        /// <summary>
        /// 删除图文作品中的单张本地图片：只删该图片文件并修正清单/主路径/封面引用，
        /// 不删除作品记录、不写 aweme 级防重下名单，其余图片、音频、poster 与合成视频保留。
        /// 返回删除后剩余的真实图片数。
        /// </summary>
        public async Task<(bool Ok, string Message, int Remaining)> DeleteImageAsync(string id, int index)
        {
            if (string.IsNullOrWhiteSpace(id))
                return (false, "参数错误：缺少作品Id", 0);

            return await WithVideoMutationLockAsync(async () =>
            {
                var video = await _dyCollectVideoRepository.GetByIdAsync(id);
                if (video == null) return (false, "作品不存在或已被删除", 0);

                // 与 GetImageFilesAsync / GET media 完全同序，保证 index 指向当前查看的同一张图。
                var images = RealImageFiles(video);
                if (images.Count == 0) return (false, "该作品没有可删除的图片", 0);
                if (index < 0 || index >= images.Count) return (false, "图片序号无效", images.Count);

                var target = images[index];
                try
                {
                    var safePath = UserPathGuard.ValidateFile(target, "图片文件路径", mustExist: false);
                    if (File.Exists(safePath))
                    {
                        File.Delete(safePath);
                        Log.Information("图文单张删除成功：VideoId={VideoId}, Index={Index}, Path={Path}", id, index, safePath);
                    }
                    else
                    {
                        Log.Warning("图文单张删除时文件已不存在，仅清理清单引用：Path={Path}", safePath);
                    }
                }
                catch (UserPathException ex)
                {
                    Log.Warning("跳过不在授权目录内的图片删除：{Reason}", ex.Message);
                    return (false, "图片路径不在允许访问的目录内", images.Count);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Error(ex, "图文单张删除失败：VideoId={VideoId}, Path={Path}", id, target);
                    return (false, "图片文件被占用或无权限删除", images.Count);
                }

                // 删盘后按存活文件重建清单（与磁盘对账同口径）；音频、poster、合成视频等非图片文件均保留。
                var alive = AliveFiles(video);
                var remainingImages = alive.Where(IsImageFile).Where(f => !IsPosterFile(f)).ToList();

                video.SavedFiles = JsonConvert.SerializeObject(alive);
                // 全部文件都删光时保留原主路径字符串占位：VideoSavePath 为空会让后续整条删除/重下流程跳过该记录。
                video.VideoSavePath = PickPrimaryFile(alive) ?? target;

                // 封面字段若正是被删图片，则改指剩余首图；已无真实图片时清空，避免封面持续 404。
                if (!string.IsNullOrWhiteSpace(video.VideoCoverSavePath)
                    && SameFilePath(video.VideoCoverSavePath, target))
                {
                    video.VideoCoverSavePath = remainingImages.FirstOrDefault();
                }

                var updated = await _dyCollectVideoRepository.UpdateAsync(video);
                if (!updated)
                {
                    Log.Error("图文单张删除后清单更新失败：VideoId={VideoId}", id);
                    return (false, "图片文件已删除，但数据库清单更新失败，请刷新核对", remainingImages.Count);
                }

                return (true, "删除成功", remainingImages.Count);
            });
        }

        /// <summary>按物理文件身份（绝对路径规范化 + favorite/uper 同源别名归一）判断两个引用是否同一文件。</summary>
        private static bool SameFilePath(string a, string b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            try
            {
                return string.Equals(CanonicalFileKey(a), CanonicalFileKey(b), StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            }
        }

        /// <summary>
        /// 从磁盘作者目录的「信息.txt」解析作者资料；取不到记录或目录时返回全空 DTO。
        /// 仅负责磁盘信息，头像/企业认证等缺失项由调用方用关注表兜底。
        /// </summary>
        public async Task<AuthorProfileDto> GetAuthorProfileDiskAsync(string authorId, string authorName)
        {
            var dto = new AuthorProfileDto();
            DouyinVideo video = null;

            if (!string.IsNullOrWhiteSpace(authorId))
            {
                video = await _dyCollectVideoRepository
                    .Query(x => x.AuthorId == authorId)
                    .OrderByDescending(x => x.SyncTime)
                    .FirstAsync();
            }
            if (video == null && !string.IsNullOrWhiteSpace(authorName))
            {
                video = await _dyCollectVideoRepository
                    .Query(x => x.Author == authorName)
                    .OrderByDescending(x => x.SyncTime)
                    .FirstAsync();
            }
            if (video == null) return dto;

            var alive = AliveFiles(video);
            var firstFile = alive.FirstOrDefault() ?? video.VideoSavePath;
            var authorDir = ResolveAuthorDir(firstFile);
            if (string.IsNullOrWhiteSpace(authorDir)) return dto;

            var info = AuthorInfoFile.Read(authorDir);
            if (info.Count == 0) return dto;

            dto.Name = AuthorInfoFile.GetString(info, "昵称");
            dto.DouyinNo = AuthorInfoFile.GetString(info, "抖音号", "账号", "账号ID");
            dto.Signature = AuthorInfoFile.GetString(info, "简介", "签名", "signature");
            dto.Follow = AuthorInfoFile.ParseNumber(info, "关注", "FollowingCount");
            dto.Fans = AuthorInfoFile.ParseNumber(info, "粉丝", "FollowerCount");
            dto.Likes = AuthorInfoFile.ParseNumber(info, "获赞", "TotalFavorited", "点赞");
            dto.IpLocation = AuthorInfoFile.GetString(info, "IP属地", "IP", "ip_location");
            dto.HomeUrl = AuthorInfoFile.GetString(info, "主页", "主页链接");

            // 信息.txt 未记录主页链接时，用关注表 sec_uid 兜底拼外链（关注博主）
            if (string.IsNullOrWhiteSpace(dto.HomeUrl))
            {
                var follow = await douyinFollowService.GetAuthorProfileAsync(authorId, authorName);
                if (!string.IsNullOrWhiteSpace(follow?.SecUid))
                    dto.HomeUrl = "https://www.douyin.com/user/" + follow.SecUid;
            }
            return dto;
        }

        /// <summary>
        /// 由落盘文件路径反推作者目录：<根>/<作者目录>/<年份>/<文件>；
        /// 文件所在目录名是 4 位年份时再上一级，否则当前目录即作者目录。
        /// </summary>
        private static string ResolveAuthorDir(string file)
        {
            if (string.IsNullOrWhiteSpace(file)) return null;
            var dir = Path.GetDirectoryName(file);
            if (string.IsNullOrWhiteSpace(dir)) return null;
            var leaf = Path.GetFileName(dir);
            if (leaf.Length == 4 && int.TryParse(leaf, out var year) && year is >= 1970 and <= 2100)
                return Path.GetDirectoryName(dir);
            return dir;
        }

        /// <summary>
        /// 在线同步单个博主的最新资料（关注/粉丝/获赞/简介/IP/抖音号），回写磁盘「信息.txt」。
        /// 返回 (刷新后的资料, 错误信息)；成功时错误信息为 null。
        /// </summary>
        public async Task<(AuthorProfileDto Profile, string Error)> SyncAuthorProfileAsync(string authorId, string authorName)
        {
            var empty = new AuthorProfileDto();
            DouyinVideo video = null;

            if (!string.IsNullOrWhiteSpace(authorId))
            {
                video = await _dyCollectVideoRepository
                    .Query(x => x.AuthorId == authorId)
                    .OrderByDescending(x => x.SyncTime)
                    .FirstAsync();
            }
            if (video == null && !string.IsNullOrWhiteSpace(authorName))
            {
                video = await _dyCollectVideoRepository
                    .Query(x => x.Author == authorName)
                    .OrderByDescending(x => x.SyncTime)
                    .FirstAsync();
            }
            if (video == null) return (empty, "未找到该博主的本地记录");

            var alive = AliveFiles(video);
            var firstFile = alive.FirstOrDefault() ?? video.VideoSavePath;
            var authorDir = ResolveAuthorDir(firstFile);
            if (string.IsNullOrWhiteSpace(authorDir)) return (empty, "未定位到博主磁盘目录");

            // Cookie：优先记录所属账号，兜底取第一个有效 Cookie
            DouyinCookie cookie = null;
            if (!string.IsNullOrWhiteSpace(video.CookieId))
                cookie = await douyinCookieRepository.GetFirstAsync(x => x.Id == video.CookieId);
            if (cookie == null)
            {
                var all = await douyinCookieRepository.GetListAsync(x => !string.IsNullOrWhiteSpace(x.Cookies));
                cookie = all.FirstOrDefault();
            }
            if (cookie == null || string.IsNullOrWhiteSpace(cookie.Cookies))
                return (empty, "没有可用的登录 Cookie");

            // sec_uid：关注表优先 → 信息.txt 主页链接兜底；缺失时用数字 AuthorId 走 user_id 兜底查询
            var follow = await douyinFollowService.GetAuthorProfileAsync(authorId, authorName);
            var secUid = follow?.SecUid;
            if (string.IsNullOrWhiteSpace(secUid))
            {
                var info = AuthorInfoFile.Read(authorDir);
                secUid = AuthorInfoFile.TryExtractSecUid(AuthorInfoFile.GetString(info, "主页", "主页链接"));
            }
            var authorUid = video.AuthorId;
            if (string.IsNullOrWhiteSpace(secUid) && string.IsNullOrWhiteSpace(authorUid))
                return (empty, "缺少作者标识，无法在线同步（未在关注表、未记录主页链接，且本地记录无作者 uid）");

            var profile = await douyinHttpClientService.GetAuthorProfileAsync(secUid, authorUid, cookie.Cookies);
            if (profile == null) return (empty, "抖音接口未返回该博主资料");

            // 主页链接：优先用接口回带的 sec_uid，其次已有 sec_uid，最后退回数字 uid
            var resolvedSec = !string.IsNullOrWhiteSpace(profile.SecUid) ? profile.SecUid : secUid;
            var homeKey = !string.IsNullOrWhiteSpace(resolvedSec) ? resolvedSec : authorUid;
            var homeUrl = "https://www.douyin.com/user/" + homeKey;
            AuthorInfoFile.Write(authorDir,
                profile.Nickname, profile.AccountKey, profile.IpLocation, profile.Signature,
                profile.FollowingCount, profile.FollowerCount, profile.TotalFavorited, homeUrl);

            // 在线资料里的头像 URL 回填 DB（老记录远程头像地址可能为空），再落盘到作者目录「头像.jpg」
            var avatarUrl = ExtractAuthorAvatarUrl(profile);
            if (!string.IsNullOrWhiteSpace(avatarUrl))
            {
                var byAuthor = await GetByAuthorId(video.AuthorId);
                var avatarChanged = false;
                foreach (var r in byAuthor)
                {
                    if (string.IsNullOrWhiteSpace(r.AuthorAvatarUrl))
                    {
                        r.AuthorAvatarUrl = avatarUrl;
                        avatarChanged = true;
                    }
                }
                if (avatarChanged) await _dyCollectVideoRepository.UpdateRangeAsync(byAuthor);
                video.AuthorAvatarUrl = avatarUrl;
            }
            await EnsureAuthorAvatarAsync(video, avatarUrl);

            var refreshed = await GetAuthorProfileDiskAsync(authorId, authorName);
            // 头像/企业认证磁盘不落盘，仍从关注表兜底
            refreshed.Icon = follow?.UperAvatar ?? refreshed.Icon;
            refreshed.Enterprise = follow?.Enterprise ?? refreshed.Enterprise;
            return (refreshed, null);
        }

        /// <summary>
        /// 批量同步库内全部作者的最新资料与头像（逐个隔离异常，不因单个失败中断整批）。
        /// 返回总数、成功数、失败数及逐作者明细。
        /// </summary>
        public async Task<object> SyncAllAuthorProfilesAsync()
        {
            var (authors, _) = await videoStatisticsService.GetAuthorsPagedAsync(1, 1000, null);
            var items = new List<object>();
            var success = 0;
            var failed = 0;
            var authorIndex = 0;

            foreach (var author in authors)
            {
                // 作者之间随机退避，避免连续批量拉 profile 触发风控
                if (authorIndex > 0) await DelayBetweenRequestsAsync(1, 3);
                authorIndex++;

                var authorId = author.UperId;
                var authorName = author.Name;
                try
                {
                    var (_, error) = await SyncAuthorProfileAsync(authorId, authorName);
                    if (!string.IsNullOrWhiteSpace(error))
                    {
                        failed++;
                        items.Add(new { authorId, name = authorName, ok = false, error });
                    }
                    else
                    {
                        success++;
                        items.Add(new { authorId, name = authorName, ok = true, error = (string)null });
                    }
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "批量同步作者资料失败：{Author}", authorName);
                    failed++;
                    items.Add(new { authorId, name = authorName, ok = false, error = ex.Message });
                }
            }

            return new
            {
                total = authors.Count,
                success,
                failed,
                items
            };
        }

        /// <summary>
        /// 确保作者头像已落盘到作者目录「头像.jpg」：DB 已有本地路径直接返回；
        /// 磁盘约定头像存在则回填；都没有时由服务端从 CDN 下载落盘并回填该作者记录。
        /// <paramref name="remoteUrlOverride"/> 为在线同步到的头像地址，优先于 DB 里的远程地址。
        /// 返回本地头像路径；无法获取返回 null。
        /// </summary>
        public async Task<string> EnsureAuthorAvatarAsync(DouyinVideo video, string remoteUrlOverride = null)
        {
            if (video == null) return null;

            if (IsExistingLocalImage(video.AuthorAvatar)) return video.AuthorAvatar;

            var alive = AliveFiles(video);
            var firstFile = alive.FirstOrDefault() ?? video.VideoSavePath;
            var authorDir = ResolveAuthorDir(firstFile);
            if (string.IsNullOrWhiteSpace(authorDir)) return null;

            var localAvatar = Path.Combine(authorDir, "头像.jpg");
            if (IsExistingLocalImage(localAvatar))
            {
                await BackfillAuthorAvatarAsync(video.AuthorId, localAvatar);
                return localAvatar;
            }

            var remoteUrl = !string.IsNullOrWhiteSpace(remoteUrlOverride) ? remoteUrlOverride : video.AuthorAvatarUrl;
            if (string.IsNullOrWhiteSpace(remoteUrl)
                || !Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return null;

            string cookie = string.Empty;
            if (!string.IsNullOrWhiteSpace(video.CookieId))
            {
                var ck = await douyinCookieRepository.GetFirstAsync(x => x.Id == video.CookieId);
                cookie = ck?.Cookies ?? string.Empty;
            }

            try
            {
                Directory.CreateDirectory(authorDir);
                var (success, saved) = await douyinHttpClientService.DownloadAsync(remoteUrl, localAvatar, cookie);
                if (!success || !IsExistingLocalImage(saved)) return null;
                await BackfillAuthorAvatarAsync(video.AuthorId, saved);
                return saved;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "补下载作者头像失败 AuthorId={AuthorId}", video.AuthorId);
                return null;
            }
        }

        /// <summary>把作者目录下的头像路径回填到该作者全部记录。</summary>
        private async Task BackfillAuthorAvatarAsync(string authorId, string localAvatar)
        {
            if (string.IsNullOrWhiteSpace(authorId) || string.IsNullOrWhiteSpace(localAvatar)) return;
            var records = await GetByAuthorId(authorId);
            if (records == null || records.Count == 0) return;
            foreach (var r in records) r.AuthorAvatar = localAvatar;
            await _dyCollectVideoRepository.UpdateRangeAsync(records);
        }

        /// <summary>从在线作者资料提取头像大图地址（大图优先，缩略图兜底）。</summary>
        private static string ExtractAuthorAvatarUrl(Author author)
        {
            if (author == null) return null;
            return author.AvatarLarger?.UrlList?.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u))
                ?? author.AvatarThumb?.UrlList?.FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
        }

        private static bool IsExistingLocalImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png" && ext != ".webp") return false;
            return File.Exists(path);
        }

        /// <summary>
        /// 重新下载选中的视频
        /// </summary>
        /// <param name="dto">重新下载请求DTO（包含待处理视频ID列表）</param>
        /// <returns>是否执行成功（true=流程执行完成，false=无有效数据或执行失败）</returns>
        /// <exception cref="ArgumentNullException">DTO或ID列表为空时抛出</exception>
        /// <exception cref="IOException">文件操作失败时抛出（可根据业务调整处理方式）</exception>
        public async Task<bool> ReDownloadViedoAsync(ReDownViedoDto dto, bool forever = false)
        {
            // 1. 严格参数校验（避免无效流程）
            if (dto == null)
                throw new ArgumentNullException(nameof(dto), "重新下载请求DTO不能为空");
            if (dto.Ids == null || !dto.Ids.Any())
            {
                Serilog.Log.Error("重新下载视频失败：待处理视频ID列表为空");
                return false;
            }

            // 2. 查询有效视频记录（去重+非空校验，避免无效处理）
            var videoIds = dto.Ids.Distinct().ToList(); // 去重，减少数据库查询和操作
            var videos = await _dyCollectVideoRepository.GetByIds(videoIds);
            if (videos == null || !videos.Any())
            {
                Serilog.Log.Information("未查询到有效视频记录：Ids={0}", string.Join(",", videoIds));
                return false;
            }

            // 3. 构建重新下载记录（提前准备数据，避免事务内耗时操作）
            var reDownList = new List<DouyinReDownload>();
            var filePathsToDelete = new List<(string path, bool onlyImgOrMp3)>(); // 收集待删除文件路径，统一处理

            foreach (var video in videos)
            {
                // 跳过无保存路径的视频（避免无效文件操作）
                if (string.IsNullOrWhiteSpace(video.VideoSavePath))
                {
                    Serilog.Log.Information("视频无保存路径，跳过文件删除：VideoId={0}", video.Id);
                    continue;
                }

                // 构建重新下载记录
                reDownList.Add(new DouyinReDownload
                {
                    Id = IdGener.GetLong().ToString(),
                    CreateTime = DateTime.UtcNow, // 统一使用UTC时间，避免时区问题
                    Status = 0, // 0=待下载（建议用枚举替代魔法值）
                    SavePath = video.VideoSavePath,
                    ViedoId = video.AwemeId,
                    CookieId = video.CookieId
                });

                filePathsToDelete.Add((video.VideoSavePath, video.OnlyImgOrOnlyMp3));
            }

            // 无有效重新下载记录时直接返回
            if (!reDownList.Any())
            {
                Serilog.Log.Information("无有效重新下载记录需要创建：VideoIds={0}", string.Join(",", videoIds));
                return false;
            }

            try
            {
                // 4. 数据库操作（事务保证一致性：创建重新下载记录 + 删除原视频记录必须同时成功/失败）
                var transactionResult = await WithVideoMutationLockAsync(() =>
                    _dyCollectVideoRepository.UseTranAsync(async () =>
                    {
                        // 4.1 批量插入重新下载记录（SqlSugar批量插入效率更高）
                        _dyCollectVideoRepository.InsertReDowns(reDownList);
                        // 4.2 批量删除原视频记录并同步扣减统计
                        var actualDeleteIds = videos.Select(v => v.Id).ToList();
                        var deletedCount = await _dyCollectVideoRepository.DeleteByIdsAsync(actualDeleteIds);
                        if (deletedCount != videos.Count)
                            throw new InvalidOperationException($"视频批量删除数量不一致：期望 {videos.Count}，实际 {deletedCount}");
                        await videoStatisticsService.ApplyChangesAsync(videos, Array.Empty<DouyinVideo>());
                        if (!forever)
                        {
                            // Re-download must invalidate category boundaries, otherwise historical
                            // items are invisible to custom folders and get picked up by default collection.
                            var categoryIds = videos.Select(x => x.CateId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                            var accountIds = videos.Where(x => x.ViedoType is VideoTypeEnum.dy_collects or VideoTypeEnum.dy_custom_collect)
                                .Select(x => x.CookieId).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
                            if (accountIds.Count > 0)
                            {
                                var customIds = await sqlSugarClient.Queryable<DouyinCollectCate>()
                                    .Where(x => accountIds.Contains(x.CookieId) && x.CateType == VideoTypeEnum.dy_custom_collect && x.Sync)
                                    .Select(x => x.Id).ToListAsync();
                                categoryIds.AddRange(customIds);
                            }
                            await new DouyinCollectCateRepository(sqlSugarClient).RestartSyncScanAsync(categoryIds.Distinct().ToList());
                        }
                    }, e =>
                    {
                        Serilog.Log.Error(e, "数据库事务执行失败：Ids={0}", string.Join(",", videoIds));
                    }));


                if (!transactionResult)
                {
                    Serilog.Log.Error(
                        "数据库事务失败，取消删除磁盘文件"
                    );

                    return false;
                }
                // 5. 文件删除（非事务操作，失败不回滚数据库，可根据业务调整）
                // 采用异步文件操作，避免同步IO阻塞线程（需.NET 5+支持）
                foreach (var video in filePathsToDelete)
                {
                    try
                    {
                        // 数据库中的路径可能来自升级前的旧配置，删除前必须重新校验。
                        var safePath = UserPathGuard.ValidateFile(video.path, "视频保存路径", mustExist: false);

                        if (File.Exists(safePath))
                        {
                            File.Delete(safePath);
                            Serilog.Log.Information("视频文件删除成功：Path={0}", safePath);

                            if (!video.onlyImgOrMp3)//如果是纯图片或纯音频文件，则不删除所在文件夹
                            {
                                //检查这个路径所在文件夹是否还有其他视频文件，如果没有则删除这个文件夹
                                var dir = Path.GetDirectoryName(safePath);

                                if (!string.IsNullOrWhiteSpace(dir) &&
                                   Directory.Exists(dir) &&
                                   !Directory
                                       .EnumerateFileSystemEntries(dir)
                                       .Any())
                                {
                                    Directory.Delete(
                                        dir,
                                        recursive: false
                                    );
                                }
                            }
                        }
                        else
                        {
                            Serilog.Log.Error("视频文件不存在，跳过删除：Path={0}", video);
                        }
                    }
                    catch (UserPathException ex)
                    {
                        Serilog.Log.Warning("跳过不在授权目录内的视频文件删除：{Reason}", ex.Message);
                    }
                    catch (IOException ex)
                    {
                        Serilog.Log.Error(ex, "视频文件删除失败：Path={0}", video);
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        Serilog.Log.Error(ex, "没有权限删除视频文件：Path={0}", video);
                    }
                }

                //var CookieIds = reDownList.Select(x => x.CookieId).Distinct();
                //foreach (var ck in CookieIds)
                //{
                //    var cookie = douyinCookieRepository.GetById(ck);
                //    if (cookie == null)
                //        continue;
                //    var viedoTypes = videos.Where(x => x.CookieId == ck).Select(x => x.ViedoType).Distinct();

                //    //if (viedoTypes != null && viedoTypes.Any())
                //    //{
                //    //    foreach (VideoTypeEnum item in viedoTypes)
                //    //    {
                //    //        switch (item)
                //    //        {
                //    //            case VideoTypeEnum.dy_favorite:
                //    //                cookie.FavHasSyncd = 0;
                //    //                break;
                //    //            case VideoTypeEnum.dy_collects:
                //    //                cookie.CollHasSyncd = 0;
                //    //                break;
                //    //            case VideoTypeEnum.dy_follows:
                //    //                cookie.UperSyncd = 0;
                //    //                break;
                //    //            case VideoTypeEnum.ImageVideo:
                //    //                break;
                //    //            default:
                //    //                break;
                //    //        }
                //    //    }
                //    //}
                //    await douyinCookieRepository.UpdateAsync(cookie);

                //}
                if (!forever)
                    Serilog.Log.Information("重新下载视频流程执行完成：成功创建{0}条重新下载记录，删除{1}个文件,等待重新下载...", reDownList.Count, filePathsToDelete.Count);
                return true;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "重新下载视频执行失败：Ids={0}", string.Join(",", videoIds));
                return false;
            }
        }



        public async Task<List<DouyinVideoTopDto>> GetLastSyncTop(int top = 5)
        {
            var list = await _dyCollectVideoRepository.GetTopsOrderBySyncTime(top);
            var result = new List<DouyinVideoTopDto>();
            foreach (var v in list)
            {
                var isImage = IsImagePost(v);
                var imageCount = isImage ? Math.Max(RealImageFiles(v).Count, 1) : 0;
                result.Add(new DouyinVideoTopDto
                {
                    Id = v.Id,
                    Title = v.VideoTitle,
                    Time = v.SyncTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    IsImagePost = isImage,
                    ImageCount = imageCount
                });
            }
            return result;
        }
        /// <summary>
        /// 
        /// </summary>
        /// <returns></returns>
        public async Task<List<VideoChartItemDto>> GetChartData(int day = 7)
        {

            var date = DateTime.Now.AddDays(-day);
            var list = await _dyCollectVideoRepository.GetListAsync(x => x.SyncTime > date);

            var resultData = list.GroupBy(x => x.SyncTime.ToString("yyyyMMdd")).Select(g => new VideoChartItemDto
            {
                Date = g.Key,
                Collect = g.Count(x => x.ViedoType == VideoTypeEnum.dy_collects || x.ViedoType == VideoTypeEnum.dy_custom_collect),
                Favorite = g.Count(x => x.ViedoType == VideoTypeEnum.dy_favorite),
                Follow = g.Count(x => x.ViedoType == VideoTypeEnum.dy_follows),
                Graphic = g.Count(x => string.IsNullOrEmpty(x.FileHash)),
                Mix = g.Count(x => x.ViedoType == VideoTypeEnum.dy_mix),
                Series = g.Count(x => x.ViedoType == VideoTypeEnum.dy_series),
            }).OrderBy(x=>x.Date)
              .ToList();
            return resultData;
        }

        /// <summary>
        /// 磁盘与数据库双向对账：
        /// 1) 扫描五分类目录，磁盘有、数据库缺的作品补建记录（漏统）；
        /// 2) 数据库记录对应文件已在磁盘删除的，清理记录（虚高）；部分丢失则修正文件清单与大小；
        /// 3) 最后重建统计，使数据看板与磁盘一致。
        /// </summary>
        public async Task<ReconcileResultDto> ReconcileWithDiskAsync()
        {
            var result = new ReconcileResultDto();
            var cookies = await douyinCookieRepository.GetAllCookiesAsync();

            var groups = new List<DiskInventoryScanner.DiskMediaGroup>();
            foreach (var ck in cookies)
            {
                ScanRoot(ck.Id, ck.SavePath, VideoTypeEnum.dy_collects, groups, result.SkippedFiles);
                ScanRoot(ck.Id, ck.FavSavePath, VideoTypeEnum.dy_favorite, groups, result.SkippedFiles);
                ScanRoot(ck.Id, ck.UpSavePath, VideoTypeEnum.dy_follows, groups, result.SkippedFiles);
                ScanRoot(ck.Id, ck.MixPath, VideoTypeEnum.dy_mix, groups, result.SkippedFiles);
                ScanRoot(ck.Id, ck.SeriesPath, VideoTypeEnum.dy_series, groups, result.SkippedFiles);
            }
            result.TotalDiskFiles = groups.Sum(g => g.Files.Count);

            var existing = await _dyCollectVideoRepository.GetAllAsync();
            var existingById = existing
                .Where(v => !string.IsNullOrWhiteSpace(v.AwemeId))
                .GroupBy(v => v.AwemeId.Trim())
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            // 昵称 → 已有 AuthorId：目录短号/内部 uid 不一致的同一作者，对齐到已有作者账号，避免看板拆成两组
            var nickToAuthorId = existing
                .Where(v => !string.IsNullOrWhiteSpace(v.AuthorId))
                .Select(v => new { Nick = DiskInventoryScanner.SplitAuthorDir(v.Author).Nick, v.AuthorId })
                .Where(x => !string.IsNullOrWhiteSpace(x.Nick))
                .GroupBy(x => x.Nick.Trim(), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().AuthorId, StringComparer.Ordinal);

            var diskByAweme = groups
                .Where(g => !string.IsNullOrWhiteSpace(g.AwemeId))
                .GroupBy(g => g.AwemeId)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            var toInsert = new List<DouyinVideo>();
            var toDelete = new List<DouyinVideo>();
            var toRepair = new List<DouyinVideo>();
            // 本轮已新建但尚未提交的记录也要按 AwemeId 判重：同一作品可能被多个扫描根、
            // 新旧目录或 favorite/uper 双挂载各枚举成一个磁盘组，不登记会在同一轮 InsertRange 出多行。
            var pendingInsertByAweme = new Dictionary<string, DouyinVideo>(StringComparer.Ordinal);

            // 磁盘 → 数据库：缺失作品补建；已存在作品把磁盘新增文件并入清单、移除磁盘已删文件
            foreach (var g in groups)
            {
                var awemeKey = string.IsNullOrWhiteSpace(g.AwemeId) ? null : g.AwemeId.Trim();
                DouyinVideo rec = null;
                var isPendingInsert = false;
                if (awemeKey != null)
                {
                    if (pendingInsertByAweme.TryGetValue(awemeKey, out var pendingRec))
                    {
                        rec = pendingRec;
                        isPendingInsert = true;
                    }
                    else
                    {
                        existingById.TryGetValue(awemeKey, out rec);
                    }
                }

                if (rec != null)
                {
                    var changed = ApplyDiskGroupToRecord(rec, g);
                    // 待插入对象还没有主键行，不能进 Update 列表；其合并结果保留在内存，随 Insert 一起落库。
                    if (changed && !isPendingInsert && !toRepair.Contains(rec))
                        toRepair.Add(rec);
                    continue;
                }

                var resolveAccount = nickToAuthorId.TryGetValue(g.AuthorNick ?? "", out var existId) ? existId : g.AuthorAccount;
                var video = new DouyinVideo
                {
                    Id = IdGener.GetLong().ToString(),
                    AwemeId = g.AwemeId,
                    Author = g.AuthorNick,
                    AuthorId = resolveAccount,
                    DyUserId = resolveAccount,
                    AuthorAvatar = g.AuthorAvatarPath,
                    CookieId = g.CookieId,
                    ViedoType = g.Type,
                    VideoTitle = g.Title ?? (g.CreateTime == DateTime.MinValue
                        ? g.AuthorNick
                        : $"{g.AuthorNick}-{g.CreateTime:yyyy-MM-dd}"),
                    VideoSavePath = PickPrimaryFile(g.Files),
                    SavedFiles = JsonConvert.SerializeObject(g.Files),
                    FileSize = g.TotalSize,
                    OnlyImgOrOnlyMp3 = g.IsImagePost,
                    IsMergeVideo = 0,
                    CreateTime = g.CreateTime,
                    SyncTime = DateTime.Now,
                    FileHash = null,
                    VideoUrl = null,
                    Tag1 = null,
                };
                toInsert.Add(video);
                if (awemeKey != null)
                    pendingInsertByAweme[awemeKey] = video;
            }

            // 数据库 → 磁盘：记录对应磁盘组已不存在的清理；仍有残留文件的修正清单
            foreach (var v in existing)
            {
                var key = string.IsNullOrWhiteSpace(v.AwemeId) ? "" : v.AwemeId.Trim();
                if (diskByAweme.ContainsKey(key)) continue;

                var alive = AliveFiles(v);
                if (alive.Count == 0)
                {
                    toDelete.Add(v);
                    continue;
                }

                var saved = ParseSavedFiles(v);
                if (saved.Count != alive.Count || saved.Any(s => !alive.Contains(s)))
                {
                    v.VideoSavePath = alive[0];
                    v.SavedFiles = JsonConvert.SerializeObject(alive);
                    v.FileSize = alive.Sum(p => File.Exists(p) ? new FileInfo(p).Length : 0);
                    toRepair.Add(v);
                }
            }

            // 同一昵称存在多个账号标识（短号/内部 uid）时，对齐到出现次数最多的 AuthorId，避免看板拆成两组
            var existingAlive = existing.Where(v => !toDelete.Contains(v)).ToList();
            foreach (var ag in existingAlive
                .Where(v => !string.IsNullOrWhiteSpace(v.Author))
                .GroupBy(v => DiskInventoryScanner.SplitAuthorDir(v.Author).Nick.Trim(), StringComparer.Ordinal))
            {
                var byId = ag.Where(v => !string.IsNullOrWhiteSpace(v.AuthorId))
                    .GroupBy(v => v.AuthorId, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .ToList();
                if (byId.Count <= 1) continue;
                var mainId = byId[0].Key;
                foreach (var v in ag.Where(x => x.AuthorId != mainId))
                {
                    v.AuthorId = mainId;
                    v.DyUserId = mainId;
                    if (!toRepair.Contains(v)) toRepair.Add(v);
                }
            }

            await WithVideoMutationLockAsync(async () =>
                await _dyCollectVideoRepository.UseTranAsync(async () =>
                {
                    // 锁内复查：磁盘扫描与文件 IO 都在锁外执行，期间在线同步/强制重新下载可能已经
                    // 写入同一作品。若仍按旧快照盲插会产生同业务键双行；命中已存在则放弃补插，
                    // 磁盘文件不会丢，下一轮对账会把它们并入已存在记录的清单。
                    if (toInsert.Count > 0)
                    {
                        var candidateAwemeIds = toInsert
                            .Select(v => v.AwemeId)
                            .Where(id => !string.IsNullOrWhiteSpace(id))
                            .Select(id => id.Trim())
                            .Distinct(StringComparer.Ordinal)
                            .ToList();

                        if (candidateAwemeIds.Count > 0)
                        {
                            var racedRecords = await _dyCollectVideoRepository
                                .Query(x => candidateAwemeIds.Contains(x.AwemeId))
                                .ToListAsync();
                            var racedAwemeIds = racedRecords
                                .Select(v => v.AwemeId?.Trim())
                                .Where(id => !string.IsNullOrEmpty(id))
                                .ToHashSet(StringComparer.Ordinal);

                            var skippedInserts = toInsert
                                .Where(v => v.AwemeId != null && racedAwemeIds.Contains(v.AwemeId.Trim()))
                                .ToList();
                            if (skippedInserts.Count > 0)
                            {
                                Log.Warning(
                                    "磁盘对账写库前复查发现 {Count} 条补建记录已被在线链路写入，跳过插入以免重复：{AwemeIds}",
                                    skippedInserts.Count,
                                    string.Join(",", skippedInserts.Select(v => v.AwemeId).Distinct()));
                                toInsert = toInsert.Except(skippedInserts).ToList();
                            }
                        }
                    }

                    if (toInsert.Count > 0) await _dyCollectVideoRepository.InsertRangeAsync(toInsert);
                    // 同一持久化记录可能被多个磁盘组命中，按主键去重后再批量更新。
                    if (toRepair.Count > 0)
                    {
                        var distinctRepair = toRepair
                            .GroupBy(v => v.Id)
                            .Select(g => g.First())
                            .ToList();
                        await _dyCollectVideoRepository.UpdateRangeAsync(distinctRepair);
                    }
                    if (toDelete.Count > 0) await _dyCollectVideoRepository.DeleteByIdsAsync(toDelete.Select(x => x.Id).Cast<object>());
                }, ex => Log.Error(ex, "磁盘对账写库失败")));

            result.AddedGroups = toInsert.Count;
            result.RemovedRecords = toDelete.Count;
            result.RepairedRecords = toRepair.Count;

            // 重建统计，保证看板与磁盘对齐
            await videoStatisticsService.RebuildAsync();

            var after = await _dyCollectVideoRepository.GetAllAsync();
            result.TotalRecords = after.Count;
            result.TypeCounts = after
                .GroupBy(x => x.ViedoType.GetDesc())
                .ToDictionary(g => g.Key, g => (long)g.Count());

            Log.Information("磁盘对账完成：补建 {Added} 条，清理 {Removed} 条，修正 {Repaired} 条，现存 {Total} 条，磁盘文件 {Files} 个",
                result.AddedGroups, result.RemovedRecords, result.RepairedRecords, result.TotalRecords, result.TotalDiskFiles);

            return result;
        }

        private static void ScanRoot(string cookieId, string path, VideoTypeEnum type,
            List<DiskInventoryScanner.DiskMediaGroup> groups, List<string> skipped)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            groups.AddRange(DiskInventoryScanner.ScanRoot(path, type, cookieId, skipped));
        }

        /// <summary>
        /// 把一个磁盘扫描组的存活文件与作者信息合并进记录（已持久化或本轮待插入均可）。
        /// 主路径 + 清单 + 磁盘组统一做存在性与同源挂载别名去重，避免 favorite/uper 双 bind
        /// 把同一批文件重复并入 SavedFiles、FileSize 与图文张数翻倍。返回是否发生变化。
        /// </summary>
        private static bool ApplyDiskGroupToRecord(DouyinVideo rec, DiskInventoryScanner.DiskMediaGroup g)
        {
            var saved = ParseSavedFiles(rec);

            var candidates = new List<string>(saved);
            if (!string.IsNullOrWhiteSpace(rec.VideoSavePath))
                candidates.Add(rec.VideoSavePath);
            if (g.Files != null)
                candidates.AddRange(g.Files);

            var aliveList = DistinctExistingFiles(candidates)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();

            var savedCanonical = new HashSet<string>(
                saved.Where(File.Exists).Select(CanonicalFileKey),
                StringComparer.OrdinalIgnoreCase);
            var aliveCanonical = new HashSet<string>(
                aliveList.Select(CanonicalFileKey),
                StringComparer.OrdinalIgnoreCase);

            var changed = aliveList.Count != saved.Count
                || saved.Any(s => !File.Exists(s))
                || !aliveCanonical.SetEquals(savedCanonical)
                || rec.OnlyImgOrOnlyMp3 != g.IsImagePost;

            // 作者名只存昵称，账号单独存 AuthorId；整串「昵称@账号」拆分修正
            var (dirNick, dirAccount) = DiskInventoryScanner.SplitAuthorDir(rec.Author);
            if (rec.Author?.Contains('@') == true)
            {
                rec.Author = string.IsNullOrWhiteSpace(dirNick) ? g.AuthorNick : dirNick;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(rec.AuthorId))
            {
                rec.AuthorId = string.IsNullOrWhiteSpace(dirAccount) ? g.AuthorAccount : dirAccount;
                rec.DyUserId = rec.AuthorId;
                changed = true;
            }
            if (string.IsNullOrWhiteSpace(rec.AuthorAvatar) && !string.IsNullOrWhiteSpace(g.AuthorAvatarPath))
            {
                rec.AuthorAvatar = g.AuthorAvatarPath;
                changed = true;
            }

            if (changed)
            {
                rec.VideoSavePath = PickPrimaryFile(aliveList);
                rec.SavedFiles = JsonConvert.SerializeObject(aliveList);
                rec.FileSize = aliveList.Sum(p => File.Exists(p) ? new FileInfo(p).Length : 0);
                rec.OnlyImgOrOnlyMp3 = g.IsImagePost;
            }

            return changed;
        }

        private static List<string> ParseSavedFiles(DouyinVideo v)
        {
            if (string.IsNullOrWhiteSpace(v.SavedFiles)) return new List<string>();
            try { return JsonConvert.DeserializeObject<List<string>>(v.SavedFiles) ?? new List<string>(); }
            catch { return new List<string>(); }
        }

        /// <summary>
        /// 存储挂载别名表（进程内缓存）：生产 /app/favorite 与 /app/uper 是同一宿主目录的两个 bind，
        /// 仅按路径字符串去重会把同一物理文件算成两份。挂载关系运行期不变，无需每次读 /proc/mountinfo。
        /// </summary>
        private static readonly Lazy<StorageAliasMap> StorageAliases = new(() =>
        {
            try { return StorageAliasMap.FromProc(); }
            catch (Exception ex)
            {
                Log.Warning(ex, "初始化存储挂载别名表失败，按无别名处理");
                return StorageAliasMap.Empty;
            }
        });

        /// <summary>
        /// 计算文件的物理身份键：绝对路径规范化 + favorite/uper 等同源挂载前缀归一。
        /// 仅用于内存去重/比较；无法规范化时退化为反斜杠归一后的原串。
        /// </summary>
        private static string CanonicalFileKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try
            {
                return StorageAliases.Value.ToCanonical(Path.GetFullPath(path));
            }
            catch
            {
                return path.Replace('\\', '/');
            }
        }

        /// <summary>
        /// 过滤出磁盘上真实存在的文件，并按“同一物理文件”去重（同源挂载别名、斜杠/相对路径差异）。
        /// 保留首次出现的稳定顺序（调用方按主路径优先、清单顺序传入），返回规范化后的可访问路径。
        /// </summary>
        private static List<string> DistinctExistingFiles(IEnumerable<string> files)
        {
            var result = new List<string>();
            if (files == null) return result;

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in files)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;

                var key = CanonicalFileKey(raw);
                var accessPath = !string.IsNullOrEmpty(key) ? key : raw;
                if (!File.Exists(accessPath)) continue;
                if (seen.Add(key)) result.Add(accessPath);
            }
            return result;
        }

        private static List<string> AliveFiles(DouyinVideo v)
        {
            // 主路径优先，其次 SavedFiles 清单；DistinctExistingFiles 统一做存在性与同源别名去重。
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(v.VideoSavePath))
                candidates.Add(v.VideoSavePath);
            candidates.AddRange(ParseSavedFiles(v));
            return DistinctExistingFiles(candidates);
        }

        /// <summary>
        /// 把作品存活文件按发布年份归档到「作者目录/年份」子目录；文件名不变，两侧副本（favorite/uper）各自归档。
        /// 已是目标年份则跳过；目标同名已存在则跳过且不覆盖。回写记录的主路径与 SavedFiles。返回实际移动文件数。
        /// </summary>
        private int RelocateFilesByYear(DouyinVideo v, DateTime dt)
        {
            if (v == null || dt.Year < 1970 || dt.Year > 2100) return 0;
            var alive = AliveFiles(v);
            if (alive.Count == 0) return 0;

            var year = dt.Year.ToString("0000");
            var newPaths = new List<string>();
            var moved = 0;

            foreach (var src in alive)
            {
                try
                {
                    var authorDir = ResolveAuthorDir(src);
                    if (string.IsNullOrWhiteSpace(authorDir)) { newPaths.Add(src); continue; }
                    var targetDir = Path.Combine(authorDir, year);
                    var srcDir = Path.GetDirectoryName(src);
                    var fileName = Path.GetFileName(src);

                    if (string.Equals(srcDir, targetDir, StringComparison.OrdinalIgnoreCase))
                    {
                        newPaths.Add(src);
                        continue;
                    }

                    Directory.CreateDirectory(targetDir);
                    var dst = Path.Combine(targetDir, fileName);
                    if (File.Exists(dst))
                    {
                        // 同名冲突：不覆盖，保留源文件并记录原路径
                        Log.Warning("按年份归档冲突，目标已存在，跳过移动: {Src} -> {Dst}", src, dst);
                        newPaths.Add(src);
                        continue;
                    }

                    File.Move(src, dst);
                    moved++;
                    newPaths.Add(dst);
                }
                catch (Exception ex)
                {
                    Log.Error(ex, "按年份归档文件失败: {Path}", src);
                    newPaths.Add(src);
                }
            }

            v.VideoSavePath = PickPrimaryFile(newPaths);
            v.SavedFiles = JsonConvert.SerializeObject(newPaths);
            return moved;
        }

        private static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".webp" };

        private static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp4", ".mov", ".webm", ".m4v" };

        private static bool IsImageFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path);
            if (ImageExts.Contains(ext)) return true;
            // 无扩展名的旧残留文件：按文件头魔数兜底识别，避免图文图片被漏判
            return string.IsNullOrEmpty(ext) && File.Exists(path)
                && MediaFormatDetector.DetectImageMagic(path) != null;
        }

        private static bool IsVideoFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(path);
            if (VideoExts.Contains(ext)) return true;
            // 无扩展名的旧残留文件：按文件头魔数兜底识别（图文 Live 动图 mp4 等）
            return string.IsNullOrEmpty(ext) && File.Exists(path)
                && MediaFormatDetector.DetectVideoExt(path) != null;
        }

        /// <summary>#33 兜底抽帧生成的封面海报（&lt;stem&gt;-poster.jpg），属派生封面，不计入图文原图。</summary>
        private static bool IsPosterFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var stem = Path.GetFileNameWithoutExtension(path);
            return stem.EndsWith("-poster", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>存活的主视频文件（图文 Live 动图亦属视频，图文判定由真实图片主导，互不冲突）。</summary>
        private static List<string> VideoFiles(DouyinVideo v)
            => AliveFiles(v).Where(IsVideoFile).ToList();

        private static readonly HashSet<string> AudioExts = new(StringComparer.OrdinalIgnoreCase)
        { ".mp3", ".m4a", ".aac" };

        private static bool IsAudioFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            return AudioExts.Contains(Path.GetExtension(path));
        }

        /// <summary>
        /// 图文背景音乐：优先取清单内存活音频（下载时与图片同基名落盘并写入 SavedFiles）；
        /// 磁盘对账重建导致清单不含音频时，回退到主图所在目录按作品基名匹配。
        /// </summary>
        public string GetAudioFile(DouyinVideo v)
        {
            if (v == null) return null;

            var fromList = AliveFiles(v).FirstOrDefault(IsAudioFile);
            if (fromList != null) return fromList;

            var primary = v.VideoSavePath;
            if (string.IsNullOrWhiteSpace(primary)) return null;
            var dir = Path.GetDirectoryName(primary);
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;

            var primaryStem = StripTrailingIndexSuffix(Path.GetFileNameWithoutExtension(primary));
            List<string> audios;
            try { audios = Directory.EnumerateFiles(dir).Where(IsAudioFile).ToList(); }
            catch { return null; }
            if (audios.Count == 0) return null;

            return audios.FirstOrDefault(a =>
                       string.Equals(StripTrailingIndexSuffix(Path.GetFileNameWithoutExtension(a)),
                                     primaryStem, StringComparison.OrdinalIgnoreCase))
                   ?? audios[0];
        }

        /// <summary>去掉多图文件名末尾的 _001 / _1 序号，得到作品基名。</summary>
        private static string StripTrailingIndexSuffix(string stem)
        {
            if (string.IsNullOrWhiteSpace(stem)) return stem;
            var m = System.Text.RegularExpressions.Regex.Match(stem, @"^(?<base>.+?)[#_]\d{1,4}$");
            return m.Success ? m.Groups["base"].Value : stem;
        }

        /// <summary>图文原图：存活图片中排除 poster 派生封面。</summary>
        private static List<string> RealImageFiles(DouyinVideo v)
            => AliveFiles(v).Where(IsImageFile).Where(f => !IsPosterFile(f)).ToList();

        /// <summary>存活文件中只保留图片（排除图文动态小视频 mp4 等），顺序稳定。</summary>
        private static List<string> ImageFiles(DouyinVideo v) => RealImageFiles(v);

        /// <summary>
        /// 判定是否图文作品：存在真实图片即图文（图文 Live 动图 mp4 不影响）；
        /// 只有视频（poster 封面不算图片）则为视频；盘上无存活文件时回退旧标记。
        /// </summary>
        private static bool IsImagePost(DouyinVideo v)
        {
            if (AliveFiles(v).Count == 0) return v.OnlyImgOrOnlyMp3;
            return RealImageFiles(v).Count > 0;
        }

        /// <summary>挑选主路径：图文优先真实原图（排除 poster 封面），视频优先主 mp4，避免海报图被当成主文件。</summary>
        private static string PickPrimaryFile(List<string> alive)
        {
            if (alive == null || alive.Count == 0) return null;
            var image = alive.FirstOrDefault(f => IsImageFile(f) && !IsPosterFile(f));
            if (image != null) return image;
            var video = alive.FirstOrDefault(IsVideoFile);
            return video ?? alive[0];
        }

        /// <summary>解析实际可播放的视频文件：主路径为图片/poster 时从清单兜底找主视频；纯图文无视频时返回 null，不再把图片当视频流。</summary>
        public string ResolvePlayablePath(DouyinVideo v)
        {
            if (v == null) return null;
            if (!string.IsNullOrWhiteSpace(v.VideoSavePath)
                && File.Exists(v.VideoSavePath) && IsVideoFile(v.VideoSavePath))
                return v.VideoSavePath;
            return VideoFiles(v).FirstOrDefault();
        }

        /// <summary>
        /// 删除无效记录（记录存在，用户手动把目录下的视频删了的情况，视频记录依然存在）
        /// </summary>
        /// <returns></returns>
        public async Task<List<DeleteInvalidVideoDto>> DeleteInvalidVideo()
        {
            var videos = await _dyCollectVideoRepository.GetAllAsync();
            List<DeleteInvalidVideoDto> vList = new List<DeleteInvalidVideoDto>();

            List<string> douyinVideoIds = new List<string>();
            List<DouyinVideo> videosToDelete = new List<DouyinVideo>();
            foreach (var v in videos)
            {
                if (!File.Exists(v.VideoSavePath))
                {
                    douyinVideoIds.Add(v.Id);
                    videosToDelete.Add(v);
                    vList.Add(new DeleteInvalidVideoDto { AwId = v.AwemeId, Title = v.VideoTitle, Path = v.VideoSavePath });
                }
            }

            if (douyinVideoIds.Any())
            {
                await WithVideoMutationLockAsync(() =>
                    _dyCollectVideoRepository.UseTranAsync(async () =>
                    {
                        var deletedCount = await _dyCollectVideoRepository.DeleteByIdsAsync(douyinVideoIds);
                        if (deletedCount != videosToDelete.Count)
                            throw new InvalidOperationException($"无效视频删除数量不一致：期望 {videosToDelete.Count}，实际 {deletedCount}");
                        await videoStatisticsService.ApplyChangesAsync(videosToDelete, Array.Empty<DouyinVideo>());
                    }, ex => Log.Error(ex, "删除无效视频及更新统计失败，数量={Count}", videosToDelete.Count)));
            }

            return vList;
        }

        /// <summary>
        /// 根据博主ID获取视频列表
        /// </summary>
        /// <param name="uperUid"></param>
        /// <returns></returns>
        internal async Task<List<DouyinVideo>> GetByAuthorId(string uperUid)
        {
            return await _dyCollectVideoRepository.GetListAsync(x => x.DyUserId == uperUid);
        }


        internal async Task<int> AddDeleteVideo(List<DouyinVideo> videos)
        {
            var deletes = videos.Select(video => new DouyinVideoDelete
            {
                ViedoId = video.AwemeId,
                VideoTitle = video.VideoTitle,
                VideoSavePath = video.VideoSavePath,
                Id = IdGener.GetLong().ToString(),
                DeleteTime = DateTime.Now
            })?.ToList();

            return await sqlSugarClient.Insertable<DouyinVideoDelete>(deletes).ExecuteCommandAsync();
        }

        /// <summary>
        /// 彻底删除视频
        /// </summary>
        /// <param name="Ids"></param>
        /// <returns></returns>
        public async Task<bool> RealDeleteVideos(List<string> Ids)
        {
            if (Ids == null || !Ids.Any())
                return false;
            var videos = await _dyCollectVideoRepository.GetListAsync(x => Ids.Contains(x.Id));

            if (videos != null && videos.Count > 0)
            {
                if (videos.Count <= 30)
                {
                    var result = await ReDownloadViedoAsync(new ReDownViedoDto { Ids = videos.Select(x => x.Id)?.ToList() }, true);
                    if (result)
                    {
                        //加入删除逻辑
                        var deletes = await AddDeleteVideo(videos);
                        Serilog.Log.Information($"批量永久删除博主{videos.FirstOrDefault()?.Author}，共{deletes}条记录");
                        return true;
                    }
                    else
                    {
                        Serilog.Log.Error($"批量删除{videos.FirstOrDefault()?.Author}视频失败");
                        return false;
                    }
                }
                else
                {
                    Task.Run(async () =>
                    {
                        var result = await ReDownloadViedoAsync(new ReDownViedoDto { Ids = videos.Select(x => x.Id)?.ToList() }, true);
                        if (result)
                        {
                            //加入删除逻辑
                            var deletes = await AddDeleteVideo(videos);
                            Serilog.Log.Information($"批量永久删除博主{videos.FirstOrDefault()?.Author}，{deletes}条记录");
                        }
                        else
                        {
                            Serilog.Log.Error($"批量删除{videos.FirstOrDefault()?.Author}视频失败");
                        }
                    });
                    return true;
                }
            }
            else
            {
                Serilog.Log.Error($"没有查询到可删除的视频");
                return false;
            }

        }

        /// <summary>
        /// 
        /// </summary>
        /// <returns></returns>
        public async Task<bool> HandOldFolderVideos()
        {
            var list = await _dyCollectVideoRepository.GetListAsync(x => x.ViedoType == VideoTypeEnum.dy_favorite || x.ViedoType == VideoTypeEnum.dy_collects);
            var moves = new Dictionary<string, string>(WorkFileInventory.PathComparer);
            try
            {
                foreach (var video in list)
                {
                    if (string.IsNullOrWhiteSpace(video.VideoSavePath) || string.IsNullOrWhiteSpace(video.Tag1) || string.IsNullOrWhiteSpace(video.Author)) continue;
                    var oldPath = UserPathGuard.ValidateFile(video.VideoSavePath, "Video path", false);
                    var source = Path.GetDirectoryName(oldPath);
                    if (moves.ContainsKey(source)) continue;
                    var category = Directory.GetParent(source);
                    if (category == null || category.Name != video.Tag1 || !Directory.Exists(source)) continue;
                    var author = DouyinFileNameHelper.SanitizeLinuxFileName(video.Author, "", true);
                    if (string.IsNullOrWhiteSpace(author)) continue;
                    var target = UserPathGuard.ValidateDirectory(Path.Combine(category.Parent.FullName, author, Path.GetFileName(source)), "Target directory", false);
                    if (WorkFileInventory.PathComparer.Equals(source, target) || Directory.Exists(target)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(target));
                    Directory.Move(source, target);
                    moves.Add(source, target);
                }
                // A moved directory may be referenced by several records: update every one of them.
                foreach (var video in list)
                {
                    string Map(string path)
                    {
                        if (string.IsNullOrWhiteSpace(path)) return path;
                        var full = Path.GetFullPath(path);
                        foreach (var move in moves)
                            if (UserPathGuard.IsUnder(full, move.Key))
                                return Path.Combine(move.Value, Path.GetRelativePath(move.Key, full));
                        return path;
                    }
                    var changed = Map(video.VideoSavePath) != video.VideoSavePath;
                    video.VideoSavePath = Map(video.VideoSavePath);
                    video.VideoCoverSavePath = Map(video.VideoCoverSavePath);
                    if (!string.IsNullOrWhiteSpace(video.SavedFiles))
                        video.SavedFiles = Newtonsoft.Json.JsonConvert.SerializeObject(Newtonsoft.Json.JsonConvert.DeserializeObject<List<string>>(video.SavedFiles).Select(Map));
                    if (!string.IsNullOrWhiteSpace(video.DynamicVideos))
                    {
                        var clips = Newtonsoft.Json.JsonConvert.DeserializeObject<List<DouyinMergeVideoDto>>(video.DynamicVideos);
                        foreach (var clip in clips) clip.Path = Map(clip.Path);
                        video.DynamicVideos = Newtonsoft.Json.JsonConvert.SerializeObject(clips);
                    }
                    if (changed) WorkFileInventory.Refresh(video);
                }
                if (!list.Any() || await BatchInsertOrUpdate(list)) return true;
            }
            catch (Exception ex) { Log.Error(ex, "Old-folder migration failed"); }
            foreach (var move in moves.Reverse())
            {
                try { if (!Directory.Exists(move.Key) && Directory.Exists(move.Value)) Directory.Move(move.Value, move.Key); }
                catch (Exception ex) { Log.Error(ex, "Failed to restore directory {Source}", move.Key); }
            }
            return false;
        }

        private static DouyinVideo CloneStatisticFields(DouyinVideo video)
        {
            return new DouyinVideo
            {
                Id = video.Id,
                AuthorId = video.AuthorId,
                Author = video.Author,
                AuthorAvatarUrl = video.AuthorAvatarUrl,
                Tag1 = video.Tag1,
                ViedoType = video.ViedoType,
                IsMergeVideo = video.IsMergeVideo,
                FileSize = video.FileSize
            };
        }

        /// <summary>
        /// 视频记录的完整业务身份：同一作品在同一授权账号、同一同步类型、同一自定义收藏夹/合集下
        /// 只允许一条。喜欢(1)/关注(3)以及不同 Cate 的多行是合法模型，不能并入此键。
        /// </summary>
        private static string VideoBusinessKey(DouyinVideo v) =>
            string.Join("|",
                (v.AwemeId ?? string.Empty).Trim(),
                v.CookieId ?? string.Empty,
                ((int)v.ViedoType).ToString(),
                v.CateId ?? string.Empty,
                v.CateXId ?? string.Empty);

        /// <summary>枚举一条记录引用的全部媒体路径（主路径 + SavedFiles 清单）。</summary>
        private static IEnumerable<string> EnumerateFileReferences(DouyinVideo v)
        {
            if (!string.IsNullOrWhiteSpace(v.VideoSavePath))
                yield return v.VideoSavePath;
            foreach (var file in ParseSavedFiles(v))
                yield return file;
        }

        private static long SnowflakeIdOrZero(string id) =>
            long.TryParse(id, out var value) ? value : 0;

        /// <summary>
        /// 计算可安全删除的同业务键冗余记录 Id。
        /// 选主顺序：文件清单条数 → 文件总大小 → 同步时间 → 雪花 Id（越大越新）。
        /// 仅当冗余行引用的“仍存活文件”都能在主行按物理身份（含 favorite/uper 同源别名）找到时才删除；
        /// 若冗余行还持有主行没有的存活文件（常见于新旧目录各存一份物理副本），跳过自动删除并告警，
        /// 避免删掉唯一文件引用；这类组交给磁盘对账合并清单或一次性迁移脚本处理。
        /// </summary>
        private static HashSet<string> BuildSafeDuplicateDeleteIds(List<DouyinVideo> existingVideos)
        {
            var idsToDelete = new HashSet<string>(StringComparer.Ordinal);
            if (existingVideos == null || existingVideos.Count <= 1)
                return idsToDelete;

            foreach (var group in existingVideos
                .Where(v => !string.IsNullOrWhiteSpace(v.AwemeId))
                .GroupBy(VideoBusinessKey, StringComparer.Ordinal))
            {
                if (group.Count() <= 1)
                    continue;

                var ordered = group
                    .OrderByDescending(v => ParseSavedFiles(v).Count)
                    .ThenByDescending(v => v.FileSize)
                    .ThenByDescending(v => v.SyncTime)
                    .ThenByDescending(v => SnowflakeIdOrZero(v.Id))
                    .ToList();
                var primary = ordered[0];

                var primaryFileKeys = new HashSet<string>(
                    EnumerateFileReferences(primary)
                        .Where(File.Exists)
                        .Select(CanonicalFileKey),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var duplicate in ordered.Skip(1))
                {
                    var hasUnhandledAliveFile = EnumerateFileReferences(duplicate)
                        .Where(File.Exists)
                        .Any(path => !primaryFileKeys.Contains(CanonicalFileKey(path)));

                    if (hasUnhandledAliveFile)
                    {
                        Log.Warning(
                            "同业务键重复记录含主行未覆盖的存活文件，跳过自动删除：AwemeId={AwemeId}, KeepId={KeepId}, DupId={DupId}",
                            primary.AwemeId, primary.Id, duplicate.Id);
                        continue;
                    }

                    idsToDelete.Add(duplicate.Id);
                }
            }

            return idsToDelete;
        }

        /// <summary>
        /// 启动回填后台任务；若已有任务在运行则拒绝。立即返回，不阻塞当前请求。
        /// </summary>
        public Task<(bool Started, string Message, BackfillProgressDto Progress)> StartBackfillAsync(bool dryRun)
        {
            lock (BackfillLock)
            {
                if (_backfillState.Running)
                {
                    return Task.FromResult((false, "回填任务正在进行中，请等待完成。", SnapshotBackfill()));
                }
                _backfillState = new BackfillProgressDto
                {
                    Running = true,
                    DryRun = dryRun,
                    Phase = "初始化",
                    StartedAt = DateTime.Now,
                };
            }
            // 后台执行：在新 DI 作用域内取服务，避免持有已释放的请求 scope。
            _ = Task.Run(async () => await RunBackfillInBackgroundAsync(dryRun));
            return Task.FromResult((true, "回填任务已开始。", SnapshotBackfill()));
        }

        /// <summary>读取当前回填进度快照。</summary>
        public BackfillProgressDto GetBackfillProgress() => SnapshotBackfill();

        private static BackfillProgressDto SnapshotBackfill()
        {
            lock (BackfillLock)
            {
                return new BackfillProgressDto
                {
                    Running = _backfillState.Running,
                    DryRun = _backfillState.DryRun,
                    Phase = _backfillState.Phase,
                    Done = _backfillState.Done,
                    Total = _backfillState.Total,
                    Message = _backfillState.Message,
                    Result = _backfillState.Result,
                    Error = _backfillState.Error,
                    StartedAt = _backfillState.StartedAt,
                    FinishedAt = _backfillState.FinishedAt,
                };
            }
        }

        private static void SetBackfillPhase(string phase, int? done = null, int? total = null, string message = null)
        {
            lock (BackfillLock)
            {
                _backfillState.Phase = phase;
                if (done.HasValue) _backfillState.Done = done.Value;
                if (total.HasValue) _backfillState.Total = total.Value;
                if (message != null) _backfillState.Message = message;
            }
        }

        private async Task RunBackfillInBackgroundAsync(bool dryRun)
        {
            try
            {
                // 优先用根容器新建独立 scope；RootServices 未挂载时退回注入 provider（兜底）。
                var root = RootServices ?? serviceProvider;
                using var scope = root.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<DouyinVideoService>();
                var result = await svc.BackfillReleaseTimeAsync(dryRun);
                lock (BackfillLock)
                {
                    _backfillState.Running = false;
                    _backfillState.Phase = "已完成";
                    _backfillState.Result = result;
                    _backfillState.FinishedAt = DateTime.Now;
                    _backfillState.Message = result.Messages?.LastOrDefault();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "后台回填任务失败");
                lock (BackfillLock)
                {
                    _backfillState.Running = false;
                    _backfillState.Phase = "失败";
                    _backfillState.Error = ex.Message;
                    _backfillState.FinishedAt = DateTime.Now;
                }
            }
        }

        /// <summary>
        /// 回填历史假发布时间：从喜欢/作者主页接口取作品真实 create_time，回写数据库与本地文件元数据（不重编码）。
        /// dryRun=true 时只统计命中情况，不写库、不改文件。
        /// </summary>
        public async Task<BackfillTimeResultDto> BackfillReleaseTimeAsync(bool dryRun)
        {
            var result = new BackfillTimeResultDto { DryRun = dryRun };
            SetBackfillPhase("拉取登录账号喜欢作品", 0, 0);
            var cookies = await douyinCookieRepository.GetAllCookiesAsync();
            if (cookies == null || cookies.Count == 0)
            {
                result.Messages.Add("未配置登录 Cookie，无法拉取作品发布时间。");
                return result;
            }

            // awemeId -> 真实发布时间（Unix 秒），跨 cookie/作者合并
            var timeByAweme = new Dictionary<string, long>(StringComparer.Ordinal);

            // 喜欢侧：分页拉当前登录账号的喜欢作品
            foreach (var ck in cookies)
            {
                var fav = await FetchFavoriteTimeMapAsync(ck);
                foreach (var kv in fav)
                {
                    if (!timeByAweme.ContainsKey(kv.Key)) timeByAweme[kv.Key] = kv.Value;
                }
                result.FavoriteFetched += fav.Count;
            }

            var all = await _dyCollectVideoRepository.GetAllAsync();
            var fake = all.Where(v => IsFakeReleaseTime(v.CreateTime)).ToList();
            result.FakeTimeScanned = fake.Count;
            SetBackfillPhase("扫描假时间记录", 0, fake.Count);

            // 作者主页侧：对假时间记录里的作者逐个解析 sec_uid（本地关注表优先，作品详情 detail 反查兜底），拉主页作品。
            // 喜欢侧与关注侧作者都纳入：喜欢作品若作者恰在关注列表，本地已有 sec_uid 可直接补拉。
            var followAuthors = fake
                .Where(v => !string.IsNullOrWhiteSpace(v.AuthorId))
                .GroupBy(x => x.AuthorId)
                .Select(g => new
                {
                    CookieId = g.Select(x => x.CookieId).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c)),
                    AuthorId = g.Key,
                    AwemeId = g.Select(x => x.AwemeId).FirstOrDefault(a => !string.IsNullOrWhiteSpace(a)),
                })
                .ToList();
            var unresolvedAuthors = 0;
            var authorIndex = 0;
            var secUidCache = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var fa in followAuthors)
            {
                // 作者之间随机退避，避免连续拉多个博主主页触发风控
                if (authorIndex > 0) await DelayBetweenRequestsAsync(1, 3);
                authorIndex++;
                SetBackfillPhase("补拉作者主页作品", authorIndex, followAuthors.Count);

                var ck = cookies.FirstOrDefault(c => c.Id == fa.CookieId) ?? cookies.First();
                if (ck == null) continue;

                string secUid = null;
                var local = await douyinFollowService.GetByAuthorId(fa.AuthorId);
                if (local != null && !string.IsNullOrWhiteSpace(local.SecUid))
                {
                    secUid = local.SecUid;
                }
                else if (secUidCache.TryGetValue(fa.AuthorId, out var cached))
                {
                    secUid = cached;
                }

                // 本地关注表无 sec_uid 时，用该作者名下一条作品详情（aweme/detail）反查 author.sec_uid。
                // 实测 profile/other 对数字 uid 返 3170（风控）、对抖音号 unique_id 返 2（不支持），
                // 两种形态都换不到 sec_uid；作品详情接口可按 aweme_id 返回作者节点，是当前唯一可行兜底通道。
                if (string.IsNullOrWhiteSpace(secUid) && !string.IsNullOrWhiteSpace(fa.AwemeId))
                {
                    var detailAuthor = await douyinHttpClientService.GetAwemeDetailAuthorAsync(fa.AwemeId, ck.Cookies);
                    if (detailAuthor != null && !string.IsNullOrWhiteSpace(detailAuthor.SecUid))
                    {
                        secUid = detailAuthor.SecUid;
                        secUidCache[fa.AuthorId] = secUid;
                        result.DetailResolved++;
                        // 反查到的 sec_uid 回写关注表复用（仅真实回写阶段；dryRun 演练不落库）。
                        if (!dryRun)
                        {
                            try
                            {
                                await douyinFollowService.UpsertResolvedAuthorAsync(detailAuthor, ck.MyUserId);
                            }
                            catch (Exception ex)
                            {
                                Serilog.Log.Error(ex, $"回填：反查 sec_uid 回写关注表失败 author={fa.AuthorId}");
                            }
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(secUid))
                {
                    unresolvedAuthors++;
                    continue;
                }

                var post = await FetchPostTimeMapAsync(secUid, ck.Cookies);
                foreach (var kv in post)
                {
                    if (!timeByAweme.ContainsKey(kv.Key)) timeByAweme[kv.Key] = kv.Value;
                }
                result.PostFetched += post.Count;
            }
            if (unresolvedAuthors > 0)
            {
                result.Messages.Add($"共 {unresolvedAuthors} 个作者未取到 sec_uid（本地无记录且作品详情反查为空，作品已删/私密），跳过其主页作品。");
            }

            // 分批即时落库：不再攒到整轮结束一次性写库，避免长任务期间记录列表一直显示假时间。
            // 每批达到阈值立即写库并清空缓冲，循环结束再 flush 剩余。
            var pending = new List<DouyinVideo>();
            var persisted = 0;
            var writeIndex = 0;
            SetBackfillPhase("回写发布时间与文件元数据", 0, fake.Count);
            foreach (var v in fake)
            {
                writeIndex++;
                SetBackfillPhase("回写发布时间与文件元数据", writeIndex, fake.Count);
                // 1) 接口命中真实发布时间
                if (!string.IsNullOrWhiteSpace(v.AwemeId)
                    && timeByAweme.TryGetValue(v.AwemeId, out var ts) && ts > 0)
                {
                    result.Matched++;
                    if (dryRun) continue;

                    v.CreateTime = DateTimeUtil.Convert10BitTimestamp(ts);
                    var files = AliveFiles(v);
                    result.FilesWritten += MediaTimeWriter.Apply(files, ts);
                    result.FilesMoved += RelocateFilesByYear(v, v.CreateTime);
                    pending.Add(v);
                    if (pending.Count >= BackfillFlushBatch)
                    {
                        persisted += await FlushBackfillPendingAsync(pending, result);
                    }
                    continue;
                }

                // 2) 接口未命中：以本地存活文件 mtime（落盘时间）兜底回写发布时间
                var mtime = GetAliveFileMtimeUnixSeconds(v);
                if (mtime.HasValue && mtime.Value > 0)
                {
                    result.MtimeBackfilled++;
                    if (dryRun) continue;

                    v.CreateTime = DateTimeUtil.Convert10BitTimestamp(mtime.Value);
                    result.FilesMoved += RelocateFilesByYear(v, v.CreateTime);
                    pending.Add(v);
                    if (pending.Count >= BackfillFlushBatch)
                    {
                        persisted += await FlushBackfillPendingAsync(pending, result);
                    }
                    continue;
                }

                // 3) 既无接口时间、本地也无存活文件，保留现状
                result.Unmatched++;
            }

            if (!dryRun && pending.Count > 0)
            {
                persisted += await FlushBackfillPendingAsync(pending, result);
            }

            if (!dryRun)
            {
                result.Messages.Add($"已回写 {persisted} 条记录的发布时间，按年份归档文件 {result.FilesMoved} 个。");
            }
            else
            {
                result.Messages.Add($"演练模式（dryRun）：未写库、未改文件。命中 {result.Matched}，mtime 兜底 {result.MtimeBackfilled}，保留现状 {result.Unmatched}。");
            }

            return result;
        }

        /// <summary>回填分批落库阈值：达到该条数即写库一次，兼顾中途可见性与 DB 往返次数。</summary>
        private const int BackfillFlushBatch = 20;

        /// <summary>把待更新记录批量写库，返回成功落库条数；失败记日志并清空缓冲，避免单批卡住整轮。</summary>
        private async Task<int> FlushBackfillPendingAsync(List<DouyinVideo> pending, BackfillTimeResultDto result)
        {
            if (pending.Count == 0) return 0;
            var count = pending.Count;
            try
            {
                await _dyCollectVideoRepository.UpdateRangeAsync(pending);
                return count;
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "回填：分批落库失败 {Count} 条", count);
                result.Messages.Add($"分批落库失败 {count} 条，详见日志。");
                return 0;
            }
            finally
            {
                pending.Clear();
            }
        }

        /// <summary>分页拉喜欢作品，返回 awemeId -> create_time（秒）。</summary>
        private async Task<Dictionary<string, long>> FetchFavoriteTimeMapAsync(DouyinCookie ck)
        {
            var map = new Dictionary<string, long>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(ck.SecUserId) || string.IsNullOrWhiteSpace(ck.Cookies)) return map;

            string cursor = "0";
            const string count = "18";
            int guard = 300;
            bool firstPage = true;
            while (guard-- > 0)
            {
                if (!firstPage) await DelayBetweenRequestsAsync(2, 4);
                firstPage = false;
                var data = await douyinHttpClientService.SyncFavoriteVideos(count, cursor, ck.SecUserId, ck.Cookies);
                if (data?.AwemeList == null) break;

                foreach (var a in data.AwemeList)
                {
                    if (a.CreateTime > 0 && !string.IsNullOrWhiteSpace(a.AwemeId) && !map.ContainsKey(a.AwemeId))
                        map[a.AwemeId] = a.CreateTime;
                }

                if (data.HasMore != 1) break;
                var next = data.Cursor ?? data.MaxCursor ?? "0";
                if (string.IsNullOrWhiteSpace(next) || next == cursor) break;
                cursor = next;
            }
            return map;
        }

        /// <summary>分页拉某作者主页作品，返回 awemeId -> create_time（秒）。</summary>
        private async Task<Dictionary<string, long>> FetchPostTimeMapAsync(string secUid, string cookie)
        {
            var map = new Dictionary<string, long>(StringComparer.Ordinal);
            if (string.IsNullOrWhiteSpace(secUid) || string.IsNullOrWhiteSpace(cookie)) return map;

            string cursor = "0";
            const string count = "18";
            int guard = 300;
            bool firstPage = true;
            while (guard-- > 0)
            {
                if (!firstPage) await DelayBetweenRequestsAsync(2, 4);
                firstPage = false;
                var data = await douyinHttpClientService.SyncUpderPostVideos(count, cursor, secUid, cookie);
                if (data?.AwemeList == null) break;

                foreach (var a in data.AwemeList)
                {
                    if (a.CreateTime > 0 && !string.IsNullOrWhiteSpace(a.AwemeId) && !map.ContainsKey(a.AwemeId))
                        map[a.AwemeId] = a.CreateTime;
                }

                if (data.HasMore != 1) break;
                var next = data.Cursor ?? data.MaxCursor ?? "0";
                if (string.IsNullOrWhiteSpace(next) || next == cursor) break;
                cursor = next;
            }
            return map;
        }

        /// <summary>判定是否为早期遗留的假发布时间（2026-01-01 00:00:00）。</summary>
        private static bool IsFakeReleaseTime(DateTime t)
            => t.Year == 2026 && t.Month == 1 && t.Day == 1
               && t.Hour == 0 && t.Minute == 0 && t.Second == 0;

        /// <summary>取存活文件中第一个文件的最后修改时间（Unix 秒），用于接口未命中时的 mtime 兜底。</summary>
        private static long? GetAliveFileMtimeUnixSeconds(DouyinVideo v)
        {
            foreach (var f in AliveFiles(v))
            {
                try
                {
                    if (File.Exists(f))
                    {
                        return new DateTimeOffset(File.GetLastWriteTimeUtc(f)).ToUnixTimeSeconds();
                    }
                }
                catch
                {
                    // 单个文件读取失败继续尝试下一个
                }
            }
            return null;
        }

        internal static async Task<T> WithVideoMutationLockAsync<T>(Func<Task<T>> action)
        {
            await VideoMutationLock.WaitAsync();
            try
            {
                return await action();
            }
            finally
            {
                VideoMutationLock.Release();
            }
        }

        #region 无后缀文件补扩展名（存量修复）

        // 补后缀为后台长任务：进度用静态状态跨请求共享，前端轮询读取。
        private static readonly object FixExtLock = new();
        private static FixExtProgressDto _fixExtState = new();
        private const int FixExtFlushBatch = 20;

        /// <summary>启动补后缀后台任务（dryRun=true 只演练，不改名、不写库）。</summary>
        public Task<(bool Started, string Message, FixExtProgressDto Progress)> StartFixExtAsync(bool dryRun)
        {
            lock (FixExtLock)
            {
                if (_fixExtState.Running)
                {
                    return Task.FromResult((false, "修复无后缀任务正在进行中，请等待完成。", SnapshotFixExt()));
                }
                _fixExtState = new FixExtProgressDto
                {
                    Running = true,
                    DryRun = dryRun,
                    Phase = "初始化",
                    StartedAt = DateTime.Now,
                };
            }
            _ = Task.Run(async () => await RunFixExtInBackgroundAsync(dryRun));
            return Task.FromResult((true, "修复无后缀任务已开始。", SnapshotFixExt()));
        }

        /// <summary>读取当前补后缀进度快照。</summary>
        public FixExtProgressDto GetFixExtProgress() => SnapshotFixExt();

        private static FixExtProgressDto SnapshotFixExt()
        {
            lock (FixExtLock)
            {
                return new FixExtProgressDto
                {
                    Running = _fixExtState.Running,
                    DryRun = _fixExtState.DryRun,
                    Phase = _fixExtState.Phase,
                    Done = _fixExtState.Done,
                    Total = _fixExtState.Total,
                    Message = _fixExtState.Message,
                    Result = _fixExtState.Result,
                    Error = _fixExtState.Error,
                    StartedAt = _fixExtState.StartedAt,
                    FinishedAt = _fixExtState.FinishedAt,
                };
            }
        }

        private static void SetFixExtPhase(string phase, int? done = null, int? total = null, string message = null)
        {
            lock (FixExtLock)
            {
                _fixExtState.Phase = phase;
                if (done.HasValue) _fixExtState.Done = done.Value;
                if (total.HasValue) _fixExtState.Total = total.Value;
                if (message != null) _fixExtState.Message = message;
            }
        }

        private async Task RunFixExtInBackgroundAsync(bool dryRun)
        {
            try
            {
                var root = RootServices ?? serviceProvider;
                using var scope = root.CreateScope();
                var svc = scope.ServiceProvider.GetRequiredService<DouyinVideoService>();
                var result = await svc.FixMissingExtensionsAsync(dryRun);
                lock (FixExtLock)
                {
                    _fixExtState.Running = false;
                    _fixExtState.Phase = "已完成";
                    _fixExtState.Result = result;
                    _fixExtState.FinishedAt = DateTime.Now;
                    _fixExtState.Message = result.Messages?.LastOrDefault();
                }
            }
            catch (Exception ex)
            {
                Serilog.Log.Error(ex, "后台补后缀任务失败");
                lock (FixExtLock)
                {
                    _fixExtState.Running = false;
                    _fixExtState.Phase = "失败";
                    _fixExtState.Error = ex.Message;
                    _fixExtState.FinishedAt = DateTime.Now;
                }
            }
        }

        /// <summary>
        /// 存量无后缀文件补扩展名：按文件头魔数判定真实格式，磁盘改名（冲突加序号、不覆盖、不改内容），
        /// DB 关联记录同步更新 VideoSavePath/SavedFiles；DB 无记录的孤儿文件只补磁盘后缀、不建记录。
        /// dryRun=true 时只统计预估，不改文件、不写库。
        /// </summary>
        public async Task<FixExtResultDto> FixMissingExtensionsAsync(bool dryRun)
        {
            var result = new FixExtResultDto { DryRun = dryRun };
            var comparer = StringComparer.OrdinalIgnoreCase;

            // 正式回写前先备份本地 SQLite；备份失败则中止，避免无备份改库。
            if (!dryRun)
            {
                if (!TryBackupDatabase(result))
                {
                    result.Messages.Add("数据库备份未完成，已中止正式修复，未改动任何文件。请先确认备份可用后重试。");
                    return result;
                }
            }

            SetFixExtPhase("扫描数据库记录", 0, 0);
            var all = await _dyCollectVideoRepository.GetAllAsync();

            // DB 已登记路径集合（容器视角路径），用于孤儿判定。
            var referenced = new HashSet<string>(comparer);
            foreach (var v in all)
            {
                AddReferenced(v.VideoSavePath, referenced);
                foreach (var f in ParseSavedFiles(v)) AddReferenced(f, referenced);
            }

            // favorite/uper 等同源双挂载：同一物理文件磁盘只 Move 一次，DB 两种前缀都要回写。
            var aliases = StorageAliasMap.FromProc();
            var renamedCanonical = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var referencedCanonical = new HashSet<string>(
                referenced.Select(p => aliases.ToCanonical(p)), StringComparer.OrdinalIgnoreCase);

            // 1) DB 记录关联文件
            SetFixExtPhase("修复数据库关联文件", 0, all.Count);
            var pending = new List<DouyinVideo>();
            for (var i = 0; i < all.Count; i++)
            {
                var v = all[i];
                SetFixExtPhase("修复数据库关联文件", i + 1, all.Count);

                var recordChanged = false;
                var newPaths = new List<string>();
                var recordPaths = new List<string>();
                if (!string.IsNullOrWhiteSpace(v.VideoSavePath)) recordPaths.Add(v.VideoSavePath);
                recordPaths.AddRange(ParseSavedFiles(v));

                foreach (var src in recordPaths)
                {
                    if (string.IsNullOrWhiteSpace(src))
                    {
                        newPaths.Add(src);
                        continue;
                    }

                    string dest = null;
                    var canonicalOld = aliases.ToCanonical(src);

                    // 同一物理文件的另一挂载前缀已在本轮改名/规划：直接映射回本前缀的新路径，不再重复 Move。
                    if (renamedCanonical.TryGetValue(canonicalOld, out var cachedCanonicalNew))
                    {
                        dest = aliases.RestorePrefix(cachedCanonicalNew, src);
                        result.DbRenamed++;
                        recordChanged = true;
                    }
                    else if (File.Exists(src) && !MediaExtensionRepair.HasRecognizedMediaExtension(src))
                    {
                        var ext = MediaFormatDetector.DetectExt(src);
                        if (ext == null)
                        {
                            // 仅“空扩展名 / 标题句点伪扩展名”且魔数无法识别时计未知；txt/db/json 等附属文件静默跳过。
                            if (MediaExtensionRepair.LooksLikeBrokenExtension(src))
                            {
                                result.DbScanned++;
                                result.UnknownSkipped++;
                            }
                        }
                        else
                        {
                            result.DbScanned++;
                            var target = PlanRenameTarget(src, ext, result);
                            if (target != null)
                            {
                                var moved = true;
                                if (!dryRun)
                                {
                                    try { File.Move(src, target); }
                                    catch (Exception ex)
                                    {
                                        Log.Error(ex, "补后缀改名失败: {Src}", src);
                                        moved = false;
                                    }
                                }

                                if (moved)
                                {
                                    renamedCanonical[canonicalOld] = aliases.ToCanonical(target);
                                    dest = target;
                                    result.DbRenamed++;
                                    recordChanged = true;
                                }
                            }
                        }
                    }

                    newPaths.Add(dest ?? src);
                }

                // 演练模式只统计预估，不修改实体、不入分批落库队列，避免满批次时误写数据库。
                if (!dryRun && recordChanged)
                {
                    var distinct = newPaths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(comparer).ToList();
                    v.VideoSavePath = PickPrimaryFile(distinct);
                    v.SavedFiles = JsonConvert.SerializeObject(distinct);
                    pending.Add(v);
                    if (pending.Count >= FixExtFlushBatch)
                    {
                        await FlushFixExtPendingAsync(pending, result);
                    }
                }
            }
            if (!dryRun && pending.Count > 0)
            {
                await FlushFixExtPendingAsync(pending, result);
            }

            // 2) 磁盘孤儿文件（DB 未登记）
            SetFixExtPhase("扫描磁盘孤儿文件", 0, 0);
            var roots = await CollectStorageRootsAsync();
            var orphanPaths = new List<string>();
            foreach (var root in roots)
            {
                foreach (var f in EnumerateMediaFiles(root))
                {
                    // 魔数可识别为媒体、且按同源别名归一后仍无 DB 引用，才作为孤儿补后缀。
                    if (MediaExtensionRepair.TryDetectRepairExt(f, out _)
                        && !referencedCanonical.Contains(aliases.ToCanonical(f)))
                    {
                        orphanPaths.Add(f);
                    }
                }
            }
            SetFixExtPhase("修复磁盘孤儿文件", 0, orphanPaths.Count);
            for (var i = 0; i < orphanPaths.Count; i++)
            {
                var src = orphanPaths[i];
                SetFixExtPhase("修复磁盘孤儿文件", i + 1, orphanPaths.Count);
                var ext = MediaFormatDetector.DetectExt(src);
                if (ext == null)
                {
                    result.UnknownSkipped++;
                    continue;
                }
                var dest = PlanRenameTarget(src, ext, result);
                if (dest == null) continue;
                if (!dryRun)
                {
                    try { File.Move(src, dest); }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "孤儿补后缀改名失败: {Src}", src);
                        continue;
                    }
                }
                result.OrphanRenamed++;
            }

            if (dryRun)
            {
                result.Messages.Add($"演练模式（未改文件、未写库）：DB 关联扫描 {result.DbScanned}，可补全 DB 关联 {result.DbRenamed}、孤儿 {result.OrphanRenamed}，无法识别 {result.UnknownSkipped}，冲突跳过 {result.ConflictSkipped}。");
            }
            else
            {
                result.Messages.Add($"已补全 DB 关联 {result.DbRenamed}、孤儿 {result.OrphanRenamed}；无法识别 {result.UnknownSkipped}，冲突跳过 {result.ConflictSkipped}；更新记录 {result.RecordsUpdated}。");
            }
            return result;
        }

        private async Task<int> FlushFixExtPendingAsync(List<DouyinVideo> pending, FixExtResultDto result)
        {
            if (pending.Count == 0) return 0;
            var count = pending.Count;
            try
            {
                await _dyCollectVideoRepository.UpdateRangeAsync(pending);
                result.RecordsUpdated += count;
                return count;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "补后缀：分批落库失败 {Count} 条", count);
                result.Messages.Add($"分批落库失败 {count} 条，详见日志。");
                return 0;
            }
            finally
            {
                pending.Clear();
            }
        }

        /// <summary>规划补全后的目标路径（追加真实后缀、保留标题中的句点段）；同名冲突依次加序号，仍冲突返回 null。</summary>
        private static string PlanRenameTarget(string src, string ext, FixExtResultDto result)
        {
            var target = MediaExtensionRepair.ResolveAvailableTarget(src, ext);
            if (target == null) result.ConflictSkipped++;
            return target;
        }

        private static void AddReferenced(string path, HashSet<string> set)
        {
            if (!string.IsNullOrWhiteSpace(path)) set.Add(path.Trim());
        }

        private async Task<List<string>> CollectStorageRootsAsync()
        {
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var cookies = await douyinCookieRepository.GetAllCookiesAsync();
                if (cookies != null)
                {
                    foreach (var ck in cookies)
                    {
                        AddRoot(ck.SavePath, roots);
                        AddRoot(ck.FavSavePath, roots);
                        AddRoot(ck.UpSavePath, roots);
                        AddRoot(ck.MixPath, roots);
                        AddRoot(ck.SeriesPath, roots);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "补后缀：读取 cookie 保存路径失败");
            }

            try
            {
                var conf = douyinCommonService.GetConfig();
                if (conf != null && !string.IsNullOrWhiteSpace(conf.StorageExpansionRoots))
                {
                    try
                    {
                        var exts = JsonConvert.DeserializeObject<List<string>>(conf.StorageExpansionRoots ?? "[]") ?? new List<string>();
                        foreach (var e in exts) AddRoot(e, roots);
                    }
                    catch { /* 扩展根 JSON 解析失败忽略 */ }
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "补后缀：读取扩展存储根失败");
            }

            return roots.Where(r => Directory.Exists(r)).ToList();
        }

        private static void AddRoot(string path, HashSet<string> roots)
        {
            if (!string.IsNullOrWhiteSpace(path)) roots.Add(path.Trim());
        }

        /// <summary>递归枚举目录下所有文件，跳过群晖 @eaDir 索引元数据目录。</summary>
        private static IEnumerable<string> EnumerateMediaFiles(string root)
        {
            var dirs = new Stack<string>();
            dirs.Push(root);
            while (dirs.Count > 0)
            {
                var dir = dirs.Pop();
                string[] files;
                string[] subDirs;
                try
                {
                    files = Directory.GetFiles(dir);
                    subDirs = Directory.GetDirectories(dir);
                }
                catch
                {
                    continue;
                }
                foreach (var f in files) yield return f;
                foreach (var d in subDirs)
                {
                    if (string.Equals(Path.GetFileName(d), "@eaDir", StringComparison.OrdinalIgnoreCase)) continue;
                    dirs.Push(d);
                }
            }
        }

        /// <summary>正式回写前备份本地 SQLite 文件；远程数据库无本地文件时返回 false 并提示。</summary>
        private bool TryBackupDatabase(FixExtResultDto result)
        {
            try
            {
                var conn = sqlSugarClient.Ado.Connection;
                // IDbConnection 未暴露 DataSource，底层 SQLiteConnection 通过反射取数据源文件路径
                var srcPath = conn?.GetType().GetProperty("DataSource")?.GetValue(conn) as string;
                if (string.IsNullOrWhiteSpace(srcPath) || !File.Exists(srcPath))
                {
                    result.Messages.Add("未检测到本地 SQLite 文件（可能为远程数据库），跳过文件级备份，请在数据库侧自行备份。");
                    return false;
                }
                var dir = Path.GetDirectoryName(srcPath);
                var bak = Path.Combine(dir, $"dy.sqlite.bak-fixext-{DateTime.Now:yyyyMMddHHmmss}");
                File.Copy(srcPath, bak, true);
                result.DbBackedUp = true;
                result.Messages.Add($"正式回写前已备份数据库：{bak}");
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "补后缀：备份数据库失败");
                result.Messages.Add($"备份数据库失败：{ex.Message}");
                return false;
            }
        }

        #endregion

    }
}
