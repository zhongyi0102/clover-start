# 编译并运行全部测试
#   单元测试（不依赖 WPF）：
#     CatalogTest     分类规则 / 隐藏分类 / ContainsName / JsonIO 往返与每日备份
#     PinyinTest      拼音表 / 全拼 / 首字母 / 边界 / 性能
#     SettingsTest    设置默认值 / 往返 / 未知字段保留 / 损坏回退 / 开关联动
#     CrashGuardTest  崩溃计数 / 时间窗口 / 安全模式判定 / 稳定清除
#     WatcherTest     文件监听溢出兜底 / Dispose 后无泄漏回调
#   集成测试（需要真实桌面会话）：
#     FullscreenTest  真建无边框全屏窗口，验证全屏检测与恢复
#     TaskbarCreatedTest  验证 TaskbarCreated 消息注册与接收
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tests\run-tests.ps1
# CI / 无桌面会话：追加 -CoreOnly，只跑不链接 WPF 界面的套件。
param(
    [switch]$CoreOnly,
    [string[]]$Suite,
    [string[]]$Domain,
    [switch]$Stress,
    [int]$StressCycles = 100
)

$ErrorActionPreference = 'Stop'
if ($PSVersionTable.PSEdition -eq 'Core') { throw 'Use Windows PowerShell 5.1, not pwsh, for run-tests.ps1.' }
$root = Split-Path -Parent $PSScriptRoot
$srcDir = Join-Path $root 'src'
# 源码分两层：core 零 WPF 依赖，ui 依赖 WPF。
# 单元测试只引用 core；集成/验收测试引用 core + ui。
$coreDir = Join-Path $srcDir 'core'
$uiSrcDir = Join-Path $srcDir 'ui'
$testDir = $PSScriptRoot
$outDir = Join-Path $testDir 'bin'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "csc.exe 不存在: $csc" }

$refDir = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$baseRefs = @(
    ('/r:' + (Join-Path $refDir 'System.dll')),
    ('/r:' + (Join-Path $refDir 'System.Core.dll'))
)
$webRef = ('/r:' + (Join-Path $refDir 'System.Web.Extensions.dll'))

# 集成测试要链接 src 下完整代码，需要 WPF + UIAutomation
$wpfRefs = $baseRefs + @(
    # System.Windows.Forms：设置与外观使用原生文件选择器
    # （.NET Framework 自带，不是第三方库）
    ('/r:' + (Join-Path $refDir 'System.Windows.Forms.dll')),
    ('/r:' + (Join-Path $refDir 'System.Xaml.dll')),
    $webRef
)
$wpfDir = Join-Path $refDir 'WPF'
foreach ($n in @('WindowsBase', 'PresentationCore', 'PresentationFramework',
    'UIAutomationClient', 'UIAutomationTypes', 'UIAutomationProvider')) {
    # 明确取 .NET Framework 4.8 WPF，避免被宿主进程已加载的现代 .NET WPF 污染。
    $frameworkWpf = Join-Path $wpfDir ($n + '.dll')
    if (Test-Path $frameworkWpf) {
        $wpfRefs += ('/r:' + $frameworkWpf)
    } else {
        $asm = [System.Reflection.Assembly]::LoadWithPartialName($n)
        if ($asm) { $wpfRefs += ('/r:' + $asm.Location) }
    }
}

$script:failed = 0
. (Join-Path $root 'tools\ui-dependencies.ps1')
$wpfRefs += $uiDependencyRefs
$script:pinyinBin = Join-Path $root 'res\pinyin.bin'
if (-not (Test-Path -LiteralPath $script:pinyinBin)) { throw "missing pinyin table: $($script:pinyinBin)" }
$script:pinyinResourceArg = '/resource:' + $script:pinyinBin + ',CloverStart.pinyin.bin'
$script:coreFileIndex = @{}
foreach ($cf in (Get-ChildItem $coreDir -Recurse -File -Filter *.cs)) {
    $script:coreFileIndex[$cf.Name] = $cf.FullName
}
$script:executed = 0
$script:startedAt = Get-Date
$script:results = @()
$manifestPath = Join-Path $testDir 'suites.psd1'
if (-not (Test-Path -LiteralPath $manifestPath)) { throw "missing suite manifest: $manifestPath" }
$manifest = Import-PowerShellDataFile -Path $manifestPath
$registeredInManifest = @($manifest.Values | ForEach-Object { $_ }) | Select-Object -Unique
$declaredInScript = @(Select-String -Path $PSCommandPath -Pattern "^\s*Invoke-Suite '([A-Za-z0-9_]+)'" | ForEach-Object { $_.Matches[0].Groups[1].Value }) | Select-Object -Unique
$unlistedSuites = @($declaredInScript | Where-Object { $registeredInManifest -notcontains $_ })
if ($unlistedSuites.Count -gt 0) {
    throw "tests/suites.psd1 缺少已登记的测试套件：$($unlistedSuites -join ', ')"
}
if ($Domain -and $Domain.Count -gt 0) {
    $domainSuites = @()
    foreach ($d in $Domain) {
        $matchedKey = $null
        foreach ($k in $manifest.Keys) {
            if ($k -ieq $d) { $matchedKey = $k; break }
        }
        if (-not $matchedKey) {
            throw "未知测试域: $d（可选：$($manifest.Keys -join ', ')）"
        }
        $domainSuites += @($manifest[$matchedKey])
    }
    if ($Suite -and $Suite.Count -gt 0) {
        $Suite = @($Suite + $domainSuites | Select-Object -Unique)
    } else {
        $Suite = @($domainSuites | Select-Object -Unique)
    }
}
$script:desktopSuites = @(
    'ResponsiveLayoutTest', 'ProjectContractTest', 'CommonPinTest', 'SoftwareManagementUiTest', 'DesktopWorkspaceTest', 'FileOperationReliabilityTest', 'WorkspaceSafetyTest', 'CrashGuardTest', 'OpenFolderTest', 'GlassBackdropTest', 'AppearanceTest', 'AutoAppearanceTest',
    'IconTest', 'FullscreenTest', 'TaskbarCreatedTest', 'TaskbarStabilityTest',
    'TaskbarAccessibilityTest', 'ActiveRowTest',
    'MenuStructureTest', 'OrganizeShellTest', 'DeskRootDialogTest', 'DropHintTest', 'StartupManagerUiTest', 'WindowInteractionTest',
    'WindowPosTest', 'BackgroundStoreTest', 'WallpaperEngineTest', 'DesktopInteractionTest', 'SuggestedHideUiTest'
)

function Invoke-Suite($name, $refs, $sources, $module = $null) {
    if ($Suite -and $Suite -notcontains $name) { return }
    if (-not $module -and @($sources | Where-Object { [System.IO.Path]::GetFileName($_) -eq 'Catalog.cs' }).Count -gt 0) {
        $sources = @($sources) + @((Join-Path $coreDir 'LaunchEntries.cs'), (Join-Path $coreDir 'PanelAppIdentity.cs'), (Join-Path $coreDir 'AppEntryGroups.cs')) | Select-Object -Unique
    }
    if (-not $module -and @($sources | Where-Object { [System.IO.Path]::GetFileName($_) -in @('Autostart.cs', 'WindowsStartupPlatform.cs', 'StartupManager.cs') }).Count -gt 0) {
        $sources = @($sources) + @((Join-Path $coreDir 'StartupStateHub.cs'), (Join-Path $coreDir 'StartupManager.cs'), (Join-Path $coreDir 'WindowsStartupPlatform.cs'), (Join-Path $coreDir 'Autostart.cs'), (Join-Path $coreDir 'ManagedStartup.cs'), (Join-Path $coreDir 'StartupDuplicates.cs'), (Join-Path $coreDir 'JsonIO.cs')) | Select-Object -Unique
        $refs = @($refs) + $webRef | Select-Object -Unique
    }
    if (-not $module -and @($sources | Where-Object { [System.IO.Path]::GetFileName($_) -in @('DeskRootChange.cs', 'VirtualDesks.cs', 'DesktopCleaner.cs') }).Count -gt 0) {
        $sources = @($sources) + @((Join-Path $coreDir 'DeskMigrationJournal.cs'), (Join-Path $coreDir 'VirtualDesks.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs')) | Select-Object -Unique
    }
    if (-not $module -and @($sources | Where-Object { [System.IO.Path]::GetFileName($_) -in @('VirtualDesks.cs', 'DeskCollector.cs', 'DeskImporter.cs', 'VerifiedFileMove.cs', 'DesktopCleaner.cs', 'DesktopOrganizePlanner.cs') }).Count -gt 0) {
        $sources = @($sources) + @((Join-Path $coreDir 'DeskStorage.cs'), (Join-Path $coreDir 'FileOps.cs'), (Join-Path $coreDir 'Elevation.cs')) | Select-Object -Unique
    }
    if (-not $module -and @($sources | Where-Object { [System.IO.Path]::GetFileName($_) -in @('VerifiedFileMove.cs', 'FileOps.cs', 'RecycleRestore.cs') }).Count -gt 0) {
        $sources = @($sources) + @((Join-Path $coreDir 'FileOperationLifetime.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs')) | Select-Object -Unique
        $refs = @($refs) + $webRef | Select-Object -Unique
    }
    if (-not $module -and @($sources | Where-Object { [System.IO.Path]::GetFileName($_) -eq 'FileOps.cs' }).Count -gt 0) {
        $sources = @($sources) + @((Join-Path $coreDir 'FileOps.Transfer.cs'), (Join-Path $coreDir 'FileOps.Safety.cs'), (Join-Path $coreDir 'RecycleReceipt.cs'), (Join-Path $coreDir 'RecycleRestore.cs'), (Join-Path $coreDir 'ShellFileOperation.cs')) | Select-Object -Unique
    }
    if (-not $module) { $sources = @($sources) + @((Join-Path $coreDir 'AppBrand.cs')) | Select-Object -Unique }
    if (-not $module -and @($sources | Where-Object {
        [System.IO.Path]::GetFileName($_) -in @('Catalog.cs', 'NativeScanner.cs', 'DropSpec.cs', 'DeskCollector.cs', 'DeskImporter.cs', 'DesktopCleaner.cs')
    }).Count -gt 0) {
        $sources = @($sources) + @((Join-Path $coreDir 'DesktopContentRules.cs'))
        $sources = @($sources | Select-Object -Unique)
    }
    if ($CoreOnly -and $script:desktopSuites -contains $name) {
        Write-Host "===== $name（CoreOnly 跳过）=====" -ForegroundColor DarkGray
        return
    }

    Write-Host "===== $name =====" -ForegroundColor Cyan
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $status = 'passed'
    $script:executed++
    $exe = Join-Path $outDir ($name + '.exe')
    $moduleArg = @()
    if ($module) { $moduleArg += ('/addmodule:' + $module); $moduleArg += $uiDependencyResources; $moduleArg += $script:pinyinResourceArg }
    else {
        $resolvedSources = @()
        foreach ($srcPath in $sources) {
            $actual = $srcPath
            if (-not (Test-Path -LiteralPath $actual)) {
                $fn = [System.IO.Path]::GetFileName($srcPath)
                if ($script:coreFileIndex.ContainsKey($fn)) { $actual = $script:coreFileIndex[$fn] }
            }
            $resolvedSources += $actual
            if (Test-Path -LiteralPath $actual) {
                $stem = [System.IO.Path]::GetFileNameWithoutExtension($actual)
                $parentDir = [System.IO.Path]::GetDirectoryName($actual)
                if ($stem -notlike '*.*' -and $parentDir) {
                    foreach ($pf in (Get-ChildItem -LiteralPath $parentDir -File -Filter ($stem + '.*.cs'))) {
                        $resolvedSources += $pf.FullName
                    }
                }
            }
        }
        $sources = $resolvedSources | Select-Object -Unique
        if (@($sources | Where-Object { [System.IO.Path]::GetFileName($_) -eq 'Pinyin.cs' }).Count -gt 0) {
            $moduleArg += $script:pinyinResourceArg
        }
    }
    & $csc /nologo /target:exe /codepage:65001 ('/out:' + $exe) $refs $moduleArg $sources 2>&1 |
        Where-Object { $_ -notmatch 'warning CS' }
    if ($LASTEXITCODE -ne 0) {
        Write-Host "编译失败: $name" -ForegroundColor Red
        $script:failed++
        $status = 'compile_failed'
        $sw.Stop()
        $script:results += [pscustomobject]@{
            name=$name; status=$status; assertions=0; durationMs=[int]$sw.ElapsedMilliseconds
        }
        return
    }
    $suiteOutput = @(& $exe 2>&1)
    $suiteExitCode = $LASTEXITCODE
    $suiteOutput | ForEach-Object { Write-Host $_ }
    $assertions = @($suiteOutput | Where-Object { ([string]$_) -match '^\s*PASS\s' }).Count
    if ($suiteExitCode -ne 0) { $script:failed++; $status = 'failed' }
    $sw.Stop()
    $script:results += [pscustomobject]@{
        name=$name; status=$status; assertions=$assertions; durationMs=[int]$sw.ElapsedMilliseconds
    }
    Write-Host ''
}

function Complete-TestRun {
    $summaryPath = Join-Path $outDir 'test-summary.json'
    [pscustomobject]@{
        generatedAt = (Get-Date).ToString('o')
        startedAt = $script:startedAt.ToString('o')
        mode = $(if ($CoreOnly) { 'core-only' } else { 'full' })
        suites = $script:executed
        failed = $script:failed
        passed = $script:executed - $script:failed
        assertions = [int](($script:results | Measure-Object -Property assertions -Sum).Sum)
        results = $script:results
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $summaryPath -Encoding UTF8

    if ($script:failed -eq 0) {
        Write-Host "全部测试通过（$script:executed 个套件）" -ForegroundColor Green
        Write-Host "机器可读汇总: $summaryPath" -ForegroundColor DarkGray
        exit 0
    }

    Write-Host "$($script:failed) 个套件失败" -ForegroundColor Red
    exit 1
}

# ---------------- 单元测试 ----------------
# Catalog 依赖这些（覆盖表 / 规则表 / 归一化 / 隐藏清单 / 存储），分类相关套件都要带上
$catalogDeps = @(
    (Join-Path $coreDir 'Catalog.cs'),
    (Join-Path $coreDir 'Migration.cs'),
    (Join-Path $coreDir 'Settings.cs'),
    (Join-Path $coreDir 'AppearancePresets.cs'),
    (Join-Path $coreDir 'AppPaths.cs'),
    (Join-Path $coreDir 'AppDedup.cs'),
    (Join-Path $coreDir 'ShortcutResolver.cs'),
    (Join-Path $coreDir 'RegistryScanner.cs'),
    (Join-Path $coreDir 'StoreAppScanner.cs'),
    (Join-Path $coreDir 'PortableScanner.cs'),
    (Join-Path $coreDir 'NativeScanner.cs'),
    (Join-Path $coreDir 'Log.cs'),
    (Join-Path $coreDir 'Pinyin.cs'),
    (Join-Path $coreDir 'CategoryOverrides.cs'),
    (Join-Path $coreDir 'CategoryRules.cs'),
    (Join-Path $coreDir 'HiddenApps.cs'), (Join-Path $coreDir 'HideReason.cs'),
    (Join-Path $coreDir 'NameMatch.cs'),
    (Join-Path $coreDir 'JsonIO.cs'),
    (Join-Path $coreDir 'UsageStore.cs')
)

# 去重：需要扫描器 + 去重器
$dedupDeps = @(
    (Join-Path $coreDir 'Catalog.cs'),
    (Join-Path $coreDir 'Migration.cs'),
    (Join-Path $coreDir 'Settings.cs'),
    (Join-Path $coreDir 'AppearancePresets.cs'),
    (Join-Path $coreDir 'Log.cs'),
    (Join-Path $coreDir 'HiddenApps.cs'), (Join-Path $coreDir 'HideReason.cs'),
    (Join-Path $coreDir 'NameMatch.cs'),
    (Join-Path $coreDir 'JsonIO.cs'),
    (Join-Path $coreDir 'UsageStore.cs'),
    (Join-Path $coreDir 'Pinyin.cs'),
    (Join-Path $coreDir 'AppPaths.cs'),
    (Join-Path $coreDir 'AppDedup.cs'),
    (Join-Path $coreDir 'ShortcutResolver.cs'),
    (Join-Path $coreDir 'RegistryScanner.cs'),
    (Join-Path $coreDir 'StoreAppScanner.cs'),
    (Join-Path $coreDir 'PortableScanner.cs'),
    (Join-Path $coreDir 'NativeScanner.cs'),
    (Join-Path $coreDir 'CategoryOverrides.cs'),
    (Join-Path $coreDir 'CategoryRules.cs')
)

# 去重：多来源合并、路径匹配、AUMID、同名不同程序、空值、确定性
Invoke-Suite 'DedupTest' ($baseRefs + $webRef) `
    ($dedupDeps + @((Join-Path $testDir 'DedupTest.cs')))
Invoke-Suite 'LaunchEntriesTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $coreDir 'SystemSearch.cs'), (Join-Path $coreDir 'SearchRanking.cs'), (Join-Path $testDir 'LaunchEntriesTest.cs')))
Invoke-Suite 'PanelIdentityTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $coreDir 'AppClassification.cs'), (Join-Path $testDir 'PanelIdentityTest.cs')))

Invoke-Suite 'CatalogTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $testDir 'CatalogTest.cs')))

# 分类覆盖表：优先级、重扫保持、损坏回退
Invoke-Suite 'CategoryOverrideTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $testDir 'CategoryOverrideTest.cs')))

# 分类规则表：外置 TSV、匹配模式、归一化、热加载、坏文件回退
Invoke-Suite 'CategoryRulesTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $testDir 'CategoryRulesTest.cs')))

# 隐藏应用：存储 / 目录过滤 / 与隐藏分类并存
Invoke-Suite 'HiddenAppsTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $testDir 'HiddenAppsTest.cs')))

  # 一次性迁移：分类隐藏 → 逐条隐藏（幂等、不覆盖、读不出时保护原文件）
  Invoke-Suite 'MigrationTest' ($baseRefs + $webRef) `
      ($catalogDeps + @((Join-Path $testDir 'MigrationTest.cs')))

# 分类顺序与重命名：只改显示名、不动内部名

# 扫描链：便携条目每轮不能被 NativeScanner 抹掉（真实 bug 回归）
Invoke-Suite 'ScanChainTest' ($baseRefs + $webRef) `
    ($catalogDeps + @(
        (Join-Path $coreDir 'NativeScanner.cs'),
        (Join-Path $coreDir 'PortableScanner.cs'),
        (Join-Path $coreDir 'Native.cs'),
        (Join-Path $coreDir 'Log.cs'),
        (Join-Path $testDir 'ScanChainTest.cs')
    ))

# 启动请求短时去重：失败不冷却、同应用拦截、不同应用互不影响
Invoke-Suite 'LaunchThrottleTest' $baseRefs `
    (@((Join-Path $coreDir 'LaunchThrottle.cs'), (Join-Path $testDir 'LaunchThrottleTest.cs')))

Invoke-Suite 'PinyinTest' $baseRefs `
    @((Join-Path $coreDir 'Pinyin.cs'), (Join-Path $testDir 'PinyinTest.cs'))
Invoke-Suite 'TileMenuSpecTest' ($baseRefs + $webRef) `
    (@($catalogDeps) + @((Join-Path $coreDir 'TileMenuSpec.cs'), (Join-Path $coreDir 'PanelAppSorter.cs'), (Join-Path $coreDir 'TileDragPlanner.cs'), (Join-Path $testDir 'TileMenuSpecTest.cs')))

Invoke-Suite 'CoreAcceptanceTest' ($baseRefs + $webRef) `
    (@(Get-ChildItem $coreDir -Recurse -File -Filter *.cs | ForEach-Object { $_.FullName }) + @((Join-Path $testDir 'CoreAcceptanceTest.cs')))

Invoke-Suite 'SettingsTest' ($baseRefs + $webRef) `
    @((Join-Path $coreDir 'Settings.cs'), (Join-Path $coreDir 'AppearancePresets.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'SettingsTest.cs'))

Invoke-Suite 'AutostartTest' $baseRefs `
    @((Join-Path $coreDir 'Autostart.cs'), (Join-Path $testDir 'AutostartTest.cs'))

Invoke-Suite 'StartupManagerTest' ($baseRefs + $webRef) `
    @((Join-Path $coreDir 'StartupManager.cs'), (Join-Path $coreDir 'WindowsStartupPlatform.cs'), (Join-Path $coreDir 'StartupElevation.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'StartupManagerTest.cs'))

Invoke-Suite 'ManagedStartupTest' ($baseRefs + $webRef) `
    @((Join-Path $coreDir 'StartupManager.cs'), (Join-Path $testDir 'ManagedStartupTest.cs'))
Invoke-Suite 'StartupDuplicatesTest' ($baseRefs + $webRef) `
    @((Join-Path $coreDir 'StartupManager.cs'), (Join-Path $testDir 'StartupDuplicatesTest.cs'))



# 「文件」标签：自定义文件夹清单（路径校验 / 去重 / 上限 / 重命名 / 容错）
# 自定义标签清单：新建 / 重命名 / 删除 / 上限 / 内置名 / 持久化 / 容错
Invoke-Suite 'NavTabsTest' $baseRefs `
    (@((Join-Path $coreDir 'NavTabs.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'NavTabsTest.cs')))
Invoke-Suite 'PinnedFilesStoreTest' ($baseRefs + $webRef) `
    (@((Join-Path $coreDir 'PinnedFilesStore.cs'), (Join-Path $coreDir 'Pinyin.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'PinnedFilesStoreTest.cs')))
Invoke-Suite 'SafeCallTest' $baseRefs `
    (@((Join-Path $coreDir 'SafeCall.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'SafeCallTest.cs')))
Invoke-Suite 'VisibleLoadTimerTest' $baseRefs `
    (@((Join-Path $coreDir 'VisibleLoadTimer.cs'), (Join-Path $testDir 'VisibleLoadTimerTest.cs')))
Invoke-Suite 'ResourceSnapshotTest' $baseRefs `
    (@((Join-Path $coreDir 'ResourceSnapshot.cs'), (Join-Path $testDir 'ResourceSnapshotTest.cs')))
Invoke-Suite 'ScanServiceTest' $baseRefs `
    (@((Join-Path $coreDir 'ScanService.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'ScanServiceTest.cs')))
Invoke-Suite 'CatalogPreloaderTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $coreDir 'CatalogPreloader.cs'), (Join-Path $testDir 'CatalogPreloaderTest.cs')))
Invoke-Suite 'WatcherTest' $baseRefs `
    @((Join-Path $testDir 'WatcherTest.cs'))
# 「文件」标签：目录列举（过滤 / 排序 / 上限 / 只读）
# 虚拟桌面存储：名称安全 / 坐标 / 桌面增删改名 / 持久化 / 容错
Invoke-Suite 'VirtualDesksTest' $baseRefs `
    (@((Join-Path $coreDir 'VirtualDesks.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'VirtualDesksTest.cs')))
# 桌面存放目录切换：校验 / 盘点 / 全有或全无迁移 / 回滚 / 路径越界
Invoke-Suite 'DeskRootChangeTest' $baseRefs `
    (@((Join-Path $coreDir 'DeskRootChange.cs'), (Join-Path $coreDir 'VirtualDesks.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DeskRootChangeTest.cs')))
Invoke-Suite 'FileTransferSafetyTest' ($baseRefs + $webRef) `
    (@((Join-Path $coreDir 'DeskRootChange.cs'), (Join-Path $coreDir 'VirtualDesks.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'RecycleRestore.cs'), (Join-Path $coreDir 'RecycleReceipt.cs'), (Join-Path $testDir 'FileTransferSafetyTest.cs')))
# 删除虚拟桌面：放回桌面 / 保留 / 同名冲突 / 占用失败 / 空桌面
Invoke-Suite 'DeskRemovalTest' $baseRefs `
    (@((Join-Path $coreDir 'DeskRemoval.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DeskRemovalTest.cs')))
# 拖入导入：过滤 exe/lnk / 移动 vs 复制 / 冲突改名 / 文件夹 / 占用 / 来源判定
# （DeskImporter 现在引用 DesktopKeep.DesktopDirs 判来源，所以要带它及其依赖）
Invoke-Suite 'DeskImporterTest' $baseRefs `
    (@((Join-Path $coreDir 'DeskImporter.cs'), (Join-Path $coreDir 'DropSpec.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'DesktopKeep.cs'), (Join-Path $coreDir 'DesktopCleaner.cs'), (Join-Path $coreDir 'Settings.cs'), (Join-Path $coreDir 'AppearancePresets.cs'), (Join-Path $coreDir 'FileOps.cs'), (Join-Path $coreDir 'Elevation.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DeskImporterTest.cs')))
# 放置规则：正常 / 全拒 / 混合 / 超数量 / 超大小 / 空输入 / 目录模式 / 按原因汇总
Invoke-Suite 'DropSpecTest' $baseRefs `
    (@((Join-Path $coreDir 'DropSpec.cs'), (Join-Path $testDir 'DropSpecTest.cs')))
# 拒绝反馈文案：单原因 / 多原因排序 / 全拒 / 无被拒返回 null / 扩展名超 3 种 / 边界
Invoke-Suite 'DropSummaryTest' $baseRefs `
    (@((Join-Path $coreDir 'DropSpec.cs'), (Join-Path $testDir 'DropSummaryTest.cs')))
# 用户文件安全移动：临时副本核对 / 原子发布 / 失败保留源
Invoke-Suite 'VerifiedFileMoveTest' $baseRefs `
    (@((Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $testDir 'VerifiedFileMoveTest.cs')))
# 收纳桌面 / 放回桌面
Invoke-Suite 'DeskCollectorTest' $baseRefs `
    (@((Join-Path $coreDir 'DeskCollector.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DeskCollectorTest.cs')))
# 智能整理规则：独立存储、字段往返、校验、损坏主文件回退 .bak
Invoke-Suite 'DesktopOrganizeRulesTest' ($baseRefs + $webRef) `
    (@((Join-Path $coreDir 'DesktopOrganizeRules.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DesktopOrganizeRulesTest.cs')))
# 智能整理预览：通配符/扩展名/大小/日期、优先级、冲突改名、混合状态、顶层扫描
Invoke-Suite 'DesktopOrganizePlannerTest' ($baseRefs + $webRef) `
    (@((Join-Path $coreDir 'DesktopOrganizeRules.cs'), (Join-Path $coreDir 'DesktopOrganizePlanner.cs'), (Join-Path $coreDir 'DeskCollector.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DesktopOrganizePlannerTest.cs')))
# 智能整理执行：移动/复制/忽略、取消勾选、目标竞争不覆盖、源变化保护
Invoke-Suite 'DesktopOrganizeExecutorTest' ($baseRefs + $webRef) `
    (@((Join-Path $coreDir 'DesktopOrganizeRules.cs'), (Join-Path $coreDir 'DesktopOrganizePlanner.cs'), (Join-Path $coreDir 'DeskCollector.cs'), (Join-Path $coreDir 'VerifiedFileMove.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DesktopOrganizeExecutorTest.cs')))
# 旧桌面迁移冲突提示：同一冲突只弹一次，重启后仍记住
Invoke-Suite 'DeskMigrationNoticeTest' $baseRefs `
    (@((Join-Path $coreDir 'DeskMigrationNotice.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $testDir 'DeskMigrationNoticeTest.cs')))
# 拖出落点判定：类名 → 桌面/资源管理器/其他 → 是否移动源
Invoke-Suite 'DropTargetTest' $baseRefs `
    (@((Join-Path $coreDir 'DropTarget.cs'), (Join-Path $coreDir 'Native.cs'), (Join-Path $testDir 'DropTargetTest.cs')))
# 虚拟桌面拖动手势：画布内自由摆放 / 边缘无缝切系统拖放
Invoke-Suite 'DesktopDragGestureTest' $baseRefs `
    (@((Join-Path $coreDir 'DesktopDragGesture.cs'), (Join-Path $testDir 'DesktopDragGestureTest.cs')))

# 「全部」页：低价值条目识别规则（含 collapseLowValue 设置往返、AppItem 原因字段不写 json）
# 需要 catalogDeps：测试要直接构造 AppItem 并读写 Settings
Invoke-Suite 'LowValueTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $coreDir 'LowValueRules.cs'), (Join-Path $testDir 'LowValueTest.cs')))

# 「全部」页：低价值判定的**原因**（Explain 各分支 / 原因优先级 / 不误伤主程序 / 异常兜底）
# 需要 catalogDeps：LowValueReason 枚举定义在 Catalog.cs（AppItem 的字段类型）
Invoke-Suite 'LowValueReasonTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $coreDir 'LowValueRules.cs'), (Join-Path $testDir 'LowValueReasonTest.cs')))


# 桌面保持无快捷方式：保留名单 / 规范化 / 自动失效
Invoke-Suite 'DesktopKeepTest' $baseRefs `
    (@((Join-Path $coreDir 'DesktopKeep.cs'), (Join-Path $coreDir 'DesktopCleaner.cs'), (Join-Path $coreDir 'Settings.cs'), (Join-Path $coreDir 'AppearancePresets.cs'), (Join-Path $coreDir 'FileOps.cs'), (Join-Path $coreDir 'Elevation.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'DesktopKeepTest.cs')))
# 「文件」标签：修改操作（重命名/删除/剪切粘贴/新建，走可注入的假文件系统）

# 隐藏项数据层 v2：原因 / 例外名单 / 向后兼容
Invoke-Suite 'HiddenAppsV2Test' $baseRefs `
    (@((Join-Path $coreDir 'HiddenApps.cs'), (Join-Path $coreDir 'HideReason.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'HiddenAppsV2Test.cs')))
Invoke-Suite 'AppHideSuggestionsTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $coreDir 'AppHideSuggestions.cs'), (Join-Path $testDir 'AppHideSuggestionsTest.cs')))
Invoke-Suite 'AppClassificationTest' ($baseRefs + $webRef) `
    ($catalogDeps + @((Join-Path $coreDir 'AppClassification.cs'), (Join-Path $coreDir 'SystemSearch.cs'), (Join-Path $coreDir 'SearchRanking.cs'), (Join-Path $testDir 'AppClassificationTest.cs')))
Invoke-Suite 'FileOpsTest' $baseRefs `
    (@((Join-Path $coreDir 'FileOps.cs'), (Join-Path $coreDir 'Elevation.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $testDir 'FileOpsTest.cs')))
Invoke-Suite 'SoftwareInventoryTest' ($baseRefs + $webRef) `
    (@((Get-ChildItem $coreDir -Recurse -File -Filter *.cs | ForEach-Object { $_.FullName })) + (Join-Path $testDir 'SoftwareInventoryTest.cs'))
Invoke-Suite 'DesktopContinuityTest' ($baseRefs + $webRef) `
    (@((Get-ChildItem $coreDir -Recurse -File -Filter *.cs | ForEach-Object { $_.FullName })) + (Join-Path $testDir 'DesktopContinuityTest.cs'))
# 虚拟化面板的几何/滚动计算（用到 ItemsControl，需要 WPF 引用）

# ---------------- 集成测试 ----------------
# 链接 core + ui 下除 Program.cs 外的全部源码（Program.cs 有 Main，会冲突）
$allSrc = @(
    (Get-ChildItem $coreDir -Recurse -File -Filter *.cs | ForEach-Object { $_.FullName })
) + @(
    (Get-ChildItem $uiSrcDir -Recurse -File -Filter *.cs |
        Where-Object { $_.Name -ne 'Program.cs' } |
        ForEach-Object { $_.FullName })
)

$uiModule = $null
if (-not $CoreOnly) {
    # UI 套件共享同一份生产源码模块。/addmodule 会把 netmodule 链入每个最终 EXE，
    # 所以测试仍处于同一程序集，可访问 internal；但 18 个 UI 套件不再各自重编 100+ 源文件。
    $uiModule = Join-Path $outDir 'Clover.Tests.Shared.netmodule'
    $moduleSw = [System.Diagnostics.Stopwatch]::StartNew()
    & $csc /nologo /target:module /codepage:65001 ('/out:' + $uiModule) $wpfRefs $allSrc 2>&1 |
        Where-Object { $_ -notmatch 'warning CS' }
    if ($LASTEXITCODE -ne 0) { throw '编译共享 UI 测试模块失败' }
    $moduleSw.Stop()
    Write-Host ('共享 UI 测试模块编译完成：' + $moduleSw.ElapsedMilliseconds + 'ms') -ForegroundColor DarkGray
}

if ($Stress) {
    Write-Host '===== ResourceStressTest =====' -ForegroundColor Magenta
    $stressExe = Join-Path $outDir 'ResourceStressTest.exe'
    & $csc /nologo /target:exe /codepage:65001 ('/out:' + $stressExe) $wpfRefs `
        $uiDependencyResources $script:pinyinResourceArg ('/addmodule:' + $uiModule) (Join-Path $testDir 'ResourceStressTest.cs') 2>&1 |
        Where-Object { $_ -notmatch 'warning CS' }
    if ($LASTEXITCODE -ne 0) { throw '编译失败: ResourceStressTest' }
    $stressReport = Join-Path $outDir 'resource-stress.json'
    & $stressExe $StressCycles $stressReport
    if ($LASTEXITCODE -ne 0) { throw 'ResourceStressTest 未收敛' }
    Write-Host ''
}

# 「常用」名单：右键「添加到常用」的人工固定 + 无上限 + 隐藏项过滤。
# 需要链接 ui 源码：直接调用生产函数 PanelWindow.IsCommonByUsage()。
Invoke-Suite 'CommonPinTest' $wpfRefs `
    @((Join-Path $testDir 'CommonPinTest.cs')) $uiModule
Invoke-Suite 'DesktopInteractionTest' $wpfRefs `
    @((Join-Path $testDir 'DesktopInteractionTest.cs')) $uiModule
Invoke-Suite 'DesktopWorkspaceTest' $wpfRefs `
    @((Join-Path $testDir 'DesktopWorkspaceTest.cs')) $uiModule
Invoke-Suite 'SuggestedHideUiTest' $wpfRefs `
    @((Join-Path $testDir 'SuggestedHideUiTest.cs')) $uiModule
Invoke-Suite 'SoftwareManagementUiTest' $wpfRefs `
    @((Join-Path $testDir 'SoftwareManagementUiTest.cs')) $uiModule
Invoke-Suite 'FileOperationReliabilityTest' $wpfRefs `
    @((Join-Path $testDir 'FileOperationReliabilityTest.cs')) $uiModule
Invoke-Suite 'WorkspaceSafetyTest' $wpfRefs `
    @((Join-Path $testDir 'WorkspaceSafetyTest.cs')) $uiModule

Invoke-Suite 'StartupManagerUiTest' $wpfRefs `
    @((Join-Path $testDir 'StartupManagerUiTest.cs')) $uiModule
Invoke-Suite 'WindowInteractionTest' $wpfRefs `
    @((Join-Path $testDir 'WindowInteractionTest.cs')) $uiModule

# CrashGuardTest 要真正调用 CrashGuard（依赖 ErrorLog/Ui），所以走全量源码
Invoke-Suite 'CrashGuardTest' $wpfRefs `
    @((Join-Path $testDir 'CrashGuardTest.cs')) $uiModule

# 桌面还原：直接测 AppWatcher.RestoreLinks/MakeUniqueDest 的纯文件逻辑
# 打开文件所在位置：测 PanelWindow.TryBuildExplorerArgs 的路径解析
Invoke-Suite 'OpenFolderTest' $wpfRefs `
    @((Join-Path $testDir 'OpenFolderTest.cs')) $uiModule

# 毛玻璃背景：删壁纸页后 glassMode / accentFromWallpaper 仍工作
Invoke-Suite 'GlassBackdropTest' $wpfRefs `
    @((Join-Path $testDir 'GlassBackdropTest.cs')) $uiModule


# 外观参数：每个参数「真的改变渲染输出」的断言
Invoke-Suite 'AppearanceTest' $wpfRefs `
    @((Join-Path $testDir 'AppearanceTest.cs')) $uiModule

Invoke-Suite 'AutoAppearanceTest' $wpfRefs `
    @((Join-Path $testDir 'AutoAppearanceTest.cs')) $uiModule


# 毛玻璃预设：参数映射、切换生效、custom 模式、保存重载、旧配置、边界
Invoke-Suite 'AppearancePresetTest' ($baseRefs + $webRef) `
    (@((Join-Path $coreDir 'AppearancePresets.cs'), (Join-Path $coreDir 'Settings.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'AppearancePresetTest.cs')))
  # 图标缓存：快捷方式去箭头、透明通道、缓存键版本化、商店应用

# 文字对比度保底：4 条约束（关闭清空 / 只补偿文字区 / 达标不改像素 / 实际合成验证）
Invoke-Suite 'ContrastTest' $baseRefs `
    (@((Join-Path $coreDir 'ContrastGuard.cs'), (Join-Path $coreDir 'Settings.cs'), (Join-Path $coreDir 'AppearancePresets.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'ContrastTest.cs')))
  Invoke-Suite 'IconTest' $wpfRefs `
    @((Join-Path $testDir 'IconTest.cs')) $uiModule
# 系统级搜索：Instant 行为回归 + 确认磁盘搜索逻辑已彻底移除
Invoke-Suite 'SearchTest' $baseRefs `
    (@((Join-Path $coreDir 'SystemSearch.cs'), (Join-Path $coreDir 'SearchRanking.cs'), (Join-Path $coreDir 'NameMatch.cs'), (Join-Path $coreDir 'Pinyin.cs'), (Join-Path $coreDir 'AppPaths.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $testDir 'SearchTest.cs')))
Invoke-Suite 'FullscreenTest' $wpfRefs `
    @((Join-Path $testDir 'FullscreenTest.cs')) $uiModule

# 搜索合并：主（MatchCatalog）+ 补充（Instant）的去重/排序/上限
Invoke-Suite 'SearchMergeTest' $baseRefs `
    (@((Join-Path $coreDir 'SystemSearch.cs'), (Join-Path $coreDir 'SearchRanking.cs'), (Join-Path $coreDir 'AppPaths.cs'), (Join-Path $coreDir 'NameMatch.cs'), (Join-Path $coreDir 'Pinyin.cs'), (Join-Path $coreDir 'Log.cs'), (Join-Path $coreDir 'Catalog.cs'), (Join-Path $coreDir 'Settings.cs'), (Join-Path $coreDir 'AppearancePresets.cs'), (Join-Path $coreDir 'Migration.cs'), (Join-Path $coreDir 'JsonIO.cs'), (Join-Path $coreDir 'AppDedup.cs'), (Join-Path $coreDir 'ShortcutResolver.cs'), (Join-Path $coreDir 'RegistryScanner.cs'), (Join-Path $coreDir 'StoreAppScanner.cs'), (Join-Path $coreDir 'PortableScanner.cs'), (Join-Path $coreDir 'NativeScanner.cs'), (Join-Path $coreDir 'CategoryRules.cs'), (Join-Path $coreDir 'CategoryOverrides.cs'), (Join-Path $coreDir 'HiddenApps.cs'), (Join-Path $coreDir 'HideReason.cs'), (Join-Path $coreDir 'UsageStore.cs'), (Join-Path $testDir 'SearchMergeTest.cs')))

Invoke-Suite 'TaskbarCreatedTest' $wpfRefs `
    @((Join-Path $testDir 'TaskbarCreatedTest.cs')) $uiModule

# 任务栏稳定性：500 次事件风暴、generation、有限重试、负坐标与混合 DPI 几何
Invoke-Suite 'TaskbarStabilityTest' $wpfRefs `
    @((Join-Path $testDir 'TaskbarStabilityTest.cs')) $uiModule

# 四叶草按钮：原生 Button、Tab/焦点、UIAutomation InvokePattern 与冗余状态文本
Invoke-Suite 'TaskbarAccessibilityTest' $wpfRefs `
    @((Join-Path $testDir 'TaskbarAccessibilityTest.cs')) $uiModule

# 任务栏行高亮判定：输入回调只读缓存后，「哪一行该亮」的纯逻辑
Invoke-Suite 'ActiveRowTest' $wpfRefs `
    @((Join-Path $testDir 'ActiveRowTest.cs')) $uiModule


# 右键菜单结构：顶层 8 项、顺序、分隔线、子菜单归属、状态绑定
Invoke-Suite 'MenuStructureTest' $wpfRefs `
    @((Join-Path $testDir 'MenuStructureTest.cs')) $uiModule

# Brand compatibility, shared native buttons and sandbox-only safe update/rollback.
Invoke-Suite 'ProjectContractTest' $wpfRefs `
    @((Join-Path $testDir 'ProjectContractTest.cs')) $uiModule

# 主面板缩放：顶部不挤压、网格均匀占满、点击区域同步、保留阅读锚点。
Invoke-Suite 'ResponsiveLayoutTest' $wpfRefs `
    @((Join-Path $testDir 'ResponsiveLayoutTest.cs')) $uiModule

# 「整理与隐藏」外壳完整性：切标签不得覆盖宿主窗口的 Content
Invoke-Suite 'OrganizeShellTest' $wpfRefs `
    @((Join-Path $testDir 'OrganizeShellTest.cs')) $uiModule

# 更改存放目录对话框：默认项必须是「搬过去」+ 文案必须写明会搬多少个文件
Invoke-Suite 'DeskRootDialogTest' $wpfRefs `
    @((Join-Path $testDir 'DeskRootDialogTest.cs')) $uiModule

# 放置提示层：常驻不增删子元素 / 只切 Visibility / 不接收命中 / 令牌 / 高亮态 / 文案
Invoke-Suite 'DropHintTest' $wpfRefs `
    @((Join-Path $testDir 'DropHintTest.cs')) $uiModule

# 文件夹来源拖入（接入点 3）：文案常量 / 混合拖入 / 名额不足 / 已满 / 字段行为
# 拖放光标判定：内部拖动不变 / 不接收页 None / 页判定与 OnPanelDrop 分支一致 / 8 种矩阵
Invoke-Suite 'DropCursorTest' $baseRefs `
    (@((Join-Path $coreDir 'DropCursor.cs'), (Join-Path $coreDir 'DesktopDragGesture.cs'), (Join-Path $testDir 'DropCursorTest.cs')))
# 桌面点击路径：双击打开（此前从未实现）/ 修饰键不误触 / 空白框选 / 24 种矩阵
Invoke-Suite 'DeskClickActionTest' $baseRefs `
    (@((Join-Path $coreDir 'DeskClickAction.cs'), (Join-Path $testDir 'DeskClickActionTest.cs')))
# 磁贴点击路径：「常用 / 全部」页改为双击启动 / 单击只选中 / 拖动不误启动 / 24 种矩阵
Invoke-Suite 'TileClickActionTest' $baseRefs `
    (@((Join-Path $coreDir 'TileClickAction.cs'), (Join-Path $testDir 'TileClickActionTest.cs')))
# ---------------- 验收测试 ----------------

# 窗口位置记忆：存取 / 最大化 / 最小尺寸 / 越界 / 损坏回退
Invoke-Suite 'WindowPosTest' $wpfRefs `
    @((Join-Path $testDir 'WindowPosTest.cs')) $uiModule
# 真实创建 PanelWindow，检查界面确实画出来了，并输出 JSON 证据报告。

# 自定义背景图：导入 / 校验 / 缩放 / 回退 / 清除
Invoke-Suite 'BackgroundStoreTest' $wpfRefs `
    @((Join-Path $testDir 'BackgroundStoreTest.cs')) $uiModule
# 强制使用临时目录，拒绝接触用户真实 config（见 AcceptanceTest.cs 的安全闸）。

# Wallpaper Engine 集成：目录 / 解析 / 穿越防护 / 视频复制 / 暗度 / 回退
Invoke-Suite 'WallpaperEngineTest' $wpfRefs `
    @((Join-Path $testDir 'WallpaperEngineTest.cs')) $uiModule

if ($CoreOnly) {
    Complete-TestRun
}

$acceptanceReport = Join-Path $outDir 'acceptance-report.json'
if ($Suite -and $Suite -notcontains 'AcceptanceTest') { Complete-TestRun; exit $script:failed }
Write-Host '===== AcceptanceTest =====' -ForegroundColor Cyan
$accExe = Join-Path $outDir 'AcceptanceTest.exe'
$acceptanceSw = [System.Diagnostics.Stopwatch]::StartNew()
$acceptanceStatus = 'passed'
$accSources = @(Get-ChildItem $testDir -File -Filter 'AcceptanceTest*.cs' | ForEach-Object { $_.FullName })
& $csc /nologo /target:exe /codepage:65001 ('/out:' + $accExe) $wpfRefs `
    $uiDependencyResources $script:pinyinResourceArg ('/addmodule:' + $uiModule) $accSources 2>&1 |
    Where-Object { $_ -notmatch 'warning CS' }
if ($LASTEXITCODE -ne 0) {
    Write-Host '编译失败: AcceptanceTest' -ForegroundColor Red
    $script:failed++
    $acceptanceStatus = 'compile_failed'
} else {
    $acceptanceOutput = @(& $accExe --report $acceptanceReport 2>&1)
    $acceptanceExitCode = $LASTEXITCODE
    $acceptanceOutput | ForEach-Object { Write-Host $_ }
    $acceptanceAssertions = @($acceptanceOutput |
        Where-Object { ([string]$_) -match '^\s*PASS\s' }).Count
    if ($acceptanceExitCode -ne 0) { $script:failed++; $acceptanceStatus = 'failed' }
}
$acceptanceSw.Stop()
Write-Host ''

$script:executed++
$script:results += [pscustomobject]@{
    name = 'AcceptanceTest'
    status = $acceptanceStatus
    assertions = $(if ($acceptanceStatus -eq 'compile_failed') { 0 } else { $acceptanceAssertions })
    durationMs = [int]$acceptanceSw.ElapsedMilliseconds
}

Complete-TestRun
