using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace dy.net.utils
{
    /// <summary>
    /// 复刻现有 Python 工具的目录名 / 文件名清洗与拼装规则。
    /// 非法字符替换为下划线，保留空格；作者目录按「昵称@账号」，账号段不被截断。
    /// </summary>
    public static class MediaNameBuilder
    {
        // 与 Python sanitize_filename 一致：非法字符与换行/制表类控制字符 → 下划线
        private static readonly Regex InvalidChars = new Regex(@"[\\/:*?""<>|\r\n\t\v\f]");

        /// <summary>清洗单个名称段。保留空格；首尾去 `. `；空值回退默认名；超长按长度截断。</summary>
        public static string Sanitize(string name, int maxLen = 60)
        {
            if (string.IsNullOrWhiteSpace(name)) return "douyin_video";
            var s = InvalidChars.Replace(name, "_").Trim().Trim('.', ' ');
            if (string.IsNullOrWhiteSpace(s)) return "douyin_video";
            if (maxLen > 0 && s.Length > maxLen)
            {
                s = s.Substring(0, maxLen).TrimEnd('.', ' ');
            }
            return string.IsNullOrWhiteSpace(s) ? "douyin_video" : s;
        }

        /// <summary>作者目录名：<c>昵称@账号</c>；账号为唯一标识，不参与截断。</summary>
        public static string AuthorDirName(string nick, string accountKey)
        {
            var key = string.IsNullOrWhiteSpace(accountKey) ? "未知" : Sanitize(accountKey, 40);
            var name = string.IsNullOrWhiteSpace(nick) ? "未知作者" : Sanitize(nick, 80);
            return $"{name}@{key}";
        }

        /// <summary>
        /// 媒体文件基础名（不含扩展名/序号）：<c>作品ID_昵称_账号_标题</c>，缺段自动省略。
        /// </summary>
        public static string MediaBaseName(string awemeId, string nick, string accountKey, string title)
        {
            var parts = new List<string>();
            AddPart(parts, awemeId, 40);
            AddPart(parts, nick, 60);
            AddPart(parts, accountKey, 40);
            AddPart(parts, Sanitize(title, 60), 60);
            if (parts.Count == 0) parts.Add("douyin_video");
            return string.Join("_", parts);
        }

        private static void AddPart(List<string> parts, string value, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            parts.Add(Sanitize(value, maxLen));
        }

        /// <summary>图文多图序号：两位补零（01、02…）。</summary>
        public static string IndexSuffix(int index)
        {
            return index.ToString("00");
        }
    }
}
