# 发布指南

## 本地校验

使用 Windows 11 x64、PowerShell 7.2+ 和 .NET 10 SDK。请记录 SDK、Windows 和 PowerShell 版本。同一源码包复现时要使用相同的 SDK、运行时包、文件内容和行尾。

```powershell
pwsh -NoProfile -File .\scripts\build.ps1 -Package -Render
Get-Content .\dist\SHA256SUMS.txt
Get-Content .\dist\EXECUTABLES.sha256
Get-FileHash .\dist\compact\Luma.exe -Algorithm SHA256
Get-AuthenticodeSignature .\dist\compact\Luma.exe
```

默认生成精简版 `compact`、便携版 `portable` 和源码归档。便携版自带 .NET 运行时。两个基础版本均不附带安装程序。四种桌面构建都内嵌两份 PawnIO 总线模块和两份 CPU 测温模块，随包附上对应许可。打包时依据 `Native.json` 分别校验四个原始文件的长度和 SHA-256。

自 1.3.2 起，四种 Windows 包都会带上 [CHANGELOG.md](CHANGELOG.md)。发布前将 `UNRELEASED.md` 中对应条目归入更新日志，保留相对链接指向包内同级文件。仅存在于仓库的资料请链接到对应标签。

归档按固定顺序和时间戳写入，逐个条目读回并核对哈希。运行目录中可能保存用户自己的 `Data`，**只分发脚本生成的归档**。不要直接压缩运行目录。

打包脚本统一使用 `en-US` 排序。复现历史标签 `v1.2.6` 时请在使用 `en-US` 排序的构建环境中运行原始脚本。该标签会使用本机区域设置，中文文件在 ZIP 中的顺序可能不同。若归档摘要有差异，先逐项比对内容及主程序的 SHA-256。

从源码 ZIP 解压到空目录，用相同版本的工具再次生成未签名包。对照 `SHA256SUMS.txt` 与 `EXECUTABLES.sha256`。时间戳签名会改变二进制文件，签名版本应另行检查签名者、时间戳、文件哈希以及源代码构建记录。

## 离线包

仅供本地验证时，在打包命令中加 `-LocalTest`。测试包输出到 `artifacts/local-test`，ZIP 文件名和解压根目录含 `-local`，程序包内附 `UNRELEASED.md`。不会更改程序集版本或覆盖正式发布的 `dist` 目录。

新电脑离线接入硬件时，推荐使用 `full`。先在联网的构建机上获取原始文件，再生成两份额外的离线归档。这两条命令不会安装驱动，也不会启动硬件扫描。

```powershell
pwsh -NoProfile -File .\scripts\components.ps1 -Fetch
pwsh -NoProfile -File .\scripts\build.ps1 -Package -Offline
```

| 离线归档 | 运行目录 | 目标电脑要求 |
| --- | --- | --- |
| `Luma-RGB-<版本>-win-x64-full.zip` | `dist/full` | 自带便携版的 .NET 运行时、原生 DLL 和许可，完整解压后启动 `Luma.exe` |
| `Luma-RGB-<版本>-win-x64-integrated.zip` | `dist/integrated` | 沿用精简版主程序，需预装 .NET 10 桌面运行时 x64 |

两份离线包都要保留主程序旁的 `Components` 目录，其中有未修改的 PawnIO 安装程序和 `manifest.json`。不得混入旧版 OpenRGB MSI、解包后的兼容引擎、配置、测量数据或本地验证工具。驱动安装包保留上游签名，不参与 Luma 的签名。使用者自行决定是否安装。单独验证旧版兼容引擎时才使用 `components.ps1 -IncludeEngine`。

默认缓存目录是 `.tools/official`。改用已有目录时，分别传入 `-Cache` 和 `-ComponentCache`。脚本校验两份离线包的必需文件，打包后再用 [桌面测试](TESTING.md) 检查 `dist/full/Components` 中的实际文件。仅在整个构建成功后使用本次产物。此时 `SHA256SUMS.txt` 列出五份 ZIP，`EXECUTABLES.sha256` 列出四个目录的主程序。

复现 GitHub 正式发布时还需生成第六份 ZIP，即第三方源码。完整命令见下方的[本地预检](#本地预检)。

## GitHub 自动发布

合入 `main` 前完成两项准备。

1. 在 `Directory.Build.props` 中把 `Version` 提高到新的三段式正式版本号，例如 `1.3.0`。
2. 新建 `docs/releases/v1.3.0.md`。首行使用 `# Luma RGB 1.3.0 · 本次更新摘要`，正文写明升级方法、验证范围、签名状态与下载链接。可参考 [1.2.6 更新说明](releases/v1.2.6.md)。链接中的标签和源码包名要与新版本一致。

[Windows 工作流](../.github/workflows/windows.yml)会在主仓库的 `main` 收到推送时核对最新版。版本号没有提高或说明文件缺失时，只做普通构建。资料齐全后会验证组件和上游源码，构建四种 Windows 包，运行核心测试、两种桌面测试、离屏渲染、离线组件和 MSIX 检查。任一步失败都会阻止发布。PR、其他分支、标签和派生仓库无法进入发布任务。

只有独立发布任务取得仓库内容写权限。它读取同一次构建的附件，在草稿中逐项核对八份文件的名称与 SHA-256，再次确认提交仍在 `main` 顶端、没有更高版本且标签没有冲突，然后发布并设为 Latest。无需自行打标签或配置个人访问令牌。项目默认不签名。

从 1.2.6 开始，GitHub 上四个 Windows ZIP 的文件名固定为 `Luma-RGB-win-x64-<类型>.zip`，版本号保留在标签和解压目录中。README 使用 `releases/latest/download/`，无需每次修改。历史说明使用 `releases/download/v<版本>/`。本地构建仍保留带版本号的 ZIP 文件名，两种命名下的 ZIP 内容相同。发布时按公开文件名生成校验清单。

### 失败后恢复

- 在 GitHub Actions 里检查失败的步骤。网络暂时中断可以重跑失败任务。需要重新判定版本时，选择 **Windows → Run workflow → main**。同一正式版重复运行会跳过发布。
- 同一提交的自动草稿可补传缺少的文件。若草稿来自人工、提交已变、已有附件校验失败或标签指向其他提交，任务会停止。先核实草稿与标签归属，再决定如何处理。已公开的版本不会被覆盖。
- 上游安装程序、签名或源码摘要变化时，先核对[第三方说明](../NOTICE.md)和[来源清单](../scripts/third-party-sources.json)，保留校验。需要复现旧版时，可从对应 Release 的 `third-party-sources` 归档恢复原始源码文件。

### 本地预检

以下步骤构建四种 Windows 包，运行测试并核对发布说明、下载文件名和摘要。默认不会上传或发布。

```powershell
pwsh -NoProfile -File .\scripts\components.ps1 -Fetch
pwsh -NoProfile -File .\scripts\components.ps1 -Sources -Fetch
pwsh -NoProfile -File .\scripts\build.ps1 -Package -Render -Offline -ThirdPartySources
pwsh -NoProfile -File .\scripts\store.ps1 -Check
pwsh -NoProfile -File .\tests\ReleaseChecks.ps1
pwsh -NoProfile -File .\scripts\release.ps1 -Mode Check
```

- 在干净的发布提交上执行。校验失败时核对上游版本、内容及许可。压缩格式改变也会导致哈希变化。需要复现旧版时，可将对应 Release 的 `third-party-sources` 归档中的原始 `.tar.gz`、`.tar.xz` 文件放回组件缓存。
- 核对 `SHA256SUMS.txt` 列出的六份 ZIP，含四个 Windows 版本、Luma 源码和一份独立的第三方源码。后者收录来源清单和许可文件。两种离线版均保留安装程序原文件。源码和许可证来自上游项目，第三方源码包只需上传一份。
- 本地预检目录位于 `artifacts/release/<本次编号>`，含六个归档、`SHA256SUMS.txt` 和 `EXECUTABLES.sha256`。测试脚本以小型样本模拟 GitHub，不会调用真实发布接口。
- 从公开下载链接回读附件，逐项检查哈希。将 `full` 解压到空目录，核对主程序、DLL、唯一的驱动安装包、`manifest.json` 和许可文件。执行[组件检查](TESTING.md)，无需安装驱动或写入硬件。

## 发布者身份

默认构建没有签名。Windows 可能显示「未知发布者」。哈希只能用于比对内容。公开发布前建议使用经过验证的代码签名身份，或使用合适的商店发行渠道。

脚本支持 Windows SDK 的 SignTool 和当前用户证书库 `Cert:\CurrentUser\My` 内已有的代码签名证书。确认用途、发布主体、有效期、可信链及私钥访问权限后，指定该证书的指纹。请勿将私钥、口令或令牌写进仓库和构建日志。

```powershell
Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Select-Object Subject, Thumbprint, NotAfter
$thumbprint = Read-Host '输入已核对的证书指纹'
pwsh -NoProfile -File .\scripts\build.ps1 -Package -SignThumbprint $thumbprint
Get-AuthenticodeSignature .\dist\compact\Luma.exe, .\dist\portable\Luma.exe
```

签名流程使用 SHA-256 文件摘要和 RFC 3161 时间戳。默认时间戳服务为 `http://timestamp.digicert.com`，可用 `-TimestampUrl` 指定证书机构提供的服务。脚本核验签名、证书指纹和时间戳，任一步失败即停止本次打包。目录中若已有上次的包，请不要误发旧文件。

[Microsoft 对 SmartScreen 信誉的说明](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/smartscreen-reputation)解释了签名和下载信誉的区别。新签名的程序仍可能遇到提示。请勿通过关闭系统保护或导入自签根证书来处理。

开源项目可了解 [SignPath Foundation 的开源项目签名计划](https://signpath.org/)。需由项目维护者申请并接受审核，本仓库没有接入该服务。

## Microsoft Store 的 MSIX 路径

通过商店分发 MSIX 时由 Microsoft 重新签名。直接发送本地 MSIX 仍需要可信签名。商店上架 MSI 或 EXE 也有不同的签名要求，参见[微软的分发路径对照](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/choose-distribution-path)。

使用 Windows 11 SDK 和 PowerShell 7.2+。先在可信的干净源码目录构建便携包，再做本地校验。

```powershell
pwsh -NoProfile -File .\scripts\build.ps1 -Package
pwsh -NoProfile -File .\scripts\store.ps1 -Check
```

校验使用 `LumaRGB.PackageCheck` 和测试发布者，结果只写入 `artifacts/store/<本次编号>`。请勿安装、分发或上传该测试包。脚本只从已校验的便携版 ZIP 中提取规定的可执行文件和许可，用 Windows SDK 的 MakeAppx 打包，再读回全部载荷。它不会读取运行目录中的 `Data`、打包 OpenRGB 或 PawnIO、创建证书或变更设备设置。

准备提交时，在 Partner Center 中确认应用名称「Luma RGB」和[包标识及版本要求](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements)。应用名称需与清单一致。使用该条目分配的真实值，在仓库根目录的 PowerShell 7 中执行。

```powershell
$identity = Read-Host 'Package/Identity/Name'
$publisher = Read-Host 'Package/Identity/Publisher'
$display = Read-Host 'Package/Properties/PublisherDisplayName'
.\scripts\store.ps1 -IdentityName $identity -Publisher $publisher -PublisherDisplayName $display
```

脚本输出待审核的 MSIX 及 `MSIX.sha256`，版本来自 `Directory.Build.props`，末段固定为 0。它不会登录或提交商店。桌面程序使用 `runFullTrust` 访问设备接口、托盘和本地配置。提交时应向审核人员解释用途。该能力不授予管理员权限。

商店环境使用独立配置目录，启动任务默认关闭，通过 Windows「应用 → 启动」管理。商店环境保留已安装的硬件接口、本机 OpenRGB SDK 和水冷屏，停用内存驱动直连、第三方组件下载、安装和临时引擎。经授权取得可安装的测试包后，需另测真实包身份、数据保存和升级、启动任务、托盘进程及设备访问。MakeAppx 校验不代表上架成功，也不会消除本地 EXE 的 SmartScreen 提示。

## 发布前复核

- [ ] 版本号、许可证、第三方声明、示例、截图及[硬件清单](HARDWARE.md)与当前构建一致。
- [ ] 两个版本通过[回归检查](TESTING.md)。在干净目录启动，核对空闲恢复、关闭到托盘、完全退出和配置回读。
- [ ] 更换缓存中的动态画面时旧片保持播放，失败后能继续使用原片。缺少设备、传感器或解码器时显示正确提示。
- [ ] 对照支持矩阵标明实机验证、模拟测试、未验证机型和驱动要求。不要按设备名称或厂商覆盖率推断成功率。
- [ ] 读取两个 EXE 的签名状态，确认发布说明准确披露签名状态。校验公开 ZIP 和 EXE 的 SHA-256。
- [ ] 分享源码和编译说明，确保未包含本地设置、日志、密钥或用户设备标识。确认发布页附件齐全、最新下载链接可用。
