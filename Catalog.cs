using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace MioLauncher
{
    internal class Asset
    {
        public readonly string Name, Url, Hash, FileName;
        public readonly int Limit;
        public Asset(string name, string url, string hash, string fileName, int limit = 4 * 1024 * 1024)
        {
            Name = name;
            Url = url;
            Hash = hash;
            FileName = fileName;
            Limit = limit;
        }
    }

    internal sealed class Mod : Asset
    {
        public readonly string Version, Id, Folder, Main, Icon, Color, Description, Author, Notes;
        public readonly Dictionary<string, string> Files;

        public Mod(string name, string version, string author, string description, string notes,
                   string icon, string color, string id, string folder, string main,
                   string url, string zipHash, string dllHash, string jsonHash)
            : base(name, url, zipHash, folder + "-" + version + ".zip")
        {
            Version = version;
            Author = author;
            Description = description;
            Notes = notes;
            Icon = icon;
            Color = color;
            Id = id;
            Folder = folder;
            Main = main;
            Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [main] = dllHash, ["mod.json"] = jsonHash
            };
        }
    }

    internal static class Catalog
    {
        public const string GameHash = "D59F30BA32B4859E1118E063CFB160620ABEF8CA6DE8CE5748DA6EFA1D4212DC";
        public const string ApiId = "io.github.mio-modding.mio-modding-api";
        public const string ApiFolder = "MioModdingApi";
        public const string LoaderDir = "mio-mod-loader";
        public const string Proxy = "winhttp.dll";
        const string Community = "https://thunderstore.io/package/download/";

        public static readonly Asset Runtime = new Asset(".NET 8 x64 运行库",
            "https://builds.dotnet.microsoft.com/dotnet/Runtime/8.0.34/dotnet-runtime-8.0.34-win-x64.exe",
            "88b85dd84f4061d593177a1bad1cfda6d1b260fb950de5dd4d8457b17a89fbfc0fedfe8e90878915c2f3632e9385bf7bb51e5c4a6a2af2c9f45656ce22b0ff5a",
            "dotnet-runtime-8.0.34-win-x64.exe", 32 * 1024 * 1024);

        public static readonly Asset Loader = new Asset("MIO Mod Loader 2.0.3",
            "https://github.com/MIO-Modding/mod-loader/releases/download/2.0.3/mio-mod-loader.zip",
            "1B4AACA321866CDCDD673BCBF9121A1DA99B8B3ED166944FF4FA78768CD7442F",
            "mio-mod-loader.zip", 18 * 1024 * 1024);
        public static readonly Asset Api = new Asset("MIO Modding API 2.0.3",
            "https://github.com/MIO-Modding/mio-modding-api/releases/download/2.0.3/MioModdingApi.zip",
            "D86BA6ACFD71D3530D5C07038CE356A677BB9466F604D19E40D502A43747D7CB",
            "MioModdingApi.zip");

        // Only runtime files are installed. Do not replace the game's INSTALL.txt or install debug symbols.
        const string Native = "mio-mod-loader/runtimes/win-x64/native/";
        public static readonly Dictionary<string, string> LoaderFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [Proxy] = "483C3D2B28651EDCCFBA2D08D8A099A899768B5C1E5F807E74653EF1719633CA",
            ["mio-mod-loader/MioBinds.dll"] = "4853251B35E2C5640432FC7720EEA0AFB929D743F757705EA8969B80C1573A14",
            ["mio-mod-loader/MioModLoader.dll"] = "3EFF6E87AFAB2BC6207669238BE10FB07AABC2CA6B88F153BCA36C821E631949",
            ["mio-mod-loader/MioModLoader.runtimeconfig.json"] = "9538B428570D430A731CD2B23C1707F2B4417009F429ECC8C96C04B9F25FE4FD",
            ["mio-mod-loader/PolyHook2.NET.dll"] = "712D30D27B5F4BF31A3CCC6E51815C09D140BAB0A4945FF772414FF3F854F2C3",
            [Native + "asmjit.dll"] = "86C0D66C8FD100730EF653D38335205BFAFFC06C0E747903D020341DE69880E1",
            [Native + "asmtk.dll"] = "3968B1D18A7D212801F2227F8211012B34C7AF58B42CE5DF467ABF0B3A27FA6F",
            [Native + "cpolyhook2.dll"] = "83292FEA3B23EEBE2F97F95B9E03DF15C3A0D3A9A0728AF1F9C8548F751ACF69",
            [Native + "PolyHook_2.dll"] = "E20AA8BCA1B58CDDE2F84F09A1FF2029CF4FB266E034A023B2EE6FFEAB26E5AC",
            [Native + "Zydis.dll"] = "12F1AC3C3C31603737F27A864F669CA93B800B4D78A81CD69E9578BC7BEFD044"
        };
        public static readonly Dictionary<string, string> ApiFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["MioModdingApi.dll"] = "1218FC66C973D5862DF708EEF817DC02EAFFD02CB793BBA9607533319BD8C0B4",
            ["mod.json"] = "4DE2BEC02518B67B9342935FAA24022064CB1E2D0AB92856D8A83FE0700217B7"
        };

        internal static readonly Mod TeleportSeed = new Mod("原生地图传送", "0.2.8-dev.1", "toph947",
            "在原生地图锁定已发现的图标，确认后跨区传送。",
            "测试版。按手柄 A、键盘 Enter 或鼠标单击确认。请等保存完成再传送。",
            "MapPin", "#056F67", "local.mio.native-map-teleport", "NativeMapTeleport", "NativeMapTeleport.dll",
            "https://github.com/toph947/NativeMapTeleport/releases/download/v0.2.8-dev.1/NativeMapTeleport-0.2.8-dev.1.zip",
            "1054AC9CAA11F1AC1D9A625515D9576D9723BE6CE888B5A761C762B7C310B20F",
            "A93E8F16C9973818A88C9C05CD5AA3BE250BA253269BD3738604FD64071860EE",
            "1AD6C6D439764772DC7ACA10929769EB36C734EFDDA54279E11E41758BD3B186");

        internal static readonly Mod[] Seeds =
        {
            TeleportSeed,
            new Mod("地面冲刺", "1.1.0", "Brynzananas", "在地面按住滑翔键冲刺，可在设置里调整速度。",
                "默认速度倍率为 150%。", "Zap", "#A25A17", "io.github.mio-modding.sprint", "Sprint", "Sprint.dll",
                Community + "Brynzananas/Sprint/1.1.0/",
                "7C8DE63386922B50301CEECAD211728AE0D2968D76304844FF94881D1E4C02C4",
                "4A186F03F6BF6F30BA268C59B8BBB1D412A6DE685B89860CC5BCE086C330AD61",
                "CE4C93E552E5B49C7864205629FB48AEFFB4E526FC57118AEDCB07724FED1BBC"),
            new Mod("首领再战", "0.0.6", "Etacam", "再次挑战首领，支持连续挑战模式。",
                "实验性模组。按 Insert 打开菜单。部分首领尚不可用，建议先备份存档。",
                "Swords", "#B35348", "io.github.mio-modding.mio-boss-refight-mod", "MioBossRefightMod", "MioBossRefightMod.dll",
                Community + "Etacam/BossRefightMod/0.0.6/",
                "064F0DF1584E075E6BA9671B5897A5477BED32F046DA3C28B9BD1BF229C2727D",
                "F2A926D22B9EE618A3DACBACD5FE02B0B1C7F04FD224F3047839033A72783700",
                "537138B7BC0056C65B21E5043A7509841A7F0FDC21881E4172D9DD6E64567523"),
            new Mod("触须配色", "1.0.2", "InterestedSC2", "改变 MIO 触须的颜色。", "仅调整角色外观。",
                "Palette", "#795494", "io.github.theomnipresence.color-mio", "ColorMio", "ColorMio.dll",
                Community + "InterestedSC2/ColorMio/1.0.2/",
                "EB121E86C1BB19A338476652A7F9A1F6D1110713F325BC92E5107843F6E0E728",
                "14E9EF16D9218B72C211B24E869656B13C107F8DE31B910FFD800AD9536926EE",
                "6E5BCC9014EF022C44DC3707B26255EF4DFAF65D0C2A747088E2E2DAC6C82597"),
            new Mod("战斗调整", "0.0.5", "Etacam", "显示伤害数字，调整攻击伤害和部分战斗机制。",
                "所有选项默认关闭。安装后在游戏的模组菜单里启用所需功能。",
                "ShieldCheck", "#416BA0", "io.github.mio-modding.mio-combat-tweaks", "CombatTweaks", "CombatTweaks.dll",
                Community + "Etacam/CombatTweaks/0.0.5/",
                "11329F44EA6BAA2BBB7BEB5BE92DEE3D8EBB365A445B17C3913E13D543019F61",
                "770342DC1EE2F1B9FC978D3F83CC862BBE6B0A0FD44AF8F2CE408767B528E737",
                "0AD2AE414E4A99B96BA1CE2914F8B869A21E4BCABA4E710827FEE73663B50112")
        };
        static Feed active;
        internal static Feed Active => Volatile.Read(ref active) ?? Feed.Bundled;
        internal static Mod[] Mods => Active.Latest;
        internal static Mod Teleport => Find(TeleportSeed.Id);
        internal static bool Activate(Feed next)
        {
            var previous = Active;
            if (!next.CanReplace(previous)) return false;
            if (next.Revision != previous.Revision) Volatile.Write(ref active, next);
            return true;
        }

        public static Mod Find(string id) => Mods.FirstOrDefault(x => x.Id == id);
    }
}
