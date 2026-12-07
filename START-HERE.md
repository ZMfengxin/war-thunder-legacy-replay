# War Thunder Legacy Replay 使用说明

## 第一次打开

1. 建议使用 Windows 11 x64。Windows 10 的最低构建目标为 2004 版，本次仅在 Windows 11 上验证了启动。从 [GitHub Releases](https://github.com/ZMfengxin/war-thunder-legacy-replay/releases) 下载名称带 `win-x64.zip` 的 Windows 包。
2. 右键 ZIP，选择「全部解压缩」，解压到你有写入权限的文件夹。
3. 双击解压目录中的 `WTReplay.Desktop.exe`。首次启动会显示使用须知和随包的 Windows SDK、Windows App SDK、.NET Library 条款。阅读并同意后进入。

从 **v1.0.2** 起，Windows 包已附带所需运行文件，包括 `Microsoft.Windows.SDK.NET.dll` 和 `WinRT.Runtime.dll`。启动程序无需联网下载依赖，也无需另装 .NET 或 Windows App Runtime。请保留解压后的完整目录，不要单独移动 EXE。下载历史客户端时仍需联网并登录 Steam。

## 播放录像

1. 在「wrpl录像文件」页点「添加录像」，也可以直接把本机的 `.wrpl` 文件拖入窗口。
2. 能用最新游戏客户端播放的录像，优先用最新客户端。播放旧录像时，按录制版号选择相符的旧版。
3. 已经备有旧版游戏的，在「客户端」页点「导入已有客户端」。需要下载旧版的，先登录桌面 Steam，再到「旧版客户端」页开启 Steam 后台连接并选择版本。把旧版下载到独立目录，预留游戏文件和下载暂存所需的空间。
4. 旧版准备好后，按软件「引导」中的步骤先断网，再从录像列表选择该客户端播放。

## 更新与排查

- 更新前退出程序并备份旧文件夹中的 `data` 目录。把新版解压到新文件夹，把 `data` 复制到新程序旁。录像原件和旧版游戏目录继续保留在原位置。
- 若启动时提示缺少 DLL，确认使用的是 v1.0.2 或更新的 Windows 包，并将 ZIP 全部解压到可写入的新文件夹后重试。若 Steam 检查或旧版本下载失败，查看程序内「引导」底部的常见问题。
- 如需核对下载，在 PowerShell 运行 `Get-FileHash .\War-Thunder-Legacy-Replay-v1.0.3-win-x64.zip -Algorithm SHA256`，把结果与同一 Release 中的 `SHA256SUMS.txt` 对照。

软件按 [PolyForm Noncommercial 1.0.0](LICENSE) 提供。商业使用需另获授权。[第三方许可与声明](THIRD-PARTY-NOTICES.md)随包提供。
