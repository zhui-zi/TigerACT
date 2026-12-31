[CmdletBinding()]
param(
    [string]$Version,
    [string]$DalamudPath = $env:DALAMUD_HOME,
    [string]$DalamudRepoPath,
    [switch]$SyncDalamudRepo,
    [switch]$RunTests,
    [switch]$SkipBuild,
    [switch]$SkipVerify
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent $PSScriptRoot
$csprojPath = Join-Path $repoRoot 'src\TigerACT\TigerACT.csproj'
$iconSource = Join-Path $repoRoot 'assets\icon.png'
$distDir = Join-Path $repoRoot 'dist'
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

. (Join-Path $PSScriptRoot 'parser-references.ps1')

function ConvertTo-PluginMasterJson([object[]]$Entries) {
    return (ConvertTo-Json -InputObject $Entries -Depth 10).Replace("`r`n", "`n") + "`n"
}

function Read-ProjectVersion([string]$Path) {
    [xml]$doc = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
    $node = $doc.SelectSingleNode('/Project/PropertyGroup/Version')
    if ($null -eq $node -or [string]::IsNullOrWhiteSpace($node.InnerText)) {
        throw "Could not find <Version> in $Path"
    }
    return $node.InnerText.Trim()
}

function Set-ProjectVersion([string]$Path, [string]$NewVersion) {
    if ($NewVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
        throw "Version '$NewVersion' must use 4-part numeric format (e.g. 0.2.4.0) so AssemblyVersion matches TigerACT.json."
    }
    $raw = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
    $updated = [Regex]::Replace($raw, '<Version>[^<]+</Version>', "<Version>$NewVersion</Version>", 1)
    if ($updated -eq $raw -and (Read-ProjectVersion $Path) -ne $NewVersion) {
        throw "Failed to update <Version> in $Path"
    }
    [IO.File]::WriteAllText($Path, $updated, $utf8NoBom)
}

if ($Version) {
    Set-ProjectVersion -Path $csprojPath -NewVersion $Version
    Write-Host "Updated src/TigerACT/TigerACT.csproj to version $Version"
}

$currentVersion = Read-ProjectVersion $csprojPath
if ($currentVersion -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "Current <Version> '$currentVersion' must use 4-part numeric format."
}

if (-not $DalamudPath) {
    foreach ($launcher in 'XIVLauncherCN', 'XIVLauncher') {
        $candidate = Join-Path $env:APPDATA "$launcher\addon\Hooks\dev"
        if (Test-Path -LiteralPath (Join-Path $candidate 'Dalamud.dll')) {
            $DalamudPath = $candidate
            break
        }
    }
}

if ($RunTests) {
    $pwsh = Join-Path $repoRoot 'artifacts\pwsh\pwsh.exe'
    if (-not (Test-Path -LiteralPath $pwsh)) { $pwsh = 'pwsh.exe' }
    & $pwsh -NoProfile -File (Join-Path $repoRoot 'build.ps1') -TestGroup quick -DalamudPath $DalamudPath
    if ($LASTEXITCODE -ne 0) { throw "Quick tests failed with exit code $LASTEXITCODE" }
}

if (-not $SkipBuild -and -not $RunTests) {
    if (-not $DalamudPath -or -not (Test-Path -LiteralPath (Join-Path $DalamudPath 'Dalamud.dll'))) {
        throw 'Set DALAMUD_HOME or pass -DalamudPath with the Dalamud API 15 directory.'
    }
    $resolvedDalamud = (Resolve-Path -LiteralPath $DalamudPath).Path.TrimEnd('\')
    Push-Location -LiteralPath $repoRoot
    try {
        Restore-ParserReferences
        & dotnet build 'src\TigerACT\TigerACT.csproj' -c Release --nologo "-p:DalamudLibPath=$resolvedDalamud/" '-clp:ErrorsOnly;Summary'
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE" }
    }
    finally {
        Pop-Location
    }
}

$packagedZip = Join-Path $repoRoot 'src\TigerACT\bin\Release\TigerACT\latest.zip'
if (-not (Test-Path -LiteralPath $packagedZip)) {
    throw "Packaged ZIP not found at $packagedZip"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($packagedZip)
try {
    $files = @{}
    foreach ($file in $zip.Entries) {
        $name = $file.FullName.Replace('\', '/')
        if ($name -match '(^|/)(FFXIV_ACT_Plugin[^/]*\.dll|Unscrambler\.dll)$|\.zip$') {
            throw "Forbidden package file $name"
        }
        $files.Add($name, $file)
    }
    foreach ($name in 'TigerACT.json','TigerACT.dll','TigerACT.ActRuntime.dll','host/AdvancedCombatTracker.exe',
            'mcp/TigerACT.Mcp.exe','LICENSE','NOTICE.md') {
        if (!$files.ContainsKey($name)) { throw "Missing package file $name" }
    }
    $manifestEntry = $files['TigerACT.json']
    $reader = New-Object System.IO.StreamReader($manifestEntry.Open(), [Text.Encoding]::UTF8)
    try {
        $manifest = $reader.ReadToEnd() | ConvertFrom-Json
    }
    finally {
        $reader.Dispose()
    }
}
finally {
    $zip.Dispose()
}

if ($manifest.InternalName -cne 'TigerACT' -or $manifest.DalamudApiLevel -ne 15) {
    throw 'Unexpected plugin manifest.'
}
if ([string]$manifest.AssemblyVersion -ne $currentVersion) {
    throw "Manifest AssemblyVersion ($($manifest.AssemblyVersion)) does not match TigerACT.csproj Version ($currentVersion)."
}

[void][IO.Directory]::CreateDirectory($distDir)
$versionedZip = Join-Path $distDir "TigerACT-$currentVersion.zip"
Copy-Item -LiteralPath $packagedZip -Destination $versionedZip -Force
Write-Host "Staged release archive: $versionedZip"

if ($SyncDalamudRepo) {
    if (!$DalamudRepoPath) { $DalamudRepoPath = Join-Path $repoRoot '..\DalamudPlugins' }
    $resolvedDalamudRepo = (Resolve-Path -LiteralPath $DalamudRepoPath).Path
    $pluginMasterPath = Join-Path $resolvedDalamudRepo 'pluginmaster.json'
    if (-not (Test-Path -LiteralPath $pluginMasterPath)) {
        throw "pluginmaster.json not found in $resolvedDalamudRepo"
    }
    $targetPluginDir = Join-Path $resolvedDalamudRepo 'plugins\TigerACT'
    [void][IO.Directory]::CreateDirectory($targetPluginDir)
    Copy-Item -LiteralPath $packagedZip -Destination (Join-Path $targetPluginDir 'latest.zip') -Force
    if (Test-Path -LiteralPath $iconSource) {
        Copy-Item -LiteralPath $iconSource -Destination (Join-Path $targetPluginDir 'icon.png') -Force
    }

    $downloadUrl = "https://raw.githubusercontent.com/zhui-zi/DalamudPlugins/main/plugins/TigerACT/latest.zip?v=$currentVersion"
    $unixNow = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    $entry = [ordered]@{
        Author                = [string]$manifest.Author
        Name                  = [string]$manifest.Name
        InternalName          = [string]$manifest.InternalName
        AssemblyVersion       = [string]$manifest.AssemblyVersion
        MinimumDalamudVersion = [string]$manifest.MinimumDalamudVersion
        Description           = [string]$manifest.Description
        ApplicableVersion     = [string]$manifest.ApplicableVersion
        RepoUrl               = [string]$manifest.RepoUrl
        IconUrl               = [string]$manifest.IconUrl
        Tags                  = @($manifest.Tags)
        DalamudApiLevel       = [int]$manifest.DalamudApiLevel
        LoadRequiredState     = [int]$manifest.LoadRequiredState
        LoadSync              = [bool]$manifest.LoadSync
        CanUnloadAsync        = [bool]$manifest.CanUnloadAsync
        LoadPriority          = [int]$manifest.LoadPriority
        Punchline             = [string]$manifest.Punchline
        AcceptsFeedback       = [bool]$manifest.AcceptsFeedback
        IsHide                = $false
        IsTestingExclusive    = $false
        DownloadCount         = 0
        LastUpdate            = $unixNow
        DownloadLinkInstall   = $downloadUrl
        DownloadLinkTesting   = $downloadUrl
        DownloadLinkUpdate    = $downloadUrl
    }

    $entries = [System.Collections.ArrayList]@()
    $existing = [IO.File]::ReadAllText($pluginMasterPath, [Text.Encoding]::UTF8) | ConvertFrom-Json
    $replaced = $false
    foreach ($item in $existing) {
        if ([string]$item.InternalName -eq 'TigerACT') {
            if ($item.PSObject.Properties['DownloadCount']) {
                $entry.DownloadCount = $item.DownloadCount
            }
            [void]$entries.Add($entry)
            $replaced = $true
        }
        else {
            [void]$entries.Add($item)
        }
    }
    if (-not $replaced) {
        [void]$entries.Add($entry)
    }

    $json = ConvertTo-PluginMasterJson $entries
    [IO.File]::WriteAllText($pluginMasterPath, $json, $utf8NoBom)
    Write-Host "Updated $pluginMasterPath and plugins/TigerACT/ for TigerACT $currentVersion"

    if (-not $SkipVerify) {
        $verifyScript = Join-Path $resolvedDalamudRepo 'scripts\verify.ps1'
        if (Test-Path -LiteralPath $verifyScript) {
            & $verifyScript -SkipNpmInstall
            if ($LASTEXITCODE -ne 0) { throw "DalamudPlugins verify.ps1 failed with exit code $LASTEXITCODE" }
        }
    }
}
