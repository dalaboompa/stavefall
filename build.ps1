#Requires -Version 5.1
<#
.SYNOPSIS
    Canonical Stavefall build, quality-gate, test and packaging script (WinUI 3 / Fluent 2).

.DESCRIPTION
    Runs the same gates as CI (.github/workflows/ci.yml):
      1. Resolves a .NET 10 SDK compatible with global.json.
      2. Restores Stavefall.sln (locked mode when packages.lock.json files exist).
      3. Verifies project.assets.json native-asset/RID hygiene (Verify-ProjectAssets).
      4. Verifies formatting with `dotnet format --verify-no-changes`.
      5. Builds Stavefall.sln in Release (TreatWarningsAsErrors, AnalysisMode=Recommended).
      6. Runs Stavefall.Core.Tests and Stavefall.App.Tests.
      7. Publishes self-contained WinUI 3 folder-in-zip win-x64 / win-arm64 release zips into
         dist/ (BenchmarkHook is NOT compiled into user-facing release binaries).
      8. Runs Stavefall.E2E.Tests (ARM64-VM tests are excluded automatically when
         no ARM64 host / QEMU is available, unless -IncludeArm64VmTests is given).
      9. Optionally (-VerifyArm64) runs scripts/verify-arm64.ps1 inside an ARM64 VM.
#>
param(
    [switch]$SkipRestore,
    [switch]$SkipBuild,
    [switch]$SkipPublish,
    [switch]$SkipTests,
    [switch]$SkipE2E,
    [switch]$SkipFormat,
    [switch]$IncludeArm64VmTests,
    [switch]$IncludePerformanceTests,
    [switch]$SkipPerformanceTests,
    [switch]$VerifyArm64,
    [switch]$EnableBenchmarkHook
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version 3.0

$Arm64VmTestCategory = "Arm64Vm"
$PublishedArtifactsTestCategory = "PublishedArtifacts"
$PerformanceTestCategory = "PerformanceTarget"
$BlockingPerformanceFilter = if ($IncludePerformanceTests) { "" } else { "Category!=$PerformanceTestCategory" }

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
    $candidates = New-Object System.Collections.Generic.List[string]

    $pathDotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pathDotnet) { $candidates.Add($pathDotnet.Source) }

    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
        $candidates.Add((Join-Path $env:DOTNET_ROOT "dotnet.exe"))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $candidates.Add((Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) {
        $candidates.Add((Join-Path $env:ProgramFiles "dotnet\dotnet.exe"))
    }
    if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) {
        $candidates.Add((Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"))
    }

    $checked = New-Object System.Collections.Generic.List[string]
    foreach ($candidate in ($candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique)) {
        $sdkLines = & $candidate --list-sdks 2>$null
        if ($LASTEXITCODE -ne 0) {
            $checked.Add("$candidate (failed to list SDKs)")
            continue
        }

        $compatible = @()
        foreach ($line in @($sdkLines)) {
            if ($line -match '^(\d+)\.(\d+)\.(\d+)') {
                $v = [version]"$($Matches[1]).$($Matches[2]).$($Matches[3])"
                if ($v.Major -eq $required.Major -and $v.Minor -eq $required.Minor -and $v.Build -ge $required.Build) {
                    $compatible += $v
                }
            }
        }

        if ($compatible.Count -gt 0) {
            $best = $compatible | Sort-Object -Descending | Select-Object -First 1
            $dotnetDir = Split-Path -Parent $candidate
            $env:DOTNET_ROOT = $dotnetDir
            $env:DOTNET_MULTILEVEL_LOOKUP = "0"
            $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
            $env:DOTNET_NOLOGO = "1"
            $env:PATH = "$dotnetDir;$env:PATH"
            Write-Host "Using .NET SDK $best via: $candidate"
            return $candidate
        }

        $found = (@($sdkLines) | ForEach-Object { ($_ -split ' ')[0] }) -join ', '
        if ([string]::IsNullOrWhiteSpace($found)) { $found = "none" }
        $checked.Add("$candidate (SDKs: $found)")
    }

    $checkedText = if ($checked.Count -gt 0) { ($checked | ForEach-Object { "  - $_" }) -join [Environment]::NewLine } else { "  - (no dotnet executables found)" }
    throw "A .NET SDK compatible with global.json ($required) was not found. Checked:`n$checkedText"
}

function Invoke-DotNet {
    param(
        [Parameter(Mandatory)][string]$Description,
        [Parameter(Mandatory)][string[]]$Arguments
    )

    Write-Host ""
    Write-Host "=== $Description ===" -ForegroundColor Cyan
    Write-Host "dotnet $($Arguments -join ' ')"
    & $script:dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

function Verify-ProjectAssets {
    param(
        [string]$AppAssetsPath = "src/Stavefall.App/obj/project.assets.json",
        [string]$CoreAssetsPath = "src/Stavefall.Core/obj/project.assets.json",
        [string]$MidiAssetsPath = "src/Stavefall.Midi/obj/project.assets.json"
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
        throw "Forbidden legacy/test package detected: $($forbidden -join ', ')"
    }

    if (-not ($libNames | Where-Object { $_ -match '^Microsoft\.WindowsAppSDK/' })) {
        throw "Expected Microsoft.WindowsAppSDK in $AppAssetsPath."
    }
    if (-not ($libNames | Where-Object { $_ -match '^SkiaSharp\.Views\.WinUI/' })) {
        throw "Expected SkiaSharp.Views.WinUI in $AppAssetsPath."
    }

    foreach ($rid in @("win-arm64", "win-x64")) {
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

function Assert-NoBenchmarkHook {
    param(
        [Parameter(Mandatory)][string]$AssemblyPath,
        [Parameter(Mandatory)][string]$Rid
    )

    if (-not (Test-Path $AssemblyPath)) {
        throw "[$Rid] Cannot verify release hygiene: assembly '$AssemblyPath' not found."
    }

    $bytes = [System.IO.File]::ReadAllBytes($AssemblyPath)
    $latin1 = [System.Text.Encoding]::GetEncoding(28591).GetString($bytes)
    $utf16 = [System.Text.Encoding]::Unicode.GetString($bytes)
    $utf16Shifted = if ($bytes.Length -gt 1) { [System.Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) } else { "" }

    if ($latin1.Contains("BenchmarkHook")) {
        throw "[$Rid] Release hygiene violation: type 'BenchmarkHook' is compiled into '$AssemblyPath'."
    }
    if ($utf16.Contains("STAVEFALL_BENCHMARK_") -or $utf16Shifted.Contains("STAVEFALL_BENCHMARK_")) {
        throw "[$Rid] Release hygiene violation: STAVEFALL_BENCHMARK_* environment hooks are compiled into '$AssemblyPath'."
    }

    Write-Host "[$Rid] Verified release assembly contains no BenchmarkHook code or STAVEFALL_BENCHMARK_* hooks."
}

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

function Test-Arm64VmAvailable {
    if (Test-IsArm64Host) { return $true }

    $qemuCandidates = @()
    $cmdExe = Get-Command "qemu-system-aarch64.exe" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmdExe) { $qemuCandidates += $cmdExe.Source }
    $cmd = Get-Command "qemu-system-aarch64" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { $qemuCandidates += $cmd.Source }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $qemuCandidates += (Join-Path $env:LOCALAPPDATA "Programs\qemu\qemu-system-aarch64.exe")
    }
    $qemuCandidates += "C:\Program Files\qemu\qemu-system-aarch64.exe"
    $qemuExe = $qemuCandidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
    if (-not $qemuExe) { return $false }

    $vmDir = if (-not [string]::IsNullOrWhiteSpace($env:STAVEFALL_ARM64_VM_DIR)) {
        $env:STAVEFALL_ARM64_VM_DIR
    } elseif (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        Join-Path $env:LOCALAPPDATA "Stavefall\arm64-vm"
    } else {
        $null
    }

    try {
        if (-not $vmDir) { return $false }
        $diskPath = Join-Path $vmDir "win11-arm64.qcow2"
        $varsPath = Join-Path $vmDir "vars.qcow2"
        if (-not (Test-Path $diskPath -ErrorAction SilentlyContinue) -or -not (Test-Path $varsPath -ErrorAction SilentlyContinue)) {
            return $false
        }
        return $true
    } catch {
        return $false
    }
}

function Get-E2ETestFilter {
    param(
        [bool]$PublishedArtifactsAvailable,
        [string]$RepoRoot
    )

    $clauses = New-Object System.Collections.Generic.List[string]
    $clauses.Add("Category!=StoreScreenshots")
    $clauses.Add("Category!=LocalizedStoreShowcase")
    $hasArm64Telemetry = -not [string]::IsNullOrWhiteSpace($RepoRoot) -and (Test-Path (Join-Path $RepoRoot "dist\arm64_smoke_telemetry.json"))
    if (-not $IncludeArm64VmTests -and -not $VerifyArm64 -and -not $hasArm64Telemetry -and -not (Test-Arm64VmAvailable)) {
        Write-Warning "No ARM64 host, QEMU ARM64 VM, or dist\arm64_smoke_telemetry.json detected: excluding Category=$Arm64VmTestCategory."
        $clauses.Add("Category!=$Arm64VmTestCategory")
    }

    if (-not $PublishedArtifactsAvailable) {
        Write-Warning "-SkipPublish specified: excluding Category=$PublishedArtifactsTestCategory."
        $clauses.Add("Category!=$PublishedArtifactsTestCategory")
    }

    if (-not [string]::IsNullOrWhiteSpace($BlockingPerformanceFilter)) {
        $clauses.Add($BlockingPerformanceFilter)
    }

    return ($clauses -join "&")
}

$repoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
Push-Location $repoRoot
try {
    $script:dotnet = Resolve-DotNet10 -RepoRoot $repoRoot
    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    $hostPlatform = if (Test-IsArm64Host) { "ARM64" } else { "x64" }

    # --- Restore -------------------------------------------------------------
    if (-not $SkipRestore) {
        $restoreArgs = @("restore", "Stavefall.sln", "-m:1", "--disable-build-servers")
        $projectFiles = @(Get-ChildItem -Path (Join-Path $repoRoot "src"), (Join-Path $repoRoot "tests"), (Join-Path $repoRoot "benchmarks") -Recurse -Filter "*.csproj" -File -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' })
        $allProjectsHaveLockFiles = ($projectFiles.Count -gt 0) -and
            ((@($projectFiles | Where-Object { -not (Test-Path (Join-Path $_.DirectoryName "packages.lock.json")) })).Count -eq 0)
        if ($allProjectsHaveLockFiles) {
            $restoreArgs += "--locked-mode"
        }
        Invoke-DotNet -Description "Restoring Stavefall.sln$(if ($allProjectsHaveLockFiles) { ' (locked mode)' })" -Arguments $restoreArgs
    }

    Write-Host ""
    Write-Host "=== Verifying project.assets.json (win-x64 & win-arm64) ===" -ForegroundColor Cyan
    Verify-ProjectAssets

    # --- Static quality gates ----------------------------------------------------
    if (-not $SkipFormat) {
        Invoke-DotNet -Description "Verifying formatting (dotnet format --verify-no-changes)" -Arguments @(
            "format", "Stavefall.sln", "--verify-no-changes", "--no-restore", "--verbosity", "minimal")
    }

    if (-not $SkipBuild) {
        $buildArgs = @(
            "build", "Stavefall.sln", "-c", "Release", "-p:Platform=$hostPlatform", "--no-restore", "-m:1", "--disable-build-servers",
            "-p:TreatWarningsAsErrors=true", "-p:AnalysisMode=Recommended", "-p:EnforceCodeStyleInBuild=true")
        if ($env:CI -eq "true") {
            $buildArgs += "-p:ContinuousIntegrationBuild=true"
        }
        Invoke-DotNet -Description "Building Stavefall.sln (Release|$hostPlatform, warnings as errors, AnalysisMode=Recommended)" -Arguments $buildArgs
    }

    # --- Unit tests --------------------------------------------------------------
    if (-not $SkipTests) {
        $coreArgs = @(
            "test", "tests/Stavefall.Core.Tests/Stavefall.Core.Tests.csproj", "-c", "Release", "--no-build",
            "-m:1", "--disable-build-servers", "--verbosity", "normal")
        if (-not [string]::IsNullOrWhiteSpace($BlockingPerformanceFilter)) {
            $coreArgs += @("--filter", $BlockingPerformanceFilter)
        }
        Invoke-DotNet -Description "Running Stavefall.Core.Tests (Release)" -Arguments $coreArgs

        $appTestArgs = @(
            "test", "tests/Stavefall.App.Tests/Stavefall.App.Tests.csproj", "-c", "Release", "-p:Platform=$hostPlatform", "--no-build",
            "-m:1", "--disable-build-servers", "--verbosity", "normal")
        if (-not [string]::IsNullOrWhiteSpace($BlockingPerformanceFilter)) {
            $appTestArgs += @("--filter", $BlockingPerformanceFilter)
        }
        Invoke-DotNet -Description "Running Stavefall.App.Tests (Release|$hostPlatform)" -Arguments $appTestArgs
    }

    # --- Publish user-facing release archives ----------------------------------
    if (-not $SkipPublish) {
        $distDir = Join-Path $repoRoot "dist"
        New-Item -ItemType Directory -Force -Path $distDir | Out-Null

        $maxSizeBytes = 157286400L # 150 MiB (WinUI 3 + Windows App SDK + SkiaSharp + .NET 10 R2R self-contained folder zip)
        $sha256Lines = New-Object System.Collections.Generic.List[string]

        foreach ($rid in @("win-x64", "win-arm64")) {
            $archPlatform = if ($rid -eq "win-arm64") { "ARM64" } else { "x64" }
            $pubDir = Join-Path $distDir "publish-$rid"
            if (Test-Path $pubDir) { Remove-Item -Recurse -Force $pubDir }

            try {
                $benchmarkHookValue = if ($EnableBenchmarkHook) { "true" } else { "false" }
                $benchmarkHookLabel = if ($EnableBenchmarkHook) { "BenchmarkHook ENABLED (verification only)" } else { "BenchmarkHook disabled" }
                if ($EnableBenchmarkHook) {
                    Write-Warning "[$rid] -EnableBenchmarkHook was specified: this publish output is for verification ONLY."
                }

                Invoke-DotNet -Description "Publishing $rid (WinUI 3 self-contained folder, $benchmarkHookLabel)" -Arguments @(
                    "publish", "src/Stavefall.App/Stavefall.App.csproj",
                    "-c", "Release",
                    "-r", $rid,
                    "-p:Platform=$archPlatform",
                    "--self-contained", "true",
                    "-p:WindowsPackageType=None",
                    "-p:WindowsAppSDKSelfContained=true",
                    "-p:PublishSingleFile=false",
                    "-p:PublishReadyToRun=true",
                    "-p:PublishReadyToRunComposite=false",
                    "-p:PublishTrimmed=false",
                    "-p:EnableBenchmarkHook=$benchmarkHookValue",
                    "-p:ContinuousIntegrationBuild=true",
                    "-p:DebugType=none",
                    "-p:DebugSymbols=false",
                    "-m:1",
                    "--disable-build-servers",
                    "-o", $pubDir)

                if (-not $EnableBenchmarkHook) {
                    Assert-NoBenchmarkHook -Rid $rid -AssemblyPath (Join-Path $pubDir "Stavefall.App.dll")
                }

                $dryWetMidiFiles = @(Get-ChildItem -Path $pubDir -Recurse -File -Filter "*DryWetMidi*")
                if ($dryWetMidiFiles.Count -gt 0) {
                    throw "[$rid] Release hygiene violation: DryWetMidi runtime binaries found in '$pubDir': $($dryWetMidiFiles.Name -join ', ')"
                }
                $depsJsonPath = Join-Path $pubDir "Stavefall.App.deps.json"
                if (-not (Test-Path $depsJsonPath)) {
                    throw "[$rid] Missing Stavefall.App.deps.json in '$pubDir'."
                }
                $depsRaw = Get-Content -Raw -Path $depsJsonPath
                if ($depsRaw -match 'Melanchall\.DryWetMidi') {
                    throw "[$rid] Release hygiene violation: Melanchall.DryWetMidi found in '$depsJsonPath'."
                }

                # Strip large native/managed debug symbols and XML docs before archiving
                Get-ChildItem -Path $pubDir -Include *.pdb, *.xml -Recurse -File | Remove-Item -Force

                # Strip leftover Windows App SDK .winmd metadata files not referenced in Stavefall.App.deps.json
                $depsJson = $depsRaw | ConvertFrom-Json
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
                foreach ($winmdFile in @(Get-ChildItem -Path $pubDir -Filter "*.winmd" -Recurse -File)) {
                    if (-not $referencedWinmds.Contains($winmdFile.Name)) {
                        Remove-Item -Force $winmdFile.FullName
                        $removedWinmds += $winmdFile.Name
                    }
                }
                Write-Host "[$rid] Stripped $($removedWinmds.Count) unreferenced .winmd file(s) from portable payload."

                foreach ($required in @("Stavefall.App.exe", "Stavefall.App.dll", "resources.pri", "THIRD_PARTY_NOTICES.md", "LICENSE.txt", "Assets\Fonts\Bravura.otf")) {
                    $reqPath = Join-Path $pubDir $required
                    if (-not (Test-Path $reqPath)) {
                        throw "[$rid] Required WinUI 3 published asset missing: '$reqPath'."
                    }
                }

                $exeInfo = Get-Item (Join-Path $pubDir "Stavefall.App.exe")
                Write-Host "[$rid] Stavefall.App.exe: FileVersion=$($exeInfo.VersionInfo.FileVersion), ProductVersion=$($exeInfo.VersionInfo.ProductVersion)"
                if ($exeInfo.VersionInfo.FileVersion -eq "0.0.0.0" -or [string]::IsNullOrWhiteSpace($exeInfo.VersionInfo.FileVersion)) {
                    throw "Published executable has no file version metadata."
                }

                $zipPath = Join-Path $distDir "Stavefall-$rid.zip"
                if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
                Compress-Archive -Path (Join-Path $pubDir "*") -DestinationPath $zipPath

                $zipSizeBytes = (Get-Item $zipPath).Length
                $zipSizeMB = [math]::Round($zipSizeBytes / 1MB, 2)
                Write-Host "[$rid] Stavefall-$rid.zip: $zipSizeBytes bytes ($zipSizeMB MiB)"
                if ($zipSizeBytes -ge $maxSizeBytes) {
                    throw "Published archive '$zipPath' is $zipSizeBytes bytes ($zipSizeMB MiB), exceeding the 150 MiB ($maxSizeBytes bytes) limit."
                }

                $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
                Write-Host "[$rid] SHA256: $hash"
                $sha256Lines.Add("$hash  Stavefall-$rid.zip")
            } finally {
                if (Test-Path $pubDir) {
                    Remove-Item -Recurse -Force $pubDir
                }
            }
        }

        if ($sha256Lines.Count -gt 0) {
            $shaSumsPath = Join-Path $distDir "SHA256SUMS.txt"
            [System.IO.File]::WriteAllLines($shaSumsPath, [string[]]$sha256Lines, (New-Object System.Text.UTF8Encoding($false)))
            Write-Host "Wrote checksums to: $shaSumsPath"
        }
    }

    # --- ARM64 VM runtime verification (optional) -------------------------------
    if ($VerifyArm64) {
        $verifyScript = Join-Path $repoRoot "scripts\verify-arm64.ps1"
        if (-not (Test-Path $verifyScript)) {
            throw "Missing ARM64 verification script '$verifyScript'."
        }

        Write-Host ""
        Write-Host "=== Verifying win-arm64 execution inside ARM64 VM ===" -ForegroundColor Cyan
        & $verifyScript -TelemetryPath (Join-Path $repoRoot "dist\arm64_smoke_telemetry.json")
        if (-not $?) {
            throw "verify-arm64.ps1 failed."
        }
    }

    # --- End-to-end tests --------------------------------------------------------
    if (-not $SkipTests -and -not $SkipE2E) {
        $e2eArgs = @(
            "test", "tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj", "-c", "Release", "-p:Platform=$hostPlatform", "--no-build",
            "-m:1", "--disable-build-servers", "--verbosity", "normal")
        $filter = Get-E2ETestFilter -PublishedArtifactsAvailable (-not $SkipPublish) -RepoRoot $repoRoot
        if (-not [string]::IsNullOrWhiteSpace($filter)) {
            $e2eArgs += @("--filter", $filter)
        }

        Invoke-DotNet -Description "Running Stavefall.E2E.Tests (Release|$hostPlatform)" -Arguments $e2eArgs
    }

    # --- Performance targets (non-blocking by default) ---------------------------
    if (-not $SkipTests -and -not $IncludePerformanceTests -and -not $SkipPerformanceTests) {
        $missedTargets = New-Object System.Collections.Generic.List[string]
        foreach ($project in @("tests/Stavefall.Core.Tests/Stavefall.Core.Tests.csproj", "tests/Stavefall.App.Tests/Stavefall.App.Tests.csproj", "tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj")) {
            if ($SkipE2E -and $project -like "*E2E*") { continue }
            Write-Host ""
            Write-Host "=== Performance targets: $project (non-blocking) ===" -ForegroundColor Cyan
            $perfFilter = "Category=$PerformanceTestCategory"
            $hasArm64Telemetry = Test-Path (Join-Path $repoRoot "dist\arm64_smoke_telemetry.json")
            if (-not $IncludeArm64VmTests -and -not $VerifyArm64 -and -not $hasArm64Telemetry -and -not (Test-Arm64VmAvailable)) {
                $perfFilter += "&Category!=$Arm64VmTestCategory"
            }
            if ($SkipPublish) { $perfFilter += "&Category!=$PublishedArtifactsTestCategory" }
            $perfArgs = @("test", $project, "-c", "Release")
            if ($project -notlike "*Core.Tests*") { $perfArgs += "-p:Platform=$hostPlatform" }
            $perfArgs += @("--no-build", "-m:1", "--disable-build-servers", "--verbosity", "normal", "--filter", $perfFilter)
            & $script:dotnet @perfArgs
            if ($LASTEXITCODE -ne 0) { $missedTargets.Add($project) }
        }

        if ($missedTargets.Count -gt 0) {
            Write-Warning "Performance targets missed in: $($missedTargets -join ', '). Re-run on an idle machine, or pass -IncludePerformanceTests to make them blocking."
        }
    }

    $stopwatch.Stop()
    Write-Host ""
    Write-Host "build.ps1 completed successfully in $([math]::Round($stopwatch.Elapsed.TotalSeconds, 1)) s." -ForegroundColor Green
} finally {
    Pop-Location
}
