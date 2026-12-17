using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using dy.net.model.dto;

namespace dy.net.utils
{
    /// <summary>
    /// 磁盘目录扫描与文件名解析，用于对账：把落盘目录反向解析为作品组，供数据库对齐。
    /// 目录规则：<根目录>/<昵称@账号>/<年份>/<文件>；
    /// 文件规则：<作品ID>_<昵称>_<账号>_<标题>[_序号].<扩展名>。
    /// </summary>
    public static class DiskInventoryScanner
    {
        private static readonly HashSet<string> VideoExt = new(StringComparer.OrdinalIgnoreCase)
        {
            "mp4", "mov", "webm", "m4v"
        };

        private static readonly HashSet<string> ImageExt = new(StringComparer.OrdinalIgnoreCase)
        {
            "jpg", "jpeg", "png", "webp", "gif"
        };

        private static readonly HashSet<string> SkipFileNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "信息.txt", "头像.jpg", "封面.jpg"
        };

        private static readonly HashSet<string> SkipExt = new(StringComparer.OrdinalIgnoreCase)
        {
            "nfo", "tmp", "ini", "db", "xml"
        };

        private static readonly Regex IndexSuffix = new(@"[#_]\d{1,2}$", RegexOptions.Compiled);
        private static readonly Regex AwemeIdPart = new(@"^\d{6,}$", RegexOptions.Compiled);
        private static readonly Regex YearDir = new(@"^\d{4}$", RegexOptions.Compiled);

        /// <summary>一个作品在磁盘上的一组落盘文件。</summary>
        public sealed class DiskMediaGroup
        {
            public VideoTypeEnum Type { get; set; }
            public string CookieId { get; set; }
            public string AuthorDir { get; set; }
            public string AuthorNick { get; set; }
            public string AuthorAccount { get; set; }
            public string AuthorAvatarPath { get; set; }
            public string AwemeId { get; set; }
            public string Title { get; set; }
            public DateTime CreateTime { get; set; }
            public List<string> Files { get; } = new();
            public long TotalSize { get; set; }
            public bool IsImagePost { get; set; }
            public bool HasRealImage { get; set; }
        }

        /// <summary>扫描单个根目录，按作品分组。根目录不存在则返回空列表。</summary>
        public static List<DiskMediaGroup> ScanRoot(string root, VideoTypeEnum type, string cookieId, List<string> skipped = null)
        {
            var result = new List<DiskMediaGroup>();
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                return result;

            Dictionary<string, DiskMediaGroup> groups = new(StringComparer.Ordinal);

            foreach (var (file, fileIsImage) in EnumerateMediaFiles(root))
            {
                var rel = Path.GetRelativePath(root, file);
                var segments = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Where(s => !string.IsNullOrEmpty(s)).ToArray();
                if (segments.Length < 2) continue;

                var authorDir = segments[0];
                var year = segments.Length >= 3 ? segments[1] : null;
                var fileName = segments[^1];

                var (nick, account) = SplitAuthorDir(authorDir);
                var baseName = Path.GetFileNameWithoutExtension(fileName);
                var (awemeId, title) = ParseBaseName(baseName);
                if (string.IsNullOrWhiteSpace(awemeId))
                {
                    skipped?.Add(file);
                    continue;
                }

                var createTime = ParseYear(year, file);

                var key = $"{account ?? ""}|{awemeId}";
                if (!groups.TryGetValue(key, out var group))
                {
                    var avatarPath = Path.Combine(root, authorDir, "头像.jpg");
                    if (!File.Exists(avatarPath)) avatarPath = null;
                    group = new DiskMediaGroup
                    {
                        Type = type,
                        CookieId = cookieId,
                        AuthorDir = authorDir,
                        AuthorNick = nick,
                        AuthorAccount = account,
                        AuthorAvatarPath = avatarPath,
                        AwemeId = awemeId,
                        Title = title,
                        CreateTime = createTime
                    };
                    groups[key] = group;
                }

                group.Files.Add(file);
                var isPoster = IsPosterFileName(file);
                if (fileIsImage && !isPoster) group.HasRealImage = true;
                if (File.Exists(file)) group.TotalSize += new FileInfo(file).Length;
            }

            // 图文 = 含真实原图（图文附带的 Live 动图 mp4 不影响）；poster 派生封面不算图片。
            // 纯视频只有 poster + 主 mp4，无真实原图，故判为视频。
            foreach (var g in groups.Values)
                g.IsImagePost = g.HasRealImage;

            return groups.Values.ToList();
        }

        /// <summary>枚举磁盘媒体文件；无扩展名的按文件头识别图片/视频。</summary>
        private static IEnumerable<(string Path, bool IsImage)> EnumerateMediaFiles(string root)
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith(".")) continue;
                if (name.Contains("@SynoEAStream", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Contains("@eaDir", StringComparison.OrdinalIgnoreCase)) continue;
                if (SkipFileNames.Contains(name)) continue;

                var ext = Path.GetExtension(name).TrimStart('.');
                if (SkipExt.Contains(ext)) continue;

                if (VideoExt.Contains(ext))
                {
                    yield return (file, false);
                    continue;
                }
                if (ImageExt.Contains(ext))
                {
                    yield return (file, true);
                    continue;
                }

                // 无扩展名或未知扩展名：读文件头判定
                var kind = DetectByHeader(file);
                if (kind == MediaKind.Image) yield return (file, true);
                else if (kind == MediaKind.Video) yield return (file, false);
            }
        }

        private enum MediaKind { Unknown, Image, Video }

        private static MediaKind DetectByHeader(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var b = new byte[16];
                var n = fs.Read(b, 0, b.Length);
                if (n >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return MediaKind.Image;
                if (n >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return MediaKind.Image;
                if (n >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
                    && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return MediaKind.Image;
                if (n >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return MediaKind.Image;
                // MP4: 字节 4-7 为 ftyp
                if (n >= 8 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p') return MediaKind.Video;
            }
            catch { /* 判定失败忽略 */ }
            return MediaKind.Unknown;
        }

        /// <summary>作者目录「昵称@账号」拆分；账号段取最后一个 @ 之后。</summary>
        public static (string Nick, string Account) SplitAuthorDir(string authorDir)
        {
            if (string.IsNullOrEmpty(authorDir)) return ("未知作者", "");
            var idx = authorDir.LastIndexOf('@');
            if (idx < 0) return (authorDir, "");
            var nick = authorDir.Substring(0, idx).Trim();
            var account = authorDir.Substring(idx + 1).Trim();
            return (string.IsNullOrWhiteSpace(nick) ? "未知作者" : nick, account);
        }

        /// <summary>
        /// 解析基础名：第一段为纯数字即作品 ID；标题为去掉作品 ID 段后的剩余部分。
        /// </summary>
        private static (string AwemeId, string Title) ParseBaseName(string baseName)
        {
            if (string.IsNullOrWhiteSpace(baseName)) return (null, null);
            var withoutIndex = IndexSuffix.Replace(baseName, "");
            var parts = withoutIndex.Split('_', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return (null, null);

            string awemeId = null;
            int start = 0;
            if (AwemeIdPart.IsMatch(parts[0]))
            {
                awemeId = parts[0];
                start = 1;
            }

            var titleParts = parts.Skip(start).ToArray();
            var title = string.Join("_", titleParts).Trim('#', '_', ' ');
            return (awemeId, string.IsNullOrWhiteSpace(title) ? null : title);
        }

        private static DateTime ParseYear(string yearSegment, string file)
        {
            if (!string.IsNullOrEmpty(yearSegment) && YearDir.IsMatch(yearSegment)
                && int.TryParse(yearSegment, out var y) && y is >= 1970 and <= 2100)
            {
                return new DateTime(y, 1, 1, 0, 0, 0, DateTimeKind.Local);
            }
            try { return File.GetLastWriteTime(file); } catch { return DateTime.Now; }
        }

        /// <summary>判断扩展名是否为图片类。</summary>
        public static bool IsImageExtension(string fileName)
        {
            var ext = Path.GetExtension(fileName).TrimStart('.');
            return ImageExt.Contains(ext);
        }

        /// <summary>是否为 #33 兜底抽帧生成的海报封面（&lt;stem&gt;-poster.&lt;ext&gt;）。</summary>
        public static bool IsPosterFileName(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            var stem = Path.GetFileNameWithoutExtension(fileName);
            return stem.EndsWith("-poster", StringComparison.OrdinalIgnoreCase);
        }
    }
}
