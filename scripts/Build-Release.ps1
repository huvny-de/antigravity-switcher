[CmdletBinding()]
param([string]$Tag)

$ErrorActionPreference = 'Stop'
Push-Location (Split-Path -Parent $PSScriptRoot)
try {
    $project = [xml](Get-Content -LiteralPath 'app/app.csproj' -Raw)
    $version = [string]$project.Project.PropertyGroup.Version
    if ($version -notmatch '^\d+\.\d+\.\d+$' -or ($Tag -and $Tag -cne "v$version")) {
        throw 'The tag must match the stable version in app/app.csproj.'
    }

    dotnet test -c Release
    if ($LASTEXITCODE) { throw 'Tests failed.' }
    $output = Join-Path (Get-Location).Path 'publish/release'
    $runtime = Join-Path $output 'win-x64'
    dotnet publish app/app.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o $runtime
    if ($LASTEXITCODE) { throw 'Publish failed.' }

    # Package exactly one file. Never archive the publish directory or the working tree.
    $exe = Join-Path $runtime 'AntigravitySwitcher.exe'
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).FileVersion -ne "$version.0") {
        throw 'The binary version does not match the project.'
    }
    $zip = Join-Path $output 'AntigravitySwitcher-win-x64.zip'
    Compress-Archive -LiteralPath $exe -DestinationPath $zip -CompressionLevel Optimal -Force
    $digest = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$zip.sha256", $digest, [Text.Encoding]::ASCII)
    Write-Output "Prepared Switcher v$version at $zip"
}
finally {
    Pop-Location
}
