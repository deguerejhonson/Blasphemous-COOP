# Building Blasphemous Co-op

This is the public source snapshot for version **2.8.52**, protocol **12**. It contains the Windows client, shared library, standalone server and the server sources linked into Steam sessions. The client release excludes the optional developer cheats. No Steam account is preconfigured.

For normal play, use the full client archive listed in [the release notes](CHANGELOG.md). Extracting this source tree into the game folder will not install the mod.

## Requirements

- Windows, PowerShell and a .NET 8 SDK. Package restore was checked with SDK 8.0.428. The script looks in the user profile's .dotnet directory first, then on PATH.
- Internet access for the first restore from NuGet.org and the BepInEx feed configured in `NuGet.Config`.
- Use a short, writable checkout path to leave room for the local NuGet cache. A live game installation is unnecessary for restoring packages.

The client targets .NET Framework 3.5. The server targets .NET 8. The shared project targets both. The compiler references Blasphemous.GameLibs 4.0.67, ModdingAPI 3.0.0 and CheatConsole 1.1.0. The 2.8.52 installer supplies ModdingAPI 3.0.1. Two external reference DLLs ship in `resources/data` to match the release, SimpleTCP and Newtonsoft.Json. See [credits](CREDITOS.txt) and [third-party notices](Licencas/).

## Restore only

From the solution directory, run the following to retrieve packages without compiling or changing the version.

```powershell
dotnet restore .\Blasphemous.Multiplayer.sln --configfile .\NuGet.Config -p:MSBuildEnableWorkloadResolver=false
```

## Build the next development version

```powershell
.\Build.ps1 -Restore
```

The helper restores packages into its own local cache and builds Release. Subsequent runs can use `.\Build.ps1`. After a successful build and resource checks it increments the patch version in `Directory.Build.props`. Starting from 2.8.52, the first successful run produces 2.8.53. Use a separate working copy to keep an untouched release snapshot.

- `publish/BlasClient` contains the plugin and data for a modded installation.
- `publish/BlasClient.zip` is a plugin archive. It requires the mod loader and runtime dependencies.
- `publish/BlasServer.zip` contains the standalone server. Steam lobbies already have an integrated server.
- `Build.ps1 -Restore -ClientOnly` builds the client for development and skips packaging. It also increments the version after success.

## Prepare a complete client package

After a full build, update the version notes and installer documentation in your working copy. If updating these after building, copy them into `publish/BlasClient` before packaging. Use an existing complete client ZIP with matching dependencies as the base. Keep it outside the source tree.

```powershell
$version = ([xml](Get-Content .\Directory.Build.props -Raw)).Project.PropertyGroup.Version
.\Pack-Test.ps1 -BaseZip ..\Blasphemous-Coop-2.8.52-completa.zip -OutputZip "..\Blasphemous-Coop-$version-completa.zip"
```

The packaging script replaces the client, common library and the two Portuguese text files. It retains other files from the base archive. Check the release version, README, licenses and all changed resources before distributing. Include the original MIT notice and relevant third-party notices in each distribution, including the standalone server.

## Release checks

Check the 660 embedded images, startup, Steam invitations, disconnect behavior and the rooftop elevator across both rooms. Network tests alone cannot validate the Unity camera, collision or animations. Keep game logs and local configuration out of the repository.
