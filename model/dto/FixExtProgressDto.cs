using System;

namespace dy.net.model.dto
{
    /// <summary>补后缀后台任务进度快照。</summary>
    public class FixExtProgressDto
    {
        /// <summary>任务是否仍在运行。</summary>
        public bool Running { get; set; }

        /// <summary>本次是否为演练（dryRun）。</summary>
        public bool DryRun { get; set; }

        /// <summary>当前阶段描述（扫描 DB 记录 / 扫描磁盘孤儿 / 重命名补全 / 回写数据库…）。</summary>
        public string Phase { get; set; }

        /// <summary>当前阶段已完成项数。</summary>
        public int Done { get; set; }

        /// <summary>当前阶段总项数。</summary>
        public int Total { get; set; }

        /// <summary>补充提示信息。</summary>
        public string Message { get; set; }

        /// <summary>任务完成后的结果（Running=false 时可用）。</summary>
        public FixExtResultDto Result { get; set; }

        /// <summary>失败原因（出错时可用）。</summary>
        public string Error { get; set; }

        /// <summary>开始时间。</summary>
        public DateTime? StartedAt { get; set; }

        /// <summary>结束时间。</summary>
        public DateTime? FinishedAt { get; set; }
    }
}
