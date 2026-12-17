using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace dy.net.utils
{
    /// <summary>
    /// 作者目录下「信息.txt」的只读解析。对齐旧站 nas-gallery/info.php：
    /// 每行 `键=值`（兼容全角冒号 `键：值`），没有分隔符的续行接回上一项。
    /// </summary>
    public static class AuthorInfoFile
    {
        /// <summary>信息.txt 文件名。</summary>
        public const string FileName = "信息.txt";

        /// <summary>解析作者目录里的 信息.txt；文件不存在或读取失败时返回空字典。</summary>
        public static Dictionary<string, string> Read(string authorDir)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(authorDir) || !Directory.Exists(authorDir))
                return result;

            var path = Path.Combine(authorDir, FileName);
            if (!File.Exists(path)) return result;

            string[] lines;
            try { lines = File.ReadAllLines(path); }
            catch { return result; }

            string lastKey = null;
            foreach (var raw in lines)
            {
                var line = (raw ?? string.Empty).Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                {
                    lastKey = null;
                    continue;
                }

                var eq = line.IndexOf('=');
                var colon = line.IndexOf('：');
                int sep;
                if (eq >= 0 && (colon < 0 || eq < colon)) sep = eq;
                else if (colon >= 0) sep = colon;
                else sep = -1;

                if (sep < 0)
                {
                    // 续行：接回上一项（简介多行被压成单行时的兜底）
                    if (lastKey != null && result.TryGetValue(lastKey, out var prev))
                        result[lastKey] = string.Join(' ', prev.Trim(), line).Trim();
                    continue;
                }

                var key = line.Substring(0, sep).Trim();
                var value = line.Substring(sep + 1).Trim();
                if (key.Length == 0) continue;
                result[key] = value;
                lastKey = key;
            }

            return result;
        }

        /// <summary>取数字字段；非数字或缺失时返回 null。</summary>
        public static long? ParseNumber(Dictionary<string, string> info, params string[] keys)
        {
            if (info == null) return null;
            foreach (var key in keys)
            {
                if (info.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
                {
                    var digits = new string(System.Linq.Enumerable.Where(raw, c => char.IsDigit(c) || c == '-').ToArray());
                    if (long.TryParse(digits, out var n)) return n;
                }
            }
            return null;
        }

        /// <summary>取字符串字段，命中任一别名即返回；缺失返回 null。</summary>
        public static string GetString(Dictionary<string, string> info, params string[] keys)
        {
            if (info == null) return null;
            foreach (var key in keys)
            {
                if (info.TryGetValue(key, out var raw) && !string.IsNullOrWhiteSpace(raw))
                    return raw;
            }
            return null;
        }

        /// <summary>从主页链接里解析 sec_uid（支持 query 参数与 /user/<secUid> 路径两种形式）；解析不到返回 null。</summary>
        public static string TryExtractSecUid(string homeUrl)
        {
            if (string.IsNullOrWhiteSpace(homeUrl)) return null;
            var match = Regex.Match(homeUrl, "[?&]sec_uid=([^&]+)");
            if (!match.Success) match = Regex.Match(homeUrl, "/user/([^/?#]+)");
            if (!match.Success) return null;
            var raw = match.Groups[1].Value;
            try { return Uri.UnescapeDataString(raw); }
            catch { return raw; }
        }

        /// <summary>
        /// 把最新作者资料写回作者目录的「信息.txt」（中文冒号分隔，续行可被解析）。
        /// 合并写：在线接口某字段为空时保留本地原有值，避免空值覆盖已落盘资料。
        /// </summary>
        public static bool Write(string authorDir, string nickname, string douyinNo, string ip,
            string signature, string follow, string fans, string likes, string homeUrl)
        {
            if (string.IsNullOrWhiteSpace(authorDir)) return false;
            try
            {
                Directory.CreateDirectory(authorDir);
                var old = Read(authorDir);
                // 新值非空用新值，否则回填旧信息里的同名字段（兼容历史别名）
                string Pick(string newValue, params string[] oldKeys)
                {
                    if (!string.IsNullOrWhiteSpace(newValue)) return newValue;
                    foreach (var key in oldKeys)
                        if (old.TryGetValue(key, out var ov) && !string.IsNullOrWhiteSpace(ov))
                            return ov;
                    return string.Empty;
                }

                var lines = new List<string>
                {
                    $"昵称：{Pick(nickname, "昵称")}",
                    $"抖音号：{Pick(douyinNo, "抖音号", "账号", "账号ID")}",
                    $"平台：抖音",
                    $"关注：{Pick(follow, "关注", "FollowingCount")}",
                    $"粉丝：{Pick(fans, "粉丝", "FollowerCount")}",
                    $"获赞：{Pick(likes, "获赞", "TotalFavorited", "点赞")}",
                    $"IP属地：{Pick(ip, "IP属地", "IP", "ip_location")}",
                    $"简介：{Pick(signature, "简介", "签名", "signature")}",
                    $"主页：{Pick(homeUrl, "主页", "主页链接")}",
                };
                File.WriteAllText(Path.Combine(authorDir, FileName), string.Join("\n", lines));
                return true;
            }
            catch { return false; }
        }
    }
}
