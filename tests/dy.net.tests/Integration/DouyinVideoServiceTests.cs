using dy.net.model.dto;
using dy.net.model.entity;
using dy.net.repository;
using dy.net.service;
using Newtonsoft.Json;
using Xunit;

namespace dy.net.tests.Integration;

public class DouyinVideoServiceTests : SqliteTestBase
{
    [Fact]
    public async Task ReDownloadRestartsCustomFolderScanBeforeDefaultCollectCanDownload()
    {
        var source = Path.GetTempFileName();
        try
        {
            var service = CreateService();
            var video = MakeVideo(910);
            video.VideoSavePath = source;
            Assert.True(await service.BatchInsertOrUpdate(new() { video }));
            await Db.Insertable(new DouyinCollectCate
            {
                Id = "folder", CookieId = video.CookieId, XId = "remote", Name = "test", Sync = true,
                CateType = VideoTypeEnum.dy_custom_collect, AutoExportAudio = true,
                SyncBoundaryAwemeId = "old", SyncHistoryComplete = true, SyncReadyForDefault = true
            }).ExecuteCommandAsync();
            Assert.True(await service.ReDownloadViedoAsync(new() { Ids = new() { video.Id } }));
            var category = await Db.Queryable<DouyinCollectCate>().InSingleAsync("folder");
            Assert.Null(category.SyncBoundaryAwemeId);
            Assert.False(category.SyncHistoryComplete);
            Assert.False(category.SyncReadyForDefault);
            Assert.True(category.AutoExportAudio);
        }
        finally { File.Delete(source); }
    }

    public DouyinVideoServiceTests()
    {
        // 生产环境在启动阶段（Program.cs InitializeDatabaseAsync）初始化统计行；
        // 夹具必须复制该前置，否则统计 guard 会取消所有视频变更
        new DouyinVideoStatisticsService(Db).EnsureInitializedAsync().GetAwaiter().GetResult();
    }

    private DouyinVideoService CreateService()
    {
        var videoRepo = new DouyinVideoRepository(Db);
        var cookieRepo = new DouyinCookieRepository(Db);
        var statistics = new DouyinVideoStatisticsService(Db);
        return new DouyinVideoService(videoRepo, cookieRepo, Db, statistics);
    }

    private static DouyinVideo MakeVideo(int i) => new()
    {
        Id = "v" + i,
        AwemeId = "aweme-" + i,
        VideoTitle = "视频标题" + i,
        VideoTitleSimplify = "标题" + i,
        Author = "作者甲",
        AuthorId = "author-1",
        AuthorAvatarUrl = "",
        Tag1 = "收藏",
        ViedoType = VideoTypeEnum.dy_collects,
        FileSize = 100,
        FileHash = "hash-" + i,
        VideoSavePath = "/app/collect/v" + i + ".mp4",
        VideoCoverSavePath = "/app/collect/v" + i + ".jpg",
        SyncTime = DateTime.Now,
        CreateTime = DateTime.Now,
        CookieId = "ck1"
    };

    [Fact]
    public async Task CollectionPromotionUpdatesCategoryWithoutChangingIdentity()
    {
        var service = CreateService();
        var old = MakeVideo(80);
        Assert.True(await service.BatchInsertOrUpdate(new() { old }));
        var updated = MakeVideo(80);
        updated.Id = "new-attempt";
        updated.ViedoType = VideoTypeEnum.dy_custom_collect;
        updated.CateId = "folder-1";
        updated.CateXId = "dy-folder-1";
        updated.VideoSavePath = "/custom/folder/video.mp4";
        Assert.True(await service.BatchInsertOrUpdate(new() { updated, updated }));
        var saved = await Db.Queryable<DouyinVideo>().SingleAsync(x => x.AwemeId == old.AwemeId);
        Assert.Equal(old.Id, saved.Id);
        Assert.Equal(updated.CateId, saved.CateId);
        Assert.Equal(updated.CateXId, saved.CateXId);
        Assert.Equal(updated.VideoSavePath, saved.VideoSavePath);
        Assert.Equal(VideoTypeEnum.dy_custom_collect, saved.ViedoType);
    }
    [Fact]
    public async Task BatchInsertOrUpdate_EmptyList_ReturnsTrue()
    {
        var svc = CreateService();
        Assert.True(await svc.BatchInsertOrUpdate(new List<DouyinVideo>()));
    }

    [Fact]
    public async Task BatchInsertOrUpdate_Insert_StatisticsStayConsistent()
    {
        var svc = CreateService();
        var videos = new List<DouyinVideo> { MakeVideo(1), MakeVideo(2), MakeVideo(3) };

        Assert.True(await svc.BatchInsertOrUpdate(videos));

        var stats = await svc.GetStatics();
        Assert.Equal(3, stats.VideoCount);      // 总数一致
        Assert.Equal(3, stats.CollectCount);    // 收藏类型一致（dy_collects）
        Assert.Equal(1, stats.AuthorCount);     // 同一作者计 1
        Assert.Equal(1, stats.CategoryCount);   // 同一 Tag1 分类计 1

        var roundtrip = await svc.GetByAwemeId("aweme-2");
        Assert.NotNull(roundtrip);
        Assert.Equal("视频标题2", roundtrip.VideoTitle);
    }

    [Fact]
    public async Task BatchInsertOrUpdate_ReinsertSameAwemeIds_NoDuplicates()
    {
        var svc = CreateService();
        await svc.BatchInsertOrUpdate(new List<DouyinVideo> { MakeVideo(1), MakeVideo(2) });

        // 同 AwemeId 再次写入走更新路径，不产生重复记录
        Assert.True(await svc.BatchInsertOrUpdate(new List<DouyinVideo> { MakeVideo(1), MakeVideo(2) }));

        var stats = await svc.GetStatics();
        Assert.Equal(2, stats.VideoCount);
    }

    [Fact]
    public async Task DeleteById_StatisticsDecreaseConsistently()
    {
        var svc = CreateService();
        await svc.BatchInsertOrUpdate(new List<DouyinVideo> { MakeVideo(1), MakeVideo(2), MakeVideo(3) });

        Assert.True(await svc.DeleteById("v2"));

        var stats = await svc.GetStatics();
        Assert.Equal(2, stats.VideoCount);      // 删除后统计同步减少
        Assert.Equal(2, stats.CollectCount);
        Assert.Null(await svc.GetByAwemeId("aweme-2"));
    }

    [Fact]
    public async Task BatchInsertOrUpdate_SameBusinessKeyDuplicates_ConvergeToNewerPrimary()
    {
        var svc = CreateService();
        var sharedFile = Path.GetTempFileName();
        try
        {
            var older = MakeVideo(901);
            older.Id = "dup-a";
            older.VideoSavePath = sharedFile;
            older.SavedFiles = JsonConvert.SerializeObject(new[] { sharedFile });

            var newer = MakeVideo(901);
            newer.Id = "dup-b";
            newer.FileSize = older.FileSize + 1;
            newer.SyncTime = older.SyncTime.AddSeconds(1);
            newer.VideoSavePath = sharedFile;
            newer.SavedFiles = JsonConvert.SerializeObject(new[] { sharedFile });

            await Db.Insertable(new List<DouyinVideo> { older, newer }).ExecuteCommandAsync();
            // 直接播种绕过了统计差量，先按生产对账口径重建，避免统计 guard 把正常扣减判成负数。
            await new DouyinVideoStatisticsService(Db).RebuildAsync();

            var incoming = MakeVideo(901);
            incoming.VideoSavePath = sharedFile;
            incoming.SavedFiles = JsonConvert.SerializeObject(new[] { sharedFile });

            Assert.True(await svc.BatchInsertOrUpdate(new List<DouyinVideo> { incoming }));

            var rows = await Db.Queryable<DouyinVideo>()
                .Where(x => x.AwemeId == "aweme-901")
                .ToListAsync();
            Assert.Single(rows);
            Assert.Equal("dup-b", rows[0].Id);

            var stats = await svc.GetStatics();
            Assert.Equal(1, stats.VideoCount);
        }
        finally { File.Delete(sharedFile); }
    }

    [Fact]
    public async Task BatchInsertOrUpdate_DifferentVideoTypeRows_AreNotMergedAsDuplicates()
    {
        var svc = CreateService();
        var favoriteFile = Path.GetTempFileName();
        var followFile = Path.GetTempFileName();
        try
        {
            var favorite = MakeVideo(902);
            favorite.Id = "type-favorite";
            favorite.ViedoType = VideoTypeEnum.dy_favorite;
            favorite.VideoSavePath = favoriteFile;
            favorite.SavedFiles = JsonConvert.SerializeObject(new[] { favoriteFile });

            var follow = MakeVideo(902);
            follow.Id = "type-follow";
            follow.ViedoType = VideoTypeEnum.dy_follows;
            follow.VideoSavePath = followFile;
            follow.SavedFiles = JsonConvert.SerializeObject(new[] { followFile });

            await Db.Insertable(new List<DouyinVideo> { favorite, follow }).ExecuteCommandAsync();
            await new DouyinVideoStatisticsService(Db).RebuildAsync();

            // 入参为收藏类型；旧逻辑会把同 AwemeId 行一起覆盖更新，但不同业务键的行不得被当重复删除。
            var incoming = MakeVideo(902);
            incoming.ViedoType = VideoTypeEnum.dy_favorite;
            incoming.VideoSavePath = favoriteFile;
            incoming.SavedFiles = JsonConvert.SerializeObject(new[] { favoriteFile });

            Assert.True(await svc.BatchInsertOrUpdate(new List<DouyinVideo> { incoming }));

            var rows = await Db.Queryable<DouyinVideo>()
                .Where(x => x.AwemeId == "aweme-902")
                .ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, x => x.Id == "type-favorite");
            Assert.Contains(rows, x => x.Id == "type-follow");

            var stats = await svc.GetStatics();
            Assert.Equal(2, stats.VideoCount);
        }
        finally
        {
            File.Delete(favoriteFile);
            File.Delete(followFile);
        }
    }

    [Fact]
    public async Task BatchInsertOrUpdate_SameKeyDuplicateWithUniqueAliveFile_IsNotAutoDeleted()
    {
        var svc = CreateService();
        var fileA = Path.GetTempFileName();
        var fileB = Path.GetTempFileName();
        try
        {
            var rowA = MakeVideo(903);
            rowA.Id = "unique-a";
            rowA.VideoSavePath = fileA;
            rowA.SavedFiles = JsonConvert.SerializeObject(new[] { fileA });

            var rowB = MakeVideo(903);
            rowB.Id = "unique-b";
            rowB.VideoSavePath = fileB;
            rowB.SavedFiles = JsonConvert.SerializeObject(new[] { fileB });

            await Db.Insertable(new List<DouyinVideo> { rowA, rowB }).ExecuteCommandAsync();
            await new DouyinVideoStatisticsService(Db).RebuildAsync();

            var incoming = MakeVideo(903);
            incoming.VideoSavePath = fileA;
            incoming.SavedFiles = JsonConvert.SerializeObject(new[] { fileA });

            Assert.True(await svc.BatchInsertOrUpdate(new List<DouyinVideo> { incoming }));

            // 冗余行仍持有主行没有的存活物理文件（新旧目录各一份），保守跳过删除，等待清单合并/人工迁移。
            var count = await Db.Queryable<DouyinVideo>()
                .Where(x => x.AwemeId == "aweme-903")
                .CountAsync();
            Assert.Equal(2, count);
        }
        finally
        {
            File.Delete(fileA);
            File.Delete(fileB);
        }
    }
}
