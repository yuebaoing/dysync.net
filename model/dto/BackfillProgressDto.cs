using System;

namespace dy.net.model.dto
{
    /// <summary>回填历史发布时间的后台任务进度快照。</summary>
    public class BackfillProgressDto
    {
        /// <summary>任务是否仍在运行。</summary>
        public bool Running { get; set; }

        /// <summary>本次是否为演练（dryRun）。</summary>
        public bool DryRun { get; set; }

        /// <summary>当前阶段描述（拉取喜欢作品 / 扫描假时间记录 / 补拉作者主页作品 / 回写元数据…）。</summary>
        public string Phase { get; set; }

        /// <summary>当前阶段已完成项数。</summary>
        public int Done { get; set; }

        /// <summary>当前阶段总项数。</summary>
        public int Total { get; set; }

        /// <summary>补充提示信息。</summary>
        public string Message { get; set; }

        /// <summary>任务完成后的结果（Running=false 时可用）。</summary>
        public BackfillTimeResultDto Result { get; set; }

        /// <summary>失败原因（出错时可用）。</summary>
        public string Error { get; set; }

        /// <summary>开始时间。</summary>
        public DateTime? StartedAt { get; set; }

        /// <summary>结束时间。</summary>
        public DateTime? FinishedAt { get; set; }
    }
}
