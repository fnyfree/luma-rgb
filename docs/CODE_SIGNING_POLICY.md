# Code signing policy

**Luma RGB 1.3.2 的四种 Windows 下载包中，`Luma.exe` 均未签名。** 项目尚未获得 SignPath Foundation 签名批准。离线包内的 PawnIO 安装器使用上游签名。请按[对应版本的说明](https://github.com/fnyfree/luma-rgb/releases)核对文件，在程序属性的「数字签名」中检查签名者。来源不明时请取消运行，保留 Windows 安全保护。

**Status.** All four [v1.3.2 downloads](https://github.com/fnyfree/luma-rgb/releases/tag/v1.3.2) contain an unsigned `Luma.exe`. SignPath Foundation approval has not been confirmed. A checksum can identify a file but cannot establish a publisher. The signature on the separate PawnIO installer applies only to that installer.

## Who is responsible

Luma RGB is an independently maintained [MIT-licensed Windows application](https://github.com/fnyfree/luma-rgb). The same maintainer currently holds all three roles.

| Role | Member | Responsibility |
| --- | --- | --- |
| Committers | [@fnyfree](https://github.com/fnyfree) | Maintain the source, dependencies and build scripts. |
| Reviewers | [@fnyfree](https://github.com/fnyfree) | Review every change from an external contributor before merging it. |
| Approvers | [@fnyfree](https://github.com/fnyfree) | Check the commit, build, test results and files, then manually approve or reject each signing request. |

## What may be signed

1. Anyone with repository or signing access must use multi-factor authentication on GitHub and SignPath. A signing request must come from a reviewed `main` revision built on GitHub-hosted Windows runners. Personal builds and pull-request artifacts are excluded.
2. Only the project's two builds of `Luma.exe` may be submitted. The compact build is shared by the compact and integrated packages. The portable build is shared by the portable and full packages. Both must have product name **Luma RGB** and the approved release version.
3. Luma embeds open-source PawnIO modules. We do not submit upstream installers, libraries, drivers or separate tools for signing. The offline installer keeps its upstream signature. See [components and licenses](https://github.com/fnyfree/luma-rgb/blob/main/NOTICE.md).
4. Before publishing a signed release, the maintainer must verify the Windows trust result, approved signing certificate, timestamp and correspondence to the original build. All four archives must contain the verified executables. A failed check stops the signed release.

## SignPath attribution

The following credit applies **only** to future releases explicitly identified as signed through the Foundation. It does not apply to v1.3.2 or any earlier release.

> Free code signing provided by [SignPath.io](https://signpath.io/), certificate by [SignPath Foundation](https://signpath.org/).

Each release page must identify its actual signature status. Report unexpected signatures through the [project repository](https://github.com/fnyfree/luma-rgb/issues) without attaching private configuration files.

[Privacy policy](PRIVACY.md) · [SignPath Foundation conditions](https://signpath.org/terms)
