function Restore-ParserReferences {
    Add-Type -AssemblyName System.Net.Http
    $root = Split-Path -Parent $PSScriptRoot
    $pins = (Get-Content -LiteralPath (Join-Path $root 'vendor\parser.lock.json') -Raw | ConvertFrom-Json).files
    $folder = Join-Path $root 'vendor\IINACT\external_dependencies'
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
                        $stream = [IO.MemoryStream]::new($data)
                        try { $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
                        finally { $stream.Dispose() }
                        if ($data.Length -ne $pin.size -or $hash -ne $pin.sha256) {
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
                    Move-Item -LiteralPath $temp -Destination $target -Force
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
