using System.Data.Common;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using SqlSugar;

namespace dy.net.service;

/// <summary>
/// SQLite 整库备份与恢复。仅处理本机 SQLite 数据文件；
/// MySQL/PostgreSQL 等外部数据库应使用数据库原生备份工具。
/// </summary>
public sealed class SqliteBackupService
{
    private readonly ISqlSugarClient _db;

    public SqliteBackupService(ISqlSugarClient db)
    {
        _db = db;
    }

    public bool IsSqlite =>
        _db.CurrentConnectionConfig?.DbType == DbType.Sqlite;

    /// <summary>
    /// 使用 VACUUM INTO 生成事务一致的 SQLite 快照。
    /// 返回的文件由调用方负责删除或通过 DeleteOnClose 流自动清理。
    /// </summary>
    public async Task<string> CreateSnapshotAsync(string targetPath = null)
    {
        EnsureSqlite();
        var dbPath = GetCurrentFilePath();
        if (!File.Exists(dbPath))
        {
            throw new InvalidOperationException($"当前 SQLite 数据文件不存在：{dbPath}");
        }

        targetPath ??= Path.Combine(
            Path.GetDirectoryName(dbPath)!,
            $"dy-backup-{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}.sqlite");

        var targetDir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }

        // VACUUM INTO 的文件名是 SQL 字符串字面量，不能使用参数占位符；
        // 路径由服务端生成，这里仍转义单引号以避免路径中出现引号时破坏语句。
        var escapedPath = targetPath.Replace("'", "''");
        await _db.Ado.ExecuteCommandAsync($"VACUUM INTO '{escapedPath}';");

        if (!File.Exists(targetPath) || new FileInfo(targetPath).Length == 0)
        {
            throw new InvalidOperationException("SQLite 快照生成失败：输出文件为空或不存在");
        }

        return targetPath;
    }

    /// <summary>
    /// 校验上传文件确实是可打开、完整性检查通过且包含本应用业务表的 SQLite 库。
    /// </summary>
    public async Task ValidateBackupAsync(string backupPath)
    {
        EnsureSqlite();

        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
        {
            throw new InvalidOperationException("备份文件不存在或上传未完成");
        }

        var fileInfo = new FileInfo(backupPath);
        if (fileInfo.Length < 1024)
        {
            throw new InvalidOperationException("备份文件过小，不像是完整的 dysync 数据库备份");
        }

        var expectedHeader = Encoding.ASCII.GetBytes("SQLite format 3\0");
        var actualHeader = new byte[expectedHeader.Length];
        await using (var stream = File.OpenRead(backupPath))
        {
            var read = await stream.ReadAsync(actualHeader.AsMemory(0, actualHeader.Length));
            if (read < expectedHeader.Length || !expectedHeader.SequenceEqual(actualHeader))
            {
                throw new InvalidOperationException("文件头不是 SQLite 格式，请选择系统导出的 .sqlite 数据库备份");
            }
        }

        var connectionType = _db.Ado.Connection.GetType();
        DbConnection connection = null;
        try
        {
            connection = (DbConnection)Activator.CreateInstance(
                connectionType,
                $"Data Source={backupPath};Mode=ReadOnly");
            await connection.OpenAsync();

            string integrity;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA integrity_check;";
                integrity = Convert.ToString(await command.ExecuteScalarAsync());
            }

            if (!string.Equals(integrity?.Trim(), "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"备份文件完整性检查未通过：{integrity}");
            }

            var knownTableCount = 0;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = @"
SELECT COUNT(*)
FROM sqlite_master
WHERE type = 'table'
  AND name IN (
      'dy_app_config',
      'dy_cookie',
      'dy_follow',
      'dy_collect_cate',
      'dy_collect_video',
      'dy_rd_video',
      'login_user_info'
  );";
                knownTableCount = Convert.ToInt32(await command.ExecuteScalarAsync());
            }

            if (knownTableCount <= 0)
            {
                throw new InvalidOperationException("备份中没有找到 dysync 业务表，可能选择了错误的数据库文件");
            }
        }
        catch (TargetInvocationException ex) when (ex.InnerException != null)
        {
            throw new InvalidOperationException("无法打开 SQLite 备份文件：" + ex.InnerException.Message, ex.InnerException);
        }
        finally
        {
            if (connection != null)
            {
                await connection.DisposeAsync();
            }
            ClearSqlitePool(connectionType);
        }
    }

    /// <summary>
    /// 用已校验的备份替换当前 SQLite 主库。调用方应先停止后台任务，
    /// 替换成功后尽快重启进程，避免旧连接池继续访问已换名的文件。
    /// </summary>
    public async Task<SqliteRestoreResult> RestoreAsync(string uploadedBackupPath)
    {
        EnsureSqlite();
        await ValidateBackupAsync(uploadedBackupPath);

        var targetPath = GetCurrentFilePath();
        var targetDir = Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(targetDir))
        {
            throw new InvalidOperationException("无法解析当前 SQLite 数据库目录");
        }
        Directory.CreateDirectory(targetDir);

        var stamp = $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}";
        var incomingPath = Path.Combine(targetDir, $".restore-incoming-{Guid.NewGuid():N}.sqlite");
        var replacedMainPath = Path.Combine(targetDir, $"{Path.GetFileName(targetPath)}.pre-restore-{stamp}");

        File.Copy(uploadedBackupPath, incomingPath, overwrite: true);
        try
        {
            // 复制到目标目录后再次校验，避免临时目录与数据库目录之间复制不完整。
            await ValidateBackupAsync(incomingPath);

            try
            {
                await _db.Ado.ExecuteCommandAsync("PRAGMA wal_checkpoint(TRUNCATE);");
            }
            catch (Exception ex)
            {
                // 即使 checkpoint 失败，下面会把 -wal/-shm 一起移走保留，不直接删除。
                Serilog.Log.Warning(ex, "SQLite 恢复前 checkpoint 失败，将一并保留 WAL 文件");
            }

            var connectionType = _db.Ado.Connection.GetType();
            ClearSqlitePool(connectionType);

            var movedSidecars = new List<string>();
            if (File.Exists(targetPath))
            {
                File.Move(targetPath, replacedMainPath, overwrite: true);
                movedSidecars.Add(replacedMainPath);
            }

            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var sidecar = targetPath + suffix;
                if (File.Exists(sidecar))
                {
                    var backupSidecar = replacedMainPath + suffix;
                    File.Move(sidecar, backupSidecar, overwrite: true);
                    movedSidecars.Add(backupSidecar);
                }
            }

            try
            {
                File.Move(incomingPath, targetPath, overwrite: true);
            }
            catch
            {
                // 替换新库失败时尽量把旧库和 WAL/SHM 移回，避免留下“主库不存在”的状态。
                if (File.Exists(replacedMainPath))
                {
                    File.Move(replacedMainPath, targetPath, overwrite: true);
                }

                foreach (var suffix in new[] { "-wal", "-shm" })
                {
                    var backupSidecar = replacedMainPath + suffix;
                    if (File.Exists(backupSidecar))
                    {
                        File.Move(backupSidecar, targetPath + suffix, overwrite: true);
                    }
                }
                throw;
            }

            return new SqliteRestoreResult
            {
                RestoredPath = targetPath,
                PreviousDatabasePath = File.Exists(replacedMainPath) ? replacedMainPath : null,
                PreservedSidecarPaths = movedSidecars
                    .Where(p => !string.Equals(p, replacedMainPath, StringComparison.OrdinalIgnoreCase))
                    .ToList()
            };
        }
        finally
        {
            if (File.Exists(incomingPath))
            {
                try { File.Delete(incomingPath); } catch { /* 临时文件清理失败不影响恢复结果 */ }
            }
        }
    }

    public string GetCurrentFilePath()
    {
        EnsureSqlite();

        var connectionString = _db.CurrentConnectionConfig?.ConnectionString ?? string.Empty;
        var match = Regex.Match(
            connectionString,
            @"(?:^|;)\s*(?:Data Source|DataSource|Filename)\s*=\s*(?:""(?<path>[^""]*)""|'(?<path>[^']*)'|(?<path>[^;]+))",
            RegexOptions.IgnoreCase);

        var path = match.Success ? match.Groups["path"].Value.Trim() : string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = "dy.sqlite";
        }

        if (path.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("内存 SQLite 数据库不支持文件备份恢复");
        }

        if (!Path.IsPathRooted(path))
        {
            path = Path.GetFullPath(path, Directory.GetCurrentDirectory());
        }

        return path;
    }

    private void EnsureSqlite()
    {
        if (!IsSqlite)
        {
            throw new InvalidOperationException("当前数据库不是 SQLite，文件备份恢复不可用；MySQL/PostgreSQL 请使用数据库原生备份工具");
        }
    }

    private static void ClearSqlitePool(Type connectionType)
    {
        try
        {
            var clearMethod = connectionType.GetMethod(
                "ClearAllPools",
                BindingFlags.Public | BindingFlags.Static,
                Type.DefaultBinder,
                Type.EmptyTypes,
                null);
            clearMethod?.Invoke(null, null);
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "清理 SQLite 连接池失败，将继续尝试文件替换");
        }
    }
}

public sealed class SqliteRestoreResult
{
    public string RestoredPath { get; set; } = string.Empty;
    public string PreviousDatabasePath { get; set; }
    public List<string> PreservedSidecarPaths { get; set; } = new();
}
