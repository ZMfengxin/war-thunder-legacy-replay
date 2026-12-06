# War Thunder Legacy Replay

一个独立的 Windows 社区工具，用于查看《War Thunder》本地录像的录制版号和对局信息，选择本机客户端，或用已登录的桌面 Steam 准备旧版客户端。旧录像由兼容的游戏客户端播放。

## 下载与使用

从 [GitHub Releases](https://github.com/ZMfengxin/war-thunder-legacy-replay/releases) 下载 Windows x64 压缩包。解压后按[使用说明](START-HERE.md)完成首次准备，再打开 `WTReplay.Desktop.exe`。

## 本地构建

在 Windows x64 上安装 x64 .NET 10 SDK，使用 PowerShell 7 在项目根目录运行以下命令。

```powershell
./build-modern.ps1
```

首次构建会通过 NuGet 还原依赖。运行文件位于 `dist/Modern/`，双击 `WTReplay.Desktop.exe` 打开播放器。也可通过 `WTREPLAY_DOTNET` 指定 `dotnet.exe`。

需要生成与 GitHub Releases 同样结构的公开包时，运行 `./build-modern.ps1 -CreateArchive -PublicArchive`。

构建桌面版后，可以运行 `./tools/RegressionChecks/run.ps1` 验证任务操作和使用须知。Core 检查和历史目录检查使用程序生成的测试样本。

## 文件与数据

- 应用首次使用时创建本机资料库，录像原件保留在原位置。升级时请保留 `dist/Modern/data/`。
- 仓库内的版本索引提供 Steam Build 和 Manifest 编号以及版号。旧客户端需要使用者自行准备，索引中的版号匹配仍需实际播放确认。
- 下载流程使用桌面 Steam 登录会话。下载任务、客户端目录、录像、Steam 日志和本机数据库均保存在使用者自己的电脑上。
- 《War Thunder》及相关标识属于其权利人。本项目与 Gaijin Entertainment 或 Valve 无隶属关系。仓库不分发游戏客户端、官方壁纸或其他游戏素材。

## 许可

本项目源码和构建产物按 [PolyForm Noncommercial License 1.0.0](LICENSE) 提供。你可以在许可证允许的非商业范围内使用、修改和分发本项目。商业使用需另获授权。随包依赖适用[各自的第三方许可](THIRD-PARTY-NOTICES.md)。
