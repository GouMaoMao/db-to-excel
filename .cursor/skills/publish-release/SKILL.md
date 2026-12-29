---
name: publish-release
description: >-
  Builds and archives the db-to-excel setup exe and publishes it to GitHub Release.
  Gitee mirroring is a separate step: scripts/mirror-gitee.ps1 -Action Sync -Version <version>.
  Use when the user asks to 发布, 打安装包, generate the installer, upload a setup exe,
  mirror or verify a release on Gitee, or recover a release mirror.
---

发布、归档与 GitHub 发布见 [DEPLOYMENT](../../../docs/DEPLOYMENT.md)。Gitee 同步和核验使用独立入口 `scripts/mirror-gitee.ps1 -Action Sync|Verify -Version <版本>`；Publish 成功不代表 Gitee 已更新，需要另行执行 Sync。
