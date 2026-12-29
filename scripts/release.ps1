<#
.SYNOPSIS
Windows PowerShell 7.x 发布入口，负责 GitHub 预检、发布和只读核验。
.DESCRIPTION
使用 -Action Preflight|Publish|Verify。Verify 必须显式指定三段 -Version。
-ResetTag 仅供 Publish。Preflight、Verify 只读；Publish 持有独占操作锁并在 finally 释放。
本入口不读取 Gitee 配置也不自动镜像；发布成功后输出独立的 Gitee 镜像命令。
.EXAMPLE
pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Preflight
.EXAMPLE
pwsh -NoLogo -NoProfile -File scripts/release.ps1 -Action Verify -Version 2.2.6
#>
<# 用途：调度 GitHub 发布工具｜风险：Publish 会构建、封存归档、修改本地标签并写入 GitHub 远端 #>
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

    # 2、导入公共模块与解析参数
    Import-Module (Join-Path $PSScriptRoot 'lib/ReleaseCommon.psm1') -DisableNameChecking

    $options = @{}
    for ($i = 0; $i -lt $args.Count; $i++) {
        $name = [string]$args[$i]
        if ($name -notin @('-Action','-Version','-ResetTag')) { throw "未知参数：$name" }
        $key = $name.Substring(1)
        if ($options.ContainsKey($key)) { throw "重复参数：$name" }
        if ($name -eq '-ResetTag') { $options[$key] = $true }
        else {
            $i++
            if ($i -ge $args.Count -or ([string]$args[$i]).StartsWith('-')) { throw "$name 缺少值。" }
            $options[$key] = [string]$args[$i]
        }
    }

    $action = $options.Action
    if ($action -notin @('Preflight','Publish','Verify')) { throw '必须指定 -Action Preflight|Publish|Verify。使用 Get-Help scripts/release.ps1 查看帮助。' }
    if ($action -eq 'Verify') {
        if ($options.Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Verify 必须显式指定三段 -Version。' }
    }
    elseif ($options.ContainsKey('Version')) { throw 'Preflight、Publish 不接受 -Version。' }
    if ($options.ResetTag -and $action -ne 'Publish') { throw '-ResetTag 仅用于 Publish。' }

    Set-Location -LiteralPath $root
    $version = if ($action -in @('Preflight','Publish')) { Get-ReleaseVersion $root } else { $options.Version }

    # 3、预检与发布
    if ($action -in @('Preflight','Publish')) {
        Import-Module (Join-Path $PSScriptRoot 'lib/ReleaseArtifacts.psm1') -DisableNameChecking
        Import-Module (Join-Path $PSScriptRoot 'lib/ReleasePublish.psm1') -DisableNameChecking
        $preflight = Invoke-ReleasePreflight -RepositoryRoot $root -ResetTag:([bool]$options.ResetTag)
        if ($action -eq 'Publish') {
            $operationLock = Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $root)
            Invoke-ReleasePublish -RepositoryRoot $root -ResetTag:([bool]$options.ResetTag) -ExpectedVersion $version -ExpectedHead $preflight.Head
            Write-Host "GitHub 已发布 $version。下一步镜像：pwsh -NoLogo -NoProfile -File scripts/mirror-gitee.ps1 -Action Sync -Version $version"
        }
    }

    # 4、只读核验
    else {
        Import-Module (Join-Path $PSScriptRoot 'lib/ReleaseArtifacts.psm1') -DisableNameChecking
        Import-Module (Join-Path $PSScriptRoot 'lib/ReleaseVerify.psm1') -DisableNameChecking
        Invoke-ReleaseVerify -RepositoryRoot $root -Version $version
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
