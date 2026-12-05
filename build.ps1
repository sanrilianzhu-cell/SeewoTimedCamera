param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$releaseDir = Join-Path $projectRoot "release"
$compiler = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$frameworkDir = Split-Path -Parent $compiler

if (-not (Test-Path -LiteralPath $compiler)) {
    throw "未找到 Windows .NET Framework C# 编译器：$compiler"
}

New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

$sources = Get-ChildItem -Path $projectRoot -Filter "*.cs" -File |
    Sort-Object Name |
    ForEach-Object { $_.FullName }

if (-not $sources) {
    throw "没有找到 C# 源文件。"
}

$references = @(
    "System.dll",
    "System.Core.dll",
    "System.Drawing.dll",
    "System.Windows.Forms.dll",
    "System.Xml.dll",
    "System.Security.dll"
) | ForEach-Object { Join-Path $frameworkDir $_ }

$outputExe = Join-Path $releaseDir "希沃定时拍照.exe"
$manifest = Join-Path $projectRoot "app.manifest"
$directShowLib = Join-Path $projectRoot "lib\DirectShowLib.dll"

if (-not (Test-Path -LiteralPath $directShowLib)) {
    throw "缺少 DirectShowLib.dll：$directShowLib"
}

$arguments = @(
    "/nologo",
    "/target:winexe",
    "/platform:anycpu",
    "/optimize+",
    "/codepage:65001",
    "/win32manifest:$manifest",
    "/out:$outputExe"
)

foreach ($reference in $references) {
    if (-not (Test-Path -LiteralPath $reference)) {
        throw "缺少 .NET Framework 引用程序集：$reference"
    }
    $arguments += "/reference:$reference"
}
$arguments += "/reference:$directShowLib"

$arguments += $sources

Write-Host "正在编译希沃定时拍照..."
& $compiler $arguments
if ($LASTEXITCODE -ne 0) {
    throw "编译失败，csc 退出码：$LASTEXITCODE"
}

Copy-Item -LiteralPath (Join-Path $projectRoot "README.md") `
    -Destination (Join-Path $releaseDir "使用说明.txt") -Force
Copy-Item -LiteralPath $directShowLib `
    -Destination (Join-Path $releaseDir "DirectShowLib.dll") -Force
Copy-Item -LiteralPath (Join-Path $projectRoot "THIRD-PARTY-NOTICES.txt") `
    -Destination (Join-Path $releaseDir "THIRD-PARTY-NOTICES.txt") -Force

$exeInfo = Get-Item -LiteralPath $outputExe
$hash = Get-FileHash -LiteralPath $outputExe -Algorithm SHA256
$checksum = "$($hash.Hash)  $($exeInfo.Name)`r`n"
[System.IO.File]::WriteAllText(
    (Join-Path $releaseDir "SHA256.txt"),
    $checksum,
    [System.Text.UTF8Encoding]::new($false)
)

Write-Host ""
Write-Host "编译完成：$outputExe"
Write-Host ("文件大小：{0:N0} 字节" -f $exeInfo.Length)
Write-Host "SHA256：$($hash.Hash)"
