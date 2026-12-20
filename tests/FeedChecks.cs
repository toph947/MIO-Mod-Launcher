using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MioLauncher
{
    internal static class FeedChecks
    {
        internal static void Run(Action<bool, string> assert)
        {
            Feed bundled = Feed.Bundled;
            string json = Encoding.UTF8.GetString(bundled.Bytes);
            Mod[] seeds = Catalog.Seeds;
            Mod teleport = seeds[0], sprint = seeds[1];
            Mod[] history = bundled.Versions(teleport).ToArray();
            assert(bundled.Revision == 1 && bundled.Latest.SequenceEqual(seeds),
                "bundled feed preserves all five seed references");
            assert(history.Select(mod => mod.Version).SequenceEqual(new[] { "0.2.8-dev.1", "0.2.7-beta.1", "0.2.6-beta.1" }),
                "bundled teleport versions have the expected history");
            assert(seeds.Skip(1).All(seed => bundled.Versions(seed).Single() == seed),
                "bundled community Mods contain their pinned versions");
            assert(history[1].Url ==
                "https://github.com/toph947/NativeMapTeleport/releases/download/v0.2.7-beta.1/NativeMapTeleport-0.2.7-beta.1.zip",
                "historical release path belongs to the original repository");

            var input = Encoding.UTF8.GetBytes(json);
            Feed copy = Feed.Parse(input);
            input[0] = 0;
            copy.Bytes[0] = 0;
            copy.Latest[0] = sprint;
            assert(copy.CanReplace(bundled) && copy.Bytes[0] == (byte)'{' && copy.Latest[0] == teleport,
                "feed snapshots protect parsed input and latest release array");
            assert(Parse(json.Replace("\"revision\"", "\"revis\\u0069on\"")).CanReplace(bundled),
                "equivalent JSON content is accepted at the same revision");

            string advancedJson = AddVersion(json, teleport, "0.2.9-beta.2");
            advancedJson = AddVersion(advancedJson, teleport, "0.2.9");
            advancedJson = AddVersion(advancedJson, teleport, "0.2.9-beta.10");
            advancedJson = AddVersion(advancedJson, sprint, "1.10.0+build.8");
            assert(!Parse(advancedJson).CanReplace(bundled), "same revision cannot add or rewrite a release");
            advancedJson = Revision(advancedJson, 2);
            Feed advanced = Parse(advancedJson);
            assert(advanced.CanReplace(bundled), "higher revision extends each existing release history");
            assert(advanced.Latest[0].Version == "0.2.9" &&
                advanced.Versions(teleport).Take(3).Select(mod => mod.Version)
                    .SequenceEqual(new[] { "0.2.9", "0.2.9-beta.10", "0.2.9-beta.2" }),
                "SemVer compares release and numeric prerelease identifiers");
            Mod newSprint = advanced.Latest[1];
            assert(newSprint.Version == "1.10.0+build.8" && newSprint.Id == sprint.Id &&
                newSprint.Main == sprint.Main && newSprint.Folder == sprint.Folder && newSprint.Icon == sprint.Icon &&
                newSprint.FileName == "Sprint-1.10.0+build.8.zip" &&
                newSprint.Url == "https://thunderstore.io/package/download/Brynzananas/Sprint/1.10.0%2Bbuild.8/",
                "updated community release preserves its local identity and original publisher");
            assert(!bundled.CanReplace(advanced), "lower revision cannot replace an accepted snapshot");
            assert(!Parse(Revision(json, 3)).CanReplace(advanced), "higher revision cannot roll back accepted versions");

            string historicHash = history[1].Hash;
            string modifiedHistory = json.Replace(historicHash, new string('A', 64));
            assert(!Parse(modifiedHistory).CanReplace(bundled) && !Parse(Revision(modifiedHistory, 2)).CanReplace(bundled),
                "same or higher revision cannot redefine a historic ZIP hash");
            string modifiedDll = json.Replace(history[1].Files[history[1].Main], new string('A', 64));
            assert(!Parse(Revision(modifiedDll, 2)).CanReplace(bundled), "higher revision cannot redefine a historic DLL hash");
            string changedHistoryJson = json.Replace("\"0.2.7-beta.1\"", "\"0.2.5-beta.1\"");
            assert(!Parse(Revision(changedHistoryJson, 2)).CanReplace(bundled),
                "higher revision cannot replace a historic version");
            assert(!Parse(Revision(AddVersion(json, teleport, "0.2.7-beta.2"), 2)).CanReplace(bundled),
                "a newly listed release must sort newer than all known releases");
            Reject(assert, AddVersionSameFiles(json, teleport, "0.2.9"), "ambiguous release reusing DLL and manifest");

            Reject(assert, json.Replace("\"revision\": 1", "\"revision\": 1, \"revis\\u0069on\": 1"), "duplicate field");
            Reject(assert, json.Replace("\"schema\": 1", "\"schema\": 2"), "schema mismatch");
            Reject(assert, json.Replace("\"revision\": 1", "\"revision\": 0"), "invalid revision");
            Reject(assert, json.Replace("\"revision\": 1", "\"revision\": 01"), "non-JSON number");
            Reject(assert, json.Replace("\"revision\": 1", "\"revision\": \"1\""), "revision string");
            Reject(assert, json.Replace(Catalog.GameHash, new string('7', 64)), "game hash mismatch");
            Reject(assert, json.Replace("\"loaderVersion\": \"2.0.3\"", "\"loaderVersion\": \"2.1.0\""), "loader mismatch");
            Reject(assert, json.Replace("\"apiVersion\": \"2.0.3\"", "\"apiVersion\": \"2.1.0\""), "API mismatch");
            Reject(assert, json.Replace(sprint.Id, "unknown.mod"), "unknown mod ID");
            Reject(assert, json.Replace(teleport.Hash, new string('A', 64)), "changed seed hash");
            Reject(assert, json.Replace(teleport.Hash, new string('Z', 64)), "invalid hash");
            Reject(assert, json.Replace("\"0.2.8-dev.1\"", "\"0.2.9\""), "missing seed release");
            Reject(assert, json.Replace("\"schema\": 1", "\"schema\": 1, \"script\": \"Install.ps1\""), "unknown root field");
            Reject(assert, json.Replace("\"version\": \"0.2.8-dev.1\"",
                "\"version\": \"0.2.8-dev.1\", \"url\": \"https://example.com/mod.zip\""), "arbitrary release URL");
            Reject(assert, AddVersion(json, teleport, "0.2.8-dev.1"), "duplicate release version");
            Reject(assert, AddVersion(AddVersion(json, teleport, "0.2.9+one"), teleport, "0.2.9+two"), "same SemVer precedence");
            foreach (string version in new[] { "v1.2.3", "1.2", "1.2.3-beta.01", "01.2.3", "1.2.3+", "1.2.3-../x", "1.2.3/x" })
                Reject(assert, AddVersion(json, teleport, version), "invalid SemVer " + version);
            Reject(assert, json.TrimEnd().TrimEnd('}'), "truncated input");
            Reject(assert, json + "{}", "trailing input");
            Reject(assert, json.Insert(1, "/* comment */"), "non-JSON comment");
            Reject(assert, "[]" + new string(' ', 64 * 1024), "oversized input");
            Reject(assert, new byte[] { 0xC0, 0xAF }, "invalid UTF-8");

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            try
            {
                Feed.FetchAsync(cancelled.Token).GetAwaiter().GetResult();
                assert(false, "cancelled request exits without reading the feed");
            }
            catch (OperationCanceledException)
            {
                assert(true, "cancelled request exits without reading the feed");
            }
        }

        private static string Revision(string json, int revision) =>
            json.Replace("\"revision\": 1", "\"revision\": " + revision);

        private static string AddVersion(string json, Mod mod, string version)
        {
            int key = json.IndexOf("\"" + mod.Id + "\"", StringComparison.Ordinal);
            int start = json.IndexOf('[', key) + 1;
            using var sha = SHA256.Create();
            string digest = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(mod.Id + "\0" + version)))
                .Replace("-", "");
            string entry = $"{{\"version\":\"{version}\",\"zipSha256\":\"{digest}\"," +
                $"\"dllSha256\":\"{digest}\",\"jsonSha256\":\"{mod.Files["mod.json"]}\"}},";
            return json.Insert(start, entry);
        }

        private static string AddVersionSameFiles(string json, Mod mod, string version)
        {
            int key = json.IndexOf("\"" + mod.Id + "\"", StringComparison.Ordinal);
            int start = json.IndexOf('[', key) + 1;
            string entry = $"{{\"version\":\"{version}\",\"zipSha256\":\"{mod.Hash}\"," +
                $"\"dllSha256\":\"{mod.Files[mod.Main]}\",\"jsonSha256\":\"{mod.Files["mod.json"]}\"}},";
            return json.Insert(start, entry);
        }

        private static Feed Parse(string json) => Feed.Parse(Encoding.UTF8.GetBytes(json));

        private static void Reject(Action<bool, string> assert, string json, string message) =>
            Reject(assert, Encoding.UTF8.GetBytes(json), message);

        private static void Reject(Action<bool, string> assert, byte[] bytes, string message)
        {
            try
            {
                Feed.Parse(bytes);
            }
            catch (InvalidDataException)
            {
                assert(true, "feed rejects " + message);
                return;
            }
            assert(false, "feed rejects " + message);
        }
    }
}
