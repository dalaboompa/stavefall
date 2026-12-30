<#
.SYNOPSIS
    Runs a genuine win-arm64 startup smoke test of Stavefall inside a Windows 11
    ARM64 QEMU VM and writes verified telemetry JSON.

.DESCRIPTION
    The guest smoke agent measures startup via the opt-in BenchmarkHook
    (STAVEFALL_BENCHMARK_STARTUP_EXIT=1). User-facing release archives
    (dist/Stavefall-win-arm64.zip) are built with EnableBenchmarkHook=false and
    therefore ignore STAVEFALL_BENCHMARK_* variables. When -ExePath is not given,
    this script publishes a dedicated win-arm64 smoke build of the same sources
    with -p:EnableBenchmarkHook=true into a temporary directory and verifies that.

    Prerequisites (checked before any build work starts):
      - qemu-system-aarch64.exe on PATH, in %LOCALAPPDATA%\Programs\qemu, or C:\Program Files\qemu
      - VM directory (%STAVEFALL_ARM64_VM_DIR% or %LOCALAPPDATA%\Stavefall\arm64-vm) containing
        win11-arm64.qcow2, vars.qcow2 and edk2-aarch64-code.fd (or QEMU share\edk2-aarch64-code.fd)

.PARAMETER ExePath
    Path to a win-arm64 Stavefall.App.exe built with -p:EnableBenchmarkHook=true.
    When omitted, a smoke build is published automatically.

.PARAMETER TelemetryPath
    Output path for verified telemetry JSON (default: dist/arm64_smoke_telemetry.json).
#>
param(
    [string]$ExePath = "",
    [string]$TelemetryPath = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$cleanupDirs = New-Object System.Collections.Generic.List[string]

function Get-RequiredSdkVersion {
    param([string]$RepoRoot)

    $globalJsonPath = Join-Path $RepoRoot "global.json"
    if (-not (Test-Path $globalJsonPath)) {
        return [version]"10.0.100"
    }

    $globalJson = Get-Content -Raw -Path $globalJsonPath | ConvertFrom-Json
    return [version]$globalJson.sdk.version
}

function Resolve-DotNetForSmokeBuild {
    $required = Get-RequiredSdkVersion -RepoRoot $repoRoot
    $candidates = @()
    $pathDotnet = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pathDotnet) { $candidates += $pathDotnet.Source }
    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) { $candidates += (Join-Path $env:DOTNET_ROOT "dotnet.exe") }
    if (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) { $candidates += (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe") }
    if (-not [string]::IsNullOrWhiteSpace($env:ProgramFiles)) { $candidates += (Join-Path $env:ProgramFiles "dotnet\dotnet.exe") }
    if (-not [string]::IsNullOrWhiteSpace($env:USERPROFILE)) { $candidates += (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe") }

    foreach ($candidate in ($candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique)) {
        $sdks = & $candidate --list-sdks 2>$null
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
            $dotnetDir = Split-Path -Parent $candidate
            $env:DOTNET_ROOT = $dotnetDir
            $env:DOTNET_MULTILEVEL_LOOKUP = "0"
            $env:PATH = "$dotnetDir;$env:PATH"
            return $candidate
        }
    }

    throw "A .NET SDK compatible with global.json ($required) is required to publish the ARM64 smoke build (checked PATH, DOTNET_ROOT, %LOCALAPPDATA%\Microsoft\dotnet, Program Files, %USERPROFILE%\.dotnet). Install it from https://dotnet.microsoft.com/download/dotnet/10.0 or pass -ExePath."
}

function Publish-Arm64SmokeBuild {
    param([string]$OutputDir)

    $dotnetExe = Resolve-DotNetForSmokeBuild
    $appProject = Join-Path $repoRoot "src\Stavefall.App\Stavefall.App.csproj"
    $pubDir = Join-Path $OutputDir "publish"
    Write-Host "[verify-arm64] Publishing WinUI 3 win-arm64 smoke build (EnableBenchmarkHook=true) to '$pubDir'..."
    & $dotnetExe publish $appProject `
        -c Release `
        -r win-arm64 `
        -p:Platform=ARM64 `
        --self-contained true `
        -p:WindowsPackageType=None `
        -p:WindowsAppSDKSelfContained=true `
        -p:PublishSingleFile=false `
        -p:PublishReadyToRun=true `
        -p:PublishReadyToRunComposite=false `
        -p:PublishTrimmed=false `
        -p:EnableBenchmarkHook=true `
        -p:DebugType=none `
        -p:DebugSymbols=false `
        -m:1 `
        --disable-build-servers `
        -o $pubDir | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish of the win-arm64 smoke build failed with exit code $LASTEXITCODE."
    }

    Get-ChildItem -Path $pubDir -Include *.pdb, *.xml -Recurse -File | Remove-Item -Force
    $exe = Join-Path $pubDir "Stavefall.App.exe"
    if (-not (Test-Path $exe)) {
        throw "Smoke build did not produce '$exe'."
    }

    return $exe
}

function Resolve-QemuExecutable {
    $candidates = @()
    $cmd = Get-Command "qemu-system-aarch64.exe" -ErrorAction SilentlyContinue
    if ($cmd) { $candidates += $cmd.Source }
    $cmdNoExt = Get-Command "qemu-system-aarch64" -ErrorAction SilentlyContinue
    if ($cmdNoExt) { $candidates += $cmdNoExt.Source }

    $candidates += @(
        (Join-Path $env:LOCALAPPDATA "Programs\qemu\qemu-system-aarch64.exe"),
        "C:\Program Files\qemu\qemu-system-aarch64.exe"
    )

    foreach ($c in ($candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -Unique)) {
        return $c
    }

    throw "qemu-system-aarch64.exe was not found on PATH, %LOCALAPPDATA%\Programs\qemu, or C:\Program Files\qemu."
}

function Resolve-Arm64VmPaths {
    param([string]$QemuExe)

    $vmDir = if (-not [string]::IsNullOrWhiteSpace($env:STAVEFALL_ARM64_VM_DIR)) {
        $env:STAVEFALL_ARM64_VM_DIR
    } else {
        Join-Path $env:LOCALAPPDATA "Stavefall\arm64-vm"
    }

    if (-not (Test-Path $vmDir)) {
        throw "ARM64 VM directory not found at '$vmDir'."
    }

    $diskPath = Join-Path $vmDir "win11-arm64.qcow2"
    $varsPath = Join-Path $vmDir "vars.qcow2"
    if (-not (Test-Path $diskPath)) { throw "Missing ARM64 VM disk image '$diskPath'." }
    if (-not (Test-Path $varsPath)) { throw "Missing ARM64 VM UEFI vars image '$varsPath'." }

    $qemuDir = Split-Path -Parent $QemuExe
    $fwCandidates = @(
        (Join-Path $vmDir "edk2-aarch64-code.fd"),
        (Join-Path $qemuDir "share\edk2-aarch64-code.fd")
    )
    $fwPath = $fwCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $fwPath) {
        throw "Missing edk2-aarch64-code.fd in '$vmDir' or '$qemuDir\share'."
    }

    $cfgPath = Join-Path $vmDir "vm-config.json"
    $cfg = $null
    if (Test-Path $cfgPath) {
        $cfg = Get-Content -Raw -Path $cfgPath | ConvertFrom-Json
    }

    return [pscustomobject]@{
        VmDir        = $vmDir
        DiskPath     = $diskPath
        VarsPath     = $varsPath
        FirmwarePath = $fwPath
        SnapshotName = if ($cfg -and ($cfg.PSObject.Properties.Name -contains "snapshot_name")) { [string]$cfg.snapshot_name } else { "arm64-ready" }
        Port         = if ($cfg -and $cfg.host_port) { [int]$cfg.host_port } else { 18464 }
        StorageBus   = if ($cfg -and $cfg.storage_bus) { [string]$cfg.storage_bus } else { "virtio-blk" }
        Memory       = if ($cfg -and $cfg.memory) { [string]$cfg.memory } else { "3G" }
        Smp          = if ($cfg -and $cfg.smp) { [int]$cfg.smp } else { 6 }
    }
}

try {
    # Fail fast on missing host prerequisites before doing any build work.
    $qemuExe = Resolve-QemuExecutable
    $vm = Resolve-Arm64VmPaths -QemuExe $qemuExe

    $smokeBuildKind = "provided"
    if ([string]::IsNullOrWhiteSpace($ExePath)) {
        $smokeDir = Join-Path ([System.IO.Path]::GetTempPath()) ("stavefall-arm64-smoke-" + [Guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Force -Path $smokeDir | Out-Null
        $cleanupDirs.Add($smokeDir)
        $ExePath = Publish-Arm64SmokeBuild -OutputDir $smokeDir
        $smokeBuildKind = "EnableBenchmarkHook=true smoke build"
    }

    if (-not (Test-Path $ExePath)) {
        throw "Target ARM64 executable not found at '$ExePath'."
    }
    $ExePath = (Resolve-Path $ExePath).Path

    if ([string]::IsNullOrWhiteSpace($TelemetryPath)) {
        $TelemetryPath = Join-Path $repoRoot "dist\arm64_smoke_telemetry.json"
    }
    $telemetryDir = Split-Path -Parent $TelemetryPath
    if (-not [string]::IsNullOrWhiteSpace($telemetryDir)) {
        New-Item -ItemType Directory -Force -Path $telemetryDir | Out-Null
    }

    $expectedSha256 = (Get-FileHash -Path $ExePath -Algorithm SHA256).Hash.ToUpperInvariant()
    $runId = [Guid]::NewGuid().ToString("N")
    Write-Host "[verify-arm64] Target executable: $ExePath ($smokeBuildKind)"

    $port = $vm.Port
    $listener = [System.Net.HttpListener]::new()
    $listener.Prefixes.Add("http://127.0.0.1:$port/")
    $listener.Start()
    Write-Host "[verify-arm64] Listening on http://127.0.0.1:$port/ (runId=$runId, sha256=$expectedSha256)"

    $qemuProc = $null
    try {
        $driveArg = if ($vm.StorageBus -eq "nvme") {
            @("-drive", "if=none,id=hd0,file=$($vm.DiskPath),format=qcow2", "-device", "nvme,drive=hd0,serial=nvme0")
        } else {
            @("-drive", "if=none,id=hd0,file=$($vm.DiskPath),format=qcow2", "-device", "virtio-blk-pci,drive=hd0")
        }

        $snapshotArgs = if ([string]::IsNullOrWhiteSpace($vm.SnapshotName)) {
            @("-snapshot")
        } else {
            # Note: Do not combine -snapshot with -loadvm on QEMU 9+/11+, because -snapshot
            # wraps each qcow2 in an empty temporary overlay that hides internal snapshots.
            @("-loadvm", "$($vm.SnapshotName)")
        }

        $qemuArgs = @(
            "-M", "virt,virtualization=on,highmem=on",
            "-accel", "tcg,thread=multi",
            "-cpu", "max,pauth-impdef=on",
            "-smp", "$($vm.Smp)",
            "-m", "$($vm.Memory)",
            "-drive", "if=pflash,format=raw,readonly=on,file=$($vm.FirmwarePath)",
            "-drive", "if=pflash,format=qcow2,file=$($vm.VarsPath)"
        ) + $driveArg + @(
            "-device", "ramfb",
            "-device", "qemu-xhci",
            "-device", "usb-kbd",
            "-device", "usb-tablet",
            "-nic", "user,model=virtio-net-pci",
            "-display", "none"
        ) + $snapshotArgs

        $bootDesc = if ([string]::IsNullOrWhiteSpace($vm.SnapshotName)) { "ephemeral cold boot (-snapshot)" } else { "snapshot '$($vm.SnapshotName)'" }
        Write-Host "[verify-arm64] Starting QEMU $bootDesc via $qemuExe"
        $psi = [System.Diagnostics.ProcessStartInfo]::new()
        $psi.FileName = $qemuExe
        foreach ($a in $qemuArgs) { [void]$psi.ArgumentList.Add($a) }
        $psi.WorkingDirectory = $vm.VmDir
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardError = $true
        $psi.RedirectStandardOutput = $true

        $qemuProc = [System.Diagnostics.Process]::Start($psi)
        if ($null -eq $qemuProc) {
            throw "Failed to launch qemu-system-aarch64.exe."
        }

        $pubRoot = Split-Path -Parent $ExePath
        $smokeZipPath = Join-Path ([System.IO.Path]::GetTempPath()) ("stavefall-arm64-smoke-$runId.zip")
        if (Test-Path $smokeZipPath) { Remove-Item -Force $smokeZipPath }
        Compress-Archive -Path (Join-Path $pubRoot "*") -DestinationPath $smokeZipPath -CompressionLevel NoCompression
        $zipBytes = [System.IO.File]::ReadAllBytes($smokeZipPath)
        Remove-Item -Force $smokeZipPath -ErrorAction SilentlyContinue

        $jobPayload = ([pscustomobject]@{
            run_id     = $runId
            exe_sha256 = $expectedSha256
            zip_url    = "http://10.0.2.2:$port/Stavefall-win-arm64-smoke.zip"
            exe_url    = "http://10.0.2.2:$port/Stavefall.App.exe"
        } | ConvertTo-Json -Compress)

        $receivedTelemetry = $null
        $exeBytes = [System.IO.File]::ReadAllBytes($ExePath)
        $timeoutSeconds = if ([string]::IsNullOrWhiteSpace($vm.SnapshotName)) { 720 } else { 240 }
        $deadline = [DateTime]::UtcNow.AddSeconds($timeoutSeconds)

        while ([DateTime]::UtcNow -lt $deadline) {
            if ($qemuProc.HasExited) {
                $stderr = $qemuProc.StandardError.ReadToEnd()
                $stdout = $qemuProc.StandardOutput.ReadToEnd()
                throw "QEMU exited prematurely with code $($qemuProc.ExitCode).`nSTDOUT: $stdout`nSTDERR: $stderr"
            }

            $contextTask = $listener.GetContextAsync()
            while (-not $contextTask.Wait(250)) {
                if ([DateTime]::UtcNow -ge $deadline -or $qemuProc.HasExited) {
                    break
                }
            }

            if (-not $contextTask.IsCompletedSuccessfully) {
                continue
            }

            $ctx = $contextTask.Result
            $req = $ctx.Request
            $resp = $ctx.Response

            try {
                $path = $req.Url.AbsolutePath
                if ($req.HttpMethod -eq "GET" -and $path -eq "/job") {
                    $bytes = [System.Text.Encoding]::UTF8.GetBytes($jobPayload)
                    $resp.StatusCode = 200
                    $resp.ContentType = "application/json"
                    $resp.ContentLength64 = $bytes.Length
                    $resp.OutputStream.Write($bytes, 0, $bytes.Length)
                    $resp.OutputStream.Close()
                    Write-Host "[verify-arm64] Served /job to ARM64 guest."
                }
                elseif ($req.HttpMethod -eq "GET" -and $path -eq "/Stavefall-win-arm64-smoke.zip") {
                    $resp.StatusCode = 200
                    $resp.ContentType = "application/zip"
                    $resp.ContentLength64 = $zipBytes.Length
                    $resp.OutputStream.Write($zipBytes, 0, $zipBytes.Length)
                    $resp.OutputStream.Close()
                    Write-Host "[verify-arm64] Streamed Stavefall-win-arm64-smoke.zip ($($zipBytes.Length) bytes) to ARM64 guest."
                }
                elseif ($req.HttpMethod -eq "GET" -and $path -eq "/Stavefall.App.exe") {
                    $resp.StatusCode = 200
                    $resp.ContentType = "application/octet-stream"
                    $resp.ContentLength64 = $exeBytes.Length
                    $resp.OutputStream.Write($exeBytes, 0, $exeBytes.Length)
                    $resp.OutputStream.Close()
                    Write-Host "[verify-arm64] Streamed Stavefall.App.exe ($($exeBytes.Length) bytes) to ARM64 guest."
                }
                elseif ($req.HttpMethod -eq "POST" -and $path -eq "/log") {
                    $reader = [System.IO.StreamReader]::new($req.InputStream, [System.Text.Encoding]::UTF8)
                    $msg = $reader.ReadToEnd()
                    Write-Host "[$((Get-Date).ToString('HH:mm:ss'))] [guest-agent] $msg"
                    $resp.StatusCode = 200
                    $resp.OutputStream.Close()
                }
                elseif ($req.HttpMethod -eq "POST" -and $path -eq "/telemetry") {
                    $reader = [System.IO.StreamReader]::new($req.InputStream, [System.Text.Encoding]::UTF8)
                    $body = $reader.ReadToEnd()
                    $parsed = $body | ConvertFrom-Json
                    if ($parsed.run_id -and $parsed.run_id -ne $runId) {
                        $resp.StatusCode = 409
                        $resp.OutputStream.Close()
                        Write-Host "[verify-arm64] Ignored stale telemetry for run_id=$($parsed.run_id)."
                        continue
                    }

                    $receivedTelemetry = $parsed
                    $okBytes = [System.Text.Encoding]::UTF8.GetBytes('{"status":"ok"}')
                    $resp.StatusCode = 200
                    $resp.ContentType = "application/json"
                    $resp.ContentLength64 = $okBytes.Length
                    $resp.OutputStream.Write($okBytes, 0, $okBytes.Length)
                    $resp.OutputStream.Close()
                    Write-Host "[verify-arm64] Received telemetry from ARM64 guest."
                    break
                }
                else {
                    $resp.StatusCode = 404
                    $resp.OutputStream.Close()
                }
            } catch {
                try { $resp.StatusCode = 500; $resp.OutputStream.Close() } catch {}
                throw
            }
        }

        if ($null -eq $receivedTelemetry) {
            throw "Timed out waiting for ARM64 guest smoke telemetry within ${timeoutSeconds}s."
        }

        if ([int]$receivedTelemetry.exit_code -ne 0) {
            throw "ARM64 guest execution failed with exit_code=$($receivedTelemetry.exit_code). Detail: $($receivedTelemetry.error)"
        }

        $guestSha = ([string]$receivedTelemetry.exe_sha256).ToUpperInvariant()
        if ($guestSha -ne $expectedSha256) {
            throw "SHA256 mismatch: host='$expectedSha256' guest='$guestSha'."
        }

        $ff = [double]$receivedTelemetry.first_frame_ms
        if ($ff -le 0.0 -or [double]::IsNaN($ff) -or [double]::IsInfinity($ff)) {
            throw "Invalid first_frame_ms=$ff in ARM64 guest telemetry."
        }

        $osArch = [string]$receivedTelemetry.os_architecture
        $procArch = [string]$receivedTelemetry.process_architecture
        if ($osArch -notmatch 'arm64' -or $procArch -notmatch 'arm64') {
            throw "Guest telemetry did not confirm ARM64 execution (os_architecture='$osArch', process_architecture='$procArch')."
        }

        $jsonOut = $receivedTelemetry | ConvertTo-Json -Depth 6
        [System.IO.File]::WriteAllText($TelemetryPath, $jsonOut, [System.Text.UTF8Encoding]::new($false))
        Write-Host "[verify-arm64] Verified and wrote telemetry to '$TelemetryPath' (first_frame_ms=$ff, os_architecture=$osArch, process_architecture=$procArch)."
    } finally {
        if ($null -ne $qemuProc -and -not $qemuProc.HasExited) {
            try { $qemuProc.Kill($true) } catch {}
            try { $qemuProc.WaitForExit(5000) | Out-Null } catch {}
        }
        try { $listener.Stop(); $listener.Close() } catch {}
    }
} finally {
    foreach ($dir in $cleanupDirs) {
        if (Test-Path $dir) {
            Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue
        }
    }
}
