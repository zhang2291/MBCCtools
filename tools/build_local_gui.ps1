[CmdletBinding()]
param(
    [string]$MfaRoot = (Join-Path (Join-Path $PSScriptRoot '..') '..\MFAAvalonia'),
    [string]$OutputDirectory = (Join-Path (Join-Path $PSScriptRoot '..') 'artifacts\desktop'),
    [string]$ResourceVersion,
    [string]$RuntimeFrameworkVersion,
    [switch]$IncludeWorkbench
)

$ErrorActionPreference = 'Stop'
$sourceRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$mfaRootPath = (Resolve-Path -LiteralPath $MfaRoot).ProviderPath
$project = Join-Path $mfaRootPath 'MFAAvalonia.Desktop\MFAAvalonia.Desktop.csproj'
$embeddedPythonDirectory = Join-Path $sourceRoot 'agent\python'
$embeddedPython = Join-Path $embeddedPythonDirectory 'python.exe'
if (!(Test-Path -LiteralPath $project -PathType Leaf)) { throw "MFAAvalonia desktop project not found: $project" }
if (!(Test-Path -LiteralPath $embeddedPython -PathType Leaf)) { throw "Bundled Python not found: $embeddedPython" }
if (!$ResourceVersion) {
    $marker = Join-Path $sourceRoot '.resource-version'
    if (Test-Path -LiteralPath $marker -PathType Leaf) {
        $ResourceVersion = (Get-Content -LiteralPath $marker -Raw).Trim()
    }
}
if ($ResourceVersion) {
    $timestamp = [DateTime]::MinValue
    if (![DateTime]::TryParseExact($ResourceVersion, 'yyyyMMdd-HHmmss',
            [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref] $timestamp)) {
        throw "Invalid resource version: $ResourceVersion"
    }
}

$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$stageRoot = Join-Path $tempRoot ('mbcc-pc-package-' + [Guid]::NewGuid().ToString('N'))
$stage = Join-Path $stageRoot 'package'
$verified = Join-Path $stageRoot 'unpacked'
$zipName = 'MBCCtools-PC-win-x64-' + (Get-Date -Format 'yyyyMMdd-HHmmssfff') + '.zip'
[void][IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory))
$output = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) $zipName
$pending = $output + '.partial'
if ((Test-Path -LiteralPath $output) -or (Test-Path -LiteralPath $pending)) { throw "Output already exists: $output" }
[void][IO.Directory]::CreateDirectory($stageRoot)

function Invoke-CheckedNative {
    param([string]$Program, [string[]]$Arguments)
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Program exited with code $LASTEXITCODE." }
}

try {
    $publish = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '-p:Platform=x64',
                 '--self-contained', 'true', '-o', $stage, '-v:q')
    if ($RuntimeFrameworkVersion) { $publish += "-p:RuntimeFrameworkVersion=$RuntimeFrameworkVersion" }
    Invoke-CheckedNative -Program 'dotnet' -Arguments $publish

    if ($IncludeWorkbench) {
        $recorderRoot = Join-Path $sourceRoot 'tools/recorder'
        $recorderProject = Join-Path $recorderRoot 'source/MBCCtools.Recorder.csproj'
        $workbench = Join-Path $stage 'tools/workbench'
        Invoke-CheckedNative -Program 'dotnet' -Arguments @(
            'publish', $recorderProject, '-c', 'Release', '-r', 'win-x64',
            '--self-contained', 'true', '-o', $workbench, '-v:q')
        $licenses = Join-Path $workbench 'licenses'
        [void][IO.Directory]::CreateDirectory($licenses)
        Copy-Item -LiteralPath (Join-Path $recorderRoot 'source/MPE-Recorder-LICENSE.txt') -Destination $licenses
        $example = '密令进出测试-录制工程.json'
        $exampleLocation = Join-Path $workbench $example
        Copy-Item -LiteralPath (Join-Path (Join-Path $recorderRoot 'examples') $example) -Destination $exampleLocation
        Invoke-CheckedNative -Program 'dotnet' -Arguments @(
            (Join-Path $workbench 'MBCCtools.Recorder.dll'), '--draft-check', $exampleLocation)
    }

    foreach ($folder in @('agent', 'resource')) {
        & robocopy.exe (Join-Path $sourceRoot $folder) (Join-Path $stage $folder) /E /XJ /XD __pycache__ .git $embeddedPythonDirectory /XF *.pyc *.pyo /R:1 /W:1 /NFL /NDL /NJH /NJS /NP
        if ($LASTEXITCODE -ge 8) { throw "Could not copy $folder (robocopy result $LASTEXITCODE)." }
    }
    Invoke-CheckedNative -Program $embeddedPython -Arguments @(
        '-I', (Join-Path $PSScriptRoot 'copy_desktop_python.py'), (Join-Path $stage 'agent\python'))
    Copy-Item -LiteralPath (Join-Path $sourceRoot 'interface.json') -Destination $stage
    Copy-Item -LiteralPath (Join-Path $sourceRoot 'LICENSE') -Destination (Join-Path $stage 'MBCCtools-LICENSE.txt')
    Copy-Item -LiteralPath (Join-Path $mfaRootPath 'LICENSE') -Destination (Join-Path $stage 'MFAAvalonia-LICENSE.txt')
    if ($ResourceVersion) {
        [IO.File]::WriteAllText((Join-Path $stage '.resource-version'), $ResourceVersion + "`n")
    }

    @'
@echo off
setlocal
set "MFA_PROJECT_ROOT=%~dp0"
set "MFA_DATA_ROOT=%~dp0"
set "PYTHONNOUSERSITE=1"
set "PYTHONPATH="
set "PYTHONHOME="
set "MAAFW_BINARY_PATH=%~dp0runtimes\win-x64\native"
start "" "%~dp0MFAAvalonia.exe"
'@ | Set-Content -LiteralPath (Join-Path $stage 'Start-MBCCtools.cmd') -Encoding Ascii

    @'
MBCCtools Windows x64 测试版

1. 完整解压到一个新目录，再双击 Start-MBCCtools.cmd。
2. 如果正在运行旧版 MFAAvalonia，请先退出旧版。
3. 在主页选择安卓模拟器的 ADB 设备。抽卡采集前打开要采集的游戏记录页。
4. 测试包首次启动会在自己的目录创建配置和档案。要测试已有档案时，先用副本。

包内包含 .NET 运行时、Python Agent 和游戏识别资源。
需要模拟器或可用的 ADB 安卓设备。
'@ | Set-Content -LiteralPath (Join-Path $stage '开始使用.txt') -Encoding utf8

    foreach ($name in @('.git', 'config', 'data', 'logs', 'backup')) {
        if (Test-Path -LiteralPath (Join-Path $stage $name)) { throw "Unexpected private directory in package: $name" }
    }
    foreach ($name in @('MFAAvalonia.exe', 'coreclr.dll', 'runtimes\win-x64\native\MaaAgentServer.dll',
                          'agent\python\python.exe', 'interface.json')) {
        if (!(Test-Path -LiteralPath (Join-Path $stage $name) -PathType Leaf)) { throw "Missing package file: $name" }
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $pending, [IO.Compression.CompressionLevel]::Optimal, $false)
    [IO.Compression.ZipFile]::ExtractToDirectory($pending, $verified)

    $python = Join-Path $verified 'agent\python\python.exe'
    Invoke-CheckedNative -Program $python -Arguments @('-I','-X','utf8','-c','import maa, numpy, openpyxl, PIL')
    $response = & $python -E -s -X utf8 (Join-Path $verified 'agent\gacha_records.py') snapshot --root $verified --category default-0
    if ($LASTEXITCODE -ne 0) { throw 'Packaged archive CLI failed.' }
    $snapshot = $response | ConvertFrom-Json
    if ($snapshot.selected_category -ne 'default-0' -or $snapshot.total -ne 0) { throw 'Unexpected archive content.' }
    foreach ($name in @('MFAAvalonia.exe', 'agent\main.py', 'agent\gacha_records.py', 'agent\inventory.py', 'interface.json')) {
        if ((Get-FileHash -LiteralPath (Join-Path $stage $name)).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $verified $name)).Hash) {
            throw "Extracted file differs from the staged package: $name"
        }
    }

    if ($IncludeWorkbench) {
        foreach ($name in @('MBCCtools.Recorder.exe', 'models/ocr/det.onnx', '密令进出测试-录制工程.json')) {
            $relative = Join-Path 'tools/workbench' $name
            if ((Get-FileHash -LiteralPath (Join-Path $stage $relative)).Hash -ne
                (Get-FileHash -LiteralPath (Join-Path $verified $relative)).Hash) {
                throw "Extracted workbench file differs: $name"
            }
        }
    }
    [IO.File]::Move($pending, $output)
    $hash = (Get-FileHash -LiteralPath $output -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($output + '.sha256', "$hash  $zipName`n")
    Get-Item -LiteralPath $output | Select-Object FullName, Length
    Write-Output "SHA-256 $hash"
}
finally {
    if (Test-Path -LiteralPath $pending) { Remove-Item -LiteralPath $pending }
    $checked = (Resolve-Path -LiteralPath $stageRoot).ProviderPath
    if ((Split-Path -Parent $checked) -ne $tempRoot -or (Split-Path -Leaf $checked) -notmatch '^mbcc-pc-package-[0-9a-f]{32}$') {
        throw "Unexpected temporary path: $checked"
    }
    Remove-Item -LiteralPath $checked -Recurse
}
