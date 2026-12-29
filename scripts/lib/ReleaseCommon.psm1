# 已登记的敏感令牌，由 Protect-ReleaseText 统一替换。
$script:Secrets = [Collections.Generic.List[string]]::new()

function Protect-ReleaseText([string]$Text) {
    <#
    .SYNOPSIS
    替换文本中已登记的凭据和认证信息。

    .DESCRIPTION
    先替换 $script:Secrets 中每个令牌的原文及其 URL 转义形式，再把 URL 中的
    user:password@ 段和 access_token 查询值替换为 [REDACTED]。
    用于任何可能写入控制台、异常消息或日志的文本。

    .PARAMETER Text
    待脱敏文本；$null 按空字符串处理。

    .OUTPUTS
    System.String：脱敏后的文本。

    .NOTES
    只识别已登记的令牌。未调用 Get-ReleaseGiteeConfig 登记过的凭据不会被替换。
    #>
    foreach ($secret in $script:Secrets) {
        if ($secret) { $Text = $Text.Replace($secret, '[REDACTED]').Replace([uri]::EscapeDataString($secret), '[REDACTED]') }
    }
    $Text = $Text -replace '(?i)(https?://)[^\s/@]+:[^\s/@]+@', '$1[REDACTED]@'
    return ($Text -replace '(?i)(access_token[= ]+)[^\s&"'']+', '$1[REDACTED]')
}

function Stop-ReleaseOperation([string]$Message, [int]$Code = 3) {
    <#
    .SYNOPSIS
    抛出携带退出码的发布失败异常。

    .DESCRIPTION
    构造 System.InvalidOperationException，消息先经 Protect-ReleaseText 脱敏，
    退出码写入 Exception.Data['ExitCode']。release.ps1 在 catch 中读取该值作为
    进程退出码，因此调用方不需要自行设置退出码。

    .PARAMETER Message
    面向用户的失败原因；允许包含凭据，函数内部会脱敏。

    .PARAMETER Code
    期望的进程退出码。默认 3，表示前置条件或校验失败；
    传 2 表示外部工具或网络传输失败。

    .OUTPUTS
    无。函数始终抛出异常，不会正常返回。

    .NOTES
    调用即中断当前流程，无需再写 return 或 throw。
    #>
    $exception = [InvalidOperationException]::new((Protect-ReleaseText $Message))
    $exception.Data['ExitCode'] = $Code
    throw $exception
}

function Set-ReleaseStage([string]$Name) {
    <#
    .SYNOPSIS
    输出当前发布阶段标题。

    .DESCRIPTION
    向 Host 输出一行 "== 阶段名 =="，用于在当前终端分隔发布、镜像和核验步骤。
    不再保存模块级阶段状态，也不调用任何回调。

    .PARAMETER Name
    阶段名，直接展示给用户，应使用简短中文短语。

    .OUTPUTS
    无。

    .NOTES
    只写 Host 输出，无其他副作用。
    #>
    Write-Host "== $Name =="
}

function Invoke-ReleaseNative([string]$File, [string[]]$ArgumentList) {
    <#
    .SYNOPSIS
    同步调用外部程序，收集合并输出和退出码。

    .DESCRIPTION
    以无 BOM 的 UTF-8 控制台编码执行指定程序，把 stdout 与 stderr 合并为一个
    字符串返回，同时保留退出码。执行期间临时设置 GIT_TERMINAL_PROMPT=0、
    GIT_OPTIONAL_LOCKS=0，并把 PSNativeCommandUseErrorActionPreference 关闭，
    使非零退出降级为普通返回值；结束后在 finally 中恢复编码和全部环境变量。
    返回前输出会经 Protect-ReleaseText 脱敏，命令行参数不写入日志。

    .PARAMETER File
    可执行文件名或路径，按当前 PATH 解析。

    .PARAMETER ArgumentList
    参数数组，每项作为一个独立参数传入，不做引号或空格拼接。

    .OUTPUTS
    PSCustomObject，包含：
    Code   - System.Int32，进程退出码；
    Output - System.String，合并并脱敏后的输出。

    .NOTES
    非零退出码不抛异常，由调用方判断。会修改进程级编码和环境变量，
    不应与其他依赖这些设置的操作并发执行。
    #>
    <# 用途：调用外部程序｜风险：由传入命令决定副作用，调用者负责阶段与锁 #>
    $encoding = [Console]::OutputEncoding
    $outputEncodingBefore = $OutputEncoding
    $prompt = $env:GIT_TERMINAL_PROMPT
    $optionalLocks = $env:GIT_OPTIONAL_LOCKS
    $nativePreference = $PSNativeCommandUseErrorActionPreference
    try {
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $OutputEncoding = [Console]::OutputEncoding
        $env:GIT_TERMINAL_PROMPT = '0'
        $env:GIT_OPTIONAL_LOCKS = '0'
        $PSNativeCommandUseErrorActionPreference = $false  # 把“非零退出”降级为普通返回值，交给调用方判断
        $lines = @(& $File @ArgumentList 2>&1)
        $code = $LASTEXITCODE
        return [pscustomobject]@{ Code = $code; Output = Protect-ReleaseText (($lines | ForEach-Object { [string]$_ }) -join "`n") }
    }
    finally {
        [Console]::OutputEncoding = $encoding # 恢复
        $OutputEncoding = $outputEncodingBefore # 恢复
        $env:GIT_TERMINAL_PROMPT = $prompt  # 恢复
        $env:GIT_OPTIONAL_LOCKS = $optionalLocks # 恢复
        $PSNativeCommandUseErrorActionPreference = $nativePreference # 恢复
    }
}

function Get-ReleaseVersion([string]$RepositoryRoot) {
    <#
    .SYNOPSIS
    读取并校验发布版本号。

    .DESCRIPTION
    从 Properties/AssemblyInfo.cs 解析 AssemblyVersion 与 AssemblyFileVersion，
    要求两者都是三段数字版本且完全一致，然后返回该版本号。
    版本只来自源文件，函数不接受参数覆盖。

    .PARAMETER RepositoryRoot
    仓库根目录，函数据此定位 Properties/AssemblyInfo.cs。

    .OUTPUTS
    System.String：形如 2.2.6 的三段版本号。

    .NOTES
    只读。缺少版本属性、格式不是三段或两个版本不一致时，
    通过 Stop-ReleaseOperation 失败；文件本身无法读取时直接抛 IO 异常。
    #>
    $text = [IO.File]::ReadAllText((Join-Path $RepositoryRoot 'Properties/AssemblyInfo.cs'))
    $versions = foreach ($attribute in @('AssemblyVersion', 'AssemblyFileVersion')) {
        $match = [regex]::Match($text, ('\[assembly:\s*' + $attribute + '\("(\d+\.\d+\.\d+)"\)\]'))
        if (-not $match.Success) { Stop-ReleaseOperation "$attribute 必须是三段版本。" }
        $match.Groups[1].Value
    }
    if ($versions[0] -ne $versions[1]) { Stop-ReleaseOperation 'AssemblyVersion 与 AssemblyFileVersion 不一致。' }
    return $versions[0]
}

function Get-ReleaseGiteeConfig([string]$RepositoryRoot, [string[]]$Keys = @('GITEE_TOKEN','GITEE_REPO','MIRROR_BRANCH','MIRROR_TAG_REGEX')) {
    <#
    .SYNOPSIS
    读取 Gitee 镜像配置并登记令牌。

    .DESCRIPTION
    解析 scripts/config/gitee.local，按 KEY=VALUE 逐行读取，忽略空行和 # 开头的行，
    然后校验 $Keys 中每个键都存在且非空，最后返回完整键值表。
    若配置了 GITEE_TOKEN，会把该令牌登记到模块级脱敏列表，之后 Protect-ReleaseText
    即可替换它。
    旧位置 .github/gitee.local 只做存在性检测：存在时在错误信息中提示手动迁移，
    不会读取，也不会自动迁移。

    .PARAMETER RepositoryRoot
    仓库根目录，配置路径相对于它解析。

    .PARAMETER Keys
    必须存在且非空的键名列表。默认要求 GITEE_TOKEN、GITEE_REPO、
    MIRROR_BRANCH、MIRROR_TAG_REGEX。

    .OUTPUTS
    System.Collections.Hashtable：键值表，值均为未转换的字符串。

    .NOTES
    只读文件，但会修改模块级脱敏列表。配置文件缺失或任一必需键为空时失败。
    #>
    $path = Join-Path $RepositoryRoot 'scripts/config/gitee.local'
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        $hint = if (Test-Path -LiteralPath (Join-Path $RepositoryRoot '.github/gitee.local')) { ' 检测到旧配置，请手动迁移到新位置。' } else { '' }
        Stop-ReleaseOperation "缺少 scripts/config/gitee.local；请参照 scripts/config/gitee.local.example 填写。$hint"
    }
    $values = @{}
    foreach ($line in [IO.File]::ReadAllLines($path, [Text.Encoding]::UTF8)) {
        $line = $line.Trim()
        if (-not $line -or $line.StartsWith('#')) { continue }
        $index = $line.IndexOf('=')
        if ($index -gt 0) { $values[$line.Substring(0,$index).Trim()] = $line.Substring($index+1).Trim() }
    }
    if ($values['GITEE_TOKEN']) { $script:Secrets.Add($values['GITEE_TOKEN']) }
    foreach ($key in $Keys) {
        if ([string]::IsNullOrWhiteSpace($values[$key])) { Stop-ReleaseOperation "scripts/config/gitee.local 缺少 $key。" }
    }
    return $values
}

function Get-ReleaseGitHubRelease([string]$Tag) {
    <#
    .SYNOPSIS
    按标签读取 GitHub Release。

    .DESCRIPTION
    调用 gh api 查询 repos/{owner}/{repo}/releases/tags/$Tag，成功时把响应反序列化
    为对象返回。只有错误明确为 HTTP 404 时才返回 $null，表示该标签没有 Release；
    认证失败、限流和其他传输错误按退出码 2 失败。
    返回对象会校验 tag_name 与请求标签一致，否则视为无效响应。

    .PARAMETER Tag
    完整标签名，例如 v2.2.6。

    .OUTPUTS
    GitHub Release 对象；标签不存在时为 $null。

    .NOTES
    只读。依赖 gh 已登录，并由当前目录解析 {owner}/{repo}。
    #>
    $result = Invoke-ReleaseNative 'gh' @('api', "repos/{owner}/{repo}/releases/tags/$Tag")
    if ($result.Code -ne 0) {
        if ($result.Output -match '(?im)(HTTP 404|"status"\s*:\s*"?404"?)') { return $null }
        Stop-ReleaseOperation "读取 GitHub Release $Tag 失败：$($result.Output)" 2
    }
    try { $release = $result.Output | ConvertFrom-Json -ErrorAction Stop }
    catch { Stop-ReleaseOperation "GitHub Release $Tag 返回无效 JSON。" }
    if ($null -eq $release -or [string]$release.tag_name -cne $Tag) {
        Stop-ReleaseOperation "GitHub Release $Tag 返回无效或不匹配的发布对象。"
    }
    return $release
}

function Get-ReleaseRemoteRef([string]$Listing, [string]$Ref) {
    <#
    .SYNOPSIS
    从远端引用列表中读取指定引用指向的提交。

    .DESCRIPTION
    解析 git ls-remote 的 "<sha> <ref>" 行。若存在 "<Ref>^{}"（注解标签的解引用）
    优先返回其提交，否则返回 "<Ref>" 自身的 SHA。引用不存在时返回空字符串。
    GitHub 与 Gitee 的标签、分支核验共用该解析，避免重复实现。

    .PARAMETER Listing
    git ls-remote 的输出文本。

    .PARAMETER Ref
    完整引用名，例如 refs/tags/v2.2.6 或 refs/heads/main。

    .OUTPUTS
    System.String：提交 SHA；未找到时为空字符串。

    .NOTES
    纯文本解析，不访问网络。
    #>
    $commit = ''
    foreach ($line in ($Listing -split '\r?\n')) {
        $parts = $line -split '\s+', 2
        if ($parts.Count -ne 2) { continue }
        if ($parts[1] -ceq "$Ref^{}") { return $parts[0] }
        if ($parts[1] -ceq $Ref) { $commit = $parts[0] }
    }
    return $commit
}

function Normalize-ReleaseText($Value) {
    <#
    .SYNOPSIS
    归一化 Release 文本，用于比较两份内容是否等价。

    .DESCRIPTION
    把 CRLF 和单独的 CR 统一替换为 LF，再去掉末尾空白。
    只用于本地比较，不写回远端。

    .PARAMETER Value
    任意可转为字符串的值；$null 返回空字符串。

    .OUTPUTS
    System.String：归一化后的文本。

    .NOTES
    不处理中间多余空格、大小写或 Markdown 结构差异。
    #>
    if ($null -eq $Value) { return '' }
    return ([string]$Value).Replace("`r`n", "`n").Replace("`r", "`n").TrimEnd()
}

function ConvertTo-ReleaseFlag($Value) {
    <#
    .SYNOPSIS
    把接口返回的布尔字段转换为布尔值。

    .DESCRIPTION
    仅当值的字符串形式去掉首尾空白并忽略大小写后等于 true 或 1 时返回 $true；
    $null、false、0 及其他字符串一律返回 $false。
    用于 GitHub 和 Gitee 返回的 prerelease、draft 等字段。

    .PARAMETER Value
    待转换值，通常来自 JSON，如 $true、$false、1、0、"true"。

    .OUTPUTS
    System.Boolean。

    .NOTES
    宽松解析，不区分“字段缺失”和“显式 false”。
    #>
    return ($null -ne $Value -and ([string]$Value).Trim().ToLowerInvariant() -in @('true','1'))
}

Export-ModuleMember -Function Protect-ReleaseText,Stop-ReleaseOperation,Set-ReleaseStage,Invoke-ReleaseNative,Get-ReleaseVersion,Get-ReleaseGiteeConfig,Get-ReleaseGitHubRelease,Get-ReleaseRemoteRef,Normalize-ReleaseText,ConvertTo-ReleaseFlag
