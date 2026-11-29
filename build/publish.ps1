<#
.SYNOPSIS
    Publishes RaopCast.exe (tray app) and raopcast-cli.exe as self-contained single-file
    executables for 64-bit Windows, plus a SHA256SUMS.txt file.
.EXAMPLE
    ./build/publish.ps1 -OutputDirectory artifacts
#>
param(
    [string]$OutputDirectory = "artifacts",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$out = if ([IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory } else { Join-Path $root $OutputDirectory }
$staging = Join-Path $out "staging"
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $staging | Out-Null

$projects = @(
    @{ Path = "src/RaopCast.App/RaopCast.App.csproj"; Exe = "RaopCast.exe" },
    @{ Path = "src/RaopCast.Cli/RaopCast.Cli.csproj"; Exe = "raopcast-cli.exe" }
)

foreach ($p in $projects) {
    $dir = Join-Path $staging ([IO.Path]::GetFileNameWithoutExtension($p.Exe))
    dotnet publish (Join-Path $root $p.Path) -c Release -r $Runtime --self-contained true `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -p:DebugType=none -o $dir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $($p.Path)" }
    Copy-Item (Join-Path $dir $p.Exe) $out
}
Remove-Item $staging -Recurse -Force

$sums = Get-ChildItem $out -Filter *.exe | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name
}
$sums | Set-Content (Join-Path $out "SHA256SUMS.txt") -Encoding ascii
Get-ChildItem $out | ForEach-Object { "{0,-20} {1,8:N1} MB" -f $_.Name, ($_.Length / 1MB) }
