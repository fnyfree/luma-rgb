# Luma RGB

用一个 Windows 11 托盘程序管理主板、内存、显卡、风扇灯、键鼠和利民水冷屏。选一套配色，设好工作时段和空闲规则，关上窗口后照常运行。无需账号，日常可离线使用。

**[下载完整版 · Windows x64 离线包](https://github.com/fnyfree/luma-rgb/releases/latest/download/Luma-RGB-win-x64-full.zip)**　[其他版本](#选择下载包)　[快速开始](docs/快速开始.md)　[查主板](docs/BOARDS.md)　[查直连型号](docs/INTEGRATIONS.md)　[更新日志](docs/CHANGELOG.md)

![Luma RGB 灯光面板，冰川蓝常亮 75%](docs/images/home.png)

[为什么做 Luma RGB](docs/为什么开发Luma.md) · [设备兼容与排障](docs/HARDWARE.md) · [性能与测试方法](docs/TESTING.md#虚拟整机与离线回放) · [源码构建](#从源码构建) · C# / WPF · MIT

## 1.3.2 有哪些变化

- **更多设备可以直连**。新增部分微星、华擎主板，NZXT、海盗船、联力控制器和多款键鼠。支持指定一台 WLED，也可以直接导入 OpenRGB 配色。新增 USB 直连、WLED 和 CPU 温度直读默认关闭。
- **切换 Windows 用户时自动交接**。离开的桌面暂停输出，当前本地桌面等旧实例释放后再接管。需要控制兼容内存的用户可以选择管理员登录启动。
- **呼吸灯和水冷屏分开调度**。主板按最近的写入耗时调整节奏，减少相同颜色的重复提交。新增利民方屏和宽屏布局，改善动画遇到慢传输后逐渐落后的问题。

[查看 1.3.2 发布说明](docs/releases/v1.3.2.md) · [升级前的准备](#从旧版升级) · [历史版本](https://github.com/fnyfree/luma-rgb/releases)

## 选择下载包

**新电脑、离线安装或发给朋友，选 `full`。** 四种包的灯控功能相同。完整离线版带齐运行时和可选的 PawnIO 安装包，解压即可启动。Luma 不会自行安装驱动。支持直连的设备无需常驻 OpenRGB。

| Windows x64 下载 | 适合的情况 | .NET 10 桌面运行时 | PawnIO 2.2.0 安装包 |
| --- | --- | --- | --- |
| [**完整离线版** `full`](https://github.com/fnyfree/luma-rgb/releases/latest/download/Luma-RGB-win-x64-full.zip) | 不确定电脑装过什么 | 自带 | 自带 |
| [便携版 `portable`](https://github.com/fnyfree/luma-rgb/releases/latest/download/Luma-RGB-win-x64-portable.zip) | 已有驱动或不用内存直连 | 自带 | 按需获取 |
| [精简离线版 `integrated`](https://github.com/fnyfree/luma-rgb/releases/latest/download/Luma-RGB-win-x64-integrated.zip) | 已装运行时，想离线准备驱动 | 需预装 | 自带 |
| [精简版 `compact`](https://github.com/fnyfree/luma-rgb/releases/latest/download/Luma-RGB-win-x64-compact.zip) | 已装运行时，只需主程序 | 需预装 | 按需获取 |

精简版需要 [.NET 10 Desktop Runtime x64](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)。四种包均不捆绑 OpenRGB。需要兼容引擎时，请另备官方 MSI 或手动获取。

**核对下载**　在[最新发布页](https://github.com/fnyfree/luma-rgb/releases/latest)查看版本和文件大小。下载后可在 PowerShell 运行下面的命令，与同一版本的 [ZIP 校验清单](https://github.com/fnyfree/luma-rgb/releases/latest/download/SHA256SUMS.txt)比对。解压后可另查[主程序校验清单](https://github.com/fnyfree/luma-rgb/releases/latest/download/EXECUTABLES.sha256)。

```powershell
Get-FileHash .\Luma-RGB-win-x64-full.zip -Algorithm SHA256
```

本版 `Luma.exe` 未签名，Windows 可能提示「未知发布者」。校验值只能核对文件内容。请保留系统保护，无法确认来源时先取消运行。[安全提示](docs/快速开始.md#windows-安全提示) · [第三方说明](NOTICE.md)

签名范围与审批人见 [Code signing policy](docs/CODE_SIGNING_POLICY.md)。本地数据、可选联网功能和清除方法见 [Privacy policy](docs/PRIVACY.md)。

## 第一次使用

1. **完整解压**到固定目录，保留随包提供的 DLL 和 `Components` 文件夹。双击 `Luma.exe`，查看左下角的连接状态。只想看界面时可以运行 `Luma.exe --preview`，本次不连接设备、不保存设置。
2. **选择灯效**。在「灯光」调整颜色和亮度。若显示「输出已暂停」，请从 SignalRGB 的托盘菜单正常退出，再点「设备 → 重新连接」。
3. **收到托盘**。关闭窗口后灯光与水冷屏继续工作。点任务栏右侧的 ∧ 查找 Luma 图标，或用相同权限再次打开原来的 `Luma.exe`。要停止输出，在「设置」或托盘菜单选择「完全退出」。

### 从旧版升级

1. 在「设置 → 配置目录」备份整个目录，保留设置和水冷屏素材。如果要更换程序路径，先关闭旧版登录启动。
2. 在各个 Windows 桌面选择「完全退出」。1.3.0 起也可用 [`--prepare-update`](docs/HARDWARE.md#切换权限和版本) 让托盘保存设置并退出。
3. 把新包解压到空目录。原来使用程序旁 `Data` 的用户请一并迁移该目录，避免覆盖已有配置。启动后在「设置 → 关于」核对版本，路径改变后重新设置登录启动。

升级会保留现有 OpenRGB 服务。想改用直连，请先查[迁移说明](docs/HARDWARE.md#从旧服务切换到直连)。如果出现配置恢复提示，请核对接线，按需重新授权新增 USB 设备、WLED 和 CPU 测温。

**接收更新提醒**　在 [GitHub 仓库](https://github.com/fnyfree/luma-rgb)选择 **Watch → Custom → Releases**。Luma 不会在后台检查新版或自动替换程序。

### 内存直连和登录启动

主板、显卡和水冷屏优先用普通权限。直连兼容的 ENE 内存需要 PawnIO 和管理员权限。在「设置」点「以管理员身份重启」，确认 Windows 提示。取消时原托盘继续运行。

需要每次登录后控制内存时，将完整程序放在受保护的 `Program Files` 子目录。以管理员身份打开「设置 → 登录 Windows 时启动」，选择「管理员 · 自动」并确认。已有旧任务的用户可点「更新登录任务」启用切回本地桌面时启动。个人目录支持普通自启和手动提权。[如何设置和撤销](docs/HARDWARE.md#切换权限和版本)

只有当前本地控制台桌面可以接管设备。其他会话的自启会退出，可用 `Luma.exe --preview` 查看界面。在脱敏日志里可以核对控制权、实际权限和 ENE 内存连接数。

### 没有灯区，或只有部分设备跟随

1. 打开「设备 → 硬件扩展」，查看已连接灯区、内存直连开关和驱动状态。内存按照总线、灯控签名、固件和灯珠布局匹配，支持的 DDR4 / DDR5 型号可以共用同一条连接路径。
2. 已有 OpenRGB 时用「检查接口」确认它返回的灯区。需要额外适配的设备，可以在普通权限下手动取得兼容引擎再启动。首次获取需要联网或另备官方 MSI。扫描可能短暂改变灯效。
3. 在「脱敏日志」比较上次和本次成功输出的接口，检查权限、灯口长度、色序、失败阶段和写入耗时。要核对型号、接口和实际提交的颜色或亮度，可手动勾选「附带适配参数」，预览后再复制。内存缓冲区回读成功会单独标明。若本机保存了 OpenRGB 设置，还能核对原来的灯口长度、总线等待方式和关闭的检测项。[排查示例](docs/HARDWARE.md#怎么看脱敏日志)

默认日志不包含用户名、硬件型号编号、序列号或路径。事件仅保留本次最近 80 条。完全退出后，在本地保留各设备类别最后成功的接口、区域和灯珠数量，便于下次断连时比对。

<details>
<summary>查看脱敏日志示例，定位被跳过的灯区</summary>

![模拟日志，显示微星四个灯口长度为零、内存和键鼠的输出状态](docs/images/diagnostics.png)

</details>

微星主板切回 Mystic Light 后能亮，可以开启「由微星控制主板灯光」，让 Luma 只同步其他设备。赛睿无线键鼠唤醒后不跟随时，先看接收器是否有灯区，再试「重发灯效」。部分 Aerox 3 / 5 接收器还可选择实验性 2.4 GHz 直连。呼吸有停顿时，保持呼吸运行几秒后查看日志里的动态输出间隔和写入耗时。[微星主板](docs/HARDWARE.md#微星接管后灯光恢复) · [赛睿无线接收器](docs/HARDWARE.md#赛睿无线接收器)

<details>
<summary>查看微星 B850 灯口设置示例</summary>

![微星灯口尚未启用时，设备页仍显示设置灯口按钮](docs/images/msi-setup.png)

图中使用模拟的 MPG B850 EDGE TI WIFI（MS-7E62）布局。实际可用性取决于 OpenRGB 能否识别控制器及其分区。参见[主板灯口兼容表](docs/HARDWARE.md#主板灯口兼容表)。

</details>

## 我的设备可以用吗

![设备页示例。两条内存、显卡、主板分区和水冷屏使用模拟清单展示。](docs/images/devices.png)

- 「设备」列出实际接受首帧的灯区。Windows 只能读到型号的硬件会单列，便于判断还缺哪个接口。
- 自动连接可组合华硕 Aura USB、七彩虹 iGame、NVIDIA 驱动灯区、Windows 动态照明和 ENE 内存。匹配的华硕独立 ARGB、技嘉 IT5702 / IT5711 和赛睿 Aerox 3 / 5 无线接收器可手动开启实验性 USB 直连。
- 在「设备 → 自动连接」可以按需启用微星、华擎、NZXT、海盗船、联力、雷蛇、罗技、Wooting、Keychron 和更多赛睿鼠标的指定 USB 接口。选项较多时点「管理直连」。新增接口仍需逐型号实机确认，请先[核对设备编号、模式和接线](docs/INTEGRATIONS.md)。
- [Windows 动态照明](docs/HARDWARE.md#windows-动态照明)可以同步微软系统接口支持的不同品牌外设。每台设备单独控制更新间隔，可在日志查看写入次数和帧间隔。
- 内存直连支持 AMD PIIX4 和 Intel i801 两种主总线适配。固件清单、硬件实测范围和共享灯区限制见[内存与更多品牌](docs/HARDWARE.md#内存与更多品牌)。其他内存可以通过现有 ASUS Aura SDK 或 OpenRGB 接入。
- 外部 OpenRGB 已运行时，默认由 SDK 统一控制。若它只接管内存，可在「设备 → 连接选项」启用「OpenRGB 仅接入内存」。手动临时引擎支持保留华硕主板直连。
- 风扇开机时亮、进入 Windows 后熄灭，先看「设备」上方有无华硕 Aura 提示。在 X870-A 实机上，原厂工作状态灯效从「黑暗（关闭）」改为「恒亮」后，风扇恢复了 Luma 渐变。详见[华硕风扇排查步骤](docs/HARDWARE.md#风扇不跟随时)。
- 风扇不跟随时，在「设备」里点「测试风扇灯」。华硕直连和兼容的 OpenRGB 主板都可测试。第 1 至 4 路分别显示红、绿、蓝、黄 30 秒，再一起熄灭 10 秒，随后恢复。测试不调整转速。
- 华硕、微星和技嘉部分主板可在「设置灯口」填写各接口的灯珠数。已接入 OpenRGB 且所有灯口都为 0 时，匹配的主板仍可设置。只有确认后才会更改长度。新增型号的验证范围见[灯口兼容表](docs/HARDWARE.md#主板灯口兼容表)。
- OpenRGB SDK 兼容协议 1–6，按控制器能力选择直接调色、安全的固定色或分区颜色。需要频繁写入设备存储、隐藏或无法调色的模式会显示跳过原因。新设备仍需核对型号、驱动和实际灯效。
- [设备兼容与排障](docs/HARDWARE.md) 区分了实机结果、协议测试和待验证设备。提交新型号前可从「设备 → 设备报告」查看并复制兼容信息，程序不会自动上传。

## 把监控放到水冷头上

![水冷屏界面，附带监控、方向、数据刷新和亮度设置](docs/images/screen.png)

检测到匹配的利民 USB 屏幕后，侧栏会出现「水冷屏」。开启后可在监控面板、时钟、图片和动态画面间切换。已在 320 × 240 的 PM 51 面板上验证持续传输。这个入口只管画面，风扇和水泵仍由原有控制器管理。

- 监控显示 CPU 与独显的温度、占用率和时钟，默认每 2 秒更新。CPU 温度可读取本机已有的 MSI Afterburner、HWiNFO 或 Core Temp 共享数据。暂时读不到的值显示为破折号。
- Radeon 可通过 AMD ADL 读取监控数据。桌面版还可选择通过已有 PawnIO 直读兼容 CPU 的温度。新增利民 PM 36、52、128 的指定屏幕布局，具体子型号与分辨率见[水冷屏说明](docs/SCREEN.md)。
- 拖入 PNG、JPEG、BMP、GIF 或本机可解码的短视频。视频首选 H.264 MP4。可选叠加温度和时钟，支持旋转、适配、播放进度、暂停、变速和循环。
- 关闭到托盘后停止电脑端预览，水冷头保持显示。可以跟随灯光熄灭，也可以独立运行。检测到 TRCC 时会让出设备。详细限制见[水冷屏说明](docs/SCREEN.md)。

## 每天会用到的操作

- **调色**　拖动色轮，输入 HEX 或 RGB，选常亮、呼吸、双色渐变或光谱。上方的桌面插图会跟着换色。整体效果以「设备」页的实际灯区为准。
- **关灯**　点右上角总开关，或在应用内按 `Ctrl+L`。手动关灯之后，键鼠活动、解锁和定时规则都不会自行开灯。
- **存场景**　按 `Ctrl+S` 保存。再次保存同名场景会更新引用它的时段。导入遇到同名场景会自动加序号，保留原场景。
- **常驻托盘**　灯光、水冷屏和定时规则由一个托盘进程负责。打开面板时，同一个 Luma.exe 临时启动界面进程。收起约 2 秒后退出界面进程，导入或下载期间会等任务结束。管理员身份运行时，只有程序目录及其中的文件仅管理员可以修改、向上的路径不能被替换（例如位于 `Program Files`）才会另启界面进程，每次打开前重新核验，否则面板显示在托盘进程内。左键打开面板，中键开关灯，右键选亮度、场景、倒计时或退出。可在「设置」中开启登录时启动。
- **只在本机保存**　「设置 → 配置目录」打开实际保存位置。首次写入依次尝试 `%LOCALAPPDATA%\LumaRGB`、`%APPDATA%\LumaRGB` 和程序旁的 `Data`。程序原子替换 `settings.json` 并保留备份。使用 `Data` 时，移动或删除程序前记得一起备份。导出场景不包含设备标识、端口、启动项或定时计划。

### 给工作日安排一套灯光

先用「冰川蓝」作日常颜色。在「自动化」里添加工作日 09:00 至 18:00 的「暖白阅读」，单独设置亮度为 40%。再添加每天 23:00 至次日 07:00 的关灯时段。最后把空闲时间设为 10 分钟，选择关闭灯光。下午回来时恢复暖白，深夜回来仍保持熄灯。

![自动化页，包含键鼠空闲、锁屏、倒计时和定时计划](docs/images/automation.png)

- 时间使用 Windows 本地时钟。跨午夜的时段归开始当天，结束时刻不包含在内。重叠时列表中靠下的规则优先。
- 手动调整当前时段的灯光后，会暂时覆盖计划，直到下次有效切换。可以随时点「恢复计划」。没有规则时使用最后一次手动配色。
- 空闲亮度是上限，原来更暗时不会变亮。恢复活动会重新计算当前时段。只读取系统上次输入时间，不读取按键内容。
- 倒计时到点会关闭总开关。若希望每天自动恢复，请使用关灯时段。电脑休眠或应用退出期间不运行计时任务，恢复或重开时会重新计算。

## 带入自己的颜色

在「场景库」点「导入参数」或按 `Ctrl+I`，也可拖入一个文件。要使用剪贴板，在场景库点「粘贴」或按 `Ctrl+V`。先预览再确认，点击新场景才会应用。

![浅色模式下的六个内置场景和导入操作](docs/images/scenes.png)

| 输入 | 支持范围 |
| --- | --- |
| [Luma JSON](examples/桌面灯光.json) | 完整场景、单个颜色对象或颜色数组。正式导出格式见 [JSON Schema](docs/scene.schema.json) |
| [HEX / TXT](examples/自选色板.hex) | `#RGB`、`#RRGGBB`，可省略井号，用空白、逗号或分号分隔 |
| [SignalRGB 链接](examples/SignalRGB-colors.txt) | `signalrgb://effect/apply/…` 或 `https://go.signalrgb.com/app/effect/apply/…` 中前两个可识别的颜色参数。两个颜色会组成渐变 |
| [WLED 预设](examples/WLED.json) | 首个分段的 RGB、可选副色和全局亮度，按常亮导入。忽略白光通道、播放列表与原效果 |
| [OpenRGB JSON](examples/OpenRGB.json) 与 `.orp` | 直接读取第 6 版 JSON 和第 1–5 版 ORP 的活动配色及有效亮度，JSON 还可读取主色。每组保留前两种颜色，合并重复配色，忽略设备身份、插件和原布局 |

最小 JSON 示例可以直接复制到场景库。

```json
{"name":"晚风","color":"#67B9FF","secondary":"#B48BFF","effect":"fade","brightness":38,"speed":22}
```

可用灯效为 `solid`、`breathe`、`fade`、`spectrum`。亮度范围 0–100，速度范围 1–100。每份参数不超过 1 MiB，文本文件使用 UTF-8。场景库最多 96 项，定时计划最多 48 条。导入只解析数据，不访问分享链接，不安装插件，不执行脚本。无法完整还原 SignalRGB 专用特效、布局或整机备份。

如需[直接同步 WLED 灯带](docs/INTEGRATIONS.md#wled-局域网灯带)，在「设备 → 连接选项」填入一台设备的局域网地址后手动启用。默认关闭，不扫描网络。导入 WLED 预设无需连接设备。

## 从源码构建

使用 Windows 11 x64、PowerShell 7.2+ 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。第一次还原框架包需要网络。

```powershell
# 构建并测试两个版本
pwsh -NoProfile -File .\scripts\build.ps1

# 同时生成界面截图、发布包、源码包和校验文件
pwsh -NoProfile -File .\scripts\build.ps1 -Package -Render
```

`dist/compact` 和 `dist/portable` 存放可运行的版本。`dist/SHA256SUMS.txt` 对应 ZIP，`dist/EXECUTABLES.sha256` 对应各版本的主程序。打包后会逐项读回并核对 SHA-256。生成 `full` 和 `integrated` 时，按[离线打包步骤](docs/RELEASING.md#离线包)准备组件并指定 `-Offline`。默认构建和源码包都不含第三方安装器。

默认构建没有数字签名，Windows 可能显示「Windows 已保护你的电脑」或「未知发布者」。校验哈希可以检查文件一致性，无法证明发布者身份。项目支持使用现有证书签名，也可为 Microsoft Store 准备 MSIX。商店打包检查不会安装或上传应用。详见[发布指南](docs/RELEASING.md)。

## 参与项目

欢迎在 [Issues](https://github.com/fnyfree/luma-rgb/issues) 反馈新板型或实测结果。请附上版本、连接方式和可复现的步骤。先分享脱敏日志，检查过设备报告后再按需补充型号。

[测试方法与边界](docs/TESTING.md) · [快速开始](docs/快速开始.md) · [参与开发](CONTRIBUTING.md) · [第三方说明](NOTICE.md) · [MIT 许可](LICENSE)

## 如果 Luma 帮到了你

如果 Luma 让你少开了几套灯控软件，欢迎在 [GitHub](https://github.com/fnyfree/luma-rgb) 点一颗 Star。也欢迎带上核对过的脱敏日志，分享你的设备型号、接线和实际灯效。这些反馈能让下一位使用相同硬件的人少走弯路。

也欢迎把 Luma 分享给同样被灯控软件困扰的朋友，这就是最好的支持。

---

If Luma has made your desktop a little quieter and your lighting a little calmer, please consider giving it a ⭐ on GitHub. It costs nothing and truly keeps a solo developer going — sharing it with a friend tired of RGB bloatware helps just as much. Thank you.

Luma RGB is an independent, local-first RGB controller for Windows 11. It has no affiliation with the vendors and projects listed above.
