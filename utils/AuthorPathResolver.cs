using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace dy.net.utils
{
    /// <summary>
    /// 作者目录定位：以「@」后账号为唯一标识聚合同一作者；昵称可变，目录名保留新旧昵称链。
    /// 复刻现有 Python 工具的 _find_author_dir / _compose_nick_chain 行为，并补强：
    /// 账号归一化、并发加锁、同账号多目录合并、昵称链按词去重、同名文件不覆盖。
    /// </summary>
    public static class AuthorPathResolver
    {
        // 同一根目录 + 同一账号的解析串行化，避免喜欢/关注等并发同步 Job 竞态建出并列目录。
        private static readonly ConcurrentDictionary<string, object> Locks = new ConcurrentDictionary<string, object>();

        /// <summary>
        /// 解析作者目录：在 <paramref name="baseDir"/> 下按账号复用/合并已有目录，无则新建。
        /// 返回最终应使用的作者目录绝对路径。
        /// </summary>
        public static string ResolveAuthorDir(string baseDir, string nick, string accountKey)
        {
            if (string.IsNullOrWhiteSpace(baseDir)) return null;
            Directory.CreateDirectory(baseDir);

            var rawKey = (accountKey ?? "").Trim();
            if (string.IsNullOrWhiteSpace(rawKey))
            {
                return EnsureDir(Path.Combine(baseDir, MediaNameBuilder.AuthorDirName(nick, "未知")));
            }

            // 账号段落盘时会经过与目录名相同的清洗/截断（如 sec_uid 长串），匹配口径保持一致。
            var key = MediaNameBuilder.Sanitize(rawKey, 40);
            var gate = Locks.GetOrAdd(
                baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + "|" + key,
                _ => new object());

            lock (gate)
            {
                return ResolveLocked(baseDir, nick, key);
            }
        }

        /// <summary>作者目录下按作品发布年份建子目录。</summary>
        public static string ResolveYearDir(string authorDir, DateTime createTime)
        {
            return Path.Combine(authorDir, createTime.ToString("yyyy"));
        }

        private static string ResolveLocked(string baseDir, string nick, string key)
        {
            var sameDirs = new List<string>();
            foreach (var dir in SafeEnumerateDirectories(baseDir))
            {
                var dirKey = NormalizeDirKey(SplitKey(Path.GetFileName(dir)));
                if (!string.IsNullOrEmpty(dirKey) &&
                    string.Equals(dirKey, key, StringComparison.OrdinalIgnoreCase))
                {
                    sameDirs.Add(dir);
                }
            }

            // 昵称链：本次最新昵称在前，其后按目录最近写入时间倒序补充历史昵称词，按词去重保序。
            var nickParts = new List<string>();
            AddNickWords(nickParts, nick);
            foreach (var dir in sameDirs.OrderByDescending(SafeLastWriteTime))
            {
                AddNickWords(nickParts, NickFromDirName(Path.GetFileName(dir)));
            }
            var chain = string.Join(" ", nickParts);
            if (string.IsNullOrWhiteSpace(chain)) chain = "未知作者";

            var targetDir = Path.Combine(baseDir, MediaNameBuilder.AuthorDirName(chain, key));

            if (sameDirs.Count == 0)
            {
                Directory.CreateDirectory(targetDir);
                return targetDir;
            }

            // 选定汇聚主目录：目标名已存在则直接用；否则把最近活跃的目录原子改名成目标名（同卷 rename）。
            string primary;
            var remaining = new List<string>(sameDirs);

            if (Directory.Exists(targetDir))
            {
                primary = targetDir;
            }
            else
            {
                var newest = sameDirs.OrderByDescending(SafeLastWriteTime).First();
                try
                {
                    Directory.Move(newest, targetDir);
                    primary = targetDir;
                    remaining.Remove(newest);
                }
                catch
                {
                    // 改名失败（占用/跨卷/权限）时退化为新建目标目录，后续逐项合并，不丢源数据。
                    Directory.CreateDirectory(targetDir);
                    primary = targetDir;
                }
            }

            // 其余同账号目录（历史重复目录、改名失败残留）合并进主目录。
            foreach (var src in remaining)
            {
                if (string.Equals(src, primary, StringComparison.OrdinalIgnoreCase)) continue;
                if (!Directory.Exists(src)) continue;
                try
                {
                    MergeDirectory(src, primary);
                    TryRemoveEmptyDirs(src);
                }
                catch
                {
                    // 单个旧目录合并失败不阻断本次下载；保留源目录，下次同步再收敛。
                }
            }

            return primary;
        }

        /// <summary>
        /// 递归把 <paramref name="src"/> 内容合并进 <paramref name="dst"/>：
        /// 同名目录继续合并；同名文件加序号移动，绝不覆盖；移动完成后删除已空的源子目录与源目录。
        /// </summary>
        private static void MergeDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);

            foreach (var file in SafeEnumerateFiles(src))
            {
                var name = Path.GetFileName(file);
                var targetFile = Path.Combine(dst, name);
                targetFile = PlanUniqueFilePath(targetFile);
                // PlanUniqueFilePath 最多尝试 99 个序号；仍冲突则保留源文件、跳过，不覆盖。
                if (targetFile == null) continue;
                try
                {
                    File.Move(file, targetFile);
                }
                catch
                {
                    // 单文件被占用/移动失败时保留源文件，继续其余文件。
                }
            }

            foreach (var sub in SafeEnumerateDirectories(src))
            {
                var targetSub = Path.Combine(dst, Path.GetFileName(sub));
                MergeDirectory(sub, targetSub);
            }
        }

        /// <summary>目标文件已存在时生成 stem-1.ext 形式的可用路径；无法获得唯一名返回 null。</summary>
        private static string PlanUniqueFilePath(string targetFile)
        {
            if (!File.Exists(targetFile)) return targetFile;

            var dir = Path.GetDirectoryName(targetFile);
            var stem = Path.GetFileNameWithoutExtension(targetFile);
            var ext = Path.GetExtension(targetFile);
            for (var i = 1; i <= 99; i++)
            {
                var candidate = Path.Combine(dir ?? string.Empty, $"{stem}-{i}{ext}");
                if (!File.Exists(candidate)) return candidate;
            }
            return null;
        }

        /// <summary>删除合并后变空的目录（含已空的子目录）；非空（仍有未移动文件）则保留。</summary>
        private static void TryRemoveEmptyDirs(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var sub in SafeEnumerateDirectories(root))
            {
                TryRemoveEmptyDirs(sub);
            }
            try
            {
                if (!Directory.EnumerateFileSystemEntries(root).Any())
                    Directory.Delete(root, false);
            }
            catch
            {
                // 非空或无权限时保留。
            }
        }

        private static void AddNickWords(List<string> parts, string nick)
        {
            if (string.IsNullOrWhiteSpace(nick)) return;
            foreach (var raw in nick.Split(new[] { ' ', '\t', '　' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var word = raw.Trim();
                if (word.Length == 0) continue;
                if (!parts.Any(p => string.Equals(p, word, StringComparison.OrdinalIgnoreCase)))
                    parts.Add(word);
            }
        }

        private static string SplitKey(string dirName)
        {
            if (string.IsNullOrEmpty(dirName) || !dirName.Contains("@")) return "";
            var idx = dirName.LastIndexOf('@');
            return dirName.Substring(idx + 1);
        }

        private static string NickFromDirName(string dirName)
        {
            if (string.IsNullOrEmpty(dirName)) return "";
            var idx = dirName.LastIndexOf('@');
            return idx >= 0 ? dirName.Substring(0, idx) : dirName;
        }

        private static string NormalizeDirKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return "";
            // 与写入侧 AuthorDirName 相同的清洗/截断口径，保证 sec_uid 等长账号可匹配。
            return MediaNameBuilder.Sanitize(key.Trim(), 40);
        }

        private static DateTime SafeLastWriteTime(string path)
        {
            try { return Directory.GetLastWriteTime(path); }
            catch { return DateTime.MinValue; }
        }

        private static string EnsureDir(string path)
        {
            Directory.CreateDirectory(path);
            return path;
        }

        private static IEnumerable<string> SafeEnumerateDirectories(string path)
        {
            try { return Directory.EnumerateDirectories(path).ToList(); }
            catch { return Enumerable.Empty<string>(); }
        }

        private static IEnumerable<string> SafeEnumerateFiles(string path)
        {
            try { return Directory.EnumerateFiles(path).ToList(); }
            catch { return Enumerable.Empty<string>(); }
        }
    }
}
