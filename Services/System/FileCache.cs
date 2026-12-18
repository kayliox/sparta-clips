// Shared helpers for the throw-away media caches (editor proxies, gallery hover previews): a cache key per source file
// (path + size + change time) and least-recently-used trimming against a size cap.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SpartaClips
{
    internal static class FileCache
    {
        /// <summary>24 hex chars from the source's full path + size + last write time: an edited, replaced or moved
        /// source gets a new key. Throws when the file is missing.</summary>
        public static string Key(string src)
        {
            var fi = new FileInfo(src);
            if (!fi.Exists) throw new FileNotFoundException("not found", src);
            return Key(fi.FullName, fi.Length, fi.LastWriteTimeUtc);
        }

        /// <summary>The key a file at <paramref name="fullPath"/> with this size and change time has (rename: the moved
        /// file keeps its size and time, only the path part changes).</summary>
        public static string Key(string fullPath, long length, DateTime lastWriteUtc)
        {
            string id = fullPath.ToLowerInvariant() + "|" + length.ToString(CultureInfo.InvariantCulture) + "|" + lastWriteUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id))).Substring(0, 24).ToLowerInvariant();
        }

        /// <summary>Marks a cache file as just used. NTFS does not keep access times by default: the LRU order is our
        /// own stamp.</summary>
        public static void Touch(string path)
        {
            try { File.SetLastAccessTimeUtc(path, DateTime.UtcNow); } catch { }
        }

        /// <summary>Deletes the least recently used *.mp4 in <paramref name="dir"/> until the folder fits
        /// <paramref name="maxBytes"/>. Keys in <paramref name="busy"/> and the file <paramref name="keep"/> stay.
        /// Half-written "*.building-*" leftovers older than an hour go too. Returns how many files were removed.</summary>
        public static int TrimLru(string dir, long maxBytes, ICollection<string>? busy, string? keep, Action<string>? log)
        {
            int removed = 0;
            try
            {
                if (!Directory.Exists(dir)) return 0;
                var files = new DirectoryInfo(dir).GetFiles("*.mp4").OrderBy(f => f.LastAccessTimeUtc).ToList();
                long total = files.Sum(f => f.Length);
                foreach (var f in files)
                {
                    if (total <= maxBytes) break;
                    string k = Path.GetFileNameWithoutExtension(f.Name);
                    if ((busy != null && busy.Contains(k)) || string.Equals(f.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
                    long len = f.Length;   // read first: a deleted FileInfo has no length
                    try { f.Delete(); total -= len; removed++; log?.Invoke("cache full, removed " + f.Name); } catch { }
                }
                foreach (var t in Directory.GetFiles(dir, "*.building-*"))
                    if (File.GetLastWriteTimeUtc(t) < DateTime.UtcNow.AddHours(-1)) try { File.Delete(t); } catch { }
            }
            catch { }
            return removed;
        }

        /// <summary>Total bytes and count of the *.mp4 files in a cache folder.</summary>
        public static (long bytes, int count) Size(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return (0, 0);
                var files = new DirectoryInfo(dir).GetFiles("*.mp4");
                return (files.Sum(f => f.Length), files.Length);
            }
            catch { return (0, 0); }
        }
    }
}
