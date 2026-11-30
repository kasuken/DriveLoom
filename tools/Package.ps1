param([string]$OutputDirectory = (Join-Path $PSScriptRoot '..\artifacts'))
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
[xml]$props = Get-Content -Raw (Join-Path $root 'Directory.Build.props')
$version = $props.Project.PropertyGroup.VersionPrefix
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a semantic version in Directory.Build.props.' }
$null = New-Item -ItemType Directory -Force -Path $OutputDirectory
$name = "DriveLoom-$version-win-x64.zip"
$zip = Join-Path (Resolve-Path $OutputDirectory) $name
$temp = (New-Item -Path (Join-Path ([IO.Path]::GetTempPath()) "driveloom-package-$([guid]::NewGuid())") -ItemType Directory).FullName
try {
    foreach ($project in 'App', 'Bridge') {
        $publish = Join-Path $temp $project
        dotnet publish (Join-Path $root "src\DriveLoom.$project\DriveLoom.$project.csproj") -c Release -r win-x64 --self-contained true `
            -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -o $publish --nologo -v:q
        if ($LASTEXITCODE -ne 0) { throw "Publishing $project failed." }
    }
    $files = (Join-Path $temp 'App\DriveLoom.exe'), (Join-Path $temp 'Bridge\DriveLoom.Bridge.exe')
    Compress-Archive -LiteralPath $files -DestinationPath $zip -CompressionLevel Optimal -Force
    "$((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant())  $name" |
        Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
    Write-Output $zip
} finally {
    Remove-Item -LiteralPath $temp -Recurse -Force
}
