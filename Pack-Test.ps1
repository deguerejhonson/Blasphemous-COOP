param(
    [Parameter(Mandatory = $true)][string]$BaseZip,
    [Parameter(Mandatory = $true)][string]$OutputZip
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$base = (Resolve-Path -LiteralPath $BaseZip).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputZip)
if ($base -eq $output) {
    throw 'Use um destino separado do ZIP base.'
}

[xml]$props = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props') -Raw
$version = [string]$props.Project.PropertyGroup.Version
$published = Join-Path $PSScriptRoot 'publish\BlasClient'
$files = @{
    'Modding/plugins/BlasClient.dll' = 'plugins\BlasClient.dll'
    'Modding/data/Blasphemous.Multiplayer.Common.dll' = 'data\Blasphemous.Multiplayer.Common.dll'
    'LEIA-ME.txt' = 'LEIA-ME.txt'
    'NOTAS-DE-VERSAO.txt' = 'NOTAS-DE-VERSAO.txt'
}
foreach ($entry in $files.Keys) {
    $artifact = (Resolve-Path -LiteralPath (Join-Path $published $files[$entry])).Path
    if ($entry.EndsWith('.dll') -and [Reflection.AssemblyName]::GetAssemblyName($artifact).Version.ToString() -ne "$version.0") {
        throw "Versão incorreta em $artifact."
    }
}

$stage = Join-Path $PSScriptRoot ("test-package-" + [Guid]::NewGuid().ToString('N') + ".zip")
try {
    Copy-Item -LiteralPath $base -Destination $stage
    $zip = [IO.Compression.ZipFile]::Open($stage, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $oldCleaner = $zip.GetEntry('LIMPAR-PACOTE-ANTERIOR.cmd')
        if ($null -ne $oldCleaner) {
            $oldCleaner.Delete()
        }

        foreach ($entry in $files.Keys) {
            $old = $zip.GetEntry($entry)
            if ($null -ne $old) {
                $old.Delete()
            }
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $zip, (Join-Path $published $files[$entry]), $entry)
        }
    }
    finally {
        $zip.Dispose()
    }

    $zip = [IO.Compression.ZipFile]::OpenRead($stage)
    try {
        if (!$zip.GetEntry('winhttp.dll') -or !$zip.GetEntry('BepInEx/core/BepInEx.dll') -or
            !$zip.GetEntry('Modding/plugins/BlasClient.dll') -or $zip.GetEntry('LIMPAR-PACOTE-ANTERIOR.cmd')) {
            throw 'Estrutura do pacote inválida.'
        }

        foreach ($entry in $zip.Entries) {
            $stream = $entry.Open()
            try {
                if ($files.ContainsKey($entry.FullName)) {
                    $expected = (Get-FileHash -LiteralPath (Join-Path $published $files[$entry.FullName])).Hash
                    if ((Get-FileHash -InputStream $stream).Hash -ne $expected) {
                        throw "Arquivo incorreto no ZIP: $($entry.FullName)"
                    }
                } else {
                    $stream.CopyTo([IO.Stream]::Null)
                }
            }
            finally {
                $stream.Dispose()
            }
        }
    }
    finally {
        $zip.Dispose()
    }

    Move-Item -LiteralPath $stage -Destination $output -Force
    Get-Item -LiteralPath $output
}
finally {
    if (Test-Path -LiteralPath $stage) {
        Remove-Item -LiteralPath $stage
    }
}
