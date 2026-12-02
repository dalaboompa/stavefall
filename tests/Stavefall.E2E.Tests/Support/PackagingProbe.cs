using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Stavefall.Core.Midi;
using Stavefall.Core.Models;

namespace Stavefall.E2E.Tests.Support;

internal sealed record NativeBinaryInspection(
    string RelativePath,
    Machine Machine,
    long SizeBytes);

internal sealed record ManagedAssemblyInspection(
    string RelativePath,
    Machine Machine,
    bool HasCorHeader,
    bool IsReadyToRun,
    int ManagedNativeHeaderSize);

internal sealed record PublishedArchiveInspection(
    string ZipPath,
    long ZipSizeBytes,
    long ExeSizeBytes,
    int ZipFileEntryCount,
    IReadOnlyList<string> LooseUnexpectedEntries,
    IReadOnlyList<string> LicenceCompanionEntries,
    Machine HostMachine,
    Subsystem HostSubsystem,
    bool HostHasCorHeader,
    int BundleMajorVersion,
    int BundleFileCount,
    IReadOnlyList<NativeBinaryInspection> NativeBinaries,
    IReadOnlyList<ManagedAssemblyInspection> KeyManagedAssemblies,
    IReadOnlyDictionary<string, IReadOnlyList<string>> DepsRuntimeTargetsByPackage,
    IReadOnlyList<string> DryWetMidiPackagesInDeps,
    IReadOnlyList<string> BenchmarkPackagesInDeps);

internal sealed record ProjectAssetPackage(
    string Id,
    string Version,
    bool HasNativeAssets,
    IReadOnlyList<string> NativeRids);

internal static class PackagingProbe
{
    /// <summary>Licence files expected beside the executable in every release archive.</summary>
    public static readonly string[] LicenceCompanionFiles = ["THIRD_PARTY_NOTICES.md", "LICENSE.txt"];

    public const long MaxSingleFileBytes = 83_886_080L; // 80 MiB = 80 * 1024 * 1024

    public static readonly string[] ExpectedSamples =
    [
        "c_major_scale.mid",
        "simple_two_hands.mid",
        "tempo_and_meter_changes.mid"
    ];

    public static readonly string[] ExpectedWindowsNativeDlls =
    [
        "av_libglesv2.dll",
        "libHarfBuzzSharp.dll",
        "libSkiaSharp.dll"
    ];

    private static readonly byte[] SingleFileBundleSignature =
    [
        0x8B, 0x12, 0x02, 0xB9, 0x6A, 0x61, 0x20, 0x38,
        0x72, 0x7B, 0x93, 0x02, 0x14, 0xD7, 0xA0, 0x32,
        0x13, 0xF5, 0xB9, 0xE6, 0xEF, 0xAE, 0x33, 0x18,
        0xEE, 0x3B, 0x2D, 0xCE, 0x24, 0xB3, 0x6A, 0xAE
    ];

    private static readonly HashSet<string> PermissiveLicenses = new(StringComparer.OrdinalIgnoreCase)
    {
        "MIT",
        "Apache-2.0",
        "BSD-3-Clause",
        "BSD-2-Clause",
        "ISC",
        "OFL-1.1",
        "SIL OFL 1.1",
        "Zlib",
        "Unlicense",
        "MS-PL",
        "0BSD"
    };

    private static readonly string[] ForbiddenLicenseSubstrings =
    [
        "GPL",
        "AGPL",
        "LGPL",
        "SSPL",
        "GNU General Public License",
        "GNU Lesser General Public",
        "Affero General Public License"
    ];

    public static PublishedArchiveInspection InspectPublishedArchive(string zipPath)
    {
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException($"Published archive not found: '{zipPath}'.", zipPath);
        }

        long zipSizeBytes = new FileInfo(zipPath).Length;
        using ZipArchive zip = ZipFile.OpenRead(zipPath);

        int zipFileEntryCount = 0;
        var looseUnexpectedEntries = new List<string>();
        var licenceCompanionEntries = new List<string>();
        ZipArchiveEntry? exeEntry = null;

        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            if (LicenceCompanionFiles.Contains(entry.FullName, StringComparer.OrdinalIgnoreCase))
            {
                // Licence texts must ship beside the executable (MIT / OFL notice requirements); they are not code.
                licenceCompanionEntries.Add(entry.FullName);
                continue;
            }

            zipFileEntryCount++;
            if (string.Equals(entry.FullName, "Stavefall.App.exe", StringComparison.OrdinalIgnoreCase))
            {
                exeEntry = entry;
            }
            else
            {
                string descriptor = entry.FullName;
                if (entry.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
                    entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        using Stream looseStream = entry.Open();
                        using var looseMs = new MemoryStream();
                        looseStream.CopyTo(looseMs);
                        looseMs.Position = 0;
                        using var loosePe = new PEReader(looseMs);
                        descriptor = $"{entry.FullName} (PE Machine={loosePe.PEHeaders.CoffHeader.Machine})";
                    }
                    catch
                    {
                        descriptor = $"{entry.FullName} (non-PE binary)";
                    }
                }

                looseUnexpectedEntries.Add(descriptor);
            }
        }

        if (exeEntry is null)
        {
            throw new InvalidDataException($"Archive '{zipPath}' does not contain Stavefall.App.exe.");
        }

        byte[] exeBytes;
        using (Stream entryStream = exeEntry.Open())
        using (var ms = new MemoryStream())
        {
            entryStream.CopyTo(ms);
            exeBytes = ms.ToArray();
        }

        long exeSizeBytes = exeBytes.LongLength;

        Machine hostMachine;
        Subsystem hostSubsystem;
        bool hostHasCorHeader;
        using (var exePeStream = new MemoryStream(exeBytes, writable: false))
        using (var hostPe = new PEReader(exePeStream))
        {
            hostMachine = hostPe.PEHeaders.CoffHeader.Machine;
            hostSubsystem = hostPe.PEHeaders.PEHeader?.Subsystem ?? Subsystem.Unknown;
            hostHasCorHeader = hostPe.PEHeaders.CorHeader is not null;
        }

        int sigIndex = FindBundleSignatureOffset(exeBytes);
        if (sigIndex < 8)
        {
            throw new InvalidDataException($"Could not locate .NET Single-File Bundle signature inside '{zipPath}'.");
        }

        long headerOffset = BitConverter.ToInt64(exeBytes, sigIndex - 8);
        using var bundleStream = new MemoryStream(exeBytes, writable: false);
        bundleStream.Position = headerOffset;
        using var reader = new BinaryReader(bundleStream, Encoding.UTF8, leaveOpen: true);

        uint majorVersion = reader.ReadUInt32();
        _ = reader.ReadUInt32(); // minorVersion
        int fileCount = reader.ReadInt32();
        _ = reader.ReadString(); // bundleId
        long depsOffset = reader.ReadInt64();
        long depsSize = reader.ReadInt64();
        _ = reader.ReadInt64(); // runtimeConfigOffset
        _ = reader.ReadInt64(); // runtimeConfigSize
        _ = reader.ReadUInt64(); // flags

        var nativeBinaries = new List<NativeBinaryInspection>();
        var keyManagedAssemblies = new List<ManagedAssemblyInspection>();
        byte[]? depsBytes = null;

        for (int i = 0; i < fileCount; i++)
        {
            long offset = reader.ReadInt64();
            long size = reader.ReadInt64();
            long compressedSize = majorVersion >= 6 ? reader.ReadInt64() : 0L;
            byte fileType = reader.ReadByte();
            string relativePath = reader.ReadString();

            if (fileType == 2) // NativeBinary
            {
                byte[] nativeBytes = ExtractEntryBytes(exeBytes, offset, size, compressedSize);
                using var nativeStream = new MemoryStream(nativeBytes, writable: false);
                using var nativePe = new PEReader(nativeStream);
                nativeBinaries.Add(new NativeBinaryInspection(
                    relativePath,
                    nativePe.PEHeaders.CoffHeader.Machine,
                    size));
            }
            else if (fileType == 1 && (
                relativePath.Equals("Stavefall.App.dll", StringComparison.OrdinalIgnoreCase) ||
                relativePath.Equals("Stavefall.Core.dll", StringComparison.OrdinalIgnoreCase) ||
                relativePath.Equals("Stavefall.Midi.dll", StringComparison.OrdinalIgnoreCase)))
            {
                byte[] managedBytes = ExtractEntryBytes(exeBytes, offset, size, compressedSize);
                using var managedStream = new MemoryStream(managedBytes, writable: false);
                using var managedPe = new PEReader(managedStream);
                CorHeader? cor = managedPe.PEHeaders.CorHeader;
                int nativeHeaderSize = cor?.ManagedNativeHeaderDirectory.Size ?? 0;
                keyManagedAssemblies.Add(new ManagedAssemblyInspection(
                    relativePath,
                    managedPe.PEHeaders.CoffHeader.Machine,
                    cor is not null,
                    nativeHeaderSize > 0,
                    nativeHeaderSize));
            }
            else if (relativePath.Equals("Stavefall.App.deps.json", StringComparison.OrdinalIgnoreCase))
            {
                depsBytes = ExtractEntryBytes(exeBytes, offset, size, compressedSize);
            }
        }

        if (depsBytes is null && depsOffset > 0 && depsSize > 0)
        {
            depsBytes = ExtractEntryBytes(exeBytes, depsOffset, depsSize, 0L);
        }

        if (depsBytes is null)
        {
            throw new InvalidDataException($"Embedded Stavefall.App.deps.json was not found inside '{zipPath}'.");
        }

        (Dictionary<string, IReadOnlyList<string>> depsTargets, List<string> dryWetMidiPackages, List<string> benchmarkPackages) =
            ParseDepsJson(depsBytes);

        return new PublishedArchiveInspection(
            ZipPath: zipPath,
            ZipSizeBytes: zipSizeBytes,
            ExeSizeBytes: exeSizeBytes,
            ZipFileEntryCount: zipFileEntryCount,
            LooseUnexpectedEntries: looseUnexpectedEntries,
            LicenceCompanionEntries: licenceCompanionEntries,
            HostMachine: hostMachine,
            HostSubsystem: hostSubsystem,
            HostHasCorHeader: hostHasCorHeader,
            BundleMajorVersion: (int)majorVersion,
            BundleFileCount: fileCount,
            NativeBinaries: nativeBinaries,
            KeyManagedAssemblies: keyManagedAssemblies,
            DepsRuntimeTargetsByPackage: depsTargets,
            DryWetMidiPackagesInDeps: dryWetMidiPackages,
            BenchmarkPackagesInDeps: benchmarkPackages);
    }

    public static IReadOnlyList<string> GetDisallowedBenchmarkEntriesInDepsFile(string depsJsonPath)
    {
        if (!File.Exists(depsJsonPath))
        {
            throw new FileNotFoundException($"deps.json not found: '{depsJsonPath}'.", depsJsonPath);
        }

        byte[] bytes = File.ReadAllBytes(depsJsonPath);
        (_, _, List<string> benchmarkPackages) = ParseDepsJson(bytes);
        return benchmarkPackages;
    }

    public static string ExtractExeFromZip(string zipPath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        string destExe = Path.Combine(destinationDirectory, "Stavefall.App.exe");

        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        ZipArchiveEntry exeEntry = zip.Entries.FirstOrDefault(e =>
            string.Equals(e.Name, "Stavefall.App.exe", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Archive '{zipPath}' does not contain Stavefall.App.exe.");

        exeEntry.ExtractToFile(destExe, overwrite: true);
        return destExe;
    }

    public static IReadOnlyList<ProjectAssetPackage> GetProjectAssetsPackages(string projectAssetsJsonPath)
    {
        if (!File.Exists(projectAssetsJsonPath))
        {
            throw new FileNotFoundException($"project.assets.json not found: '{projectAssetsJsonPath}'.", projectAssetsJsonPath);
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(projectAssetsJsonPath));
        JsonElement root = doc.RootElement;

        // Collect autoReferenced SDK build tools (e.g., Microsoft.NET.ILLink.Tasks injected during dotnet publish).
        var autoReferencedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("project", out JsonElement projectElem) &&
            projectElem.TryGetProperty("frameworks", out JsonElement frameworksElem))
        {
            foreach (JsonProperty fw in frameworksElem.EnumerateObject())
            {
                if (!fw.Value.TryGetProperty("dependencies", out JsonElement depsElem))
                {
                    continue;
                }

                foreach (JsonProperty dep in depsElem.EnumerateObject())
                {
                    if (dep.Value.TryGetProperty("autoReferenced", out JsonElement autoRef) &&
                        autoRef.ValueKind == JsonValueKind.True)
                    {
                        autoReferencedIds.Add(dep.Name);
                    }
                }
            }
        }

        var result = new List<ProjectAssetPackage>();
        if (!root.TryGetProperty("targets", out JsonElement targetsElem))
        {
            return result;
        }

        // Inspect RID-agnostic target (or first target) and merge native RIDs across all targets.
        var byPackageKey = new Dictionary<string, (string Id, string Version, HashSet<string> NativeRids)>(StringComparer.OrdinalIgnoreCase);

        foreach (JsonProperty target in targetsElem.EnumerateObject())
        {
            foreach (JsonProperty pkgProp in target.Value.EnumerateObject())
            {
                if (pkgProp.Value.TryGetProperty("type", out JsonElement typeElem) &&
                    !string.Equals(typeElem.GetString(), "package", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                int slashIdx = pkgProp.Name.IndexOf('/');
                if (slashIdx <= 0)
                {
                    continue;
                }

                string id = pkgProp.Name[..slashIdx];
                string version = pkgProp.Name[(slashIdx + 1)..];
                if (autoReferencedIds.Contains(id))
                {
                    continue;
                }

                if (!byPackageKey.TryGetValue(pkgProp.Name, out var entry))
                {
                    entry = (id, version, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                    byPackageKey[pkgProp.Name] = entry;
                }

                if (pkgProp.Value.TryGetProperty("native", out JsonElement nativeElem) &&
                    nativeElem.ValueKind == JsonValueKind.Object &&
                    nativeElem.EnumerateObject().Any())
                {
                    int targetSlash = target.Name.IndexOf('/');
                    if (targetSlash > 0)
                    {
                        entry.NativeRids.Add(target.Name[(targetSlash + 1)..]);
                    }
                    else
                    {
                        entry.NativeRids.Add("rid-agnostic");
                    }
                }

                if (pkgProp.Value.TryGetProperty("runtimeTargets", out JsonElement rtElem) &&
                    rtElem.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty asset in rtElem.EnumerateObject())
                    {
                        if (asset.Value.TryGetProperty("assetType", out JsonElement assetType) &&
                            string.Equals(assetType.GetString(), "native", StringComparison.OrdinalIgnoreCase) &&
                            asset.Value.TryGetProperty("rid", out JsonElement ridElem))
                        {
                            string? rid = ridElem.GetString();
                            if (!string.IsNullOrWhiteSpace(rid))
                            {
                                entry.NativeRids.Add(rid!);
                            }
                        }
                    }
                }
            }
        }

        foreach (var entry in byPackageKey.Values.OrderBy(v => v.Id, StringComparer.OrdinalIgnoreCase))
        {
            result.Add(new ProjectAssetPackage(
                Id: entry.Id,
                Version: entry.Version,
                HasNativeAssets: entry.NativeRids.Count > 0,
                NativeRids: entry.NativeRids.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToArray()));
        }

        return result;
    }

    public static (bool FoundNuSpec, string? LicenseExpression, string? LicenseType, bool IsPermissive) InspectLocalNuSpecLicense(
        string packageId,
        string version)
    {
        string nugetRoot = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

        string lowerId = packageId.ToLowerInvariant();
        string lowerVer = version.ToLowerInvariant();
        string nuspecPath = Path.Combine(nugetRoot, lowerId, lowerVer, $"{lowerId}.nuspec");
        if (!File.Exists(nuspecPath))
        {
            return (false, null, null, false);
        }

        XDocument doc = XDocument.Load(nuspecPath);
        XElement? metadata = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
        XElement? licenseElem = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "license");
        string? licenseType = licenseElem?.Attribute("type")?.Value;
        string? licenseValue = licenseElem?.Value.Trim();

        if (string.IsNullOrWhiteSpace(licenseValue))
        {
            return (true, null, licenseType, false);
        }

        foreach (string forbidden in ForbiddenLicenseSubstrings)
        {
            if (licenseValue.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
            {
                return (true, licenseValue, licenseType, false);
            }
        }

        if (string.Equals(licenseType, "expression", StringComparison.OrdinalIgnoreCase))
        {
            bool permissive = IsPermissiveSpdxExpression(licenseValue);
            return (true, licenseValue, licenseType, permissive);
        }

        // type="file" (e.g. LICENSE for BSD-3-Clause ANGLE): check referenced file inside package folder if present.
        if (string.Equals(licenseType, "file", StringComparison.OrdinalIgnoreCase))
        {
            string licenseFile = Path.Combine(nugetRoot, lowerId, lowerVer, licenseValue);
            if (File.Exists(licenseFile))
            {
                string licenseText = File.ReadAllText(licenseFile);
                foreach (string forbidden in ForbiddenLicenseSubstrings)
                {
                    if (licenseText.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                    {
                        return (true, licenseValue, licenseType, false);
                    }
                }

                bool looksPermissive =
                    licenseText.Contains("Redistribution and use in source and binary forms", StringComparison.OrdinalIgnoreCase) ||
                    licenseText.Contains("Permission is hereby granted, free of charge", StringComparison.OrdinalIgnoreCase) ||
                    licenseText.Contains("Apache License", StringComparison.OrdinalIgnoreCase);
                return (true, licenseValue, licenseType, looksPermissive);
            }
        }

        return (true, licenseValue, licenseType, false);
    }

    public static void VerifySamplesDirectoryHygiene(string samplesDirectory)
    {
        if (!Directory.Exists(samplesDirectory))
        {
            throw new DirectoryNotFoundException($"Samples directory missing: '{samplesDirectory}'.");
        }

        string[] subdirs = Directory.GetDirectories(samplesDirectory);
        if (subdirs.Length != 0)
        {
            throw new InvalidOperationException(
                $"samples/ must contain 0 subdirectories, found: {string.Join(", ", subdirs)}.");
        }

        string[] actualFiles = Directory.GetFiles(samplesDirectory)
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        string[] expectedSorted = [.. ExpectedSamples.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];
        if (!actualFiles.SequenceEqual(expectedSorted, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"samples/ must contain strictly [{string.Join(", ", expectedSorted)}], found [{string.Join(", ", actualFiles)}].");
        }

        var importer = new MidiFileImporter();
        foreach (string fileName in expectedSorted)
        {
            string fullPath = Path.Combine(samplesDirectory, fileName);
            byte[] bytes = File.ReadAllBytes(fullPath);
            if (bytes.Length < 14 ||
                bytes[0] != (byte)'M' || bytes[1] != (byte)'T' || bytes[2] != (byte)'h' || bytes[3] != (byte)'d' ||
                bytes[4] != 0 || bytes[5] != 0 || bytes[6] != 0 || bytes[7] != 6)
            {
                throw new InvalidDataException($"Sample file '{fileName}' does not have a valid SMF MThd header.");
            }

            SongImportResult import = importer.Import(fullPath);
            if (!import.IsSuccess || import.Song is null || import.WarningMessage is not null || import.Song.ExcludedDrumNoteCount != 0)
            {
                throw new InvalidOperationException(
                    $"Sample file '{fileName}' failed clean import check: success={import.IsSuccess}, error='{import.ErrorMessage}', warning='{import.WarningMessage}'.");
            }
        }
    }

    private static bool IsPermissiveSpdxExpression(string expression)
    {
        string trimmed = expression.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return false;
        }

        string[] tokens = Regex.Split(trimmed, @"\s+(?:AND|OR)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (tokens.Length == 0)
        {
            return false;
        }

        foreach (string rawToken in tokens)
        {
            string token = rawToken.Trim().Trim('(', ')').Trim();
            if (string.IsNullOrEmpty(token) || !PermissiveLicenses.Contains(token))
            {
                return false;
            }
        }

        return true;
    }

    private static (Dictionary<string, IReadOnlyList<string>> RuntimeTargets, List<string> DryWetMidiPackages, List<string> BenchmarkPackages) ParseDepsJson(byte[] depsBytes)
    {
        using JsonDocument doc = JsonDocument.Parse(depsBytes);
        JsonElement targets = doc.RootElement.GetProperty("targets");

        string? runtimeTargetName = null;
        if (doc.RootElement.TryGetProperty("runtimeTarget", out JsonElement rtInfo) &&
            rtInfo.TryGetProperty("name", out JsonElement rtNameElem))
        {
            runtimeTargetName = rtNameElem.GetString();
        }

        JsonProperty target = default;
        bool foundTarget = false;
        if (!string.IsNullOrWhiteSpace(runtimeTargetName) &&
            targets.TryGetProperty(runtimeTargetName, out _))
        {
            foreach (JsonProperty prop in targets.EnumerateObject())
            {
                if (string.Equals(prop.Name, runtimeTargetName, StringComparison.Ordinal))
                {
                    target = prop;
                    foundTarget = true;
                    break;
                }
            }
        }

        if (!foundTarget)
        {
            target = targets.EnumerateObject()
                .OrderByDescending(p => p.Value.EnumerateObject().Count())
                .First();
        }

        var runtimeTargetsByPkg = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var dryWetMidiPackages = new List<string>();
        var benchmarkPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool IsDisallowedBenchmarkName(string name) =>
            name.Contains("Stavefall.Benchmarks", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase);

        foreach (JsonProperty pkg in target.Value.EnumerateObject())
        {
            if (IsDisallowedBenchmarkName(pkg.Name))
            {
                benchmarkPackages.Add(pkg.Name);
            }

            if (pkg.Name.StartsWith("Melanchall.DryWetMidi", StringComparison.OrdinalIgnoreCase))
            {
                dryWetMidiPackages.Add(pkg.Name);
            }

            var rids = new List<string>();
            var seenRids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (pkg.Value.TryGetProperty("runtimeTargets", out JsonElement rtElem) &&
                rtElem.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty asset in rtElem.EnumerateObject())
                {
                    if (asset.Value.TryGetProperty("rid", out JsonElement ridElem))
                    {
                        string? rid = ridElem.GetString();
                        if (!string.IsNullOrWhiteSpace(rid) && seenRids.Add(rid!))
                        {
                            rids.Add(rid!);
                        }
                    }
                }
            }

            if (pkg.Value.TryGetProperty("native", out JsonElement nativeElem) &&
                nativeElem.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty asset in nativeElem.EnumerateObject())
                {
                    string ridOrAsset = TryExtractRidFromRuntimePath(asset.Name) ?? asset.Name;
                    if (!string.IsNullOrWhiteSpace(ridOrAsset) && seenRids.Add(ridOrAsset))
                    {
                        rids.Add(ridOrAsset);
                    }
                }
            }

            if (rids.Count > 0)
            {
                runtimeTargetsByPkg[pkg.Name] = rids;
            }
        }

        if (doc.RootElement.TryGetProperty("libraries", out JsonElement librariesElem) &&
            librariesElem.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty lib in librariesElem.EnumerateObject())
            {
                if (IsDisallowedBenchmarkName(lib.Name))
                {
                    benchmarkPackages.Add(lib.Name);
                }
            }
        }

        return (runtimeTargetsByPkg, dryWetMidiPackages, benchmarkPackages.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static string? TryExtractRidFromRuntimePath(string assetPath)
    {
        if (string.IsNullOrWhiteSpace(assetPath))
        {
            return null;
        }

        string[] parts = assetPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && parts[0].Equals("runtimes", StringComparison.OrdinalIgnoreCase))
        {
            return parts[1];
        }

        return null;
    }

    private static int FindBundleSignatureOffset(byte[] exeBytes)
    {
        ReadOnlySpan<byte> haystack = exeBytes;
        ReadOnlySpan<byte> needle = SingleFileBundleSignature;
        return haystack.IndexOf(needle);
    }

    private static byte[] ExtractEntryBytes(byte[] exeBytes, long offset, long size, long compressedSize)
    {
        if (offset < 0 || size < 0 || compressedSize < 0)
        {
            throw new InvalidDataException($"Invalid bundle entry bounds: offset={offset}, size={size}, compressedSize={compressedSize}.");
        }

        if (compressedSize == 0)
        {
            byte[] raw = new byte[size];
            Buffer.BlockCopy(exeBytes, (int)offset, raw, 0, (int)size);
            return raw;
        }

        using var compressedStream = new MemoryStream(exeBytes, (int)offset, (int)compressedSize, writable: false);
        using var deflate = new DeflateStream(compressedStream, CompressionMode.Decompress);
        byte[] decompressed = new byte[size];
        deflate.ReadExactly(decompressed, 0, (int)size);
        return decompressed;
    }
}
