using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.service;
using dy.net.utils;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace dy.net.Controllers
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class VideoController : ControllerBase
    {
        private readonly DouyinVideoService douyinVideoService;
        private readonly DouyinCommonService douyinCommonService;
        private readonly DouyinFollowService douyinFollowService;

        public VideoController(
            DouyinVideoService dyCollectVideoService,
            DouyinCommonService douyinCommonService,
            DouyinFollowService douyinFollowService)
        {
            this.douyinVideoService = dyCollectVideoService;
            this.douyinCommonService = douyinCommonService;
            this.douyinFollowService = douyinFollowService;
        }
        /// <summary>
        /// 分页查询收藏视频
        /// </summary>
        /// <param name="dto"></param>
        //[Authorize]
        [HttpPost("paged")]
        public async Task<IActionResult> GetPagedAsync(DouyinVideoPageRequestDto dto)
        {
            var (list, totalCount) = await douyinVideoService.GetPagedAsync(dto);
            return ApiResult.Success(new
            {
                data = list,
                total = totalCount,
                pageIndex = dto.PageIndex,
                pageSize = dto.PageSize
            });
        }

        /// <summary>分页获取指定作者的已同步视频，供作者海报墙使用。</summary>
        [HttpGet("author-videos")]
        public async Task<IActionResult> GetAuthorVideosPagedAsync(
            [FromQuery] string authorId,
            [FromQuery] string authorName,
            [FromQuery] int pageIndex = 1,
            [FromQuery] int pageSize = 30,
            [FromQuery] string title = null,
            [FromQuery] string tag1 = null)
        {
            var (list, totalCount) = await douyinVideoService.GetAuthorVideosPagedAsync(
                authorId, authorName, pageIndex, pageSize, title, tag1);
            return ApiResult.Success(new
            {
                data = list,
                total = totalCount,
                pageIndex = Math.Max(1, pageIndex),
                pageSize = Math.Clamp(pageSize, 1, 100)
            });
        }

        /// <summary>获取当前作者实际存在的一级分类及数量。</summary>
        [HttpGet("author-video-tags")]
        public async Task<IActionResult> GetAuthorVideoTagsAsync(
            [FromQuery] string authorId,
            [FromQuery] string authorName)
        {
            return ApiResult.Success(await douyinVideoService.GetAuthorVideoTagsAsync(authorId, authorName));
        }

        /// <summary>获取海报墙横幅显示的作者资料（磁盘「信息.txt」优先，关注表兜底）。</summary>
        [HttpGet("author-profile")]
        public async Task<IActionResult> GetAuthorProfileAsync(
            [FromQuery] string authorId,
            [FromQuery] string authorName)
        {
            var follow = await douyinFollowService.GetAuthorProfileAsync(authorId, authorName);
            var disk = await douyinVideoService.GetAuthorProfileDiskAsync(authorId, authorName);

            // 头像优先站内 by-author 端点（本地落盘图，规避 CDN 防盗链），兜底关注表远程地址
            var sampleAuthorId = !string.IsNullOrWhiteSpace(authorId)
                ? (await douyinVideoService.GetByAuthorId(authorId))?.FirstOrDefault()?.AuthorId
                : null;
            var icon = !string.IsNullOrWhiteSpace(sampleAuthorId)
                ? $"/api/video/avatar/by-author/{sampleAuthorId}"
                : follow?.UperAvatar ?? string.Empty;

            string Pick(string diskVal, string followVal) =>
                !string.IsNullOrWhiteSpace(diskVal) ? diskVal : followVal;

            return ApiResult.Success(new
            {
                name = Pick(disk.Name, follow?.UperName) ?? authorName ?? string.Empty,
                icon,
                signature = Pick(disk.Signature, follow?.Signature) ?? string.Empty,
                enterprise = follow?.Enterprise ?? string.Empty,
                douyinNo = Pick(disk.DouyinNo, follow?.DouyinNo) ?? string.Empty,
                follow = disk.Follow,
                fans = disk.Fans,
                likes = disk.Likes,
                ipLocation = disk.IpLocation ?? string.Empty,
                homeUrl = disk.HomeUrl ?? string.Empty
            });
        }

        /// <summary>在线同步单个博主最新资料（关注/粉丝/获赞/简介/IP/抖音号）并回写「信息.txt」。</summary>
        [HttpPost("author-profile/sync")]
        public async Task<IActionResult> SyncAuthorProfileAsync(
            [FromQuery] string authorId,
            [FromQuery] string authorName)
        {
            var (profile, error) = await douyinVideoService.SyncAuthorProfileAsync(authorId, authorName);
            if (!string.IsNullOrWhiteSpace(error)) return ApiResult.Fail(error);
            return ApiResult.Success(profile);
        }

        /// <summary>批量同步全部博主最新资料与头像（逐个隔离异常，返回成功/失败计数与明细）。</summary>
        [HttpPost("author-profile/sync-all")]
        public async Task<IActionResult> SyncAllAuthorProfilesAsync()
        {
            var result = await douyinVideoService.SyncAllAuthorProfilesAsync();
            return ApiResult.Success(result);
        }

        /// <summary>
        /// 「我的抖音」信息流：分页返回本地可播放的视频
        /// </summary>
        [Authorize]
        [HttpGet("feed")]
        public async Task<IActionResult> GetFeedAsync([FromQuery] DouyinFeedRequestDto dto)
        {
            var (list, totalCount) = await douyinVideoService.GetFeedAsync(dto);
            return ApiResult.Success(new
            {
                data = list,
                total = totalCount,
                pageIndex = dto.PageIndex,
                pageSize = dto.PageSize
            });
        }

        /// <summary>
        /// 「我的抖音」页头部的账号列表和各分类数量
        /// </summary>
        [Authorize]
        [HttpGet("feed/summary")]
        public async Task<IActionResult> GetFeedSummaryAsync([FromQuery] string cookieId, [FromQuery] string authorId = null)
        {
            return ApiResult.Success(await douyinVideoService.GetFeedSummaryAsync(cookieId, authorId));
        }

        /// <summary>
        /// 「我的抖音」博主列表：按博主汇总本地可播放的视频
        /// </summary>
        [Authorize]
        [HttpGet("feed/authors")]
        public async Task<IActionResult> GetFeedAuthorsAsync([FromQuery] DouyinFeedAuthorRequestDto dto)
        {
            var (list, totalCount) = await douyinVideoService.GetFeedAuthorsAsync(dto);
            return ApiResult.Success(new
            {
                data = list,
                total = totalCount,
                pageIndex = dto.PageIndex,
                pageSize = dto.PageSize
            });
        }

        /// <summary>
        /// 视频封面：优先用本地保存的封面文件，没有时跳转到抖音的封面地址。
        /// 和播放接口一样允许匿名，因为 img 标签带不了登录头
        /// </summary>
        [AllowAnonymous]
        [HttpGet("cover/{vid}")]
        public async Task<IActionResult> GetCover([FromRoute] string vid)
        {
            var video = await douyinVideoService.GetById(vid);
            if (video == null)
                return NotFound();

            var local = FindLocalCover(video);
            if (local == null)
            {
                // 本地没有现成封面/poster 时，只要主文件内容是可解码视频就抽帧兜底。
                // 不能因为存在远端 VideoCoverUrl 就跳过：老作品的抖音签名封面常 403/404，
                // 此时 302 到远端只会让前端拿到坏图并显示播放占位。本地抽帧成功后优先返回本地文件。
                local = EnsurePoster(video);
            }
            return LocalImageOrRedirect(local, video.VideoCoverUrl);
        }

        /// <summary>
        /// 同一 poster 的抽帧串行化：封面墙一次会并发请求几十张，避免同时拉起大量 ffmpeg 打满 NAS CPU。
        /// </summary>
        private static readonly object PosterExtractLock = new();

        /// <summary>
        /// 本地无封面时，按文件头确认是视频容器后抽首帧生成 &lt;stem&gt;-poster.jpg 作为兜底封面。
        /// 不依赖 .mp4 后缀（历史文件可能无后缀或带伪扩展名）；已有 poster 直接返回；
        /// ffmpeg 不可用、超时或抽帧失败返回 null，由调用方回退远端 URL 或 404。
        /// </summary>
        private string EnsurePoster(DouyinVideo video)
        {
            var mediaPath = video.VideoSavePath;
            if (string.IsNullOrWhiteSpace(mediaPath) || !System.IO.File.Exists(mediaPath))
                return null;

            // 按内容判定为视频容器才抽帧；图文首图、音频等不走这里。
            var mediaKind = MediaFormatDetector.DetectExt(mediaPath);
            if (mediaKind != "mp4" && mediaKind != "webm")
                return null;

            var directory = Path.GetDirectoryName(mediaPath);
            if (string.IsNullOrEmpty(directory))
                return null;

            var poster = Path.Combine(directory, Path.GetFileNameWithoutExtension(mediaPath) + "-poster.jpg");
            if (IsExistingImage(poster))
                return poster;

            lock (PosterExtractLock)
            {
                // 等待锁期间可能已由其他请求生成。
                if (IsExistingImage(poster))
                    return poster;

                System.Diagnostics.Process process = null;
                try
                {
                    var psi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "ffmpeg",
                        // 不重定向输出，避免单帧输出虽少但极端情况下管道缓冲写满导致 ffmpeg 阻塞；
                        // -nostdin 防止 ffmpeg 等待交互输入。
                        RedirectStandardError = false,
                        RedirectStandardOutput = false,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    psi.ArgumentList.Add("-nostdin");
                    psi.ArgumentList.Add("-y");
                    // 不做 -ss 跳转，直接取解码出的第一帧；数秒的短视频 seek 到第 1 秒可能越过结尾而无帧。
                    psi.ArgumentList.Add("-i");
                    psi.ArgumentList.Add(mediaPath);
                    psi.ArgumentList.Add("-frames:v");
                    psi.ArgumentList.Add("1");
                    psi.ArgumentList.Add("-q:v");
                    psi.ArgumentList.Add("3");
                    psi.ArgumentList.Add(poster);

                    process = System.Diagnostics.Process.Start(psi);
                    if (process == null)
                        return null;

                    if (!process.WaitForExit(20000))
                    {
                        try { process.Kill(true); } catch { }
                        Serilog.Log.Warning("封面兜底抽帧超时(20s) {Vid} {Path}", video.Id, mediaPath);
                        TryDeleteBrokenPoster(poster);
                        return null;
                    }

                    if (process.ExitCode == 0 && IsExistingImage(poster))
                    {
                        Serilog.Log.Information("封面兜底：已为 {Vid} 生成 poster {Poster}", video.Id, poster);
                        return poster;
                    }

                    Serilog.Log.Warning("封面兜底抽帧失败 exit={Code} {Vid} {Path}", process.ExitCode, video.Id, mediaPath);
                    TryDeleteBrokenPoster(poster);
                    return null;
                }
                catch (Exception ex)
                {
                    Serilog.Log.Warning(ex, "封面兜底抽帧异常 {Vid}", video.Id);
                    TryDeleteBrokenPoster(poster);
                    return null;
                }
                finally
                {
                    process?.Dispose();
                }
            }
        }

        private static void TryDeleteBrokenPoster(string poster)
        {
            try
            {
                if (System.IO.File.Exists(poster) && new FileInfo(poster).Length == 0)
                    System.IO.File.Delete(poster);
            }
            catch { /* 清理失败不影响主流程 */ }
        }

        /// <summary>
        /// 作者头像：优先用本地保存的头像文件，没有时跳转到抖音的头像地址
        /// </summary>
        [AllowAnonymous]
        [HttpGet("avatar/{vid}")]
        public async Task<IActionResult> GetAvatar([FromRoute] string vid)
        {
            var video = await douyinVideoService.GetById(vid);
            if (video == null)
                return NotFound();

            var local = await douyinVideoService.EnsureAuthorAvatarAsync(video);
            return LocalImageOrRedirect(
                IsExistingImage(local) ? local : null,
                video.AuthorAvatarUrl);
        }

        /// <summary>
        /// 作者头像（按作者 ID 取该作者任一条记录）：优先本地头像文件，没有时跳转到抖音头像地址。
        /// </summary>
        [AllowAnonymous]
        [HttpGet("avatar/by-author/{authorId}")]
        public async Task<IActionResult> GetAvatarByAuthor(string authorId)
        {
            if (string.IsNullOrWhiteSpace(authorId)) return NotFound();
            var list = await douyinVideoService.GetByAuthorId(authorId);
            var video = list?.FirstOrDefault();
            if (video == null) return NotFound();

            var local = await douyinVideoService.EnsureAuthorAvatarAsync(video);
            return LocalImageOrRedirect(
                IsExistingImage(local) ? local : null,
                video.AuthorAvatarUrl);
        }

        /// <summary>
        /// 图文作品的某一张图片：按记录 id + 序号取本地存活图片，供信息流轮播。
        /// </summary>
        [AllowAnonymous]
        [HttpGet("media/{vid}/{index}")]
        public async Task<IActionResult> GetMedia(string vid, int index)
        {
            var files = await douyinVideoService.GetImageFilesAsync(vid);
            if (files.Count == 0) return NotFound();
            if (index < 0 || index >= files.Count) index = 0;

            var path = files[index];
            if (!IsExistingImage(path)) return NotFound();
            try
            {
                var safePath = UserPathGuard.ValidateFile(path, "媒体文件路径");
                Response.Headers["Cache-Control"] = "private, max-age=86400";
                return PhysicalFile(safePath, GetImageContentType(safePath));
            }
            catch (UserPathException)
            {
                return NotFound();
            }
        }

        /// <summary>
        /// 图文作品背景音乐：按记录 id 返回本地音频（支持 Range，便于循环/拖动）。
        /// 无音频时 404，前端静默隐藏喇叭，不弹错误。
        /// </summary>
        [AllowAnonymous]
        [HttpGet("audio/{vid}")]
        public async Task<IActionResult> GetAudio(string vid)
        {
            var video = await douyinVideoService.GetById(vid);
            if (video == null) return NotFound();

            var path = douyinVideoService.GetAudioFile(video);
            if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return NotFound();

            try
            {
                var safePath = UserPathGuard.ValidateFile(path, "音频文件路径");
                Response.Headers["Cache-Control"] = "private, max-age=86400";
                return PhysicalFile(safePath, GetAudioContentType(safePath), enableRangeProcessing: true);
            }
            catch (UserPathException)
            {
                return NotFound();
            }
        }

        private static string GetAudioContentType(string path)
        {
            var ext = System.IO.Path.GetExtension(path)?.ToLowerInvariant();
            return ext switch
            {
                ".m4a" => "audio/mp4",
                ".aac" => "audio/aac",
                _ => "audio/mpeg"
            };
        }

        private IActionResult LocalImageOrRedirect(string localPath, string remoteUrl)
        {
            if (!string.IsNullOrWhiteSpace(localPath))
            {
                try
                {
                    // 数据库里的路径同样来自用户配置，返回文件前必须重新校验。
                    var safePath = UserPathGuard.ValidateFile(localPath, "封面路径");
                    Response.Headers["Cache-Control"] = "private, max-age=86400";
                    return PhysicalFile(safePath, GetImageContentType(safePath));
                }
                catch (UserPathException)
                {
                    // 本地封面不可用时回退到远端地址。
                }
            }

            if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return Redirect(remoteUrl);
            }

            return NotFound();
        }

        /// <summary>
        /// 封面文件：数据库里记录的路径，或者视频旁边按命名规则保存的 poster 图
        /// </summary>
        private static string FindLocalCover(DouyinVideo video)
        {
            if (IsExistingImage(video.VideoCoverSavePath))
                return video.VideoCoverSavePath;

            // 图文作品：VideoSavePath 存的就是第一张图片，直接作为封面
            if (IsExistingImage(video.VideoSavePath))
                return video.VideoSavePath;

            if (string.IsNullOrWhiteSpace(video.VideoSavePath))
                return null;

            try
            {
                var directory = Path.GetDirectoryName(video.VideoSavePath);
                if (string.IsNullOrEmpty(directory))
                    return null;

                var sibling = Path.Combine(directory, Path.GetFileNameWithoutExtension(video.VideoSavePath) + "-poster.jpg");
                return IsExistingImage(sibling) ? sibling : null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        private static bool IsExistingImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            if (!System.IO.File.Exists(path))
                return false;

            var extension = Path.GetExtension(path).ToLowerInvariant();
            if (extension == ".jpg" || extension == ".jpeg" || extension == ".png"
                || extension == ".webp" || extension == ".gif")
                return true;

            // 无扩展名，或带的是标题句点形成的伪扩展名（如 ".你说呢"）：按文件头魔数确认是否图片。
            // 不能只在扩展名为空时才识别，否则伪后缀图文首图无法作为封面输出。
            return MediaFormatDetector.DetectImageMagic(path) != null;
        }

        private static string GetImageContentType(string path)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            switch (extension)
            {
                case ".jpg":
                case ".jpeg":
                    return "image/jpeg";
                case ".png":
                    return "image/png";
                case ".webp":
                    return "image/webp";
                case ".gif":
                    return "image/gif";
            }

            // 无扩展名或伪扩展名：按文件头魔数判定真实内容类型，兜底 jpeg。
            return MediaFormatDetector.DetectImageMagic(path) switch
            {
                "png" => "image/png",
                "webp" => "image/webp",
                "gif" => "image/gif",
                _ => "image/jpeg"
            };
        }

        /// <summary>
        /// 查询统计数据
        /// </summary>
        /// <returns></returns>
        //[Authorize]
        [HttpGet("statics")]
        public async Task<IActionResult> GetStaticsAsync()
        {
            return ApiResult.Success(await douyinVideoService.GetStatics());
        }

        /// <summary>磁盘与数据库双向对账：补漏统、清已删，并重算看板统计。</summary>
        [HttpPost("statics/reconcile")]
        public async Task<IActionResult> ReconcileWithDisk()
        {
            var result = await douyinVideoService.ReconcileWithDiskAsync();
            return ApiResult.Success(result);
        }

        /// <summary>启动回填后台任务（dryRun=true 只演练不写库/不改文件）。任务在后台运行，进度通过 backfill-progress 查询。</summary>
        [HttpPost("statics/backfill-time")]
        public async Task<IActionResult> BackfillReleaseTime([FromQuery] bool dryRun = true)
        {
            var (started, message, progress) = await douyinVideoService.StartBackfillAsync(dryRun);
            return ApiResult.Success(new { started, message, progress });
        }

        /// <summary>查询回填后台任务进度与完成结果。</summary>
        [HttpGet("statics/backfill-progress")]
        public IActionResult GetBackfillProgress()
        {
            return ApiResult.Success(douyinVideoService.GetBackfillProgress());
        }

        /// <summary>启动补后缀后台任务（dryRun=true 只演练，不改名、不写库）。任务在后台运行，进度通过 fixext-progress 查询。</summary>
        [HttpPost("statics/fix-ext")]
        public async Task<IActionResult> FixMissingExtensions([FromQuery] bool dryRun = true)
        {
            var (started, message, progress) = await douyinVideoService.StartFixExtAsync(dryRun);
            return ApiResult.Success(new { started, message, progress });
        }

        /// <summary>查询补后缀后台任务进度与完成结果。</summary>
        [HttpGet("statics/fixext-progress")]
        public IActionResult GetFixExtProgress()
        {
            return ApiResult.Success(douyinVideoService.GetFixExtProgress());
        }

        /// <summary>分页查询视频作者统计，按视频数量倒序。</summary>
        [HttpGet("statics/authors")]
        public async Task<IActionResult> GetAuthorStaticsAsync(
            [FromQuery] int pageIndex = 1,
            [FromQuery] int pageSize = 30,
            [FromQuery] string keyword = null)
        {
            var (list, totalCount) = await douyinVideoService.GetAuthorStaticsPagedAsync(
                pageIndex, pageSize, keyword);
            return ApiResult.Success(new
            {
                data = list,
                total = totalCount,
                pageIndex = Math.Max(1, pageIndex),
                pageSize = Math.Clamp(pageSize, 10, 100)
            });
        }

        /// <summary>按名称搜索作者，用于海报墙的作者切换器。</summary>
        [HttpGet("statics/authors/search")]
        public async Task<IActionResult> SearchAuthorOptionsAsync(
            [FromQuery] string keyword,
            [FromQuery] int take = 10)
        {
            var (list, totalCount) = await douyinVideoService.SearchAuthorOptionsAsync(keyword, take);
            return ApiResult.Success(new { data = list, total = totalCount });
        }

        /// <summary>
        /// 播放视频
        /// </summary>
        /// <param name="vid"></param>
        /// <returns></returns>
        [AllowAnonymous]
        [HttpGet("play/{vid}")]
        public async Task<IActionResult> StreamVideo([FromRoute] string vid)
        {
            try
            {
                var viedo = await douyinVideoService.GetById(vid);

                if (viedo == null)
                {
                    return ApiResult.Fail($"视频不存在：{vid}");
                }
                return await PlayVideoAsync(viedo);
            }
            catch (Exception ex)
            {
                return ApiResult.Fail($"视频加载失败：{ex.Message}");
            }
        }


        /// <summary>
        /// 抖音视频播放接口（优化版）
        /// 解决内存泄漏、资源释放不及时、鲁棒性不足等问题
        /// </summary>
        /// <param name="video">视频实体（修正拼写错误：viedo -> video）</param>
        /// <returns>视频流响应</returns>
        public async Task<IActionResult> PlayVideoAsync(DouyinVideo video)
        {
            // 空值校验
            if (video == null)
            {
                return ApiResult.Fail("视频信息不能为空");
            }

            // 1. 校验并获取完整物理路径；主路径若被排成 poster 封面，则从清单兜底找主视频
            string resolvedPath = douyinVideoService.ResolvePlayablePath(video);

            // 纯图文图片集没有可播放视频：不要把图片当视频流返回，前端图文走图片轮播端点
            if (string.IsNullOrWhiteSpace(resolvedPath) || !System.IO.File.Exists(resolvedPath))
                return ApiResult.Fail("该作品为图文图片集，无视频文件");
            if (IsExistingImage(resolvedPath))
                return ApiResult.Fail("该作品为图文图片集，请以图片方式查看");

            string videoFullPath;
            try
            {
                videoFullPath = UserPathGuard.ValidateFile(resolvedPath, "视频保存路径");
            }
            catch (UserPathException ex)
            {
                return ApiResult.Fail(ex.Message);
            }

            // 2. 验证文件是否存在
            if (!System.IO.File.Exists(videoFullPath))
            {
                return ApiResult.Fail($"视频文件不存在：{videoFullPath}");
            }

            try
            {
                // 3. 获取文件信息（使用using确保FileInfo资源释放）
                var fileInfo = new FileInfo(videoFullPath);
                long fileSize = fileInfo.Length;

                // 校验空文件
                if (fileSize == 0)
                {
                    return ApiResult.Fail($"视频文件为空：{videoFullPath}");
                }

                string contentType = GetContentType(videoFullPath);

                // 4. 处理分片请求（Range）
                //if (Request.Headers.ContainsKey("Range"))
                //{
                //    return await HandleRangeRequestAsync(videoFullPath, fileSize, contentType);
                //}
                //else
                {
                    // 完整文件请求（启用分片处理，兼容前端断点续传）
                    return PhysicalFile(videoFullPath, contentType, enableRangeProcessing: true);
                }
            }
            catch (UnauthorizedAccessException)
            {
                return ApiResult.Fail($"没有权限访问视频文件：{videoFullPath}");
            }
            catch (IOException ex)
            {
                // 记录日志（建议添加日志框架，如Serilog/NLog）
                // _logger.LogError(ex, "读取视频文件失败：{Path}", videoFullPath);
                return ApiResult.Fail($"读取视频文件失败：{ex.Message}");
            }
            catch (Exception ex)
            {
                // _logger.LogError(ex, "视频播放接口异常：{Path}", videoFullPath);
                return ApiResult.Fail($"服务器内部错误：{ex.Message}");
            }
        }

        /// <summary>
        /// 处理分片请求（Range），异步安全处理流
        /// </summary>
        /// <param name="filePath">文件路径</param>
        /// <param name="fileSize">文件总大小</param>
        /// <param name="contentType">内容类型</param>
        /// <returns>分片响应</returns>
        private async Task<IActionResult> HandleRangeRequestAsync(string filePath, long fileSize, string contentType)
        {
            string rangeHeader = Request.Headers["Range"].ToString();

            // 安全解析Range头
            if (!rangeHeader.StartsWith("bytes="))
            {
                // 416 - 请求的范围无法满足
                Response.StatusCode = StatusCodes.Status416RequestedRangeNotSatisfiable;
                Response.Headers.Add("Content-Range", $"bytes */{fileSize}");
                return new EmptyResult();
            }

            // 解析起始位置
            string[] rangeParts = rangeHeader.Split('=')[1].Split('-');
            if (!long.TryParse(rangeParts[0], out long start) || start < 0 || start >= fileSize)
            {
                Response.StatusCode = StatusCodes.Status416RequestedRangeNotSatisfiable;
                Response.Headers.Add("Content-Range", $"bytes */{fileSize}");
                return new EmptyResult();
            }

            // 计算分片结束位置（每片2MB，可配置）
            long end = Math.Min(start + 1024 * 1024 * 2, fileSize - 1);
            long chunkSize = end - start + 1;

            // 设置206分片响应头
            Response.StatusCode = StatusCodes.Status206PartialContent;
            Response.Headers.Add("Content-Range", $"bytes {start}-{end}/{fileSize}");
            Response.Headers.Add("Accept-Ranges", "bytes");
            Response.Headers.Add("Content-Length", chunkSize.ToString());
            Response.ContentType = contentType;

            // 核心改进：使用异步流 + using确保释放（通过管道直接写入响应流）
            await using var fileStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 8192, // 增大缓冲区提升性能，减少IO次数
                FileOptions.Asynchronous | FileOptions.SequentialScan); // 顺序扫描优化

            // 定位到分片起始位置
            fileStream.Seek(start, SeekOrigin.Begin);

            // 直接写入响应流，避免FileStreamResult的延迟释放问题
            var buffer = new byte[8192];
            long remainingBytes = chunkSize;

            while (remainingBytes > 0)
            {
                int bytesRead = await fileStream.ReadAsync(buffer, 0, (int)Math.Min(remainingBytes, buffer.Length));
                if (bytesRead == 0) break;

                await Response.Body.WriteAsync(buffer.AsMemory(0, bytesRead));
                remainingBytes -= bytesRead;
            }

            await Response.Body.FlushAsync();

            return new EmptyResult();
        }

        /// <summary>
        /// 播放视频
        /// </summary>
        /// <param name="vid"></param>
        /// <param name="k"></param>
        /// <returns></returns>
        [HttpGet("/share/{vid}/{k}")]
        [AllowAnonymous]
        public async Task<IActionResult> Share([FromRoute] string vid, [FromRoute] string k)
        {
            try
            {
                var viedo = await douyinVideoService.GetById(vid);

                if (viedo == null)
                {
                    return ApiResult.Fail($"视频不存在：{vid}");
                }

                var expectedKey = (viedo.FileHash + viedo.AuthorId).Md5();
                if (expectedKey != k)
                {
                    return ApiResult.Fail($"视频地址无效");
                }

                return await PlayVideoAsync(viedo);
            }
            catch (Exception ex)
            {
                return ApiResult.Fail($"视频加载失败：{ex.Message}");
            }
        }

        /// <summary>
        /// 辅助方法：根据文件名获取 MIME 类型（确保前端正确识别视频格式）
        /// </summary>
        private static string GetContentType(string filename)
        {
            string extension = Path.GetExtension(filename).ToLowerInvariant();
            return extension switch
            {
                ".mp4" => "video/mp4",
                ".mov" => "video/quicktime",
                ".webm" => "video/webm",
                ".m4v" => "video/x-m4v",
                _ => "application/octet-stream"  // 默认二进制流
            };
        }


        /// <summary>
        /// 重新下载
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        [HttpPost("redown")]
        public async Task<IActionResult> ReDownload(ReDownViedoDto dto)
        {
            if (dto == null)
            {
                return ApiResult.Fail("参数错误");
            }
            else
            {
                var result = await douyinVideoService.ReDownloadViedoAsync(dto);
                if (result)
                {
                    return ApiResult.Success(true);
                }
                else
                {
                    return ApiResult.Fail("错误");
                }
            }
        }

        /// <summary>
        /// 批量删除
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        [HttpPost("vdelete/batch")]
        public async Task<IActionResult> BathRealDelete(ReDownViedoDto dto)
        {
            var result = await douyinVideoService.RealDeleteVideos(dto.Ids);
            if (result)
            {
                return ApiResult.Success(true);
            }
            else
            {
                return ApiResult.Fail("错误");
            }
        }


        /// <summary>
        /// 删除视频-不再下载
        /// </summary>
        /// <param name="vid"></param>
        /// <returns></returns>
        [HttpGet("vdelete/{vid}")]
        public async Task<IActionResult> DeleteVideo([FromRoute] string vid)
        {
            if (string.IsNullOrWhiteSpace(vid))
            {
                return ApiResult.Fail("参数错误");
            }
            else
            {
                var res = await douyinVideoService.RealDeleteVideos(new List<string> { vid });
                if (res)
                {
                    return ApiResult.Success("删除成功");
                }
                else
                {
                    return ApiResult.Fail("删除失败");
                }
            }
        }

        /// <summary>
        /// 删除图文作品中的单张本地图片（仅当前这一张，不删除整条作品，也不写防重下名单）。
        /// </summary>
        /// <param name="vid">作品记录Id</param>
        /// <param name="index">图片序号（与 media/{vid}/{index} 同序，从 0 开始）</param>
        [HttpGet("media/delete-image/{vid}/{index}")]
        public async Task<IActionResult> DeleteMediaImage([FromRoute] string vid, [FromRoute] int index)
        {
            if (string.IsNullOrWhiteSpace(vid))
            {
                return ApiResult.Fail("参数错误");
            }

            var (ok, message, remaining) = await douyinVideoService.DeleteImageAsync(vid, index);
            if (!ok)
            {
                return ApiResult.Fail(message);
            }

            return ApiResult.Success(new { remaining });
        }

        /// <summary>
        /// 查询已删除视频列表
        /// </summary>
        /// <returns></returns>
        [HttpGet("vdelete/get")]
        public async Task<IActionResult> GetDeleteVideo()
        {
            return ApiResult.Success(await douyinCommonService.GetDouyinDeleteVideos());
        }
        /// <summary>
        /// 根据博主id删除博主所有视频
        /// </summary>
        /// <param name="uperUid"></param>
        /// <returns></returns>
        [HttpGet("vdelete/byauthor/{uperUid}")]
        public async Task<IActionResult> DeleteByAuthor([FromRoute] string uperUid)
        {
            var videos = await douyinVideoService.GetByAuthorId(uperUid);
            if (videos != null && videos.Any())
            {
                var res = await douyinVideoService.RealDeleteVideos(videos.Select(x => x.Id).ToList());
                if (res)
                {
                    return ApiResult.Success("删除成功");
                }
                else
                {
                    return ApiResult.Fail("删除失败");
                }
            }
            return ApiResult.Fail("未找到该博主视频");
        }

        //private async Task<(bool flowControl, IActionResult value)> BatchDeleteVideos(List<DouyinVideo> videos)
        //{

        //    return (flowControl: true, value: null);
        //}

        /// <summary>
        /// 查询最新N条数据
        /// </summary>
        /// <param name="top"></param>
        /// <returns></returns>
        [HttpGet("top{top}")]
        public async Task<IActionResult> GetLastSyncTop([FromRoute] int top = 5)
        {
            return ApiResult.Success(await douyinVideoService.GetLastSyncTop(top));
        }

        /// <summary>
        /// 删除无效视频记录
        /// </summary>
        /// <returns></returns>
        [HttpGet("removeInvalid")]
        public async Task<IActionResult> RemoveInvalidVideo()
        {
            var data = await douyinVideoService.DeleteInvalidVideo();
            return Ok(data);
        }

        ///// <summary>
        ///// 所有视频重新生成nfo文件
        ///// </summary>
        ///// <returns></returns>
        //[HttpGet("renfo")]
        //public async Task<IActionResult> ReCreateNfo()
        //{
        //    var videos = await douyinVideoService.GetAllAsync();
        //    if (videos == null || videos.Count == 0)
        //    {
        //        return ApiResult.Success("暂无视频数据需要生成NFO文件");
        //    }
        //    _ = Task.Run(async () =>
        //    {
        //        try
        //        {
        //            var totalCount = videos.Count;
        //            foreach (var video in videos)
        //            {
        //                try
        //                {
        //                    NfoFileGenerator.GenerateVideoNfoFile(video);
        //                    Serilog.Log.Information($"刮削视频（Path：{video.VideoSavePath}）生成NFO成功!");
        //                    await Task.Delay(50);
        //                }
        //                catch (Exception singleEx)
        //                {
        //                    Serilog.Log.Error($"刮削视频（Path：{video.VideoSavePath}）生成NFO失败：{singleEx.Message}");
        //                }
        //            }
        //        }
        //        catch (Exception ex)
        //        {
        //            Serilog.Log.Error($"NFO文件生成任务执行异常：{ex.Message}\n{ex.StackTrace}");
        //        }
        //    });

        //    return ApiResult.Success();
        //}



        /// <summary>
        /// 获取7天视频同步趋势数据（曲线图）
        /// </summary>
        /// <returns>7天图表数据列表</returns>
        [HttpGet("chart/{day}")]
        public async Task<IActionResult> Chart([FromRoute] int day = 7)
        {
            try
            {
                var chartData = await douyinVideoService.GetChartData(day);
                return ApiResult.Success(chartData);
            }
            catch (Exception ex)
            {
                return ApiResult.Fail(ex.Message);
            }
        }

        [HttpGet("/Move")]
        public async Task<IActionResult> Move()
        {
            await douyinVideoService.HandOldFolderVideos();

            return ApiResult.Success(DateTime.Now);
        }
    }
}
