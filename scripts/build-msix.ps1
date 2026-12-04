#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the Stavefall MSIX packages and the .msixbundle for the Microsoft Store.

.DESCRIPTION
    For each runtime (win-x64, win-arm64):
      1. Publishes a self-contained, ReadyToRun build as a normal folder. Single-file publishing is not used inside
         MSIX: the package already is the container, and single-file would self-extract native libraries at launch.
      2. Lays out AppxManifest.xml (tokens filled from packaging/msix/identity.json and Directory.Build.props),
         the images from packaging/msix/Images, and the published files.
      3. Packs dist/msix/Stavefall_<version>_<arch>.msix with makeappx.exe.
    Then bundles both into dist/msix/Stavefall_<version>.msixbundle, which is what you upload to Partner Center.

    Store uploads must be UNSIGNED (Microsoft signs after certification). For local install testing use
    -SignForLocalTest, which signs with a self-signed certificate whose subject matches the manifest publisher.

.PARAMETER ForStore
    Refuse to build unless identity.json holds the real Partner Center values (isPlaceholder = false).

.PARAMETER SignForLocalTest
    Sign the packages and bundle with a self-signed certificate (created in Cert:\CurrentUser\My if missing) so the
    bundle can be installed by double-clicking it. Trust the exported .cer once in Local Machine > Trusted People.

.PARAMETER RunWack
    Run the Windows App Certification Kit against the bundle (requires an elevated PowerShell).

.PARAMETER Runtime
    Runtimes to package. Defaults to win-x64 and win-arm64.

.EXAMPLE
    .\scripts\build-msix.ps1 -SignForLocalTest
.EXAMPLE
    .\scripts\build-msix.ps1 -ForStore -RunWack
#>
param(
    [switch]$ForStore,
    [switch]$SignForLocalTest,
    [switch]$RunWack,
    [string[]]$Runtime = @("win-x64", "win-arm64")
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version 3.0

$repoRoot = Split-Path -Parent $PSScriptRoot
$msixSource = Join-Path $repoRoot "packaging\msix"
$outDir = Join-Path $repoRoot "dist\msix"
$workDir = Join-Path $repoRoot "artifacts\msix"

# RuntimeInformation.OSArchitecture is not available in Windows PowerShell 5.1, so fall back to the
# environment, then to WMI (which reports the real CPU even under x64 emulation on ARM64).
function Test-IsArm64Host {
    try {
        $osArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
        if ($null -ne $osArch) {
            return ("$osArch" -eq "Arm64")
        }
    } catch {
        Write-Verbose "RuntimeInformation.OSArchitecture is unavailable; checking the environment instead."
    }
    foreach ($arch in @($env:PROCESSOR_ARCHITEW6432, $env:PROCESSOR_ARCHITECTURE)) {
        if ("$arch" -eq "ARM64") {
            return $true
        }
    }
    try {
        $cpu = Get-CimInstance -ClassName Win32_Processor -ErrorAction Stop | Select-Object -First 1
        return ($null -ne $cpu -and $cpu.Architecture -eq 12)
    } catch {
        return $false
    }
}

function Find-WindowsSdkTool {
    param([string]$Name)
    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (-not (Test-Path $kits)) { throw "Windows SDK not found at '$kits'. Install the Windows 10/11 SDK (it provides $Name)." }
    $hostArch = if (Test-IsArm64Host) { "arm64" } else { "x64" }
    $candidates = Get-ChildItem -Path $kits -Directory |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
        Sort-Object { [version]$_.Name } -Descending |
        ForEach-Object { Join-Path $_.FullName "$hostArch\$Name" } |
        Where-Object { Test-Path $_ }
    $tool = $candidates | Select-Object -First 1
    if (-not $tool) { throw "$Name not found under '$kits'. Install the Windows 10/11 SDK." }
    return $tool
}

function Invoke-Checked {
    param([string]$FilePath, [string[]]$Arguments, [string]$Description)
    Write-Host "==> $Description" -ForegroundColor Cyan
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Description failed with exit code $LASTEXITCODE." }
}

# --- Identity and version -------------------------------------------------------
$identity = Get-Content -Raw -Path (Join-Path $msixSource "identity.json") | ConvertFrom-Json
if ($ForStore -and $identity.isPlaceholder) {
    throw "packaging/msix/identity.json still holds placeholder values. Copy Name, Publisher and PublisherDisplayName from Partner Center > Product identity and set isPlaceholder to false."
}

[xml]$props = Get-Content -Raw -Path (Join-Path $repoRoot "Directory.Build.props")
$semver = ($props.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not ($semver -match '^(\d+)\.(\d+)\.(\d+)$')) { throw "Directory.Build.props <Version> '$semver' must be Major.Minor.Patch." }
$packageVersion = "$semver.0"
Write-Host "Packaging Stavefall $packageVersion as '$($identity.name)' ($($identity.publisher))"

$makeappx = Find-WindowsSdkTool -Name "makeappx.exe"
$makepri = Find-WindowsSdkTool -Name "makepri.exe"
$signtool = if ($SignForLocalTest) { Find-WindowsSdkTool -Name "signtool.exe" } else { $null }

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
if (Test-Path $workDir) { Remove-Item -Recurse -Force $workDir }
$bundleInput = Join-Path $workDir "bundle-input"
New-Item -ItemType Directory -Force -Path $bundleInput | Out-Null

foreach ($rid in $Runtime) {
    $arch = switch ($rid) { "win-x64" { "x64" } "win-arm64" { "arm64" } default { throw "Unsupported runtime '$rid'." } }
    $layout = Join-Path $workDir "layout-$arch"

    Invoke-Checked -FilePath "dotnet" -Description "Publishing $rid for MSIX" -Arguments @(
        "publish", (Join-Path $repoRoot "src\Stavefall.App\Stavefall.App.csproj"),
        "-c", "Release", "-r", $rid, "--self-contained", "true",
        "-p:PublishSingleFile=false", "-p:PublishReadyToRun=true", "-p:PublishTrimmed=false",
        "-p:EnableBenchmarkHook=false", "-p:DebugType=none", "-p:DebugSymbols=false",
        "-o", $layout)

    Get-ChildItem -Path $layout -Include *.pdb, *.xml -Recurse -File | Remove-Item -Force
    Copy-Item -Recurse -Force (Join-Path $msixSource "Images") (Join-Path $layout "Images")
    Remove-Item -Force (Join-Path $layout "Images\StoreListing.*") -ErrorAction SilentlyContinue

    $manifest = Get-Content -Raw -Path (Join-Path $msixSource "AppxManifest.xml")
    $manifest = $manifest.Replace('$IDENTITY_NAME$', $identity.name).Replace('$PUBLISHER$', $identity.publisher).
        Replace('$PUBLISHER_DISPLAY_NAME$', $identity.publisherDisplayName).Replace('$VERSION$', $packageVersion).Replace('$ARCH$', $arch)
    if ($manifest -match '\$[A-Z_]+\$') { throw "Unreplaced token '$($Matches[0])' in AppxManifest.xml." }
    Set-Content -Path (Join-Path $layout "AppxManifest.xml") -Value $manifest -Encoding UTF8

    # resources.pri maps the manifest's logical image names (Images\Square44x44Logo.png) to the scale-qualified files.
    $priConfig = Join-Path $workDir "priconfig-$arch.xml"
    Invoke-Checked -FilePath $makepri -Description "Creating PRI config ($arch)" -Arguments @("createconfig", "/cf", $priConfig, "/dq", "en-US", "/pv", "10.0.0", "/o")
    Invoke-Checked -FilePath $makepri -Description "Indexing resources ($arch)" -Arguments @(
        "new", "/pr", $layout, "/cf", $priConfig, "/mn", (Join-Path $layout "AppxManifest.xml"), "/of", (Join-Path $layout "resources.pri"), "/o")

    $msixPath = Join-Path $bundleInput "Stavefall_$($packageVersion)_$arch.msix"
    Invoke-Checked -FilePath $makeappx -Description "Packing $arch" -Arguments @("pack", "/o", "/h", "SHA256", "/d", $layout, "/p", $msixPath)
}

$bundlePath = Join-Path $outDir "Stavefall_$packageVersion.msixbundle"
Invoke-Checked -FilePath $makeappx -Description "Bundling" -Arguments @("bundle", "/o", "/bv", $packageVersion, "/d", $bundleInput, "/p", $bundlePath)
Copy-Item -Force (Join-Path $bundleInput "*.msix") $outDir

if ($SignForLocalTest) {
    if ($ForStore) { throw "-SignForLocalTest and -ForStore are exclusive: Store uploads must be unsigned." }
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $identity.publisher -and $_.HasPrivateKey } | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $identity.publisher -KeyUsage DigitalSignature -FriendlyName "Stavefall local test signing" `
            -CertStoreLocation "Cert:\CurrentUser\My" -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
    }
    $cerPath = Join-Path $outDir "Stavefall-local-test.cer"
    Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
    Invoke-Checked -FilePath $signtool -Description "Signing bundle for local testing" -Arguments @("sign", "/fd", "SHA256", "/sha1", $cert.Thumbprint, $bundlePath)
    Write-Host "Trust '$cerPath' once (Local Machine > Trusted People), then double-click the bundle to install." -ForegroundColor Yellow
}

if ($RunWack) {
    $appcert = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\App Certification Kit\appcert.exe"
    if (-not (Test-Path $appcert)) { throw "Windows App Certification Kit not found at '$appcert'." }
    $report = Join-Path $outDir "wack-report.xml"
    Invoke-Checked -FilePath $appcert -Description "Resetting WACK" -Arguments @("reset")
    Invoke-Checked -FilePath $appcert -Description "Running WACK" -Arguments @("test", "-appxpackagepath", $bundlePath, "-reportoutputpath", $report)
    [xml]$wack = Get-Content -Raw -Path $report
    $overall = $wack.REPORT.OVERALL_RESULT
    Write-Host "WACK overall result: $overall (report: $report)"
    if ($overall -ne "PASS") { throw "Windows App Certification Kit result: $overall. See $report." }
}

Write-Host ""
Write-Host "MSIX bundle: $bundlePath" -ForegroundColor Green
