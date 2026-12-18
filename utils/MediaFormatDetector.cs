using System.IO;

namespace dy.net.utils
{
    /// <summary>
    /// 按文件头判定图片真实格式（抖音图文常返回 WebP 却沿用 jpg 后缀，导致 exiftool 按 JPG 解析失败）。
    /// 扩展名跟随真实格式，对齐 Python 工具规则。
    /// </summary>
    public static class MediaFormatDetector
    {
        /// <summary>读取文件头返回扩展名（不含点，小写）；无法识别时回退 jpg。</summary>
        public static string DetectImageExt(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var b = new byte[12];
                var n = fs.Read(b, 0, b.Length);
                if (n >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "jpg";
                if (n >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "png";
                if (n >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
                    && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return "webp";
                if (n >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return "gif";
            }
            catch { /* 判定失败按默认处理 */ }
            return "jpg";
        }

        /// <summary>读取文件头判定图片真实格式（jpg/png/webp/gif）；无法识别返回 null。</summary>
        public static string DetectImageMagic(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var b = new byte[12];
                var n = fs.Read(b, 0, b.Length);
                if (n >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "jpg";
                if (n >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "png";
                if (n >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
                    && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return "webp";
                if (n >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return "gif";
            }
            catch { /* 判定失败按未知处理 */ }
            return null;
        }

        /// <summary>读取文件头判定视频真实容器（ftyp/mp4 等）；无法识别返回 null。</summary>
        public static string DetectVideoExt(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var b = new byte[12];
                var n = fs.Read(b, 0, b.Length);
                // ISO BMFF：偏移 4 起为 "ftyp"，典型为 mp4/mov 容器
                if (n >= 8 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p') return "mp4";
                // WebM：EBML 头 1A 45 DF A3
                if (n >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3) return "webm";
            }
            catch { /* 判定失败按未知处理 */ }
            return null;
        }

        /// <summary>
        /// 通用魔数识别：视频(mp4/webm)、图片(jpg/png/webp/gif)、音频(mp3/m4a)。
        /// 返回不含点的小写扩展名；无法识别返回 null。供存量补后缀与落盘兜底复用。
        /// </summary>
        public static string DetectExt(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                var b = new byte[16];
                var n = fs.Read(b, 0, b.Length);
                if (n == 0) return null;

                // 图片
                if (n >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "jpg";
                if (n >= 4 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47) return "png";
                if (n >= 12 && b[0] == 'R' && b[1] == 'I' && b[2] == 'F' && b[3] == 'F'
                    && b[8] == 'W' && b[9] == 'E' && b[10] == 'B' && b[11] == 'P') return "webp";
                if (n >= 6 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F' && b[3] == '8') return "gif";

                // 音频：ID3 标签头（"ID3"）→ mp3
                if (n >= 3 && b[0] == 'I' && b[1] == 'D' && b[2] == '3') return "mp3";

                // 视频/容器：ISO BMFF ftyp，偏移 4 起 "ftyp"；brand 为 M4A 时判 m4a
                if (n >= 8 && b[4] == 'f' && b[5] == 't' && b[6] == 'y' && b[7] == 'p')
                {
                    var brand = System.Text.Encoding.ASCII.GetString(b, 8, Math.Min(4, n - 8));
                    if (brand.StartsWith("M4A", StringComparison.OrdinalIgnoreCase)) return "m4a";
                    return "mp4";
                }
                // WebM：EBML 头 1A 45 DF A3
                if (n >= 4 && b[0] == 0x1A && b[1] == 0x45 && b[2] == 0xDF && b[3] == 0xA3) return "webm";
            }
            catch { /* 判定失败按未知处理 */ }
            return null;
        }

        /// <summary>判断文件名是否缺扩展名（无点，或点仅出现在路径目录分隔符之后的文件名里且无后缀段）。</summary>
        public static bool HasNoExtension(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return true;
            var fileName = Path.GetFileName(path);
            return string.IsNullOrEmpty(Path.GetExtension(fileName));
        }

        /// <summary>在常见图片扩展名中查找已存在且非空的文件，找不到返回 null。</summary>
        public static string FindExistingImage(string folder, string baseName, string suffix)
        {
            var exts = new[] { ".jpg", ".jpeg", ".webp", ".png", ".gif" };
            foreach (var ext in exts)
            {
                var p = Path.Combine(folder, $"{baseName}{suffix}{ext}");
                if (File.Exists(p) && new FileInfo(p).Length > 0) return p;
            }
            return null;
        }
    }
}
