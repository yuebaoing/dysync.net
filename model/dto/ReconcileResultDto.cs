using System.Collections.Generic;

namespace dy.net.model.dto
{
    /// <summary>磁盘与数据库对账结果。</summary>
    public class ReconcileResultDto
    {
        /// <summary>从磁盘补建的作品记录数（磁盘有、数据库缺失）。</summary>
        public long AddedGroups { get; set; }

        /// <summary>清理掉的数据库记录数（磁盘已无文件）。</summary>
        public long RemovedRecords { get; set; }

        /// <summary>部分文件丢失、已修正记录文件清单与大小的记录数。</summary>
        public long RepairedRecords { get; set; }

        /// <summary>对账后数据库记录总数。</summary>
        public long TotalRecords { get; set; }

        /// <summary>磁盘扫描到的媒体文件总数。</summary>
        public long TotalDiskFiles { get; set; }

        /// <summary>按类型分组的对账后记录数。</summary>
        public Dictionary<string, long> TypeCounts { get; set; } = new();

        /// <summary>未能归属到作品、被跳过的文件路径（便于排查）。</summary>
        public List<string> SkippedFiles { get; set; } = new();
    }
}
