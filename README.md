# War Thunder Legacy Replay

**战争雷霆旧录像工具**

帮你为保留下来的《战争雷霆》旧录像准备合适的游戏客户端。

导入旧版本 `.wrpl` 录像后，可查看录制版本和对局信息，选择兼容的客户端播放，或通过已登录的 Steam 下载所需的历史版本。软件整合了录像整理、版本选择和客户端下载，减少手动查找版本、输入下载命令的操作，为因版本更新而无法播放的 `.wrpl` 录像提供一种临时的自动化解决方案。

[下载 Windows 版](https://github.com/ZMfengxin/war-thunder-legacy-replay/releases) · [详细使用说明](https://github.com/ZMfengxin/war-thunder-legacy-replay/blob/main/START-HERE.md)

## 能做什么

- **整理录像**：添加多个 `.wrpl` 文件或扫描文件夹，按名称、状态和日期查找录像。
- **查看录像信息**：识别录制版本，查看地图、对局时间等信息。
- **选择播放客户端**：为录像选择已安装的客户端，也可以导入自己保存的旧版客户端。
- **下载历史客户端**：查看已收录的历史版本，通过已登录的桌面 Steam 下载完整版。
- **管理下载任务**：查看进度、暂停和继续下载；核对并复用已有文件，减少重复下载。

录像实际由《战争雷霆》游戏客户端播放，本工具负责整理录像、准备客户端并启动播放。

## 下载与使用

推荐使用 **Windows 11 x64**。

1. 在 [Releases](https://github.com/ZMfengxin/war-thunder-legacy-replay/releases) 下载名称带 `win-x64.zip` 的压缩包，并全部解压到可写入的文件夹。
2. 打开解压目录中的 `WTReplay.Desktop.exe`，阅读并同意使用须知。
3. 添加录像，查看录制版本，然后选择已有客户端，或下载需要的历史版本。
4. 播放旧录像前，按软件「引导」中的步骤先断网，再启动播放。

从 **v1.0.2** 起，Windows 包已附带程序所需的运行文件，解压即可启动，无需另装 .NET、Windows App Runtime 或执行联网补齐脚本。请完整解压并保留程序旁的 DLL 和资源文件。

下载历史客户端需要先登录桌面 Steam。软件使用当前 Steam 会话，不要求你在本工具中输入 Steam 密码。

## 播放旧录像前需要知道

- **能用最新版播放的录像，优先使用最新版。** 旧客户端播放无法使用倒带调节，且可能存在播放效果不佳等问题。
- **版本相符不代表每份录像都能正常播放。** 已收录的历史版本不等于全部经过实播验证，兼容性仍需以实际播放为准。
- **为客户端和下载暂存预留空间。** 旧版完整客户端约占用 65～85 GB，下载时还需要临时空间，请按软件提示预留容量。
- **保留你的录像原件。** 从列表中移出录像只删除软件中的登记，不删除原文件。

下载卡住、录像打不开或需要清理空间时，可以先查看软件内的「引导」和「常见问题」。

## 更新与数据保留

更新前退出软件，备份旧程序旁的 `data` 文件夹。将新版解压到新的文件夹后，把 `data` 复制到新程序旁；录像原件和游戏客户端继续保留在原位置。

公开下载包不包含个人录像、资料库或游戏客户端。使用过程中产生的录像登记、客户端登记、下载任务和设置保存在本机。

## 开发与构建

使用 Windows x64、x64 .NET 10 SDK 和 PowerShell 7，在项目根目录运行：

```powershell
./build-modern.ps1
```

首次构建会通过 NuGet 下载依赖。构建结果位于 `dist/Modern/`，打开其中的 `WTReplay.Desktop.exe` 即可运行。也可以通过环境变量 `WTREPLAY_DOTNET` 指定 `dotnet.exe`。

生成与 Releases 相同结构的公开压缩包：

```powershell
./build-modern.ps1 -CreateArchive -PublicArchive
```

构建桌面版后，运行任务操作和使用须知检查：

```powershell
./tools/RegressionChecks/run.ps1
```

## 许可与声明

本项目采用 [PolyForm Noncommercial 1.0.0](https://github.com/ZMfengxin/war-thunder-legacy-replay/blob/main/LICENSE)。你可以在许可证允许的非商业范围内使用、修改和分发本项目；**商业使用需另获授权**。随附依赖适用[各自的第三方许可](https://github.com/ZMfengxin/war-thunder-legacy-replay/blob/main/THIRD-PARTY-NOTICES.md)。

这是独立的社区项目，与 Gaijin Entertainment 或 Valve 无隶属关系。《War Thunder》、Steam 及相关商标属于各自权利人。本项目不分发游戏客户端。图标中的游戏素材及相关商标属于各自权利人，不属于本项目代码许可证的授权范围。
