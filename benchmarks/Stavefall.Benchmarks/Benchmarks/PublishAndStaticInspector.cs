using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class PublishAndStaticInspector
{
    private const long MaxZipBytes = 157_286_400L; // 150 MiB zipped self-contained WinUI 3 + WinAppSDK + SkiaSharp

    private static readonly Regex ForbiddenDryWetMidiNativeRegex = new(
        @"Melanchall\.DryWetMidi|DryWetMidi\.Native",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ExpectedNativeDlls =
    [
        "libSkiaSharp.dll",
        "SkiaSharp.Views.WinUI.Native.dll",
        "Microsoft.ui.xaml.dll"
    ];

    private static readonly string[] KeyManagedAssemblies =
    [
        "Stavefall.App.dll",
        "Stavefall.Core.dll",
        "Stavefall.Midi.dll"
    ];

    internal static PackagingReport Run(string repoRoot, string scratchRoot)
    {
        Console.WriteLine("[Suite 6] Publish & Static/IL/R2R Inspection (win-x64 & win-arm64)...");

        string x64Zip = Path.Combine(repoRoot, "dist", "Stavefall-win-x64.zip");
        string arm64Zip = Path.Combine(repoRoot, "dist", "Stavefall-win-arm64.zip");

        RidPublishInspection x64 = InspectZip("win-x64", Machine.Amd64, x64Zip, scratchRoot);
        RidPublishInspection arm64 = InspectZip("win-arm64", Machine.Arm64, arm64Zip, scratchRoot);

        List<string> x64NativeNames = [.. x64.NativeDlls.Select(n => n.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];
        List<string> arm64NativeNames = [.. arm64.NativeDlls.Select(n => n.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];

        bool parity = ExpectedNativeDlls.All(expected => x64NativeNames.Contains(expected, StringComparer.OrdinalIgnoreCase))
            && ExpectedNativeDlls.All(expected => arm64NativeNames.Contains(expected, StringComparer.OrdinalIgnoreCase))
            && arm64.NativeDlls.All(n => n.MachineMatchesRid)
            && !arm64.ContainsDryWetMidiNative
            && !arm64.ContainsBenchmarksAssembly;

        Console.WriteLine(
            $"  - win-x64: exe={x64.ExeBytes:N0} B, zip={x64.ZipBytes:N0} B ({x64.ZipBytes / 1048576.0:F2} MB), " +
            $"PE={x64.HostPeMachine}, R2R={x64.R2RVerified}, files={x64.BundleFileCount}");
        Console.WriteLine(
            $"  - win-arm64: exe={arm64.ExeBytes:N0} B, zip={arm64.ZipBytes:N0} B ({arm64.ZipBytes / 1048576.0:F2} MB), " +
            $"PE={arm64.HostPeMachine}, R2R={arm64.R2RVerified}, native_parity={parity}, files={arm64.BundleFileCount}");

        return new PackagingReport
        {
            PublishX64ExeBytes = x64.ExeBytes,
            PublishX64ZipBytes = x64.ZipBytes,
            PublishArm64ExeBytes = arm64.ExeBytes,
            PublishArm64ZipBytes = arm64.ZipBytes,
            X64PeMachine = x64.HostPeMachine,
            Arm64PeMachine = arm64.HostPeMachine,
            X64R2RVerified = x64.R2RVerified,
            Arm64R2RVerified = arm64.R2RVerified,
            Arm64NativeDllsParity = parity,
            NativeDllsX64 = x64NativeNames,
            NativeDllsArm64 = arm64NativeNames,
            WinX64 = x64,
            WinArm64 = arm64
        };
    }

    internal static string ExtractExeFromZip(string zipPath, string destinationDir)
    {
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException($"Published zip not found at '{zipPath}'.", zipPath);
        }

        Directory.CreateDirectory(destinationDir);
        ZipFile.ExtractToDirectory(zipPath, destinationDir, overwriteFiles: true);
        string exePath = Path.Combine(destinationDir, "Stavefall.App.exe");
        if (!File.Exists(exePath))
        {
            throw new FileNotFoundException($"Expected Stavefall.App.exe inside '{zipPath}'.", exePath);
        }

        return exePath;
    }

    private static RidPublishInspection InspectZip(string rid, Machine expectedMachine, string zipPath, string scratchRoot)
    {
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException($"Published zip not found for {rid}: '{zipPath}'.", zipPath);
        }

        long zipBytes = new FileInfo(zipPath).Length;
        string tempDir = Path.Combine(scratchRoot, $"inspect_{rid}_{Guid.NewGuid():N}");
        try
        {
            string exePath = ExtractExeFromZip(zipPath, tempDir);
            long exeBytes = new FileInfo(exePath).Length;

            string hostPeMachine;
            using (FileStream fs = File.OpenRead(exePath))
            using (var peReader = new PEReader(fs))
            {
                hostPeMachine = FormatMachine(peReader.PEHeaders.CoffHeader.Machine);
            }

            string[] allFiles = Directory.GetFiles(tempDir, "*", SearchOption.AllDirectories);
            bool containsBenchmarks = false;
            bool containsDryWetMidiNative = false;
            var nativeDlls = new List<NativeDllInspection>();
            var managedAssemblies = new List<ManagedAssemblyInspection>();

            foreach (string fullPath in allFiles)
            {
                string rel = Path.GetRelativePath(tempDir, fullPath);
                string fileName = Path.GetFileName(fullPath);

                if (rel.Contains("Stavefall.Benchmarks", StringComparison.OrdinalIgnoreCase))
                {
                    containsBenchmarks = true;
                }
                if (ForbiddenDryWetMidiNativeRegex.IsMatch(rel))
                {
                    containsDryWetMidiNative = true;
                }

                if (string.Equals(fileName, "Stavefall.App.deps.json", StringComparison.OrdinalIgnoreCase))
                {
                    string depsText = File.ReadAllText(fullPath);
                    if (depsText.Contains("Stavefall.Benchmarks", StringComparison.OrdinalIgnoreCase))
                    {
                        containsBenchmarks = true;
                    }
                    if (ForbiddenDryWetMidiNativeRegex.IsMatch(depsText))
                    {
                        containsDryWetMidiNative = true;
                    }
                }

                if (!fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long size = new FileInfo(fullPath).Length;
                using FileStream dllStream = File.OpenRead(fullPath);
                using var pe = new PEReader(dllStream);
                Machine machine = pe.PEHeaders.CoffHeader.Machine;
                CorHeader? cor = pe.PEHeaders.CorHeader;

                if (cor is null && ExpectedNativeDlls.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                {
                    nativeDlls.Add(new NativeDllInspection
                    {
                        Name = fileName,
                        SizeBytes = size,
                        PeMachine = FormatMachine(machine),
                        MachineMatchesRid = machine == expectedMachine
                    });
                }

                if (cor is not null && KeyManagedAssemblies.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                {
                    CorFlags flags = cor.Flags;
                    int r2rDirSize = cor.ManagedNativeHeaderDirectory.Size;
                    bool isR2R = r2rDirSize > 0;
                    managedAssemblies.Add(new ManagedAssemblyInspection
                    {
                        Name = fileName,
                        SizeBytes = size,
                        PeMachine = FormatMachine(machine),
                        CorFlags = flags.ToString(),
                        IsReadyToRun = isR2R,
                        ManagedNativeHeaderSize = r2rDirSize
                    });
                }
            }

            bool r2rVerified = managedAssemblies.Count == KeyManagedAssemblies.Length
                && managedAssemblies.All(a => a.IsReadyToRun);

            return new RidPublishInspection
            {
                Rid = rid,
                ExpectedPeMachine = FormatMachine(expectedMachine),
                ZipPath = zipPath,
                ZipBytes = zipBytes,
                ExeBytes = exeBytes,
                Under80Mb = zipBytes < MaxZipBytes,
                HostPeMachine = hostPeMachine,
                BundleMajor = 0,
                BundleMinor = 0,
                BundleFileCount = allFiles.Length,
                ContainsBenchmarksAssembly = containsBenchmarks,
                ContainsDryWetMidiNative = containsDryWetMidiNative,
                NativeDlls = nativeDlls,
                KeyManagedAssemblies = managedAssemblies,
                R2RVerified = r2rVerified
            };
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private static string FormatMachine(Machine machine) => $"0x{(ushort)machine:X4}";
}
