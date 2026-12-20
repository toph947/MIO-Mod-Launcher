using System;
using System.IO;

namespace MioLauncher
{
    internal static class UpdateChecks
    {
        internal static void Run(Action<bool, string> assert, string parent)
        {
            string root = Paths.Check(Path.Combine(parent, "pending-recovery-" + Guid.NewGuid().ToString("N")));
            string backup = Paths.At(root, ".mio-backups/NativeMapTeleport/20261221-020000-0000000-abcdef12/files");
            string stage = Paths.At(root, ".mio-update-0123456789abcdef");
            string live = Paths.At(root, "mods/NativeMapTeleport");
            Directory.CreateDirectory(backup);
            Directory.CreateDirectory(stage);
            File.WriteAllText(Paths.At(backup, "mod.json"), "{}");
            string journal = Paths.At(root, ".mio-update.pending");
            Directory.CreateDirectory(Paths.At(root, ".mio-backups/NativeMapTeleport"));
            File.WriteAllText(journal, string.Join("\n", "1", "NativeMapTeleport",
                ".mio-update-0123456789abcdef",
                ".mio-backups/NativeMapTeleport/20261221-020000-0000000-abcdef12",
                "mods/NativeMapTeleport", "old-moved"));
            try
            {
                assert(Updates.RecoverPending(root) == null && Directory.Exists(live) &&
                    File.Exists(Paths.At(live, "mod.json")) && !File.Exists(journal),
                    "recover pending update after old directory move");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }
    }
}
