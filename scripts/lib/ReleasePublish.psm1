Import-Module (Join-Path $PSScriptRoot 'ReleaseCommon.psm1') -DisableNameChecking -ErrorAction Stop
Import-Module (Join-Path $PSScriptRoot 'ReleaseArtifacts.psm1') -DisableNameChecking -ErrorAction Stop

function Invoke-PublishCommand {
    <#
    .SYNOPSIS
    执行发布所需的外部命令，失败时终止发布。

    .DESCRIPTION
    调用 Invoke-ReleaseNative 并检查退出码；成功时只返回合并输出文本，
    失败时通过 Stop-ReleaseOperation 抛出包含脱敏输出的异常。
    默认失败退出码为 3，传输类命令可传 2。

    .PARAMETER File
    可执行文件名或路径。

    .PARAMETER ArgumentList
    参数数组，每项作为独立参数传入。

    .PARAMETER Code
    失败时使用的进程退出码，默认 3。

    .OUTPUTS
    System.String：命令合并后的输出文本，已脱敏。

    .NOTES
    不获取锁，不管理临时文件，副作用完全由被调命令决定。
    写命令只能由已持有操作锁的发布流程调用。
    #>
    param([string]$File, [string[]]$ArgumentList, [int]$Code = 3)
    <# 用途：统一执行发布命令｜风险：外部命令可能写入本机或远端，由上层确保已持有锁。 #>
    $result = Invoke-ReleaseNative -File $File -ArgumentList $ArgumentList
    if ($result.Code -ne 0) {
        Stop-ReleaseOperation -Message "命令 $File 失败，退出码 $($result.Code)：$($result.Output)" -Code $Code
    }
    return ($result.Output -join "`n")
}

function Get-PublishBuildTools {
    <#
    .SYNOPSIS
    检查安装工程版本并定位构建工具。

    .DESCRIPTION
    读取 installer\db-to-excel.aip 的 CreateVersion 与 ProductVersion，
    要求 CreateVersion 存在、ProductVersion 可识别且不高于程序集版本；
    然后在 Program Files 下定位对应版本的 Advanced Installer，
    在 Program Files (x86) 下通过 vswhere 定位 MSBuild。
    仅在缺少有效归档、确实需要重新构建时调用。

    .PARAMETER RepositoryRoot
    仓库根目录，安装工程相对它定位。

    .PARAMETER Version
    本次发布的三段版本号，用于比较安装工程版本。

    .OUTPUTS
    PSCustomObject，包含 Project（aip 路径）、Installer（已加载的 XML）、
    ProductVersion、AdvancedInstaller 和 MSBuild。

    .NOTES
    只读。不修改安装工程，不检查尚未构建的输出，也不启动安装器。
    任一步定位失败都通过 Stop-ReleaseOperation 终止。
    #>
    param([string]$RepositoryRoot, [string]$Version)
    $project = Join-Path $RepositoryRoot 'installer\db-to-excel.aip'
    $installer = [xml]::new()
    $installer.Load($project)
    $createVersion = $installer.DocumentElement.GetAttribute('CreateVersion')
    if ($createVersion -notmatch '^\d+(\.\d+){1,3}$') {
        Stop-ReleaseOperation -Message '安装工程缺少有效的 CreateVersion。'
    }
    $row = $installer.SelectSingleNode("//COMPONENT[@cid='caphyon.advinst.msicomp.MsiPropsComponent']/ROW[@Property='ProductVersion']")
    if ($null -eq $row) { Stop-ReleaseOperation -Message '安装工程里找不到 ProductVersion。' }
    $productVersion = $row.GetAttribute('Value')
    if ($productVersion -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {
        Stop-ReleaseOperation -Message "安装工程 ProductVersion 无法识别：$productVersion。"
    }
    if ([version]$productVersion -gt [version]$Version) {
        Stop-ReleaseOperation -Message "安装工程版本 $productVersion 高于程序集版本 $Version。"
    }
    $advancedInstaller = $null
    foreach ($base in @(${env:ProgramFiles(x86)}, $env:ProgramFiles)) {
        if ([string]::IsNullOrWhiteSpace($base)) { continue }
        $candidate = Join-Path $base "Caphyon\Advanced Installer $createVersion\bin\x86\AdvancedInstaller.com"
        if (Test-Path -LiteralPath $candidate -PathType Leaf) { $advancedInstaller = $candidate; break }
    }
    if ($null -eq $advancedInstaller) {
        Stop-ReleaseOperation -Message "找不到安装工程要求的 Advanced Installer $createVersion。"
    }
    if ([string]::IsNullOrWhiteSpace(${env:ProgramFiles(x86)})) {
        Stop-ReleaseOperation -Message '无法定位 vswhere。'
    }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        Stop-ReleaseOperation -Message '找不到 vswhere，无法定位 MSBuild。'
    }
    $listing = Invoke-PublishCommand -File $vswhere -ArgumentList @('-latest', '-requires', 'Microsoft.Component.MSBuild', '-find', 'MSBuild\**\Bin\MSBuild.exe')
    $msbuild = @($listing -split '\r?\n' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) | Select-Object -First 1
    if (-not $msbuild -or -not (Test-Path -LiteralPath $msbuild -PathType Leaf)) {
        Stop-ReleaseOperation -Message '找不到 MSBuild。'
    }
    return [pscustomobject]@{ Project = $project; Installer = $installer; ProductVersion = $productVersion; AdvancedInstaller = $advancedInstaller; MSBuild = $msbuild }
}

function Invoke-ReleasePreflight {
    <#
    .SYNOPSIS
    执行发布前的只读预检，返回发布上下文。

    .DESCRIPTION
    检查工具依赖；读取程序集版本并校验标签规则；要求工作区干净且位于 main；
    读取 GitHub 认证、远端分支与标签、Release；校验本机归档与远端附件；
    最后判定标签动作，并在缺少归档时定位构建工具。
    不读取 Gitee 配置，不要求 curl.exe；镜像由独立入口执行。
    不获取锁，不 fetch，不创建目录、日志或归档，不启动安装器，
    也不修改本地标签或任何远端。

    .PARAMETER RepositoryRoot
    仓库根目录，不依赖调用者当前位置。

    .PARAMETER ResetTag
    允许把“本地标签需修复”记为可执行，而不是直接失败。
    本函数只做判定，绝不删除或移动标签。

    .OUTPUTS
    PSCustomObject，包含 Version、Head、Tag、TagAction、ArchiveRoot、Archive、
    Release 和 BuildTools。TagAction 取值：
    create - 需要新建注解标签；
    reuse  - 本地标签已指向当前提交且是注解标签；
    repair - 本地标签需修复，且仅在 ResetTag 下允许。

    .NOTES
    只读。会临时切换到 RepositoryRoot 以便 gh 解析仓库，并在 finally 中恢复。
    正式发布必须在持有操作锁后再调用一次，不能复用锁外的结果。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$RepositoryRoot, [switch]$ResetTag)
    <# 用途：在仓库上下文执行只读预检｜风险：临时改变进程当前位置，finally 恢复，不产生持久写入。 #>
    $ErrorActionPreference = 'Stop'
    Push-Location -LiteralPath $RepositoryRoot
    try {
        Set-ReleaseStage -Name '只读发布预检' | Out-Null
        foreach ($tool in @('git', 'gh')) {
            if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) {
                Stop-ReleaseOperation -Message "找不到 $tool，请安装并完成必要登录。"
            }
        }
        $version = Get-ReleaseVersion -RepositoryRoot $RepositoryRoot
        $tag = "v$version"
        $dirty = Invoke-PublishCommand -File git -ArgumentList @('status', '--porcelain')
        if (-not [string]::IsNullOrWhiteSpace($dirty)) {
            Stop-ReleaseOperation -Message '工作区有未提交的改动。先提交当前版本，再发布。'
        }
        $branch = (Invoke-PublishCommand -File git -ArgumentList @('rev-parse', '--abbrev-ref', 'HEAD')).Trim()
        if ($branch -ne 'main') { Stop-ReleaseOperation -Message "请在 main 上发布，当前分支是 $branch。" }
        $head = (Invoke-PublishCommand -File git -ArgumentList @('rev-parse', 'HEAD')).Trim()
        $null = Invoke-PublishCommand -File gh -ArgumentList @('auth', 'status') -Code 2
        $remoteMain = Invoke-PublishCommand -File git -ArgumentList @('ls-remote', 'origin', 'refs/heads/main') -Code 2
        if (($remoteMain -split '\s+')[0] -ne $head) {
            Write-Host "提示：GitHub main 与本地 HEAD $head 不同，正式发布会推送本地提交。"
        }
        $remoteTags = Invoke-PublishCommand -File git -ArgumentList @('ls-remote', '--tags', 'origin', "refs/tags/$tag", "refs/tags/$tag^{}") -Code 2
        $remoteExists = -not [string]::IsNullOrWhiteSpace($remoteTags)
        # 公共接口只有 HTTP 404 返回空；认证、网络及解析失败必须传播，不能视为未发布。
        $release = Get-ReleaseGitHubRelease -Tag $tag
        $archiveRoot = Get-ReleaseArchiveRoot -RepositoryRoot $RepositoryRoot
        $archive = Get-VerifiedReleaseArchive -ArchiveRoot $archiveRoot -Version $version -ExpectedCommit $head
        if ($null -eq $archive -and ($remoteExists -or $null -ne $release)) {
            Stop-ReleaseOperation -Message "GitHub 已有标签或 Release $tag，但本机缺少原始版本归档；拒绝重建已发布版本。"
        }
        if ($null -ne $archive) {
            $packages = @($archive.Files | Where-Object { [IO.Path]::GetExtension($_.Name) -ieq '.exe' })
            if ($packages.Count -ne 1) { Stop-ReleaseOperation -Message '版本归档必须恰有一个 EXE 安装包。' }
            if ($null -ne $release) {
                Assert-ReleaseAssetsMatchArchive -Archive $archive -RemoteAssets @($release.assets) -RemoteName "GitHub Release $tag" -RequireDigest -AllowMissing | Out-Null
            }
        }
        $local = Invoke-ReleaseNative -File git -ArgumentList @('show-ref', '--verify', '--quiet', "refs/tags/$tag")
        if ($local.Code -notin @(0, 1)) { Stop-ReleaseOperation -Message '无法检查本地标签。' }
        $tagAction = 'create'
        if ($local.Code -eq 0) {
            $tagged = (Invoke-PublishCommand -File git -ArgumentList @('rev-parse', "$tag^{commit}")).Trim()
            $type = (Invoke-PublishCommand -File git -ArgumentList @('cat-file', '-t', "refs/tags/$tag")).Trim()
            if ($tagged -eq $head -and $type -eq 'tag') { $tagAction = 'reuse' }
            else {
                if ($remoteExists -or $null -ne $release) {
                    Stop-ReleaseOperation -Message "标签 $tag 已发布，不能移动或重建；请改版本号。"
                }
                if (-not $ResetTag) {
                    Stop-ReleaseOperation -Message "本地标签 $tag 未指向当前提交或不是注解标签。确认后使用 Publish -ResetTag 修复；预检不会删除标签。"
                }
                $tagAction = 'repair'
            }
        }
        elseif ($remoteExists -or $null -ne $release) {
            Stop-ReleaseOperation -Message "远端已有 $tag，但本地没有标签。先手动 fetch 标签再发布。"
        }
        if ($remoteExists) {
            $localObject = (Invoke-PublishCommand -File git -ArgumentList @('rev-parse', "refs/tags/$tag")).Trim()
            $remoteObject = @($remoteTags -split '\r?\n' | Where-Object { ($_ -split '\s+')[1] -eq "refs/tags/$tag" })
            if ($remoteObject.Count -ne 1 -or ($remoteObject[0] -split '\s+')[0] -ne $localObject) {
                Stop-ReleaseOperation -Message "远端标签 $tag 与本地标签对象不同，禁止覆盖已发布标签。"
            }
        }
        $buildTools = $null
        if ($null -eq $archive) { $buildTools = Get-PublishBuildTools -RepositoryRoot $RepositoryRoot -Version $version }
        Write-Host "预检通过：版本 $version，提交 $head，标签操作 $tagAction。"
        return [pscustomobject]@{ Version = $version; Head = $head; Tag = $tag; TagAction = $tagAction; ArchiveRoot = $archiveRoot; Archive = $archive; Release = $release; BuildTools = $buildTools }
    }
    finally { Pop-Location }
}

function Invoke-ReleasePublish {
    <#
    .SYNOPSIS
    在调用者持有的操作锁内构建、封存并发布到 GitHub。

    .DESCRIPTION
    先重新执行只读预检，并核对 ExpectedVersion 与 ExpectedHead 未变化；
    缺少归档时构建解决方案、校验安装工程文件表、生成安装包并封存归档；
    然后按 TagAction 创建或修复标签，用提交标题生成 Release 说明，
    推送 main 与标签，创建 Release 或为已有 Release 补齐附件。
    镜像不在此函数内执行，由独立入口在发布成功后人工触发。

    .PARAMETER RepositoryRoot
    仓库根目录。

    .PARAMETER ResetTag
    允许在锁内修复确认从未发布的本地遗留标签。

    .PARAMETER ExpectedVersion
    入口已绑定的版本；锁内预检结果不一致时拒绝写入。

    .PARAMETER ExpectedHead
    锁外预检已绑定的提交；锁内预检结果不一致时拒绝写入。

    .OUTPUTS
    无。成功通过 Write-Host 报告发布结果。

    .NOTES
    调用者必须先完成锁外预检并获取独占操作锁；本函数不获取或释放锁，
    也不调用镜像。会修改安装工程版本、构建输出、本地标签和 GitHub，
    不覆盖已有归档或已发布标签。临时说明文件、当前位置和
    GIT_TERMINAL_PROMPT 在 finally 中恢复。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$RepositoryRoot, [switch]$ResetTag, [string]$ExpectedVersion, [string]$ExpectedHead)
    <# 用途：在操作锁内发布不可变制品｜风险：构建会改安装工程和输出，推送及 Release 写入不能整体回滚。 #>
    $ErrorActionPreference = 'Stop'
    $context = Invoke-ReleasePreflight -RepositoryRoot $RepositoryRoot -ResetTag:$ResetTag
    if (($ExpectedVersion -and $context.Version -ne $ExpectedVersion) -or ($ExpectedHead -and $context.Head -ne $ExpectedHead)) {
        Stop-ReleaseOperation -Message '预检后版本或 HEAD 已变化，拒绝发布。'
    }
    $version = $context.Version
    $tag = $context.Tag
    $archive = $context.Archive
    $notesFile = $null
    $previousPrompt = $env:GIT_TERMINAL_PROMPT
    Push-Location -LiteralPath $RepositoryRoot
    try {
        $env:GIT_TERMINAL_PROMPT = '0'
        if ($null -eq $archive) {
            $tools = $context.BuildTools
            Set-ReleaseStage -Name '构建 Release' | Out-Null
            $null = Invoke-PublishCommand -File $tools.MSBuild -ArgumentList @((Join-Path $RepositoryRoot 'DB2Sheet.csproj'), '/t:Build', '/p:Configuration=Release', '/v:minimal', '/nologo')
            # 文件表和 SQLite 只能在实际构建后检查，不能阻止干净仓库的只读预检。
            $tools.Installer.Load($tools.Project)
            $installerDirectory = Split-Path $tools.Project
            foreach ($row in $tools.Installer.SelectNodes('//ROW[@SourcePath]')) {
                $source = $row.GetAttribute('SourcePath')
                if ($source -notlike '..\bin\Release\*') { continue }
                $full = [IO.Path]::GetFullPath((Join-Path $installerDirectory $source))
                if (-not (Test-Path -LiteralPath $full -PathType Leaf)) {
                    Stop-ReleaseOperation -Message "安装工程引用的文件不在 Release 输出里：$full"
                }
            }
            $sqlite = Join-Path $RepositoryRoot 'bin\Release\x64\SQLite.Interop.dll'
            if (-not (Test-Path -LiteralPath $sqlite -PathType Leaf)) {
                Stop-ReleaseOperation -Message 'Release 构建没有产出 x64\SQLite.Interop.dll。'
            }
            if ($tools.Installer.OuterXml -notmatch 'SQLite\.Interop\.dll') {
                Stop-ReleaseOperation -Message '安装工程文件表未引用 bin\Release\x64\SQLite.Interop.dll；请手动补入，脚本不会修改文件表。'
            }
            if ([version]$tools.ProductVersion -lt [version]$version) {
                $null = Invoke-PublishCommand -File $tools.AdvancedInstaller -ArgumentList @('/edit', $tools.Project, '/SetVersion', $version)
            }
            Set-ReleaseStage -Name '生成安装包' | Out-Null
            $buildStarted = Get-Date
            $null = Invoke-PublishCommand -File $tools.AdvancedInstaller -ArgumentList @('/rebuild', $tools.Project, '-buildslist', 'DefaultBuild')
            $setupDirectory = Join-Path $RepositoryRoot 'installer\Setup Files'
            $package = Get-ChildItem -LiteralPath $setupDirectory -Filter '*.exe' -File |
                Where-Object { $_.LastWriteTime -ge $buildStarted.AddMinutes(-1) } |
                Sort-Object LastWriteTime -Descending | Select-Object -First 1
            if ($null -eq $package) { Stop-ReleaseOperation -Message "没有新生成的 EXE 安装包：$setupDirectory。" }
            $packageVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($package.FullName).ProductVersion
            if ($packageVersion -notmatch '^\d+\.\d+\.\d+(\.0+)?$' -or
                [version](($packageVersion.Split('.')[0..2]) -join '.') -ne [version]$version) {
                Stop-ReleaseOperation -Message "安装包 ProductVersion '$packageVersion' 与发布版本 $version 不一致。"
            }
            Set-ReleaseStage -Name '封存版本制品' | Out-Null
            $archive = New-ReleaseArtifactArchive -ArchiveRoot $context.ArchiveRoot -Version $version -Commit $context.Head -SourceFiles @($package.FullName)
        }
        $packages = @($archive.Files | Where-Object { [IO.Path]::GetExtension($_.Name) -ieq '.exe' })
        if ($packages.Count -ne 1) { Stop-ReleaseOperation -Message '版本归档必须恰有一个 EXE 安装包。' }
        $package = Get-Item -LiteralPath $packages[0].Path
        # 再读远端，避免构建期间 Release 变化后继续推送或修复标签。
        $release = Get-ReleaseGitHubRelease -Tag $tag
        if ($null -ne $release) {
            Assert-ReleaseAssetsMatchArchive -Archive $archive -RemoteAssets @($release.assets) -RemoteName "GitHub Release $tag" -RequireDigest -AllowMissing | Out-Null
        }
        if ($context.TagAction -eq 'repair') {
            $remote = Invoke-PublishCommand -File git -ArgumentList @('ls-remote', '--tags', 'origin', "refs/tags/$tag") -Code 2
            if (-not [string]::IsNullOrWhiteSpace($remote) -or $null -ne $release) {
                Stop-ReleaseOperation -Message "标签 $tag 已发布，禁止修复。"
            }
            $null = Invoke-PublishCommand -File git -ArgumentList @('tag', '-d', $tag)
        }
        if ($context.TagAction -ne 'reuse') {
            $null = Invoke-PublishCommand -File git -ArgumentList @('tag', '-a', $tag, $context.Head, '-m', $version)
        }
        $previous = $null
        $tags = Invoke-PublishCommand -File git -ArgumentList @('tag', '-l', 'v*')
        foreach ($name in ($tags -split '\r?\n')) {
            if ($name -notmatch '^v(\d+\.\d+\.\d+)$') { continue }
            $candidate = [version]$Matches[1]
            if ($candidate -lt [version]$version -and ($null -eq $previous -or $candidate -gt $previous)) { $previous = $candidate }
        }
        $logArguments = @('-c', 'i18n.logOutputEncoding=utf-8', 'log', '--format=%s')
        if ($null -ne $previous) { $logArguments += "v$previous..$($context.Head)" }
        else { $logArguments += $context.Head }
        $subjects = Invoke-PublishCommand -File git -ArgumentList $logArguments
        $notes = [Text.StringBuilder]::new()
        [void]$notes.AppendLine('## 变更')
        [void]$notes.AppendLine()
        foreach ($subject in ($subjects -split '\r?\n')) {
            if (-not [string]::IsNullOrWhiteSpace($subject)) { [void]$notes.AppendLine("- $($subject.Trim())") }
        }
        $notesFile = Join-Path ([IO.Path]::GetTempPath()) ("db2sheet-release-$version-" + [guid]::NewGuid().ToString('N') + '.md')
        [IO.File]::WriteAllText($notesFile, $notes.ToString().TrimEnd(), [Text.UTF8Encoding]::new($false))
        Set-ReleaseStage -Name '推送分支与标签' | Out-Null
        $null = Invoke-PublishCommand -File git -ArgumentList @('-c', 'http.lowSpeedLimit=1000', '-c', 'http.lowSpeedTime=30', 'push', 'origin', "$($context.Head):refs/heads/main") -Code 2
        $null = Invoke-PublishCommand -File git -ArgumentList @('-c', 'http.lowSpeedLimit=1000', '-c', 'http.lowSpeedTime=30', 'push', 'origin', "refs/tags/$tag") -Code 2
        Set-ReleaseStage -Name '创建或补齐 GitHub Release' | Out-Null
        if ($null -ne $release) {
            $null = Invoke-PublishCommand -File gh -ArgumentList @('release', 'edit', $tag, '--title', $version, '--notes-file', $notesFile) -Code 2
            foreach ($file in $archive.Files) {
                $existing = @($release.assets | Where-Object { $_.name -eq $file.Name })
                if ($existing.Count -eq 0) {
                    $null = Invoke-PublishCommand -File gh -ArgumentList @('release', 'upload', $tag, $file.Path) -Code 2
                }
            }
        }
        else {
            $arguments = @('release', 'create', $tag, '--verify-tag', '--title', $version, '--notes-file', $notesFile, '--target', 'main')
            $arguments += @($archive.Files | ForEach-Object { $_.Path })
            $null = Invoke-PublishCommand -File gh -ArgumentList $arguments -Code 2
        }
        Write-Host "GitHub 已发布 $version：$($package.FullName)"
    }
    finally {
        if ($notesFile -and (Test-Path -LiteralPath $notesFile)) {
            # 只清理本次唯一临时文件，清理失败不遮蔽发布异常。
            Remove-Item -LiteralPath $notesFile -Force -ErrorAction SilentlyContinue
        }
        if ($null -eq $previousPrompt) { Remove-Item Env:GIT_TERMINAL_PROMPT -ErrorAction SilentlyContinue }
        else { $env:GIT_TERMINAL_PROMPT = $previousPrompt }
        Pop-Location
    }
}

Export-ModuleMember -Function Invoke-ReleasePreflight, Invoke-ReleasePublish
