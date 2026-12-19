<#
.SYNOPSIS
  Builds, tests and publishes Quantity Control Center as a self-contained win-x64 application,
  then (optionally) compiles the Inno Setup installer.

.EXAMPLE
  ./build/publish.ps1                    # test + publish to artifacts/publish/win-x64
  ./build/publish.ps1 -SkipTests         # publish only
  ./build/publish.ps1 -Installer         # publish + build installer (needs Inno Setup 6: ISCC.exe)
  ./build/publish.ps1 -Server            # also test + publish the central network server to artifacts/publish/server-win-x64
                                         # (with deploy/server scripts; install with deploy/server/Install-Server.ps1)
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$SkipTests,
    [switch]$Installer,
    [switch]$SingleFile,
    [switch]$Server
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = Join-Path $root "artifacts/publish/$Runtime"
$project = Join-Path $root 'src/QuantityTracker.Desktop/QuantityTracker.Desktop.csproj'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    $userDotnet = Join-Path $env:USERPROFILE '.dotnet'
    if (Test-Path (Join-Path $userDotnet 'dotnet.exe')) { $env:PATH = "$userDotnet;$env:PATH" }
    else { throw 'The .NET 10 SDK was not found. Install it from https://dotnet.microsoft.com/download' }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

Push-Location $root
try {
    if (-not $SkipTests) {
        Write-Host '==> Running automated tests' -ForegroundColor Cyan
        dotnet test tests/QuantityTracker.Tests -c $Configuration
        if ($LASTEXITCODE -ne 0) { throw 'Tests failed - not publishing.' }
        if ($Server) {
            dotnet test tests/QuantityTracker.Server.Tests -c $Configuration
            if ($LASTEXITCODE -ne 0) { throw 'Server tests failed - not publishing.' }
        }
    }

    Write-Host "==> Publishing self-contained $Runtime build to $out" -ForegroundColor Cyan
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    $publishArgs = @('publish', $project, '-c', $Configuration, '-r', $Runtime, '--self-contained', 'true', '-o', $out,
                     '-p:DebugType=embedded', '-p:PublishReadyToRun=true')
    if ($SingleFile) { $publishArgs += @('-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true') }
    dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

    $exe = Join-Path $out 'QuantityTracker.exe'
    if (-not (Test-Path $exe)) { throw "Publish output is missing $exe" }
    $size = [math]::Round(((Get-ChildItem $out -Recurse | Measure-Object Length -Sum).Sum / 1MB), 1)
    Write-Host "Published: $exe ($size MB total)" -ForegroundColor Green

    if ($Server) {
        $serverOut = Join-Path $root "artifacts/publish/server-$Runtime"
        Write-Host "==> Publishing the network server to $serverOut" -ForegroundColor Cyan
        if (Test-Path $serverOut) { Remove-Item -Recurse -Force $serverOut }
        dotnet publish (Join-Path $root 'src/QuantityTracker.Server/QuantityTracker.Server.csproj') -c $Configuration -r $Runtime --self-contained true -o $serverOut -p:DebugType=embedded
        if ($LASTEXITCODE -ne 0) { throw 'Server publish failed.' }
        foreach ($required in 'QuantityTracker.Server.exe', 'wwwroot/index.html', 'wwwroot/admin/index.html', 'wwwroot/lib/signalr.min.js') {
            if (-not (Test-Path (Join-Path $serverOut $required))) { throw "Server publish output is missing $required" }
        }
        Copy-Item -Recurse -Force (Join-Path $root 'deploy/server') (Join-Path $serverOut 'deploy')
        Write-Host "Server published: $serverOut (install: deploy\Install-Server.ps1)" -ForegroundColor Green
    }

    if ($Installer) {
        $isccCmd = Get-Command iscc -ErrorAction SilentlyContinue
        $iscc = @(
            $(if ($isccCmd) { $isccCmd.Source }),
            "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
            "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
            "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
        ) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
        if (-not $iscc) { throw 'Inno Setup 6 (ISCC.exe) not found. Install it from https://jrsoftware.org/isdl.php or run without -Installer.' }

        $version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
        Write-Host "==> Building installer (version $version)" -ForegroundColor Cyan
        & $iscc "/DAppVersion=$version" "/DPublishDir=$out" (Join-Path $root 'installer/QuantityTracker.iss')
        if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
        Write-Host "Installer written to $(Join-Path $root 'artifacts/installer')" -ForegroundColor Green
    }
}
finally {
    Pop-Location
}
