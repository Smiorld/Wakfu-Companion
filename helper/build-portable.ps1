param([string]$Output = "tmp/wakfu-companion-portable")

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
Push-Location -LiteralPath $repo
try {
    dotnet publish helper/WakfuCompanion.csproj -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=None -o $Output
    if ($LASTEXITCODE -ne 0) { throw "Could not publish the companion." }

    $compiler = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    $cleanup = Join-Path (Resolve-Path -LiteralPath $Output).Path "WakfuCompanionCleanup.exe"
    $cleanupSource = Join-Path $PSScriptRoot "Cleanup.cs"
    $icon = Join-Path $repo "public\favicon.ico"
    & $compiler /nologo /target:winexe /platform:anycpu /codepage:65001 `
        /reference:System.Windows.Forms.dll "/win32icon:$icon" "/out:$cleanup" $cleanupSource
    if ($LASTEXITCODE -ne 0) { throw "Could not build the cleanup utility." }
}
finally {
    Pop-Location
}
