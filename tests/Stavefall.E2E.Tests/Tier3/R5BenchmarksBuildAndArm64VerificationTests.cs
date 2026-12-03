using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier3;

[Collection("MemoryAndPackagingSerial")]
public sealed class R5BenchmarksBuildAndArm64VerificationTests
{
    [Fact]
    [Trait("Category", "PerformanceTarget")]
    public void T3_R5_01_P3_4_BenchmarksHarness_BuildsAndCoversLiveLoopPlaybackResizeJitterMulticoreAndColdFirstFrameCompare()
    {
        using var sandbox = new IsolatedTempDir("t3_r5_01_bench");
        string repoRoot = E2ERepoPaths.RepoRoot;
        string dotnetExe = ResolveDotNetExe();
        string benchCsproj = Path.Combine(repoRoot, "benchmarks", "Stavefall.Benchmarks", "Stavefall.Benchmarks.csproj");
        Assert.True(File.Exists(benchCsproj), $"Missing benchmarks project '{benchCsproj}'.");

        string benchNoRestore = File.Exists(Path.Combine(repoRoot, "benchmarks", "Stavefall.Benchmarks", "obj", "project.assets.json"))
            ? "--no-restore "
            : string.Empty;
        (int buildExit, string buildOut) = RunProcess(
            dotnetExe,
            $"build \"{benchCsproj}\" -c Debug {benchNoRestore}-p:NuGetAudit=false -m:1 --disable-build-servers",
            repoRoot,
            timeoutMs: 120_000);
        Assert.True(buildExit == 0, $"Stavefall.Benchmarks build failed (exit {buildExit}):\n{buildOut}");
        Assert.Contains("0 Warning(s)", buildOut, StringComparison.Ordinal);
        Assert.Contains("0 Error(s)", buildOut, StringComparison.Ordinal);

        string benchDll = Path.Combine(
            repoRoot,
            "benchmarks",
            "Stavefall.Benchmarks",
            "bin",
            "Debug",
            "net10.0",
            "Stavefall.Benchmarks.dll");
        Assert.True(File.Exists(benchDll), $"Expected built benchmark assembly '{benchDll}'.");

        (int helpExit, string helpOut) = RunProcess(
            dotnetExe,
            $"\"{benchDll}\" --help",
            repoRoot,
            timeoutMs: 30_000);
        Assert.True(helpExit == 0, $"Stavefall.Benchmarks --help failed (exit {helpExit}):\n{helpOut}");
        Assert.Contains("--compare", helpOut, StringComparison.Ordinal);
        Assert.Contains("--suites", helpOut, StringComparison.Ordinal);

        // Build suite list dynamically from --help so any newly added P3-4 suite names are also exercised.
        var suitesToRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "memory", "midi", "render" };
        Match suitesLineMatch = Regex.Match(helpOut, @"--suites\s+<[^>]+>\s+[^\r\n]*?:\s*([^\r\n]+)", RegexOptions.IgnoreCase);
        if (suitesLineMatch.Success)
        {
            string rawSuitesList = Regex.Replace(suitesLineMatch.Groups[1].Value, @"\([^)]*\)", string.Empty);
            foreach (string rawToken in rawSuitesList.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string token = rawToken.Trim().TrimEnd('.', ';');
                if (!Regex.IsMatch(token, @"^[a-z0-9_-]+$", RegexOptions.IgnoreCase))
                {
                    continue;
                }

                if (!token.Equals("startup", StringComparison.OrdinalIgnoreCase) &&
                    !token.Equals("idle", StringComparison.OrdinalIgnoreCase) &&
                    !token.Equals("packaging", StringComparison.OrdinalIgnoreCase) &&
                    !token.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    suitesToRun.Add(token);
                }
            }
        }

        // Build an isolated benchmark-hooked Stavefall.App into the sandbox so production dist/ remains hook-free.
        string appCsproj = Path.Combine(repoRoot, "src", "Stavefall.App", "Stavefall.App.csproj");
        string hookedAppDir = sandbox.GetPath("hooked-app");
        Directory.CreateDirectory(hookedAppDir);
        string appNoRestore = File.Exists(Path.Combine(repoRoot, "src", "Stavefall.App", "obj", "project.assets.json"))
            ? "--no-restore "
            : string.Empty;
        (int hookedBuildExit, string hookedBuildOut) = RunProcess(
            dotnetExe,
            $"build \"{appCsproj}\" -c Debug {appNoRestore}-p:EnableBenchmarkHook=true -p:NuGetAudit=false -o \"{hookedAppDir}\" -m:1 --disable-build-servers",
            repoRoot,
            timeoutMs: 120_000);
        Assert.True(hookedBuildExit == 0, $"Benchmark-hooked Stavefall.App build failed (exit {hookedBuildExit}):\n{hookedBuildOut}");

        string exePath = Path.Combine(hookedAppDir, "Stavefall.App.exe");
        Assert.True(File.Exists(exePath), $"Expected benchmark-hooked executable '{exePath}'.");
        string baseJson = sandbox.GetPath("bench_base.json");
        string baseMd = sandbox.GetPath("bench_base.md");
        string curJson = sandbox.GetPath("bench_cur.json");
        string curMd = sandbox.GetPath("bench_cur.md");

        string suitesArg = string.Join(',', suitesToRun);
        (int baseExit, string baseOut) = RunProcess(
            dotnetExe,
            $"\"{benchDll}\" --suites {suitesArg} --exe \"{exePath}\" --output-json \"{baseJson}\" --output-md \"{baseMd}\"",
            repoRoot,
            timeoutMs: 180_000);
        Assert.True(baseExit == 0, $"Stavefall.Benchmarks baseline run failed (exit {baseExit}):\n{baseOut}");
        Assert.True(File.Exists(baseJson), $"Missing benchmark JSON '{baseJson}'.");

        (int cmpExit, string cmpOut) = RunProcess(
            dotnetExe,
            $"\"{benchDll}\" --suites {suitesArg} --exe \"{exePath}\" --compare \"{baseJson}\" --output-json \"{curJson}\" --output-md \"{curMd}\"",
            repoRoot,
            timeoutMs: 180_000);
        Assert.True(cmpExit == 0, $"Stavefall.Benchmarks --compare run failed (exit {cmpExit}):\n{cmpOut}");
        Assert.True(File.Exists(curJson), $"Missing comparison JSON '{curJson}'.");
        Assert.True(File.Exists(curMd), $"Missing comparison Markdown '{curMd}'.");

        string curJsonText = File.ReadAllText(curJson);
        string curMdText = File.ReadAllText(curMd);
        string combinedBenchOutput = $"{helpOut}\n{curJsonText}\n{curMdText}";

        // Verify all 5 P3-4 benchmark dimensions are covered in the harness report/output.
        Assert.True(
            ContainsAny(combinedBenchOutput, "live_loop", "live loop", "live_ui_loop", "liveloop"),
            "P3-4 gap: Stavefall.Benchmarks must cover live UI loop allocs/FPS.");
        Assert.True(
            ContainsAny(combinedBenchOutput, "live_playback", "active_playback", "live playback", "playback_ws"),
            "P3-4 gap: Stavefall.Benchmarks must cover live playback WorkingSet & CPU.");
        Assert.True(
            ContainsAny(combinedBenchOutput, "resize_thrash", "resize thrash", "resizethrash"),
            "P3-4 gap: Stavefall.Benchmarks must cover 1px resize thrash.");
        Assert.True(
            ContainsAny(combinedBenchOutput, "output_jitter", "wake_latency", "wake_and_output", "jitter"),
            "P3-4 gap: Stavefall.Benchmarks must cover E2E wake & output jitter.");
        Assert.True(
            ContainsAny(combinedBenchOutput, "multicore", "mc1", "mc_1", "batch_import", "parallel_parse"),
            "P3-4 gap: Stavefall.Benchmarks must cover multicore throughput (MC-1..MC-5).");

        // Verify --compare Markdown render comparison section explicitly includes Cold 1st Frame comparison columns.
        Match renderSectionMatch = Regex.Match(
            curMdText,
            @"##\s*\d+\.\s*Engine.*?(\r?\n##\s|\z)",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.True(renderSectionMatch.Success, "Missing Engine & SkiaSharp Frame Timing section in comparison Markdown.");
        string renderSection = renderSectionMatch.Value;
        Assert.True(
            renderSection.Contains("Cold 1st Frame", StringComparison.OrdinalIgnoreCase),
            $"P3-4 gap: Comparison Markdown Engine section omitted 'Cold 1st Frame' columns:\n{renderSection}");
    }

    [Fact]
    [Trait("Category", "PublishedArtifacts")]
    public void T3_R5_02_R5_1_BuildScriptAssetsFreshnessAndFullNoticesParity_Verified()
    {
        string repoRoot = E2ERepoPaths.RepoRoot;
        string appCsprojPath = Path.Combine(repoRoot, "src", "Stavefall.App", "Stavefall.App.csproj");
        string slnPath = Path.Combine(repoRoot, "Stavefall.sln");
        string buildPs1Path = Path.Combine(repoRoot, "build.ps1");
        string noticesPath = E2ERepoPaths.GetRepoRootFilePath("THIRD_PARTY_NOTICES.md");

        // 1. Project & solution configuration checks.
        XDocument appCsproj = XDocument.Load(appCsprojPath);
        string? rids = appCsproj.Descendants().FirstOrDefault(e => e.Name.LocalName == "RuntimeIdentifiers")?.Value;
        string? r2r = appCsproj.Descendants().FirstOrDefault(e => e.Name.LocalName == "PublishReadyToRun")?.Value;
        string? r2rComposite = appCsproj.Descendants().FirstOrDefault(e => e.Name.LocalName == "PublishReadyToRunComposite")?.Value;

        Assert.Equal("win-x64;win-arm64", rids?.Trim());
        Assert.Equal("true", r2r?.Trim(), ignoreCase: true);
        Assert.Equal("false", r2rComposite?.Trim(), ignoreCase: true);

        string[] appRefs = appCsproj.Descendants()
            .Where(e => e.Name.LocalName is "ProjectReference" or "PackageReference")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToArray();
        Assert.DoesNotContain(appRefs, r => r.Contains("Stavefall.Benchmarks", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(appRefs, r => r.Contains("xunit", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Stavefall.Benchmarks", File.ReadAllText(slnPath), StringComparison.Ordinal);

        // 2. Strictly 3 non-copyrighted sample MIDIs.
        PackagingProbe.VerifySamplesDirectoryHygiene(E2ERepoPaths.SamplesDirectory);

        // 3. Exact package+version table verification in THIRD_PARTY_NOTICES.md + Benchmarks license audit.
        string noticesText = File.ReadAllText(noticesPath);
        foreach (string projectName in new[] { "Stavefall.App", "Stavefall.Core", "Stavefall.Midi" })
        {
            string assetsPath = Path.Combine(repoRoot, "src", projectName, "obj", "project.assets.json");
            foreach (ProjectAssetPackage pkg in PackagingProbe.GetProjectAssetsPackages(assetsPath))
            {
                Assert.True(
                    Regex.IsMatch(
                        noticesText,
                        $@"^\|\s*`{Regex.Escape(pkg.Id)}`\s*\|\s*{Regex.Escape(pkg.Version)}\s*\|",
                        RegexOptions.Multiline | RegexOptions.IgnoreCase),
                    $"THIRD_PARTY_NOTICES.md is missing exact row for {pkg.Id} {pkg.Version}.");
            }
        }

        string benchAssetsPath = Path.Combine(repoRoot, "benchmarks", "Stavefall.Benchmarks", "obj", "project.assets.json");
        if (File.Exists(benchAssetsPath))
        {
            foreach (ProjectAssetPackage pkg in PackagingProbe.GetProjectAssetsPackages(benchAssetsPath))
            {
                var license = PackagingProbe.InspectLocalNuSpecLicense(pkg.Id, pkg.Version);
                Assert.True(
                    license.FoundNuSpec && license.IsPermissive,
                    $"Benchmark package {pkg.Id}/{pkg.Version} license '{license.LicenseExpression}' is not verified permissive.");
            }
        }

        // 4. Verify build.ps1 script rules and execute its Verify-ProjectAssets gate without recursive E2E test execution.
        string buildPs1Text = File.ReadAllText(buildPs1Path);
        Assert.Contains("83886080", buildPs1Text, StringComparison.Ordinal);
        Assert.Contains("win-x64", buildPs1Text, StringComparison.Ordinal);
        Assert.Contains("win-arm64", buildPs1Text, StringComparison.Ordinal);
        Assert.Contains("PublishReadyToRun=true", buildPs1Text, StringComparison.Ordinal);
        Assert.Contains("PublishReadyToRunComposite=false", buildPs1Text, StringComparison.Ordinal);

        using var psSandbox = new IsolatedTempDir("t3_r5_02_ps");
        string escapedRepoRoot = repoRoot.Replace("'", "''");
        string astRunnerPath = psSandbox.WriteText(
            "run_verify_assets.ps1",
            $$"""
            $ErrorActionPreference = 'Stop'
            Push-Location '{{escapedRepoRoot}}'
            try {
                $buildScriptPath = Join-Path $PWD 'build.ps1'
                $tokens = $null
                $errors = $null
                $ast = [System.Management.Automation.Language.Parser]::ParseFile($buildScriptPath, [ref]$tokens, [ref]$errors)
                if ($errors -and $errors.Count -gt 0) {
                    throw "Failed to parse build.ps1: $($errors[0].Message)"
                }

                $verifyFnAst = $ast.FindAll({
                    param($node)
                    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
                    $node.Name -eq 'Verify-ProjectAssets'
                }, $true) | Select-Object -First 1

                if ($null -eq $verifyFnAst) {
                    Write-Output 'VERIFY_PROJECT_ASSETS_ABSENT'
                    exit 0
                }

                Invoke-Expression $verifyFnAst.Extent.Text
                Verify-ProjectAssets
            } finally {
                Pop-Location
            }
            """);

        (int psExit, string psOut) = RunProcess(
            "pwsh",
            $"-NoProfile -ExecutionPolicy Bypass -File \"{astRunnerPath}\"",
            repoRoot,
            timeoutMs: 30_000);
        Assert.True(psExit == 0, $"build.ps1 Verify-ProjectAssets failed (exit {psExit}):\n{psOut}");
        if (psOut.Contains("VERIFY_PROJECT_ASSETS_ABSENT", StringComparison.Ordinal))
        {
            VerifyProjectAssetsFallback(repoRoot);
        }

        // 5. Verify dist/Stavefall-win-x64.zip & dist/Stavefall-win-arm64.zip exist, < 80 MiB, and are FRESH relative to src/.
        DateTime latestSrcUtc = GetLatestSourceWriteUtc(Path.Combine(repoRoot, "src"));
        foreach (string rid in new[] { "win-x64", "win-arm64" })
        {
            string zipPath = Path.Combine(repoRoot, "dist", $"Stavefall-{rid}.zip");
            Assert.True(File.Exists(zipPath), $"Missing published archive '{zipPath}'.");
            var zipInfo = new FileInfo(zipPath);
            Assert.True(zipInfo.Length < PackagingProbe.MaxSingleFileBytes, $"'{zipPath}' exceeds 80 MiB ({zipInfo.Length} bytes).");
            Assert.True(
                zipInfo.LastWriteTimeUtc >= latestSrcUtc,
                $"Stale published archive '{zipPath}' (LastWriteUtc={zipInfo.LastWriteTimeUtc:O}) predates latest src/ change ({latestSrcUtc:O}). Run build.ps1 to republish.");
        }
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T3_R5_03_R5_2_WinArm64Bundle_DepsRidExclusivityAndSingleFileParity()
    {
        string repoRoot = E2ERepoPaths.RepoRoot;
        string arm64Zip = Path.Combine(repoRoot, "dist", "Stavefall-win-arm64.zip");
        Assert.True(File.Exists(arm64Zip), $"Missing '{arm64Zip}'.");

        DateTime latestSrcUtc = GetLatestSourceWriteUtc(Path.Combine(repoRoot, "src"));
        DateTime zipUtc = File.GetLastWriteTimeUtc(arm64Zip);
        Assert.True(
            zipUtc >= latestSrcUtc,
            $"Stale win-arm64 archive '{arm64Zip}' ({zipUtc:O}) predates latest src/ change ({latestSrcUtc:O}).");

        PublishedArchiveInspection arm64 = PackagingProbe.InspectPublishedArchive(arm64Zip);
        Assert.True(arm64.ZipSizeBytes < PackagingProbe.MaxSingleFileBytes);
        Assert.True(arm64.ExeSizeBytes < PackagingProbe.MaxSingleFileBytes);
        Assert.Equal(Machine.Arm64, arm64.HostMachine);
        Assert.Equal(Subsystem.WindowsGui, arm64.HostSubsystem);
        Assert.False(arm64.HostHasCorHeader);
        Assert.Equal(6, arm64.BundleMajorVersion);
        Assert.Equal(1, arm64.ZipFileEntryCount);
        Assert.Empty(arm64.LooseUnexpectedEntries);
        Assert.Empty(arm64.BenchmarkPackagesInDeps);

        Assert.Equal(3, arm64.KeyManagedAssemblies.Count);
        Assert.All(arm64.KeyManagedAssemblies, asm =>
        {
            Assert.Equal(Machine.Arm64, asm.Machine);
            Assert.True(asm.IsReadyToRun, $"Missing R2R in win-arm64 '{asm.RelativePath}'.");
        });

        Assert.Equal(3, arm64.NativeBinaries.Count);
        Assert.All(arm64.NativeBinaries, native => Assert.Equal(Machine.Arm64, native.Machine));

        // Verify zero win-x64 / win-x86 runtimeTargets anywhere inside the embedded win-arm64 deps.json.
        foreach ((string pkgName, IReadOnlyList<string> rids) in arm64.DepsRuntimeTargetsByPackage)
        {
            Assert.DoesNotContain(rids, r => r.Equals("win-x64", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(rids, r => r.Equals("win-x86", StringComparison.OrdinalIgnoreCase));
        }

        bool hasArm64Targets = arm64.DepsRuntimeTargetsByPackage.Values
            .SelectMany(r => r)
            .Any(r => r.Equals("win-arm64", StringComparison.OrdinalIgnoreCase));
        Assert.True(hasArm64Targets, "Embedded Stavefall.App.deps.json in win-arm64 bundle must contain win-arm64 runtimeTargets.");
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    [Trait("Category", "Arm64Vm")]
    public void T3_R5_04_R5_2_WinArm64_EmulatorOrVmRuntimeSmokeVerification()
    {
        using var sandbox = new IsolatedTempDir("t3_r5_04_arm64");
        string repoRoot = E2ERepoPaths.RepoRoot;
        string arm64Zip = Path.Combine(repoRoot, "dist", "Stavefall-win-arm64.zip");
        Assert.True(File.Exists(arm64Zip), $"Missing '{arm64Zip}'.");

        PublishedArchiveInspection inspection = PackagingProbe.InspectPublishedArchive(arm64Zip);
        Assert.Equal(Machine.Arm64, inspection.HostMachine);

        string extractedExe = PackagingProbe.ExtractExeFromZip(arm64Zip, sandbox.GetPath("arm64-app"));

        if (RuntimeInformation.OSArchitecture == Architecture.Arm64)
        {
            string dataDir = sandbox.GetPath("data");
            Directory.CreateDirectory(dataDir);

            // Production dist/Stavefall-win-arm64.zip is hook-free: verify genuine GUI startup and clean close.
            using LiveProcessSession session = LiveProcessProbe.Launch(extractedExe, dataDir, readinessTimeoutMs: 30_000);
            Assert.True(session.StartupMs > 0.0 && double.IsFinite(session.StartupMs), $"Invalid startupMs={session.StartupMs}.");
            (bool cleanClose, int exitCode) = session.CloseCleanly();
            Assert.True(cleanClose, "win-arm64 Stavefall.App.exe did not close cleanly on WM_CLOSE.");
            Assert.Equal(0, exitCode);
            return;
        }

        // On x64 host: verify ARM64 emulator / VM tooling is installed AND verify genuine ARM64 runtime smoke execution.
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string localQemuExe = Path.Combine(localAppData, "Programs", "qemu", "qemu-system-aarch64.exe");
        bool hasQemuSystemAarch64 =
            FindExecutableOnPath("qemu-system-aarch64.exe") is not null ||
            FindExecutableOnPath("qemu-system-aarch64") is not null ||
            File.Exists(localQemuExe) ||
            File.Exists(@"C:\Program Files\qemu\qemu-system-aarch64.exe");

        string hyperVVirtualHardDisks = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDocuments),
            "Hyper-V",
            "Virtual Hard Disks");
        string defaultArm64VmDir = Path.Combine(localAppData, "Stavefall", "arm64-vm");
        string? envArm64VmDir = Environment.GetEnvironmentVariable("STAVEFALL_ARM64_VM_DIR");
        var vmSearchDirs = new List<string>
        {
            repoRoot,
            Path.Combine(repoRoot, "dist"),
            Path.Combine(repoRoot, "benchmarks"),
            hyperVVirtualHardDisks,
            defaultArm64VmDir
        };
        if (!string.IsNullOrWhiteSpace(envArm64VmDir))
        {
            vmSearchDirs.Add(envArm64VmDir);
        }

        bool hasArm64VmImage = FindAnyFileMatching(
            [.. vmSearchDirs],
            ["*arm64*.vhdx", "*arm64*.qcow2", "*arm64*.img"]);

        Assert.True(
            hasQemuSystemAarch64 || hasArm64VmImage,
            "R5-2 requirement not met: neither qemu-system-aarch64 nor an ARM64 VM image was found on this x64 host.");

        DateTime arm64ZipUtc = File.GetLastWriteTimeUtc(arm64Zip);

        // Check for an automated ARM64 smoke runner script or ARM64 runtime smoke telemetry artifact.
        string[] telemetryCandidates =
        [
            Path.Combine(repoRoot, "dist", "arm64_smoke_telemetry.json"),
            Path.Combine(repoRoot, "benchmarks", "arm64_smoke_telemetry.json"),
            Path.Combine(repoRoot, "artifacts", "arm64_smoke_telemetry.json")
        ];
        string? telemetryFile = telemetryCandidates.FirstOrDefault(File.Exists);

        string[] runnerCandidates =
        [
            Path.Combine(repoRoot, "scripts", "verify-arm64.ps1"),
            Path.Combine(repoRoot, "benchmarks", "verify-arm64.ps1")
        ];
        string? runnerScript = runnerCandidates.FirstOrDefault(File.Exists);
        string buildPs1Path = Path.Combine(repoRoot, "build.ps1");
        bool hasBuildPs1VerifyArm64 = File.Exists(buildPs1Path) &&
            Regex.IsMatch(File.ReadAllText(buildPs1Path), @"\[switch\]\s*\$VerifyArm64\b", RegexOptions.IgnoreCase);

        if (telemetryFile is null && runnerScript is not null)
        {
            // Omit -ExePath so verify-arm64.ps1 publishes a temporary EnableBenchmarkHook=true win-arm64 smoke binary
            // for the QEMU guest agent while dist/Stavefall-win-arm64.zip stays hook-free.
            string outTelemetry = sandbox.GetPath("arm64_smoke_telemetry.json");
            (int runnerExit, string runnerOut) = RunProcess(
                "pwsh",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{runnerScript}\" -TelemetryPath \"{outTelemetry}\"",
                repoRoot,
                timeoutMs: 300_000);
            Assert.True(runnerExit == 0, $"ARM64 verification runner failed (exit {runnerExit}):\n{runnerOut}");
            telemetryFile = File.Exists(outTelemetry)
                ? outTelemetry
                : telemetryCandidates.FirstOrDefault(File.Exists);
        }
        else if (telemetryFile is null && hasBuildPs1VerifyArm64)
        {
            (int runnerExit, string runnerOut) = RunProcess(
                "pwsh",
                $"-NoProfile -ExecutionPolicy Bypass -File \"{buildPs1Path}\" -SkipPublish -VerifyArm64",
                repoRoot,
                timeoutMs: 240_000);
            Assert.True(runnerExit == 0, $"build.ps1 -VerifyArm64 failed (exit {runnerExit}):\n{runnerOut}");
            telemetryFile = telemetryCandidates.FirstOrDefault(File.Exists);
        }

        Assert.True(
            telemetryFile is not null && File.Exists(telemetryFile),
            "R5-2 requirement not met: missing ARM64 emulator/VM runtime smoke telemetry artifact (dist/arm64_smoke_telemetry.json, benchmarks/arm64_smoke_telemetry.json, or artifacts/arm64_smoke_telemetry.json).");

        AssertArm64SmokeTelemetryValid(telemetryFile!, arm64ZipUtc);
    }

    private static void VerifyProjectAssetsFallback(string repoRoot)
    {
        string appAssetsPath = Path.Combine(repoRoot, "src", "Stavefall.App", "obj", "project.assets.json");
        IReadOnlyList<ProjectAssetPackage> appPackages = PackagingProbe.GetProjectAssetsPackages(appAssetsPath);
        Assert.DoesNotContain(appPackages, p =>
            p.Id.Equals("Melanchall.DryWetMidi", StringComparison.OrdinalIgnoreCase) ||
            p.Id.Equals("Melanchall.DryWetMidi.Native", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(appPackages, p =>
            p.Id.Equals("Melanchall.DryWetMidi.Nativeless", StringComparison.OrdinalIgnoreCase) &&
            p.Version.Equals("8.0.3", StringComparison.OrdinalIgnoreCase));

        string[] nativeRids = appPackages.SelectMany(p => p.NativeRids).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.Contains("win-x64", nativeRids, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("win-arm64", nativeRids, StringComparer.OrdinalIgnoreCase);

        foreach (string nonNativeProject in new[] { "Stavefall.Core", "Stavefall.Midi" })
        {
            string assetsPath = Path.Combine(repoRoot, "src", nonNativeProject, "obj", "project.assets.json");
            IReadOnlyList<ProjectAssetPackage> pkgs = PackagingProbe.GetProjectAssetsPackages(assetsPath);
            Assert.DoesNotContain(pkgs, p =>
                p.Id.Equals("Melanchall.DryWetMidi", StringComparison.OrdinalIgnoreCase) ||
                p.Id.Equals("Melanchall.DryWetMidi.Native", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(pkgs, p => p.HasNativeAssets);
        }
    }

    private static void AssertArm64SmokeTelemetryValid(string telemetryFile, DateTime arm64ZipUtc)
    {
        using JsonDocument smokeDoc = JsonDocument.Parse(File.ReadAllText(telemetryFile));
        JsonElement root = smokeDoc.RootElement;

        Assert.True(
            root.TryGetProperty("first_frame_ms", out JsonElement ffElem) && ffElem.ValueKind == JsonValueKind.Number,
            $"Missing numeric first_frame_ms in ARM64 telemetry '{telemetryFile}'.");
        double arm64FirstFrameMs = ffElem.GetDouble();
        Assert.True(arm64FirstFrameMs > 0.0 && double.IsFinite(arm64FirstFrameMs), $"Invalid ARM64 first_frame_ms={arm64FirstFrameMs}.");

        bool hasZeroExitCode = false;
        if (root.TryGetProperty("exit_code", out JsonElement exitElem))
        {
            int exitCode = exitElem.ValueKind == JsonValueKind.Number ? exitElem.GetInt32() : -1;
            Assert.Equal(0, exitCode);
            hasZeroExitCode = true;
        }

        DateTime telemetryUtc = File.GetLastWriteTimeUtc(telemetryFile);
        Assert.True(
            telemetryUtc >= arm64ZipUtc,
            $"ARM64 telemetry '{telemetryFile}' ({telemetryUtc:O}) predates win-arm64 archive ({arm64ZipUtc:O}).");

        bool hasValidSha = false;
        if (root.TryGetProperty("exe_sha256", out JsonElement shaElem) &&
            shaElem.ValueKind == JsonValueKind.String)
        {
            string? shaValue = shaElem.GetString();
            if (!string.IsNullOrWhiteSpace(shaValue))
            {
                Assert.True(
                    Regex.IsMatch(shaValue, "^[0-9a-fA-F]{64}$"),
                    $"Invalid exe_sha256 '{shaValue}' in ARM64 telemetry '{telemetryFile}'.");
                hasValidSha = true;
            }
        }

        bool isBenchmarkHookStartupExit =
            root.TryGetProperty("mode", out JsonElement modeElem) &&
            modeElem.ValueKind == JsonValueKind.String &&
            string.Equals(modeElem.GetString(), "startup_exit", StringComparison.OrdinalIgnoreCase);

        if (isBenchmarkHookStartupExit)
        {
            if (root.TryGetProperty("init_ms", out JsonElement initElem) && initElem.ValueKind == JsonValueKind.Number)
            {
                double initMs = initElem.GetDouble();
                Assert.True(initMs >= 0.0 && double.IsFinite(initMs), $"Invalid ARM64 init_ms={initMs}.");
            }

            if (root.TryGetProperty("loaded_ms", out JsonElement loadedElem) && loadedElem.ValueKind == JsonValueKind.Number)
            {
                double loadedMs = loadedElem.GetDouble();
                Assert.True(loadedMs >= 0.0 && double.IsFinite(loadedMs), $"Invalid ARM64 loaded_ms={loadedMs}.");
            }
        }

        bool hasExplicitArm64Arch = false;
        foreach (string archField in new[] { "os_architecture", "process_architecture", "architecture", "rid" })
        {
            if (root.TryGetProperty(archField, out JsonElement archElem) &&
                archElem.ValueKind == JsonValueKind.String)
            {
                string? archValue = archElem.GetString();
                if (!string.IsNullOrWhiteSpace(archValue))
                {
                    Assert.Contains("arm64", archValue, StringComparison.OrdinalIgnoreCase);
                    hasExplicitArm64Arch = true;
                }
            }
        }

        Assert.True(
            (hasValidSha && hasExplicitArm64Arch && hasZeroExitCode) ||
            (isBenchmarkHookStartupExit && (hasExplicitArm64Arch || hasValidSha)),
            $"ARM64 telemetry '{telemetryFile}' must prove ARM64 execution of the current win-arm64 binary (either wrapper schema with exe_sha256/arm64/exit_code=0, or BenchmarkHook startup_exit schema paired with exe_sha256 or arm64 architecture metadata).");
    }

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (string needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static DateTime GetLatestSourceWriteUtc(string srcDirectory)
    {
        string[] extensions = [".cs", ".axaml", ".csproj", ".otf", ".manifest"];
        DateTime maxUtc = DateTime.MinValue;

        foreach (string file in Directory.EnumerateFiles(srcDirectory, "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string ext = Path.GetExtension(file);
            if (!extensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            DateTime writeUtc = File.GetLastWriteTimeUtc(file);
            if (writeUtc > maxUtc)
            {
                maxUtc = writeUtc;
            }
        }

        return maxUtc;
    }

    private static string ResolveDotNetExe()
    {
        string? dotnetRoot = LiveProcessProbe.ResolveDotNet10Root();
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            string candidate = Path.Combine(dotnetRoot, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return "dotnet";
    }

    private static string? FindExecutableOnPath(string fileName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string full = Path.Combine(dir, fileName);
                if (File.Exists(full))
                {
                    return full;
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return null;
    }

    private static bool FindAnyFileMatching(string[] directories, string[] patterns)
    {
        foreach (string dir in directories)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string pattern in patterns)
            {
                try
                {
                    if (Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories).Any())
                    {
                        return true;
                    }
                }
                catch
                {
                    // Ignore inaccessible subdirectories.
                }
            }
        }

        return false;
    }

    private static (int ExitCode, string Output) RunProcess(
        string fileName,
        string arguments,
        string workingDirectory,
        int timeoutMs)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        string? dotnetRoot = LiveProcessProbe.ResolveDotNet10Root();
        if (!string.IsNullOrEmpty(dotnetRoot))
        {
            psi.Environment["DOTNET_ROOT"] = dotnetRoot;
        }

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName} {arguments}'.");

        var sb = new StringBuilder();
        using var outDone = new ManualResetEventSlim(false);
        using var errDone = new ManualResetEventSlim(false);

        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                outDone.Set();
                return;
            }
            lock (sb)
            {
                sb.AppendLine(e.Data);
            }
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                errDone.Set();
                return;
            }
            lock (sb)
            {
                sb.AppendLine(e.Data);
            }
        };

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        if (!proc.WaitForExit(timeoutMs))
        {
            try
            {
                proc.Kill(entireProcessTree: true);
            }
            catch { }
            throw new TimeoutException($"Process timed out after {timeoutMs}ms: {fileName} {arguments}");
        }

        outDone.Wait(5_000);
        errDone.Wait(5_000);
        return (proc.ExitCode, sb.ToString());
    }
}
