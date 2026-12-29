Import-Module (Join-Path $PSScriptRoot 'ReleaseCommon.psm1') -DisableNameChecking
Import-Module (Join-Path $PSScriptRoot 'ReleaseArtifacts.psm1') -DisableNameChecking

function Invoke-GiteeRequest {
    <#
    .SYNOPSIS
    调用一次 Gitee API，传输失败时重试一次。

    .DESCRIPTION
    使用 curl 请求 Context.Api + Path，HTTP 状态码由 -w 输出，响应体写入唯一临时文件。
    连接失败、HTTP 000、408、429 和 5xx 视为可重试，第二次仍失败则按退出码 2 终止。
    2xx 且响应体非空时解析为 JSON；其他情况返回的 Value 为 $null。
    同步写请求和只读核验请求共用该实现，统一 curl 参数、临时文件和重试规则。

    .PARAMETER Context
    Gitee 上下文，包含 Api、Token 和 TokenArguments。

    .PARAMETER Method
    HTTP 方法，GET 和 DELETE 会自动附加 -G。

    .PARAMETER Path
    相对于 Context.Api 的接口路径。

    .PARAMETER Arguments
    额外 curl 参数，例如令牌、--data-urlencode 或 -F 表单。

    .PARAMETER MaxTime
    单次请求的最长秒数，默认 180；大文件上传会显式传入更长值。

    .OUTPUTS
    PSCustomObject：Status 为三位状态码字符串，Value 为解析后的 JSON 或 $null。

    .NOTES
    写请求没有事务性，重试可能重复提交。调用者必须持有操作锁或确认只读。
    响应原文不进入日志或异常，避免服务端回显凭据。
    #>
    param($Context, [string]$Method, [string]$Path, [string[]]$Arguments, [int]$MaxTime = 180)
    <# 用途：读取或修改 Gitee 资源并清理临时响应｜风险：写请求重试可能重复提交，远端修改不可回滚 #>
    $temporary = Join-Path ([IO.Path]::GetTempPath()) ('release-gitee-' + [guid]::NewGuid().ToString('N') + '.json')
    try {
        for ($attempt = 1; $attempt -le 2; $attempt++) {
            $curlArguments = @('-sS', '--connect-timeout', '20', '--max-time', "$MaxTime", '-o', $temporary, '-w', '%{http_code}', '-X', $Method)
            if ($Method -in @('GET', 'DELETE')) { $curlArguments += '-G' }
            $result = Invoke-ReleaseNative -File 'curl.exe' -ArgumentList ($curlArguments + $Arguments + @("$($Context.Api)$Path"))
            $status = $result.Output.Trim()
            if ($result.Code -eq 0 -and $status -match '^\d{3}$' -and $status -notin @('000', '408', '429', '500', '502', '503', '504')) { break }
            if ($attempt -eq 2) { Stop-ReleaseOperation -Message 'Gitee 接口传输失败，单请求重试已用尽。' -Code 2 }
            Start-Sleep -Seconds 5
        }
        $body = if (Test-Path -LiteralPath $temporary) { [IO.File]::ReadAllText($temporary) } else { '' }
        $value = $null
        if ($status -match '^2\d\d$' -and -not [string]::IsNullOrWhiteSpace($body)) {
            try { $value = ConvertFrom-Json -InputObject $body -NoEnumerate -ErrorAction Stop }
            catch { Stop-ReleaseOperation -Message 'Gitee 返回的 JSON 无法解析。' -Code 2 }
        }
        # 不向日志或异常透传原始 HTTP 响应，避免服务端回显凭据。
        return [pscustomobject]@{ Status = $status; Value = $value }
    }
    finally {
        # 清理失败不覆盖主操作的异常。
        Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue
    }
}

function Get-GiteeResource {
    <#
    .SYNOPSIS
    读取一个 Gitee API 资源。

    .DESCRIPTION
    通过 Invoke-GiteeRequest 发起 GET 请求。HTTP 404，或 200 但响应体为 JSON null，
    都视为资源不存在并返回 $null，其余非 2xx 状态按退出码 2 失败。
    Gitee 对不存在的 Release 返回 HTTP 200 和 JSON null，因此不能只看状态码。

    .PARAMETER Context
    Gitee 上下文，包含 Api、Token 和 TokenArguments。

    .PARAMETER Path
    相对于 Context.Api 的接口路径。

    .OUTPUTS
    反序列化后的对象或数组；资源不存在时为 $null。

    .NOTES
    只读。临时响应文件由 Invoke-GiteeRequest 清理，不输出响应原文。
    #>
    param($Context, [string]$Path)
    $response = Invoke-GiteeRequest -Context $Context -Method GET -Path $Path -Arguments $Context.TokenArguments
    if ($response.Status -eq '404') { return $null }
    if ($response.Status -notmatch '^2\d\d$') {
        Stop-ReleaseOperation -Message "查询 Gitee 资源失败，HTTP $($response.Status)。" -Code 2
    }
    if ($null -eq $response.Value) { return $null }
    return $response.Value
}

function Assert-GiteeStatus {
    <#
    .SYNOPSIS
    校验 Gitee 响应的 HTTP 状态。

    .DESCRIPTION
    状态码不在 Expected 中时，通过 Stop-ReleaseOperation 按退出码 2 失败，
    错误消息只包含操作名和状态码。

    .PARAMETER Response
    Invoke-GiteeRequest 的返回值。

    .PARAMETER Expected
    允许的状态码列表。

    .PARAMETER Operation
    用于错误消息的操作名，例如“上传 Gitee 附件”。

    .OUTPUTS
    无；状态不在允许列表时抛异常。

    .NOTES
    不读取 Response.Value，不会泄漏响应体。
    #>
    param($Response, [string[]]$Expected, [string]$Operation)
    if ($Response.Status -notin $Expected) {
        Stop-ReleaseOperation -Message "$Operation 失败，HTTP $($Response.Status)。" -Code 2
    }
}

function Get-GiteeTargetContext {
    <#
    .SYNOPSIS
    校验 Gitee 同步和核验共用的工具、配置、标签与分支。

    .DESCRIPTION
    检查 git、gh、curl.exe 依赖，读取四个必需配置键，
    校验版本标签符合 MIRROR_TAG_REGEX，并确认 MIRROR_BRANCH 是合法分支名。
    同步和核验共用该入口，避免两侧对配置和分支规则产生分歧。
    不切换目录，不读取或修改远端，也不获取操作锁。

    .PARAMETER RepositoryRoot
    仓库根目录，配置路径相对于它解析。

    .PARAMETER Version
    已由调用方校验过的三段数字版本。

    .OUTPUTS
    PSCustomObject：Config 为完整配置表，Tag 为 v<版本>，Branch 为 MIRROR_BRANCH。

    .NOTES
    只读配置和本地 git 引用格式；依赖调用方已切换到 RepositoryRoot 并设置
    GIT_TERMINAL_PROMPT。失败通过 Stop-ReleaseOperation 抛出。
    #>
    param([Parameter(Mandatory)][string]$RepositoryRoot, [Parameter(Mandatory)][string]$Version)
    foreach ($tool in @('git', 'gh', 'curl.exe')) {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { Stop-ReleaseOperation -Message "找不到 $tool，请安装所需工具。" }
    }
    $config = Get-ReleaseGiteeConfig -RepositoryRoot $RepositoryRoot -Keys @('GITEE_TOKEN', 'GITEE_REPO', 'MIRROR_BRANCH', 'MIRROR_TAG_REGEX')
    $tag = "v$Version"
    try { $matchesRule = [regex]::IsMatch($tag, $config.MIRROR_TAG_REGEX) }
    catch { Stop-ReleaseOperation -Message 'MIRROR_TAG_REGEX 不是合法正则。' }
    if (-not $matchesRule) { Stop-ReleaseOperation -Message '指定版本标签不符合 MIRROR_TAG_REGEX。' }
    $branch = $config.MIRROR_BRANCH
    $branchCheck = Invoke-ReleaseNative -File 'git' -ArgumentList @('check-ref-format', "refs/heads/$branch")
    if ($branchCheck.Code -ne 0) { Stop-ReleaseOperation -Message 'MIRROR_BRANCH 不是合法分支名。' }
    return [pscustomobject]@{ Config = $config; Tag = $tag; Branch = $branch }
}

function Test-GiteeReleaseMetadataEqual($Release, $Existing, [string]$Tag) {
    <#
    .SYNOPSIS
    判断 GitHub Release 与 Gitee Release 的元数据是否等价。

    .DESCRIPTION
    比较标签、标题、说明和预发布状态。标题为空时回退到标签；
    文本按 Normalize-ReleaseText 归一化后比较。同步用它决定是否跳过写入，
    核验用它判断是否存在差异，两侧共用同一规则。

    .PARAMETER Release
    GitHub Release 对象，通常已排除草稿。

    .PARAMETER Existing
    Gitee Release 对象；$null 时返回 $false。

    .PARAMETER Tag
    期望的完整标签名，例如 v2.2.6。

    .OUTPUTS
    System.Boolean：标签、标题、说明和预发布状态都一致时为 $true。

    .NOTES
    只读。附件不在此函数中比较。
    #>
    if ($null -eq $Release -or $null -eq $Existing) { return $false }
    $title = [string]$Release.name
    if ([string]::IsNullOrWhiteSpace($title)) { $title = $Tag }
    $oldTitle = [string]$Existing.name
    if ([string]::IsNullOrWhiteSpace($oldTitle)) { $oldTitle = [string]$Existing.tag_name }
    return ([string]$Existing.tag_name -ceq $Tag) -and
        (Normalize-ReleaseText $title) -ceq (Normalize-ReleaseText $oldTitle) -and
        (Normalize-ReleaseText $Release.body) -ceq (Normalize-ReleaseText $Existing.body) -and
        (ConvertTo-ReleaseFlag $Release.prerelease) -eq (ConvertTo-ReleaseFlag $Existing.prerelease)
}

function Sync-MirrorRelease {
    <#
    .SYNOPSIS
    对齐 Gitee 上单个版本的 Release 元数据和附件。

    .DESCRIPTION
    读取 Gitee 上已有的 Release 和附件；若标题、说明、预发布状态和附件都一致，
    直接跳过。否则创建或更新 Release 元数据，先删除现有附件，再上传归档中的文件。
    创建请求响应丢失时，会按标签重新查询确认，避免整轮重跑。
    删除前先验证所有附件 ID，避免中途失败留下部分删除的状态。
    附件比较改用共享的名称/字节数映射，名称不区分大小写。

    .PARAMETER Context
    同步上下文，包含 Api、Token、TokenArguments 和 Branch。

    .PARAMETER Release
    GitHub Release 对象，调用方需先排除草稿。

    .PARAMETER Archive
    Get-VerifiedReleaseArchive 返回的归档，附件摘要已校验。

    .OUTPUTS
    无。进度和跳过原因通过 Write-Host 输出。

    .NOTES
    调用者必须持有操作锁。写操作不是事务：附件先删后传，
    上传失败会留下不完整远端，且不能回滚。
    临时说明文件由本函数清理；Gitee 附件不校验远端哈希。
    #>
    param($Context, $Release, $Archive)
    <# 用途：对齐 Gitee Release 及附件｜风险：非事务写入，删除后的上传失败会留下不完整附件 #>
    $tag = [string]$Release.tag_name
    $existing = Get-GiteeResource $Context "/releases/tags/$tag"
    $id = if ($null -eq $existing) { '' } else { [string]$existing.id }
    if ($null -ne $existing -and $id -notmatch '^\d+$') { Stop-ReleaseOperation -Message 'Gitee Release ID 无效。' -Code 2 }
    $title = [string]$Release.name
    if ([string]::IsNullOrWhiteSpace($title)) { $title = $tag }
    $sameText = $id -and (Test-GiteeReleaseMetadataEqual $Release $existing $tag)
    $files = @()
    if ($id) {
        $attachments = Get-GiteeResource $Context "/releases/$id/attach_files"
        if ($null -ne $attachments) { $files = @($attachments) }
    }
    $githubMap = Get-ReleaseAssetMap @($Release.assets)
    if ($null -eq $githubMap) { Stop-ReleaseOperation -Message 'GitHub Release 附件清单含无效名称或大小。' -Code 3 }
    $giteeMap = Get-ReleaseAssetMap $files
    if ($null -eq $giteeMap) { Stop-ReleaseOperation -Message 'Gitee 附件清单含无效名称或大小，拒绝替换。' -Code 2 }
    $sameAssets = $id -and (Test-ReleaseAssetMapEqual $githubMap $giteeMap)
    if ($sameText -and $sameAssets) { Write-Host "Release $tag 已一致，跳过。"; return }
    $bodyPath = Join-Path ([IO.Path]::GetTempPath()) ('release-body-' + [guid]::NewGuid().ToString('N') + '.md')
    try {
        [IO.File]::WriteAllText($bodyPath, [string]$Release.body, [Text.UTF8Encoding]::new($false))
        $flag = if (ConvertTo-ReleaseFlag $Release.prerelease) { 'true' } else { 'false' }
        $meta = $Context.TokenArguments + @('--data-urlencode', "tag_name=$tag", '--data-urlencode', "name=$title", '--data-urlencode', "body@$bodyPath", '--data-urlencode', "target_commitish=$($Context.Branch)", '--data-urlencode', "prerelease=$flag")
        if (-not $id) {
            $created = Invoke-GiteeRequest -Context $Context -Method POST -Path '/releases' -Arguments $meta
            if ($created.Status -in @('200', '201') -and [string]$created.Value.id -match '^\d+$') { $id = [string]$created.Value.id }
            else {
                # 创建请求可能已成功但响应丢失，按标签只读确认，避免整轮重跑。
                $confirmed = Get-GiteeResource $Context "/releases/tags/$tag"
                $id = if ($null -eq $confirmed) { '' } else { [string]$confirmed.id }
                if ($id -notmatch '^\d+$') { Stop-ReleaseOperation -Message '创建 Gitee Release 未返回有效 ID。' -Code 2 }
                $attachments = Get-GiteeResource $Context "/releases/$id/attach_files"
                $files = @()
                if ($null -ne $attachments) { $files = @($attachments) }
                $updated = Invoke-GiteeRequest -Context $Context -Method PATCH -Path "/releases/$id" -Arguments $meta
                Assert-GiteeStatus $updated @('200') '更新 Gitee Release'
            }
        }
        elseif (-not $sameText) {
            $updated = Invoke-GiteeRequest -Context $Context -Method PATCH -Path "/releases/$id" -Arguments $meta
            Assert-GiteeStatus $updated @('200') '更新 Gitee Release'
        }
        if ($sameAssets) { return }
        # 先验证所有删除目标，避免删除到一半才发现无效附件 ID。
        foreach ($file in $files) {
            if ($null -ne $file -and [string]$file.id -notmatch '^\d+$') { Stop-ReleaseOperation -Message 'Gitee 附件 ID 无效，拒绝替换。' -Code 2 }
        }
        Write-Host '归档已通过 SHA-256 校验；Gitee 附件将先删后传，失败可能留下不完整附件。'
        $removed = @{}
        foreach ($file in $files) {
            if ($null -eq $file -or $removed.ContainsKey([string]$file.id)) { continue }
            $deleted = Invoke-GiteeRequest -Context $Context -Method DELETE -Path "/releases/$id/attach_files/$($file.id)" -Arguments $Context.TokenArguments
            Assert-GiteeStatus $deleted @('200', '204') '删除 Gitee 附件'
            $removed[[string]$file.id] = $true
        }
        foreach ($file in $Archive.Files) {
            $form = 'file=@"' + $file.Path.Replace('\', '/') + '";filename=' + $file.Name
            $uploaded = Invoke-GiteeRequest -Context $Context -Method POST -Path "/releases/$id/attach_files" -Arguments @('--http1.1', '-H', 'Expect:', '-F', "access_token=$($Context.Token)", '-F', $form) -MaxTime 600
            Assert-GiteeStatus $uploaded @('200', '201') '上传 Gitee 附件'
        }
    }
    finally {
        # 清理失败不覆盖远端操作结果。
        Remove-Item -LiteralPath $bodyPath -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-ReleaseGiteeSync {
    <#
    .SYNOPSIS
    把一个版本的分支和标签同步到 Gitee。

    .DESCRIPTION
    校验 Gitee 配置、工具依赖和标签规则，确认 GitHub 上有目标标签；
    再用不可变归档和 GitHub 附件摘要交叉校验，之后才 fetch。
    校验通过后始终强推配置分支和目标标签，并按 GitHub Release 同步 Gitee Release。
    配置分支对齐 origin 的当前分支，不回退到被镜像的历史版本；
    不再读取或比较 Gitee 现有引用，其他版本和标签不受影响。

    .PARAMETER RepositoryRoot
    仓库根目录，不依赖当前目录。

    .PARAMETER Version
    必须显式提供的三段数字版本。

    .OUTPUTS
    无。进度和最终结果通过 Write-Host 输出。

    .NOTES
    调用者必须持有仓库操作锁，本函数不获取或释放锁。
    fetch 会改写本地引用；强推和附件替换无法整体回滚。
    Gitee 附件只比较名称和大小，不验证远端哈希。
    调用前位置和 GIT_TERMINAL_PROMPT 在 finally 中恢复。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$RepositoryRoot, [Parameter(Mandatory)][string]$Version)
    <# 用途：同步一个已归档版本到 Gitee｜风险：fetch 改本地引用，强推及附件替换不可事务回滚；锁由调用者负责 #>
    $ErrorActionPreference = 'Stop'
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { Stop-ReleaseOperation -Message '同步必须显式指定三段数字版本。' }
    $location = Get-Location
    $prompt = $env:GIT_TERMINAL_PROMPT
    try {
        Set-Location -LiteralPath $RepositoryRoot
        $env:GIT_TERMINAL_PROMPT = '0'
        Set-ReleaseStage -Name 'Gitee 同步预检'
        $target = Get-GiteeTargetContext -RepositoryRoot $RepositoryRoot -Version $Version
        $config = $target.Config
        $tag = $target.Tag
        $branch = $target.Branch
        $listing = Invoke-ReleaseNative -File 'git' -ArgumentList @('ls-remote', 'origin', "refs/tags/$tag", "refs/tags/$tag^{}")
        if ($listing.Code -ne 0) { Stop-ReleaseOperation -Message '无法读取 GitHub 版本标签。' -Code 2 }
        $commit = Get-ReleaseRemoteRef $listing.Output "refs/tags/$tag"
        if (-not $commit) { Stop-ReleaseOperation -Message "GitHub 缺少指定标签 $tag，未修改 Gitee。" }
        $release = Get-ReleaseGitHubRelease -Tag $tag
        if ($null -ne $release -and [string]$release.tag_name -cne $tag) { Stop-ReleaseOperation -Message 'GitHub Release 标签与指定版本不一致。' }
        try {
            $archive = Get-VerifiedReleaseArchive -ArchiveRoot (Get-ReleaseArchiveRoot -RepositoryRoot $RepositoryRoot) -Version $Version -ExpectedCommit $commit
            if ($null -eq $archive) { throw '缺少该版本不可变归档。' }
            if ($null -ne $release -and -not (ConvertTo-ReleaseFlag $release.draft)) {
                Assert-ReleaseAssetsMatchArchive -Archive $archive -RemoteAssets @($release.assets) -RemoteName "GitHub Release $tag" -RequireDigest
            }
        }
        catch { Stop-ReleaseOperation -Message "版本归档或 GitHub 附件校验失败：$($_.Exception.Message)" -Code 3 }
        # 所有必要校验完成后才允许 fetch，任何 Gitee 写入更晚执行。
        $fetched = Invoke-ReleaseNative -File 'git' -ArgumentList @('fetch', '--no-tags', 'origin', "+refs/heads/${branch}:refs/remotes/origin/$branch", "+refs/tags/${tag}:refs/tags/$tag")
        if ($fetched.Code -ne 0) { Stop-ReleaseOperation -Message '从 GitHub 获取目标分支或标签失败。' -Code 2 }
        $actual = Invoke-ReleaseNative -File 'git' -ArgumentList @('rev-parse', "refs/tags/$tag^{commit}")
        if ($actual.Code -ne 0 -or $actual.Output.Trim() -ine $commit) { Stop-ReleaseOperation -Message '读取期间 GitHub 标签发生变化，拒绝同步。' }
        $context = @{ Api = "https://gitee.com/api/v5/repos/$($config.GITEE_REPO)"; Token = $config.GITEE_TOKEN; TokenArguments = @('--data-urlencode', "access_token=$($config.GITEE_TOKEN)"); Branch = $branch }
        $gitAuth = @('-c', 'credential.helper=', '-c', "url.https://oauth2:$($config.GITEE_TOKEN)@gitee.com/.insteadOf=https://gitee.com/")
        $url = "https://gitee.com/$($config.GITEE_REPO).git"
        Set-ReleaseStage -Name '同步分支与标签'
        # 不读取 Gitee 现有引用，始终强制对齐配置分支和目标标签；其他标签不动。
        foreach ($refspec in @("refs/remotes/origin/${branch}:refs/heads/$branch", "refs/tags/${tag}:refs/tags/$tag")) {
            $pushed = Invoke-ReleaseNative -File 'git' -ArgumentList ($gitAuth + @('push', '--force', '--no-verify', $url, $refspec))
            if ($pushed.Code -ne 0) { Stop-ReleaseOperation -Message '强制推送 Gitee 引用失败。' -Code 2 }
        }
        Set-ReleaseStage -Name '同步 Release'
        if ($null -eq $release) { Write-Host "GitHub 没有 Release $tag，不创建 Gitee Release。" }
        elseif (ConvertTo-ReleaseFlag $release.draft) { Write-Host "GitHub Release $tag 是草稿，不同步 Release。" }
        else { Sync-MirrorRelease $context $release $archive }
        Write-Host "已同步分支 $branch 和版本 $tag，其他版本未改动。Gitee 附件仅比较名称和大小，不验证远端哈希。"
    }
    finally {
        if ($null -eq $prompt) { Remove-Item Env:GIT_TERMINAL_PROMPT -ErrorAction SilentlyContinue } else { $env:GIT_TERMINAL_PROMPT = $prompt }
        Set-Location -LiteralPath $location.Path
    }
}

function Invoke-ReleaseGiteeVerify {
    <#
    .SYNOPSIS
    只读核验指定版本在本地归档、GitHub 和 Gitee 的发布状态。

    .DESCRIPTION
    校验本地不可变归档，读取 GitHub 与 Gitee 的分支、标签和 Release，
    然后逐项比较引用提交、归档提交、Release 标签、标题、说明、预发布状态
    以及附件名称和字节数，收集所有差异后一次性报告。
    不 fetch，不改引用或远端，不创建归档或锁。

    .PARAMETER RepositoryRoot
    仓库根目录，不依赖调用者当前目录。

    .PARAMETER Version
    显式指定的三段数字版本，可以是历史版本；不要求等于当前 HEAD。

    .OUTPUTS
    无。全部一致时通过 Write-Host 报告成功。

    .NOTES
    只读。Gitee 配置只用于读取分支、仓库和凭据，要求与同步相同的键集合。
    退出码：1 表示发现内容差异，2 表示网络或传输失败，
    3 表示归档、配置或执行失败。Gitee 只比较附件名称和字节数，不验证远端内容哈希。
    调用前位置和 GIT_TERMINAL_PROMPT 在 finally 中恢复。
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$RepositoryRoot, [Parameter(Mandatory)][string]$Version)
    <# 用途：只读核验 Gitee 发布并临时切换位置和提示环境｜风险：读取网络及本地归档，临时文件由内部函数清理 #>
    $ErrorActionPreference = 'Stop'
    if ($Version -notmatch '^\d+\.\d+\.\d+$') { Stop-ReleaseOperation -Message '核验必须显式指定三段数字版本。' }
    $location = Get-Location
    $prompt = $env:GIT_TERMINAL_PROMPT
    try {
        Set-Location -LiteralPath $RepositoryRoot
        $env:GIT_TERMINAL_PROMPT = '0'
        Set-ReleaseStage -Name "Gitee 核验版本 $Version"
        $target = Get-GiteeTargetContext -RepositoryRoot $RepositoryRoot -Version $Version
        $config = $target.Config
        $tag = $target.Tag
        $branch = $target.Branch
        try {
            $archive = Get-VerifiedReleaseArchive -ArchiveRoot (Get-ReleaseArchiveRoot -RepositoryRoot $RepositoryRoot) -Version $Version
            if ($null -eq $archive) { throw '缺少指定版本不可变归档。' }
        }
        catch { Stop-ReleaseOperation -Message "版本归档校验失败：$($_.Exception.Message)" -Code 3 }
        $githubRefs = Invoke-ReleaseNative -File 'git' -ArgumentList @('ls-remote', 'origin', "refs/heads/$branch", "refs/tags/$tag", "refs/tags/$tag^{}")
        if ($githubRefs.Code -ne 0) { Stop-ReleaseOperation -Message '无法读取 GitHub 引用。' -Code 2 }
        $githubRelease = Get-ReleaseGitHubRelease -Tag $tag
        $giteeRefs = Invoke-ReleaseNative -File 'git' -ArgumentList @('-c', 'credential.helper=', '-c', "url.https://oauth2:$($config.GITEE_TOKEN)@gitee.com/.insteadOf=https://gitee.com/", 'ls-remote', "https://gitee.com/$($config.GITEE_REPO).git", "refs/heads/$branch", "refs/tags/$tag", "refs/tags/$tag^{}")
        if ($giteeRefs.Code -ne 0) { Stop-ReleaseOperation -Message '无法读取 Gitee 引用。' -Code 2 }
        $context = @{ Api = "https://gitee.com/api/v5/repos/$($config.GITEE_REPO)"; Token = $config.GITEE_TOKEN; TokenArguments = @('--data-urlencode', "access_token=$($config.GITEE_TOKEN)") }
        $giteeRelease = Get-GiteeResource $context "/releases/tags/$tag"
        $giteeFiles = @()
        if ($null -ne $giteeRelease) {
            $id = [string]$giteeRelease.id
            if ($id -notmatch '^\d+$') { Stop-ReleaseOperation -Message 'Gitee Release ID 无效。' -Code 2 }
            $attachments = Get-GiteeResource $context "/releases/$id/attach_files"
            if ($null -ne $attachments) { $giteeFiles = @($attachments) }
        }
        $problems = [Collections.Generic.List[string]]::new()
        foreach ($ref in @("refs/heads/$branch", "refs/tags/$tag")) {
            $githubSha = Get-ReleaseRemoteRef $githubRefs.Output $ref
            $giteeSha = Get-ReleaseRemoteRef $giteeRefs.Output $ref
            Write-Host "$ref GitHub=$githubSha Gitee=$giteeSha"
            if (-not $githubSha -or -not $giteeSha -or $githubSha -ine $giteeSha) { $problems.Add("引用缺失或不同：$ref") }
        }
        $tagCommit = Get-ReleaseRemoteRef $githubRefs.Output "refs/tags/$tag"
        if ($tagCommit -and $archive.SourceCommit -ine $tagCommit) { $problems.Add('归档提交与 GitHub 标签不同。') }
        if ($null -eq $githubRelease) { $problems.Add("GitHub 缺少 Release $tag。") }
        else {
            if ([string]$githubRelease.tag_name -cne $tag) { $problems.Add('GitHub Release 标签与指定版本不同。') }
            if (ConvertTo-ReleaseFlag $githubRelease.draft) { $problems.Add('GitHub Release 仍是草稿。') }
        }
        if ($null -eq $giteeRelease) { $problems.Add("Gitee 缺少 Release $tag。") }
        elseif ($null -ne $githubRelease) {
            if (-not (Test-GiteeReleaseMetadataEqual $githubRelease $giteeRelease $tag)) {
                $problems.Add('Gitee Release 标签、标题、说明或预发布状态不同。')
            }
            $left = Get-ReleaseAssetMap @($githubRelease.assets)
            $right = Get-ReleaseAssetMap $giteeFiles
            if ($null -eq $left -or $null -eq $right) { $problems.Add('附件清单无效或缺失。') }
            else {
                $difference = Get-ReleaseAssetMapDifference $left $right
                if ($difference.CountDifferent) { $problems.Add('附件数量不同。') }
                foreach ($name in $difference.Names) { $problems.Add("附件缺失或大小不同：$name") }
            }
        }
        Write-Host 'Gitee 附件仅比较名称和字节数，未验证 Gitee 远端哈希。'
        foreach ($problem in $problems) { Write-Host "[差异] $problem" }
        if ($problems.Count -gt 0) { Stop-ReleaseOperation -Message "核验发现 $($problems.Count) 处差异。" -Code 1 }
        Write-Host "版本 $Version 的归档、GitHub 与 Gitee 发布核验通过；未验证本地开发状态一致性。"
    }
    finally {
        if ($null -eq $prompt) { Remove-Item Env:GIT_TERMINAL_PROMPT -ErrorAction SilentlyContinue } else { $env:GIT_TERMINAL_PROMPT = $prompt }
        Set-Location -LiteralPath $location.Path
    }
}

Export-ModuleMember -Function Invoke-ReleaseGiteeSync, Invoke-ReleaseGiteeVerify
