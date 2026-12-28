#Requires -Version 7.3
[CmdletBinding()]
param(
    [string]$DalamudPath = $env:DALAMUD_HOME,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'),
    [switch]$Test,
    [switch]$Coverage,
    [ValidateNotNullOrEmpty()][string[]]$TestGroup,
    [switch]$Source
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-CheckedProgram([string]$File, [string[]]$Arguments) {
    & $File @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$File exited with code $LASTEXITCODE" }
}

function Get-TestProgram([string]$Name) {
    Join-Path $PSScriptRoot "tests\$Name\bin\Release\net10.0-windows\$Name.exe"
}

function Restore-ParserReferences {
    $pins = (Get-Content -LiteralPath 'vendor\parser.lock.json' -Raw | ConvertFrom-Json).files
    $folder = Join-Path $PSScriptRoot 'vendor\IINACT\external_dependencies'
    [void][IO.Directory]::CreateDirectory((Join-Path $folder 'SDK'))
    $client = [Net.Http.HttpClient]::new()
    try {
        $client.Timeout = [TimeSpan]::FromSeconds(45)
        $client.MaxResponseContentBufferSize = 32MB
        foreach ($pin in $pins) {
            if ($pin.name -notlike '*.dll') { continue }
            if ($pin.name -ne [IO.Path]::GetFileName($pin.name) -or ([uri]$pin.downloadUrl).Scheme -ne 'https') {
                throw "Invalid parser reference $($pin.name)"
            }
            $target = Join-Path $folder $pin.name
            if (!(Test-Path -LiteralPath $target) -or (Get-FileHash -LiteralPath $target).Hash -ne $pin.sha256) {
                for ($attempt = 1; $attempt -le 3; $attempt++) {
                    try {
                        $data = $client.GetByteArrayAsync($pin.downloadUrl).GetAwaiter().GetResult()
                        if ($data.Length -ne $pin.size -or [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($data)) -ne $pin.sha256) {
                            throw "Invalid parser reference $($pin.name)"
                        }
                        break
                    }
                    catch {
                        if ($attempt -eq 3) { throw }
                        Start-Sleep -Milliseconds 500
                    }
                }
                $temp = "$target.$([guid]::NewGuid().ToString('N')).part"
                try {
                    [IO.File]::WriteAllBytes($temp, $data)
                    [IO.File]::Move($temp, $target, $true)
                }
                finally { [IO.File]::Delete($temp) }
            }
            if ($pin.name -like 'FFXIV_ACT_Plugin.*.dll') {
                $sdk = Join-Path $folder "SDK\$($pin.name)"
                if (!(Test-Path -LiteralPath $sdk) -or (Get-FileHash -LiteralPath $sdk).Hash -ne $pin.sha256) {
                    Copy-Item -LiteralPath $target -Destination $sdk -Force
                }
            }
        }
    }
    finally { $client.Dispose() }
}

function Invoke-UnitCoverage([string]$ResultsDirectory) {
    $unitProject = 'tests\TigerACT.UnitTests\TigerACT.UnitTests.csproj'
    $settings = 'tests\TigerACT.UnitTests\coverlet.runsettings'
    Invoke-CheckedProgram 'dotnet' @('test', $unitProject, '-c', 'Debug', '--nologo',
        "-p:DalamudLibPath=$env:DALAMUD_HOME\", '--settings', $settings,
        '--collect', 'XPlat Code Coverage', '--results-directory', $ResultsDirectory)
    $reports = @(Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -File -Filter 'coverage.cobertura.xml')
    if ($reports.Count -ne 1) { throw 'Expected one Cobertura report.' }
    $reportData = ([xml](Get-Content -LiteralPath $reports[0].FullName -Raw)).coverage
    foreach ($name in 'TigerACT','TigerACT.ActRuntime','TigerACT.Protocol','TigerACT.Host') {
        if ($name -notin $reportData.packages.package.name) { throw "Missing coverage for $name" }
    }
    if ([int]$reportData.'lines-covered' -le 0) { throw 'No lines covered.' }
    $folder = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot 'artifacts\coverage'))
    Copy-Item -LiteralPath $reports[0].FullName -Destination $folder.FullName -Force
    Write-Output "Unit coverage: $($reportData.'lines-covered')/$($reportData.'lines-valid') lines, $($reportData.'branches-covered')/$($reportData.'branches-valid') branches"
    Write-Output (Join-Path $folder.FullName 'coverage.cobertura.xml')
}

function New-SourceArchive([string]$Destination) {
    $source = Get-ChildItem -LiteralPath 'src','vendor','tests','assets','scripts' -Force -File -Recurse -ErrorAction SilentlyContinue |
        Where-Object { [IO.Path]::GetRelativePath($PSScriptRoot, $_.FullName) -notmatch '(^|[\\/])(bin|obj|TestResults|\.git|\.vs|node_modules|external_dependencies)[\\/]|(\.suo|\.user|\.log)$' }
    $rootFiles = Get-Item -LiteralPath '.gitignore','TigerACT.slnx','build.ps1','Directory.Build.props','global.json','LICENSE','NOTICE.md','README.md'
    $zip = [IO.Compression.ZipFile]::Open($Destination, 'Create')
    try {
        foreach ($item in ($rootFiles + $source)) {
            $relative = [IO.Path]::GetRelativePath($PSScriptRoot, $item.FullName).Replace('\','/')
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $item.FullName, $relative, 'Optimal')
        }
    }
    finally { $zip.Dispose() }
}

if ($Coverage -and ($TestGroup -or $Test -or $Source)) { throw '-Coverage runs unit coverage separately.' }
if ($TestGroup -and ($Test -or $Source)) { throw '-TestGroup runs selected checks only. Use -Test for a release build.' }
if (-not $IsWindows) { throw 'Windows x64 is required.' }
if (-not $DalamudPath) {
    foreach ($launcher in 'XIVLauncherCN','XIVLauncher') {
        $candidate = Join-Path $env:APPDATA "$launcher\addon\Hooks\dev"
        if (Test-Path -LiteralPath (Join-Path $candidate 'Dalamud.dll')) { $DalamudPath = $candidate; break }
    }
}
if (-not $DalamudPath -or -not (Test-Path -LiteralPath (Join-Path $DalamudPath 'Dalamud.dll'))) {
    throw 'Set DALAMUD_HOME or pass -DalamudPath with the Dalamud API 15 directory.'
}

$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$previousDalamud = $env:DALAMUD_HOME
$previousPackage = $env:TIGERACT_PACKAGE
$previousExtensions = $env:TIGERACT_TEST_EXTENSIONS
Push-Location -LiteralPath $PSScriptRoot
try {
    $env:DALAMUD_HOME = (Resolve-Path -LiteralPath $DalamudPath).Path.TrimEnd('\')
    Restore-ParserReferences
    $stage = [IO.Directory]::CreateTempSubdirectory('TigerACT-build-')
    try {
        if ($Coverage) {
            Invoke-UnitCoverage $stage.FullName
            return
        }
        $project = if ($Test -or $TestGroup) { 'TigerACT.slnx' } else { 'src\TigerACT\TigerACT.csproj' }
        $buildArgs = @('build', $project, '-c', 'Release', '--nologo', "-p:DalamudLibPath=$env:DALAMUD_HOME\", '-clp:ErrorsOnly;Summary')
        Invoke-CheckedProgram 'dotnet' $buildArgs

        $package = Join-Path $stage.FullName 'TigerACT'
        $inputZip = Join-Path $PSScriptRoot 'src\TigerACT\bin\Release\TigerACT\latest.zip'
        [IO.Compression.ZipFile]::ExtractToDirectory($inputZip, $package)
        $manifest = Get-Content -LiteralPath (Join-Path $package 'TigerACT.json') -Raw | ConvertFrom-Json
        $version = [version]$manifest.AssemblyVersion
        if ($manifest.InternalName -ne 'TigerACT' -or $manifest.DalamudApiLevel -ne 15) { throw 'Unexpected plugin manifest.' }
        $extensions = Join-Path $stage.FullName 'extensions'
        foreach ($file in 'TigerACT.dll','host\AdvancedCombatTracker.exe','TigerACT.ActRuntime.dll','mcp\TigerACT.Mcp.exe') {
            if (-not (Test-Path -LiteralPath (Join-Path $package $file))) { throw "Missing package file $file" }
        }
        if (Get-ChildItem -LiteralPath $package -File -Recurse | Where-Object { $_.Name -like 'FFXIV_ACT_Plugin*.dll' -or $_.Name -eq 'Unscrambler.dll' -or $_.Extension -eq '.zip' }) {
            throw 'Unexpected runtime dependency in package.'
        }
        if ($Test -or $TestGroup) {
            $env:TIGERACT_PACKAGE = $package
            $env:TIGERACT_TEST_EXTENSIONS = $extensions
            $groups = if ($Test) { 'release' } else { $TestGroup }
            Invoke-CheckedProgram (Get-TestProgram 'TigerACT.Tests') $groups
            if ($TestGroup) { return }
        }

        $dist = [IO.Directory]::CreateDirectory($OutputDirectory)
        if ($dist.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Expected a local dist directory.' }
        $archive = Join-Path $stage.FullName "TigerACT-$version.zip"
        [IO.Compression.ZipFile]::CreateFromDirectory($package, $archive, 'Optimal', $false)
        $output = Join-Path $dist.FullName "TigerACT-$version"
        if (Test-Path -LiteralPath $output) {
            $target = Get-Item -LiteralPath $output -Force
            if (-not $target.PSIsContainer -or $target.LinkType -or (Get-ChildItem -LiteralPath $output -Recurse -Force -Attributes ReparsePoint)) {
                throw 'Expected a local package directory.'
            }
        }
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $output, $true)
        Copy-Item -LiteralPath $archive -Destination $dist.FullName -Force
        if ($Source) {
            $sourceZip = Join-Path $stage.FullName "TigerACT-$version-source.zip"
            New-SourceArchive $sourceZip
            Copy-Item -LiteralPath $sourceZip -Destination $dist.FullName -Force
        }
        Write-Output "TigerACT $version  $($dist.FullName)"
    }
    finally {
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
        $tempDir = Get-Item -LiteralPath $stage.FullName
        if ($tempDir.Parent.FullName -eq $tempRoot -and $tempDir.Name.StartsWith('TigerACT-build-') -and -not $tempDir.LinkType) {
            Remove-Item -LiteralPath $tempDir.FullName -Recurse -Force
        }
    }
}
finally {
    Pop-Location
    $env:DALAMUD_HOME = $previousDalamud
    $env:TIGERACT_PACKAGE = $previousPackage
    $env:TIGERACT_TEST_EXTENSIONS = $previousExtensions
}
