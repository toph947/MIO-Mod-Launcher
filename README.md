# MIO 模组启动器

在一个窗口里给《MIO: Memories in Orbit》安装模组、补齐前置、切换模组开关和启动游戏。此项目由玩家维护，与游戏开发商及发行商无关。

**[下载启动器预览版](https://github.com/toph947/MIO-Mod-Launcher/releases/tag/v0.1.0-preview.1)** · Windows x64 · 适配 Steam 版 `r21756`（Build `22054367`）

![模组库预览，展示安装、启用与停用三种操作](docs/preview.png)

## 第一次使用

1. 在上面的下载页找到 **Assets**，只下载 `MioModLauncher.exe`，放到任意可写目录。`Source code` 是开发者用的源码包。
2. 打开 Steam，退出 MIO，然后双击启动器。它会搜索所有 Steam 游戏库。没有找到游戏时，点 **选择游戏**，选中游戏目录里的 `mio.exe`。
3. 找到想玩的模组，点 **安装**。确认下载清单后，启动器会从原作者的发布地址获取模组和缺少的前置。若出现微软运行库安装窗口，按提示完成安装。
4. 点 **启动游戏**。以后想临时跳过模组，点 **原版启动**。想单独停用某个模组，退出游戏后在 **已安装** 里操作。

首次下载需要联网。模组可以在游戏进程中运行代码，请只安装信任的内容，开始前建议备份存档。启动器本身未做代码签名，请核对仓库来源和发布页的 `SHA256SUMS.txt`。

## 当前模组库

| 模组 | 版本 | 使用提示 |
| --- | --- | --- |
| [原生地图传送](https://github.com/toph947/NativeMapTeleport/releases/tag/v0.2.8-dev.1) | 0.2.8-dev.1 | 锁定系统图标后，按手柄 A、键盘 Enter 或鼠标单击确认。测试版。 |
| [地面冲刺](https://thunderstore.io/c/mio-memories-in-orbit/p/Brynzananas/Sprint/) | 1.1.0 | 在地面按住滑翔键，默认速度倍率 150%。 |
| [首领再战](https://thunderstore.io/c/mio-memories-in-orbit/p/Etacam/BossRefightMod/) | 0.0.6 | 按 Insert 打开菜单。实验性模组，部分首领尚不可用。 |
| [触须配色](https://thunderstore.io/c/mio-memories-in-orbit/p/InterestedSC2/ColorMio/) | 1.0.2 | 调整角色触须颜色。 |
| [战斗调整](https://thunderstore.io/c/mio-memories-in-orbit/p/Etacam/CombatTweaks/) | 0.0.5 | 默认关闭所有选项，进入游戏的模组菜单开启。 |

此预览版采用固定的下载清单。加入新模组或更新版本需要重新核对兼容性并发布新版启动器。五款模组的实际游戏效果及组合兼容性还需玩家验证。

## 兼容性与恢复

- 启动器使用 Windows 的 .NET Framework 4.8。游戏的 [MIO Mod Loader 2.0.3](https://github.com/MIO-Modding/mod-loader/releases/tag/2.0.3) 还需要 [微软 .NET 8 x64 运行库](https://dotnet.microsoft.com/download/dotnet/8.0)。.NET 8 已于 2026 年 11 月 10 日结束支持。缺少运行库时，启动器会在确认后下载微软的 8.0.34 安装程序，系统安装需玩家完成。
- 保留原版 `MioModLoader`、`MioBinds`、`PolyHook2.NET` 和 [MioModdingApi 2.0.3](https://github.com/MIO-Modding/mio-modding-api/releases/tag/2.0.3)。原生地图传送会验证游戏和这些文件的哈希。启动器不自动升级或降级现有前置。
- 下载时校验 SHA-256，微软安装程序使用 SHA-512。只安装清单中指定的文件，跳过压缩包中的脚本。启动器和仓库均不附带游戏、第三方模组和运行库。
- 检测到未知 `winhttp.dll`、同名不同版本、重复 ID 或损坏清单时，按提示检查原安装。未经核对的模组只列出，不自动覆盖。游戏更新后若提示未适配，请通过 Steam 启动游戏。
- **停用** 将对应目录内的 `mod.json` 改名为 `mod.json.mio-disabled`，**启用** 恢复原名。启动器不删除模组设置或存档。**原版启动** 使用该 Loader 的 `--vanilla` 参数，仅这一次跳过加载。
- 下载中按 `Esc` 取消，按 `F5` 重新检查。普通安装失败会尝试撤回本次新文件。系统运行库安装和断电等强制中断不在回滚范围内。若有文件被其他程序改动或占用，请按错误提示检查。
- 记住的游戏目录和下载缓存保存在 `%LOCALAPPDATA%\MioModLauncher`。删除启动器不会卸载已经放入游戏目录的模组。

## 开发与测试

Windows x64 需要 .NET SDK 8 或以上及 .NET Framework 4.8 Targeting Pack。项目通过 SDK 自带的 Roslyn 编译，界面、图标和图标授权随 EXE 嵌入。普通构建无需 Node.js。

```powershell
.\Build.ps1 -Tests
.\build\Checks.exe "$env:TEMP"
```

产物为 `dist\MioModLauncher.exe` 和 `dist\SHA256SUMS.txt`。基础检查包括离屏界面、编译后 EXE 的启动事件、Steam 多盘识别、冲突和文件回滚。下面的集成检查还需要已退出的适配版游戏和已安装的 .NET 8 x64。把示例目录改为本机路径。

```powershell
.\build\Checks.exe "D:\LauncherTests" "D:\SteamLibrary\steamapps\common\MIO\mio.exe" "D:\LauncherTests\cache"
```

集成检查只读本机安装，复制 `mio.exe` 到独立测试目录，下载并安装清单内的包，检查启停、修复、冲突和启动参数。检查结束后删除测试目录，保留下载缓存。不会运行游戏或模组。

`Catalog.cs` 维护版本和哈希。`Detection.cs` 识别 Steam、游戏进程和运行库。`Downloads.cs` 处理受限下载。`Library.cs` 和 `Installer.cs` 负责状态、校验与落盘。`Launcher.cs` 和 `Shell.xaml` 定义界面。

图标来自 [Lucide](https://github.com/lucide-icons/lucide)，详见 [图标授权](icons/LICENSE.txt)。`tools/icons.cjs` 仅用于重新生成图标。第三方项目由各自作者维护，授权和使用条件以各自发布页为准。
