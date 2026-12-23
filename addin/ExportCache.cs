using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AutoExport
{
    // Content-addressed cross-folder export cache (%LOCALAPPDATA%\AutoExport\cache).
    // Keys exported artifacts by the exact ExportRecord Stamp (source file mtime+size, content settings, kind, format,
    // item, configuration, quantity). Unchanged parts — especially vendor/library parts like gears, motors, bearings
    // and fasteners — are copied from local disk in milliseconds even when exporting to a brand-new output folder.
    internal static class ExportCache
    {
        private const long MaxCacheBytes = 512L * 1024 * 1024;
        private const long PruneTargetBytes = 384L * 1024 * 1024;
        private const long MaxSingleFileBytes = 100L * 1024 * 1024;
        private static int putsSincePrune;
        private static int pruning;
        private static string customFolder;

        internal static void SetFolderForTests(string folder) { customFolder = folder; }

        internal static string CacheFolder()
        {
            if (!String.IsNullOrEmpty(customFolder)) return customFolder;
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AutoExport", "cache");
        }

        // Combines the row's own identity (document path + configuration) with the content stamp so distinct rows
        // sharing the same source-file dependency set (e.g. a top assembly and its sub-assemblies) never collide.
        internal static string Key(string rowKey, string stamp)
        {
            if (String.IsNullOrEmpty(stamp)) return null;
            using (var sha = System.Security.Cryptography.SHA1.Create())
            {
                string raw = "v2|" + (rowKey ?? "").ToLowerInvariant() + "|" + stamp;
                var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(raw));
                return BitConverter.ToString(bytes).Replace("-", "");
            }
        }

        private static string EntryPath(string key, string targetPath)
        {
            if (String.IsNullOrEmpty(key) || String.IsNullOrEmpty(targetPath)) return null;
            string ext = (Path.GetExtension(targetPath) ?? "").ToLowerInvariant();
            if (ext.Length == 0 || ext.Length > 12) return null;
            return Path.Combine(CacheFolder(), key + ext);
        }

        internal static bool TryCopy(string stamp, string targetPath)
        {
            try
            {
                string cached = EntryPath(stamp, targetPath);
                if (cached == null || !File.Exists(cached)) return false;
                var info = new FileInfo(cached);
                if (info.Length <= 0) return false;
                string dir = Path.GetDirectoryName(targetPath);
                if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(cached, targetPath, true);
                try { File.SetLastWriteTimeUtc(cached, DateTime.UtcNow); } catch (Exception) { }
                return true;
            }
            catch (Exception) { return false; }
        }

        internal static void Put(string stamp, string exportedPath)
        {
            try
            {
                if (String.IsNullOrEmpty(exportedPath) || !File.Exists(exportedPath)) return;
                var info = new FileInfo(exportedPath);
                if (info.Length <= 0 || info.Length > MaxSingleFileBytes) return;
                string cached = EntryPath(stamp, exportedPath);
                if (cached == null) return;
                string folder = Path.GetDirectoryName(cached);
                Directory.CreateDirectory(folder);
                string temp = cached + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(exportedPath, temp, true);
                    if (File.Exists(cached))
                    {
                        try { File.Delete(cached); } catch (Exception) { }
                    }
                    if (!File.Exists(cached)) File.Move(temp, cached);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception) { }
                }
                if (Interlocked.Increment(ref putsSincePrune) % 25 == 0)
                    SchedulePrune(folder);
            }
            catch (Exception) { }
        }

        private static void SchedulePrune(string folder)
        {
            if (Interlocked.CompareExchange(ref pruning, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ => {
                try { Prune(folder, MaxCacheBytes, PruneTargetBytes); }
                catch (Exception) { }
                finally { Interlocked.Exchange(ref pruning, 0); }
            });
        }

        internal static void Prune(string folder, long maxBytes, long targetBytes)
        {
            if (String.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
            var files = new DirectoryInfo(folder).GetFiles()
                .Where(f => !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                .ToList();
            long total = 0;
            foreach (var f in files) total += f.Length;
            if (total <= maxBytes) return;
            foreach (var f in files.OrderBy(item => item.LastWriteTimeUtc))
            {
                if (total <= targetBytes) break;
                try
                {
                    long len = f.Length;
                    f.Delete();
                    total -= len;
                }
                catch (Exception) { }
            }
        }
    }
}
