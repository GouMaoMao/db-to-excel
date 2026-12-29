<#
.SYNOPSIS
Windows PowerShell 7.x Gitee 镜像入口，负责同步和只读核验。
.DESCRIPTION
使用 -Action Sync|Verify，两者都必须显式指定三段 -Version。
Sync 读取本机不可变归档并通过 GitHub 附件摘要校验后才写入 Gitee，持有与 Publish 相同的独占锁。
Verify 只读核对 Gitee 与 GitHub/归档，不取锁、不修改远端。
.EXAMPLE
pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Sync -Version 2.2.6
.EXAMPLE
pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Verify -Version 2.2.6
#>
<# 用途：调度 Gitee 镜像工具｜风险：Sync 会强制推送分支和标签并替换 Gitee Release 附件 #>
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$operationLock = $null
$oldLocation = Get-Location # 记住当前目录，finally 块会恢复
$exitCode = 3  # 默认失败

try {
    # 1、环境校验
    if ($PSVersionTable.PSVersion.Major -ne 7 -or $PSVersionTable.Platform -ne 'Win32NT') {
        throw '仅支持 Windows 上 PowerShell 7.x。安装：winget install --id Microsoft.PowerShell --source winget，然后重开终端。'
    }
    $hostPath = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
    if ([IO.Path]::GetFileName($hostPath) -ine 'pwsh.exe') { throw '请使用 Windows PowerShell 7.x 的 pwsh.exe 运行此入口。' }

    # 2、解析参数
    $options = @{}
    for ($i = 0; $i -lt $args.Count; $i++) {
        $name = [string]$args[$i]
        if ($name -notin @('-Action','-Version')) { throw "未知参数：$name" }
        $key = $name.Substring(1)
        if ($options.ContainsKey($key)) { throw "重复参数：$name" }
        $i++
        if ($i -ge $args.Count -or ([string]$args[$i]).StartsWith('-')) { throw "$name 缺少值。" }
        $options[$key] = [string]$args[$i]
    }

    $action = $options.Action
    if ($action -notin @('Sync','Verify')) { throw '必须指定 -Action Sync|Verify。使用 Get-Help scripts/mirror-gitee.ps1 查看帮助。' }
    if ($options.Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Sync、Verify 必须显式指定三段 -Version。' }
    $version = $options.Version

    # 3、导入模块并执行
    Set-Location -LiteralPath $root
    Import-Module (Join-Path $PSScriptRoot 'lib/ReleaseCommon.psm1') -DisableNameChecking
    Import-Module (Join-Path $PSScriptRoot 'lib/ReleaseArtifacts.psm1') -DisableNameChecking
    Import-Module (Join-Path $PSScriptRoot 'lib/ReleaseGitee.psm1') -DisableNameChecking
    if ($action -eq 'Sync') {
        $operationLock = Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $root)
        Invoke-ReleaseGiteeSync -RepositoryRoot $root -Version $version
    }
    else {
        Invoke-ReleaseGiteeVerify -RepositoryRoot $root -Version $version
    }
    $exitCode = 0
}
catch {
    $exitCode = 3
    if ($_.Exception.Data.Contains('ExitCode')) { $exitCode = [int]$_.Exception.Data['ExitCode'] }
    $message = $_.Exception.Message
    if (Get-Command Protect-ReleaseText -ErrorAction SilentlyContinue) { $message = Protect-ReleaseText $message }   # 模块导入失败时保留原始错误
    Write-Host "失败：$message"
}
finally {
    if ($operationLock) { $operationLock.Dispose() } # 释放操作锁
    Set-Location -LiteralPath $oldLocation.Path  # CD到原始目录
}
exit $exitCode
