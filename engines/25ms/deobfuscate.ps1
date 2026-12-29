#!/usr/bin/env pwsh
# Deobfuscates one script. Nothing in the input is ever executed.
# usage: .\deobfuscate.ps1 <input> [output] [--verbose] [--listing]
#        output defaults to out\<input name>.lua
param(
    [Parameter(Mandatory = $true, Position = 0)][string]$InputFile,
    [Parameter(Position = 1)][string]$OutputFile,
    [Parameter(ValueFromRemainingArguments = $true)][string[]]$Options
)

$ErrorActionPreference = 'Stop'
if ($OutputFile -like '--*') { $Options = @($OutputFile) + @($Options | Where-Object { $_ }); $OutputFile = '' }
if (-not (Test-Path -LiteralPath $InputFile -PathType Leaf)) { Write-Host "No such file: $InputFile" -ForegroundColor Red; exit 2 }
if (-not $OutputFile) { $OutputFile = Join-Path (Join-Path $PSScriptRoot 'out') ([IO.Path]::GetFileNameWithoutExtension($InputFile) + '.lua') }

$program = Join-Path $PSScriptRoot 'bin\fable.dll'
if (-not (Test-Path -LiteralPath $program)) {
    & (Join-Path $PSScriptRoot 'build.ps1')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$arguments = @($InputFile, $OutputFile) + @($Options | Where-Object { $_ })
& dotnet $program @arguments
exit $LASTEXITCODE
