#!/usr/bin/env pwsh
# Builds the deobfuscator into .\bin. The old build stays in place unless the new one succeeds.
# usage: .\build.ps1

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$staging = Join-Path ([IO.Path]::GetTempPath()) ("fable-build-" + [Guid]::NewGuid().ToString('N'))

try {
    & dotnet build (Join-Path $root 'Src\Fable.App\Fable.App.csproj') -c Release -o $staging -v q -nologo
    if ($LASTEXITCODE -ne 0) { Write-Host 'Build failed; .\bin still holds the previous build.' -ForegroundColor Red; exit 1 }

    $bin = Join-Path $root 'bin'
    New-Item -ItemType Directory -Force -Path $bin | Out-Null
    # A deobfuscation that is still running holds its files open; give it a moment to finish.
    for ($attempt = 1; ; $attempt++) {
        try { Copy-Item -Path (Join-Path $staging '*') -Destination $bin -Recurse -Force; break }
        catch { if ($attempt -ge 30) { throw 'Close any running deobfuscation and build again: files in .\bin are in use.' }; Start-Sleep -Seconds 2 }
    }
    Write-Host "Built $(Join-Path $bin 'fable.dll')" -ForegroundColor Green
}
finally { if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force } }
