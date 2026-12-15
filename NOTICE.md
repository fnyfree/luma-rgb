# 第三方说明

Luma RGB 的项目代码、界面、图标和示意插图按随附的 MIT 许可发布。产品名称和商标归各自权利人所有。Luma RGB 独立开发，与下列项目或厂商没有隶属或授权关系。

- 应用使用 Microsoft .NET、WPF 和 Windows Forms。精简版依赖已安装的 [.NET 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)。
- 便携版随附 .NET 和 Windows Desktop 运行时。压缩包内 `licenses/` 保留运行时包提供的许可证和第三方声明。桌面测试使用 [Microsoft.Windows.SDK.NET.Ref](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref) 交叉检查 Windows API，发布的程序直接调用系统接口。
- [OpenRGB](https://openrgb.org/) 是可选独立程序。感谢该项目公开的 SDK 协议、主板通道说明、显卡硬件标识及报文资料。Luma 使用独立的 C# 客户端，仅经本机 SDK 与引擎通信。
- 水冷屏实现参考开源项目 [thermalright-trcc-linux 的 USB LCD 协议资料](https://github.com/Lexonight1/thermalright-trcc-linux/blob/main/doc/PROTOCOL_USBLCDNEW.md)。Luma 未分发 TRCC 或厂商资源。图片、GIF 和视频使用 Windows 的图像和媒体接口。
- 监控读取已有的 MSI Afterburner MAHM、[Core Temp 共享数据](https://www.alcpu.com/CoreTemp/developers.html)及 [HWiNFO](https://www.hwinfo.com/) 的 SM2 接口。SM2 字段参考[公开的布局说明](https://github.com/dranben/karen-hud/blob/main/docs/hwinfo-shared-memory.md)。本项目不包含这些监控软件或其驱动，不会开启或延长数据共享。使用者应遵守各软件的许可条款。
- [ASUS Aura SDK](https://www.asus.com/microsite/aurareadydevportal/tutorial_csharp.html) 与 [NVIDIA NVAPI](https://developer.nvidia.com/nvapi) 由用户系统上已有的厂商组件提供。Luma 未重新分发相关 SDK、头文件、厂商 DLL 或设备固件。七彩虹 iGame 接口的型号与固件兼容性取决于硬件。
- [SignalRGB](https://signalrgb.com/) 和 [WLED](https://kno.wled.ge/) 的名称仅用于描述兼容的参数输入。Luma 未捆绑其设备插件、特效、资源或账户服务。
- 界面优先使用 Windows 已安装的字体。发行包不重新分发系统字体。

## 可选的第三方组件

精简版、便携版和源码归档不含下面两个安装包。使用者可以自行下载，也可以用构建脚本生成本机离线包。Luma 的 MIT 许可仅涵盖本项目自己的内容。独立组件遵循各自的许可和发行条款。

| 组件 | 版本与来源 | 校验及许可 |
| --- | --- | --- |
| OpenRGB | [1.1 Windows x64](https://openrgb.org/releases.html)，[对应的上游源码](https://github.com/CalcProgrammer1/OpenRGB/tree/8e16de27858cf2be6af54a33ce003df74cb9fd3e) | 官方 MSI 的大小与 SHA-256，另核对提取文件的摘要。离线包内有 `licenses/OpenRGB-GPL-2.0.txt` |
| PawnIO | [2.2.0 官方安装包](https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0)，[发行说明](https://pawnio.eu/) | 大小、SHA-256 和签发给 namazso.eu 的 Authenticode 签名。驱动需另行确认安装 |

离线包的 `Components/manifest.json` 记录原始下载地址和摘要。引擎和驱动没有被合并进 Luma.exe。若计划再分发第三方二进制，请逐项核对许可、完整对应源码、第三方声明与签名版本的发行条件。公开发布可仅提供基础版本、源码和按需获取组件的脚本。
