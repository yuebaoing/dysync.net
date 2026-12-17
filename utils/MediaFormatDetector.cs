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
