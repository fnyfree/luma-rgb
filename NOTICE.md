# 第三方说明

Luma RGB 的项目代码、界面、图标和示意插图按随附的 MIT 许可发布。产品名称和商标归各自权利人所有。Luma RGB 独立开发，与下列项目或厂商没有隶属或授权关系。

- 应用使用 Microsoft .NET、WPF 和 Windows Forms。精简版和精简离线版依赖已安装的 [.NET 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)。
- 便携版和完整离线版随附 .NET 和 Windows Desktop 运行时。压缩包内 `licenses/` 保留运行时包提供的许可证和第三方声明。桌面测试使用 [Microsoft.Windows.SDK.NET.Ref](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref) 交叉检查 Windows API，发布的程序直接调用系统接口。
- [OpenRGB](https://openrgb.org/) 是可选独立程序。感谢该项目公开的 SDK 协议、主板通道说明、显卡硬件标识及报文资料。Luma 使用独立的 C# 客户端，仅经本机 SDK 与引擎通信。
- 水冷屏实现参考开源项目 [thermalright-trcc-linux 的 USB LCD 协议资料](https://github.com/Lexonight1/thermalright-trcc-linux/blob/main/doc/PROTOCOL_USBLCDNEW.md)。Luma 未分发 TRCC 或厂商资源。图片、GIF 和视频使用 Windows 的图像和媒体接口。
- 监控读取已有的 MSI Afterburner MAHM、[Core Temp 共享数据](https://www.alcpu.com/CoreTemp/developers.html)及 [HWiNFO](https://www.hwinfo.com/) 的 SM2 接口。SM2 字段参考[公开的布局说明](https://github.com/dranben/karen-hud/blob/main/docs/hwinfo-shared-memory.md)。本项目不包含这些监控软件或其驱动，不会开启或延长数据共享。使用者应遵守各软件的许可条款。
- [ASUS Aura SDK](https://www.asus.com/microsite/aurareadydevportal/tutorial_csharp.html) 与 [NVIDIA NVAPI](https://developer.nvidia.com/nvapi) 由用户系统上已有的厂商组件提供。七彩虹 iGame 接口的型号与固件兼容性取决于硬件。
- [SignalRGB](https://signalrgb.com/) 和 [WLED](https://kno.wled.ge/) 的名称仅用于描述兼容的参数输入。Luma 未捆绑其设备插件、特效、资源或账户服务。
- 界面优先使用 Windows 已安装的字体。发行包不重新分发系统字体。

## 离线版中的独立组件

`full` 和 `integrated` 在 `Components` 目录提供以下两份未修改的官方安装包，随附的 `manifest.json` 列出原始下载地址、大小及 SHA-256。驱动与服务需要单独确认安装。精简版、便携版和 Luma 源码包均不附带这两个安装包。Luma 的 MIT 许可仅适用于本项目自己的内容。

| 组件 | 版本与来源 | 校验及许可 |
| --- | --- | --- |
| OpenRGB | [1.1 Windows x64](https://openrgb.org/releases.html) · [源码 8e16de2](https://github.com/CalcProgrammer1/OpenRGB/tree/8e16de27858cf2be6af54a33ce003df74cb9fd3e) | 官方 MSI 未签名。校验安装包及解压文件的大小与 SHA-256。见 `licenses/OpenRGB-GPL-2.0.txt` |
| PawnIO | [2.2.0 官方安装包](https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0) · [驱动源码与例外条款](https://github.com/namazso/PawnIO/tree/2.2.0) | 校验大小、SHA-256 及签发给 namazso.eu 的 Authenticode 签名。安装程序按其随附说明原样分发。驱动的 GPL 许可与例外条款见 `licenses/Hardware.txt` 及 GPL 第 2 版全文 |

## 对应源码和许可文件

在 [GitHub Releases](https://github.com/fnyfree/luma-rgb/releases) 选择与当前程序相同的版本，下载 `Luma-RGB-<版本>-third-party-sources.zip`。归档内的 `third-party-sources.json` 列出逐个上游文件的来源和 SHA-256。各项目保留原始目录结构、构建说明和许可文件。第三方源码归档供查阅或自行编译，日常使用无需下载。

- OpenRGB 的构建文件在源码包的 `OpenRGB.pro`、`.gitlab-ci.yml` 和 `scripts` 中。其 Windows 版使用 Qt Base 和 Qt 5 Compatibility 6.8.3 动态库，版权归 The Qt Company Ltd. 及其他贡献者所有。LGPL 第 3 版、GPL 第 3 版及相关声明见 `licenses/Qt.txt`。[Qt 许可说明](https://www.qt.io/development/open-source-lgpl-obligations)
- Luma 可以通过本机 SDK 连接自行编译、修改或更换依赖的独立 OpenRGB。内置解压和启动流程只接受清单中已校验的文件。用户可以自行替换适用 LGPL 的库，并为调试修改而进行相应逆向工程。
- OpenRGB 上游归档包含所使用的 PawnIOLib、六个模块、HIDAPI 和 libusb 二进制。另附 PawnIOLib、PawnIO.Modules 0.2.11、HIDAPI hotplug 0.15.0、libusb 1.0.27 的上游源码。驱动的 PawnPP 子模块对应 `e64e4c3`，编译驱动前将其内容放到 PawnIO 源码的 `PawnPP` 子目录。
- 其他许可和声明见 `licenses/Hardware.txt`、`licenses/DirectXShaderCompiler.txt` 以及各源码包。微软组件说明见 [DirectX Shader Compiler](https://github.com/microsoft/DirectXShaderCompiler)。各组件受其各自的许可和发行条款约束。
