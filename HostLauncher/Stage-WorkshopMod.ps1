param(
    [Parameter(Mandatory)] [string]$ModRoot,
    [Parameter(Mandatory)] [string]$WpfBuild,
    [Parameter(Mandatory)] [string]$AvaloniaBuild,
    [Parameter(Mandatory)] [string]$Destination
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $ModRoot).Path
$wpf = (Resolve-Path -LiteralPath $WpfBuild).Path
$avalonia = (Resolve-Path -LiteralPath $AvaloniaBuild).Path
$destinationPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
$launcher = Join-Path $PSScriptRoot 'bin/Release/net8.0/VPetLLM.HostLauncher.dll'

if (Test-Path -LiteralPath $destinationPath) {
    throw "Choose a new staging directory: $destinationPath"
}

$managed = @(
    'VPetLLM.dll',
    '0Harmony.dll',
    'Microsoft.Data.Sqlite.dll',
    'Newtonsoft.Json.dll',
    'SQLitePCLRaw.batteries_v2.dll',
    'SQLitePCLRaw.core.dll',
    'SQLitePCLRaw.provider.e_sqlite3.dll'
)
$windowsSqlite = @('win-x64', 'win-x86') | ForEach-Object { "runtimes/$_/native/e_sqlite3.dll" }
$posixSqlite = @('linux-x64', 'linux-arm64', 'linux-musl-x64', 'linux-musl-arm64') | ForEach-Object { "runtimes/$_/native/libe_sqlite3.so" }
$posixSqlite += @('osx-x64', 'osx-arm64') | ForEach-Object { "runtimes/$_/native/libe_sqlite3.dylib" }
$windowsSecureCommunication = @('win-x64', 'win-x86') | ForEach-Object { "runtimes/$_/native/VPetLLM.SecureCommunication.dll" }
$posixSecureCommunication = @(
    'runtimes/linux-x64/native/libVPetLLM.SecureCommunication.so',
    'runtimes/osx-arm64/native/libVPetLLM.SecureCommunication.dylib',
    'runtimes/THIRD-PARTY-NOTICES.txt'
)
$assets = 'info.lps', 'icon.png', 'lang'
$wpfFiles = $managed + $windowsSqlite + $windowsSecureCommunication
$avaloniaFiles = $managed + $windowsSqlite + $posixSqlite + $windowsSecureCommunication + $posixSecureCommunication + @(
    'NAudio.Core.dll',
    'NAudio.WinMM.dll',
    'Microsoft.Win32.SystemEvents.dll',
    'System.Configuration.ConfigurationManager.dll',
    'System.Diagnostics.EventLog.dll',
    'System.Drawing.Common.dll',
    'System.Security.Cryptography.ProtectedData.dll'
)
$files = @{}
foreach ($asset in $assets) {
    $files[$asset] = Join-Path $source $asset
}
$files['plugin/VPetLLM.HostLauncher.dll'] = $launcher
$files['plugin/wpf/VPetLLM_lang'] = Join-Path $source 'plugin/VPetLLM_lang'
$files['plugin/wpf/mpv'] = Join-Path $source 'plugin/mpv'
$files['plugin/avalonia/VPetLLM_lang'] = Join-Path $source 'plugin/VPetLLM_lang'
$files['plugin/avalonia/mpv'] = Join-Path $source 'plugin/mpv'
foreach ($file in $wpfFiles) {
    $files["plugin/wpf/$file"] = Join-Path $wpf $file
}
foreach ($file in $avaloniaFiles) {
    $files["plugin/avalonia/$file"] = Join-Path $avalonia $file
}

foreach ($file in $files.Values) {
    if (-not (Test-Path -LiteralPath $file)) {
        throw "Required staging input is missing: $file"
    }
}
foreach ($relativePath in $files.Keys) {
    $target = Join-Path $destinationPath $relativePath
    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath $files[$relativePath] -Destination $target -Recurse
}

Get-Item -LiteralPath $destinationPath
