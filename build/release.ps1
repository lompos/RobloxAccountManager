# Tests, builds and packs the installer into dist\. Usage: powershell -File build\release.ps1 [-SkipTests]
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Set-Location $root
$innoVersion = '6.7.1'
$version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version
function Run([scriptblock]$command) { & $command; if ($LASTEXITCODE -ne 0) { throw "Failed: $command" } }

if (-not $SkipTests) { Run { dotnet test RobloxAccountManager.slnx -c Release --artifacts-path artifacts/all --nologo -v q } }

$publish = Join-Path $root 'artifacts\publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
# Contains .NET itself, so nothing else has to be installed. ReadyToRun shortens the start.
Run { dotnet publish src/Ram.App -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -p:SatelliteResourceLanguages=de --artifacts-path artifacts/release -o $publish --nologo -v q }

# Inno Setup comes as a plain package, nothing gets installed on this PC.
$tool = Join-Path $root "artifacts\tools\innosetup-$innoVersion"
if (-not (Test-Path "$tool\tools\ISCC.exe")) {
    New-Item -ItemType Directory -Force $tool | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = 'Tls12'
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/tools.innosetup/$innoVersion/tools.innosetup.$innoVersion.nupkg" -OutFile "$tool\package.zip" -UseBasicParsing
    Expand-Archive "$tool\package.zip" $tool -Force
}
Run { & "$tool\tools\ISCC.exe" /Qp "/DAppVersion=$version" "/DSourceDir=$publish" "/DOutputDir=$root\dist" build\installer.iss }
Get-ChildItem dist\*.exe | ForEach-Object { "{0}  {1:N1} MB  SHA256 {2}" -f $_.Name, ($_.Length / 1MB), (Get-FileHash $_.FullName).Hash }