using System;
using System.IO;
using System.Security.Cryptography;

namespace MioLauncher
{
    internal static class FeedCache
    {
        internal static Feed ReadCache(string path)
        {
            try
            {
                if (!File.Exists(Paths.Check(path)) || new FileInfo(path).Length > 96 * 1024) return null;
                var feed = Feed.Parse(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
                return feed.CanReplace(Feed.Bundled) ? feed : null;
            }
            catch (Exception e) when (e is IOException || e is CryptographicException || e is UnauthorizedAccessException ||
                                      e is InvalidDataException || e is ArgumentException) { return null; }
        }

        internal static void SaveCache(string path, Feed feed)
        {
            Directory.CreateDirectory(Paths.Check(Path.GetDirectoryName(path)));
            string tmp = Paths.Check(path + "." + Guid.NewGuid().ToString("N"));
            byte[] bytes = ProtectedData.Protect(feed.Bytes, null, DataProtectionScope.CurrentUser);
            using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write)) output.Write(bytes, 0, bytes.Length);
            if (File.Exists(Paths.Check(path))) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
    }
}
