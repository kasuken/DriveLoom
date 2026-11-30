param([Parameter(Mandatory)][string]$Zip)
$ErrorActionPreference = 'Stop'
$file = Get-Item -LiteralPath $Zip
$expected = (Get-Content -Raw -LiteralPath ($file.FullName + '.sha256')).Trim()
$actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $file.FullName).Hash.ToLowerInvariant()
if ($expected -cne "$actual  $($file.Name)") { throw 'Archive checksum mismatch.' }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($file.FullName)
try {
    $names = @($archive.Entries | ForEach-Object FullName | Sort-Object)
    if (($names -join ';') -cne 'DriveLoom.Bridge.exe;DriveLoom.exe') { throw "Unexpected archive entries: $names" }
} finally { $archive.Dispose() }
$unpacked = (New-Item -Path (Join-Path ([IO.Path]::GetTempPath()) "driveloom-verify-$([guid]::NewGuid())") -ItemType Directory).FullName
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($file.FullName, $unpacked)
    $app = Start-Process -FilePath (Join-Path $unpacked 'DriveLoom.exe') -PassThru
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(50)
        do {
            Start-Sleep -Milliseconds 250
            $app.Refresh()
        } while (!$app.HasExited -and $app.MainWindowHandle -eq 0 -and [DateTime]::UtcNow -lt $deadline)
        if ($app.HasExited -or !$app.Responding -or $app.MainWindowTitle -ne 'DriveLoom') { throw 'The packaged desktop did not open a responsive DriveLoom window.' }
        if (!$app.CloseMainWindow() -or !$app.WaitForExit(10000) -or $app.ExitCode -ne 0) { throw 'The desktop did not close normally.' }
    } finally { if (!$app.HasExited) { Stop-Process -Id $app.Id -Force; $app.WaitForExit() }; $app.Dispose() }
    $answer = '{"jsonrpc":"2.0","id":7,"method":"tools/list"}' | & (Join-Path $unpacked 'DriveLoom.Bridge.exe')
    if ($LASTEXITCODE -ne 0) { throw 'The packaged MCP bridge did not exit normally.' }
    $reply = $answer | ConvertFrom-Json
    if ($reply.id -ne 7 -or (($reply.result.tools.name | Sort-Object) -join ',') -cne 'disk_headroom,request_space_review') {
        throw 'Unexpected MCP discovery response.'
    }
    Write-Output "Verified SHA-256, desktop startup/exit and bridge discovery: $($file.Name)"
} finally { Remove-Item -LiteralPath $unpacked -Recurse -Force }
