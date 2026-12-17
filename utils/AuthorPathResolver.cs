using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace dy.net.utils
{
    /// <summary>
    /// 作者目录定位：以「@」后账号为唯一标识聚合同一作者；昵称可变，目录名保留新旧昵称链。
    /// 复刻现有 Python 工具的 _find_author_dir / _compose_nick_chain 行为。
    /// </summary>
    public static class AuthorPathResolver
    {
        /// <summary>
        /// 解析作者目录：在 <paramref name="baseDir"/> 下按账号复用已有目录，无则新建。
        /// </summary>
        public static string ResolveAuthorDir(string baseDir, string nick, string accountKey)
        {
            if (string.IsNullOrWhiteSpace(baseDir)) return null;
            Directory.CreateDirectory(baseDir);

            var key = (accountKey ?? "").Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                return Path.Combine(baseDir, MediaNameBuilder.AuthorDirName(nick, "未知"));
            }

            string matched = null;
            foreach (var dir in Directory.EnumerateDirectories(baseDir))
            {
                var dk = SplitKey(Path.GetFileName(dir));
                if (!string.IsNullOrEmpty(dk) && dk.Equals(key, StringComparison.OrdinalIgnoreCase))
                {
                    matched = dir;
                    break;
                }
            }

            if (matched == null)
            {
                return Path.Combine(baseDir, MediaNameBuilder.AuthorDirName(nick, key));
            }

            var oldName = Path.GetFileName(matched);
            var oldNick = oldName.Contains("@") ? oldName.Substring(0, oldName.LastIndexOf('@')) : oldName;
            var chain = ComposeNickChain(nick, oldNick);
            var newDir = Path.Combine(baseDir, MediaNameBuilder.AuthorDirName(chain, key));

            if (!string.Equals(newDir, matched, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(newDir))
            {
                Directory.Move(matched, newDir);
            }
            return newDir;
        }

        /// <summary>作者目录下按作品发布年份建子目录。</summary>
        public static string ResolveYearDir(string authorDir, DateTime createTime)
        {
            return Path.Combine(authorDir, createTime.ToString("yyyy"));
        }

        private static string SplitKey(string dirName)
        {
            if (string.IsNullOrEmpty(dirName) || !dirName.Contains("@")) return "";
            var idx = dirName.LastIndexOf('@');
            return dirName.Substring(idx + 1);
        }

        private static string ComposeNickChain(string newNick, string oldNick)
        {
            newNick = (newNick ?? "").Trim();
            if (string.IsNullOrWhiteSpace(newNick)) newNick = "未知作者";
            var parts = new List<string> { newNick };
            if (!string.IsNullOrWhiteSpace(oldNick))
            {
                foreach (var n in oldNick.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!parts.Contains(n, StringComparer.OrdinalIgnoreCase)) parts.Add(n);
                }
            }
            return string.Join(" ", parts);
        }
    }
}
