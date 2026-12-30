#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the WinUI 3 Stavefall MSIX packages and .msixbundle for the Microsoft Store.

.DESCRIPTION
    For each runtime (win-x64, win-arm64):
      1. Publishes a self-contained WinUI 3 ReadyToRun build (WindowsAppSDKSelfContained=true,
         PublishSingleFile=false, EnableBenchmarkHook=false) and verifies zero BenchmarkHook code.
      2. Lays out AppxManifest.xml (tokens filled from packaging/msix/identity.json and Directory.Build.props),
         packaging/msix/Images, and published WinUI 3 assets (merging MRT Core resources.pri cleanly
         without split resources.scale-*.pri files).
      3. Packs dist/msix/Stavefall_<version>_<arch>.msix with makeappx.exe.
    Then bundles both into dist/msix/Stavefall_<version>.msixbundle for Partner Center upload.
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

function Test-IsArm64Host {
    try {
        $osArch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
        if ($null -ne $osArch) { return ("$osArch" -eq "Arm64") }
    } catch {}
    foreach ($arch in @($env:PROCESSOR_ARCHITEW6432, $env:PROCESSOR_ARCHITECTURE)) {
        if ("$arch" -eq "ARM64") { return $true }
    }
    try {
        $cpu = Get-CimInstance -ClassName Win32_Processor -ErrorAction Stop | Select-Object -First 1
        return ($null -ne $cpu -and $cpu.Architecture -eq 12)
    } catch {
        return $false
    }
}

function Get-RequiredSdkVersion {
    param([string]$RepoRoot)

    $globalJsonPath = Join-Path $RepoRoot "global.json"
    if (-not (Test-Path $globalJsonPath)) {
        return [version]"10.0.100"
    }

    $globalJson = Get-Content -Raw -Path $globalJsonPath | ConvertFrom-Json
    return [version]$globalJson.sdk.version
}

function Resolve-DotNet10 {
    param([string]$RepoRoot)

    $required = Get-RequiredSdkVersion -RepoRoot $RepoRoot
    $candidates = @()
    $pathDotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pathDotnet) { $candidates += $pathDotnet.Source }
    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) { $candidates += (Join-Path $env:DOTNET_ROOT "dotnet.exe") }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) { $candidates += (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe") }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) { $candidates += (Join-Path $env:ProgramFiles "dotnet\dotnet.exe") }
    if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) { $candidates += (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe") }

    foreach ($c in ($candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique)) {
        $sdks = & $c --list-sdks 2>$null
        if ($LASTEXITCODE -ne 0) { continue }

        $compatible = @()
        foreach ($line in @($sdks)) {
            if ($line -match '^(\d+)\.(\d+)\.(\d+)') {
                $v = [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])"
                if ($v.Major -eq $required.Major -and $v.Minor -eq $required.Minor -and $v.Build -ge $required.Build) {
                    $compatible += $v
                }
            }
        }

        if ($compatible.Count -gt 0) {
            $best = $compatible | Sort-Object -Descending | Select-Object -First 1
            $dotnetDir = Split-Path -Parent $c
            $env:DOTNET_ROOT = $dotnetDir
            $env:DOTNET_MULTILEVEL_LOOKUP = "0"
            $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
            $env:DOTNET_NOLOGO = "1"
            $env:PATH = "$dotnetDir;$env:PATH"
            Write-Host "Using .NET SDK $best via: $c"
            return $c
        }
    }

    throw "A .NET SDK compatible with global.json ($required) is required to build Stavefall MSIX packages."
}

function Find-WindowsSdkTool {
    param([string]$Name)
    $hostArch = if (Test-IsArm64Host) { "arm64" } else { "x64" }
    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\bin"
    if (Test-Path $kits) {
        $candidates = Get-ChildItem -Path $kits -Directory |
            Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
            Sort-Object { [version]$_.Name } -Descending |
            ForEach-Object { Join-Path $_.FullName "$hostArch\$Name" } |
            Where-Object { Test-Path $_ }
        $tool = $candidates | Select-Object -First 1
        if ($tool) { return $tool }
    }

    $nugetRoots = @()
    if (-not [string]::IsNullOrWhiteSpace($env:NUGET_PACKAGES)) { $nugetRoots += $env:NUGET_PACKAGES }
    if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) { $nugetRoots += (Join-Path $env:USERPROFILE ".nuget\packages") }
    foreach ($nugetRoot in ($nugetRoots | Where-Object { $_ } | Select-Object -Unique)) {
        $buildToolsRoot = Join-Path $nugetRoot "microsoft.windows.sdk.buildtools"
        if (-not (Test-Path $buildToolsRoot)) { continue }
        $nugetCandidates = Get-ChildItem -Path $buildToolsRoot -Directory |
            ForEach-Object {
                $binRoot = Join-Path $_.FullName "bin"
                if (Test-Path $binRoot) {
                    Get-ChildItem -Path $binRoot -Directory |
                        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } |
                        ForEach-Object { Join-Path $_.FullName "$hostArch\$Name" }
                }
            } |
            Where-Object { $_ -and (Test-Path $_) } |
            Sort-Object {
                if ($_ -match '[\\/]bin[\\/](\d+\.\d+\.\d+\.\d+)[\\/]') { [version]$Matches[1] } else { [version]"0.0.0.0" }
            } -Descending
        $nugetTool = $nugetCandidates | Select-Object -First 1
        if ($nugetTool) { return $nugetTool }
    }

    throw "$Name not found under '$kits' or NuGet microsoft.windows.sdk.buildtools ($hostArch). Install the Windows 10/11 SDK or restore NuGet build tools."
}

function Verify-ProjectAssets {
    param(
        [string]$AppAssetsPath = (Join-Path $repoRoot "src\Stavefall.App\obj\project.assets.json"),
        [string]$CoreAssetsPath = (Join-Path $repoRoot "src\Stavefall.Core\obj\project.assets.json"),
        [string]$MidiAssetsPath = (Join-Path $repoRoot "src\Stavefall.Midi\obj\project.assets.json"),
        [string[]]$TargetRids = @("win-x64", "win-arm64")
    )

    foreach ($path in @($AppAssetsPath, $CoreAssetsPath, $MidiAssetsPath)) {
        if (-not (Test-Path $path)) {
            throw "Expected project.assets.json not found at '$path'."
        }
    }

    $appAssets = Get-Content -Raw -Path $AppAssetsPath | ConvertFrom-Json
    $libNames = @($appAssets.libraries.PSObject.Properties | ForEach-Object { $_.Name })
    $forbidden = @($libNames | Where-Object { $_ -match '^Melanchall\.DryWetMidi(\.|/|$)' -or $_ -match '^Avalonia(\.|/|$)' })
    if ($forbidden.Count -gt 0) {
        throw "Forbidden legacy/test package detected in ${AppAssetsPath}: $($forbidden -join ', ')"
    }
    if (-not ($libNames | Where-Object { $_ -match '^Microsoft\.WindowsAppSDK/' })) {
        throw "Expected Microsoft.WindowsAppSDK in $AppAssetsPath."
    }
    if (-not ($libNames | Where-Object { $_ -match '^SkiaSharp\.Views\.WinUI/' })) {
        throw "Expected SkiaSharp.Views.WinUI in $AppAssetsPath."
    }

    foreach ($rid in $TargetRids) {
        $targetKey = "net10.0-windows10.0.19041.0/$rid"
        $target = $appAssets.targets.$targetKey
        if (-not $target) {
            throw "Missing target '$targetKey' in $AppAssetsPath."
        }

        $nativePaths = @()
        foreach ($pkgProp in $target.PSObject.Properties) {
            $pkg = $pkgProp.Value
            if ($pkg.PSObject.Properties['native'] -and $pkg.native) {
                foreach ($nProp in $pkg.native.PSObject.Properties) {
                    $path = $nProp.Name
                    $nativePaths += "$($pkgProp.Name) -> $path"
                    if ($path -match 'runtimes/(win-[^/]+)/native/' -and $Matches[1] -ne $rid) {
                        throw "Architecture mismatch in '$targetKey': $($pkgProp.Name) resolves native binary '$path'"
                    }
                }
            }
        }

        if ($nativePaths.Count -eq 0) {
            throw "Expected WinAppSDK/SkiaSharp native assets in '$targetKey', found 0."
        }

        Write-Host "[$targetKey] Verified $($nativePaths.Count) native asset(s)."
    }

    foreach ($nonNativeAssetPath in @($CoreAssetsPath, $MidiAssetsPath)) {
        $assets = Get-Content -Raw -Path $nonNativeAssetPath | ConvertFrom-Json
        $libs = @($assets.libraries.PSObject.Properties | ForEach-Object { $_.Name })
        $forbiddenSub = @($libs | Where-Object { $_ -match '^Melanchall\.DryWetMidi(\.|/|$)' -or $_ -match '^Avalonia(\.|/|$)' })
        if ($forbiddenSub.Count -gt 0) {
            throw "Forbidden package detected in ${nonNativeAssetPath}: $($forbiddenSub -join ', ')"
        }

        foreach ($targetProp in $assets.targets.PSObject.Properties) {
            foreach ($pkgProp in $targetProp.Value.PSObject.Properties) {
                if ($pkgProp.Value.PSObject.Properties['native'] -and $pkgProp.Value.native -and @($pkgProp.Value.native.PSObject.Properties).Count -gt 0) {
                    throw "Unexpected native asset in ${nonNativeAssetPath} ($($targetProp.Name)): $($pkgProp.Name)"
                }
            }
        }

        Write-Host "[$nonNativeAssetPath] Verified 0 native assets and 0 DryWetMidi/Avalonia packages."
    }
}

function Invoke-Checked {
    param([string]$FilePath, [string[]]$Arguments, [string]$Description)
    Write-Host "==> $Description" -ForegroundColor Cyan
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Description failed with exit code $LASTEXITCODE." }
}

function Assert-NoBenchmarkHook {
    param([Parameter(Mandatory)][string]$AssemblyPath, [Parameter(Mandatory)][string]$Rid)
    if (-not (Test-Path $AssemblyPath)) {
        throw "[$Rid] Release hygiene check failed: missing '$AssemblyPath'."
    }
    $bytes = [System.IO.File]::ReadAllBytes($AssemblyPath)
    $latin1 = [System.Text.Encoding]::GetEncoding(28591).GetString($bytes)
    $utf16 = [System.Text.Encoding]::Unicode.GetString($bytes)
    $utf16Shifted = if ($bytes.Length -gt 1) { [System.Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) } else { "" }
    if ($latin1.Contains("BenchmarkHook") -or $utf16.Contains("STAVEFALL_BENCHMARK_") -or $utf16Shifted.Contains("STAVEFALL_BENCHMARK_")) {
        throw "[$Rid] Release hygiene violation: BenchmarkHook code found in '$AssemblyPath'."
    }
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
Write-Host "Packaging WinUI 3 Stavefall $packageVersion as '$($identity.name)' ($($identity.publisher))"

$dotnetExe = Resolve-DotNet10 -RepoRoot $repoRoot
$makeappx = Find-WindowsSdkTool -Name "makeappx.exe"
$makepri = Find-WindowsSdkTool -Name "makepri.exe"
$signtool = if ($SignForLocalTest) { Find-WindowsSdkTool -Name "signtool.exe" } else { $null }

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
if (Test-Path $workDir) { Remove-Item -Recurse -Force $workDir }
$bundleInput = Join-Path $workDir "bundle-input"
New-Item -ItemType Directory -Force -Path $bundleInput | Out-Null

$maxUnpackedBytes = 293601280L # 280 MiB unpacked per arch (WinUI 3 + WinAppSDK + SkiaSharp + .NET 10 R2R)
$maxSingleMsixBytes = 209715200L # 200 MiB compressed .msix per arch
$maxBundleBytes = 367001600L # 350 MiB dual bundle

foreach ($rid in $Runtime) {
    $arch = switch ($rid) { "win-x64" { "x64" } "win-arm64" { "arm64" } default { throw "Unsupported runtime '$rid'." } }
    $plat = if ($arch -eq "arm64") { "ARM64" } else { "x64" }
    $layout = Join-Path $workDir "layout-$arch"

    Invoke-Checked -FilePath $dotnetExe -Description "Publishing $rid (WinUI 3) for MSIX" -Arguments @(
        "publish", (Join-Path $repoRoot "src\Stavefall.App\Stavefall.App.csproj"),
        "-c", "Release", "-r", $rid, "-p:Platform=$plat", "--self-contained", "true",
        "-p:WindowsPackageType=None", "-p:WindowsAppSDKSelfContained=true",
        "-p:PublishSingleFile=false", "-p:PublishReadyToRun=true", "-p:PublishReadyToRunComposite=false",
        "-p:PublishTrimmed=false", "-p:EnableBenchmarkHook=false",
        "-p:ContinuousIntegrationBuild=true",
        "-p:DebugType=portable", "-p:DebugSymbols=true",
        "-p:AllowedReferenceRelatedFileExtensions=none",
        "-m:1", "--disable-build-servers",
        "-o", $layout)

    Verify-ProjectAssets -TargetRids @($rid)
    Assert-NoBenchmarkHook -AssemblyPath (Join-Path $layout "Stavefall.App.dll") -Rid $rid
    $dryWetMidiFiles = @(Get-ChildItem -Path $layout -Recurse -File -Filter "*DryWetMidi*")
    if ($dryWetMidiFiles.Count -gt 0) {
        throw "[$rid] Forbidden DryWetMidi runtime binaries in MSIX payload: $($dryWetMidiFiles.Name -join ', ')"
    }
    $depsPath = Join-Path $layout "Stavefall.App.deps.json"
    if (-not (Test-Path $depsPath)) {
        throw "[$rid] Missing Stavefall.App.deps.json in MSIX payload."
    }
    if ((Get-Content -Raw -Path $depsPath) -match 'Melanchall\.DryWetMidi') {
        throw "[$rid] Forbidden Melanchall.DryWetMidi entry found in packaged Stavefall.App.deps.json."
    }

    # Archive Stavefall release Portable PDBs outside the MSIX layout before stripping symbols from user payloads.
    $stavefallPdbs = @(Get-ChildItem -Path $layout -Filter "Stavefall.*.pdb" -File)
    if ($stavefallPdbs.Count -gt 0) {
        $symbolsZip = Join-Path $outDir "Stavefall_$($packageVersion)_$arch.symbols.zip"
        if (Test-Path $symbolsZip) { Remove-Item -Force $symbolsZip }
        Compress-Archive -Path ($stavefallPdbs | ForEach-Object { $_.FullName }) -DestinationPath $symbolsZip
        Write-Host "[$rid] Archived $($stavefallPdbs.Count) release Portable PDB(s) to '$symbolsZip'."
    }

    Get-ChildItem -Path $layout -Include *.pdb, *.xml -Recurse -File | Remove-Item -Force

    # Strip Windows App SDK .winmd metadata files not referenced in Stavefall.App.deps.json
    # before PRI generation and packing to avoid WinRT metadata collisions / missing WebView2 types.
    $depsJson = Get-Content -Raw -Path $depsPath | ConvertFrom-Json
    $referencedWinmds = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
    if ($depsJson.PSObject.Properties['targets'] -and $depsJson.targets) {
        foreach ($targetProp in $depsJson.targets.PSObject.Properties) {
            if (-not $targetProp.Value) { continue }
            foreach ($pkgProp in $targetProp.Value.PSObject.Properties) {
                if (-not $pkgProp.Value) { continue }
                foreach ($section in @('runtime', 'native', 'resources', 'runtimeTargets')) {
                    if ($pkgProp.Value.PSObject.Properties[$section] -and $pkgProp.Value.$section) {
                        foreach ($assetProp in $pkgProp.Value.$section.PSObject.Properties) {
                            if ($assetProp.Name -like '*.winmd') {
                                [void]$referencedWinmds.Add([System.IO.Path]::GetFileName($assetProp.Name))
                            }
                        }
                    }
                }
            }
        }
    }
    $removedWinmds = @()
    foreach ($winmdFile in @(Get-ChildItem -Path $layout -Filter "*.winmd" -Recurse -File)) {
        if (-not $referencedWinmds.Contains($winmdFile.Name)) {
            Remove-Item -Force $winmdFile.FullName
            $removedWinmds += $winmdFile.Name
        }
    }
    Write-Host "[$rid] Stripped $($removedWinmds.Count) unreferenced .winmd file(s) from layout (retained $($referencedWinmds.Count) deps.json .winmd reference(s))."
    $remainingMicrosoftWinmds = @(Get-ChildItem -Path $layout -Filter "Microsoft.*.winmd" -Recurse -File)
    if ($remainingMicrosoftWinmds.Count -gt 0) {
        throw "[$rid] Expected zero Microsoft.*.winmd files in layout after stripping, found: $($remainingMicrosoftWinmds.Name -join ', ')"
    }

    Copy-Item -Recurse -Force (Join-Path $msixSource "Images") (Join-Path $layout "Images")
    Remove-Item -Force (Join-Path $layout "Images\StoreListing.*") -ErrorAction SilentlyContinue

    $layoutImagesDir = Join-Path $layout "Images"
    $imageEntries = @(
        Get-ChildItem -Path $layoutImagesDir -Recurse -File |
            Sort-Object FullName |
            ForEach-Object {
                $rel = $_.FullName.Substring($layout.Length).TrimStart('\', '/')
                $rel -replace '/', '\'
            }
    )
    if ($imageEntries.Count -eq 0) {
        throw "[$rid] No image files found under '$layoutImagesDir'."
    }
    $imagesResfiles = Join-Path $workDir "images-$arch.resfiles"
    [System.IO.File]::WriteAllLines($imagesResfiles, [string[]]$imageEntries, (New-Object System.Text.UTF8Encoding($false)))
    $escapedImagesResfiles = [System.Security.SecurityElement]::Escape($imagesResfiles)

    $unpackedBytes = (Get-ChildItem -Path $layout -Recurse -File | Measure-Object -Property Length -Sum).Sum
    $unpackedMiB = [math]::Round($unpackedBytes / 1MB, 2)
    Write-Host "[$rid] Unpacked MSIX payload size: $unpackedBytes bytes ($unpackedMiB MiB)"
    if ($unpackedBytes -gt $maxUnpackedBytes) {
        throw "[$rid] Unpacked MSIX payload is $unpackedBytes bytes ($unpackedMiB MiB), exceeding 280 MiB ($maxUnpackedBytes bytes) gate."
    }

    $manifest = Get-Content -Raw -Path (Join-Path $msixSource "AppxManifest.xml")
    $manifest = $manifest.Replace('$IDENTITY_NAME$', $identity.name).Replace('$PUBLISHER$', $identity.publisher).
        Replace('$PUBLISHER_DISPLAY_NAME$', $identity.publisherDisplayName).Replace('$VERSION$', $packageVersion).Replace('$ARCH$', $arch)
    if ($manifest -match '\$[A-Z_]+\$') { throw "Unreplaced token '$($Matches[0])' in AppxManifest.xml." }
    [System.IO.File]::WriteAllText((Join-Path $layout "AppxManifest.xml"), $manifest, (New-Object System.Text.UTF8Encoding($false)))

    # Merge existing WinUI 3 MRT Core resources.pri (if present) and Images\ scale-qualified assets into a single non-split resources.pri.
    $priConfig = Join-Path $workDir "priconfig-$arch.xml"
    $existingPri = Join-Path $layout "resources.pri"
    $stagedWinUiPri = Join-Path $workDir "winui-$arch.pri"
    if (Test-Path $existingPri) {
        Move-Item -Force $existingPri $stagedWinUiPri
    }
    $winUiPriBlock = if (Test-Path $stagedWinUiPri) {
        $escapedPri = [System.Security.SecurityElement]::Escape($stagedWinUiPri)
        "  <index root=`"\`" startIndexAt=`"$escapedPri`"><indexer-config type=`"PRI`" /></index>"
    } else {
        ""
    }
    $priIndexers = @"
<?xml version="1.0" encoding="UTF-8" standalone="yes"?>
<resources targetOsVersion="10.0.0" majorVersion="1">
  <index root="\" startIndexAt="$escapedImagesResfiles">
    <default>
      <qualifier name="Language" value="en-US" />
      <qualifier name="Contrast" value="standard" />
      <qualifier name="Scale" value="200" />
      <qualifier name="HomeRegion" value="001" />
      <qualifier name="TargetSize" value="256" />
      <qualifier name="LayoutDirection" value="LTR" />
      <qualifier name="DXFeatureLevel" value="DX9" />
      <qualifier name="Configuration" value="" />
      <qualifier name="AlternateForm" value="" />
      <qualifier name="Platform" value="UAP" />
    </default>
    <indexer-config type="resfiles" qualifierDelimiter="." />
    <indexer-config type="priinfo" emitStrings="true" emitPaths="true" emitEmbeddedData="true" />
  </index>
$winUiPriBlock
</resources>
"@
    [System.IO.File]::WriteAllText($priConfig, $priIndexers, (New-Object System.Text.UTF8Encoding($false)))
    $priArgs = @("new", "/pr", $layout, "/cf", $priConfig, "/mn", (Join-Path $layout "AppxManifest.xml"), "/of", $existingPri, "/o")
    Invoke-Checked -FilePath $makepri -Description "Generating unified resources.pri ($arch)" -Arguments $priArgs

    $priDumpPath = Join-Path $workDir "pridump-$arch.xml"
    Invoke-Checked -FilePath $makepri -Description "Verifying generated resources.pri ($arch)" -Arguments @("dump", "/if", $existingPri, "/of", $priDumpPath, "/o")
    [xml]$priDump = Get-Content -Raw -Path $priDumpPath
    $namedResources = @($priDump.SelectNodes("//NamedResource[@uri]"))

    $requiredManifestImages = @(
        "StoreLogo.png",
        "Square44x44Logo.png",
        "Square71x71Logo.png",
        "Square150x150Logo.png",
        "Wide310x150Logo.png",
        "Square310x310Logo.png",
        "SplashScreen.png"
    )
    foreach ($logoFile in $requiredManifestImages) {
        $uriSuffix = "/Files/Images/$logoFile"
        $matchingResources = @($namedResources | Where-Object { "$($_.uri)".EndsWith($uriSuffix, [System.StringComparison]::OrdinalIgnoreCase) })
        if ($matchingResources.Count -eq 0) {
            throw "[$rid] PRI verification failed: missing manifest image resource ending with '$uriSuffix' in '$existingPri'."
        }
        $candidateValues = @(
            $matchingResources |
                ForEach-Object { @($_.SelectNodes("Candidate/Value")) } |
                ForEach-Object { $_.InnerText.Trim() }
        )
        if (-not ($candidateValues | Where-Object { $_.StartsWith("Images\", [System.StringComparison]::OrdinalIgnoreCase) })) {
            throw "[$rid] PRI verification failed: resource '$uriSuffix' has no Candidate value under 'Images\' (found: $($candidateValues -join ', '))."
        }
    }

    foreach ($requiredSuffix in @("/Files/Assets/Fonts/Bravura.otf", "/Files/App.xbf")) {
        $matchesRequired = @($namedResources | Where-Object { "$($_.uri)".EndsWith($requiredSuffix, [System.StringComparison]::OrdinalIgnoreCase) })
        if ($matchesRequired.Count -eq 0) {
            throw "[$rid] PRI verification failed: missing expected resource ending with '$requiredSuffix' in '$existingPri'."
        }
    }
    Write-Host "[$rid] Verified resources.pri contains all 7 /Files/Images/*.png resources, /Files/Assets/Fonts/Bravura.otf, and /Files/App.xbf."

    $msixPath = Join-Path $bundleInput "Stavefall_$($packageVersion)_$arch.msix"
    Invoke-Checked -FilePath $makeappx -Description "Packing $arch" -Arguments @("pack", "/o", "/h", "SHA256", "/d", $layout, "/p", $msixPath)
    $msixBytes = (Get-Item $msixPath).Length
    $msixMiB = [math]::Round($msixBytes / 1MB, 2)
    Write-Host "[$rid] Stavefall_$($packageVersion)_$arch.msix: $msixBytes bytes ($msixMiB MiB)"
    if ($msixBytes -ge $maxSingleMsixBytes) {
        throw "[$rid] MSIX package '$msixPath' is $msixBytes bytes ($msixMiB MiB), exceeding 200 MiB ($maxSingleMsixBytes bytes) sanity gate."
    }
}

$bundlePath = Join-Path $outDir "Stavefall_$packageVersion.msixbundle"
Invoke-Checked -FilePath $makeappx -Description "Bundling" -Arguments @("bundle", "/o", "/bv", $packageVersion, "/d", $bundleInput, "/p", $bundlePath)
$bundleBytes = (Get-Item $bundlePath).Length
$bundleMiB = [math]::Round($bundleBytes / 1MB, 2)
Write-Host "Stavefall_$packageVersion.msixbundle: $bundleBytes bytes ($bundleMiB MiB)"
if ($bundleBytes -ge $maxBundleBytes) {
    throw "MSIX bundle '$bundlePath' is $bundleBytes bytes ($bundleMiB MiB), exceeding 350 MiB ($maxBundleBytes bytes) sanity gate."
}
if (-not $SignForLocalTest) {
    Copy-Item -Force (Join-Path $bundleInput "*.msix") $outDir
}

if ($SignForLocalTest) {
    if ($ForStore) { throw "-SignForLocalTest and -ForStore are exclusive: Store uploads must be unsigned." }
    $minValidUntil = (Get-Date).AddDays(1)
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object {
            $_.Subject -eq $identity.publisher -and
            $_.HasPrivateKey -and
            $_.NotAfter -gt $minValidUntil -and
            (@($_.EnhancedKeyUsageList) | Where-Object { $null -ne $_ -and $_.ObjectId -eq "1.3.6.1.5.5.7.3.3" })
        } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $identity.publisher -KeyUsage DigitalSignature -FriendlyName "Stavefall local test signing" `
            -CertStoreLocation "Cert:\CurrentUser\My" -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
    }
    $cerPath = Join-Path $outDir "Stavefall-local-test.cer"
    Export-Certificate -Cert $cert -FilePath $cerPath | Out-Null
    Invoke-Checked -FilePath $signtool -Description "Signing bundle for local testing" -Arguments @("sign", "/fd", "SHA256", "/sha1", $cert.Thumbprint, $bundlePath)
    Write-Host "Trust '$cerPath' once (Local Machine > Trusted People), then double-click '$bundlePath' to install." -ForegroundColor Yellow
}

if ($RunWack) {
    $appcert = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\App Certification Kit\appcert.exe"
    if (-not (Test-Path $appcert)) {
        Write-Warning "Windows App Certification Kit (appcert.exe) not found at '$appcert'. Skipping WACK (run -RunWack on a clean Windows SDK host before Partner Center submission)."
    } else {
        $report = Join-Path $outDir "wack-report.xml"
        Invoke-Checked -FilePath $appcert -Description "Resetting WACK" -Arguments @("reset")
        if (Test-Path $report) { Remove-Item -Force $report }
        Invoke-Checked -FilePath $appcert -Description "Running WACK" -Arguments @("test", "-appxpackagepath", $bundlePath, "-reportoutputpath", $report)
        [xml]$wack = Get-Content -Raw -Path $report
        $overall = "$($wack.REPORT.OVERALL_RESULT)".Trim()
        Write-Host "WACK overall result: $overall (report: $report)"

        $wackRows = @()
        $non88Failures = @()
        $test88Messages = @()
        $test88Result = $null

        foreach ($req in @($wack.REPORT.REQUIREMENTS.REQUIREMENT)) {
            if ($null -eq $req) { continue }
            $reqNumber = "$($req.NUMBER)".Trim()
            foreach ($t in @($req.TEST)) {
                if ($null -eq $t) { continue }
                $testIndex = "$($t.INDEX)".Trim()
                $testName = "$($t.NAME)".Trim()
                $optional = "$($t.OPTIONAL)".Trim()
                $resultText = $t.RESULT.InnerText.Trim()
                $msgNodes = @($t.SelectNodes("MESSAGES/MESSAGE"))

                $wackRows += [pscustomobject]@{
                    REQ          = $reqNumber
                    TEST         = $testIndex
                    NAME         = $testName
                    OPTIONAL     = $optional
                    RESULT       = $resultText
                    MessageCount = $msgNodes.Count
                }

                if ($testIndex -eq "88") {
                    $test88Result = $resultText
                    foreach ($msgNode in $msgNodes) {
                        $attrText = $msgNode.GetAttribute("TEXT")
                        $msgText = if (-not [string]::IsNullOrWhiteSpace($attrText)) { $attrText } else { $msgNode.InnerText }
                        $test88Messages += $msgText.Trim()
                    }
                } elseif ($resultText -ne "PASS") {
                    $non88Failures += "REQ $reqNumber / TEST $testIndex ($testName, OPTIONAL=$optional): $resultText"
                }
            }
        }

        Write-Host ""
        Write-Host "WACK Per-Test Summary:" -ForegroundColor Cyan
        ($wackRows | Format-Table -AutoSize | Out-String).TrimEnd() | Write-Host

        if ($overall -ne "PASS") {
            throw "Windows App Certification Kit result: $overall. See $report."
        }
        if ($non88Failures.Count -gt 0) {
            throw "WACK failed non-88 test(s): $($non88Failures -join '; '). See $report."
        }

        if ($test88Messages.Count -gt 0 -or ($null -ne $test88Result -and $test88Result -ne "PASS")) {
            if ($null -ne $test88Result -and $test88Result -ne "PASS" -and $test88Messages.Count -eq 0) {
                throw "WACK Test 88 (Blocked executables) reported '$test88Result' with no diagnostic messages. See $report."
            }
            # Documented WACK 10.0.28000 runtime false-positive allowlist for Test 88 (Blocked executables).
            $runtimeBinaryAllowlist = @(
                '^resources\.pri$',
                '^SkiaSharp(\..+)?\.dll$',
                '^libSkiaSharp\.dll$',
                '^libHarfBuzzSharp\.dll$',
                '^libGLESv2\.dll$',
                '^libEGL\.dll$',
                '^WinRT\.Runtime\.dll$',
                '^Microsoft\.Windows\.SDK\.NET\.dll$',
                '^.+\.Projection\.dll$',
                '^coreclr\.dll$',
                '^clrjit\.dll$',
                '^mscordbi\.dll$',
                '^mscordaccore(?:_[A-Za-z0-9_.]+)?\.dll$',
                '^clrgc\.dll$',
                '^hostfxr\.dll$',
                '^hostpolicy\.dll$',
                '^System\.dll$',
                '^System\..+\.dll$',
                '^WindowsBase\.dll$',
                '^Microsoft\.CSharp\.dll$',
                '^Microsoft\.VisualBasic(\..+)?\.dll$',
                '^Microsoft\.Win32\..+\.dll$',
                '^Microsoft\.DiaSymReader\.Native\.[^.]+\.dll$',
                '^netstandard\.dll$',
                '^mscorlib\.dll$',
                '^Microsoft\.WindowsAppRuntime(\..+)?\.dll$',
                '^WindowsAppRuntime\.DeploymentExtensions\.OneCore\.dll$',
                '^WindowsAppSdk\..+\.dll$',
                '^Microsoft\.Windows\.ApplicationModel\..+\.dll$',
                '^Microsoft\.Internal\.FrameworkUdk\.dll$',
                '^Microsoft\.ML\.OnnxRuntime\.dll$',
                '^CoreMessagingXP\.dll$',
                '^dcompi\.dll$',
                '^dwmcorei\.dll$',
                '^DwmSceneI\.dll$',
                '^marshal\.dll$',
                '^wuceffectsi\.dll$',
                '^Microsoft\.UI(\..+)?\.(dll|pri)$',
                '^Microsoft\.ui\.xaml\.dll\.mui$',
                '^Microsoft\.UI\.Xaml\.Phone\.dll\.mui$',
                '^Microsoft\.WinUI\.dll$',
                '^Microsoft\.Web\.WebView2\..+\.dll$',
                '^WebView2Loader\.dll$',
                '^Microsoft\.Graphics\..+\.dll$',
                '^Microsoft\.InputStateManager\.dll$',
                '^Microsoft\.DirectManipulation\.dll$',
                '^DWriteCore\.dll$',
                '^WinUIEdit\.dll$',
                '^RestartAgent\.exe$',
                '^MRM\.dll$',
                '^PushNotificationsLongRunningTask\..+\.dll$',
                '^ucrtbase\.dll$',
                '^vcruntime140.*\.dll$',
                '^msvcp140.*\.dll$',
                '^concrt140\.dll$'
            )

            $disallowedTest88 = @()
            $allowlistedTest88 = @()
            foreach ($msg in $test88Messages) {
                if ($msg -match '(?i)\bStavefall\.[^\s"'']*\.dll\b') {
                    $disallowedTest88 += $msg
                    continue
                }

                if ($msg -notmatch '^File\s+(?<file>.+?)\s+contains\s+') {
                    $disallowedTest88 += $msg
                    continue
                }
                $flaggedFile = $Matches['file'].Trim()

                if ($flaggedFile -ieq "Stavefall.App.exe") {
                    if ($msg -match '(?i)^File\s+Stavefall\.App\.exe\s+contains\s+a\s+reference\s+to\s+a\s+"Launch Process"\s+related\s+API\s+shell32\.dll!ShellExecuteW\.?$') {
                        $allowlistedTest88 += $msg
                    } else {
                        $disallowedTest88 += $msg
                    }
                    continue
                }

                $isAllowlisted = $false
                foreach ($pattern in $runtimeBinaryAllowlist) {
                    if ($flaggedFile -imatch $pattern) {
                        $isAllowlisted = $true
                        break
                    }
                }
                if ($isAllowlisted) {
                    $allowlistedTest88 += $msg
                } else {
                    $disallowedTest88 += $msg
                }
            }

            if ($disallowedTest88.Count -gt 0) {
                throw "WACK Test 88 (Blocked executables) flagged disallowed/non-allowlisted item(s): $($disallowedTest88 -join ' | '). See $report."
            }
            if ($allowlistedTest88.Count -gt 0) {
                $allowlistedFiles = @(
                    $allowlistedTest88 |
                        ForEach-Object { if ($_ -match '^File\s+(?<file>.+?)\s+contains\s+') { $Matches['file'].Trim() } } |
                        Select-Object -Unique |
                        Sort-Object
                )
                Write-Warning "WACK Test 88 (OPTIONAL=TRUE) reported $($allowlistedTest88.Count) known .NET 10 / CsWinRT / WindowsAppSDK / SkiaSharp / resources.pri runtime false positive(s) across $($allowlistedFiles.Count) file(s) ($($allowlistedFiles -join ', ')), with 0 Stavefall.*.dll hits."
            }
        }
    }
}

Write-Host ""
Write-Host "MSIX bundle: $bundlePath" -ForegroundColor Green
