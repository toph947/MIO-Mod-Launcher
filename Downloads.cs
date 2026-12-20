#nullable enable

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace MioLauncher
{
    internal static class Downloads
    {
        private const int MaxRedirects = 5;
        private const int BufferSize = 64 * 1024;
        private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
        private static readonly HttpClient Client = CreateClient();

        internal static Task<string> FetchAsync(
            Asset asset, string cacheRoot, IProgress<string> progress, CancellationToken cancellation)
        {
            return Task.Run(() => FetchCoreAsync(asset, cacheRoot, progress, cancellation), cancellation);
        }

        internal static bool Matches(string file, string expected)
        {
            if (expected.Length != 64 && expected.Length != 128)
                return false;

            try
            {
                using var input = File.OpenRead(file);
                using HashAlgorithm algorithm = expected.Length == 64 ? SHA256.Create() : SHA512.Create();
                string actual = BitConverter.ToString(algorithm.ComputeHash(input)).Replace("-", "");
                return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
        }

        internal static bool IsAllowed(Uri uri)
        {
            if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
                uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                return false;

            switch (uri.IdnHost)
            {
                case "builds.dotnet.microsoft.com":
                case "github.com":
                case "release-assets.githubusercontent.com":
                case "thunderstore.io":
                case "ccdn.thunderstore.io":
                    return true;
                default:
                    return false;
            }
        }

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.None
            };
            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MIO-Mod-Launcher/0.2.0");
            return client;
        }

        private static async Task<string> FetchCoreAsync(
            Asset asset, string cacheRoot, IProgress<string> progress, CancellationToken cancellation)
        {
            if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out Uri? source) || !IsAllowed(source))
                throw Error(asset, "下载地址不在受信任的 HTTPS 来源名单中。");

            if (!IsHexHash(asset.Hash) || asset.Limit <= 0 ||
                asset.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw Error(asset, "内置下载清单中的资产配置无效。");

            string extension = Path.GetExtension(asset.FileName).ToLowerInvariant();
            if (extension != ".zip" && extension != ".exe")
                throw Error(asset, "内置下载清单中的文件类型无效。");

            string cacheDirectory = Path.Combine(cacheRoot, asset.Hash.ToUpperInvariant());
            string partialPath = Path.Combine(cacheDirectory, Guid.NewGuid().ToString("N") + ".download");
            bool partialCreated = false;
            using var timeout = new CancellationTokenSource(DownloadTimeout);
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);

            try
            {
                DirectoryInfo directory = Directory.CreateDirectory(Paths.Check(cacheDirectory));
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw Error(asset, "下载缓存目录是重解析点，无法写入。");

                string cached = FindCacheSlot(asset, cacheDirectory, out bool cacheHit);
                if (cacheHit)
                {
                    cancellation.ThrowIfCancellationRequested();
                    progress?.Report($"{asset.Name}：使用已校验的缓存");
                    return cached;
                }

                using (var partial = new FileStream(partialPath, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    partialCreated = true;
                    progress?.Report($"{asset.Name}：正在连接下载服务器");
                    await TransferAsync(asset, source, partial, progress, pending.Token).ConfigureAwait(false);
                }

                pending.Token.ThrowIfCancellationRequested();
                progress?.Report($"{asset.Name}：正在校验下载内容");
                if (!Matches(partialPath, asset.Hash))
                    throw Error(asset, "文件校验值与下载清单记录不符。");
                if (!HasExpectedFormat(partialPath, extension))
                    throw Error(asset, "文件格式校验失败。");

                string result = Publish(asset, cacheDirectory, partialPath, pending.Token, out bool moved);
                partialCreated = !moved;
                progress?.Report($"{asset.Name}：下载完成");
                return result;
            }
            catch (Exception ex) when (pending.IsCancellationRequested &&
                (ex is OperationCanceledException || ex is ObjectDisposedException ||
                 ex is HttpRequestException || ex is WebException || ex is IOException))
            {
                cancellation.ThrowIfCancellationRequested();
                throw Error(asset, "下载超时，请检查网络后重试。");
            }
            catch (HttpRequestException)
            {
                throw Error(asset, "连接下载服务器失败，请检查网络后重试。");
            }
            catch (WebException)
            {
                throw Error(asset, "读取服务器响应失败，请检查网络后重试。");
            }
            catch (UnauthorizedAccessException)
            {
                throw Error(asset, "无法写入下载缓存，请检查目录权限。");
            }
            catch (IOException)
            {
                throw Error(asset, "读取下载内容或写入缓存失败，请检查网络和磁盘空间。");
            }
            finally
            {
                if (partialCreated)
                {
                    try { File.Delete(partialPath); }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        private static bool IsHexHash(string hash)
        {
            if (hash.Length != 64 && hash.Length != 128)
                return false;

            foreach (char digit in hash)
            {
                if (!Uri.IsHexDigit(digit))
                    return false;
            }

            return true;
        }

        private static string FindCacheSlot(Asset asset, string directory, out bool cacheHit)
        {
            string stem = Path.GetFileNameWithoutExtension(asset.FileName);
            string extension = Path.GetExtension(asset.FileName);
            for (int index = 0; index < 32; index++)
            {
                string name = index == 0 ? asset.FileName : $"{stem}-{index}{extension}";
                string path = Path.Combine(directory, name);
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    cacheHit = false;
                    return path;
                }

                var file = new FileInfo(path);
                if (file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                    file.Length <= asset.Limit && Matches(path, asset.Hash) && HasExpectedFormat(path, extension))
                {
                    cacheHit = true;
                    return path;
                }
            }

            throw Error(asset, "缓存目录中的同名文件过多，无法保存此下载。");
        }

        private static string Publish(
            Asset asset, string directory, string partialPath, CancellationToken cancellation, out bool moved)
        {
            moved = false;
            while (true)
            {
                string destination = FindCacheSlot(asset, directory, out bool cacheHit);
                cancellation.ThrowIfCancellationRequested();
                if (cacheHit)
                    return destination;

                try
                {
                    File.Move(partialPath, destination);
                    moved = true;
                    return destination;
                }
                catch (IOException) when (File.Exists(destination) || Directory.Exists(destination))
                {
                    // Another download or user file occupied this name after the directory check.
                }
            }
        }

        private static async Task TransferAsync(Asset asset, Uri source, Stream output,
            IProgress<string>? progress, CancellationToken cancellation)
        {
            using HttpResponseMessage response = await OpenAsync(asset, source, cancellation).ConfigureAwait(false);
            long? length = response.Content.Headers.ContentLength;
            if (length == 0 || length > asset.Limit)
                throw Error(asset, "服务器返回的文件大小超出允许范围。");

            // .NET Framework response streams may only unblock when the response is disposed.
            using CancellationTokenRegistration abort = cancellation.Register(response.Dispose);
            using Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            var refresh = Stopwatch.StartNew();
            long received = 0;
            progress?.Report($"{asset.Name}：正在下载");

            while (true)
            {
                int count = await input.ReadAsync(buffer, 0, buffer.Length, cancellation).ConfigureAwait(false);
                if (count == 0)
                    break;
                received += count;
                if (received > asset.Limit)
                    throw Error(asset, "收到的文件超出允许大小。");

                await output.WriteAsync(buffer, 0, count, cancellation).ConfigureAwait(false);
                if (refresh.ElapsedMilliseconds >= 250)
                {
                    string status = length.HasValue
                        ? $"{Math.Min(100, received * 100 / length.Value)}%"
                        : $"{received / 1024.0:F0} KB";
                    progress?.Report($"{asset.Name}：正在下载 {status}");
                    refresh.Restart();
                }
            }

            cancellation.ThrowIfCancellationRequested();
            if (received == 0 || (length.HasValue && received != length))
                throw Error(asset, "服务器返回的文件内容不完整。");
        }

        private static async Task<HttpResponseMessage> OpenAsync(
            Asset asset, Uri source, CancellationToken cancellation)
        {
            Uri current = source;
            for (int count = 0; count <= MaxRedirects; count++)
            {
                HttpResponseMessage response = await Client.GetAsync(
                    current, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.OK)
                    return response;

                using (response)
                {
                    int status = (int)response.StatusCode;
                    if (status != 301 && status != 302 && status != 303 && status != 307 && status != 308)
                        throw Error(asset, $"服务器返回 HTTP {status}。");

                    Uri? location = response.Headers.Location;
                    if (location == null || !Uri.TryCreate(current, location, out Uri? next) || !IsAllowed(next))
                        throw Error(asset, "服务器将下载重定向到了不受信任的地址。");
                    current = next;
                }
            }

            throw Error(asset, "下载重定向次数过多。");
        }

        private static bool HasExpectedFormat(string path, string extension)
        {
            try
            {
                using var input = File.OpenRead(path);
                if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    using var archive = new ZipArchive(input, ZipArchiveMode.Read);
                    return archive.Entries.Count != 0;
                }

                using var header = new BinaryReader(input);
                if (input.Length < 64 || header.ReadUInt16() != 0x5A4D)
                    return false;

                input.Position = 0x3C;
                uint peHeader = header.ReadUInt32();
                if (peHeader < 64 || peHeader > input.Length - 4)
                    return false;

                input.Position = peHeader;
                return header.ReadUInt32() == 0x00004550;
            }
            catch (InvalidDataException)
            {
                return false;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
        }

        private static InvalidOperationException Error(Asset asset, string reason)
        {
            return new InvalidOperationException($"{asset.Name}：{reason}");
        }
    }
}
