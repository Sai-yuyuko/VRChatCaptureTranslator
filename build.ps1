[CmdletBinding()]
param(
    [string]$Output,
    [string]$CompilerPath,
    [string]$WinMetadataDirectory
)

$ErrorActionPreference = 'Stop'
if (-not $Output) { $Output = Join-Path $PSScriptRoot 'dist\VRChatCaptureTranslator.exe' }
if (-not [Environment]::Is64BitProcess) {
    throw 'Run this build script from 64-bit PowerShell.'
}

if ($CompilerPath) {
    $compiler = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CompilerPath)
    if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) { throw "Compiler not found at $compiler" }
} else {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (-not (Test-Path -LiteralPath $vswhere -PathType Leaf)) {
        throw 'Install Visual Studio 2019 or later with the .NET desktop build tools workload, or pass -CompilerPath.'
    }
    $lookup = @('-products', '*', '-requires', 'Microsoft.Component.MSBuild', '-version', '[16.0,)', '-find', 'MSBuild\**\Bin\Roslyn\csc.exe')
    $compiler = & $vswhere @lookup | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (-not $compiler) {
        $compiler = & $vswhere -prerelease @lookup | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    }
    if (-not $compiler) { throw 'Could not find the Visual Studio 2019 or later C# compiler. Add the .NET desktop build tools workload, or pass -CompilerPath.' }
}

$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$targetingPackRoot = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework'
$targetingPacks = Get-ChildItem -LiteralPath $targetingPackRoot -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^v\d+(\.\d+){1,3}$' } | Sort-Object { [version]$_.Name.Substring(1) } -Descending
$gacRuntime = Join-Path $env:WINDIR 'Microsoft.NET\assembly\GAC_MSIL\System.Runtime'
$facadeCandidates = @(
    foreach ($pack in $targetingPacks) { Join-Path $pack.FullName 'Facades\System.Runtime.dll' }
    Join-Path $framework 'Facades\System.Runtime.dll'
    Join-Path $framework 'System.Runtime.dll'
    foreach ($entry in (Get-ChildItem -LiteralPath $gacRuntime -Directory -ErrorAction SilentlyContinue)) {
        Join-Path $entry.FullName 'System.Runtime.dll'
    }
)
$facade = $facadeCandidates | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
if (-not $facade) { throw 'Could not find the .NET Framework System.Runtime facade. Install the .NET Framework 4.8 Developer Pack.' }

if (-not $WinMetadataDirectory) { $WinMetadataDirectory = Join-Path $env:WINDIR 'System32\WinMetadata' }
$metadata = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WinMetadataDirectory)
$references = foreach ($name in @('System', 'System.Core', 'System.Drawing', 'System.Windows.Forms', 'System.Net.Http', 'System.Web.Extensions', 'System.Numerics', 'System.Runtime.WindowsRuntime')) {
    Join-Path $framework "$name.dll"
}
$references += $facade
foreach ($reference in $references) {
    if (-not (Test-Path -LiteralPath $reference -PathType Leaf)) { throw "Missing Windows build reference $reference" }
}
foreach ($name in @('Foundation', 'Globalization', 'Graphics', 'Media', 'Storage')) {
    $partition = Join-Path $metadata "Windows.$name.winmd"
    if (-not (Test-Path -LiteralPath $partition -PathType Leaf)) {
        throw "Missing Windows Runtime metadata at $partition. Use -WinMetadataDirectory to point to the Windows metadata partitions."
    }
    $references += $partition
}

$source = Join-Path $PSScriptRoot 'src'
$vendor = Join-Path $PSScriptRoot 'third_party\openvr'
$bindings = Join-Path $PSScriptRoot 'bindings'
$openVr = Join-Path $vendor 'openvr_api.dll'
$openVrHash = 'E61701F75930B4C47615D17F5901CA62EDF1A948F5EA804D4CBBDC94AD2E6E2E'
if ((Get-FileHash -LiteralPath $openVr -Algorithm SHA256).Hash -ne $openVrHash) {
    throw 'OpenVR DLL SHA-256 mismatch. Restore the Valve v2.12.14 DLL documented in third_party/openvr/README.md.'
}
$Output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
New-Item -ItemType Directory -Path (Split-Path -Parent $Output) -Force | Out-Null
$compilerArgs = @(
    '/noconfig', '/nologo', '/target:winexe', '/platform:x64', '/langversion:7.3', '/optimize+', '/deterministic+', '/utf8output', '/codepage:65001',
    "/out:$Output", "/win32manifest:$source\App.manifest",
    "/resource:$openVr,openvr_api.dll", "/resource:$vendor\LICENSE.txt,OpenVR-LICENSE.txt",
    "/resource:$PSScriptRoot\LICENSE,Project-LICENSE.txt",
    "/resource:$bindings\actions.json,actions.json", "/resource:$bindings\quest-touch.json,quest-touch.json"
)
foreach ($reference in $references) { $compilerArgs += "/r:$reference" }
foreach ($file in @('App.cs', 'Desktop.cs', 'Translation.cs', 'InlineLayer.cs', 'Capture.cs', 'WindowFrame.cs', 'VrOverlay.cs')) {
    $compilerArgs += (Join-Path $source $file)
}
$compilerArgs += (Join-Path $vendor 'openvr_api.cs')

& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE." }
Write-Output "Built $Output"
