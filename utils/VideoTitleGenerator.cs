using dy.net.model.dto;
using System.Text.RegularExpressions;

namespace dy.net.utils
{
    /// <summary>
    /// 视频标题模板生成器
    /// </summary>
    public static class VideoTitleGenerator
    {
        /// <summary>
        /// 根据用户模板和原始数据生成最终标题
        /// </summary>
        /// <param name="template">用户设置的模板（如 "视频_{id}_{VideoTitle}_{ReleaseTime}"）</param>
        /// <param name="data">标题所需的原始数据</param>
        /// <param name="timeFormat">时间字段格式化（默认：yyyy-MM-dd HH:mm:ss）</param>
        /// <param name="emptyPlaceholder">占位符对应数据为空时的替换值（默认：空字符串）</param>
        /// <returns>生成的最终标题</returns>
        /// <exception cref="ArgumentNullException">模板为空时抛出</exception>
        public static string Generate(
            string template,
            VideoTitleDataTemplate data,
            string timeFormat = "yyyyMMdd",
            string emptyPlaceholder = "")
        {
            // 校验入参
            if (string.IsNullOrWhiteSpace(template))
                throw new ArgumentNullException(nameof(template), "标题模板不能为空");
            data ??= new VideoTitleDataTemplate(); // 避免数据为空

            // 1. 定义占位符与数据的映射关系（key：占位符名称，value：格式化后的值）
            var placeholderMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                // 普通字段
                ["Id"] = data.Id.ToString(),
                ["VideoTitle"] = string.IsNullOrWhiteSpace(DouyinFileNameHelper.KeepChineseLettersAndNumbers(data.VideoTitle)) ? emptyPlaceholder : DouyinFileNameHelper.KeepChineseLettersAndNumbers(data.VideoTitle),
                ["FileHash"] = string.IsNullOrWhiteSpace(data.FileHash) ? emptyPlaceholder : data.FileHash,
                ["Resolution"] = string.IsNullOrWhiteSpace(data.Resolution) ? emptyPlaceholder : data.Resolution,
                ["Author"] = string.IsNullOrWhiteSpace(DouyinFileNameHelper.KeepChineseLettersAndNumbers(data.Author)) ? emptyPlaceholder : DouyinFileNameHelper.KeepChineseLettersAndNumbers(data.Author),

                // 时间字段（支持空值处理）
                //["SyncTime"] = data.SyncTime.HasValue ? data.SyncTime.Value.ToString(timeFormat) : emptyPlaceholder,
                ["ReleaseTime"] = data.ReleaseTime.HasValue ? data.ReleaseTime.Value.ToString(timeFormat) : emptyPlaceholder,

                // 文件大小（自动格式化：字节→KB/MB/GB，保留1位小数）
                //["FileSize"] = FormatFileSize(data.FileSize) ?? emptyPlaceholder
            };

            // 2. 正则匹配模板中的占位符（{占位符名称}），并替换
            var regex = new Regex(@"\{(?<key>[a-zA-Z0-9]+)\}", RegexOptions.Compiled);
            var finalTitle = regex.Replace(template, match =>
            {
                var placeholderKey = match.Groups["key"].Value;
                // 存在对应映射则替换，否则保留原占位符（避免替换错误）
                return placeholderMap.TryGetValue(placeholderKey, out var value) ? value : match.Value;
            });

            var fullName = finalTitle.Replace("--", "-");

            if (fullName.Length > 60)
            {
                return fullName.Substring(0, 60);
            }
            else
            {
                return fullName;
            }
        }

        /// <summary>
        /// 清洗展示标题：去掉开头的「昵称段_账号/ID段_」前缀（可能残留纯账号段）与尾部多图序号，只保留作品标题。
        /// 落盘文件名固定为「昵称_账号ID_标题」；历史记录作者名带空格/重复昵称，与文件名首段口径不一致，
        /// 因此不依赖作者名精确匹配，按通用段结构剥离前两段，再兜底剥残留的作者 ID 段。
        /// </summary>
        public static string CleanDisplayTitle(string title, string author, string authorId)
        {
            if (string.IsNullOrWhiteSpace(title)) return title ?? string.Empty;
            var t = title.Trim();

            // 1) 优先按已知作者名精确剥离（兼容 @昵称_ID_标题 的规范口径）
            var matched = false;
            if (!string.IsNullOrWhiteSpace(author))
            {
                var exact = "^@?" + Regex.Escape(author.Trim()) + "_[^_]+_";
                var next = Regex.Replace(t, exact, string.Empty);
                if (next != t) { t = next; matched = true; }
            }

            // 2) 未命中（作者名口径不一致）时，按通用结构剥离开头两段：昵称段 + 账号/ID 段
            if (!matched)
            {
                t = Regex.Replace(t, @"^@?[^_]+_[^_]+_", string.Empty);
            }

            // 3) 四段口径（作品ID_昵称_ID_标题）残留的作者 ID 段继续剥掉
            if (!string.IsNullOrWhiteSpace(authorId))
            {
                t = Regex.Replace(t, "^" + Regex.Escape(authorId.Trim()) + "_", string.Empty);
            }

            // 尾部多图序号（_1 / _12），保留作品标题本身的结尾数字
            t = Regex.Replace(t, @"_\d{1,2}$", string.Empty);

            return t.Trim(' ', '_');
        }
    }
}
