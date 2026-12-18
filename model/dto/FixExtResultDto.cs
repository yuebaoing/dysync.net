using System.Collections.Generic;

namespace dy.net.model.dto
{
    /// <summary>存量无后缀文件补扩展名修复结果。</summary>
    public class FixExtResultDto
    {
        /// <summary>本次是否为演练（dryRun，不改名、不写库）。</summary>
        public bool DryRun { get; set; }

        /// <summary>DB 记录中扫描到的无后缀文件数（主路径 + SavedFiles）。</summary>
        public long DbScanned { get; set; }

        /// <summary>按文件头成功判定并补全扩展名的 DB 关联文件数。</summary>
        public long DbRenamed { get; set; }

        /// <summary>DB 无记录的孤儿文件中，成功补全扩展名的文件数（只改磁盘，不建记录）。</summary>
        public long OrphanRenamed { get; set; }

        /// <summary>文件头无法识别、保留无后缀原样的文件数。</summary>
        public long UnknownSkipped { get; set; }

        /// <summary>重命名时目标同名已存在、为避免覆盖而跳过的文件数。</summary>
        public long ConflictSkipped { get; set; }

        /// <summary>DB 中已更新路径（主路径 / SavedFiles）的记录数。</summary>
        public long RecordsUpdated { get; set; }

        /// <summary>正式回写前是否已备份 SQLite 数据库文件。</summary>
        public bool DbBackedUp { get; set; }

        /// <summary>排查/提示明细。</summary>
        public List<string> Messages { get; set; } = new();
    }
}
