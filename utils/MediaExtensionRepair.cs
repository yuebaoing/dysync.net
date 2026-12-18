using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace dy.net.utils
{
    /// <summary>
    /// 补扩展名判定与目标命名。
    /// 除“完全无扩展名”外，还覆盖标题自带句点造成的伪扩展名（如 “ootd.你说呢”）：
    /// 这类文件名最后一段不是格式后缀，但 Path.GetExtension 会把它当成扩展名，旧逻辑因此漏修。
    /// 安全闸：只有文件头魔数能识别为媒体时才建议补名，txt/db/json 等非媒体一律不动。
    /// </summary>
    public static class MediaExtensionRepair
    {
        /// <summary>已认可的媒体扩展名（含抖音可能落地的常见格式）；命中即视为后缀正常，不做纠正。</summary>
        private static readonly HashSet<string> KnownMediaExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".webp", ".gif", ".heic", ".heif", ".bmp", ".tif", ".tiff",
            ".mp4", ".mov", ".m4v", ".webm", ".mkv", ".avi", ".flv", ".ts",
            ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg"
        };

        /// <summary>文件名最后一段是否为已知媒体扩展名。</summary>
        public static bool HasRecognizedMediaExtension(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var ext = Path.GetExtension(Path.GetFileName(path));
            return !string.IsNullOrEmpty(ext) && KnownMediaExtensions.Contains(ext);
        }

        /// <summary>
        /// 扩展名是否“看起来像缺失或被标题句点污染”：
        /// 空扩展名，或扩展名段含中文/空白/#、过长（正常格式后缀通常 ≤5 个 ASCII 字符）。
        /// 仅用于无法识别魔数时是否计入“无法识别”，不直接决定改名。
        /// </summary>
        public static bool LooksLikeBrokenExtension(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            var fileName = Path.GetFileName(path);
            var ext = Path.GetExtension(fileName);
            if (string.IsNullOrEmpty(ext)) return true;
            if (KnownMediaExtensions.Contains(ext)) return false;

            var core = ext.Substring(1);
            if (core.Length == 0 || core.Length > 5) return true;
            return Regex.IsMatch(core, @"[\s#\u4e00-\u9fff]");
        }

        /// <summary>
        /// 读取魔数判定真实媒体格式；仅当当前不是已知媒体后缀且能识别出格式时返回 true。
        /// 文件不存在、已是正常媒体后缀、或魔数无法识别（非媒体/损坏）时返回 false。
        /// </summary>
        public static bool TryDetectRepairExt(string path, out string ext)
        {
            ext = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
            if (HasRecognizedMediaExtension(path)) return false;

            ext = MediaFormatDetector.DetectExt(path);
            return !string.IsNullOrWhiteSpace(ext);
        }

        /// <summary>
        /// 追加而非替换扩展名。标题里的句点段属于文件名内容（如 “ootd.你说呢”），
        /// 目标为 “ootd.你说呢.jpg”，避免 ChangeExtension 丢掉标题尾部文字。
        /// </summary>
        public static string AppendExtension(string path, string ext)
        {
            return path + "." + (ext ?? string.Empty).TrimStart('.');
        }

        /// <summary>
        /// 规划一个不冲突的追加命名目标；主目标已存在时，在“完整原文件名”后加 -1/-2 序号。
        /// 全部冲突返回 null（调用方计入冲突跳过，绝不覆盖已有文件）。
        /// </summary>
        public static string ResolveAvailableTarget(string src, string ext, int maxTries = 100)
        {
            if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(ext)) return null;

            var primary = AppendExtension(src, ext);
            if (!File.Exists(primary)) return primary;

            var dir = Path.GetDirectoryName(src);
            var fullName = Path.GetFileName(src);
            var extNoDot = ext.TrimStart('.');
            for (var i = 1; i < maxTries; i++)
            {
                var candidate = Path.Combine(dir ?? string.Empty, $"{fullName}-{i}.{extNoDot}");
                if (!File.Exists(candidate)) return candidate;
            }
            return null;
        }
    }

    /// <summary>
    /// 同一宿主目录以多个容器挂载点暴露时的路径别名。
    /// 生产 /app/favorite 与 /app/uper 都绑定到 /volume2/photo/博客/抖音：磁盘文件只 Move 一次，
    /// 但数据库里 favorite/uper 两种前缀的路径都要映射到改名后的新文件名。
    /// 依据 /proc/self/mountinfo 的 “主从设备号 + 源内根路径” 识别同源 bind 挂载；
    /// 无法识别（非 Linux/权限不足/实验机为不同目录）时退化为每个挂载点各自独立，不会错误合并。
    /// </summary>
    public sealed class StorageAliasMap
    {
        private readonly List<AliasGroup> _groups;

        private StorageAliasMap(List<AliasGroup> groups)
        {
            _groups = groups ?? new List<AliasGroup>();
        }

        /// <summary>无别名：所有路径仅按自身处理。</summary>
        public static StorageAliasMap Empty { get; } = new StorageAliasMap(new List<AliasGroup>());

        /// <summary>从 /proc/self/mountinfo 文本解析同源挂载组（主要供生产 Linux 容器使用）。</summary>
        public static StorageAliasMap FromMountInfo(string mountInfoContent)
        {
            var bySource = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(mountInfoContent))
            {
                foreach (var rawLine in mountInfoContent.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line)) continue;

                    // 分隔符 “ - ” 左侧字段：mount_id parent major:minor root mount_point ...
                    var left = line.Split(new[] { " - " }, StringSplitOptions.None)[0];
                    var fields = left.Split(' ');
                    if (fields.Length < 5) continue;

                    var device = fields[2];
                    var sourceRoot = UnescapeMountField(fields[3]);
                    var mountPoint = NormalizeRoot(UnescapeMountField(fields[4]));

                    // 只关心应用存储挂载，避免把系统根/设备本身并入。
                    if (!mountPoint.StartsWith("/app", StringComparison.OrdinalIgnoreCase)) continue;

                    var key = device + "|" + sourceRoot;
                    if (!bySource.TryGetValue(key, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        bySource[key] = set;
                    }
                    set.Add(mountPoint);
                }
            }

            var groups = bySource.Values
                .Where(s => s.Count > 0)
                .Select(s => new AliasGroup(s.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()))
                .ToList();
            return new StorageAliasMap(groups);
        }

        /// <summary>显式指定别名组（测试或兜底配置用），例如 ["/app/favorite","/app/uper"]。</summary>
        public static StorageAliasMap FromGroups(IEnumerable<IEnumerable<string>> rootGroups)
        {
            var groups = (rootGroups ?? Enumerable.Empty<IEnumerable<string>>())
                .Select(g => new AliasGroup(
                    g.Select(NormalizeRoot)
                     .Where(r => !string.IsNullOrEmpty(r))
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                     .ToList()))
                .Where(g => g.Roots.Count > 0)
                .ToList();
            return new StorageAliasMap(groups);
        }

        /// <summary>读取当前容器 /proc/self/mountinfo；任何异常都退化为无别名。</summary>
        public static StorageAliasMap FromProc()
        {
            try
            {
                const string path = "/proc/self/mountinfo";
                if (File.Exists(path))
                    return FromMountInfo(File.ReadAllText(path));
            }
            catch
            {
                // 非 Linux 或无权限：保持独立挂载点行为。
            }
            return Empty;
        }

        /// <summary>
        /// 转为别名组的规范形式（规范根为组内排序首个挂载点，相对路径原样保留）；
        /// 未命中任何别名组时原样返回。仅用作本轮改名缓存的键，比较由调用方用忽略大小写字典完成。
        /// </summary>
        public string ToCanonical(string path)
        {
            if (TryMatch(path, out var group, out _, out var relative))
                return group.CanonicalRoot + relative;
            return path;
        }

        /// <summary>
        /// 把已改名的规范/组内路径，换回 originalPath 实际使用的挂载前缀，相对部分（含新文件名）不变。
        /// 例如 canonical=/app/favorite/a/b.jpg，original=/app/uper/a/old → /app/uper/a/b.jpg。
        /// 不属于同一别名组时原样返回 canonicalPath。
        /// </summary>
        public string RestorePrefix(string canonicalNewPath, string originalPath)
        {
            if (string.IsNullOrWhiteSpace(canonicalNewPath)) return canonicalNewPath;
            if (!TryMatch(originalPath, out var originalGroup, out var originalRoot, out _))
                return canonicalNewPath;
            if (!TryMatch(canonicalNewPath, out var newGroup, out _, out var relative))
                return canonicalNewPath;
            if (!SameGroup(originalGroup, newGroup)) return canonicalNewPath;

            return originalRoot + relative;
        }

        private static bool SameGroup(AliasGroup a, AliasGroup b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (a.Roots.Count != b.Roots.Count) return false;
            return a.Roots.All(r => b.Roots.Contains(r, StringComparer.OrdinalIgnoreCase));
        }

        private bool TryMatch(string path, out AliasGroup group, out string matchedRoot, out string relative)
        {
            group = null;
            matchedRoot = null;
            relative = null;
            if (string.IsNullOrWhiteSpace(path)) return false;

            var normalized = path.Replace('\\', '/');
            AliasGroup bestGroup = null;
            string bestRoot = null;
            var bestLen = -1;

            foreach (var g in _groups)
            {
                foreach (var root in g.Roots)
                {
                    if (normalized.Equals(root, StringComparison.OrdinalIgnoreCase))
                    {
                        if (root.Length > bestLen)
                        {
                            bestGroup = g; bestRoot = root; bestLen = root.Length;
                            relative = string.Empty;
                        }
                    }
                    else if (normalized.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        if (root.Length > bestLen)
                        {
                            bestGroup = g; bestRoot = root; bestLen = root.Length;
                            relative = normalized.Substring(root.Length); // 含前导 '/'
                        }
                    }
                }
            }

            if (bestGroup == null) return false;
            group = bestGroup;
            matchedRoot = bestRoot;
            return true;
        }

        private static string NormalizeRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) return string.Empty;
            var r = root.Replace('\\', '/').Trim();
            while (r.Length > 1 && r.EndsWith("/", StringComparison.Ordinal))
                r = r.Substring(0, r.Length - 1);
            return r;
        }

        /// <summary>mountinfo 对空格等字符使用八进制转义（如 “博客\040抖音”），还原之。</summary>
        private static string UnescapeMountField(string value)
        {
            if (string.IsNullOrEmpty(value)) return value;
            return Regex.Replace(value, @"\\([0-7]{3})", m =>
            {
                try { return ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString(); }
                catch { return m.Value; }
            });
        }

        private sealed class AliasGroup
        {
            public AliasGroup(List<string> roots) { Roots = roots; }
            public List<string> Roots { get; }
            public string CanonicalRoot => Roots[0];
        }
    }
}
