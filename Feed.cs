#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace MioLauncher
{
    internal sealed class Feed
    {
        private const string Endpoint = "https://raw.githubusercontent.com/toph947/MIO-Mod-Launcher/main/catalog/v1.json";
        private const string LoaderVersion = "2.0.3";
        private const string ApiVersion = "2.0.3";
        private const int MaxBytes = 64 * 1024;
        private const int MaxVersions = 64;
        private static readonly Lazy<Feed> Embedded = new Lazy<Feed>(ReadBundled);
        private static readonly Regex Sha256 = new Regex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant);
        private readonly byte[] bytes;
        private readonly Dictionary<string, Mod[]> versions;
        private readonly Mod[] latest;

        private Feed(int revision, Dictionary<string, Mod[]> versions, byte[] bytes)
        {
            Revision = revision;
            this.bytes = bytes;
            this.versions = versions;
            latest = Catalog.Seeds.Select(mod => versions[mod.Id][0]).ToArray();
        }

        public static Feed Bundled => Embedded.Value;
        public Mod[] Latest => (Mod[])latest.Clone();
        public int Revision { get; }
        internal byte[] Bytes => (byte[])bytes.Clone();

        public IEnumerable<Mod> Versions(Mod latest)
        {
            return versions.TryGetValue(latest.Id, out Mod[]? known)
                ? Array.AsReadOnly(known)
                : (IEnumerable<Mod>)Array.Empty<Mod>();
        }

        internal bool CanReplace(Feed old)
        {
            if (Revision < old.Revision)
                return false;

            foreach (var entry in old.versions)
            {
                Mod[] previous = entry.Value;
                Mod[] candidate = versions[entry.Key];
                int added = candidate.Length - previous.Length;
                if (added < 0 || (Revision == old.Revision && added != 0))
                    return false;

                // Every retained release must occupy the same position relative to the oldest known release.
                for (int i = 0; i < previous.Length; i++)
                {
                    Mod original = previous[i];
                    Mod replacement = candidate[i + added];
                    if (replacement.Version != original.Version || !SameHashes(replacement, original))
                        return false;
                }
            }
            return true;
        }

        public static async Task<Feed> FetchAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(token);
            pending.CancelAfter(TimeSpan.FromSeconds(6));
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseDefaultCredentials = false,
                AutomaticDecompression = DecompressionMethods.None
            };
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MIO-Mod-Launcher/0.2.0-preview.1");

            try
            {
                using HttpResponseMessage response = await client.GetAsync(
                    Endpoint, HttpCompletionOption.ResponseHeadersRead, pending.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new HttpRequestException($"目录服务器返回 HTTP {(int)response.StatusCode}。");

                long? length = response.Content.Headers.ContentLength;
                if (length == 0 || length > MaxBytes || response.Content.Headers.ContentEncoding.Count != 0)
                    throw Invalid("响应大小或内容编码无效");

                // Disposing the response also cancels pending .NET Framework stream reads.
                using CancellationTokenRegistration abort = pending.Token.Register(response.Dispose);
                using Stream input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var output = new MemoryStream();
                var buffer = new byte[4096];
                while (true)
                {
                    int count = await input.ReadAsync(buffer, 0, buffer.Length, pending.Token).ConfigureAwait(false);
                    if (count == 0)
                        break;
                    if (output.Length + count > MaxBytes)
                        throw Invalid("响应超过允许大小");
                    output.Write(buffer, 0, count);
                }
                pending.Token.ThrowIfCancellationRequested();
                if (length.HasValue && output.Length != length.Value)
                    throw Invalid("响应内容不完整");

                Feed feed = Parse(output.ToArray());
                pending.Token.ThrowIfCancellationRequested();
                return feed;
            }
            catch (Exception ex) when (pending.IsCancellationRequested &&
                (ex is OperationCanceledException || ex is ObjectDisposedException ||
                 ex is HttpRequestException || ex is WebException || ex is IOException))
            {
                token.ThrowIfCancellationRequested();
                throw new TimeoutException("读取远程模组目录超时。", ex);
            }
        }

        public static Feed Parse(byte[] bytes)
        {
            if (bytes.Length == 0 || bytes.Length > MaxBytes)
                throw Invalid("文件大小无效");

            bytes = (byte[])bytes.Clone();
            string text;
            try
            {
                text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException ex)
            {
                throw new InvalidDataException("模组目录必须使用 UTF-8。", ex);
            }

            var root = RequireObject(new Json(text).Read(), "schema", "revision", "gameSha256",
                "loaderVersion", "apiVersion", "mods");
            if (!(root["schema"] is int schema) || schema != 1 ||
                !(root["revision"] is int revision) || revision < 1 ||
                RequireHash(root["gameSha256"]) != Catalog.GameHash ||
                RequireString(root["loaderVersion"]) != LoaderVersion ||
                RequireString(root["apiVersion"]) != ApiVersion)
                throw Invalid("清单版本或游戏与前置版本不兼容");

            Mod[] seeds = Catalog.Seeds;
            var entries = RequireObject(root["mods"], seeds.Select(mod => mod.Id).ToArray());
            var versions = new Dictionary<string, Mod[]>(StringComparer.Ordinal);
            foreach (Mod seed in seeds)
                versions.Add(seed.Id, ReadVersions(seed, entries[seed.Id]));
            return new Feed(revision, versions, bytes);
        }

        private static Feed ReadBundled()
        {
            using Stream input = typeof(Feed).Assembly.GetManifestResourceStream("v1.json")
                ?? throw Invalid("找不到内置目录");
            using var output = new MemoryStream();
            input.CopyTo(output);
            return Parse(output.ToArray());
        }

        private static Mod[] ReadVersions(Mod seed, object value)
        {
            if (!(value is List<object> entries) || entries.Count == 0 || entries.Count > MaxVersions)
                throw Invalid("模组版本列表无效");

            var releases = new List<(SemVer Version, Mod Mod)>(entries.Count);
            var contentPairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool hasSeed = false;
            foreach (object entry in entries)
            {
                var fields = RequireObject(entry, "version", "zipSha256", "dllSha256", "jsonSha256");
                string version = RequireString(fields["version"]);
                var order = new SemVer(version);
                string zip = RequireHash(fields["zipSha256"]);
                string dll = RequireHash(fields["dllSha256"]);
                string metadata = RequireHash(fields["jsonSha256"]);

                Mod release;
                if (version == seed.Version)
                {
                    if (zip != seed.Hash || dll != seed.Files[seed.Main] || metadata != seed.Files["mod.json"])
                        throw Invalid("内置模组版本的 SHA-256 校验值已变更");
                    hasSeed = true;
                    release = seed;
                }
                else
                {
                    // Package names and release sources come from the fixed seed; only its version may vary.
                    string url = seed.Url.Replace(seed.Version, Uri.EscapeDataString(version));
                    release = new Mod(seed.Name, version, seed.Author, seed.Description, seed.Notes,
                        seed.Icon, seed.Color, seed.Id, seed.Folder, seed.Main, url, zip, dll, metadata);
                }
                string contentPair = dll + ":" + metadata;
                if (!contentPairs.Add(contentPair))
                    throw Invalid("模组版本共享相同的 DLL 与 mod.json 校验值");
                releases.Add((order, release));
            }
            if (!hasSeed)
                throw Invalid("清单缺少内置模组版本");

            releases.Sort((a, b) => b.Version.CompareTo(a.Version));
            for (int i = 1; i < releases.Count; i++)
                if (releases[i - 1].Version.CompareTo(releases[i].Version) == 0)
                    throw Invalid("模组存在重复版本或同优先级版本");
            return releases.Select(release => release.Mod).ToArray();
        }

        private static bool SameHashes(Mod a, Mod b) =>
            a.Hash == b.Hash && a.Files[a.Main] == b.Files[b.Main] && a.Files["mod.json"] == b.Files["mod.json"];

        private static Dictionary<string, object> RequireObject(object value, params string[] keys)
        {
            if (!(value is Dictionary<string, object> fields) || fields.Count != keys.Length ||
                keys.Any(key => !fields.ContainsKey(key)))
                throw Invalid("缺少字段或包含不支持的字段");
            return fields;
        }

        private static string RequireString(object value) =>
            value as string ?? throw Invalid("字段必须为字符串");

        private static string RequireHash(object value)
        {
            string hash = RequireString(value);
            if (!Sha256.IsMatch(hash))
                throw Invalid("SHA-256 校验值无效");
            return hash.ToUpperInvariant();
        }

        private static InvalidDataException Invalid(string message) =>
            new InvalidDataException($"模组目录无效：{message}。");

        private sealed class SemVer : IComparable<SemVer>
        {
            private static readonly Regex Pattern = new Regex(
                @"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)" +
                @"(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z",
                RegexOptions.CultureInvariant);
            private readonly string[] core;
            private readonly string[] prerelease;

            public SemVer(string version)
            {
                if (version.Length > 100)
                    throw Invalid("模组版本号过长");
                Match match = Pattern.Match(version);
                if (!match.Success)
                    throw Invalid("模组版本号必须符合 SemVer");
                core = new[] { match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value };
                prerelease = match.Groups[4].Success ? match.Groups[4].Value.Split('.') : Array.Empty<string>();
                if (prerelease.Any(part => part.Length > 1 && part[0] == '0' && Numeric(part)))
                    throw Invalid("SemVer 预发布数字标识不能带前导零");
            }

            public int CompareTo(SemVer? other)
            {
                if (other == null)
                    return 1;
                for (int i = 0; i < core.Length; i++)
                {
                    int comparison = CompareNumbers(core[i], other.core[i]);
                    if (comparison != 0)
                        return comparison;
                }
                if (prerelease.Length == 0 || other.prerelease.Length == 0)
                    return other.prerelease.Length.CompareTo(prerelease.Length);
                for (int i = 0; i < Math.Min(prerelease.Length, other.prerelease.Length); i++)
                {
                    string a = prerelease[i], b = other.prerelease[i];
                    bool aNumeric = Numeric(a), bNumeric = Numeric(b);
                    if (aNumeric != bNumeric)
                        return aNumeric ? -1 : 1;
                    int comparison = aNumeric ? CompareNumbers(a, b) : string.CompareOrdinal(a, b);
                    if (comparison != 0)
                        return comparison;
                }
                return prerelease.Length.CompareTo(other.prerelease.Length);
            }

            private static bool Numeric(string part) => part.All(ch => ch >= '0' && ch <= '9');

            private static int CompareNumbers(string a, string b) =>
                a.Length == b.Length ? string.CompareOrdinal(a, b) : a.Length.CompareTo(b.Length);
        }

        // The version 1 format only needs JSON objects, arrays, strings, and whole numbers.
        private sealed class Json
        {
            private static readonly Regex Token = new Regex(
                "\\G[ \\t\\r\\n]*(\"(?:[^\"\\\\\\x00-\\x1F]|\\\\(?:[\"\\\\/bfnrt]|u[0-9a-fA-F]{4}))*\"" +
                @"|-?(?:0|[1-9][0-9]*)|[{}\[\]:,])",
                RegexOptions.CultureInvariant);
            private readonly string text;
            private int offset;

            public Json(string text) => this.text = text;

            public object Read()
            {
                object value = ReadValue(0);
                while (offset < text.Length && " \t\r\n".IndexOf(text[offset]) >= 0)
                    offset++;
                if (offset != text.Length)
                    throw Invalid("JSON 文档末尾包含多余内容");
                return value;
            }

            private object ReadValue(int depth)
            {
                if (depth > 4)
                    throw Invalid("JSON 嵌套过深");
                string token = Take();
                if (token == "{")
                    return ReadObject(depth);
                if (token == "[")
                    return ReadArray(depth);
                if (token[0] == '"')
                    return DecodeString(token);
                if (int.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number))
                    return number;
                throw Invalid("JSON 字段值无效");
            }

            private Dictionary<string, object> ReadObject(int depth)
            {
                var fields = new Dictionary<string, object>(StringComparer.Ordinal);
                if (TryTake("}"))
                    return fields;
                do
                {
                    string key = DecodeString(Take());
                    if (!TryTake(":") || fields.ContainsKey(key))
                        throw Invalid("JSON 字段缺少分隔符或重复");
                    fields.Add(key, ReadValue(depth + 1));
                }
                while (TryTake(","));
                if (!TryTake("}"))
                    throw Invalid("JSON 对象不完整");
                return fields;
            }

            private List<object> ReadArray(int depth)
            {
                var entries = new List<object>();
                if (TryTake("]"))
                    return entries;
                do
                {
                    entries.Add(ReadValue(depth + 1));
                }
                while (TryTake(","));
                if (!TryTake("]"))
                    throw Invalid("JSON 数组不完整");
                return entries;
            }

            private bool TryTake(string expected)
            {
                int saved = offset;
                if (Take() == expected)
                    return true;
                offset = saved;
                return false;
            }

            private string Take()
            {
                Match match = Token.Match(text, offset);
                if (!match.Success)
                    throw Invalid("JSON 语法无效");
                offset += match.Length;
                return match.Groups[1].Value;
            }

            private static string DecodeString(string token)
            {
                if (token[0] != '"')
                    throw Invalid("JSON 字段名称必须为字符串");
                return Regex.Unescape(token.Substring(1, token.Length - 2));
            }
        }
    }
}
