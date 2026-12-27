# Use identical VPetLLM.PerfChecks.* files with the two Release builds and their dependencies.
param(
    [Parameter(Mandatory)] [string] $Baseline,
    [string] $Candidate = (Join-Path $PSScriptRoot 'bin/Release/net10.0-windows'),
    [switch] $MatchedOnly
)
$ErrorActionPreference = 'Stop'
$paths = @{ old = $Baseline; new = $Candidate }
$test = 'VPetLLM.PerfChecks.dll'
foreach ($file in $test, 'VPetLLM.PerfChecks.deps.json', 'VPetLLM.PerfChecks.runtimeconfig.json') {
    if ((Get-FileHash (Join-Path $Baseline $file)).Hash -ne (Get-FileHash (Join-Path $Candidate $file)).Hash) {
        throw "Test files must match in both folders ($file)"
    }
}
$options = @('--bench-matched')
if (!$MatchedOnly) {
    $options += '--bench-chat', '--bench-loopback', '--bench-stream', '--bench-shop', '--bench-dispatch', '--bench-reply'
    # Only the WPF test runner has the Dispatcher.Hooks log benchmark.
    $config = Get-Content -LiteralPath (Join-Path $Candidate 'VPetLLM.PerfChecks.runtimeconfig.json') -Raw | ConvertFrom-Json
    if ($config.runtimeOptions.frameworks.name -contains 'Microsoft.WindowsDesktop.App') {
        $options += '--bench-log'
    }
}
$runs = @{}
$reference = $null
$previous = $env:DOTNET_TieredCompilation
try {
    $env:DOTNET_TieredCompilation = '0'
    foreach ($version in 'old','new','new','old','old','new') {
        $checks = @()
        $directory = $paths[$version]
        foreach ($option in $options) {
            $output = dotnet (Join-Path $directory $test) $option
            if ($LASTEXITCODE) { throw "$version $option exited with $LASTEXITCODE`n$output" }
            foreach ($line in $output) {
                if ($line -match 'wire=|digest=') { $checks += $line }
                if ($line -match '^UI dispatcher posts') { Write-Host "$version $line" }
                if ($line -notmatch '^(.+?)\s+([\d.,]+) us/op\s+(\d+) B/op') { continue }
                $key = $Matches[1]
                if (!$runs[$key]) { $runs[$key] = @{ old = @(); new = @() } }
                $runs[$key][$version] += [pscustomobject]@{
                    Time = [double]$Matches[2].Replace(',', '.'); Bytes = [long]$Matches[3]
                }
            }
        }
        if ($checks.Count -lt 6) { throw 'Missing request digests' }
        if ($null -eq $reference) { $reference = $checks -join '|' }
        if (($checks -join '|') -cne $reference) { throw "Different request or retrieval output ($version)" }
        Write-Host "$version $($checks.Count) digests OK"
    }
}
finally { $env:DOTNET_TieredCompilation = $previous }

function New-ComparisonRow($Name, $Before, $After, $OldBytes, $NewBytes) {
    [pscustomobject]@{ Case = $Name; OldUs = $Before; NewUs = $After; Speedup = [Math]::Round($Before / $After, 3);
        OldBytes = $OldBytes; NewBytes = $NewBytes }
}
$rows = foreach ($key in $runs.Keys | Sort-Object) {
    $old = $runs[$key].old
    $new = $runs[$key].new
    if ($old.Count -ne 3 -or $new.Count -ne 3) { throw "Incomplete samples for $key" }
    New-ComparisonRow $key ($old.Time | Sort-Object)[1] ($new.Time | Sort-Object)[1] `
        ($old.Bytes | Sort-Object)[1] ($new.Bytes | Sort-Object)[1]
}
$matched = @($rows | Where-Object { $_.Case -match '^OpenAI (HTTP|SSE)\+SQLite/\d+, 192 chars$' })
if ($matched.Count -ne 6) { throw 'Expected exactly six matched cases' }
$rows
# One of each loopback chat case. The workload excludes inference and rendering.
New-ComparisonRow 'Matched chat (sum of 6 medians)' ($matched.OldUs | Measure-Object -Sum).Sum `
    ($matched.NewUs | Measure-Object -Sum).Sum ($matched.OldBytes | Measure-Object -Sum).Sum `
    ($matched.NewBytes | Measure-Object -Sum).Sum
