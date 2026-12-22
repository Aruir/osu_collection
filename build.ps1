# 用法：.\build.ps1            只编译
#       .\build.ps1 -Release   编译并打包 dist\osu_filter_sync-win-x64.zip（缺少组件时报错；确实要打不完整的包加 -AllowIncomplete）
param([switch]$Release, [switch]$AllowIncomplete)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "找不到 csc.exe: $csc" }
$exe = Join-Path $root 'osu_filter_sync.exe'
Push-Location $root
try {
& $csc /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 "/win32icon:$root\app.ico" "/win32manifest:$root\app.manifest" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll "/out:$exe" "$root\Program.cs" "$root\Convert.cs" "$root\Speed.cs" "$root\Theme.cs" "$root\Combine.cs" "$root\Overlay.cs" "$root\Library.cs" "$root\Startup.cs" "$root\Launch.cs"
    if ($LASTEXITCODE -ne 0) { throw "编译失败 (csc exit $LASTEXITCODE)" }
} finally {
    Pop-Location
}
Write-Host "编译成功: $exe ($((Get-Item -LiteralPath $exe).Length) B)"

if ($Release) {
    # 发布包必须让没有任何开发环境的人解压就能用，所以先检查组件是否齐全
    $missing = @()
    foreach ($c in @(
        @('analyzer\js\pipeline\runAnalysisPipeline.js', '分析器本体，获取方式见 analyzer\README.md'),
        @('analyzer\node_modules\onnxruntime-common', '在 analyzer 目录运行 npm install'),
        @('hook\inject.exe', '构建方式见 hook\README.md'),
        @('hook\osu_coll_hook.dll', '构建方式见 hook\README.md'),
        @('hook\0Harmony.dll', '来自 NuGet 包 Lib.Harmony 2.3.1.1'),
        @('node\node.exe', '从 nodejs.org 下载 Windows x64 的 zip，取出 node.exe'),
        @('node\LICENSE.txt', '同一个 zip 里的 LICENSE，改名为 LICENSE.txt'),
        @('tosu-plugin', 'tosu 插件')
    )) { if (-not (Test-Path -LiteralPath (Join-Path $root $c[0]))) { $missing += "  $($c[0])  （$($c[1])）" } }
    $dll = Join-Path $root 'hook\osu_coll_hook.dll'
    if (Test-Path -LiteralPath $dll) {
        $newest = Get-ChildItem -LiteralPath (Join-Path $root 'hook\oscoll_hook') -Filter *.cs | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($newest.LastWriteTime -gt (Get-Item -LiteralPath $dll).LastWriteTime) { $missing += "  hook\osu_coll_hook.dll 比源码 $($newest.Name) 旧，需要重新构建" }
    }
    if ($missing.Count -gt 0) {
        $text = "发布包组件不完整：`n" + ($missing -join "`n")
        if ($AllowIncomplete) { Write-Host "警告: $text" } else { throw $text }
    }
    $dist = Join-Path $root 'dist\osu_filter_sync-win-x64'
    $zip = Join-Path $root 'dist\osu_filter_sync-win-x64.zip'
    if (Test-Path -LiteralPath $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }
    New-Item -ItemType Directory -Path $dist | Out-Null
    foreach ($f in @('osu_filter_sync.exe','osu_filter_sync.exe.config','app.ico','app.manifest','README.txt','README.md','LICENSE','THIRD_PARTY_LICENSES.md')) {
        $src = Join-Path $root $f
        if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $dist }
    }
    $ana = Join-Path $root 'analyzer'
    if (Test-Path -LiteralPath $ana) {
        $adst = Join-Path $dist 'analyzer'
        New-Item -ItemType Directory -Path $adst | Out-Null
        foreach ($f in @('analyze_batch.mjs','package.json','package-lock.json','README.md')) {
            $src = Join-Path $ana $f
            if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $adst }
        }
        foreach ($d in @('js','node_modules')) {
            $src = Join-Path $ana $d
            if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $adst $d) -Recurse }
        }
    }
    $hkSrc = Join-Path $root 'hook'
    $hkFiles = @('inject.exe','osu_coll_hook.dll','0Harmony.dll')
    $hkOk = $true
    foreach ($f in $hkFiles) { if (-not (Test-Path -LiteralPath (Join-Path $hkSrc $f))) { $hkOk = $false } }
    if ($hkOk) {
        $hkDst = Join-Path $dist 'hook'
        New-Item -ItemType Directory -Path $hkDst | Out-Null
        foreach ($f in $hkFiles) { Copy-Item -LiteralPath (Join-Path $hkSrc $f) -Destination $hkDst }
    } else {
        Write-Host "警告: hook 文件不完整，发布包未包含 hook\"
    }
    $ndSrc = Join-Path $root 'node'
    if (Test-Path -LiteralPath (Join-Path $ndSrc 'node.exe')) {
        $ndDst = Join-Path $dist 'node'
        New-Item -ItemType Directory -Path $ndDst | Out-Null
        Copy-Item -LiteralPath (Join-Path $ndSrc 'node.exe') -Destination $ndDst
        $ndLic = Join-Path $ndSrc 'LICENSE.txt'
        if (Test-Path -LiteralPath $ndLic) { Copy-Item -LiteralPath $ndLic -Destination $ndDst }
    } else {
        Write-Host "警告: 缺少便携 node，发布包未包含 node\"
    }
    Copy-Item -LiteralPath (Join-Path $root 'tosu-plugin') -Destination $dist -Recurse
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # 不用 CreateFromDirectory：它在 .NET Framework 下会写成反斜杠路径，部分解压软件会解成一堆带 \ 的文件名
    $z = [System.IO.Compression.ZipFile]::Open($zip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($f in Get-ChildItem -LiteralPath $dist -Recurse -File) {
            $rel = $f.FullName.Substring($dist.Length + 1).Replace('\', '/')
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($z, $f.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    } finally { $z.Dispose() }
    Write-Host "发布包: $zip ($((Get-Item -LiteralPath $zip).Length) B)"
}
