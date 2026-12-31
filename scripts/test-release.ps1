$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
foreach ($script in 'build.ps1','scripts/release.ps1','scripts/parser-references.ps1') {
    $errors = $null
    [void][Management.Automation.Language.Parser]::ParseFile((Join-Path $root $script), [ref]$null, [ref]$errors)
    if ($errors) { throw "$script failed to parse: $errors" }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$temp = [IO.Directory]::CreateDirectory((Join-Path ([IO.Path]::GetTempPath()) "TigerACT-release-$([guid]::NewGuid())"))
try {
    $scripts = $temp.CreateSubdirectory('scripts').FullName
    Copy-Item -LiteralPath "$PSScriptRoot\release.ps1","$PSScriptRoot\parser-references.ps1" -Destination $scripts
    $project = $temp.CreateSubdirectory('src\TigerACT')
    $package = $project.CreateSubdirectory('bin\Release\TigerACT')
    $fixture = $temp.CreateSubdirectory('fixture')
    $repo = $temp.CreateSubdirectory('repo')
    $master = Join-Path $repo.FullName 'pluginmaster.json'
    [IO.File]::WriteAllText("$($project.FullName)\TigerACT.csproj", '<Project><PropertyGroup><Version>1.2.3.4</Version></PropertyGroup></Project>')
    $manifest = @{
        InternalName = 'TigerACT'; AssemblyVersion = '1.2.3.4'; DalamudApiLevel = 15
        Author = ''; Name = 'TigerACT'; Description = ''; MinimumDalamudVersion = '15.0.0'
        ApplicableVersion = 'any'; RepoUrl = ''; IconUrl = ''; Tags = @(); LoadRequiredState = 0
        LoadSync = $false; CanUnloadAsync = $true; LoadPriority = 0; Punchline = ''; AcceptsFeedback = $false
    }
    [IO.File]::WriteAllText("$($fixture.FullName)\TigerACT.json", ($manifest | ConvertTo-Json))
    foreach ($file in 'TigerACT.dll','TigerACT.ActRuntime.dll','host\AdvancedCombatTracker.exe','mcp\TigerACT.Mcp.exe','LICENSE','NOTICE.md') {
        $path = Join-Path $fixture.FullName $file
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllText($path, 'fixture')
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($fixture.FullName, "$($package.FullName)\latest.zip")
    foreach ($count in 1,2) {
        $entries = @(@{ InternalName = 'TigerACT'; DownloadCount = 42 })
        if ($count -eq 2) { $entries += @{ InternalName = 'Other' } }
        [IO.File]::WriteAllText($master, (ConvertTo-Json -InputObject $entries))
        & "$scripts\release.ps1" -SkipBuild -SyncDalamudRepo -DalamudRepoPath $repo.FullName -SkipVerify
        $json = [IO.File]::ReadAllText($master)
        $result = @($json | ConvertFrom-Json | ForEach-Object { $_ })
        if ($json.TrimStart()[0] -ne '[' -or $result.Count -ne $count -or $result[0].DownloadCount -ne 42 -or
            ($count -eq 2 -and $result[1].InternalName -ne 'Other')) { throw 'Invalid pluginmaster.json' }
    }

    foreach ($forbidden in 'host/FFXIV_ACT_Plugin.Common.dll','Unscrambler.dll','mcp/nested.zip') {
        $zipPath = "$($package.FullName)\latest.zip"
        [IO.File]::Delete($zipPath)
        [IO.Compression.ZipFile]::CreateFromDirectory($fixture.FullName, $zipPath)
        $archive = [IO.Compression.ZipFile]::Open($zipPath, 'Update')
        try { [void]$archive.CreateEntry($forbidden) }
        finally { $archive.Dispose() }
        try {
            & "$scripts\release.ps1" -SkipBuild
            throw "Accepted forbidden file $forbidden"
        }
        catch {
            if ($_.Exception.Message -ne "Forbidden package file $forbidden") { throw }
        }
    }
}
finally {
    if ($temp.Parent.FullName -eq [IO.Path]::GetTempPath().TrimEnd('\') -and $temp.Name.StartsWith('TigerACT-release-')) {
        Remove-Item -LiteralPath $temp.FullName -Recurse -Force
    }
}
