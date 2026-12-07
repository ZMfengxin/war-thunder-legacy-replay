# 第三方许可与声明

本项目代码按 [PolyForm Noncommercial 1.0.0](LICENSE) 提供。下列组件及素材按各自的条款提供。

| Windows 包中的组件 | 许可与说明 |
| --- | --- |
| Microsoft Windows App SDK 2.7.0、WinUI 及随附资源 | [Microsoft Windows App SDK 软件许可](licenses/Windows-App-SDK.txt)、[Windows App SDK 声明](licenses/Windows-App-SDK-NOTICE.txt)、[WinUI 声明](licenses/WinUI-NOTICE.txt) |
| Microsoft.Windows.SDK.NET.dll、WinRT.Runtime.dll（Microsoft.Windows.SDK.NET.Ref 10.0.19041.57） | [Microsoft Windows SDK 软件许可](licenses/Windows-SDK.txt) |
| .NET 10 运行时 | [Microsoft .NET Library 许可](licenses/Dotnet-Windows-Library.txt)、[MIT](licenses/Dotnet-Runtime.txt)、[第三方声明](licenses/Dotnet-Runtime-NOTICE.txt)。`coreclr.dll` 适用 .NET Library 许可。 |
| Microsoft.Data.Sqlite 10.0.15 | [MIT](licenses/Microsoft-Data-Sqlite.txt) |
| System.IO.Hashing 9.0.4、System.Security.Cryptography.ProtectedData 10.0.0 | [MIT](licenses/Dotnet-Runtime.txt)、[System.IO.Hashing 声明](licenses/System-IO-Hashing-NOTICE.txt)、[ProtectedData 声明](licenses/ProtectedData-NOTICE.txt) |
| Microsoft.Web.WebView2 1.0.3719.77 接口组件 | [许可](licenses/WebView2.txt)、[第三方声明](licenses/WebView2-NOTICE.txt) |
| CommunityToolkit.Mvvm 8.4.2 | [MIT](licenses/CommunityToolkit-Mvvm.txt)、[第三方声明](licenses/CommunityToolkit-Mvvm-NOTICE.txt) |
| SQLitePCLRaw 2.1.13、SQLite | [Apache-2.0](licenses/SQLitePCLRaw.txt)、[SQLitePCLRaw 声明](licenses/SQLitePCLRaw-NOTICE.txt)、[SQLite 公有领域说明](https://sqlite.org/copyright.html) |
| protobuf-net 和 protobuf-net.Core 3.2.52 | [版权声明](licenses/ProtobufNet.txt)、[Apache-2.0 全文](licenses/SQLitePCLRaw.txt) |
| ZstdSharp.Port 0.8.5 和 Zstandard | [ZstdSharp 许可](licenses/ZstdSharp.txt)、[Zstandard 许可](licenses/Zstandard.txt) |
| SteamKit2 3.2.0 | [LGPL 2.1](licenses/SteamKit2-LGPL-2.1.txt)、[版权声明](licenses/SteamKit2-Copyright.txt)、[第三方声明](licenses/SteamKit2-NOTICE.txt) |

## SteamKit2

本程序使用以独立 `SteamKit2.dll` 提供的 SteamKit2。使用者可以用接口兼容的修改版替换此 DLL。为遵守 LGPL 2.1 第 6 条，本项目也允许用户为自身使用修改与 SteamKit2 链接的程序，并为调试这些修改进行逆向工程。SteamKit2 及其源码的权利依 LGPL 条款行使。

本版本使用 SteamKit2 3.2.0 的上游公开 NuGet 二进制。对应源码随本项目的 [GitHub Release](https://github.com/ZMfengxin/war-thunder-legacy-replay/releases/tag/v0.0.1) 单独提供，上游代码位于 [SteamKit2 3.2.0 对应提交](https://github.com/SteamRE/SteamKit/tree/c31ce16a766c35a0a3a94a6802f13e9bbd2a1281)。

## Windows SDK 与图标

两个 Windows SDK 运行文件列于 Microsoft 的 [Windows SDK 可再分发文件清单](https://learn.microsoft.com/en-us/legal/windows-sdk/redist#microsoftwindowssdknetref)。

公开 Windows ZIP 随附 [Microsoft.Windows.SDK.NET.Ref 10.0.19041.57](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref/10.0.19041.57) 中未经修改的 `Microsoft.Windows.SDK.NET.dll` 和 `WinRT.Runtime.dll`，无需用户另行下载。其 [Microsoft Windows SDK 条款原文](https://aka.ms/WinSDKLicenseURL)以文本形式保存在 [licenses/Windows-SDK.txt](licenses/Windows-SDK.txt)，并与 Windows App SDK、.NET Library 条款一起在首次使用须知中显示。Microsoft Windows App SDK 和 WinUI 文件也随应用分发，并保留其适用条款。

应用图标使用随包的 `Assets/AppIcon.png` 和 `Assets/AppIcon.ico`，其他界面符号采用 WinUI 内置图标。图标中的游戏素材及《War Thunder》、Steam 等相关商标归各自权利人所有，不属于本项目代码许可证的授权范围。本项目是独立社区项目。
