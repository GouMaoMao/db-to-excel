function Get-ReleaseArchiveRoot([string]$RepositoryRoot) {
    <#
    .SYNOPSIS
    返回不可变版本归档的根目录。

    .DESCRIPTION
    将 RepositoryRoot 与 installer\ReleaseArchive 拼接为归档根目录。
    只计算路径，不检查目录是否存在，也不创建。

    .PARAMETER RepositoryRoot
    仓库根目录。

    .OUTPUTS
    System.String：归档根目录路径。

    .NOTES
    无副作用。该路径属于历史契约，已发布版本的归档位置不能随意更改。
    #>
    return Join-Path $RepositoryRoot "installer\ReleaseArchive"
}

function Enter-ReleaseOperationLock([string]$ArchiveRoot) {
    <#
    .SYNOPSIS
    获取发布或镜像的独占操作锁。

    .DESCRIPTION
    必要时创建归档根目录，确认它是普通目录而非重解析点，
    然后以 FileShare.None 打开 .release-operation.lock，返回该文件句柄。
    持有句柄期间，其他发布或镜像进程无法取得同一把锁。

    .PARAMETER ArchiveRoot
    归档根目录，锁文件就位于该目录下。

    .OUTPUTS
    System.IO.FileStream：独占锁句柄，调用方必须 Dispose。

    .NOTES
    写磁盘并持有文件句柄。不可重入，同一进程再次获取也会失败。
    获取失败抛 IOException；释放只由持有者负责，通常在 finally 中执行。
    #>
    <# 用途：串行化发布和镜像｜风险：创建目录与锁文件，调用方必须释放句柄 #>
    if (-not (Test-Path -LiteralPath $ArchiveRoot)) {
        New-Item -ItemType Directory -Path $ArchiveRoot | Out-Null
    }
    $directory = Get-Item -LiteralPath $ArchiveRoot -Force
    if (-not $directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "版本归档根目录必须是普通目录：$ArchiveRoot"
    }
    $lockPath = Join-Path $ArchiveRoot ".release-operation.lock"
    try {
        return [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    }
    catch [IO.IOException] {
        throw "另一个发布或镜像任务正在运行，无法获取锁：$lockPath"
    }
}

function Get-VerifiedReleaseArchive {
    <#
    .SYNOPSIS
    校验一个不可变版本归档并返回其内容清单。

    .DESCRIPTION
    依次校验：v<Version> 目录存在且为普通目录；manifest.json 可解析，
    schemaVersion 为 1，version 和 tag 与目录一致；sourceCommit 是 40 或 64 位
    十六进制，且提供 ExpectedCommit 时与其一致；附件名安全、不重复；
    每个附件的字节数和 SHA-256 与清单一致；目录内没有清单之外的文件或子目录；
    EXE 的 ProductVersion 与版本一致。

    .PARAMETER ArchiveRoot
    归档根目录，版本目录为其下的 v<Version>。

    .PARAMETER Version
    三段数字版本号，不接受前缀 v。

    .PARAMETER ExpectedCommit
    可选提交 SHA。提供时要求与 manifest 的 sourceCommit 一致。

    .OUTPUTS
    校验通过返回 PSCustomObject，包含 Version、Tag、SourceCommit、ArchivedAtUtc、
    Path、ManifestPath 和 Files；Files 每项含 Name、Path、Size、Sha256、ProductVersion。
    归档目录不存在时返回 $null。

    .NOTES
    只读，不修复任何问题。校验失败直接抛异常，且不经过 Stop-ReleaseOperation，
    因此不携带 ExitCode，由调用方包装成发布失败。
    #>
    param(
        [Parameter(Mandatory = $true)][string]$ArchiveRoot,
        [Parameter(Mandatory = $true)][string]$Version,
        [string]$ExpectedCommit
    )
    if ($Version -notmatch '^\d+\.\d+\.\d+$') {
        throw "版本必须是三段数字：$Version"
    }
    $archivePath = Join-Path $ArchiveRoot "v$Version"
    if (-not (Test-Path -LiteralPath $archivePath)) { return $null }

    $directory = Get-Item -LiteralPath $archivePath -Force
    if (-not $directory.PSIsContainer -or ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "版本归档必须是普通目录：$archivePath"
    }
    $manifestPath = Join-Path $archivePath "manifest.json"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "版本归档缺少 manifest.json：$archivePath"
    }
    $manifestFile = Get-Item -LiteralPath $manifestPath -Force
    if ($manifestFile.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "版本清单不能是重解析点：$manifestPath"
    }
    try {
        $manifest = [IO.File]::ReadAllText($manifestPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    }
    catch {
        throw "版本归档清单无法解析：$($_.Exception.Message)"
    }
    if ($manifest.schemaVersion -ne 1 -or $manifest.version -ne $Version -or $manifest.tag -ne "v$Version") {
        throw "版本归档清单的格式、版本或标签不匹配：$manifestPath"
    }
    if ([string]$manifest.sourceCommit -notmatch '^(?i:[0-9a-f]{40}|[0-9a-f]{64})$') {
        throw "版本归档清单中的 sourceCommit 无效：$manifestPath"
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedCommit) -and
        [string]$manifest.sourceCommit -ine $ExpectedCommit) {
        throw "版本 $Version 已归档到提交 $($manifest.sourceCommit)，不能用于提交 $ExpectedCommit。"
    }
    if ($null -eq $manifest.assets -or @($manifest.assets).Count -eq 0) {
        throw "版本归档清单没有附件：$manifestPath"
    }

    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $files = New-Object System.Collections.Generic.List[object]
    foreach ($asset in @($manifest.assets)) {
        $name = [string]$asset.name
        if ([string]::IsNullOrWhiteSpace($name) -or $name -in @(".", "..", "manifest.json") -or
            [IO.Path]::IsPathRooted($name) -or $name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
            $name.Contains("/") -or $name.Contains('\') -or $name.EndsWith(".") -or $name.EndsWith(" ") -or
            -not $seen.Add($name)) {
            throw "版本归档清单包含非法或重复文件名：$name"
        }
        if ($null -eq $asset.size -or [string]$asset.size -notmatch '^\d+$' -or
            [string]$asset.sha256 -notmatch '^(?i:[0-9a-f]{64})$') {
            throw "版本归档清单中的大小或 SHA-256 无效：$name"
        }
        $path = Join-Path $archivePath $name
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "版本归档缺少附件：$path"
        }
        $file = Get-Item -LiteralPath $path -Force
        if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "版本归档附件不能是重解析点：$path"
        }
        if ($file.Length -ne [int64]$asset.size) {
            throw "版本归档附件大小不匹配：$name"
        }
        $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
        if ($hash -ine [string]$asset.sha256) {
            throw "版本归档附件 SHA-256 不匹配：$name"
        }
        $productVersion = ""
        if ([IO.Path]::GetExtension($name) -ieq ".exe") {
            $productVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($path).ProductVersion
            $tagVersion = $Version
            if ($productVersion -notmatch '^\d+\.\d+\.\d+(\.0+)?$' -or
                [version](($productVersion.Split('.')[0..2]) -join '.') -ne [version]$tagVersion -or
                [string]$asset.productVersion -ne $productVersion) {
                throw "版本归档 EXE 的 ProductVersion 与标签或清单不一致：$name"
            }
        }
        $files.Add([pscustomobject]@{
            Name = $name
            Path = $path
            Size = [int64]$asset.size
            Sha256 = $hash.ToLowerInvariant()
            ProductVersion = $productVersion
        })
    }

    $entries = @($directory.GetFileSystemInfos())
    if ($entries.Count -ne ($files.Count + 1)) {
        throw "版本归档包含清单之外的文件或目录：$archivePath"
    }
    foreach ($entry in $entries) {
        if ($entry.Name -ne "manifest.json" -and -not $seen.Contains($entry.Name)) {
            throw "版本归档包含清单之外的文件或目录：$($entry.Name)"
        }
        if ($entry -isnot [IO.FileInfo]) {
            throw "版本归档中不允许子目录：$($entry.FullName)"
        }
    }

    return [pscustomobject]@{
        Version = $Version
        Tag = "v$Version"
        SourceCommit = [string]$manifest.sourceCommit
        ArchivedAtUtc = [string]$manifest.archivedAtUtc
        Path = $archivePath
        ManifestPath = $manifestPath
        Files = @($files.ToArray())
    }
}

function New-ReleaseArtifactArchive {
    <#
    .SYNOPSIS
    把构建产物封存为不可变版本归档。

    .DESCRIPTION
    先确认该版本还没有有效归档，然后把 SourceFiles 复制到唯一的 .staging 目录，
    逐个校验大小和 SHA-256，EXE 额外校验 ProductVersion；写入 manifest.json 后，
    再把暂存目录原子重命名为 v<Version>。任何一步失败都会删除本次暂存目录。

    .PARAMETER ArchiveRoot
    归档根目录，最终写入其下的 v<Version>。

    .PARAMETER Version
    三段数字版本号。

    .PARAMETER Commit
    归档对应的 Git 提交 SHA，写入清单的 sourceCommit。

    .PARAMETER SourceFiles
    待封存的文件路径。文件名必须合法且互不重复，不能包含 manifest.json。

    .OUTPUTS
    与 Get-VerifiedReleaseArchive 相同的归档对象。

    .NOTES
    写磁盘且拒绝覆盖。同版本已有有效归档时总是失败，即使提交相同；
    重跑应直接复用原归档。清理只针对本次创建的暂存目录。
    调用方必须已持有操作锁。
    #>
    <# 用途：封存不可变制品｜风险：写入归档目录，不覆盖已有版本 #>
    param(
        [Parameter(Mandatory = $true)][string]$ArchiveRoot,
        [Parameter(Mandatory = $true)][string]$Version,
        [Parameter(Mandatory = $true)][string]$Commit,
        [Parameter(Mandatory = $true)][string[]]$SourceFiles
    )
    if ($Version -notmatch '^\d+\.\d+\.\d+$') {
        throw "版本必须是三段数字：$Version"
    }
    if ($Commit -notmatch '^(?i:[0-9a-f]{40}|[0-9a-f]{64})$') {
        throw "Git 提交 SHA 格式无效：$Commit"
    }
    $existing = Get-VerifiedReleaseArchive -ArchiveRoot $ArchiveRoot -Version $Version
    if ($null -ne $existing) {
        if ($existing.SourceCommit -ine $Commit) {
            throw "版本 $Version 已归档到提交 $($existing.SourceCommit)，拒绝覆盖为 $Commit。"
        }
        throw "版本 $Version 已有有效归档，应复用原始文件而不是重新归档。"
    }
    $rootItem = Get-Item -LiteralPath $ArchiveRoot -Force
    if ($rootItem.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "版本归档根目录不能是重解析点：$ArchiveRoot"
    }

    $entries = New-Object System.Collections.Generic.List[object]
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($source in @($SourceFiles)) {
        $file = Get-Item -LiteralPath $source -Force
        if ($file -isnot [IO.FileInfo] -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "待归档制品必须是普通文件：$source"
        }
        if ($file.Name -in @(".", "..", "manifest.json") -or $file.Name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
            $file.Name.Contains("/") -or $file.Name.Contains('\') -or -not $seen.Add($file.Name)) {
            throw "待归档制品文件名非法或重复：$($file.Name)"
        }
        $entries.Add([pscustomobject]@{ Name = $file.Name; Path = $file.FullName })
    }
    if ($entries.Count -eq 0) { throw "没有可归档的制品。" }

    $stagingPath = Join-Path $ArchiveRoot (".staging-v$Version-" + [guid]::NewGuid().ToString("N"))
    $finalPath = Join-Path $ArchiveRoot "v$Version"
    try {
        New-Item -ItemType Directory -Path $stagingPath | Out-Null
        $assets = New-Object System.Collections.Generic.List[object]
        foreach ($entry in $entries) {
            $destination = Join-Path $stagingPath $entry.Name
            [IO.File]::Copy($entry.Path, $destination, $false)
            $sourceHash = (Get-FileHash -LiteralPath $entry.Path -Algorithm SHA256).Hash
            $archivedHash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
            $archivedFile = Get-Item -LiteralPath $destination
            $sourceFile = Get-Item -LiteralPath $entry.Path
            if ($sourceFile.Length -ne $archivedFile.Length -or $sourceHash -ine $archivedHash) {
                throw "归档复制后的文件校验失败：$($entry.Name)"
            }
            $productVersion = ""
            if ([IO.Path]::GetExtension($entry.Name) -ieq ".exe") {
                $productVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($destination).ProductVersion
                if ($productVersion -notmatch '^\d+\.\d+\.\d+(\.0+)?$' -or
                    [version](($productVersion.Split('.')[0..2]) -join '.') -ne [version]$Version) {
                    throw "安装包 ProductVersion 与标签 $Version 不一致：$($entry.Name)"
                }
            }
            $assets.Add([pscustomobject]@{
                name = $entry.Name
                size = [int64]$archivedFile.Length
                sha256 = $archivedHash.ToLowerInvariant()
                productVersion = $productVersion
            })
        }

        $manifest = [ordered]@{
            schemaVersion = 1
            version = $Version
            tag = "v$Version"
            sourceCommit = $Commit.ToLowerInvariant()
            archivedAtUtc = [DateTime]::UtcNow.ToString("o")
            assets = @($assets.ToArray())
        }
        $json = ConvertTo-Json -InputObject $manifest -Depth 6
        $manifestPath = Join-Path $stagingPath "manifest.json"
        [IO.File]::WriteAllText($manifestPath, $json, (New-Object Text.UTF8Encoding $false))
        if (Test-Path -LiteralPath $finalPath) {
            throw "版本 $Version 的归档目录已存在，拒绝覆盖。"
        }
        [IO.Directory]::Move($stagingPath, $finalPath)
    }
    catch {
        if (Test-Path -LiteralPath $stagingPath) {
            # 清理由本次失败创建的唯一暂存目录，避免它被误认为完整归档。
            Remove-Item -LiteralPath $stagingPath -Recurse -Force -ErrorAction SilentlyContinue
        }
        throw
    }
    return (Get-VerifiedReleaseArchive -ArchiveRoot $ArchiveRoot -Version $Version -ExpectedCommit $Commit)
}

function Get-ReleaseAssetMap($Files) {
    <#
    .SYNOPSIS
    把远端附件列表转换为名称到大小及原对象的映射。

    .DESCRIPTION
    兼容 GitHub 的 name/size 字段和 Gitee 的 file_name/file_size 字段，
    名称统一按不区分大小写比较，与归档清单拒绝重复文件名的规则一致。
    空名、重复名或非数字大小时整体返回 $null，调用方必须显式处理无效输入。

    .PARAMETER Files
    远端附件数组，可来自 GitHub 或 Gitee 响应。

    .OUTPUTS
    System.Collections.Generic.Dictionary[string,object]：附件名到
    { Name, Size, Asset } 的映射；输入无效时返回 $null。

    .NOTES
    只读，不访问网络。保留原对象以便调用方继续检查 digest 等字段。
    #>
    $map = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in @($Files)) {
        if ($null -eq $file) { continue }
        $name = [string]$file.name
        if (-not $name) { $name = [string]$file.file_name }
        $size = $file.size
        if ($null -eq $size) { $size = $file.file_size }
        $parsedSize = 0L
        if ([string]::IsNullOrWhiteSpace($name) -or [string]$size -notmatch '^\d+$' -or
            -not [long]::TryParse([string]$size, [ref]$parsedSize) -or $map.ContainsKey($name)) { return $null }
        $map.Add($name, [pscustomobject]@{ Name = $name; Size = $parsedSize; Asset = $file })
    }
    return $map
}

function Get-ReleaseAssetMapDifference($Left, $Right) {
    <#
    .SYNOPSIS
    汇总两个附件映射之间的数量差异和名称差异。

    .DESCRIPTION
    比较数量、名称集合和每个名称的字节数，名称比较沿用映射自身的
    不区分大小写规则。返回的名称包含缺失于任一侧以及字节数不同的附件，
    调用方据此生成具体差异信息，不必再次实现比较规则。

    .PARAMETER Left
    Get-ReleaseAssetMap 的返回值。

    .PARAMETER Right
    Get-ReleaseAssetMap 的返回值。

    .OUTPUTS
    PSCustomObject：CountDifferent 表示数量不同；Names 是缺失或大小不同的名称数组。
    任一映射为 $null 时 CountDifferent 为 $true，Names 为空。

    .NOTES
    只比较名称和字节数，不读取摘要。Gitee 不提供摘要，比较 Gitee 侧时不能依赖它。
    #>
    $names = [Collections.Generic.List[string]]::new()
    if ($null -eq $Left -or $null -eq $Right) {
        return [pscustomobject]@{ CountDifferent = $true; Names = @() }
    }
    foreach ($name in $Left.Keys) {
        if (-not $Right.ContainsKey($name) -or $Left[$name].Size -ne $Right[$name].Size) { $names.Add($name) }
    }
    foreach ($name in $Right.Keys) {
        if (-not $Left.ContainsKey($name)) { $names.Add($name) }
    }
    return [pscustomobject]@{ CountDifferent = ($Left.Count -ne $Right.Count); Names = @($names.ToArray()) }
}

function Test-ReleaseAssetMapEqual($Left, $Right) {
    <#
    .SYNOPSIS
    比较两个附件映射的名称集合和字节数。

    .DESCRIPTION
    任一映射为 $null 时返回 $false；否则要求数量、名称集合和每个名称的字节数
    完全一致。比较委托给 Get-ReleaseAssetMapDifference，保持单一判定规则。

    .PARAMETER Left
    Get-ReleaseAssetMap 的返回值。

    .PARAMETER Right
    Get-ReleaseAssetMap 的返回值。

    .OUTPUTS
    System.Boolean：完全一致时为 $true。

    .NOTES
    只比较名称和字节数，不读取摘要。Gitee 不提供摘要，比较 Gitee 侧时不能依赖它。
    #>
    if ($null -eq $Left -or $null -eq $Right) { return $false }
    $difference = Get-ReleaseAssetMapDifference $Left $Right
    return (-not $difference.CountDifferent) -and @($difference.Names).Count -eq 0
}

function Assert-ReleaseAssetsMatchArchive {
    <#
    .SYNOPSIS
    比较远端 Release 附件与版本归档是否一致。

    .DESCRIPTION
    要求远端附件都在归档清单内、数量符合预期、每个文件的大小一致；
    远端提供 SHA-256 时还要求摘要一致。
    名称比较经由 Get-ReleaseAssetMap 统一为不区分大小写，远端空名、重名或
    非数字大小视为失败。AllowMissing 只放宽“远端缺少归档附件”，不会允许多余附件。

    .PARAMETER Archive
    归档对象，使用其中的 Files 列表。

    .PARAMETER RemoteAssets
    远端附件数组，可来自 GitHub 或 Gitee 响应。

    .PARAMETER RemoteName
    错误消息中显示的远端名称，例如 "GitHub Release v2.2.6"。

    .PARAMETER RequireDigest
    远端没有提供摘要时视为失败，而不是跳过摘要比较。

    .PARAMETER AllowMissing
    允许远端暂时缺少部分归档附件，用于发布中断后的补齐。

    .OUTPUTS
    无。比较不一致时抛异常。

    .NOTES
    只读。摘要格式必须是 sha256:<64 位十六进制>；Gitee 通常不提供摘要，
    从 Gitee 侧比较时不应指定 RequireDigest。
    #>
    param(
        [Parameter(Mandatory = $true)]$Archive,
        [Parameter(Mandatory = $true)][AllowEmptyCollection()]$RemoteAssets,
        [Parameter(Mandatory = $true)][string]$RemoteName,
        [switch]$RequireDigest,
        [switch]$AllowMissing
    )
    $remoteMap = Get-ReleaseAssetMap $RemoteAssets
    if ($null -eq $remoteMap) {
        throw "$RemoteName 的附件清单含空名、重复名称或无效大小。"
    }
    $archiveNames = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $Archive.Files) { [void]$archiveNames.Add($file.Name) }
    foreach ($name in $remoteMap.Keys) {
        if (-not $archiveNames.Contains($name)) {
            throw "$RemoteName 含有版本归档之外的附件：$name"
        }
    }
    if (($AllowMissing -and $remoteMap.Count -gt $Archive.Files.Count) -or
        (-not $AllowMissing -and $remoteMap.Count -ne $Archive.Files.Count)) {
        throw "$RemoteName 附件数量与版本归档不一致。"
    }
    foreach ($file in $Archive.Files) {
        if (-not $remoteMap.ContainsKey($file.Name)) {
            if ($AllowMissing) { continue }
            throw "$RemoteName 缺少归档附件 $($file.Name)。"
        }
        $remote = $remoteMap[$file.Name]
        if ($remote.Size -ne $file.Size) {
            throw "$RemoteName 附件 $($file.Name) 大小与版本归档不一致。"
        }
        $digest = [string]$remote.Asset.digest
        if ([string]::IsNullOrWhiteSpace($digest)) {
            if ($RequireDigest) { throw "$RemoteName 没有提供 $($file.Name) 的 SHA-256，不能确认内容一致。" }
            continue
        }
        if ($digest -notmatch '^(?i:sha256):([0-9a-f]{64})$' -or $Matches[1] -ine $file.Sha256) {
            throw "$RemoteName 附件 $($file.Name) 的 SHA-256 与版本归档不一致。"
        }
    }
}

Export-ModuleMember -Function Get-ReleaseArchiveRoot, Enter-ReleaseOperationLock, Get-VerifiedReleaseArchive, New-ReleaseArtifactArchive, Get-ReleaseAssetMap, Get-ReleaseAssetMapDifference, Test-ReleaseAssetMapEqual, Assert-ReleaseAssetsMatchArchive
