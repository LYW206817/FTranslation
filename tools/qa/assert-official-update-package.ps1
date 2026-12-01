[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppAssembly,
    [Parameter(Mandatory = $true)][string]$ExpectedVersion
)

$ErrorActionPreference = 'Stop'
$pin = Join-Path $PSScriptRoot 'approved-update-key.sha256'
if (-not (Test-Path -LiteralPath $pin -PathType Leaf)) {
    throw 'Official packaging requires the independently approved update key fingerprint.'
}
$assembly = (Resolve-Path -LiteralPath $AppAssembly).Path
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion -split '\+', 2
if ($version[0] -cne $ExpectedVersion) {
    throw 'The staged application version does not match the installer version.'
}
$project = Join-Path $PSScriptRoot 'UpdateRelease/UpdateRelease.csproj'
& dotnet run --project $project --configuration Release --no-launch-profile -- check-package-key $assembly $pin
exit $LASTEXITCODE
