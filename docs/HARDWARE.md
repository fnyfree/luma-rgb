# 设备兼容与排障

点左下角状态进入「设备」。**已连接**表示接口接受了第一帧，或向本机 SDK 写入请求已完成。新版协议还会核对服务端确认码。实际灯珠、接线和色序仍需核对。**已识别，尚未连接**表示系统能读到硬件信息，但尚无可写灯区。没有灯的内存也可能出现在这里。

## 这台电脑能用哪些接口

新增实验性 USB 直连默认关闭。在「设备」选自动连接，再按[硬件直连与兼容范围](INTEGRATIONS.md)核对型号和控制模式。每个接口都可独立关闭。

| 接口 | 设备与前提 | 验证范围 |
| --- | --- | --- |
| 华硕 Aura USB | 有匹配 HID 描述和已知布局的主板，含固定 RGB 及各路 ARGB | X870-A 系列实机读取固件和布局，主板与 3 路 ARGB 接受了写入。其他控制器只做协议测试 |
| 华硕独立 ARGB（实验） | 独立灯口控制器，必须匹配 USB 编号、厂商接口和纯灯口布局 | 默认关闭。四种产品编号通过模拟回放，尚未做实体灯效验证 |
| 七彩虹 iGame | 部分 RTX 30、40、50 系列，核对 PCI 型号、子系统和灯控响应 | iGame RTX 5080 Ultra White 的识别与写入在实机通过。长、短报文均有模拟测试 |
| NVIDIA 驱动灯区 | 驱动提供的 RGB、RGBW 和亮度灯区，排除已由 iGame 接管的型号 | 有模拟测试。实测的 5080 在通用接口返回 0 个灯区，走 iGame 专用接口 |
| ENE 内存直连 | x64 桌面版、管理员、PawnIO 2.2.0、匹配的主总线与固件 | AMD PIIX4 下两条光威 DDR5 各 8 颗，在 OpenRGB 停止后实机写入黑色，48 字节回读一致。Intel、DDR4 及其他布局仅做模拟测试。[直连范围](#内存与更多品牌) |
| 赛睿 Aerox 3 / 5 无线直连（实验） | 匹配的 2.4 GHz 接收器和厂商 HID 灯控接口 | 默认关闭。仅完成协议、唤醒和冲突模拟，详情见下文 |
| 微星 Mystic Light / 华擎 Polychrome | 匹配的 761 字节主板，或 01A2 / 01A6 灯区表 | 使用已配置的直控灯口或活动灯区，仅模拟验证 |
| NZXT HUE 2 / Corsair / 联力 SL V2 | 配件枚举或用户填写的接线布局 | 仅灯光，未做实机测试 |
| 赛睿扩展、Razer、Logitech、Wooting、Keychron | 匹配的鼠标、键盘或桌面配件和专用 HID 描述 | 只接入选定灯光协议，已加入协议模拟测试 |
| NZXT Kraken X3 / Z3 | 匹配指定型号的灯口与配件回复 | X3 灯环、标志与外接灯口，Z3 仅外接灯口。仅模拟验证 |
| WLED 局域网灯带 | 可手动指定一台开启实时输入的 RGB 控制器 | [设置与限制](INTEGRATIONS.md#wled-局域网灯带)。只做内存模拟，状态表示完成设备信息读取和单播发送，UDP 无逐帧确认 |
| 技嘉 RGB Fusion USB 直连（实验） | 匹配的技嘉主板、IT5702 / IT5711 和 HID 描述 | 仅整板同步。默认关闭，已通过握手、发送和失败模拟测试，未做实体灯效验证 |
| ASUS Aura SDK | 已安装厂商 COM 服务，服务愿意交出主板、内存、显卡或其他灯区 | 测试机普通登录会话能激活 SDK，但未枚举到可写灯区 |
| 本机 OpenRGB SDK | 服务端支持调色的内存、显卡、主板、键鼠、集线器和灯带等 | 官方 1.1 普通权限实测返回 X870-A 系列主板、iGame RTX 5080，未返回内存。自动连接保留主板直连、显卡走引擎，停止引擎后两者恢复直连 |
| 已有的 OpenRGB 1.1 服务 + PawnIO 2.2.0（旧路径） | 需要 SMBus 的内存及其他 SDK 控制器 | 同一台机器返回 2 个 ENE DRAM、iGame RTX 5080 和华硕 X870-A。支持两条光威 DDR5 分别关灯，主板三个 ARGB 口可配置长度。已核对 SDK 应答和颜色缓冲区 |
| Windows 动态照明 | 所有版本，需系统列出 LampArray 并授权 | 测试机返回 0 个灯区。82 条只读 HID 接口描述与微软 SDK 的结果一致，未在 LampArray 上实测写灯 |
| 利民水冷屏 | 兼容的 `0416:5302` USB 屏幕，独立于 RGB 灯区 | PM 51 实机持续传输，监控、图片、GIF、MP4、联动黑屏和恢复。参阅[水冷屏说明](SCREEN.md) |

所有启用的灯区共用一个场景。关闭单个区域时，Luma 向该区域发送黑色。退出后控制权可以回到厂商服务或 Windows，最终颜色由设备和接管方决定。Luma 不写入主板关机灯效，不刷固件。

## 自动连接如何工作

1. 检测到 SignalRGB 主程序时暂停 RGB 输出。请从 SignalRGB 托盘菜单正常退出。仅关闭窗口可能仍在运行。主程序退出后会重新计算当前状态并发送有效灯效。无需结束它的后台服务。
2. 外部 OpenRGB 已在运行时，默认只走本机 SDK。手动选择直连也不会强行抢占。请先在 OpenRGB 中开启 SDK 服务器，或退出它再用直连。
3. 华硕灯效服务正在控制时，优先使用 Aura SDK。服务未运行，或只读检查确认 Aura Sync 组已明确禁用时，才考虑匹配的 USB 主板。配置不明时避免与厂商争用。
4. 匹配的 iGame 显卡独立连接。iGame Center 正在运行时暂停该通道。其他 NVIDIA 显卡可尝试厂商灯区。各版本也会检查 [Windows 动态照明](https://learn.microsoft.com/en-us/windows/apps/develop/devices-sensors/lighting-dynamic-lamparray)。自动模式避免使用可能与已启用的 Aura SDK 重叠的通道。
5. 仅在桌面版、管理员身份、受支持的 DDR4 / DDR5 配置且已发现驱动时，自动模式才尝试内存直连。用户也可以明确关闭。已识别的其他内存灯控活动期间不会同时写入。
6. 在具备匹配主板型号的技嘉机器上，可手动开启「技嘉 RGB Fusion USB 直连（实验）」。当前只支持主板和灯带一起同步，沿用原先的灯珠布局。先退出技嘉灯控。若 USB 产品编号、用途、报告长度、应答或设备数量不符，Luma 会停止连接。
7. 每个接口独立处理输出、故障和重试。一个接口失效时，其他已连接灯区继续工作。换硬件、启停服务或从旧版升级后，选「自动连接（推荐）」再点「重新连接」。

## Windows 动态照明

系统已列为 LampArray 并授予控制权的设备，可以跨品牌使用这条通道。设备没有出现在「设置 → 个性化 → 动态照明」时，先检查连接、固件支持和 Windows 权限。只有 USB 设备名称时，Luma 不会尝试向未知型号发送厂商命令。

每台设备按自己声明的[最短更新间隔](https://learn.microsoft.com/en-us/uwp/api/windows.devices.lights.lamparray.minupdateinterval)收取颜色。键盘要求 120 ms、鼠标要求 8 ms 时，键盘只接收最近一帧，鼠标仍可跟随更快的动画。单独关闭的灯区跳过重复黑色。手动关灯会依次等到各台设备可接收。

「脱敏日志」列出各设备的实际提交次数和动态间隔。「附带适配参数」可补充系统提供的 VID / PID、灯珠数、更新间隔和最近提交的颜色。请同时说明连接方式，特别是同一型号的有线、蓝牙和接收器版本。

## 切换权限和版本

在「设备 → 硬件扩展」检查 PawnIO，选择「自动连接」或 ENE 内存直连。桌面版在「设置 → 运行权限」显示当前权限。点「以管理员身份重启」，本人确认 Windows 提示后，旧实例保存设置并释放设备，再由管理员实例接管。内存报告权限不足时，设备页也有这个入口。取消确认会保留原实例。手动重启只影响这次运行。

要在登录后直接使用内存灯控，请打开「设置 → 登录 Windows 时启动」并选择权限。保持同一个 Windows 账户。管理员权限不能替代 PawnIO 和受支持的内存控制器。

| 登录启动权限 | 登录时的行为 |
| --- | --- |
| 普通权限 | 默认选项。沿用当前用户的启动项，直接进入托盘。 |
| 管理员 · 自动 | 先将整套程序放在受保护的 `Program Files` 子目录，例如 `C:\Program Files\Luma RGB`，再以管理员身份打开 Luma 并确认启用。当前账户登录或切回本地桌面时，Windows 以最高可用权限启动该目录的 `Luma.exe --tray`。 |

自动模式只允许管理员、SYSTEM 或 TrustedInstaller 拥有和修改程序目录与内容，且上级路径不可被普通用户替换。在个人目录中，可使用普通自启和手动提权。启用自动模式时创建当前账户可见的登录任务，移除原普通启动项，不保存密码。**搬移或删除程序前**，请在原目录以管理员身份打开 Luma，关闭登录启动或切回普通权限，确认任务已移除。同名任务与账户、程序路径或命令不匹配时，Luma 会停止修改。商店版由 Windows 管理启动项。

**已有管理员任务**　原来只在登录时触发的任务继续有效。要在切换用户后自动恢复，请以管理员身份打开「设置 → 更新登录任务」并确认。Luma 会在同一任务中加入本地桌面重新连接的触发条件。普通自启和未更新的旧任务在切回已登录的桌面后可能需要手动打开程序。

**手动打开**　若已为当前目录启用管理员自动启动，手动打开时会核对安装位置、目录权限和任务归属，再通过 Windows 请求管理员确认。取消后保留已有进程。后台登录启动不会弹出 UAC。若 Windows 仅授予普通权限，可在「设置 → 运行权限」核对本次权限。确认脱敏日志里的「控制权」和「内存直连」两行，检查 ENE 已连接的灯区数。设备交给其他软件、禁用直连或缺少驱动时，提权也不会强制接管。

**多个桌面**　控制器只在 [Windows 当前连接的本地桌面](https://learn.microsoft.com/windows/win32/api/winbase/nf-winbase-wtsgetactiveconsolesessionid)启动。其他会话的登录任务会退出，远程会话可以用 `--preview` 独立预览。同一安装目录的管理员进程可接替本桌面的普通权限进程。短暂断开或锁屏会保留原进程。切到其他用户后，原进程先保存并释放设备，新桌面等它退出后再连接。若保存、导入或对话框阻止退出，旧桌面暂停输出并保留控制权，请先回到原桌面处理。若看到其他桌面还有旧版进程，请逐个从托盘退出。

从 1.3.0 开始，两份桌面版均支持交接时，打开另一目录中的版本可选择切换。先安装完成、解压到新目录，再切换。若在程序旁使用 `Data`，先备份并随版本迁移。旧程序按「退出时关灯」设置结束输出，切换时可能短暂改变灯光。保存失败、面板正在导入或组件仍在安装时，请处理完成后重试。

| 桌面版参数 | 操作 |
| --- | --- |
| `Luma.exe --admin` | 由当前程序发起 Windows 管理员确认，接管后仍由一个托盘进程持有设备，界面进程见下文「进程数量」 |
| `Luma.exe --switch` | 请求同一账户和会话中的旧实例保存并退出，然后启动这份 Luma |
| `Luma.exe --prepare-update` | 仅请求旧实例保存并退出，等待其释放设备。不打开面板，不连接硬件 |

交接命令只用于 1.3.0 或后续兼容版本。1.2.x 需在「设置」中手动完全退出。各实例通过当前账户和会话的本机事件请求退出或返回忙碌状态。旧实例不会执行新实例提供的程序或命令。跨会话只检查[全局命名对象](https://learn.microsoft.com/windows/win32/termserv/kernel-object-namespaces)是否存在，不传递命令。程序复用每秒一次的定时检查确认桌面状态，无需增加后台服务。只有明确启用「管理员 · 自动」才会创建登录任务。

交接时若 Windows 拒绝普通权限访问该事件，Luma 会请求 UAC。新程序不会继承原进程的管理员权限。需要更换程序目录并继续直连内存时，以管理员身份运行新目录里的 `Luma.exe --switch`。确认权限前，核对弹窗里的程序路径。

打包工具可通过 `Start-Process -FilePath .\Luma.exe -ArgumentList '--prepare-update' -Wait -PassThru` 读取返回对象的 `ExitCode`。退出码 0 表示原实例已释放设备或没有运行。其余状态应停止换包。1 表示忙碌或保存失败，2 表示版本不支持，3 表示权限受限，4 表示超时，5 表示取消，6 表示启动失败，7 表示参数或会话不匹配，8 表示当前会话未连接本地桌面，9 表示机器上的设备仍被占用，10 表示另一会话中有无法确认的旧进程。请保留原文件，勿强制终止进程。

确认旧实例已退出、新文件已校验、原设置已保留后，普通权限可用 `Luma.exe --tray` 直接进入托盘。需要管理员权限时，在程序目录的 PowerShell 里运行 `Start-Process -FilePath .\Luma.exe -Verb RunAs -ArgumentList '--tray'`，由本人确认 Windows 提示。首次迁移建议先打开面板核对灯区。即使使用托盘启动，遇到配置异常仍可能显示面板。

## 从旧服务切换到直连

1. 先在旧环境保存「设备报告」，记下原来的灯口长度、分区、内存灯区数量和服务启动方式。新版本能记录之后的成功接口，无法还原未记录的操作。旧 SDK 和直连使用不同的灯区编号，迁移后请逐项核对开关。
2. 关闭 Luma 总开关。若正在使用由 Luma 临时打开的兼容引擎，先在「硬件扩展」停止它。在「设置」选择「完全退出」。备份配置，保留 PawnIO。升级到 1.3.0 不会自动安装、停用或卸载任何 OpenRGB 服务。
3. 原来依赖 OpenRGB 系统服务时，先确认所有需要的硬件都有直连路线。键鼠、微星主板或其他 SDK 专用控制器可能仍然依赖原服务。在 Windows「服务」里记录原来的启动类型，仅临时停止对应的 OpenRGB 服务，同时正常退出它的桌面程序。切换期间硬件可能恢复默认颜色。
4. 需要内存直连时，以管理员身份启动可信的 Luma 桌面版。选择「自动连接」。保持总开关关闭，核对主板和显卡、内存灯区、写入结果及日志。需要通电确认可见效果时请手动选择低亮度常亮。关灯回读只能检查控制器缓冲区。
5. 全部设备都可正常使用后，才考虑将原 OpenRGB 服务设为手动或禁用。需要退回时，先完全退出 Luma，恢复原启动类型和服务，随后普通启动并检查 SDK。若某一设备仅支持原接口，继续使用该接口即可。

## 主板灯口兼容表

打开[主板与 ARGB 控制器索引](BOARDS.md)，用 Ctrl+F 搜索完整主板名、MS 编号或 USB 编号。对应行列出直连方式、SDK 灯口和需要匹配的分区数量。

下表列出的灯口长度设置适用于 OpenRGB 1.1 的 SDK 6。**只有型号、USB 控制器、调色模式和分区布局匹配时才开放长度设置。** 其他型号仍可使用本机 SDK 提供的安全调色模式。下表数字是匹配规则的范围，新增板型经过模拟协议测试，实际灯效仍需逐机验证。

| 方案 | 接口 | 验证范围 |
| --- | --- | --- |
| 华硕 Aura USB | Addressable RGB Header 1–4 | 保留有板载灯的配置，补充 9 个 USB 产品 ID 对应的纯灯口布局，含单灯口。X870-A 带固定灯区的配置已在实机读回 |
| 微星 Mystic Light 761 | JARGB 1–3、JAF | 35 个精确主板型号，包括 MPG B850 EDGE TI WIFI (MS-7E62)。IO Shield 仅在对应的五区型号上保留，不能改长度 |
| 微星 Mystic Light 185 | JRAINBOW1–3 | 27 组主板编号与 USB 产品 ID，含 B550、B650、Z690、Z790 的部分型号。固定 JRGB 不改长度 |
| 技嘉 RGB Fusion 2 IT5702 | D_LED1、D_LED2 | 114 个产品名的四种布局，含部分 B650、B760 和 Z790 |
| 技嘉 RGB Fusion 2 IT5711 | ARGB_V2_1–3 | 33 个 B850、X870 系列产品名的两种布局。动态映射、分段或已改名的接口需在原软件核对 |

只想测试主板时，可先使用普通用户引擎。若已检测到兼容的纯灯口主板、所有长度均为 0，Luma 会保留「设置灯口」入口。确认接线后，按真实灯珠数量填写。只在显式保存时请求改变长度，每次修改后重新读取布局。某些控制器会同步更新硬件上的长度设置。普通用户引擎使用临时配置，退出后需要重新设置。已有 OpenRGB 系统服务的电脑直接连接该服务。

### 华硕独立灯口

独立灯口和主板的直控命令不同。若只有独立控制器，在「设备 → 连接选项」核对灯珠数和色序，再按需开启「华硕独立 ARGB 直连（实验）」。自动连接优先使用现有 Aura SDK 或常规主板通道。使用 OpenRGB 时，独立灯口不参与混合直连。

当前只接受 `0B05:1867`、`1872`、`18A3`、`18A5`，并要求唯一的 `FF72:00A1` 接口、输入和输出各 65 字节、可用的固件与布局应答、1–4 路灯口且没有固定 RGB 灯区。不会将这些指令发给水冷、显示器、ROG Aura Terminal 或其他控制器。参考 [OpenRGB 的独立控制器实现](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/AsusAuraUSBController/AsusAuraUSBController/AsusAuraAddressableController.cpp)。

### 微星接管后灯光恢复

在 [OpenRGB 1.1 的微星 761 控制器](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/MSIMotherboardController/MSIMotherboard761Controller/RGBController_MSIMotherboard761.cpp)中，初次扫描会为没有配置的可变灯口设置 0 颗并提交布局。这一步发生在 Luma 获取 SDK 列表前，可能导致风扇或灯带熄灭。MPG B850 EDGE TI WIFI（MS-7E62）属于[此控制器列出的板型](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/MSIMotherboardController/MSIMotherboard761Controller/MSIMotherboard761Controller.cpp)。需要结合出问题时的灯口长度、亮度和其它控制程序核对原因。

1. **保留微星灯光**　在「设备」开启「由微星控制主板灯光」。主板不再参与 OpenRGB 调色、分区设置、总关灯和退出关灯。若灯已熄灭，在 Mystic Light 重新选择之前能点亮的灯效。关闭主板灯区的普通开关会发送黑色。
2. **Luma 启动的临时引擎**　空白配置默认跳过共用 USB 接口 `0DB0:0076` 的两个扫描项。启动前若检测到 Mystic Light，默认在这次扫描跳过全部已知微星主板。明确要求接管时，会提示先退出 Mystic Light。需要接管时先停止本次引擎，关闭上述选项，再启动。确认接线后在「设置灯口」填写长度。临时配置在引擎退出后释放。
3. **已有 OpenRGB**　默认延续已有灯口设置。开启保留选项会停止 Luma 对微星主板的 SDK 写入。外部引擎有自己的启动扫描和配置，Luma 不修改它们。若仅启动外部引擎就会熄灭，请在该引擎中核对主板检测项和长度。使用已有系统服务时，不要再启动第二个引擎。

### 赛睿无线接收器

从 1.3.2 起，「赛睿扩展鼠标直连」单独覆盖另外两个接收器和八个有线编号。原有选项不会自动取得这些设备的控制权。更换接收器时，Luma 会等 Windows 动态照明让出对应设备。参见[型号列表](INTEGRATIONS.md#核对-usb-产品编号)。

Windows 能看到 2.4 GHz 接收器时，设备报告列出产品编号和匹配到的产品系列。同款接收器的多个 HID 接口会合并。默认日志显示接口 3、Windows 动态照明和灯区状态。手动开启「附带适配参数」后，才会读取 Windows 保存的匹配接口描述，加入产品编号、接口编号、用途和报告长度。不会读取鼠标移动、键盘输入或序列号。

**Aerox 3 / 5 直连（实验）**　默认关闭。只连接一个接收器，先退出 SteelSeries GG、Engine 和其他灯控，唤醒鼠标。在「设备」的自动连接模式下开启「赛睿 Aerox 2.4 GHz 直连（实验）」。关闭该选项即可退回原连接方式。

- 当前仅对照以下 6 个 2.4 GHz 产品编号实现了三灯区协议。`1038:1838`、`1038:1878`、`1038:1890`、`1038:1852`、`1038:185C`、`1038:1860`。还须同时满足 `MI_03`、用途 `FFC0:0001` 和包含报告编号的 65 字节输入及输出报告。通过模拟测试，尚未验证这些设备的实体灯光。
- 只发送三段临时颜色并逐条等待颜色命令回执。没有修改鼠标亮度、智能节能、休眠、DPI、按键或写入板载存储的指令。鼠标自己的节能策略可能在移动或空闲时熄灯。蓝牙、有线、Aerox 9、Rival 和 Apex 不使用此协议。
- 参考 [OpenRGB 无线鼠标实现](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/SteelSeriesController/SteelSeriesAeroxWirelessController/SteelSeriesAeroxWirelessController.cpp) 与 [Aerox 3 无线协议记录](https://alloy.szymon-wilczek.me/protocol/steelseries-aerox3-wireless.html)。

| 实际结果 | 下一步 |
| --- | --- |
| 找不到接收器 | 核对接收器和外设是否配对，唤醒后点「重新连接」。蓝牙和有线连接可能使用不同的接口 |
| 已匹配，SDK 未返回对应灯区 | 先确认外设已唤醒，再核对 SteelSeries GG 的灯光同步和 OpenRGB 的设备扫描。若 Windows 提供该设备的动态照明，可以在没有其他引擎接管时选择 Windows 动态照明 |
| 只有「已识别，尚未连接」 | 查看具体跳过原因。产品编号匹配无法证明固件、接口和灯效均可用。接收器灯光不依赖内存使用的 PawnIO |
| 已接入，但无线键鼠唤醒后不亮 | 核对总开关、分区和亮度，点「重发灯效」。SDK 会为已启用的匹配键鼠重新选择逐灯模式并发色。直连重新发送三段颜色。若接收器没有确认，请唤醒鼠标并点「重新连接」 |

SDK 匹配范围依照 [OpenRGB 1.1 接收器编号](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/SteelSeriesController/SteelSeriesDevices.h)和[检测条件](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/SteelSeriesController/SteelSeriesControllerDetect.cpp)，含部分 Rival 3、Aerox 3/5/9、Apex Pro TKL 无线版本。此处验证了模拟 SDK 命令和分区保留，未实测这些接收器。其它赛睿设备仍可通过 SDK 返回的可用灯区接入。

### 安装包、下载和日志

1.3.0 起，完整和精简离线版的 `Components` 随附 PawnIO 驱动安装包。Luma 内置已校验的总线模块。启动时不会下载组件、安装驱动或拉起兼容引擎。需要 OpenRGB 兼容模式时，请单独选择「获取引擎」，也可导入匹配的官方文件。下载和导入均按内置清单核对长度和 SHA-256。缓存存放在配置目录的 `Hardware\Packages`，打开驱动安装向导前再次校验。旧版「随 Luma 启动扩展引擎」选项已经停用。

- 下载中断或超时可重试，或在浏览器下载后选择本机安装包。文件校验未通过时，检查版本和来源。
- 文件读写错误会显示错误码。先检查安装向导是否仍打开、磁盘空间和「设置 → 配置目录」。无需更改系统安全设置。

### 怎么看脱敏日志

在问题发生的电脑上打开「设备 → 硬件扩展 → 脱敏日志」。看「当前状态」和每个接口的结果。即使最早的事件已经被覆盖，仍能查看当前跳过了什么。点「刷新」重读状态，不启动引擎、不扫描 SMBus、不写颜色。可以选中文字、复制整份日志或另存为 `.log`。

- **以前怎么控制**　「此前成功输出」按设备类别显示过去正常退出时保留的最后成功接口、灯区和灯珠数。「本次成功输出」随当前会话更新。切换控制方式后，未匹配的直连或 SDK 分区只显示原接口名和数量，不把旧的关灯设置套用到新设备。若只有服务启动设置、已检测的灯控程序或华硕上次预设，先当作线索。旧版本没有成功记录时显示「暂无记录」。从旧版升级时，日志还会提示原先是否勾选过随 Luma 启动 OpenRGB，列出未匹配到当前灯区的旧关闭设置。例如旧 SDK 下关闭了一个灯口，切换到直连后请重新核对对应开关。
- **为什么没有接管**　对照当前输出方式、主板策略、驱动、权限、总线、SDK 端口及同步组。「适配检查」按当前连接方式给出下一项检查。
- **慢在什么地方**　「最近连接耗时」记录接口打开及枚举时间。「首帧写入」记录第一次发送的耗时，含必要的确认和回读，关灯状态也能看到。播放动态效果后，对照输出间隔与写入耗时的 P95，判断是设备传输慢，还是帧与帧之间等得久。色值相同会跳过传输，呼吸灯接近峰谷时的长间隔可能来自亮度量化。
- **实际发了什么值**　勾选「附带适配参数」后，按「内存 #2」等同类编号对照当前状态与详细参数。先看「场景色」与「有效亮度」，再看各灯区最近成功提交的值。例如场景色是薄荷绿，内存显示 `#000000（缓冲区回读一致）`，说明控制器的对应缓冲区已核对为黑色。请检查总开关、分区开关、计划和闲置策略。ENE 直连还会列出匹配固件的颜色缓冲区起点与传输色序。颜色值统一写成 `#RRGGBB`，例如内存的 RBG 将红、蓝、绿依次送到控制器。若只有亮度百分比，该灯区使用亮度控制。主板 ARGB 按设置的色序显示提交值，部分关闭的 SDK 分区单列。动态效果请点「刷新」取新样本，各设备完成写入的时间可能不同。
- **增加新设备时需要什么**　打开「附带适配参数」后查看下表。手动核对接口和缺失值。设备没有响应时无法推断灯珠数量、真实接线或控制协议。请勿提交注册表导出、内存序列号和完整 USB 路径。

| 设备 | 可附带的参数 | 还需要你确认的现象 |
| --- | --- | --- |
| 主板与风扇 | USB VID / PID、已知固件、接口序号、软件长度、色序和 HID 特征字段 | 接在哪个插口、几颗灯、原厂软件能否独立调色 |
| 内存 | DDR 代际、容量、总线候选、已识别固件、地址及灯珠数 | 原先的软件能否分别关灯，冷启动后是否变为一组 |
| 显卡 | PCI 设备和子系统编号 | 各灯区是否能单独调色、哪种连接正常 |
| 键鼠 | 接收器编号、接口、HID 用途及输入 / 输出 / 特征报告长度、LampArray 状态 | 有线、2.4 GHz 或蓝牙，唤醒前后的表现 |
| 水冷屏 | 已知 USB 编号、PM / SUB、实际传输分组、亮度、方向、刷新及播放速度 | 屏幕版本、哪种内容出现卡顿 |
| 直连 USB 扩展 | 设备编号、灯口或灯区、色序、选用的报告或协议、最近成功提交的值 | 硬件修订、连接方式、集线器接线及原厂可用模式 |
| 效果 | 主色和副色、有效亮度、速度、更新间隔和耗时 | 实体和预览的差异、原厂程序能否复现 |

这些值只表示当前连接中成功提交的命令，读回控制器缓冲区时会另行标注。日志无法测量实体亮度，也无法还原其他程序发过的颜色。颜色仅存在本次会话的内存中，关闭「附带适配参数」后，预览、复制和另存为都会去掉这部分内容。正常退出只保存各类别的上次输出概要。

**原先的 OpenRGB 分区与总线设置**　「附带适配参数」还会检查当前 Windows 用户的 `%APPDATA%\OpenRGB\Configuration.json`。在支持的 [OpenRGB 1.1 配置格式](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/ProfileManager.cpp) 中，按原顺序列出设备类别与[各分区的灯珠数量](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/RGBController/RGBController.cpp)。例如「主板 · 0 / 48 / 0」说明第二区保存了 48 颗，具体插口还需核对。文件可能留有旧设备。

若同目录下有 `OpenRGB.json`，还会核对[共享 SMBus 和等待方式](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/i2c_smbus/Windows/i2c_smbus_pawnio.cpp)两个设置，以及部分内存、主板和赛睿接收器的检测开关。仅列出已明确关闭的已知检测项。这里记录当前用户保存的选项，服务账户可能使用另一份配置。Luma 不改动文件，不继承这些设置，不输出其他字段。不会搜其他账户、服务账户、网络目录、自定义配置目录或场景文件。没有适用配置时省略此项。

**接口对照**　在「HID 接口」逐项比对实际的接口编号、用途和输入 / 输出 / 特征报告长度。华硕 Aura USB、技嘉 RGB Fusion USB、赛睿 Aerox 和利民屏幕共用对应连接代码的判断条件。若出现多个匹配描述，先核对接收器或控制器数量。若接口被占用，日志会保留错误码。型号、设备权限、握手、固件、布局和写入结果仍需从连接记录确认。

**HID 字段**　「输入 / 输出 / 特征报告长度」来自 Windows 提供的接口描述。部分主板共用 USB 编号，厂商接口还会列出特征报告编号和位宽、个数。例如 `0x50 = 8 × 289` 表示该编号有 289 个 8 位值。一个报告可以有多个字段，不能把它直接当成完整包长或可写命令。日志只解析[接口描述](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/hidpi/nf-hidpi-hidp_getvaluecaps)，不会为此向设备索取特征报告或读取键鼠输入。

**微星与技嘉布局**　若主板型号和 USB 编号同时匹配，日志按 SDK 的分区顺序列出候选灯口，标注固定灯区。例如 `MPG B850 EDGE TI WIFI (MS-7E62)` 配 `0DB0:0076` 时可对照 JAF、JARGB 1、JARGB 2、JARGB 3。实际长度以当前 SDK 枚举为准。若上次配置中有长度、当前都为零，请先核对两个界面中的分区顺序。

微星的同一接口有时同时提供[分区灯效和逐灯字段](https://github.com/zergont/msi-x870e-edge-ti-openrgb-linux/blob/main/docs/protocol.md)。日志会把识别出的字段单独标注。若使用 [OpenRGB 1.1 的 761 控制器](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/MSIMotherboardController/MSIMotherboard761Controller/MSIMotherboard761Controller.cpp) 时板载灯熄灭，请优先保留 Mystic Light 控制，并核对 SDK 是否包含板载灯区。Luma 不根据字段推测实际连接，不向微星主板发送原始 HID 报文。

**组件来源**　在「系统检测」核对最近的安装包检查结果。1.3.0 完整离线版应显示 PawnIO 随附离线包。OpenRGB 显示「可选兼容引擎未下载」时，直连仍可使用。刚移动或替换过文件时，请先回到「硬件扩展」点「重新检测」，再打开日志。日志刷新会复用安装包检查结果，同时重查本地 PawnIO 接口库。这里单独核对默认安装路径下的 x64 DLL 长度和 SHA-256。看到「接口库与清单不匹配」时，先核对已安装的版本。接口库缺失、文件被锁、版本不符及没有管理员权限会分别提示。检查文件时不会加载 DLL 或启动驱动。

下面是模拟的微星主板示例。仅凭旧版的「灯区 5　跳过 1」无法推断是哪台设备。

```text
灯光连接  部分连接  灯区 5  跳过 1
OpenRGB SDK v6  已写入  灯区 5  跳过 1
  主板 #1  ·  跳过  ·  灯口均未启用。请在「设置灯口」填写已接线接口的灯珠数。
    灯口长度  JARGB 1 = 0 颗  ·  JARGB 2 = 0 颗  ·  JARGB 3 = 0 颗  ·  JAF = 0 颗
  内存 #1  ·  已启用  ·  8 颗灯珠
  内存 #2  ·  已单独关闭  ·  8 颗灯珠
```

| 看到的内容 | 接下来检查什么 |
| --- | --- |
| 部分连接、跳过 | 找到对应接口下的类别和原因。已经隐藏的设备可在 OpenRGB 取消隐藏。只有自动保存模式或没有可用调色模式的控制器会被跳过 |
| 灯口均未启用、灯珠数为 0 | 如果出现「设置灯口」，只为实际连接的灯口填写长度。否则在 OpenRGB 核对长度。软件配置的长度无法推算风扇数量 |
| 已写入，实体没亮 | 先看总开关、实际亮度、定时、空闲、锁屏和单独关闭的分区。再看「系统检测」中有无华硕工作状态灯效关闭的提示。用「测试风扇灯」观察实体变化 |
| 已枚举，连接失败 | 「检查接口」只读取 SDK 清单。「已写入」表示对应输出接口完成了写入，实体颜色仍需肉眼确认。连接被拒绝时先检查本机 SDK 是否已开启、两边端口是否一致 |
| 设备读写失败或访问被拒绝 | 在「事件记录」核对失败接口、阶段、代码和重试间隔。若后面同一接口出现「已写入」，说明输出已恢复 |
| 水冷屏不亮 | 看开关、亮度、是否跟随关灯或让出给 TRCC。出现「读取屏幕媒体」时先检查素材，出现「写入水冷屏」时检查显示连接 |

**呼吸卡顿**　让呼吸持续 10 秒，在日志中点「刷新」。每个接口显示累计输出完成次数、距上次输出的时间和失败次数。连续动态输出积累 5 个间隔后，显示最近最多 64 个间隔的中位数、P95 和写入耗时 P95。P95 表示约 95% 的样本不超过这个数。常亮和呼吸两端会省掉重复颜色，因此间隔包含颜色保持的时间。

呼吸效果保留原有周期和亮度上下限，中段匀速变化，两端平缓起落。明暗变化较快时加密采样，接近最亮或最暗时减少重复写入。日志中的「自适应采样」是计算颜色的间隔。「主板更新周期」是长灯带的目标间隔，内存和显卡可以在两次更新之间继续变色。预览、硬件写入和水冷屏分别计时。水冷屏单独显示最近的帧间隔和 USB 耗时，统计包含保活帧。

同一 OpenRGB 连接混用不同速率的设备时，可在各设备下方对比写入次数和间隔。统一调色需要重复设置模式，Luma 给这类命令保留 100 毫秒间隔。逐灯动画会先行发送。关灯无需等待下个调色周期。SDK 应答只说明引擎收到了请求，实际无线传输和灯珠变化需现场观察。

**记录范围**　时间从本次启动算起。托盘保留最近 80 条事件，合并连续重复项。每个接口单次最多展开 16 组历史跳过原因，当前设备明细最多 256 项。同类设备的编号只在本次快照内有效。完全退出后清空事件，并将最后成功的输出方式、设备类别和数量写入配置目录的 `last-outputs.json`。要清除此记录，可在完全退出后删除该文件。请在退出前复制相关内容，并附上遇到问题时的操作和实体表现。

**隐私**　默认日志只包含固定分类与数值，保留输出方式、灯效类别、亮度、关灯原因、已知灯控程序和服务状态。不记录账户、路径、网址、网络地址、原始异常、序列号、用户自定义名称或媒体内容。型号编号、已知固件、总线地址和颜色值需要手动选择「附带适配参数」，下次打开默认关闭。复制和另存为按当前预览的内容操作，Luma 不会自行上传。

每次正常退出最多更新一次本地 `last-outputs.json`，仅保存类别、成功接口及数量。清理时请先完全退出，再从「设置 → 配置目录」对应的位置删除它。完整的设备型号另见「设备报告」，分享前请检查。

## 内存与更多品牌

**ENE 直连。** 使用 64 位桌面版、[PawnIO 2.2.0](https://github.com/namazso/PawnIO/releases/tag/2.2.0) 和管理员权限。无需 OpenRGB 后台服务或常驻提权助手。安装驱动须手动确认。商店包不提供这条驱动路径。

**进程数量。** 管理员模式和普通模式均由一个托盘进程持有设备。普通模式下打开控制面板时，能看到第二个相同权限的 Luma.exe。管理员模式下，只有程序所在目录及其中全部文件只允许管理员、SYSTEM 和 TrustedInstaller 修改，向上的各级路径不能被替换或改动权限时（例如位于 `Program Files`），才会再启动一个高权限界面进程，每次打开面板前都会重新核验，约 3 秒内没有结果时不再等待；解压到普通账户可写的目录时，面板在托盘进程内显示，退出程序不等待核验。两种模式下，收起面板约两秒、导入和下载完成后，界面进程都会退出。无法验证程序路径、所在目录或建立本地通信时同样改在托盘进程内显示，这种情况下关窗后可能保留更多界面内存。

| 条件 | 当前实现 |
| --- | --- |
| 内存和主总线 | 1–4 条 DDR4 / DDR5。AMD PIIX4（`1022:790B`）主端口或已通过模块识别的 Intel i801，其他平台跳过 |
| 识别 | 在 `0x70–0x73` 检查 ENE 特征、固件和灯珠数，排除不同协议。均未匹配且各条的代际、容量、型号与厂商信息一致时，才检查共享地址 `0x77` |
| 灯珠布局 | `AUDA0-E6K5-0101` 的 5、8 或 10 颗，`DIMM_LED-0102` 和 `DIMM_LED-0103` 的 5 颗。相同零售型号也可能更换控制器 |
| 写入与关灯 | 先准备目标颜色，再进入临时直控模式。先把颜色发给全部需要更新的内存，首次输出与切换为黑色时再逐字节回读。相同颜色不重复发送。共享地址只提供一个灯区 |
| 边界 | 不修改 SPD 或设备地址，不切换 SMBus 端口，不保存到灯控固件。总线繁忙、固件或布局不匹配、回读不一致时停止该次输出 |

参考 [ENE 检测](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/ENESMBusController/ENESMBusControllerDetect.cpp)、[ENE 控制协议](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/ENESMBusController/ENESMBusController.cpp)、[PawnIO.Modules 0.2.11](https://github.com/namazso/PawnIO.Modules/releases/tag/0.2.11) 和 [技嘉 USB 控制协议](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/GigabyteRGBFusion2USBController/GigabyteRGBFusion2USBController.cpp)。版本与许可见解压目录中的 `NOTICE.md` 或[在线说明](https://github.com/fnyfree/luma-rgb/blob/v1.3.2/NOTICE.md)。

**其他连接方式**

1. 使用厂商软件时，可在 Aura Sync 确认设备已参与同步，再尝试「ASUS Aura SDK」。原厂界面能列出设备时，第三方 SDK 仍可能返回空列表。
2. 已有 OpenRGB 时先检查本机接口。若确实需要临时引擎，可在普通权限下点「获取引擎」，导入或下载匹配的 MSI，再选择「启动引擎」。它会先释放直连，找到可用灯区后建立本机连接。扫描前和释放直连后都会检查冲突。即使某个直连开关已关闭，临时引擎也可能扫描相应设备。若提示检测到 RGB Fusion、SteelSeries GG、iCUE、CAM 等灯控，请先退出提示中的程序。未找到设备或可设置的灯口时自动退回。Luma 完全退出时只结束自己启动的引擎。
3. 已有 OpenRGB 服务接入内存的用户可保留原设置。参阅[上游 SMBus 文档](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Documentation/SMBusAccess.md)。临时兼容引擎仅以普通权限工作。
4. 在「硬件扩展」点击「检查接口」只读取设备列表。SDK 使用 `127.0.0.1`，默认端口 `6742`，可在「连接选项」修改。外部服务应限制到本机，避免局域网暴露。选择自动连接或「OpenRGB SDK」才会向可用控制器发送颜色。没有安全写入模式的控制器会显示跳过原因。
5. **只让 OpenRGB 提供内存**时，可在「自动连接 → 连接选项」开启「OpenRGB 仅接入内存」。仅当 SDK 报告的所有控制器都属于内存时，才允许并行连接主板 USB 与显卡。即便其他控制器的灯珠数为 0，也会退回 SDK 统一控制。此选项不会修改 OpenRGB 的设置。

### 同时保留华硕主板和扩展设备

在「自动连接」模式从 Luma 启动扩展时，Luma 可为已连接的华硕 USB 主板保留直连。若正在识别设备，会按 [OpenRGB 1.1 的同一组主板检测项](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/AsusAuraUSBController/AsusAuraUSBControllerDetect.cpp) 核对五种产品编号和 HID 接口。独立灯口及不匹配的接口不参与此步骤。启动前会先释放硬件，在引擎专用临时配置里排除 `ASUS Aura Motherboard`。Luma 核对本机监听端口的进程、引擎数量、SDK 设备列表和其他灯控程序。只有确定没有主板重叠才会并用两条路径。此时「检查接口」只列引擎的设备，全部输出见「设备」。若想把主板也交给引擎，请先停止本次引擎，选择「OpenRGB SDK」后再启动。

已有 OpenRGB 系统服务时，选择「自动连接」即可统一输出，不要再开第二个引擎。测试机最初只有 3 个板载颜色位置，另 3 路可变长度都为 0。打开「设备 → 设置灯口」后，可为兼容的华硕 Aura USB 主板逐口填写灯珠数。实测每路设为 120 后，OpenRGB 返回 3 个板载位置和 360 个 ARGB 位置。位置数取决于软件配置，无法用它判断连接了几把风扇。

在实测的华硕 `0B05:19AF`、固件 `AULA3-AR32-0309` 上，三个长灯口的传输时间会影响呼吸效果。布局匹配且 SDK 6 允许批量逐灯输出时，Luma 在两次主板更新之间继续给内存和显卡发色。切换分区或关灯时仍会送出完整画面。手动关闭部分分区后，后续动画可只更新已开启的分区。引擎明确拒绝分区命令时会重发完整画面，本次连接继续用完整画面。不会自动关闭灯口或缩短灯带。

- 只对协议 6 中可调整长度、名称和布局符合已知规则的线性接口显示此入口。用户确认后，Luma 暂停常规输出，逐项发出 `ResizeZone` 并重新读取全部长度。无法确认时停止后续修改，展示重新连接后的实际设置。Luma 不会在发现设备或导入场景时自动调整灯口。
- 范围为 0 到设备上限，最多 240。填 0 取消该接口的颜色输出，原有灯珠可能保持最后一帧。想熄灯时用分区开关。需要撤销时填回先前的长度。未显示入口的设备，请按[上游说明](https://openrgb.org/resize.html)设置。
- Luma 临时启动的普通用户引擎会在退出时释放专用配置目录。如果希望它长期管理华硕灯口，可在自动连接下保留主板直连，或使用已有的本机 OpenRGB 服务。

### 呼吸灯如何送到不同设备

直连时，各接口独立记录最近一组有效传输耗时。慢控制器按实测耗时保留写入余量，快设备可继续接收新颜色。恢复速度后自动收短间隔。灯带长度、开关和冷排风扇转速不会因此改变。预览和水冷屏有各自的计时。

同一场景共用一条时间轴。每个待发样本同时保留主板和快速设备各自最新的颜色。前一帧应答晚到时，新的内存采样可以替换旧采样，仍会带上主板上次应发的颜色。收到关灯命令会清掉两组目标色。这个做法参考了 RGB.NET [按灯位合并改动](https://github.com/DarthAffe/RGB.NET/blob/master/RGB.NET.Core/Update/Devices/UpdateQueue.cs#L91-L103)和[按设备更新颜色数组](https://github.com/DarthAffe/RGB.NET/blob/master/RGB.NET.Devices.OpenRGB/Generic/OpenRGBUpdateQueue.cs#L51-L59)的方式。

| 开源实现 | 实际调用 | Luma 的处理 |
| --- | --- | --- |
| [OpenRGB 1.1 SDK](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/NetworkServer.cpp#L1490-L1533) | 服务器按控制器分派请求。[整帧更新](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/RGBController/RGBController.cpp#L2024-L2040)设置待更新标志，分区更新直接调用设备 | 协议 6 下把兼容的逐灯请求放在一次网络写入中，按设备编号分别校验回执。日志里的时间测到接口这一层 |
| [华硕 Aura USB](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/AsusAuraUSBController/AsusAuraUSBController/RGBController_AsusAuraUSB.cpp#L311-L343) | 整板逐通道发送。更新单颗也会发送所在通道。[每包最多 20 颗](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/AsusAuraUSBController/AsusAuraUSBController/AsusAuraUSBController.h#L63)，[最后一包提交](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/AsusAuraUSBController/AsusAuraUSBController/AsusAuraUSBController.cpp#L148-L205) | 实测布局为 3 个固定位置和三路各 120 个位置，一帧共 19 包。此布局下以约 83 毫秒为一轮，避免将多帧挤在一起 |
| [ENE 内存](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/ENESMBusController/ENESMBusController.cpp#L460-L487)和[七彩虹显卡](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/ColorfulGPUController/RGBController_ColorfulGPU.cpp#L70-L88) | ENE 的逐灯数据按总线允许的块长发送。该显卡控制器只取第一个颜色 | 两次主板更新之间按明暗变化速度补采样，颜色没变的控制器无需重发 |
| [OpenRGB Effects 呼吸](https://gitlab.com/OpenRGBDevelopers/OpenRGBEffectsPlugin/-/blob/master/Effects/Breathing/Breathing.cpp#L48-81) | 使用正弦的三次方计算亮度，再向各分区应用颜色 | Luma 使用实际经过的时间，保留原周期与亮度范围，两端缓起缓落。中段匀速变化，限制慢设备相邻两帧的亮度跳变 |

[RGB.NET 的默认更新间隔](https://github.com/DarthAffe/RGB.NET/blob/master/RGB.NET.Core/Update/TimerUpdateTrigger.cs#L36-L43)和 [Artemis 的默认渲染设置](https://github.com/Artemis-RGB/Artemis/blob/master/src/Artemis.Core/Services/RenderService.cs#L40-L51)都对应每秒 30 次。Luma 用它作为快速设备的参考值。以 83 毫秒的主板周期为例，明暗变化较快时可均分成 3 段，每段约 28 毫秒。如果平均每段仍需变化超过 4 级颜色值，传输间隔允许时再分成 4 段。明暗转折处会减少采样，周期与亮度上下限保持不变。

[华硕固件呼吸模式](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/Controllers/AsusAuraUSBController/AsusAuraUSBController/RGBController_AsusAuraUSB.cpp#L63-L71)在这个版本的引擎里只暴露一种颜色，没有速度参数。[liquidctl 的实现](https://github.com/liquidctl/liquidctl/blob/main/liquidctl/driver/aura_led.py#L19-L36)也列出了硬件预设的分区限制。为保持软件中的速度和多设备同步，Luma 没有自动切换到主板预设。

### 设备表怎么读

在 [OpenRGB 1.1 设备表](https://openrgb.org/devices_1.1.html)中，控制器条目可能包含一个型号、整个产品系列，或同一产品的不同版本。项目的 `scripts/compatibility.ps1` 校验并统计[上游快照](https://openrgb.org/data/supported_devices_1.1.csv)。其中 312 条记录分别有 239 条标注支持 Direct、55 条不支持、13 条警告、1 条禁止、4 条其他标记。内存分类有 9 条，其中 7 条标注 Direct。带警告的设备应先查阅厂商及上游说明，避免擅自试写。

测试机的两条光威 `VGM5UH64C32BG-DABYSN` 各为 32 GB DDR5。OpenRGB 服务通过 PawnIO 返回两条 ENE DRAM，每条 8 个位置。交替调色、单条关灯、两条关灯和恢复场景后，独立连接回读的 SDK 颜色均正确。

### 如何判断可用灯区

客户端按 OpenRGB 的 [控制器类型定义](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/RGBController/RGBController.h) 区分 21 类设备，包括内存、显卡、散热器、机箱、键鼠、手柄、耳机、麦克风、音箱、存储设备和显示器。类别用来展示分组，无法证明某个具体型号可控。

Luma 协商协议版本 1–6。版本 6 使用服务端提供的设备编号和每次操作的确认码。优先使用可写的逐灯模式，也支持不会自动保存的整机固定色和格式匹配的分区固定色。固定色通道会限制写入频率。隐藏模式、会自动保存的模式、缺少灯珠长度的直接模式和只有预设的控制器可能无法接入。Luma 不向 SDK 发送保存到设备的指令。

完整的 OpenRGB 逐灯缓冲区可以按分区开关。可写分区为 2 到 32 个、长度合计与灯珠和颜色缓冲区一致时，设备卡片会出现齿轮。兼容的华硕主板在所有 ARGB 口长度为 0 时仍保留板载分区的开关。协议 6 还支持逐区固定色。配置会保留每个分区的选择。整机固定色、分区缺失或布局不明时只显示设备总开关。所有设备合计最多向面板列出 512 个子分区。

## 直连边界

- 华硕 USB 使用厂商 `0B05`、产品 `18F3` / `1939` / `19AF` / `1AA6` / `1BED`、用途页 `FF72`、用途 `00A1`、输入与输出均为 65 字节的 HID 接口。连接时读取固件与布局，拒绝异常响应。`AULA3-AR32` 与早期通道顺序不同。仅使用第一个匹配的主板。
- 每个 ARGB 接口默认按 120 颗灯珠发送，允许 1–240。这里是设置值，无法反推出机箱实际灯珠数。按最长灯带设置。红绿颠倒时试试 GRB，该选项仅影响直连 ARGB。
- 对于 `19AF`、固件 `AULA3-AR32-0309`、3 颗固定灯与 3 路 ARGB 的已核对组合，首次写入前按已公开的控制协议初始化 Gen 1 灯效数据流。读取固件与布局时不做初始化。Luma 不发保存到设备、修改关机灯效或调整风扇转速的命令。
- 七彩虹匹配范围以源码 `src/Luma.Core/Hardware/ColorfulProtocol.cs` 为准。通过现有 NVIDIA 驱动与已匹配的控制器通信，不遍历未知总线地址。通用灯区只更改当前配置。型号相似的不同子系统可能采用其他控制器。

## 显卡灯光跟随哪一个接口

显卡型号与 PCI 子系统编号用于匹配控制器。独立灯区、主板 ARGB 同步和固定灯效有不同的控制方式。比如 [XFX Mercury RX 9070 XT OC Magnetic Air RGB](https://www.xfxforce.com/shop/xfx-mercury-amd-radeon-rx-9070xt-oc-magnetic-air-edition-with-rgb) 的厂商资料列出 RGB 同步线。若机箱已使用同步线，请核对它所属主板灯口的控制方式、长度与开关。这样的显卡可能随主板一起变色，设备页不会凭 PCI 型号增加一个虚拟灯区。不同版本的接线和控制方式请以厂商说明为准。

## 风扇不跟随时

### 开机时亮，进入 Windows 后熄灭

在华硕 ROG STRIX X870-A GAMING WIFI S 上，曾经出现三个 ARGB 口的 OpenRGB 颜色都在变化、风扇仍然全黑的情况。实机验证了以下恢复步骤。

1. 查看 Luma「设备」中的华硕 Aura 提示。记下原输出方式。若由 Luma 临时启动了扩展引擎，先到「硬件扩展」停止本次引擎。将输出方式切到「仅预览」，等待灯光和水冷屏都暂停。
2. 在 Armoury Crate 进入「灯效 & Aura Sync → Aura 灯效」。如果当前选中「黑暗（关闭）」，且希望开启风扇灯，改选「恒亮」。这个原厂选项可能影响下次开机。保持关机灯效、风扇和水泵设置不变。
3. 确认风扇亮起后，关闭 Armoury Crate 窗口，恢复原输出方式和所需的扩展引擎。在「设备」点「重新连接」。选择容易区分的双色渐变，观察风扇是否随 Luma 变化。日常关灯可以直接用 Luma 的总开关。

本次实测由本机 OpenRGB 1.1 服务负责输出，更改华硕预设后，风扇已随 Luma 渐变。分色定位时，测试机可见的风扇灯显示第 3 路对应的蓝色。其他机器请按本机观察结果判断。仅使用华硕直连时，若原厂同步已启用，Luma 会让出 USB 接口，可在自动连接下检查 Aura SDK 或本机 OpenRGB 的可用性。

Luma 只读华硕保存的工作状态（S0）灯效。要修改预设，请使用 [Armoury Crate](https://www.asus.com/us/support/faq/1041654/)。

### 逐路确认灯口

1. 在「设备 → 设备报告」查看灯区、华硕同步组和运行中的灯控程序。
2. 华硕 USB 直连或兼容的 OpenRGB 主板下点击「测试风扇灯」。已开启的第 1 至 4 路分别保持红、绿、蓝、黄 30 秒，随后熄灭 10 秒，再恢复当前场景。可提前结束。已关闭的分区保持熄灭，长度为 0 的接口跳过。换场景、到达定时时段、进入空闲或锁屏、重新连接、切换引擎都会结束测试。
3. 颜色固定且随后一起熄灭时，可以按颜色找到接口。多把风扇通过一条分线器接到同一个口时，通常会同时变化。颜色短暂改变又跳回去时，查看是否有其他灯控软件正在接管。完全没变化时，可能是连接了其他控制器，或集线器未启用主板同步。先查机箱或集线器型号，避免盲目调整驱动、接线或转速。
4. 按风扇显示的颜色记录对应接口。

## 常见现象

- **退出 SignalRGB 灯光仍未恢复**　先看「设备」是否已连接，再看总开关、当前时段、亮度、黑色色值、禁用灯区、锁屏与空闲状态。厂商基础灯效若设为「黑暗（关闭）」，交回控制权后仍可能保持熄灭。Luma 不会擅自改变厂商基础灯效。
- **设备已连接，颜色没变**　先用低亮度常亮测试。检查主板接线、色序、厂商软件和服务端直接模式。某些控制器无法返回肉眼可见结果的确认。
- **只想试界面**　`Luma.exe --preview` 不读取或保存个人配置，不连接灯控。普通会话切到「仅预览」仍可保存设置，新颜色不会发送。切换前如果需要熄灯，请先关灯。
- **更换版本**　先选「设置 → 完全退出」。各版本可共用配置。应用目录下的 `Data` 只属于该目录，迁移时请备份。
- **提交新型号**　优先查看「脱敏日志 → 附带适配参数」，按上表补充实际接线和表现。若需确认完整型号，可另附自己检查过的「设备报告」。

## 公开参考

[ASUS Aura SDK](https://www.asus.com/microsite/aurareadydevportal/tutorial_csharp.html) · [NVIDIA NVAPI](https://docs.nvidia.com/nvapi/group__oglapi.html) · [OpenRGB SDK 协议](https://gitlab.com/CalcProgrammer1/OpenRGB/-/blob/master/Documentation/OpenRGBSDK.md) · [Aura USB 协议](https://openrgb-wiki.readthedocs.io/en/latest/asus/ASUS-Aura-USB/) · [主板通道资料](https://github.com/CalcProgrammer1/OpenRGB/blob/master/Controllers/AsusAuraUSBController/AsusAuraUSBController/AsusAuraMainboardController.cpp) · [七彩虹控制器资料](https://gitlab.com/CalcProgrammer1/OpenRGB/-/tree/master/Controllers/ColorfulGPUController)

配色导入参照 [SignalRGB 应用链接](https://docs.signalrgb.com/guides/advanced-features/application-urls/)、[WLED JSON API](https://kno.wled.ge/interfaces/json-api/) 和 [OpenRGB 配置格式](https://github.com/CalcProgrammer1/OpenRGB/blob/release_1.1/ProfileManager.cpp)。导入不会连接设备。WLED 实时同步另需在「设备 → 连接选项」填写地址并主动连接。
