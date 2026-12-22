param([switch]$Release)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "找不到 csc.exe: $csc" }
$exe = Join-Path $root 'osu_filter_sync.exe'
Push-Location $root
try {
& $csc /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 "/win32icon:$root\app.ico" "/win32manifest:$root\app.manifest" /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.Windows.Forms.dll "/out:$exe" "$root\Program.cs" "$root\Convert.cs" "$root\Speed.cs" "$root\Theme.cs" "$root\Combine.cs"
    if ($LASTEXITCODE -ne 0) { throw "编译失败 (csc exit $LASTEXITCODE)" }
} finally {
    Pop-Location
}
Write-Host "编译成功: $exe ($((Get-Item -LiteralPath $exe).Length) B)"

if ($Release) {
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
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($dist, $zip)
    Write-Host "发布包: $zip ($((Get-Item -LiteralPath $zip).Length) B)"
}
