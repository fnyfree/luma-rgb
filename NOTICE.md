# 第三方说明

Luma RGB 的项目代码、界面、图标和示意插图按随附的 MIT 许可发布。产品名称和商标归各自权利人所有。Luma RGB 独立开发，与下列项目或厂商没有隶属或授权关系。

- 应用使用 Microsoft .NET、WPF 和 Windows Forms。精简版和精简离线版依赖已安装的 [.NET 桌面运行时](https://dotnet.microsoft.com/download/dotnet/10.0)。
- 便携版和完整离线版随附 .NET 和 Windows Desktop 运行时。压缩包内 `licenses/` 保留运行时包提供的许可证和第三方声明。桌面测试使用 [Microsoft.Windows.SDK.NET.Ref](https://www.nuget.org/packages/Microsoft.Windows.SDK.NET.Ref) 交叉检查 Windows API，发布的程序直接调用系统接口。
- [OpenRGB](https://openrgb.org/) 是可选的独立兼容引擎。感谢该项目公开的 [SDK](https://openrgb.org/sdk.html)、[ENE 内存协议参考](https://github.com/CalcProgrammer1/OpenRGB/tree/release_1.1/Controllers/ENESMBusController)及[主板 USB 报文参考](https://github.com/CalcProgrammer1/OpenRGB/tree/release_1.1/Controllers/GigabyteRGBFusion2USBController)。Luma 的 C# 直连代码独立实现。1.3 系列的发行包不包含 OpenRGB、Qt 或 OpenRGB 的安装程序。用户可在普通权限下按需获取未签名的上游 1.1 MSI，仅提取校验通过的文件临时运行，或自行提供本机 SDK。
- 赛睿接收器适配参考 [OpenRGB 1.1 的型号表与接口条件](https://github.com/CalcProgrammer1/OpenRGB/tree/release_1.1/Controllers/SteelSeriesController) 和 [alloyctl 的 Aerox 3 2.4 GHz 协议记录](https://alloy.szymon-wilczek.me/protocol/steelseries-aerox3-wireless.html)。Luma 只实现临时颜色与回执处理。
- 微星板载控制器参考 [761 协议记录](https://github.com/zergont/msi-x870e-edge-ti-openrgb-linux/blob/main/docs/protocol.md)与[控制模式记录](https://github.com/dvalfrid/rigstats/issues/582)。华擎控制器参考 [frugalRGB](https://github.com/emaspa/frugalRGB/blob/main/crates/frugalrgb-core/src/controllers/asrock.rs)。
- NZXT 和 Corsair 参考 liquidctl 的 [HUE 2 与 RGB 2023](https://github.com/liquidctl/liquidctl/blob/main/liquidctl/driver/smart_device.py)、[Kraken X3 / Z3](https://github.com/liquidctl/liquidctl/blob/main/liquidctl/driver/kraken3.py) 和 [Commander Pro](https://github.com/liquidctl/liquidctl/blob/main/liquidctl/driver/commander_pro.py)。联力参考 [UNI HUB RGB](https://github.com/artemistomaras/lianli-unihub-rgb/blob/main/unihub_rgb.py)。
- USB 外设参考 [OpenRazer](https://github.com/openrazer/openrazer/blob/master/driver/razerchromacommon.c)、[libratbag](https://github.com/libratbag/libratbag/blob/master/src/hidpp20.c)、[Solaar](https://github.com/pwr-Solaar/Solaar/blob/master/lib/logitech_receiver/hidpp20.py)、[Wooting RGB SDK](https://github.com/WootingKb/wooting-rgb-sdk/blob/main/src/wooting-usb.c)、[OpenKeyboard 的 Wooting 接口记录](https://github.com/OpenKeyboard-Pr0ject/openkeyboard/blob/main/docs/wooting.md)、[Keychron VIA](https://github.com/Keychron/qmk_firmware/blob/2025q3/quantum/via.c)、[QMK VIA](https://github.com/qmk/qmk_firmware/blob/master/quantum/via.c) 与 [QMK 型号定义](https://github.com/qmk/qmk_firmware/tree/master/keyboards/keychron)。这些接口由 Luma 用 C# 实现，发行包不含对应软件、固件或源文件。
- WLED 灯带参考官方 [JSON 信息接口](https://kno.wled.ge/interfaces/json-api/) 与 [UDP 实时协议](https://kno.wled.ge/interfaces/udp-realtime/)。OpenRGB 配色导入参考 [JSON 与 ORP 文件定义](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/ProfileManager.cpp)、[分版本设备数据布局](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Documentation/OpenRGBSDK.md)及[颜色格式定义](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/RGBController/RGBControllerInterface.h)。
- AMD 显卡监控参考 [AMD ADL 头文件](https://github.com/GPUOpen-LibrariesAndSDKs/display-library/tree/master/include)。CPU 监控参考 [k10temp](https://github.com/torvalds/linux/blob/master/drivers/hwmon/k10temp.c)、[coretemp](https://github.com/torvalds/linux/blob/master/drivers/hwmon/coretemp.c) 与 PawnIO.Modules 的接口。没有随包分发厂商显卡驱动或 Linux 内核。
- 水冷屏实现参考开源项目 [thermalright-trcc-linux 的 USB LCD 协议资料](https://github.com/Lexonight1/thermalright-trcc-linux/blob/main/doc/PROTOCOL_USBLCDNEW.md)。Luma 未分发 TRCC 或厂商资源。图片、GIF 和视频使用 Windows 的图像和媒体接口。
- 监控读取已有的 MSI Afterburner MAHM、[Core Temp 共享数据](https://www.alcpu.com/CoreTemp/developers.html)及 [HWiNFO](https://www.hwinfo.com/) 的 SM2 接口。SM2 字段参考[公开的布局说明](https://github.com/dranben/karen-hud/blob/main/docs/hwinfo-shared-memory.md)。本项目不包含这些监控软件或其驱动，不会开启或延长数据共享。使用者应遵守各软件的许可条款。
- [ASUS Aura SDK](https://www.asus.com/microsite/aurareadydevportal/tutorial_csharp.html) 与 [NVIDIA NVAPI](https://developer.nvidia.com/nvapi) 由用户系统上已有的厂商组件提供。七彩虹 iGame 接口的型号与固件兼容性取决于硬件。
- [SignalRGB](https://signalrgb.com/) 和 [WLED](https://kno.wled.ge/) 的名称仅用于描述兼容的参数输入。Luma 未捆绑其设备插件、特效、资源或账户服务。
- 界面优先使用 Windows 已安装的字体。发行包不重新分发系统字体。

## 内存直连、可选测温与许可

- 各 Windows 版本均内嵌 [PawnIO.Modules 0.2.11](https://github.com/namazso/PawnIO.Modules/releases/tag/0.2.11) 中未经修改的 `SmbusPIIX4.bin`、`SmbusI801.bin`（Steve-Tech）与 `AMDFamily17.bin`、`IntelMSR.bin`（namazso）。模块按 LGPL 2.1 或更新版本授权。商店包不提供驱动安装、直接访问内存或 PawnIO 测温的入口。
- `integrated` 和 `full` 的 `Components/` 包含 [PawnIO 2.2.0 官方安装程序](https://github.com/namazso/PawnIO.Setup/releases/tag/2.2.0) 和校验清单，安装程序按原样分发。构建时校验 SHA-256 和 Authenticode 签名。安装由用户确认。没有其他离线安装程序。
- [PawnIO 驱动](https://github.com/namazso/PawnIO/tree/2.2.0) 适用 GPL 2 或更新版本和作者的例外条款。PawnPP 适用 MPL 2.0。安装程序提供的 PawnIOLib 适用 LGPL 2.1 或更新版本。Luma 动态加载安装目录内经核验的 x64 库，按平台及用户启用的功能加载相应模块。各组件的权利和许可独立于 Luma 的 MIT 许可。
- 各程序包内的 `licenses/Hardware.txt`、`licenses/PawnIO-GPL-2.0.txt` 和 `licenses/PawnIO.Modules-LGPL-2.1.txt` 提供许可、例外条款及归属说明。仓库中的相应文件在 `docs/licenses/`。

## 获取对应源码与重新构建

在 [GitHub Releases](https://github.com/fnyfree/luma-rgb/releases) 下载同一版本的 `source.zip` 与 `third-party-sources.zip`。第三方源码清单列出上游来源、长度和 SHA-256。归档保留各自的构建说明和许可文件。

1. 解压 PawnIO 2.2.0，内含驱动和 PawnIOLib 源码。将 PawnPP 的 `e64e4c3` 对应源码解压到其中的 `PawnPP` 子目录，再按上游说明构建。
2. 解压 PawnIO.Modules 0.2.11，查看 `SmbusPIIX4.p`、`SmbusI801.p`、`AMDFamily17.p`、`IntelMSR.p` 与相关 include 文件。正式驱动会在加载模块时校验其签名。
3. 要重新链接或调试修改过的 LGPL 组件，可用所需构建替换对应库或资源，同步更新源码中的 `src/Luma.Windows/Hardware/Native.json` 和相关校验测试，再按 README 构建。请使用符合驱动签名要求的模块。允许为调试这些修改进行相应的逆向工程。

本项目不提供厂商私有驱动的再打包或签名。
