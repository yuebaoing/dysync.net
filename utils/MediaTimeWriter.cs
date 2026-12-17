using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Serilog;

namespace dy.net.utils
{
    /// <summary>
    /// 把作品发布时间写进下载文件本身，复刻现有 Python media_time 规则：
    /// 图片写 EXIF 拍摄时间（exiftool，不可用则降级只写 mtime）；
    /// 视频原地改写 mp4/mov mvhd creation/modification_time；最后统一拍 mtime/atime。
    /// </summary>
    public static class MediaTimeWriter
    {
        // 1904-01-01 与 1970-01-01 的秒差
        private const long Mp4EpochOffset = 2082844800;

        /// <summary>对一批文件回写拍摄时间。返回成功拍 mtime 的文件数。</summary>
        public static int Apply(IEnumerable<string> paths, long unixSeconds)
        {
            if (unixSeconds <= 0) return 0;
            var ok = 0;
            foreach (var p in paths ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(p) || !File.Exists(p)) continue;
                var ext = Path.GetExtension(p).TrimStart('.').ToLowerInvariant();
                try
                {
                    if (ext is "jpg" or "jpeg" or "png" or "webp" or "gif")
                    {
                        WriteImageExif(p, unixSeconds);
                    }
                    else if (ext is "mp4" or "mov" or "m4v")
                    {
                        WriteVideoMvhd(p, unixSeconds);
                    }
                    var dt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
                    File.SetLastWriteTimeUtc(p, dt);
                    File.SetLastAccessTimeUtc(p, dt);
                    ok++;
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "回写媒体时间失败: {Path}", p);
                }
            }
            return ok;
        }

        private static void WriteImageExif(string path, long ts)
        {
            var exe = OperatingSystem.IsWindows() ? "exiftool" : "/usr/bin/exiftool";
            if (!OperatingSystem.IsWindows() && !File.Exists(exe)) return; // 未装 exiftool，降级只写 mtime

            var dt = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime().ToString("yyyy:MM:dd HH:mm:ss");
            try
            {
                var psi = new ProcessStartInfo(exe)
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-overwrite_original");
                psi.ArgumentList.Add($"-DateTimeOriginal={dt}");
                psi.ArgumentList.Add($"-DateTimeDigitized={dt}");
                psi.ArgumentList.Add($"-CreateDate={dt}");
                psi.ArgumentList.Add(path);
                using var p = Process.Start(psi);
                p.WaitForExit(8000);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "exiftool 写 EXIF 失败: {Path}", path);
            }
        }

        private static void WriteVideoMvhd(string path, long ts)
        {
            long total = new FileInfo(path).Length;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);

            long moovBody = -1, moovEnd = -1;
            foreach (var (type, pos, body, size) in IterBox(fs, 0, total))
            {
                if (type == "moov") { moovBody = body; moovEnd = pos + size; break; }
            }
            if (moovBody < 0) return;

            foreach (var (type, _, body, _) in IterBox(fs, moovBody, moovEnd))
            {
                if (type != "mvhd") continue;
                fs.Seek(body, SeekOrigin.Begin);
                var version = fs.ReadByte();
                fs.Seek(body + 4, SeekOrigin.Begin);
                var val = ts + Mp4EpochOffset;
                if (version == 1)
                {
                    WriteBE(fs, val, 8);
                    WriteBE(fs, val, 8);
                }
                else
                {
                    if (val > 0xFFFFFFFF) return;
                    WriteBE(fs, val, 4);
                    WriteBE(fs, val, 4);
                }
                return;
            }
        }

        private static void WriteBE(FileStream fs, long value, int bytes)
        {
            var buf = new byte[bytes];
            for (int i = bytes - 1; i >= 0; i--)
            {
                buf[i] = (byte)(value & 0xFF);
                value >>= 8;
            }
            fs.Write(buf, 0, bytes);
        }

        private static IEnumerable<(string type, long pos, long body, long size)> IterBox(FileStream f, long start, long end)
        {
            f.Seek(start, SeekOrigin.Begin);
            while (f.Position + 8 <= end)
            {
                long pos = f.Position;
                var hdr = Read(f, 8);
                if (hdr.Length < 8) yield break;
                long size = BE32(hdr, 0);
                var type = Encoding.ASCII.GetString(hdr, 4, 4);
                var body = pos + 8;

                if (size == 1)
                {
                    var ext = Read(f, 8);
                    if (ext.Length < 8) yield break;
                    size = BE64(ext, 0);
                    body = pos + 16;
                }
                else if (size == 0)
                {
                    size = end - pos;
                }

                if (size < 8 || pos + size > end) yield break;
                yield return (type, pos, body, size);
                f.Seek(pos + size, SeekOrigin.Begin);
            }
        }

        private static byte[] Read(FileStream f, int count)
        {
            var buf = new byte[count];
            var read = f.Read(buf, 0, count);
            if (read < count) return buf.Take(read).ToArray();
            return buf;
        }

        private static uint BE32(byte[] b, int off)
        {
            return (uint)((b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3]);
        }

        private static long BE64(byte[] b, int off)
        {
            ulong hi = BE32(b, off);
            ulong lo = BE32(b, off + 4);
            return (long)((hi << 32) | lo);
        }
    }
}
