# Privacy policy · 隐私说明

适用于 [Luma RGB 1.3.2](https://github.com/fnyfree/luma-rgb/releases/tag/v1.3.2) 的四种 Windows ZIP 发行包。日常使用不需要账号。Luma 不设使用统计或自动上传诊断的服务。

## 本机保存什么

- 配色、场景、计划、空闲规则和设备选择保存在 `settings.json`。同目录可能有备份、损坏副本、已下载的组件和水冷屏素材 `screen.png`、`screen.lmc`。
- 程序使用设备信息匹配灯区。空闲判断使用距离上次输入的时间。监控画面可显示所选温度、占用率和时间。`last-outputs.json` 按类别记录已成功输出的接口和数量。
- 「设置 → 配置目录」可以打开实际目录。Windows 或组织的漫游配置策略可能同步漫游目录。主动分享诊断、截图和导出的文件前，请检查设备型号、标识符和个人信息。

## 哪些操作会通信

| 操作 | 数据与目的地 |
| --- | --- |
| 连接设备 | 向所选设备发送灯光或画面。兼容模式可连接本机 OpenRGB 服务。其他软件、驱动和设备固件独立运行。 |
| 启用 WLED | 默认关闭。只访问填写的局域网地址，通过 HTTP 获取设备信息，通过 UDP 发送灯光值。请在可信网络中使用。 |
| 主动下载组件 | PawnIO 来自 [GitHub](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement)，OpenRGB 来自 [Codeberg](https://codeberg.org/Codeberg/org/src/branch/main/PrivacyPolicy.md)。托管方和下载分发节点会收到 IP 地址、请求资源和应用标识。组件下载器关闭 Cookie。可改用本地导入，离线版已带 PawnIO 安装器。 |
| 提交反馈 | 只有你主动提供的内容才会随反馈发出。在 GitHub 公开提交的内容可被其他人阅读。 |

## 控制和删除

可在「设备」关闭 WLED 或停用输出。在「设置」停用登录启动并完全退出后，按需备份并删除解压目录和配置。检查 `%LOCALAPPDATA%\LumaRGB`、`%APPDATA%\LumaRGB` 和程序旁的 `Data`，也要检查旧的解压目录。另行安装的驱动或服务需单独管理。详见[备份和移除](https://github.com/fnyfree/luma-rgb/blob/v1.3.2/docs/快速开始.md#备份和移除)。

## English summary

Luma RGB works offline without an account. Settings, backup copies, device history, cached components and display media are kept locally. Windows may synchronize roaming profiles. Luma uses the elapsed time since input for idle rules. It has no automatic telemetry or diagnostic upload service.

Luma communicates with compatible devices and may use a local OpenRGB service. Optional WLED control contacts the LAN address you specify over HTTP and UDP. For requested downloads, [GitHub](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement), [Codeberg](https://codeberg.org/Codeberg/org/src/branch/main/PrivacyPolicy.md) and their delivery services receive connection and request data, including your IP address. Check reports before sharing them publicly.

Disable startup, exit the program, then remove the application and any unwanted data from the folders listed above. Separately installed drivers and services require separate removal. The proposed [SignPath service](https://signpath.io/privacy-policy) is for release preparation. Users do not need a signing account. User settings, diagnostic reports and media are excluded from signing requests.

[Code signing policy](CODE_SIGNING_POLICY.md) · [联系项目维护者 / Contact](https://github.com/fnyfree/luma-rgb/issues)
