using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.RegularExpressions;

namespace Stavefall.Benchmarks.Benchmarks;

internal static class PublishAndStaticInspector
{
    private const long MaxBinaryBytes = 83_886_080L; // 80 MiB

    // .NET Single-File Bundle signature: 8B 12 02 B9 6A 61 20 38
    private static readonly byte[] BundleSignature = [0x8B, 0x12, 0x02, 0xB9, 0x6A, 0x61, 0x20, 0x38];
    private static readonly Regex ForbiddenDryWetMidiNativeRegex = new(
        @"DryWetMidi\.Native(?!less)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] ExpectedNativeDlls =
    [
        "av_libglesv2.dll",
        "libHarfBuzzSharp.dll",
        "libSkiaSharp.dll"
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

        bool parity = x64NativeNames.SequenceEqual(arm64NativeNames, StringComparer.OrdinalIgnoreCase)
            && ExpectedNativeDlls.All(expected => arm64NativeNames.Contains(expected, StringComparer.OrdinalIgnoreCase))
            && arm64.NativeDlls.All(n => n.MachineMatchesRid)
            && !arm64.ContainsDryWetMidiNative
            && !arm64.ContainsBenchmarksAssembly;

        Console.WriteLine(
            $"  - win-x64: exe={x64.ExeBytes:N0} B ({x64.ExeBytes / 1048576.0:F2} MB), zip={x64.ZipBytes:N0} B ({x64.ZipBytes / 1048576.0:F2} MB), " +
            $"PE={x64.HostPeMachine}, R2R={x64.R2RVerified}, files={x64.BundleFileCount}");
        Console.WriteLine(
            $"  - win-arm64: exe={arm64.ExeBytes:N0} B ({arm64.ExeBytes / 1048576.0:F2} MB), zip={arm64.ZipBytes:N0} B ({arm64.ZipBytes / 1048576.0:F2} MB), " +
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
            byte[] exeData = File.ReadAllBytes(exePath);
            long exeBytes = exeData.LongLength;

            string hostPeMachine;
            using (var peReader = new PEReader(new MemoryStream(exeData, writable: false)))
            {
                hostPeMachine = FormatMachine(peReader.PEHeaders.CoffHeader.Machine);
            }

            (uint bundleMajor, uint bundleMinor, List<BundleEntry> entries) = ParseBundle(exeData);

            bool containsBenchmarks = false;
            bool containsDryWetMidiNative = false;
            var nativeDlls = new List<NativeDllInspection>();
            var managedAssemblies = new List<ManagedAssemblyInspection>();

            foreach (BundleEntry entry in entries)
            {
                string fileName = Path.GetFileName(entry.RelativePath);
                if (entry.RelativePath.Contains("Stavefall.Benchmarks", StringComparison.OrdinalIgnoreCase))
                {
                    containsBenchmarks = true;
                }

                if (ForbiddenDryWetMidiNativeRegex.IsMatch(entry.RelativePath))
                {
                    containsDryWetMidiNative = true;
                }

                if (string.Equals(fileName, "Stavefall.App.deps.json", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] depsBytes = ReadEntryBytes(exeData, entry);
                    string depsText = Encoding.UTF8.GetString(depsBytes);
                    if (depsText.Contains("Stavefall.Benchmarks", StringComparison.OrdinalIgnoreCase))
                    {
                        containsBenchmarks = true;
                    }

                    if (ForbiddenDryWetMidiNativeRegex.IsMatch(depsText))
                    {
                        containsDryWetMidiNative = true;
                    }
                }

                // Type 2 = NativeBinary
                if (entry.Type == 2 && fileName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    byte[] dllBytes = ReadEntryBytes(exeData, entry);
                    using var pe = new PEReader(new MemoryStream(dllBytes, writable: false));
                    Machine machine = pe.PEHeaders.CoffHeader.Machine;
                    nativeDlls.Add(new NativeDllInspection
                    {
                        Name = fileName,
                        SizeBytes = entry.Size,
                        PeMachine = FormatMachine(machine),
                        MachineMatchesRid = machine == expectedMachine
                    });
                }

                if (KeyManagedAssemblies.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                {
                    byte[] asmBytes = ReadEntryBytes(exeData, entry);
                    using var pe = new PEReader(new MemoryStream(asmBytes, writable: false));
                    Machine machine = pe.PEHeaders.CoffHeader.Machine;
                    CorHeader? cor = pe.PEHeaders.CorHeader;
                    CorFlags flags = cor?.Flags ?? 0;
                    int r2rDirSize = cor?.ManagedNativeHeaderDirectory.Size ?? 0;
                    bool isR2R = r2rDirSize > 0;

                    managedAssemblies.Add(new ManagedAssemblyInspection
                    {
                        Name = fileName,
                        SizeBytes = entry.Size,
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
                Under80Mb = exeBytes < MaxBinaryBytes && zipBytes < MaxBinaryBytes,
                HostPeMachine = hostPeMachine,
                BundleMajor = bundleMajor,
                BundleMinor = bundleMinor,
                BundleFileCount = entries.Count,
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
                // Best-effort cleanup.
            }
        }
    }

    private static (uint Major, uint Minor, List<BundleEntry> Entries) ParseBundle(byte[] exeData)
    {
        int sigIndex = exeData.AsSpan().IndexOf(BundleSignature);
        if (sigIndex < 8)
        {
            throw new InvalidDataException("Could not locate .NET single-file bundle signature in Stavefall.App.exe.");
        }

        long headerOffset = BinaryPrimitives.ReadInt64LittleEndian(exeData.AsSpan(sigIndex - 8, 8));
        if (headerOffset <= 0 || headerOffset >= exeData.LongLength)
        {
            throw new InvalidDataException($"Invalid bundle header offset: {headerOffset}.");
        }

        using var ms = new MemoryStream(exeData, writable: false);
        ms.Position = headerOffset;
        using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

        uint major = reader.ReadUInt32();
        uint minor = reader.ReadUInt32();
        int fileCount = reader.ReadInt32();
        _ = reader.ReadString(); // BundleID

        if (major >= 2)
        {
            _ = reader.ReadInt64(); // DepsJsonOffset
            _ = reader.ReadInt64(); // DepsJsonSize
            _ = reader.ReadInt64(); // RuntimeConfigJsonOffset
            _ = reader.ReadInt64(); // RuntimeConfigJsonSize
            _ = reader.ReadUInt64(); // Flags
        }

        var entries = new List<BundleEntry>(fileCount);
        for (int i = 0; i < fileCount; i++)
        {
            long offset = reader.ReadInt64();
            long size = reader.ReadInt64();
            long compressedSize = major >= 6 ? reader.ReadInt64() : 0L;
            byte type = reader.ReadByte();
            string relativePath = reader.ReadString();

            entries.Add(new BundleEntry(offset, size, compressedSize, type, relativePath));
        }

        return (major, minor, entries);
    }

    private static byte[] ReadEntryBytes(byte[] exeData, BundleEntry entry)
    {
        if (entry.CompressedSize > 0)
        {
            using var compressedStream = new MemoryStream(
                exeData,
                checked((int)entry.Offset),
                checked((int)entry.CompressedSize),
                writable: false);
            using var deflate = new DeflateStream(compressedStream, CompressionMode.Decompress);
            var output = new byte[checked((int)entry.Size)];
            deflate.ReadExactly(output);
            return output;
        }

        var raw = new byte[checked((int)entry.Size)];
        Buffer.BlockCopy(exeData, checked((int)entry.Offset), raw, 0, raw.Length);
        return raw;
    }

    private static string FormatMachine(Machine machine)
        => $"0x{(ushort)machine:X4}";

    private readonly record struct BundleEntry(
        long Offset,
        long Size,
        long CompressedSize,
        byte Type,
        string RelativePath);
}
