<#
.SYNOPSIS
使用 Pester 5 在隔离临时目录回归发布与镜像工具，不依赖账号、网络或真实构建工具。
.DESCRIPTION
复制入口和现有模块，真实公共、归档、发布与 Gitee 模块使用模块作用域假命令。
入口进程使用假业务模块验证退出码、锁和只读边界；它们不代表真实远端验收。
所有外部子进程均为当前 pwsh，等待有上限，AfterAll 清理模块和副本。
不读取仓库本机配置，不调用真实 git、gh、curl、MSBuild 或安装器。
.EXAMPLE
pwsh -NoLogo -NoProfile -File scripts/tests/Test-ReleaseTools.ps1
.EXAMPLE
pwsh -NoLogo -NoProfile -Command "Invoke-Pester -Path scripts/tests/Test-ReleaseTools.ps1 -Output Detailed"
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSVersion.Major -ne 7 -or $PSVersionTable.Platform -ne 'Win32NT') {
    throw '回归需要 Windows 上的 PowerShell 7.x。'
}
Import-Module Pester -MinimumVersion 5.0 -ErrorAction Stop

BeforeDiscovery {
    # 参数矩阵和场景表在发现阶段展开，供 It -ForEach 生成独立用例。
    $script:ReleaseInvalidCases = @(
        @{ CaseName='无参数'; Arguments=@() },
        @{ CaseName='未知操作'; Arguments=@('-Action','Invalid') },
        @{ CaseName='Mirror 视为未知操作'; Arguments=@('-Action','Mirror','-Version','2.3.4') },
        @{ CaseName='未知参数'; Arguments=@('-Bogus') },
        @{ CaseName='缺少操作值'; Arguments=@('-Action') },
        @{ CaseName='重复参数'; Arguments=@('-Action','Publish','-Action','Verify') },
        @{ CaseName='Preflight 禁止版本'; Arguments=@('-Action','Preflight','-Version','2.3.4') },
        @{ CaseName='Publish 禁止版本'; Arguments=@('-Action','Publish','-Version','2.3.4') },
        @{ CaseName='Verify 缺版本'; Arguments=@('-Action','Verify') },
        @{ CaseName='两段版本'; Arguments=@('-Action','Verify','-Version','2.3') },
        @{ CaseName='四段版本'; Arguments=@('-Action','Verify','-Version','2.3.4.0') },
        @{ CaseName='路径版本'; Arguments=@('-Action','Verify','-Version','../2.3.4') },
        @{ CaseName='Preflight 禁止 ResetTag'; Arguments=@('-Action','Preflight','-ResetTag') },
        @{ CaseName='Verify 禁止 ResetTag'; Arguments=@('-Action','Verify','-Version','2.3.4','-ResetTag') },
        @{ CaseName='开关错误绑定'; Arguments=@('-Action','Publish','-ResetTag:false') }
    )
    $script:MirrorInvalidCases = @(
        @{ CaseName='无参数'; Arguments=@() },
        @{ CaseName='未知操作'; Arguments=@('-Action','Mirror') },
        @{ CaseName='未知参数'; Arguments=@('-Bogus') },
        @{ CaseName='缺少操作值'; Arguments=@('-Action') },
        @{ CaseName='重复参数'; Arguments=@('-Action','Sync','-Action','Verify','-Version','2.3.4') },
        @{ CaseName='Sync 缺版本'; Arguments=@('-Action','Sync') },
        @{ CaseName='Verify 缺版本'; Arguments=@('-Action','Verify') },
        @{ CaseName='两段版本'; Arguments=@('-Action','Sync','-Version','2.3') },
        @{ CaseName='四段版本'; Arguments=@('-Action','Sync','-Version','2.3.4.0') },
        @{ CaseName='路径版本'; Arguments=@('-Action','Verify','-Version','../2.3.4') },
        @{ CaseName='禁止 ResetTag'; Arguments=@('-Action','Sync','-Version','2.3.4','-ResetTag') }
    )
    $script:ExitCodes = @(@{ Code=1 }, @{ Code=2 }, @{ Code=3 })
    $script:InvalidVersions = @(
        @{ Version='2.3.4'; FileVersion='2.3.5' },
        @{ Version='2.3.4.0'; FileVersion='2.3.4.0' },
        @{ Version='bad'; FileVersion='bad' }
    )
    $script:PreflightModes = @('clean','dirty','stale','network','published') | ForEach-Object { @{ Scenario = $_ } }
    $script:GitHubVerifyScenarios = @('success','archive','digest','network','missingTag','draft','missingRelease') | ForEach-Object { @{ Scenario = $_ } }
    $script:GiteeSyncScenarios = @('success','archive','digest','network','missingTag','draft','missingRelease','assetMismatch') | ForEach-Object { @{ Scenario = $_ } }
    $script:GiteeVerifyScenarios = @('success','archive','network','missingTag','draft','missingRelease','difference','assetMismatch') | ForEach-Object { @{ Scenario = $_ } }
}

Describe '发布与镜像工具' {
    BeforeAll {
        $script:HostPath = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
        $script:SourceScripts = Split-Path $PSScriptRoot -Parent
        $script:TestPath = Join-Path $PSScriptRoot 'Test-ReleaseTools.ps1'
        $script:Sandbox = Join-Path ([IO.Path]::GetTempPath()) ('DB2Sheet 发布 回归 ' + [guid]::NewGuid().ToString('N'))
        $script:Imported = [Collections.Generic.List[object]]::new()

        function Write-FixtureFile([string]$Path, [string]$Text) {
            <# .SYNOPSIS 只写本次沙箱中的测试文件，自动创建其父目录。 #>
            <# 用途：生成假仓库及假模块｜风险：仅覆盖隔离副本 #>
            $full = [IO.Path]::GetFullPath($Path)
            $full.StartsWith($script:Sandbox + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) |
                Should -BeTrue -Because '禁止写入沙箱之外。'
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($full))
            [IO.File]::WriteAllText($full, $Text, [Text.UTF8Encoding]::new($false))
        }

        function Set-FixtureVersion([string]$Root, [string]$Version = '2.3.4', [string]$FileVersion = $Version) {
            <# .SYNOPSIS 创建独立程序集版本输入，不接触应用源码。 #>
            Write-FixtureFile (Join-Path $Root 'Properties/AssemblyInfo.cs') "[assembly: AssemblyVersion(`"$Version`")]`n[assembly: AssemblyFileVersion(`"$FileVersion`")]"
        }

        function Get-TreeSnapshot([string]$Root) {
            <# .SYNOPSIS 记录目录、文件内容和长度，验证只读操作没有持久写入。 #>
            return (@(Get-ChildItem -LiteralPath $Root -Recurse -Force | Sort-Object FullName | ForEach-Object {
                $relative = [IO.Path]::GetRelativePath($Root, $_.FullName)
                if ($_.PSIsContainer) { "D $relative" }
                else { "F $relative $($_.Length) $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash)" }
            }) -join "`n")
        }

        function Invoke-TestProcess([string]$Entry, [string[]]$Arguments = @(), [string]$Directory = $script:Sandbox, [int]$Timeout = 20000) {
            <# .SYNOPSIS 通过真实 pwsh 进程边界收集双流和退出码，超时杀死进程树并释放句柄。 #>
            <# 用途：验证入口实际退出码｜风险：仅执行已复制的测试入口，超时终止测试进程 #>
            $info = [Diagnostics.ProcessStartInfo]::new()
            $info.FileName = $script:HostPath
            $info.WorkingDirectory = $Directory
            $info.UseShellExecute = $false
            $info.RedirectStandardOutput = $true
            $info.RedirectStandardError = $true
            $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
            $info.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
            foreach ($item in @('-NoLogo', '-NoProfile', '-File', $Entry) + $Arguments) { $info.ArgumentList.Add($item) }
            $process = [Diagnostics.Process]::new()
            $process.StartInfo = $info
            try {
                [void]$process.Start()
                $stdout = $process.StandardOutput.ReadToEndAsync()
                $stderr = $process.StandardError.ReadToEndAsync()
                if (-not $process.WaitForExit($Timeout)) { $process.Kill($true); throw '测试入口进程等待超时。' }
                $text = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
                return [pscustomobject]@{ Code = $process.ExitCode; Output = $text }
            }
            finally {
                if ($process.Id -and -not $process.HasExited) { $process.Kill($true); [void]$process.WaitForExit(5000) }
                $process.Dispose()
            }
        }

        function New-EntryFixture([string]$Name, [hashtable]$Scenario = @{}) {
            <# .SYNOPSIS 复制真实入口与公共模块，假业务模块只记录调用及检查锁，不启动外部工具。 #>
            <# 用途：创建入口协议测试副本｜风险：假业务只在沙箱写事件 #>
            $root = Join-Path $script:Sandbox $Name
            [void][IO.Directory]::CreateDirectory((Join-Path $root 'scripts/lib'))
            foreach ($entry in @('release.ps1', 'mirror-gitee.ps1')) {
                Copy-Item -LiteralPath (Join-Path $script:SourceScripts $entry) -Destination (Join-Path $root "scripts/$entry")
            }
            foreach ($module in @('ReleaseCommon.psm1', 'ReleaseArtifacts.psm1')) {
                Copy-Item -LiteralPath (Join-Path $script:SourceScripts "lib/$module") -Destination (Join-Path $root "scripts/lib/$module")
            }
            Set-FixtureVersion $root
            Write-FixtureFile (Join-Path $root 'scenario.json') ($Scenario | ConvertTo-Json)
            $commonPath = Join-Path $root 'scripts/lib/ReleaseCommon.psm1'
            $commonText = [IO.File]::ReadAllText($commonPath)
            Write-FixtureFile $commonPath ($commonText + @'

# 以下仅在测试副本覆盖原生命令，任何真实工具调用立即失败。
function Invoke-ReleaseNative([string]$File, [string[]]$ArgumentList) {
    throw "禁止真实工具调用：$File $($ArgumentList -join ' ')"
}
'@)
            $shared = @'
Import-Module (Join-Path $PSScriptRoot 'ReleaseCommon.psm1') -DisableNameChecking
Import-Module (Join-Path $PSScriptRoot 'ReleaseArtifacts.psm1') -DisableNameChecking
function Invoke-FixtureStep([string]$Root, [string]$Step, [string]$Version, [bool]$ResetTag) {
    $scenario = [IO.File]::ReadAllText((Join-Path $Root 'scenario.json')) | ConvertFrom-Json
    [IO.File]::AppendAllText((Join-Path $Root 'events.txt'), "$Step|$Version|$ResetTag`n")
    if ($Step -in @('publish','sync')) {
        $held = $false
        try { $unexpected = Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $Root); $unexpected.Dispose() }
        catch { $held = $_.Exception.Message -match '另一个发布' }
        if (-not $held) { throw '入口未持有共享操作锁' }
    }
    Set-ReleaseStage "假阶段 $Step 中文"
    if ($scenario.fail -eq $Step) { Stop-ReleaseOperation "假失败 $Step" ([int]$scenario.code) }
}
'@
            $publish = $shared + @'
function Invoke-ReleasePreflight {
    param([string]$RepositoryRoot, [switch]$ResetTag)
    Invoke-FixtureStep $RepositoryRoot 'preflight' '2.3.4' $ResetTag
    return @{ Head=('a' * 40); Version='2.3.4' }
}
function Invoke-ReleasePublish {
    param([string]$RepositoryRoot, [switch]$ResetTag, [string]$ExpectedVersion, [string]$ExpectedHead)
    if ($ExpectedVersion -ne '2.3.4' -or $ExpectedHead -ne ('a' * 40)) { throw '锁内版本/HEAD 绑定未传递' }
    Invoke-FixtureStep $RepositoryRoot 'publish' '2.3.4' $ResetTag
}
Export-ModuleMember -Function Invoke-ReleasePreflight,Invoke-ReleasePublish
'@
            $gitee = $shared + @'
function Invoke-ReleaseGiteeSync {
    param([string]$RepositoryRoot, [string]$Version)
    Invoke-FixtureStep $RepositoryRoot 'sync' $Version $false
}
function Invoke-ReleaseGiteeVerify {
    param([string]$RepositoryRoot, [string]$Version)
    Invoke-FixtureStep $RepositoryRoot 'gitee-verify' $Version $false
}
Export-ModuleMember -Function Invoke-ReleaseGiteeSync,Invoke-ReleaseGiteeVerify
'@
            $verify = $shared + @'
function Invoke-ReleaseVerify {
    param([string]$RepositoryRoot, [string]$Version)
    Invoke-FixtureStep $RepositoryRoot 'verify' $Version $false
}
Export-ModuleMember -Function Invoke-ReleaseVerify
'@
            Write-FixtureFile (Join-Path $root 'scripts/lib/ReleasePublish.psm1') $publish
            Write-FixtureFile (Join-Path $root 'scripts/lib/ReleaseGitee.psm1') $gitee
            Write-FixtureFile (Join-Path $root 'scripts/lib/ReleaseVerify.psm1') $verify
            return $root
        }

        function Assert-True([bool]$Condition, [string]$Because) {
            <# .SYNOPSIS 条件不满足时产生 Pester 断言失败。 #>
            $Condition | Should -BeTrue -Because $Because
        }

        function Assert-Equal($Expected, $Actual, [string]$Because) {
            <# .SYNOPSIS 比较标量或序列的 JSON 表示，报告可定位的差异。 #>
            $expectedJson = $Expected | ConvertTo-Json -Depth 12 -Compress
            $actualJson = $Actual | ConvertTo-Json -Depth 12 -Compress
            $actualJson | Should -Be $expectedJson -Because $Because
        }

        function Assert-Throws([scriptblock]$Body, [string]$Pattern, [int]$Code = -1) {
            <# .SYNOPSIS 验证异常文本与可选结构化退出码，绝不吞掉断言失败。 #>
            $caught = $null
            try { & $Body | Out-Null } catch { $caught = $_.Exception }
            $caught | Should -Not -BeNullOrEmpty -Because '预期失败，但操作成功。'
            $caught.Message | Should -Match $Pattern -Because "异常不匹配 $Pattern"
            if ($Code -ge 0) { $caught.Data['ExitCode'] | Should -Be $Code -Because '结构化退出码' }
        }

        [void][IO.Directory]::CreateDirectory($script:Sandbox)
        $script:RealRoot = Join-Path $script:Sandbox '真实模块 副本'
        [void][IO.Directory]::CreateDirectory((Join-Path $script:RealRoot 'scripts/lib'))
        $script:ModulePaths = @(Get-ChildItem -LiteralPath (Join-Path $script:SourceScripts 'lib') -Filter '*.psm1' -File)
        foreach ($file in $script:ModulePaths) { Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $script:RealRoot 'scripts/lib') }
        Set-FixtureVersion $script:RealRoot
        $script:Common = Import-Module (Join-Path $script:RealRoot 'scripts/lib/ReleaseCommon.psm1') -PassThru -DisableNameChecking
        $script:Artifacts = Import-Module (Join-Path $script:RealRoot 'scripts/lib/ReleaseArtifacts.psm1') -PassThru -DisableNameChecking
        $script:Imported.Add($script:Common)
        $script:Imported.Add($script:Artifacts)

        $script:ArchiveRoot = Join-Path $script:Sandbox '归档 独立'
        $script:Payload = Join-Path $script:Sandbox '制品 空格.zip'
        Write-FixtureFile $script:Payload 'immutable payload'
        [void][IO.Directory]::CreateDirectory($script:ArchiveRoot)
        $script:Commit = 'a' * 40
        $script:Archive = & $script:Artifacts { param($r,$c,$f) New-ReleaseArtifactArchive $r '2.3.4' $c @($f) } $script:ArchiveRoot $script:Commit $script:Payload
    }

    AfterAll {
        foreach ($module in $script:Imported) { Remove-Module $module -Force -ErrorAction SilentlyContinue }
        if (Test-Path -LiteralPath $script:Sandbox) { Remove-Item -LiteralPath $script:Sandbox -Recurse -Force }
    }

    Context '脚本解析' {
        It '所有现有脚本通过 AST 解析' {
            foreach ($path in @((Join-Path $script:SourceScripts 'release.ps1'), (Join-Path $script:SourceScripts 'mirror-gitee.ps1'), $script:TestPath) + @($script:ModulePaths.FullName)) {
                $tokens = $null; $errors = $null
                [void][Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
                @($errors).Count | Should -Be 0 -Because "解析 $path：$($errors -join '; ')"
            }
        }
    }

    Context '公共模块' {
        It '真实模块导入不调用工具、不联网、不写文件、不改变位置或环境' {
            $before = Get-TreeSnapshot $script:RealRoot
            $location = (Get-Location).Path
            $prompt = $env:GIT_TERMINAL_PROMPT
            # 导入在受限子作用域进行，函数优先于原生命令；接口命令也全部拒绝。
            & {
                function git { throw '导入不应调用 git' }
                function gh { throw '导入不应调用 gh' }
                function curl.exe { throw '导入不应调用 curl' }
                function Invoke-WebRequest { throw '导入不应联网' }
                function Invoke-RestMethod { throw '导入不应联网' }
                function Start-Process { throw '导入不应启动进程' }
                foreach ($file in $script:ModulePaths) {
                    $module = Import-Module (Join-Path $script:RealRoot "scripts/lib/$($file.Name)") -PassThru -DisableNameChecking
                    $script:Imported.Add($module)
                }
            }
            (Get-TreeSnapshot $script:RealRoot) | Should -Be $before -Because '导入不得改变文件树'
            (Get-Location).Path | Should -Be $location -Because '导入不得改变当前位置'
            Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT '导入后的环境变量'
        }

        It '版本读取接受有效版本，不依赖 cwd' {
            (& $script:Common { param($r) Get-ReleaseVersion $r } $script:RealRoot) | Should -Be '2.3.4'
        }

        It '版本读取拒绝无效组合：<Version> / <FileVersion>' -ForEach $script:InvalidVersions {
            try {
                Set-FixtureVersion $script:RealRoot $Version $FileVersion
                Assert-Throws { & $script:Common { param($r) Get-ReleaseVersion $r } $script:RealRoot } '版本|Version' 3
            }
            finally { Set-FixtureVersion $script:RealRoot }
        }

        It '远端引用解析优先注解标签提交，缺失返回空串' {
            $listing = "aaa`trefs/tags/v1.2.3`nbbb`trefs/tags/v1.2.3^{}`nccc`trefs/heads/main`nddd`trefs/tags/v1.2.4"
            (& $script:Common { param($l) Get-ReleaseRemoteRef $l 'refs/tags/v1.2.3' } $listing) | Should -Be 'bbb' -Because '优先解引用提交'
            (& $script:Common { param($l) Get-ReleaseRemoteRef $l 'refs/heads/main' } $listing) | Should -Be 'ccc' -Because '分支提交'
            (& $script:Common { param($l) Get-ReleaseRemoteRef $l 'refs/tags/v1.2.4' } $listing) | Should -Be 'ddd' -Because '轻量标签'
            (& $script:Common { param($l) Get-ReleaseRemoteRef $l 'refs/tags/v9.9.9' } $listing) | Should -Be '' -Because '缺失引用'
        }

        It '新配置缺失、旧配置只提示手动迁移、不读取环境变量' {
            $oldToken = $env:GITEE_TOKEN
            try {
                $env:GITEE_TOKEN = 'environment-must-not-be-used'
                Assert-Throws { & $script:Common { param($r) Get-ReleaseGiteeConfig $r } $script:RealRoot } '缺少 scripts/config/gitee.local' 3
                Write-FixtureFile (Join-Path $script:RealRoot '.github/gitee.local') 'GITEE_TOKEN=old-secret-must-not-leak'
                $before = Get-TreeSnapshot $script:RealRoot
                Assert-Throws { & $script:Common { param($r) Get-ReleaseGiteeConfig $r } $script:RealRoot } '手动迁移' 3
                (Get-TreeSnapshot $script:RealRoot) | Should -Be $before -Because '迁移提示不得复制或改写配置'
                Test-Path -LiteralPath (Join-Path $script:RealRoot 'scripts/config/gitee.local') | Should -BeFalse -Because '不应自动迁移'
            }
            finally { $env:GITEE_TOKEN = $oldToken }
        }

        It '配置按操作校验、保留等号、脱敏原文/编码/认证 URL/请求参数' {
            $secret = 'fake+token/=with=equals'
            Write-FixtureFile (Join-Path $script:RealRoot 'scripts/config/gitee.local') "# 假凭据`nGITEE_TOKEN=$secret`nGITEE_REPO=owner/repo`n"
            $config = & $script:Common { param($r) Get-ReleaseGiteeConfig $r @('GITEE_TOKEN','GITEE_REPO') } $script:RealRoot
            $config.GITEE_TOKEN | Should -Be $secret -Because '令牌值保留等号'
            Assert-Throws { & $script:Common { param($r) Get-ReleaseGiteeConfig $r } $script:RealRoot } 'MIRROR_BRANCH' 3
            $safe = & $script:Common { param($s) Protect-ReleaseText "$s $([uri]::EscapeDataString($s)) https://user:password@example.invalid access_token=unknown-token&x=1" } $secret
            foreach ($forbidden in @($secret, [uri]::EscapeDataString($secret), 'user:password', 'unknown-token')) {
                $safe.Contains($forbidden) | Should -BeFalse -Because '脱敏文本不得泄漏凭据'
            }
        }

        It '公共执行器通过假 pwsh 脚本保留双流 UTF-8、退出码并恢复环境与编码' {
            $native = Join-Path $script:Sandbox '假工具 空格 中文.ps1'
            Write-FixtureFile $native "[Console]::Out.WriteLine('中文 stdout'); [Console]::Error.WriteLine('中文 stderr'); exit 17"
            $prompt = $env:GIT_TERMINAL_PROMPT
            $encoding = [Console]::OutputEncoding
            $outputBefore = $OutputEncoding
            $preference = $PSNativeCommandUseErrorActionPreference
            $result = & $script:Common { param($hostFile,$file) Invoke-ReleaseNative $hostFile @('-NoLogo','-NoProfile','-File',$file) } $script:HostPath $native
            Assert-Equal 17 $result.Code '原生进程退出码'
            Assert-True ($result.Output -match '中文 stdout' -and $result.Output -match '中文 stderr') '未完整保留 UTF-8 双流'
            Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT '恢复提示环境'
            Assert-Equal $encoding.CodePage ([Console]::OutputEncoding.CodePage) '恢复控制台编码'
            Assert-Equal $outputBefore.CodePage $OutputEncoding.CodePage '恢复管道编码'
            Assert-Equal $preference $PSNativeCommandUseErrorActionPreference '恢复原生错误偏好'
            Assert-Throws { & $script:Common { Invoke-ReleaseNative 'definitely-not-a-real-release-tool-54321' @() } } 'not recognized|无法|找不到|不会被识别'
            Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT '异常后恢复环境'
        }

        It 'GitHub 仅明确 404 视为不存在，网络/认证/坏 JSON 不得降级' {
            & $script:Common {
                $script:OriginalNative = ${function:Invoke-ReleaseNative}
                function script:Invoke-ReleaseNative { param($File, $ArgumentList) throw '禁止真实工具调用' }
            }
            try {
                $fakeResult = @{ Code=1; Output='' }
                Mock Invoke-ReleaseNative -ModuleName $script:Common.Name { return $fakeResult }
                foreach ($text in @('HTTP 404', '{"status":404}')) {
                    $fakeResult.Output = $text
                    $value = & $script:Common { Get-ReleaseGitHubRelease 'v2.3.4' }
                    Assert-True ($null -eq $value) '明确 404 应为空'
                }
                foreach ($text in @('HTTP 401','connection timed out','HTTP 403')) {
                    $fakeResult.Output = $text
                    Assert-Throws { & $script:Common { Get-ReleaseGitHubRelease 'v2.3.4' } } '读取 GitHub' 2
                }
                $fakeResult.Code = 0; $fakeResult.Output = 'not json'
                Assert-Throws { & $script:Common { Get-ReleaseGitHubRelease 'v2.3.4' } } '无效 JSON' 3
                Should -Invoke Invoke-ReleaseNative -ModuleName $script:Common.Name -Times 6 -Exactly -ParameterFilter {
                    $File -eq 'gh' -and $ArgumentList.Count -eq 2 -and
                    $ArgumentList[0] -eq 'api' -and $ArgumentList[1] -eq 'repos/{owner}/{repo}/releases/tags/v2.3.4'
                }
            }
            finally { & $script:Common { ${function:script:Invoke-ReleaseNative} = $script:OriginalNative } }
        }
    }

    Context 'Gitee HTTP 资源' {
        BeforeAll {
            $script:GiteeHttp = Import-Module (Join-Path $script:RealRoot 'scripts/lib/ReleaseGitee.psm1') -PassThru -DisableNameChecking
            $script:Imported.Add($script:GiteeHttp)
            & $script:GiteeHttp {
                $script:HttpOriginalNative = ${function:Invoke-ReleaseNative}
                function script:Invoke-ReleaseNative {
                    param($File,$ArgumentList)
                    $index = [Array]::IndexOf($ArgumentList, '-o')
                    [IO.File]::WriteAllText($ArgumentList[$index + 1], $script:HttpBody, [Text.UTF8Encoding]::new($false))
                    return @{ Code=0; Output=$script:HttpStatus }
                }
            }
        }
        AfterAll { & $script:GiteeHttp { ${function:script:Invoke-ReleaseNative} = $script:HttpOriginalNative } }

        It 'Gitee 404 与 HTTP 200 的 JSON null 视为缺失，坏 JSON 不得降级' {
            $context = @{ Api='https://example.invalid/api'; Token='token'; TokenArguments=@('--data-urlencode','access_token=token') }
            foreach ($pair in @(@('200','null'), @('404',''))) {
                $value = & $script:GiteeHttp { param($s,$b) $script:HttpStatus=$s; $script:HttpBody=$b; Get-GiteeResource $context '/releases/tags/v1.2.3' } $pair[0] $pair[1]
                Assert-True ($null -eq $value) 'HTTP 404 或 200 null 应视为缺失'
            }
            Assert-Throws { & $script:GiteeHttp { $script:HttpStatus='200'; $script:HttpBody='not json'; Get-GiteeResource $context '/releases/tags/v1.2.3' } } '无法解析' 2
        }
    }

    Context '归档与附件' {
        It '真实归档复用、禁止覆盖/提交冲突' {
            $before = Get-TreeSnapshot $script:ArchiveRoot
            $again = & $script:Artifacts { param($r,$c) Get-VerifiedReleaseArchive $r '2.3.4' $c } $script:ArchiveRoot $script:Commit
            Assert-Equal $script:Archive.Files[0].Sha256 $again.Files[0].Sha256 '复用同一摘要'
            Assert-Equal $before (Get-TreeSnapshot $script:ArchiveRoot) '验证只读'
            Assert-Throws { & $script:Artifacts { param($r,$c,$f) New-ReleaseArtifactArchive $r '2.3.4' $c @($f) } $script:ArchiveRoot $script:Commit $script:Payload } '复用'
            Assert-Throws { & $script:Artifacts { param($r) Get-VerifiedReleaseArchive $r '2.3.4' ('b' * 40) } $script:ArchiveRoot } '不能用于提交'
            Assert-Equal $before (Get-TreeSnapshot $script:ArchiveRoot) '冲突不覆盖归档'
        }

        It '归档拒绝同长度篡改、额外文件、路径穿越、重复附件及缺失清单' {
            $archivePath = Join-Path $script:ArchiveRoot 'v2.3.4'
            $filePath = Join-Path $archivePath ([IO.Path]::GetFileName($script:Payload))
            $manifestPath = Join-Path $archivePath 'manifest.json'
            $original = [IO.File]::ReadAllText($manifestPath)
            $bytes = [IO.File]::ReadAllBytes($filePath)
            try {
                $altered = $bytes.Clone(); $altered[0] = $altered[0] -bxor 1
                [IO.File]::WriteAllBytes($filePath, $altered)
                Assert-Throws { & $script:Artifacts { param($r) Get-VerifiedReleaseArchive $r '2.3.4' } $script:ArchiveRoot } 'SHA-256'
                [IO.File]::WriteAllBytes($filePath, $bytes)
                Write-FixtureFile (Join-Path $archivePath 'extra.txt') 'extra'
                Assert-Throws { & $script:Artifacts { param($r) Get-VerifiedReleaseArchive $r '2.3.4' } $script:ArchiveRoot } '清单之外'
                Remove-Item -LiteralPath (Join-Path $archivePath 'extra.txt')
                $manifest = $original | ConvertFrom-Json
                $manifest.assets[0].name = '../escape.zip'
                Write-FixtureFile $manifestPath ($manifest | ConvertTo-Json -Depth 8)
                Assert-Throws { & $script:Artifacts { param($r) Get-VerifiedReleaseArchive $r '2.3.4' } $script:ArchiveRoot } '非法|重复'
                $manifest = $original | ConvertFrom-Json
                $manifest.assets = @($manifest.assets[0], $manifest.assets[0])
                Write-FixtureFile $manifestPath ($manifest | ConvertTo-Json -Depth 8)
                Assert-Throws { & $script:Artifacts { param($r) Get-VerifiedReleaseArchive $r '2.3.4' } $script:ArchiveRoot } '非法|重复'
                Remove-Item -LiteralPath $manifestPath
                Assert-Throws { & $script:Artifacts { param($r) Get-VerifiedReleaseArchive $r '2.3.4' } $script:ArchiveRoot } '缺少 manifest'
            }
            finally { Write-FixtureFile $manifestPath $original; [IO.File]::WriteAllBytes($filePath, $bytes) }
        }

        It '附件映射兼容两种字段、名称不区分大小写并拒绝无效输入' {
            $left = & $script:Artifacts { param($files) Get-ReleaseAssetMap $files } @(@{ name='A.zip'; size=1 }, @{ name='b.zip'; size='2' })
            $right = & $script:Artifacts { param($files) Get-ReleaseAssetMap $files } @(@{ file_name='a.ZIP'; file_size=1 }, @{ file_name='B.zip'; file_size=2 })
            Assert-Equal 2 $left.Count '映射数量'
            Assert-True ($left.ContainsKey('a.zip') -and $left.ContainsKey('B.ZIP')) '名称应按不区分大小写保存和查找'
            Assert-True (& $script:Artifacts { param($l,$r) Test-ReleaseAssetMapEqual $l $r } $left $right) '名称和字节数一致应相等'
            $sameDifference = & $script:Artifacts { param($l,$r) Get-ReleaseAssetMapDifference $l $r } $left $right
            Assert-True (-not $sameDifference.CountDifferent -and @($sameDifference.Names).Count -eq 0) '相同映射不应有差异'
            $different = & $script:Artifacts { param($files) Get-ReleaseAssetMap $files } @(@{ name='a.zip'; size=9 }, @{ name='b.zip'; size=2 })
            Assert-True (-not (& $script:Artifacts { param($l,$r) Test-ReleaseAssetMapEqual $l $r } $left $different)) '字节数不同应拒绝'
            $sizeDifference = & $script:Artifacts { param($l,$r) Get-ReleaseAssetMapDifference $l $r } $left $different
            Assert-True (-not $sizeDifference.CountDifferent -and (@($sizeDifference.Names) -contains 'a.zip')) '应报告大小不同的名称'
            $extra = & $script:Artifacts { param($files) Get-ReleaseAssetMap $files } @(@{ name='a.zip'; size=1 }, @{ name='b.zip'; size=2 }, @{ name='c.zip'; size=3 })
            $countDifference = & $script:Artifacts { param($l,$r) Get-ReleaseAssetMapDifference $l $r } $extra $left
            Assert-True ($countDifference.CountDifferent -and (@($countDifference.Names) -contains 'c.zip')) '应报告数量差异和多余名称'
            foreach ($files in @(
                @(@{ name='same.zip'; size=1 }, @{ name='SAME.zip'; size=1 }),
                @(@{ name=''; size=1 }),
                @(@{ name='x.zip'; size='abc' })
            )) {
                $value = & $script:Artifacts { param($inputFiles) Get-ReleaseAssetMap $inputFiles } $files
                Assert-True ($null -eq $value) '空名、重复名或非数字大小应返回 $null'
            }
        }

        It '远端附件摘要、大小、缺失及多余附件冲突必须拒绝' {
            $file = $script:Archive.Files[0]
            $remote = [pscustomobject]@{ name=$file.Name; size=$file.Size; digest="sha256:$($file.Sha256)" }
            & $script:Artifacts { param($a,$r) Assert-ReleaseAssetsMatchArchive $a @($r) '假远端' -RequireDigest } $script:Archive $remote
            $remote.digest = 'sha256:' + ('0' * 64)
            Assert-Throws { & $script:Artifacts { param($a,$r) Assert-ReleaseAssetsMatchArchive $a @($r) '假远端' -RequireDigest } $script:Archive $remote } 'SHA-256'
            $remote.digest = ''
            Assert-Throws { & $script:Artifacts { param($a,$r) Assert-ReleaseAssetsMatchArchive $a @($r) '假远端' -RequireDigest } $script:Archive $remote } '没有提供'
            & $script:Artifacts { param($a,$r) Assert-ReleaseAssetsMatchArchive $a @($r) '仅名称大小' } $script:Archive $remote
            $remote.size++
            Assert-Throws { & $script:Artifacts { param($a,$r) Assert-ReleaseAssetsMatchArchive $a @($r) '假远端' } $script:Archive $remote } '大小'
            $remote.name = 'unexpected.zip'
            Assert-Throws { & $script:Artifacts { param($a,$r) Assert-ReleaseAssetsMatchArchive $a @($r) '假远端' } $script:Archive $remote } '归档之外'
        }

        It '真实附件校验空远端集合允许补齐，不允许缺失时拒绝' {
            & $script:Artifacts { param($a) Assert-ReleaseAssetsMatchArchive -Archive $a -RemoteAssets @() -RemoteName '空 Release' -RequireDigest -AllowMissing } $script:Archive
            Assert-Throws { & $script:Artifacts { param($a) Assert-ReleaseAssetsMatchArchive -Archive $a -RemoteAssets @() -RemoteName '空 Release' -RequireDigest } $script:Archive } '附件数量|缺少归档附件'
        }

        It '有效托管 PE 的 EXE 版本校验、封存和再次读取' {
            $dll = Join-Path $script:Sandbox '假安装包版本.dll'
            $exe = Join-Path $script:Sandbox '假安装包版本.exe'
            $typeName = 'ReleaseFixture' + [guid]::NewGuid().ToString('N')
            $definition = @"
using System.Reflection;
[assembly: AssemblyVersion("2.3.4")]
[assembly: AssemblyFileVersion("2.3.4")]
[assembly: AssemblyInformationalVersion("2.3.4")]
public sealed class $typeName { }
"@
            Add-Type -TypeDefinition $definition -OutputAssembly $dll -OutputType Library
            # Add-Type 的 DLL 仅含托管版本元数据；重命名为 EXE 后 Win32 API 不回退读取它。
            # 用已加载的同一 Roslyn 编译器补入默认 Win32 版本资源，仍不调用外部构建工具。
            $syntax = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($definition)
            $reference = [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile([object].Assembly.Location)
            $options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
            $compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($typeName, [Microsoft.CodeAnalysis.SyntaxTree[]]@($syntax), [Microsoft.CodeAnalysis.MetadataReference[]]@($reference), $options)
            $resource = $compilation.CreateDefaultWin32Resources($true, $false, $null, $null)
            $output = [IO.File]::Create($dll)
            try {
                $emitted = $compilation.Emit($output, $null, $null, $resource)
                Assert-True $emitted.Success "假 PE 编译失败：$($emitted.Diagnostics -join ';')"
            }
            finally { $output.Dispose(); $resource.Dispose() }
            Copy-Item -LiteralPath $dll -Destination $exe
            Assert-Equal '2.3.4' ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion) '假 PE 产品版本'
            $peRoot = Join-Path $script:Sandbox '有效 PE 归档'
            $lock = & $script:Artifacts { param($r) Enter-ReleaseOperationLock $r } $peRoot
            try {
                $archive = & $script:Artifacts { param($r,$f) New-ReleaseArtifactArchive $r '2.3.4' ('a' * 40) @($f) } $peRoot $exe
                Assert-Equal '2.3.4' $archive.Files[0].ProductVersion '封存后的产品版本'
                $before = Get-TreeSnapshot $archive.Path
                $verified = & $script:Artifacts { param($r) Get-VerifiedReleaseArchive $r '2.3.4' ('a' * 40) } $peRoot
                Assert-Equal $archive.Files[0].Sha256 $verified.Files[0].Sha256 'EXE 再次校验摘要'
                Assert-Equal $before (Get-TreeSnapshot $archive.Path) 'EXE 校验只读'
            }
            finally { $lock.Dispose() }
        }

        It '真实锁竞争、finally 释放、失败封存清理暂存目录' {
            $lock = & $script:Artifacts { param($r) Enter-ReleaseOperationLock $r } $script:ArchiveRoot
            try { Assert-Throws { & $script:Artifacts { param($r) Enter-ReleaseOperationLock $r } $script:ArchiveRoot } '另一个发布' }
            finally { $lock.Dispose() }
            $lock = & $script:Artifacts { param($r) Enter-ReleaseOperationLock $r } $script:ArchiveRoot
            $lock.Dispose()
            $badExe = Join-Path $script:Sandbox '无版本.exe'
            Write-FixtureFile $badExe 'not an executable'
            Assert-Throws { & $script:Artifacts { param($r,$f) New-ReleaseArtifactArchive $r '2.3.5' ('a' * 40) @($f) } $script:ArchiveRoot $badExe } 'ProductVersion'
            Assert-Equal 0 @(Get-ChildItem -LiteralPath $script:ArchiveRoot -Filter '.staging-*' -Force).Count '失败暂存目录清理'
            Assert-True (-not (Test-Path -LiteralPath (Join-Path $script:ArchiveRoot 'v2.3.5'))) '失败不得留下最终归档'
        }
    }

    Context '入口参数与锁' {
        BeforeAll {
            $script:EntryRoot = New-EntryFixture '入口 中文 spaces'
            $script:Entry = Join-Path $script:EntryRoot 'scripts/release.ps1'
            $script:MirrorRoot = New-EntryFixture '镜像入口 中文 spaces'
            $script:MirrorEntry = Join-Path $script:MirrorRoot 'scripts/mirror-gitee.ps1'
        }

        It '发布入口参数进程退出码 3：<CaseName>' -ForEach $script:ReleaseInvalidCases {
            $before = Get-TreeSnapshot $script:EntryRoot
            $result = Invoke-TestProcess $script:Entry $Arguments
            $result.Code | Should -Be 3 -Because $CaseName
            (Get-TreeSnapshot $script:EntryRoot) | Should -Be $before -Because '非法参数不能触发工具、业务或持久写入'
        }

        It '镜像入口参数进程退出码 3：<CaseName>' -ForEach $script:MirrorInvalidCases {
            $before = Get-TreeSnapshot $script:MirrorRoot
            $result = Invoke-TestProcess $script:MirrorEntry $Arguments
            $result.Code | Should -Be 3 -Because $CaseName
            (Get-TreeSnapshot $script:MirrorRoot) | Should -Be $before -Because '非法参数不能触发工具、业务或持久写入'
        }

        It '有效发布入口参数矩阵、任意 cwd 与中文空格路径' {
            foreach ($arguments in @(
                @('-Action','Preflight'),
                @('-Action','Publish','-ResetTag'),
                @('-Action','Verify','-Version','1.2.3')
            )) {
                $result = Invoke-TestProcess $script:Entry $arguments
                $result.Code | Should -Be 0 -Because $result.Output
            }
            $events = [IO.File]::ReadAllText((Join-Path $script:EntryRoot 'events.txt'))
            $events.Contains('preflight|2.3.4|False') | Should -BeTrue -Because '默认预检绑定'
            $events.Contains('publish|2.3.4|True') | Should -BeTrue -Because 'ResetTag 应绑定业务参数'
            $events.Contains('verify|1.2.3|False') | Should -BeTrue -Because '应传入显式历史版本'
            $events.Contains('sync|') | Should -BeFalse -Because '发布入口不得调用 Gitee 同步'
            Test-Path -LiteralPath (Join-Path $script:EntryRoot 'Logs') | Should -BeFalse -Because '入口不能创建持久日志'
        }

        It '有效镜像入口参数矩阵、Sync 取锁且 Verify 不取锁' {
            foreach ($arguments in @(
                @('-Action','Sync','-Version','1.2.3'),
                @('-Action','Verify','-Version','1.2.3')
            )) {
                $result = Invoke-TestProcess $script:MirrorEntry $arguments
                $result.Code | Should -Be 0 -Because $result.Output
            }
            $events = [IO.File]::ReadAllText((Join-Path $script:MirrorRoot 'events.txt'))
            $events.Contains('sync|1.2.3|False') | Should -BeTrue -Because 'Sync 应按显式版本执行'
            $events.Contains('gitee-verify|1.2.3|False') | Should -BeTrue -Because 'Gitee Verify 应按显式版本执行'
        }

        It '发布业务失败映射真实进程退出码 <Code>' -ForEach $script:ExitCodes {
            $root = New-EntryFixture "发布退出码 $Code" @{ fail='verify'; code=$Code }
            $result = Invoke-TestProcess (Join-Path $root 'scripts/release.ps1') @('-Action','Verify','-Version','1.2.3')
            $result.Code | Should -Be $Code -Because $result.Output
        }

        It '镜像业务失败映射真实进程退出码 <Code>' -ForEach $script:ExitCodes {
            $root = New-EntryFixture "镜像退出码 $Code" @{ fail='sync'; code=$Code }
            $result = Invoke-TestProcess (Join-Path $root 'scripts/mirror-gitee.ps1') @('-Action','Sync','-Version','1.2.3')
            $result.Code | Should -Be $Code -Because $result.Output
        }

        It 'Publish 不再自动镜像并输出下一步命令，且释放锁' {
            $root = New-EntryFixture '发布成功'
            $result = Invoke-TestProcess (Join-Path $root 'scripts/release.ps1') @('-Action','Publish')
            Assert-Equal 0 $result.Code $result.Output
            Assert-True ($result.Output -match 'mirror-gitee\.ps1 -Action Sync -Version 2\.3\.4') '缺少可复制的镜像命令'
            $events = [IO.File]::ReadAllLines((Join-Path $root 'events.txt'))
            Assert-Equal @('preflight','publish') @($events | ForEach-Object { ($_ -split '\|')[0] }) '发布调用顺序'
            $lock = & $script:Artifacts { param($r) Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $r) } $root
            $lock.Dispose()
        }

        It '发布入口锁竞争拒绝业务且不释放别人的锁' {
            $root = New-EntryFixture '发布锁竞争'
            $lock = & $script:Artifacts { param($r) Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $r) } $root
            try {
                $result = Invoke-TestProcess (Join-Path $root 'scripts/release.ps1') @('-Action','Publish')
                Assert-Equal 3 $result.Code $result.Output
                $events = if (Test-Path -LiteralPath (Join-Path $root 'events.txt')) { [IO.File]::ReadAllText((Join-Path $root 'events.txt')) } else { '' }
                Assert-True ($events -notmatch 'publish\|') '锁竞争不应执行发布'
                Assert-Throws { & $script:Artifacts { param($r) Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $r) } $root } '另一个发布'
            }
            finally { $lock.Dispose() }
        }

        It '镜像入口锁竞争拒绝 Sync，Verify 只读不取锁' {
            $root = New-EntryFixture '镜像锁竞争'
            $lock = & $script:Artifacts { param($r) Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $r) } $root
            try {
                $sync = Invoke-TestProcess (Join-Path $root 'scripts/mirror-gitee.ps1') @('-Action','Sync','-Version','1.2.3')
                Assert-Equal 3 $sync.Code $sync.Output
                Assert-True (-not (Test-Path -LiteralPath (Join-Path $root 'events.txt'))) '锁竞争不应执行同步'
                $verify = Invoke-TestProcess (Join-Path $root 'scripts/mirror-gitee.ps1') @('-Action','Verify','-Version','1.2.3')
                Assert-Equal 0 $verify.Code $verify.Output
                Assert-True ([IO.File]::ReadAllText((Join-Path $root 'events.txt')).Contains('gitee-verify|1.2.3')) 'Verify 应只读执行'
                Assert-Throws { & $script:Artifacts { param($r) Enter-ReleaseOperationLock (Get-ReleaseArchiveRoot $r) } $root } '另一个发布'
            }
            finally { $lock.Dispose() }
        }
    }

    Context 'ReleasePublish 模块' {
        BeforeAll {
            $script:PublishModule = Import-Module (Join-Path $script:RealRoot 'scripts/lib/ReleasePublish.psm1') -PassThru -DisableNameChecking
            $script:Imported.Add($script:PublishModule)
            & $script:PublishModule {
                $script:Mode = 'clean'
                $script:Calls = [Collections.Generic.List[string]]::new()
                function script:Get-Command { param($Name,$ErrorAction) if ($Name -in @('git','gh')) { return @{ Name=$Name } }; throw "禁止依赖 $Name" }
                function script:Get-ReleaseGiteeConfig { throw '发布不得读取 Gitee 配置' }
                function script:Get-ReleaseGitHubRelease {
                    param($Tag)
                    if ($script:Mode -eq 'network') { Stop-ReleaseOperation '假网络失败' 2 }
                    if ($script:Mode -eq 'published') { return @{ assets=@() } }
                    return $null
                }
                function script:Invoke-ReleaseNative {
                    param($File,$ArgumentList)
                    $command = "$File $($ArgumentList -join ' ')"
                    $script:Calls.Add($command)
                    $text = ''; $code = 0
                    switch -Regex ($command) {
                        '^git status --porcelain$' { if ($script:Mode -eq 'dirty') { $text=' M file' }; break }
                        '^git rev-parse --abbrev-ref HEAD$' { $text='main'; break }
                        '^git rev-parse HEAD$' { $text='a' * 40; break }
                        '^gh auth status$' { break }
                        '^git ls-remote origin refs/heads/main$' { $text=('a' * 40) + "`trefs/heads/main"; break }
                        '^git ls-remote --tags origin ' { break }
                        '^git show-ref --verify --quiet ' { $code=if ($script:Mode -eq 'stale') { 0 } else { 1 }; break }
                        '^git rev-parse v2.3.4\^\{commit\}$' { $text='b' * 40; break }
                        '^git cat-file -t ' { $text='commit'; break }
                        default { throw "未声明工具调用：$command" }
                    }
                    return [pscustomobject]@{ Code=$code; Output=$text }
                }
                function script:Get-PublishBuildTools { param($RepositoryRoot,$Version) $script:Calls.Add('fake build-tool inspection'); return @{ Project='fake only' } }
            }
        }

        Context '预检' {
            It '真实 Preflight 只读且不读取 Gitee：<Scenario>' -ForEach $script:PreflightModes {
                & $script:PublishModule { param($m) $script:Mode=$m; $script:Calls.Clear() } $Scenario
                $before = Get-TreeSnapshot $script:RealRoot
                $location = (Get-Location).Path
                if ($Scenario -eq 'clean') {
                    $context = & $script:PublishModule { param($r) Invoke-ReleasePreflight $r } $script:RealRoot
                    Assert-Equal '2.3.4' $context.Version '版本上下文'
                    Assert-True ($null -ne $context.BuildTools -and $null -eq $context.Archive) '预检无需尚未生成的制品'
                }
                else {
                    $pattern = switch ($Scenario) { dirty { '未提交' }; stale { 'ResetTag' }; network { '假网络' }; published { '缺少原始版本归档' } }
                    Assert-Throws { & $script:PublishModule { param($r) Invoke-ReleasePreflight $r } $script:RealRoot } $pattern
                }
                Assert-Equal $before (Get-TreeSnapshot $script:RealRoot) '预检文件树、安装输入及伪 refs 不变'
                Assert-Equal $location (Get-Location).Path '预检恢复 cwd'
                $calls = & $script:PublishModule { $script:Calls.ToArray() }
                Assert-True (-not (($calls -join "`n") -match 'fetch|push|tag -d|tag -a|release create|curl|check-ref-format')) '预检执行了写命令或 Gitee 检查'
                Assert-True (-not (Test-Path -LiteralPath (Join-Path $script:RealRoot 'installer/ReleaseArchive'))) '预检不创建锁或归档根'
            }
        }

        Context '发布' {
            BeforeAll {
                $script:PackagePath = Join-Path $script:RealRoot 'fake-package.exe'
                Write-FixtureFile $script:PackagePath '仅作复用归档路径，不执行'
                & $script:PublishModule {
                    param($package)
                    $script:Package = $package
                    $script:NotesPath = $null
                    $script:PublishSuccess = $false
                    $script:RepairPublished = $false
                    $script:PublishCalls = [Collections.Generic.List[string]]::new()
                    function script:Invoke-ReleasePreflight {
                        param($RepositoryRoot,[switch]$ResetTag)
                        $tagAction = if ($script:RepairPublished) { 'repair' } else { 'reuse' }
                        return @{ Version='2.3.4'; Head=('a' * 40); Tag='v2.3.4'; TagAction=$tagAction; Archive=@{ Files=@(@{ Name='fake-package.exe'; Path=$script:Package }) } }
                    }
                    function script:Get-ReleaseGitHubRelease { param($Tag) return $null }
                    function script:Invoke-ReleaseNative {
                        param($File,$ArgumentList)
                        $call = "$File $($ArgumentList -join ' ')"
                        $script:PublishCalls.Add($call)
                        if ($call -match '^git ls-remote --tags origin') { return @{ Code=0; Output=(('a' * 40) + "`trefs/tags/v2.3.4") } }
                        if ($call -match '^git tag -l') { return @{ Code=0; Output='' } }
                        if ($call -match '^git -c i18n.logOutputEncoding') { return @{ Code=0; Output='假发布说明' } }
                        if ($call -match '^git .*push') { return @{ Code=0; Output='' } }
                        if ($call -match '^gh release create') {
                            $script:NotesPath = $ArgumentList[[array]::IndexOf($ArgumentList, '--notes-file') + 1]
                            if (-not (Test-Path -LiteralPath $script:NotesPath)) { throw '缺少临时说明文件' }
                            return @{ Code=([int](-not $script:PublishSuccess)); Output='fake transport result' }
                        }
                        throw "未声明发布工具：$call"
                    }
                } $script:PackagePath
            }

            It '真实 Publish 复用归档、传输失败与 finally 清理说明文件/环境/cwd' {
                & $script:PublishModule { $script:PublishSuccess=$false; $script:NotesPath=$null; $script:PublishCalls.Clear() }
                $location = (Get-Location).Path
                $prompt = $env:GIT_TERMINAL_PROMPT
                Assert-Throws { & $script:PublishModule { param($r) Invoke-ReleasePublish $r -ExpectedVersion '2.3.4' -ExpectedHead ('a' * 40) } $script:RealRoot } '命令 gh 失败' 2
                $notesPath = & $script:PublishModule { $script:NotesPath }
                Assert-True ([bool]$notesPath -and -not (Test-Path -LiteralPath $notesPath)) 'finally 必须清理本次临时说明文件'
                Assert-Equal $location (Get-Location).Path '发布异常恢复 cwd'
                Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT '发布异常恢复环境'
            }

            It '真实 Publish 复用归档成功不构建不改标签，说明文件最终清理' {
                & $script:PublishModule { $script:PublishSuccess=$true; $script:PublishCalls.Clear() }
                $location = (Get-Location).Path
                $prompt = $env:GIT_TERMINAL_PROMPT
                & $script:PublishModule { param($r) Invoke-ReleasePublish $r -ExpectedVersion '2.3.4' -ExpectedHead ('a' * 40) } $script:RealRoot
                $calls = (& $script:PublishModule { $script:PublishCalls.ToArray() }) -join "`n"
                Assert-True ($calls -match 'gh release create' -and $calls -match 'push origin') '成功路径未完成假发布'
                Assert-True (-not ($calls -match 'MSBuild|AdvancedInstaller|git tag -[ad]|curl|gitee')) '复用归档不应构建、修改标签或访问 Gitee'
                $notes = & $script:PublishModule { $script:NotesPath }
                Assert-True (-not (Test-Path -LiteralPath $notes)) '成功后说明文件必须清理'
                Assert-Equal $location (Get-Location).Path '成功后恢复 cwd'
                Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT '成功后恢复环境'
            }

            It '真实 Publish 修复前重查已发布标签并拒绝删除/移动' {
                & $script:PublishModule { $script:RepairPublished=$true; $script:PublishCalls.Clear() }
                Assert-Throws { & $script:PublishModule { param($r) Invoke-ReleasePublish $r -ResetTag -ExpectedVersion '2.3.4' -ExpectedHead ('a' * 40) } $script:RealRoot } '已发布.*禁止修复' 3
                $calls = (& $script:PublishModule { $script:PublishCalls.ToArray() }) -join "`n"
                Assert-True ($calls -match 'ls-remote --tags origin') '修复前必须重查远端'
                Assert-True (-not ($calls -match 'tag -[ad]|push|gh release (create|edit|upload)')) '已发布标签不得修复或发布'
            }
        }
    }

    Context 'GitHub 核验模块' {
        BeforeAll {
            $script:VerifyModule = Import-Module (Join-Path $script:RealRoot 'scripts/lib/ReleaseVerify.psm1') -PassThru -DisableNameChecking
            $script:Imported.Add($script:VerifyModule)
            & $script:VerifyModule {
                function script:Get-Command { param($Name,$ErrorAction) if ($Name -in @('git','gh')) { return @{ Name=$Name } }; throw "禁止依赖 $Name" }
                function script:Get-ReleaseGiteeConfig { throw 'GitHub 核验不得读取 Gitee 配置' }
                $script:Scenario = 'success'
                $script:Calls = [Collections.Generic.List[string]]::new()
                $script:Sha = 'a' * 40
                function script:Get-ReleaseArchiveRoot { param($RepositoryRoot) return 'unused' }
                function script:Get-VerifiedReleaseArchive {
                    param($ArchiveRoot,$Version,$ExpectedCommit)
                    if ($script:Scenario -eq 'archive') { throw 'invalid archive' }
                    return @{ SourceCommit=$script:Sha; Files=@() }
                }
                function script:Assert-ReleaseAssetsMatchArchive {
                    param($Archive,$RemoteAssets,$RemoteName,[switch]$RequireDigest)
                    if ($script:Scenario -eq 'digest') { throw 'digest mismatch' }
                }
                function script:Get-ReleaseGitHubRelease {
                    param($Tag)
                    if ($script:Scenario -eq 'network') { Stop-ReleaseOperation 'fake network failure' 2 }
                    if ($script:Scenario -eq 'missingRelease') { return $null }
                    return [pscustomobject]@{ tag_name=$Tag; name=$Tag; body='text'; draft=($script:Scenario -eq 'draft'); prerelease=$false; assets=@() }
                }
                function script:Invoke-ReleaseNative {
                    param($File,$ArgumentList)
                    $call = "$File $($ArgumentList -join ' ')"
                    $script:Calls.Add($call)
                    if ($File -ne 'git') { throw "禁止真实工具：$File" }
                    if ($call -match 'ls-remote') {
                        $output = "$script:Sha`trefs/heads/main`n$script:Sha`trefs/tags/v1.2.3`n$script:Sha`trefs/tags/v1.2.3^{}"
                        if ($script:Scenario -eq 'missingTag') { $output = "$script:Sha`trefs/heads/main" }
                        return @{ Code=0; Output=$output }
                    }
                    if ($call -match 'rev-parse') { return @{ Code=0; Output=$script:Sha } }
                    return @{ Code=0; Output='' }
                }
            }
        }

        It '真实 GitHub 核验模拟：<Scenario>' -ForEach $script:GitHubVerifyScenarios {
            & $script:VerifyModule { param($s) $script:Scenario=$s; $script:Calls.Clear() } $Scenario
            $before = Get-TreeSnapshot $script:RealRoot
            $location = (Get-Location).Path
            $prompt = $env:GIT_TERMINAL_PROMPT
            $code = 0
            try { & $script:VerifyModule { param($r) Invoke-ReleaseVerify -RepositoryRoot $r -Version '1.2.3' } $script:RealRoot }
            catch { $code = $_.Exception.Data['ExitCode']; if ($null -eq $code) { throw } }
            $expected = switch ($Scenario) {
                archive { 3 }
                digest { 1 }
                network { 2 }
                { $_ -in @('missingTag','draft','missingRelease') } { 1 }
                default { 0 }
            }
            Assert-Equal $expected $code '核验退出码'
            Assert-Equal $location (Get-Location).Path '核验恢复 cwd'
            Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT '核验恢复提示环境'
            Assert-Equal $before (Get-TreeSnapshot $script:RealRoot) '假工具下文件树不变'
            $calls = (& $script:VerifyModule { $script:Calls.ToArray() }) -join "`n"
            Assert-True (-not ($calls -match 'git .*\b(fetch|push)\b|gitee\.com|curl|http (POST|PATCH|DELETE)')) 'GitHub 核验必须只读且不访问 Gitee'
        }
    }

    Context 'Gitee 模块' {
        BeforeAll {
            $script:GiteeModule = Import-Module (Join-Path $script:RealRoot 'scripts/lib/ReleaseGitee.psm1') -PassThru -DisableNameChecking
            $script:Imported.Add($script:GiteeModule)
            & $script:GiteeModule {
                function script:Get-Command { param($Name,$ErrorAction) return @{ Name=$Name } }
                $script:Scenario = 'success'
                $script:Calls = [Collections.Generic.List[string]]::new()
                $script:Sha = 'a' * 40
                function script:Get-ReleaseGiteeConfig { param($RepositoryRoot,$Keys) return @{ GITEE_TOKEN='fake-secret'; GITEE_REPO='test/repo'; MIRROR_BRANCH='main'; MIRROR_TAG_REGEX='^v\d+\.\d+\.\d+$' } }
                function script:Get-ReleaseArchiveRoot { param($RepositoryRoot) return 'unused' }
                function script:Get-VerifiedReleaseArchive {
                    param($ArchiveRoot,$Version,$ExpectedCommit)
                    if ($script:Scenario -eq 'archive') { throw 'invalid archive' }
                    return @{ SourceCommit=$script:Sha; Files=@([pscustomobject]@{ Name='archive.zip'; Path='C:\fake\archive.zip'; Size=1; Sha256=('0' * 64) }) }
                }
                function script:Assert-ReleaseAssetsMatchArchive {
                    param($Archive,$RemoteAssets,$RemoteName,[switch]$RequireDigest)
                    if ($script:Scenario -eq 'digest') { throw 'digest mismatch' }
                }
                function script:Get-ReleaseGitHubRelease {
                    param($Tag)
                    if ($script:Scenario -eq 'network') { Stop-ReleaseOperation 'fake network failure' 2 }
                    if ($script:Scenario -eq 'missingRelease') { return $null }
                    return [pscustomobject]@{ tag_name=$Tag; name=$Tag; body='text'; draft=($script:Scenario -eq 'draft'); prerelease=$false; assets=@() }
                }
                function script:Invoke-ReleaseNative {
                    param($File,$ArgumentList)
                    $call = "$File $($ArgumentList -join ' ')"
                    $script:Calls.Add($call)
                    if ($File -ne 'git') { throw "禁止真实工具：$File" }
                    if ($call -match 'ls-remote') {
                        $output = "$script:Sha`trefs/heads/main`n$script:Sha`trefs/tags/v1.2.3`n$script:Sha`trefs/tags/v1.2.3^{}"
                        if ($script:Scenario -eq 'missingTag') { $output = "$script:Sha`trefs/heads/main" }
                        if ($script:Scenario -eq 'difference' -and $call -match 'gitee\.com') { $output = "$('b' * 40)`trefs/heads/main`n$script:Sha`trefs/tags/v1.2.3" }
                        return @{ Code=0; Output=$output }
                    }
                    if ($call -match 'rev-parse') { return @{ Code=0; Output=$script:Sha } }
                    return @{ Code=0; Output='' }
                }
                function script:Invoke-GiteeRequest {
                    param($Context,$Method,$Path,$Arguments,$MaxTime)
                    $script:Calls.Add("http $Method $Path")
                    if ($script:Scenario -eq 'missingRelease' -and $Method -eq 'GET' -and $Path -match '^/releases/tags/') { return @{ Status='200'; Value=$null } }
                    if ($Path -match 'attach_files') { return @{ Status='200'; Value=@() } }
                    return @{ Status='200'; Value=[pscustomobject]@{ id=1; tag_name='v1.2.3'; name='v1.2.3'; body='text'; prerelease=$false } }
                }
                function script:Get-GiteeResource {
                    param($Context,$Path)
                    $script:Calls.Add("http GET $Path")
                    if ($script:Scenario -eq 'missingRelease') { return $null }
                    if ($Path -match 'attach_files') {
                        if ($script:Scenario -eq 'assetMismatch') { return @([pscustomobject]@{ id=7; file_name='old.zip'; file_size=3 }) }
                        return @()
                    }
                    return [pscustomobject]@{ id=1; tag_name='v1.2.3'; name='v1.2.3'; body='text'; prerelease=$false }
                }
            }
        }

        It '真实 Gitee Sync 模拟：<Scenario>' -ForEach $script:GiteeSyncScenarios {
            & $script:GiteeModule { param($s) $script:Scenario=$s; $script:Calls.Clear() } $Scenario
            $before = Get-TreeSnapshot $script:RealRoot
            $location = (Get-Location).Path
            $prompt = $env:GIT_TERMINAL_PROMPT
            $code = 0
            try { & $script:GiteeModule { param($r) Invoke-ReleaseGiteeSync -RepositoryRoot $r -Version '1.2.3' } $script:RealRoot }
            catch { $code = $_.Exception.Data['ExitCode']; if ($null -eq $code) { throw } }
            $expected = switch ($Scenario) {
                archive { 3 }
                digest { 3 }
                network { 2 }
                missingTag { 3 }
                default { 0 }
            }
            Assert-Equal $expected $code '同步退出码'
            Assert-Equal $location (Get-Location).Path '同步恢复 cwd'
            Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT '同步恢复提示环境'
            Assert-Equal $before (Get-TreeSnapshot $script:RealRoot) '假工具下文件树不变'
            $calls = (& $script:GiteeModule { $script:Calls.ToArray() }) -join "`n"
            Assert-True (-not ($calls -match 'ls-remote[^\n]*gitee\.com')) 'Sync 不得读取 Gitee 引用'
            if ($Scenario -in @('success','draft','missingRelease')) {
                Assert-True ($calls -match 'refs/remotes/origin/main:refs/heads/main' -and $calls -match 'refs/tags/v1\.2\.3:refs/tags/v1\.2\.3') '校验通过后必须强制对齐分支和目标标签'
            }
            if ($Scenario -in @('archive','digest','network','missingTag')) {
                Assert-True (-not ($calls -match 'git .*fetch|git .*push|http (POST|PATCH|DELETE)')) '校验失败前不能 fetch 或写入 Gitee'
            }
            if ($Scenario -in @('draft','missingRelease')) {
                Assert-True (-not ($calls -match 'http (POST|PATCH|DELETE)')) '草稿或缺 Release 时只同步引用'
            }
            if ($Scenario -eq 'assetMismatch') {
                Assert-True ($calls -match 'http DELETE /releases/1/attach_files/7' -and $calls -match 'http POST /releases/1/attach_files') '附件不一致时先删后传'
            }
        }

        It '真实 Gitee Verify 模拟：<Scenario>' -ForEach $script:GiteeVerifyScenarios {
            & $script:GiteeModule { param($s) $script:Scenario=$s; $script:Calls.Clear() } $Scenario
            $before = Get-TreeSnapshot $script:RealRoot
            $location = (Get-Location).Path
            $prompt = $env:GIT_TERMINAL_PROMPT
            $code = 0
            try { & $script:GiteeModule { param($r) Invoke-ReleaseGiteeVerify -RepositoryRoot $r -Version '1.2.3' } $script:RealRoot }
            catch { $code = $_.Exception.Data['ExitCode']; if ($null -eq $code) { throw } }
            $expected = switch ($Scenario) {
                archive { 3 }
                network { 2 }
                default { if ($Scenario -eq 'success') { 0 } else { 1 } }
            }
            Assert-Equal $expected $code 'Gitee 核验退出码'
            Assert-Equal $location (Get-Location).Path 'Gitee 核验恢复 cwd'
            Assert-Equal $prompt $env:GIT_TERMINAL_PROMPT 'Gitee 核验恢复提示环境'
            Assert-Equal $before (Get-TreeSnapshot $script:RealRoot) '假工具下文件树不变'
            $calls = (& $script:GiteeModule { $script:Calls.ToArray() }) -join "`n"
            Assert-True (-not ($calls -match 'git .*\b(fetch|push)\b|http (POST|PATCH|DELETE)')) 'Gitee 核验必须只读'
        }
    }
}
