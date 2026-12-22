using ClockSnowFlake;
using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.model.response;
using dy.net.repository;
using dy.net.utils;
using SqlSugar;

namespace dy.net.service
{
    public class DouyinFollowService
    {

        private readonly DouyinFollowRepository _followRepository;

        public DouyinFollowService(DouyinFollowRepository followRepository)
        {
            _followRepository = followRepository;
        }



        public async Task<List<DouyinFollowGroupDto>> GetGroupByCookieAsync()
        {
            return await _followRepository.GetDouyinFollowGroup();
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="followed"></param>
        /// <returns></returns>
        public async Task<bool> AddAsync(DouyinFollowed followed)
        {
            var foll = await _followRepository.GetFirstAsync(x => x.SecUid == followed.SecUid && x.mySelfId == followed.mySelfId);
            if (foll != null)
            {
                return false;
            }
            followed.Id = IdGener.GetLong().ToString();
            followed.LastSyncTime = DateTime.UtcNow;
            followed.IsNoFollowed = true;
            return await _followRepository.InsertAsync(followed);
        }

        /// <summary>
        /// 
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        public async Task<(List<DouyinFollowed> list, int totalCount)> GetPagedAsync(FollowRequestDto dto)
        {
            return await _followRepository.GetPagedAsync(dto);
        }

        /// <summary>按账号统计真实关注 / 非关注补录两类总数（不受搜索与同步开关影响）。</summary>
        public async Task<(int FollowedTotal, int NonFollowedTotal)> GetKindCountsAsync(string mySelfId)
        {
            return await _followRepository.GetKindCountsAsync(mySelfId);
        }

        /// <summary>
        /// 获取所有手动添加的非关注者
        /// </summary>
        /// <returns></returns>
        public async Task<List<DouyinFollowed>> GetHandFollows()
        {
            return await _followRepository.GetListAsync(x => x.IsNoFollowed);
        }
        /// <summary>
        /// 导入非关注
        /// </summary>
        /// <param name="douyinFolloweds"></param>
        /// <returns></returns>
        public async Task<bool> AddHandFollows(List<DouyinFollowed> douyinFolloweds)
        {
            if (douyinFolloweds == null || !douyinFolloweds.Any()) return false;

            var ids = douyinFolloweds.Select(x => x.Id).Distinct().ToList();
            var existingFolloweds = await _followRepository.GetListAsync(x => ids.Contains(x.Id));

            var toAddList = douyinFolloweds
                .Where(x => !existingFolloweds.Any(e => e.Id == x.Id))
                .ToList();

            // 批量更新：先整理需要更新的实体
            var toUpdateEntities = new List<DouyinFollowed>();
            foreach (var updateItem in douyinFolloweds)
            {
                var existingItem = existingFolloweds.FirstOrDefault(e => e.Id == updateItem.Id);
                if (existingItem != null)
                {
                    toUpdateEntities.Add(updateItem);
                }
            }

            int operateCount = 0;
            // 批量新增
            if (toAddList.Any())
            {
                operateCount += await _followRepository.InsertRangeAsync(toAddList);
            }
            // 批量更新
            if (toUpdateEntities.Any())
            {
                await _followRepository.UpdateRangeAsync(toUpdateEntities);
                operateCount += toUpdateEntities.Count;
            }

            return operateCount > 0;
        }
        /// <summary>
        /// 
        /// </summary>
        /// <param name="followInfos"></param>
        /// <param name="ck"></param>
        /// <returns></returns>
        public async Task<(int add, int update, bool succ)> Sync(List<FollowingsItem> followInfos, DouyinCookie ck)
        {
            return await _followRepository.Sync(followInfos, ck);
        }

        public async Task<DouyinFollowed> GetByUperId(string uperId, string myUid)
        {
            return await _followRepository.GetBySecUId(uperId, myUid);
        }

        /// <summary>按作者标识（数字 uid 或抖音号）查本地关注记录，取已存 sec_uid。</summary>
        public async Task<DouyinFollowed> GetByAuthorId(string authorId)
        {
            return await _followRepository.GetByAuthorId(authorId);
        }

        /// <summary>
        /// 回填/detail 反查成功后补录作者到关注表（IsNoFollowed 标记非关注），供后续同步资料/头像与下次回填本地命中复用。
        /// 同 sec_uid 已存在则跳过；本地按 uid/抖音号已有记录则补齐 SecUid 等字段；否则新增。
        /// </summary>
        /// <returns>true 表示新增或更新落库；false 表示已存在无需写。</returns>
        public async Task<bool> UpsertResolvedAuthorAsync(Author author, string myUserId)
        {
            if (author == null || string.IsNullOrWhiteSpace(author.SecUid) || string.IsNullOrWhiteSpace(myUserId))
            {
                return false;
            }

            // 1) 同 sec_uid 已存在（不区分账号），跳过避免重复。
            var bySec = await _followRepository.GetBySecUId(author.SecUid);
            if (bySec != null) return false;

            var douyinNo = !string.IsNullOrWhiteSpace(author.UniqueId) ? author.UniqueId : author.ShortId;
            var avatar = author.AvatarLarger?.UrlList?.FirstOrDefault()
                         ?? author.AvatarThumb?.UrlList?.FirstOrDefault()
                         ?? "";

            // 2) 本地按 uid / 抖音号已有记录（可能 SecUid 为空），补齐字段。
            var byId = await _followRepository.GetByAuthorId(author.Uid)
                       ?? await _followRepository.GetByAuthorId(douyinNo);
            if (byId != null)
            {
                byId.SecUid = author.SecUid;
                if (!string.IsNullOrWhiteSpace(author.Uid)) byId.UperId = author.Uid;
                if (!string.IsNullOrWhiteSpace(douyinNo)) byId.DouyinNo = douyinNo;
                if (!string.IsNullOrWhiteSpace(author.Nickname)) byId.UperName = author.Nickname;
                if (!string.IsNullOrWhiteSpace(avatar)) byId.UperAvatar = avatar;
                byId.LastSyncTime = DateTime.UtcNow;
                return await _followRepository.Update(byId);
            }

            // 3) 全新新增，标记非关注（反查补录，未开启同步）。
            var displayName = !string.IsNullOrWhiteSpace(author.Nickname) ? author.Nickname
                              : (!string.IsNullOrWhiteSpace(douyinNo) ? douyinNo : author.Uid)
                              ?? author.SecUid;
            var entity = new DouyinFollowed
            {
                Id = IdGener.GetLong().ToString(),
                SecUid = author.SecUid,
                UperName = displayName,
                UperAvatar = avatar,
                mySelfId = myUserId,
                UperId = author.Uid,
                DouyinNo = douyinNo,
                Signature = author.Signature ?? "",
                IsNoFollowed = true,
                OpenSync = false,
                FullSync = false,
                LastSyncTime = DateTime.UtcNow,
                SavePath = DouyinFileNameHelper.SanitizeLinuxFileName(displayName, author.Uid ?? douyinNo, true)
            };
            return await _followRepository.InsertAsync(entity);
        }

        public async Task<DouyinFollowed> GetAuthorProfileAsync(string uperId, string uperName)
        {
            if (!string.IsNullOrWhiteSpace(uperId))
            {
                var byId = await _followRepository.GetFirstAsync(x => x.UperId == uperId);
                if (byId != null) return byId;
            }

            if (!string.IsNullOrWhiteSpace(uperName))
            {
                return await _followRepository.GetFirstAsync(x => x.UperName == uperName);
            }

            return null;
        }

        internal async Task<List<DouyinFollowed>> GetByUperIds(IEnumerable<string> uperIds, string myUid)
        {
            var ids = uperIds?
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct()
                .ToList() ?? new List<string>();

            if (!ids.Any() || string.IsNullOrWhiteSpace(myUid))
            {
                return new List<DouyinFollowed>();
            }

            return await _followRepository.GetListAsync(x => x.mySelfId == myUid && ids.Contains(x.UperId));
        }

        /// <summary>
        /// 打开或关闭同步
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        public async Task<bool> OpenOrCloseSync(FollowUpdateDto dto)
        {

            var followdOpendCount = await _followRepository.CountAsync(x => x.FullSync);
            if (followdOpendCount > 20 && dto.FullSync)
            {
                //throw new Exception("抱歉，为了减少被风控的可能，关注列表最多同时开启20个全量同步");
                Serilog.Log.Information("为了减少被风控的可能，尽量不要同时开启这么多，虽然没限制！！！");
            }

            var followed = await _followRepository.GetByIdAsync(dto.Id);
            if (followed != null)
            {
                followed.OpenSync = dto.OpenSync;
                followed.FullSync = dto.OpenSync && dto.FullSync;
                followed.SavePath = dto.SavePath;
                followed.DownloadOriginalQuality = dto.DownloadOriginalQuality;
                return await _followRepository.Update(followed);
            }
            return false;
        }



        public async Task<bool> DeleteFollow(FollowUpdateDto dto)
        {
            return await _followRepository.DeleteByIdAsync(dto.Id);
        }


        /// <summary>
        /// 打开或关闭同步
        /// </summary>
        /// <param name="dto"></param>
        /// <returns></returns>
        public async Task<bool> OpenOrCloseFullSync(FollowUpdateDto dto)
        {
            return await OpenOrCloseSync(dto);
        }

        /// <summary>
        /// 获取需要同步的关注列表
        /// </summary>
        /// <returns></returns>
        public async Task<List<DouyinFollowed>> GetSyncFollows(string userUserId)
        {
            return await _followRepository.GetSyncFollows(userUserId);
        }

    }
}
