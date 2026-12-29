# 主板与 ARGB 控制器索引

按 Ctrl+F 搜索完整主板名、MS 编号或 USB 编号。主板名可在「设备 → 设备报告」查看。USB 编号可在「脱敏日志」勾选「附带适配参数」后查看。

- **Luma 直连**一栏说明能否在没有 OpenRGB 的情况下尝试 USB 控制。实验功能需在「设备」手动开启。
- **SDK 灯口**一栏列出可在 OpenRGB 1.1 SDK 6 下配置长度的接口。分区数包括固定灯区。模式数用于核对协议布局，不表示 Luma 提供的动画种类。还需匹配控制器名称、分区顺序、类型和长度。
- 本表依据 Luma 的匹配规则生成，逐行进行离线验证。已在实机验证的范围见[兼容与排障](HARDWARE.md)。没有列入的主板仍可能通过 Windows 动态照明、厂商 SDK 或本机 OpenRGB 调色。

## 华硕 Aura USB

先匹配控制器编号和 USB 接口，再查询固件和灯区。这里列出 5 个主板控制器编号和 4 个独立灯口控制器编号。SDK 列对应只含可寻址灯口的布局，带固定灯区的主板另按实际布局核对。

| 主板或控制器 | USB 编号 | Luma 直连 | SDK 灯口 | 分区数 | 模式数 |
| --- | --- | --- | --- | ---: | ---: |
| Aura 独立灯口 | 0B05:1867 | 实验 | ARGB 1–4 | 1–4 | 19 |
| Aura 独立灯口 | 0B05:1872 | 实验 | ARGB 1–4 | 1–4 | 19 |
| Aura 独立灯口 | 0B05:18A3 | 实验 | ARGB 1–4 | 1–4 | 19 |
| Aura 独立灯口 | 0B05:18A5 | 实验 | ARGB 1–4 | 1–4 | 19 |
| Aura 主板 | 0B05:18F3 | 自动 | ARGB 1–4 | 1–4 | 19 |
| Aura 主板 | 0B05:1939 | 自动 | ARGB 1–4 | 1–4 | 19 |
| Aura 主板 | 0B05:19AF | 自动 | ARGB 1–4 | 1–4 | 19 |
| Aura 主板 | 0B05:1AA6 | 自动 | ARGB 1–4 | 1–4 | 19 |
| Aura 主板 | 0B05:1BED | 自动 | ARGB 1–4 | 1–4 | 19 |

## 微星 Mystic Light 761

这 35 个型号共用 USB 编号。实验直连要求完整主板名、唯一匹配的 761 字节 HID 描述，以及能读回的高级直控模式和灯珠数量。Luma 只按已有长度发送临时像素，不会帮你改写主板配置。条件不符时请继续用原厂控制。希望保留微星灯效时，在「设备」启用「由微星控制主板灯光」。固定的 IO Shield 不可改长度。

| 主板或控制器 | USB 编号 | Luma 直连 | SDK 灯口 | 分区数 | 模式数 |
| --- | --- | --- | --- | ---: | ---: |
| B840M GAMING WIFI6E (MS-7E76) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| B850 GAMING PLUS WIFI (MS-7E56) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| B850 GAMING PLUS WIFI PZ (MS-7E75) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| B850 GAMING PLUS WIFI6E (MS-7E80) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| B850M GAMING PLUS WIFI (MS-7E66) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| B850M GAMING PLUS WIFI6E (MS-7E81) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| B850M GAMING WIFI (MS-7E82) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| B850MPOWER (MS-7E83) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG B850 TOMAHAWK MAX WIFI (MS-7E62) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG B850 TOMAHAWK WIFI (MS-7E53) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG B850M MORTAR WIFI (MS-7E61) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG X870 TOMAHAWK WIFI (MS-7E51) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG X870E GAMING MAX WIFI (MS-7E86) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG X870E TOMAHAWK MAX WIFI PZ (MS-7E84) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG X870E TOMAHAWK WIFI (MS-7E59) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MAG Z890 TOMAHAWK WIFI (MS-7E32) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MEG Z890 UNIFY-X (MS-7E20) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MPG B850 EDGE TI WIFI (MS-7E62) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MPG B850I EDGE TI WIFI (MS-7E79) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MPG X870E CARBON WIFI (MS-7E49) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| MPG X870E EDGE TI WIFI (MS-7E59) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 5 | 1 |
| MPG X870I EDGE TI EVO WIFI (MS-7E50) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO B850-P WIFI (MS-7E56) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO B850-S WIFI6E (MS-7E80) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO B850M-A WIFI (MS-7E66) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO B850M-A WIFI PZ (MS-7E78) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO B850M-P WIFI (MS-7E71) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO B850M-VC WIFI6E (MS-7E71) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO X870-P WIFI (MS-7E47) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO X870E-P WIFI (MS-7E70) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO X870E-S EVO WIFI (MS-7E86) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| PRO Z890-P WIFI (MS-7E34) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| X870 GAMING PLUS WIFI (MS-7E47) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| X870E GAMING PLUS WIFI (MS-7E70) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |
| Z890 GAMING PLUS WIFI (MS-7E34) | 0DB0:0076 | 直控实验 | JARGB 1–3、JAF | 4 | 1 |

## 微星 Mystic Light 185

主板名称末尾的 MS 编号必须与 USB 产品编号一致。仅可调整 JRAINBOW，JRGB 维持固定配置。

| 主板或控制器 | USB 编号 | Luma 直连 | SDK 灯口 | 分区数 | 模式数 |
| --- | --- | --- | --- | ---: | ---: |
| MS-7C87 | 1462:7C87 | 无 | JRAINBOW 1–2 | 4 | 23 |
| MS-7C94 | 1462:7C94 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D09 | 1462:7D09 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D17 | 1462:7D17 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D25 | 1462:7D25 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D32 | 1462:7D32 | 无 | JRAINBOW 1–3 | 4 | 23 |
| MS-7D37 | 1462:7D37 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D41 | 1462:7D41 | 无 | JRAINBOW 1–2 | 4 | 23 |
| MS-7D42 | 1462:7D42 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D43 | 1462:7D43 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D46 | 1462:7D46 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D59 | 1462:7D59 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D67 | 1462:7D67 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D75 | 1462:7D75 | 无 | JRAINBOW 1–2 | 4 | 23 |
| MS-7D76 | 1462:7D76 | 无 | JRAINBOW 1–2 | 4 | 23 |
| MS-7D77 | 1462:7D77 | 无 | JRAINBOW 1–2 | 4 | 23 |
| MS-7D78 | 1462:7D78 | 无 | JRAINBOW 1–2 | 4 | 23 |
| MS-7D90 | 1462:7D90 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D91 | 1462:7D91 | 无 | JRAINBOW 1–3 | 4 | 23 |
| MS-7D96 | 1462:7D96 | 无 | JRAINBOW 1–2 | 4 | 23 |
| MS-7D97 | 1462:7D97 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D98 | 1462:7D98 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7D99 | 1462:7D99 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7E01 | 1462:7E01 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7E06 | 1462:7E06 | 无 | JRAINBOW 1–2 | 3 | 23 |
| MS-7E07 | 1462:7E07 | 无 | JRAINBOW 1–3 | 4 | 23 |
| MS-7E30 | 1462:7E30 | 无 | JRAINBOW 1–2 | 4 | 23 |

## 技嘉 RGB Fusion IT5702

实验直连按整板输出同一颜色，保留已保存的灯口长度。只匹配单控制器主板。修改灯口长度需要使用兼容的 SDK 布局。

| 主板或控制器 | USB 编号 | Luma 直连 | SDK 灯口 | 分区数 | 模式数 |
| --- | --- | --- | --- | ---: | ---: |
| A520 AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B460M DS3H AC | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B550 EAGLE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550 EAGLE WIFI6 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550 GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550 GAMING X V2 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550 UD AC | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550 UD AC-Y1 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550 VISION D | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550 VISION D-P | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550M AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550M AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550M DS3H | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550M DS3H AC | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550M DS3H AC R2 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550M DS3H R2 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B550M GAMING X WIFI6 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B650 AERO G | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B650 AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 6 | 9 |
| B650 AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 6 | 9 |
| B650 GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B650 GAMING X AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B650 GAMING X AX V2 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| B650M AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 6 | 9 |
| B650M AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 6 | 9 |
| B650M AORUS ELITE AX ICE | 048D:5702 | 整板实验 | D_LED 1–2 | 6 | 9 |
| B650M AORUS PRO AX | 048D:5702 | 整板实验 | D_LED 1–2 | 6 | 9 |
| B660 DS3H AC | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660 DS3H AC DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660 DS3H AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660 DS3H DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660 GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660 GAMING X AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660 GAMING X DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660M AORUS ELITE AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660M AORUS ELITE DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660M AORUS PRO | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B660M AORUS PRO AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B660M AORUS PRO AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B660M AORUS PRO DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B660M GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660M GAMING X AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660M GAMING X AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B660M GAMING X DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 AORUS ELITE AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 AORUS ELITE DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 DS3H | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 DS3H AC | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 DS3H AC DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 DS3H AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 DS3H AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 DS3H AX V2 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 DS3H DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 GAMING X AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 GAMING X AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760 GAMING X DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760M AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B760M AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B760M AORUS ELITE AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B760M AORUS ELITE DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| B760M C | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760M C V2 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760M GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760M GAMING X AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760M GAMING X AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| B760M GAMING X DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| W480 VISION D | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| X570S AERO G | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| X670 AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| X670 GAMING X AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| Z490 GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z490 GAMING X AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z490 UD | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z490 UD AC | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z590 AORUS TACHYON | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 7 |
| Z590 UD | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z590 UD AC | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 AERO D | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 AERO G | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 AERO G DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 AORUS TACHYON | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z690 UD | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 UD AC | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 UD AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 UD AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 UD AX DDR4 V2 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 UD AX V2 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 UD DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690 UD DDR4 V2 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690M AORUS ELITE AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z690M AORUS ELITE DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 AERO G | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790 AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790 AORUS ELITE AX DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790 AORUS ELITE AX ICE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790 AORUS ELITE AX-W | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790 AORUS ELITE DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790 AORUS TACHYON | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790 D DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 GAMING PLUS AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 GAMING X | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 GAMING X AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 S DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 S WIFI DDR4 | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 UD | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 UD AC | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790 UD AX | 048D:5702 | 整板实验 | D_LED 1–2 | 4 | 7 |
| Z790M AORUS ELITE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790M AORUS ELITE AX | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |
| Z790M AORUS ELITE AX ICE | 048D:5702 | 整板实验 | D_LED 1–2 | 5 | 9 |

## 技嘉 RGB Fusion IT5711

实验直连按整板输出同一颜色，保留已保存的灯口长度。只匹配单控制器主板。修改灯口长度需要使用兼容的 SDK 布局。

| 主板或控制器 | USB 编号 | Luma 直连 | SDK 灯口 | 分区数 | 模式数 |
| --- | --- | --- | --- | ---: | ---: |
| B850 AI TOP | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850 AORUS ELITE WIFI7 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| B850 AORUS ELITE WIFI7 ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| B850 AORUS STEALTH | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850 AORUS STEALTH ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850 EAGLE ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850 EAGLE WIFI6E | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850 EAGLE WIFI7 ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850 GAMING WIFI6 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850 GAMING X WIFI6E | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| B850M AORUS ELITE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| B850M AORUS ELITE WIFI6E | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| B850M AORUS ELITE WIFI6E ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| B850M AORUS ELITE WIFI7 ICE-P | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| B850M C | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M DS3H | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M DS3H ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M EAGLE WIFI6E | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M EAGLE WIFI6E ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M EAGLE WIFI7 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M FORCE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M FORCE V2 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M FORCE WIFI6E | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M FORCE WIFI6E V2 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| B850M GAMING X WIFI6E | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| X870 AORUS ELITE WIFI7 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| X870 AORUS ELITE WIFI7 ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| X870 AORUS TACHYON ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| X870 EAGLE WIFI7 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| X870 GAMING WIFI6 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 4 | 7 |
| X870 GAMING X WIFI7 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| X870M AORUS ELITE WIFI7 | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |
| X870M AORUS ELITE WIFI7 ICE | 048D:5711 | 整板实验 | ARGB_V2 1–3 | 5 | 11 |

[返回设备兼容与排障](HARDWARE.md)
