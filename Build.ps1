param(
    [switch]$Restore,
    [switch]$DebugTools,
    [switch]$ClientOnly
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$dotnetRoot = Join-Path $env:USERPROFILE '.dotnet'
$dotnetExe = Join-Path $dotnetRoot 'dotnet.exe'

if (-not (Test-Path -LiteralPath $dotnetExe)) {
    throw "SDK .NET não encontrado em $dotnetExe"
}

$appDataRoot = Join-Path $repoRoot '.build-profile'
New-Item -ItemType Directory -Path (Join-Path $appDataRoot 'NuGet') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repoRoot 'NuGet.Config') `
    -Destination (Join-Path $appDataRoot 'NuGet\NuGet.Config') -Force

$env:DOTNET_ROOT = $dotnetRoot
$env:DOTNET_CLI_HOME = Join-Path $repoRoot '.dotnet-home'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:NUGET_PACKAGES = Join-Path $repoRoot '.nuget-packages'
$env:APPDATA = $appDataRoot
$env:PATH = "$dotnetRoot;$env:PATH"

if ($Restore) {
    & $dotnetExe restore (Join-Path $repoRoot 'Blasphemous.Multiplayer.sln') `
        --configfile (Join-Path $appDataRoot 'NuGet\NuGet.Config') `
        --source 'https://api.nuget.org/v3/index.json' `
        --source 'https://nuget.bepinex.dev/v3/index.json' `
        -p:MSBuildEnableWorkloadResolver=false -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$clientDir = Join-Path $repoRoot 'Blasphemous.Multiplayer.Client'
$target = Join-Path $repoRoot 'Blasphemous.Multiplayer.sln'
$buildOptions = @()
if ($ClientOnly) {
    $target = Join-Path $clientDir 'Blasphemous.Multiplayer.Client.csproj'
    $buildOptions += '-p:SkipCoopPublish=true', '-p:GeneratePackageOnBuild=false'
}

$versionPath = Join-Path $repoRoot 'Directory.Build.props'
$versionProps = [System.Xml.XmlDocument]::new()
$versionProps.PreserveWhitespace = $true
$versionProps.Load($versionPath)
$versionNode = $versionProps.SelectSingleNode('/Project/PropertyGroup/Version')
$currentVersion = [version]$versionNode.InnerText
$buildVersion = '{0}.{1}.{2}' -f $currentVersion.Major, $currentVersion.Minor, ($currentVersion.Build + 1)

& $dotnetExe build $target `
    -c Release --no-restore -m:1 -p:MSBuildEnableWorkloadResolver=false `
    -p:NuGetAudit=false "-p:Version=$buildVersion" "-p:CoopDebugTools=$($DebugTools.IsPresent)" @buildOptions
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$plugin = if ($ClientOnly) {
    Join-Path $clientDir 'bin\Release\BlasClient.dll'
} else {
    Join-Path $repoRoot 'publish\BlasClient\plugins\BlasClient.dll'
}
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($plugin))
if ($assembly.GetName().Version.ToString(3) -ne $buildVersion) {
    throw "Expected version $buildVersion in $plugin."
}
$resources = $assembly.GetManifestResourceNames()
foreach ($group in 'Guilt', 'PlayerIndicators', 'MultiplayerMenu') {
    $assets = Get-ChildItem -LiteralPath (Join-Path $clientDir "Assets\$group") -Filter '*.png' -File
    foreach ($asset in $assets) {
        if ("$group.$($asset.Name)" -cnotin $resources) {
            throw "Recurso ausente em $($plugin): $group.$($asset.Name)"
        }
    }
}
$versionNode.InnerText = $buildVersion
$versionProps.Save($versionPath)
Write-Output "Build $buildVersion"
if ($ClientOnly) { Write-Output $plugin }
