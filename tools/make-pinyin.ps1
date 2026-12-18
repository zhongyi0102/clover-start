# 生成 res\pinyin.bin：汉字 -> 无调拼音 紧凑二进制映射表（构建时作为 EmbeddedResource 嵌入程序集）。
#
# 数据来源：pinyin-pro（https://github.com/zh-lx/pinyin-pro）
#   MIT License, Copyright (c) 2022-present zh-lx
#   取它的单字字典 dist/esm/data/dict1.mjs，用 tools\pinyin-data\extract.mjs
#   导出成 pinyin-table.txt（每行「码位 无调拼音」），再由本脚本编成二进制表。
#
# 二进制格式（Little-Endian）：
#   [4B magic "CLPY"]
#   [2B uint16 version = 1]
#   [2B uint16 syllableCount]
#   syllableCount × ([1B len][len B ASCII syllable])
#   [4B int32 entryCount]
#   entryCount × ([2B uint16 codeDelta][2B uint16 syllableIndex])
#
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\make-pinyin.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$outFile = Join-Path $root 'res\pinyin.bin'
$tableFile = Join-Path $PSScriptRoot 'pinyin-data\pinyin-table.txt'

$table = [System.Collections.Generic.Dictionary[int, string]]::new()
if (-not (Test-Path $tableFile)) {
    throw "找不到 $tableFile。先按 tools\pinyin-data\README.md 生成它，再跑本脚本。"
}

foreach ($line in Get-Content $tableFile -Encoding UTF8) {
    $t = $line.Trim()
    if ($t.Length -eq 0 -or $t.StartsWith('#')) { continue }
    $sp = $t.IndexOf(' ')
    if ($sp -le 0) { continue }
    $code = 0
    if (-not [int]::TryParse($t.Substring(0, $sp), [ref]$code)) { continue }
    if ($code -le 0 -or $code -gt 0xFFFF) { continue }
    $py = $t.Substring($sp + 1).Trim()
    if ($py -notmatch '^[a-z]+$') { continue }
    if ($py.Length -lt 1 -or $py.Length -gt 7) { continue }
    if (-not $table.ContainsKey($code)) { $table[$code] = $py }
}

if ($table.Count -eq 0) { throw "拼音表为空：$tableFile" }

$syllableSet = New-Object System.Collections.Generic.SortedSet[string]
foreach ($py in $table.Values) { [void]$syllableSet.Add($py) }
$syllables = @($syllableSet)
$syllIndex = @{}
for ($k = 0; $k -lt $syllables.Count; $k++) { $syllIndex[$syllables[$k]] = $k }

$sorted = @($table.GetEnumerator() | Sort-Object { $_.Key })

$dir = Split-Path -Parent $outFile
if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }

$ms = New-Object System.IO.MemoryStream
$bw = New-Object System.IO.BinaryWriter($ms, [System.Text.Encoding]::ASCII)
try {
    $bw.Write([System.Text.Encoding]::ASCII.GetBytes('CLPY'))
    $bw.Write([uint16]1)
    $bw.Write([uint16]$syllables.Count)
    foreach ($s in $syllables) {
        $bytes = [System.Text.Encoding]::ASCII.GetBytes($s)
        $bw.Write([byte]$bytes.Length)
        $bw.Write($bytes)
    }
    $bw.Write([int32]$sorted.Count)
    $prev = 0
    foreach ($kv in $sorted) {
        $code = [int]$kv.Key
        $delta = $code - $prev
        if ($delta -lt 0 -or $delta -gt 65535) { throw "code delta out of uint16 range: $delta" }
        $bw.Write([uint16]$delta)
        $bw.Write([uint16]$syllIndex[$kv.Value])
        $prev = $code
    }
    $bw.Flush()
    [System.IO.File]::WriteAllBytes($outFile, $ms.ToArray())
} finally {
    $bw.Dispose()
    $ms.Dispose()
}

"生成 $outFile"
"音节数: $($syllables.Count)   汉字数: $($sorted.Count)"
"文件大小: " + [math]::Round((Get-Item $outFile).Length / 1KB, 1) + " KB"
