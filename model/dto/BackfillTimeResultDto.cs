using System.Collections.Generic;

namespace dy.net.model.dto
{
    /// <summary>历史假发布时间回填结果。</summary>
    public class BackfillTimeResultDto
    {
        /// <summary>本次是否为演练（dryRun，不写库、不写文件）。</summary>
        public bool DryRun { get; set; }

        /// <summary>扫描到的假时间记录数（CreateTime 落在 2026-01-01 00:00:00）。</summary>
        public long FakeTimeScanned { get; set; }

        /// <summary>从接口命中真实发布时间并完成回写的记录数。</summary>
        public long Matched { get; set; }

        /// <summary>接口未能取到真实时间、保留现状的记录数（作品已被删/清空或无权访问，且本地无存活文件可兜底）。</summary>
        public long Unmatched { get; set; }

        /// <summary>接口未命中、以本地文件 mtime（落盘时间）兜底回写发布时间的记录数。</summary>
        public long MtimeBackfilled { get; set; }

        /// <summary>已写入真实发布时间的本地文件数（图片 EXIF / 视频 mvhd / mtime，不重编码）。</summary>
        public long FilesWritten { get; set; }

        /// <summary>按发布年份归档到「作者目录/年份」子目录的文件数（文件名不变，两侧副本各自归档；同名冲突不覆盖）。</summary>
        public long FilesMoved { get; set; }

        /// <summary>喜欢侧接口拉到的作品条目数。</summary>
        public long FavoriteFetched { get; set; }

        /// <summary>关注侧作者主页接口拉到的作品条目数。</summary>
        public long PostFetched { get; set; }

        /// <summary>本地关注表无 sec_uid、经作品详情（detail）反查解析到 sec_uid 的作者数。</summary>
        public long DetailResolved { get; set; }

        /// <summary>排查/提示明细。</summary>
        public List<string> Messages { get; set; } = new();
    }
}
