namespace dy.net.model.dto
{
    public class DouyinVideoTopDto
    {
        public string Title { get; set; }

        public string Time { get; set; }

        public string Id { get; set; }

        /// <summary>是否图文图片集（运行时按磁盘存活文件判定，不落库）。</summary>
        public bool IsImagePost { get; set; }

        /// <summary>图文作品的图片数量；视频作品为 0。</summary>
        public int ImageCount { get; set; }

    }
}
