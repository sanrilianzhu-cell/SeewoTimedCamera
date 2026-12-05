$ErrorActionPreference = "Stop"
$testRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectRoot = Split-Path -Parent $testRoot
$binDir = Join-Path $testRoot "bin"
$compiler = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$frameworkDir = Split-Path -Parent $compiler

if (-not (Test-Path -LiteralPath $compiler)) {
    throw "未找到 .NET Framework C# 编译器。"
}

New-Item -ItemType Directory -Path $binDir -Force | Out-Null
$output = Join-Path $binDir "SelfTests.exe"
$directShowLib = Join-Path $projectRoot "lib\DirectShowLib.dll"

if (-not (Test-Path -LiteralPath $directShowLib)) {
    throw "缺少 DirectShowLib.dll。"
}

$sources = @(
    (Join-Path $projectRoot "AppInfrastructure.cs"),
    (Join-Path $projectRoot "AppSettings.cs"),
    (Join-Path $projectRoot "AutoStartManager.cs"),
    (Join-Path $projectRoot "TimeSync.cs"),
    (Join-Path $projectRoot "CameraSelection.cs"),
    (Join-Path $projectRoot "CameraCapture.cs"),
    (Join-Path $projectRoot "SnapshotWriter.cs"),
    (Join-Path $testRoot "SelfTests.cs")
)

$references = @(
    "System.dll",
    "System.Core.dll",
    "System.Drawing.dll",
    "System.Xml.dll",
    "System.Security.dll"
) | ForEach-Object { Join-Path $frameworkDir $_ }

$arguments = @(
    "/nologo",
    "/target:exe",
    "/platform:anycpu",
    "/codepage:65001",
    "/out:$output"
)
foreach ($reference in $references) {
    $arguments += "/reference:$reference"
}
$arguments += "/reference:$directShowLib"
$arguments += $sources

& $compiler $arguments
if ($LASTEXITCODE -ne 0) {
    throw "自测程序编译失败。"
}

Copy-Item -LiteralPath $directShowLib `
    -Destination (Join-Path $binDir "DirectShowLib.dll") -Force
& $output
exit $LASTEXITCODE
