#Requires -Version 5.1
<#
.SYNOPSIS
    Canonical Stavefall build, quality-gate, test and packaging script.

.DESCRIPTION
    Runs the same gates as CI (.github/workflows/ci.yml):
      1. Resolves a .NET 10 SDK compatible with global.json (PATH first, then
         %LOCALAPPDATA%\Microsoft\dotnet, Program Files, %USERPROFILE%\.dotnet).
      2. Restores Stavefall.sln (locked mode when packages.lock.json files exist).
      3. Verifies project.assets.json native-asset/RID hygiene (Verify-ProjectAssets).
      4. Verifies formatting with `dotnet format --verify-no-changes`.
      5. Builds Stavefall.sln in Release (TreatWarningsAsErrors, AnalysisMode=Recommended).
      6. Runs Stavefall.Core.Tests.
      7. Publishes self-contained single-file win-x64 / win-arm64 release zips into
         dist/ (BenchmarkHook is NOT compiled into user-facing release binaries).
      8. Runs Stavefall.E2E.Tests (ARM64-VM tests are excluded automatically when
         no ARM64 host / QEMU is available, unless -IncludeArm64VmTests is given).
      9. Optionally (-VerifyArm64) runs scripts/verify-arm64.ps1 inside an ARM64 VM.

.PARAMETER SkipPublish
    Build and test without producing dist/*.zip (E2E packaging tests that need fresh
    release archives are excluded automatically).

.PARAMETER SkipTests
    Skip both Stavefall.Core.Tests and Stavefall.E2E.Tests.

.PARAMETER SkipE2E
    Skip Stavefall.E2E.Tests only.

.PARAMETER SkipFormat
    Skip the `dotnet format --verify-no-changes` gate (not recommended).

.PARAMETER IncludePerformanceTests
    Make tests in the PerformanceTarget category (wall-clock timing and throughput
    budgets) part of the blocking gates. By default they run after the blocking
    suites and a miss is reported as a warning, because their result depends on
    the machine's load rather than on the code alone.

.PARAMETER SkipPerformanceTests
    Do not run the PerformanceTarget tests at all.

.PARAMETER IncludeArm64VmTests
    Always run E2E tests in the Arm64Vm category even when QEMU is not detected.

.PARAMETER VerifyArm64
    After publishing, run scripts/verify-arm64.ps1 (requires QEMU + a prepared
    Windows 11 ARM64 VM image; see docs/DEVELOPER_GUIDE.md).

.PARAMETER EnableBenchmarkHook
    Opt-in switch that compiles BenchmarkHook (-p:EnableBenchmarkHook=true) into
    published binaries for benchmark or ARM64 smoke verification. Defaults to
    $false so user-facing dist/Stavefall-win-*.zip archives contain zero
    BenchmarkHook code and ignore STAVEFALL_BENCHMARK_* environment variables.

.EXAMPLE
    .\build.ps1
.EXAMPLE
    .\build.ps1 -SkipPublish
#>
param(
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

# Trait used by Stavefall.E2E.Tests for tests that need an ARM64 host or QEMU VM.
$Arm64VmTestCategory = "Arm64Vm"
# Trait used by Stavefall.E2E.Tests for tests that need freshly published dist/*.zip archives.
$PublishedArtifactsTestCategory = "PublishedArtifacts"
# Trait for wall-clock timing and throughput budgets; non-blocking unless -IncludePerformanceTests.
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

    # 1. dotnet on PATH (preferred when it carries a compatible SDK)
    $pathDotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pathDotnet) { $candidates.Add($pathDotnet.Source) }

    # 2. Explicit DOTNET_ROOT
    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) {
        $candidates.Add((Join-Path $env:DOTNET_ROOT "dotnet.exe"))
    }

    # 3. User-local installs (dotnet-install.ps1 / Visual Studio user installs)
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
                # global.json rollForward=latestFeature: same major.minor, >= requested patch/feature band.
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
    throw @"
A .NET SDK compatible with global.json ($required, rollForward=latestFeature) was not found.
Checked:
$checkedText

To fix, install the .NET 10 SDK and re-run build.ps1:
  - winget install Microsoft.DotNet.SDK.10
  - or download from https://dotnet.microsoft.com/download/dotnet/10.0
  - or install per-user: https://dot.net/v1/dotnet-install.ps1 -Channel 10.0 (installs to %LOCALAPPDATA%\Microsoft\dotnet)
  - or set DOTNET_ROOT to a folder containing dotnet.exe with SDK $($required.Major).$($required.Minor).$($required.Build)+.
"@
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
    $libNames = $appAssets.libraries.PSObject.Properties.Name
    $forbidden = $libNames | Where-Object { $_ -match '^Melanchall\.DryWetMidi\.Native(/|$)' -or $_ -match '^Melanchall\.DryWetMidi/' }
    if ($forbidden) {
        throw "Forbidden DryWetMidi native package detected: $($forbidden -join ', ')"
    }

    if (-not ($libNames | Where-Object { $_ -match '^Melanchall\.DryWetMidi\.Nativeless/8\.0\.3$' })) {
        throw "Expected Melanchall.DryWetMidi.Nativeless/8.0.3 in $AppAssetsPath."
    }

    foreach ($rid in @("win-arm64", "win-x64")) {
        $targetKey = "net10.0/$rid"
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
            throw "Expected SkiaSharp/HarfBuzzSharp/ANGLE native assets in '$targetKey', found 0."
        }

        Write-Host "[$targetKey] Verified $($nativePaths.Count) native asset(s):"
        $nativePaths | ForEach-Object { Write-Host "  $_" }
    }

    foreach ($nonNativeAssetPath in @($CoreAssetsPath, $MidiAssetsPath)) {
        $assets = Get-Content -Raw -Path $nonNativeAssetPath | ConvertFrom-Json
        $libs = $assets.libraries.PSObject.Properties.Name
        $forbiddenSub = $libs | Where-Object { $_ -match '^Melanchall\.DryWetMidi\.Native(/|$)' -or $_ -match '^Melanchall\.DryWetMidi/' }
        if ($forbiddenSub) {
            throw "Forbidden DryWetMidi native package detected in ${nonNativeAssetPath}: $($forbiddenSub -join ', ')"
        }

        foreach ($targetProp in $assets.targets.PSObject.Properties) {
            foreach ($pkgProp in $targetProp.Value.PSObject.Properties) {
                if ($pkgProp.Value.PSObject.Properties['native'] -and $pkgProp.Value.native -and $pkgProp.Value.native.PSObject.Properties.Count -gt 0) {
                    throw "Unexpected native asset in ${nonNativeAssetPath} ($($targetProp.Name)): $($pkgProp.Name)"
                }
            }
        }

        Write-Host "[$nonNativeAssetPath] Verified 0 native assets and Melanchall.DryWetMidi.Nativeless only."
    }
}

function Assert-NoBenchmarkHook {
    param(
        [Parameter(Mandatory)][string]$AssemblyPath,
        [Parameter(Mandatory)][string]$Rid
    )

    if (-not (Test-Path $AssemblyPath)) {
        throw "[$Rid] Cannot verify release hygiene: intermediate assembly '$AssemblyPath' not found."
    }

    $bytes = [System.IO.File]::ReadAllBytes($AssemblyPath)
    $latin1 = [System.Text.Encoding]::GetEncoding(28591).GetString($bytes)
    $utf16 = [System.Text.Encoding]::Unicode.GetString($bytes)
    $utf16Shifted = if ($bytes.Length -gt 1) { [System.Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) } else { "" }

    # Metadata type names are UTF-8 (ASCII); user strings (env var names) are UTF-16.
    if ($latin1.Contains("BenchmarkHook")) {
        throw "[$Rid] Release hygiene violation: type 'BenchmarkHook' is compiled into '$AssemblyPath'. User-facing releases must be built with EnableBenchmarkHook=false."
    }
    if ($utf16.Contains("STAVEFALL_BENCHMARK_") -or $utf16Shifted.Contains("STAVEFALL_BENCHMARK_")) {
        throw "[$Rid] Release hygiene violation: STAVEFALL_BENCHMARK_* environment hooks are compiled into '$AssemblyPath'."
    }

    Write-Host "[$Rid] Verified release assembly contains no BenchmarkHook code or STAVEFALL_BENCHMARK_* hooks."
}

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

function Test-Arm64VmAvailable {
    if (Test-IsArm64Host) {
        return $true
    }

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
    if (-not $qemuExe) {
        return $false
    }

    $vmDir = if (-not [string]::IsNullOrWhiteSpace($env:STAVEFALL_ARM64_VM_DIR)) {
        $env:STAVEFALL_ARM64_VM_DIR
    } elseif (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        Join-Path $env:LOCALAPPDATA "Stavefall\arm64-vm"
    } else {
        $null
    }

    try {
        if (-not $vmDir) {
            return $false
        }

        $diskPath = Join-Path $vmDir "win11-arm64.qcow2"
        $varsPath = Join-Path $vmDir "vars.qcow2"
        if (-not (Test-Path $diskPath -ErrorAction SilentlyContinue) -or -not (Test-Path $varsPath -ErrorAction SilentlyContinue)) {
            return $false
        }

        $snapshotName = "arm64-ready"
        $cfgPath = Join-Path $vmDir "vm-config.json"
        if (Test-Path $cfgPath -ErrorAction SilentlyContinue) {
            $cfg = Get-Content -Raw -Path $cfgPath | ConvertFrom-Json
            if ($null -ne $cfg -and $cfg.PSObject.Properties['snapshot_name'] -and -not [string]::IsNullOrWhiteSpace([string]$cfg.snapshot_name)) {
                $snapshotName = [string]$cfg.snapshot_name
            }
        }

        $qemuDir = Split-Path -Parent $qemuExe
        $qemuImg = Join-Path $qemuDir "qemu-img.exe"
        if (-not (Test-Path $qemuImg)) {
            $imgCmd = Get-Command "qemu-img" -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($imgCmd) { $qemuImg = $imgCmd.Source } else { return $false }
        }

        $snapPattern = "(?m)^\s*\d+\s+" + [regex]::Escape($snapshotName) + "(?:\s|$)"
        foreach ($imgPath in @($diskPath, $varsPath)) {
            $snapOut = (& $qemuImg snapshot -l $imgPath 2>$null | Out-String)
            if ($LASTEXITCODE -ne 0 -or $snapOut -notmatch $snapPattern) {
                return $false
            }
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
    $hasArm64Telemetry = -not [string]::IsNullOrWhiteSpace($RepoRoot) -and (Test-Path (Join-Path $RepoRoot "dist\arm64_smoke_telemetry.json"))
    if (-not $IncludeArm64VmTests -and -not $VerifyArm64 -and -not $hasArm64Telemetry -and -not (Test-Arm64VmAvailable)) {
        Write-Warning "No ARM64 host, QEMU ARM64 VM, or dist\arm64_smoke_telemetry.json detected: excluding E2E tests with Category=$Arm64VmTestCategory (T3_R5_04). Install QEMU + the ARM64 VM image (see docs/DEVELOPER_GUIDE.md), pass -VerifyArm64, or pass -IncludeArm64VmTests to run them."
        $clauses.Add("Category!=$Arm64VmTestCategory")
    }

    if (-not $PublishedArtifactsAvailable) {
        Write-Warning "-SkipPublish specified: excluding E2E tests with Category=$PublishedArtifactsTestCategory (they validate freshly published dist/*.zip archives)."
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

    # --- Restore -------------------------------------------------------------
    $restoreArgs = @("restore", "Stavefall.sln", "-m:1", "--disable-build-servers")
    $projectFiles = @(Get-ChildItem -Path (Join-Path $repoRoot "src"), (Join-Path $repoRoot "tests"), (Join-Path $repoRoot "benchmarks") -Recurse -Filter "*.csproj" -File -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' })
    $allProjectsHaveLockFiles = ($projectFiles.Count -gt 0) -and
        ((@($projectFiles | Where-Object { -not (Test-Path (Join-Path $_.DirectoryName "packages.lock.json")) })).Count -eq 0)
    if ($allProjectsHaveLockFiles) {
        $restoreArgs += "--locked-mode"
    }
    Invoke-DotNet -Description "Restoring Stavefall.sln$(if ($allProjectsHaveLockFiles) { ' (locked mode)' })" -Arguments $restoreArgs

    Write-Host ""
    Write-Host "=== Verifying project.assets.json (win-x64 & win-arm64) ===" -ForegroundColor Cyan
    Verify-ProjectAssets

    # --- Static quality gates ----------------------------------------------------
    if (-not $SkipFormat) {
        Invoke-DotNet -Description "Verifying formatting (dotnet format --verify-no-changes)" -Arguments @(
            "format", "Stavefall.sln", "--verify-no-changes", "--no-restore", "--verbosity", "minimal")
    }

    Invoke-DotNet -Description "Building Stavefall.sln (Release, warnings as errors, AnalysisMode=Recommended)" -Arguments @(
        "build", "Stavefall.sln", "-c", "Release", "--no-restore", "-m:1", "--disable-build-servers",
        "-p:TreatWarningsAsErrors=true", "-p:AnalysisMode=Recommended", "-p:EnforceCodeStyleInBuild=true")

    # --- Unit tests --------------------------------------------------------------
    if (-not $SkipTests) {
        $coreArgs = @(
            "test", "tests/Stavefall.Core.Tests/Stavefall.Core.Tests.csproj", "-c", "Release", "--no-build",
            "-m:1", "--disable-build-servers", "--verbosity", "normal")
        if (-not [string]::IsNullOrWhiteSpace($BlockingPerformanceFilter)) {
            $coreArgs += @("--filter", $BlockingPerformanceFilter)
        }

        Invoke-DotNet -Description "Running Stavefall.Core.Tests (Release)" -Arguments $coreArgs
    }

    # --- Publish user-facing release archives ----------------------------------
    if (-not $SkipPublish) {
        $distDir = Join-Path $repoRoot "dist"
        New-Item -ItemType Directory -Force -Path $distDir | Out-Null

        $maxSizeBytes = 83886080L # 80 MB (80 * 1024 * 1024)

        foreach ($rid in @("win-x64", "win-arm64")) {
            $pubDir = Join-Path $distDir "publish-$rid"
            if (Test-Path $pubDir) { Remove-Item -Recurse -Force $pubDir }

            try {
                $benchmarkHookValue = if ($EnableBenchmarkHook) { "true" } else { "false" }
                $benchmarkHookLabel = if ($EnableBenchmarkHook) { "BenchmarkHook ENABLED (verification only)" } else { "BenchmarkHook disabled" }
                if ($EnableBenchmarkHook) {
                    Write-Warning "[$rid] -EnableBenchmarkHook was specified: this publish output is for benchmark/smoke verification ONLY, not end-user distribution."
                }

                Invoke-DotNet -Description "Publishing $rid (self-contained single-file, $benchmarkHookLabel)" -Arguments @(
                    "publish", "src/Stavefall.App/Stavefall.App.csproj",
                    "-c", "Release",
                    "-r", $rid,
                    "--self-contained", "true",
                    "-p:PublishSingleFile=true",
                    "-p:IncludeNativeLibrariesForSelfExtract=true",
                    "-p:EnableCompressionInSingleFile=true",
                    "-p:PublishReadyToRun=true",
                    "-p:PublishReadyToRunComposite=false",
                    "-p:PublishTrimmed=false",
                    "-p:EnableBenchmarkHook=$benchmarkHookValue",
                    "-p:DebugType=none",
                    "-p:DebugSymbols=false",
                    "-p:AllowedReferenceRelatedFileExtensions=none",
                    "-m:1",
                    "--disable-build-servers",
                    "-o", $pubDir)

                if (-not $EnableBenchmarkHook) {
                    Assert-NoBenchmarkHook -Rid $rid -AssemblyPath (Join-Path $repoRoot "src/Stavefall.App/obj/Release/net10.0/$rid/Stavefall.App.dll")
                }

                # Remove any stray debug or XML documentation files from staging before archiving
                Get-ChildItem -Path $pubDir -Include *.pdb, *.xml -Recurse -File | Remove-Item -Force

                $exePath = Join-Path $pubDir "Stavefall.App.exe"
                if (-not (Test-Path $exePath)) {
                    throw "Expected published executable not found at '$exePath'."
                }

                $exeInfo = Get-Item $exePath
                $exeSizeBytes = $exeInfo.Length
                $exeSizeMB = [math]::Round($exeSizeBytes / 1MB, 2)
                Write-Host "[$rid] Stavefall.App.exe: $exeSizeBytes bytes ($exeSizeMB MB), FileVersion=$($exeInfo.VersionInfo.FileVersion), ProductVersion=$($exeInfo.VersionInfo.ProductVersion)"
                if ($exeSizeBytes -ge $maxSizeBytes) {
                    throw "Published executable '$exePath' is $exeSizeBytes bytes ($exeSizeMB MB), exceeding the 80 MB ($maxSizeBytes bytes) limit."
                }
                if ($exeInfo.VersionInfo.FileVersion -eq "0.0.0.0" -or [string]::IsNullOrWhiteSpace($exeInfo.VersionInfo.FileVersion)) {
                    throw "Published executable '$exePath' has no file version metadata (expected Directory.Build.props <FileVersion>)."
                }

                $zipPath = Join-Path $distDir "Stavefall-$rid.zip"
                if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
                Compress-Archive -Path (Join-Path $pubDir "*") -DestinationPath $zipPath

                $zipSizeBytes = (Get-Item $zipPath).Length
                $zipSizeMB = [math]::Round($zipSizeBytes / 1MB, 2)
                Write-Host "[$rid] Stavefall-$rid.zip: $zipSizeBytes bytes ($zipSizeMB MB)"
                if ($zipSizeBytes -ge $maxSizeBytes) {
                    throw "Published archive '$zipPath' is $zipSizeBytes bytes ($zipSizeMB MB), exceeding the 80 MB ($maxSizeBytes bytes) limit."
                }

                $hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash
                Write-Host "[$rid] SHA256: $hash"
            } finally {
                if (Test-Path $pubDir) {
                    Remove-Item -Recurse -Force $pubDir
                }
            }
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
            "test", "tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj", "-c", "Release", "--no-build",
            "-m:1", "--disable-build-servers", "--verbosity", "normal")
        $filter = Get-E2ETestFilter -PublishedArtifactsAvailable (-not $SkipPublish) -RepoRoot $repoRoot
        if (-not [string]::IsNullOrWhiteSpace($filter)) {
            $e2eArgs += @("--filter", $filter)
        }

        Invoke-DotNet -Description "Running Stavefall.E2E.Tests (Release)" -Arguments $e2eArgs
    }

    # --- Performance targets (non-blocking by default) ---------------------------
    if (-not $SkipTests -and -not $IncludePerformanceTests -and -not $SkipPerformanceTests) {
        $missedTargets = New-Object System.Collections.Generic.List[string]
        foreach ($project in @("tests/Stavefall.Core.Tests/Stavefall.Core.Tests.csproj", "tests/Stavefall.E2E.Tests/Stavefall.E2E.Tests.csproj")) {
            if ($SkipE2E -and $project -like "*E2E*") { continue }
            Write-Host ""
            Write-Host "=== Performance targets: $project (non-blocking) ===" -ForegroundColor Cyan
            $perfFilter = "Category=$PerformanceTestCategory&Category!=$Arm64VmTestCategory"
            if ($SkipPublish) { $perfFilter += "&Category!=$PublishedArtifactsTestCategory" }
            & $script:dotnet test $project -c Release --no-build -m:1 --disable-build-servers --verbosity normal --filter $perfFilter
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
