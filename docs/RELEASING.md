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

脚本依次生成精简版、完整便携版和源码归档。归档按固定顺序和时间戳写入，逐个条目读回并核对哈希。运行目录中可能保存用户自己的 `Data`，**只分发脚本生成的归档**。不要直接压缩运行目录。

从源码 ZIP 解压到空目录，用相同版本的工具再次生成未签名包。对照 `SHA256SUMS.txt` 与 `EXECUTABLES.sha256`。时间戳签名会改变二进制文件，签名版本应另行检查签名者、时间戳、文件哈希以及源代码构建记录。

## 本机离线包

需要在离线环境备用时，可先获取原始文件，再生成包含 `Components` 的第四份 ZIP。这两条命令不会安装驱动，也不会启动硬件扫描。

```powershell
pwsh -NoProfile -File .\scripts\components.ps1 -Fetch
pwsh -NoProfile -File .\scripts\build.ps1 -Package -Offline
```

默认缓存目录是 `.tools/official`。改用已有目录时，分别传入 `-Cache` 和 `-ComponentCache`。校验失败会终止打包。离线版和精简版共用相同的 Luma.exe。第三方安装包单独保存，不参与 Luma 的签名。

对外提供基础版本和源码可让用户按需获取扩展。计划另行分发含第三方程序的包时，请先阅读[第三方说明](../NOTICE.md)，核对各组件许可、对应源码提供方式和分发范围。不要把本机生成的离线包放入自动上传流程。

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

如果打算公开发布源码，可了解 [SignPath Foundation 的开源项目签名计划](https://signpath.org/)。需由项目维护者申请并接受审核，本仓库没有接入该服务。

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

商店环境使用独立配置目录，启动任务默认关闭，通过 Windows「应用 → 启动」管理。商店环境保留已安装的硬件接口、本机 OpenRGB SDK 和水冷屏，停用第三方组件的下载、安装和自动启动。经授权取得可安装的测试包后，需另测真实包身份、数据保存和升级、启动任务、托盘进程及设备访问。MakeAppx 校验不代表上架成功，也不会消除本地 EXE 的 SmartScreen 提示。

## 发布前复核

- [ ] 版本号、许可证、第三方声明、示例、截图及[硬件清单](HARDWARE.md)与当前构建一致。
- [ ] 两个版本通过[回归检查](TESTING.md)。在干净目录启动，核对空闲恢复、关闭到托盘、完全退出和配置回读。
- [ ] 更换缓存中的动态画面时旧片保持播放，失败后能继续使用原片。缺少设备、传感器或解码器时显示正确提示。
- [ ] 对照支持矩阵标明实机验证、模拟测试、未验证机型和驱动要求。不要按设备名称或厂商覆盖率推断成功率。
- [ ] 读取两个 EXE 的签名状态，确认发布说明准确披露签名状态。校验公开 ZIP 和 EXE 的 SHA-256。
- [ ] 分享源码和编译说明，确保未包含本地设置、日志、密钥或用户设备标识。CI 仅生成测试产物，不创建公开发布。
