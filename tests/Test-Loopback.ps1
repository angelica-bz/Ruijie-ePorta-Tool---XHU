param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '..\Ruijie-WPF'
$program = Join-Path $project "bin\$Configuration\Ruijie ePorta Tool.exe"
$folder = Join-Path $project "obj\$Configuration\Loopback"
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$test = Join-Path $folder 'Loopback.exe'
New-Item -Path $folder -ItemType Directory -Force | Out-Null
Copy-Item -LiteralPath $program -Destination $folder
& $compiler /nologo "/out:$test" "/reference:$program" (Join-Path $PSScriptRoot 'Loopback.cs')
if ($LASTEXITCODE -ne 0) { throw 'Loopback test build failed' }
& $test
if ($LASTEXITCODE -ne 0) { throw 'Loopback test failed' }
