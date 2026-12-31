$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$vendor = Join-Path (Split-Path -Parent $PSScriptRoot) 'vendor'
$locks = @(Get-ChildItem "$vendor/*.lock.json","$vendor/Bundled*/*.lock.json" -File)
foreach ($required in 'parser.lock.json','bundled-plugins.lock.json','bundled-cactbot.lock.json') {
    if ($required -notin $locks.Name) { throw "Missing $required" }
}
foreach ($file in $locks) {
    $raw = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8
    if (!(Test-Json -Json $raw)) { throw "Invalid JSON in $file" }
    $lock = ConvertFrom-Json -InputObject $raw
    if ($file.Name -ne 'parser.lock.json' -and $lock.schemaVersion -ne 1) { throw "Unknown schema in $file" }
    switch ($file.Name) {
        'parser.lock.json' { $items = $lock.files }
        'bundled-plugins.lock.json' { $items = $lock.plugins }
        'bundled-cactbot.lock.json' {
            if (!$lock.version -or !$lock.relativeArchive) { throw "Invalid Cactbot metadata in $file" }
            $items = @($lock)
        }
        default { throw "Unknown lock file $file" }
    }
    if ($items -isnot [array] -or !$items.Count) { throw "Expected entries in $file" }
    foreach ($item in $items) {
        if ($item.sha256 -notmatch '^[0-9a-f]{64}$' -or $item.size -isnot [long] -or $item.size -le 0) {
            throw "Invalid hash or size in $file"
        }
        if ($file.Name -eq 'parser.lock.json' -and !$item.name) { throw "Missing parser name in $file" }
        if ($file.Name -eq 'bundled-plugins.lock.json') {
            if (!$item.id -or !$item.version -or !$item.relativeAssembly) { throw "Invalid plugin in $file" }
            if ($item.PSObject.Properties['relativePackage']) {
                if (!$item.relativePackage -or $item.packageSha256 -notmatch '^[0-9a-f]{64}$') { throw "Invalid package in $file" }
                continue
            }
        }
        if (([uri]$item.downloadUrl).Scheme -ne 'https') { throw "Invalid URL in $file" }
    }
}
