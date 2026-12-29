Import-Module (Join-Path $PSScriptRoot 'ReleaseCommon.psm1') -DisableNameChecking
Import-Module (Join-Path $PSScriptRoot 'ReleaseArtifacts.psm1') -DisableNameChecking

function Invoke-ReleaseVerify {
    <#
    .SYNOPSIS
    只读核验指定版本在本地归档和 GitHub 的发布状态。

    .DESCRIPTION
    校验本地不可变归档，读取 GitHub main 与目标标签，
    然后逐项比较归档提交、GitHub 标签提交、Release 标签、标题、
    草稿状态、预发布状态以及附件名称、大小和 SHA-256，
    收集所有差异后一次性报告。
    不读取 Gitee 配置，不访问 Gitee，不 fetch，不改引用或远端，不创建归档或锁。

    .PARAMETER RepositoryRoot
    仓库根目录，不依赖调用者当前目录。

    .PARAMETER Version
    显式指定的三段数字版本，可以是历史版本；不要求等于当前 HEAD。

    .OUTPUTS
    无。全部一致时通过 Write-Host 报告成功。

    .NOTES
    只读。本地 HEAD、分支和标签仅作诊断输出，不参与通过或失败判定。
    退出码：1 表示发现内容差异，2 表示网络或传输失败，
    3 表示归档、配置或执行失败。
    调用前位置和 GIT_TERMINAL_PROMPT 在 finally 中恢复。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$RepositoryRoot, [Parameter(Mandatory)][string]$Version)
    <# 用途：只读核验 GitHub 发布并临时切换位置和提示环境｜风险：读取网络及本地归档，不写远端或本地文件 #>
    $ErrorActionPreference = 'Stop'
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { Stop-ReleaseOperation -Message '核验必须显式指定三段数字版本。' }
    $location = Get-Location
    $prompt = $env:GIT_TERMINAL_PROMPT
    try {
        Set-Location -LiteralPath $RepositoryRoot
        $env:GIT_TERMINAL_PROMPT = '0'
        Set-ReleaseStage -Name "核验版本 $Version"
        foreach ($tool in @('git', 'gh')) {
            if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { Stop-ReleaseOperation -Message "找不到 $tool，请安装所需工具。" }
        }
        $tag = "v$Version"
        $branch = 'main'
        Write-Host '本地状态仅作诊断，不要求 HEAD 或本地标签与被核验历史版本相同。'
        foreach ($arguments in @(@('rev-parse', '--abbrev-ref', 'HEAD'), @('rev-parse', 'HEAD'), @('status', '--porcelain'), @('rev-parse', '--verify', "refs/tags/$tag^{commit}"))) {
            $diagnostic = Invoke-ReleaseNative -File 'git' -ArgumentList $arguments
            if ($diagnostic.Code -eq 0) { Write-Host "$($arguments -join ' ')：$($diagnostic.Output.Trim())" }
            else { Write-Host "$($arguments -join ' ')：无法取得本地诊断信息。" }
        }
        try {
            $archive = Get-VerifiedReleaseArchive -ArchiveRoot (Get-ReleaseArchiveRoot -RepositoryRoot $RepositoryRoot) -Version $Version
            if ($null -eq $archive) { throw '缺少指定版本不可变归档。' }
        }
        catch { Stop-ReleaseOperation -Message "版本归档校验失败：$($_.Exception.Message)" -Code 3 }
        $githubRefs = Invoke-ReleaseNative -File 'git' -ArgumentList @('ls-remote', 'origin', "refs/heads/$branch", "refs/tags/$tag", "refs/tags/$tag^{}")
        if ($githubRefs.Code -ne 0) { Stop-ReleaseOperation -Message '无法读取 GitHub 引用。' -Code 2 }
        $githubRelease = Get-ReleaseGitHubRelease -Tag $tag
        $problems = [Collections.Generic.List[string]]::new()
        $branchSha = Get-ReleaseRemoteRef $githubRefs.Output "refs/heads/$branch"
        $tagCommit = Get-ReleaseRemoteRef $githubRefs.Output "refs/tags/$tag"
        Write-Host "refs/heads/$branch GitHub=$branchSha"
        Write-Host "refs/tags/$tag GitHub=$tagCommit"
        if (-not $branchSha) { $problems.Add("GitHub 缺少分支 $branch。") }
        if (-not $tagCommit) { $problems.Add("GitHub 缺少标签 $tag。") }
        elseif ($archive.SourceCommit -ine $tagCommit) { $problems.Add('归档提交与 GitHub 标签不同。') }
        if ($null -eq $githubRelease) { $problems.Add("GitHub 缺少 Release $tag。") }
        else {
            if ([string]$githubRelease.tag_name -cne $tag) { $problems.Add('GitHub Release 标签与指定版本不同。') }
            if (ConvertTo-ReleaseFlag $githubRelease.draft) { $problems.Add('GitHub Release 仍是草稿。') }
            try {
                Assert-ReleaseAssetsMatchArchive -Archive $archive -RemoteAssets @($githubRelease.assets) -RemoteName "GitHub Release $tag" -RequireDigest
                Write-Host '本地归档及 GitHub SHA-256 校验通过。'
            }
            catch { $problems.Add("GitHub 附件与归档不同：$($_.Exception.Message)") }
        }
        foreach ($problem in $problems) { Write-Host "[差异] $problem" }
        if ($problems.Count -gt 0) { Stop-ReleaseOperation -Message "核验发现 $($problems.Count) 处差异。" -Code 1 }
        Write-Host "版本 $Version 的归档与 GitHub 发布核验通过；未验证本地开发状态一致性。"
    }
    finally {
        if ($null -eq $prompt) { Remove-Item Env:GIT_TERMINAL_PROMPT -ErrorAction SilentlyContinue } else { $env:GIT_TERMINAL_PROMPT = $prompt }
        Set-Location -LiteralPath $location.Path
    }
}

Export-ModuleMember -Function Invoke-ReleaseVerify
