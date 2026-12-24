using dy.net.model.entity;
using dy.net.service;
using Xunit;

namespace dy.net.tests.Integration;

public class SqliteBackupServiceTests : SqliteTestBase
{
    [Fact]
    public async Task Export_then_validate_should_create_consistent_business_database()
    {
        var backupService = new SqliteBackupService(Db);

        var backupPath = await backupService.CreateSnapshotAsync();
        try
        {
            Assert.True(new FileInfo(backupPath).Length > 0);
            await backupService.ValidateBackupAsync(backupPath);
        }
        finally
        {
            if (File.Exists(backupPath)) File.Delete(backupPath);
        }
    }

    [Fact]
    public async Task Validate_should_reject_non_sqlite_file()
    {
        var backupService = new SqliteBackupService(Db);
        var invalidPath = Path.Combine(Path.GetTempPath(), $"not-sqlite-{Guid.NewGuid():N}.db");
        await File.WriteAllTextAsync(invalidPath, "this is not a sqlite database");

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => backupService.ValidateBackupAsync(invalidPath));
            Assert.Contains("SQLite", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(invalidPath)) File.Delete(invalidPath);
        }
    }

    [Fact]
    public async Task Restore_should_replace_database_and_preserve_previous_file()
    {
        var backupService = new SqliteBackupService(Db);
        const string videoId = "backup-restore-video";

        await Db.Insertable(new DouyinVideo { Id = videoId }).ExecuteCommandAsync();
        var backupPath = await backupService.CreateSnapshotAsync();

        try
        {
            await Db.Deleteable<DouyinVideo>()
                .Where(x => x.Id == videoId)
                .ExecuteCommandAsync();

            Assert.Equal(0, await Db.Queryable<DouyinVideo>().CountAsync(x => x.Id == videoId));

            var result = await backupService.RestoreAsync(backupPath);

            Assert.True(File.Exists(result.RestoredPath));
            Assert.False(string.IsNullOrWhiteSpace(result.PreviousDatabasePath));
            Assert.True(File.Exists(result.PreviousDatabasePath));

            var restoredCount = await Db.Queryable<DouyinVideo>()
                .CountAsync(x => x.Id == videoId);
            Assert.Equal(1, restoredCount);
        }
        finally
        {
            if (File.Exists(backupPath)) File.Delete(backupPath);
        }
    }
}
