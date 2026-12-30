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
    bool HasResourcesPri,
    bool HasBravuraFont,
    bool HasAppIcon,
    bool HasPdbFiles,
    IReadOnlyList<string> LicenceCompanionEntries,
    Machine HostMachine,
    Subsystem HostSubsystem,
    bool HostHasCorHeader,
    IReadOnlyList<NativeBinaryInspection> NativeBinaries,
    IReadOnlyList<ManagedAssemblyInspection> KeyManagedAssemblies,
    IReadOnlyDictionary<string, IReadOnlyList<string>> DepsRuntimeTargetsByPackage,
    IReadOnlyList<string> DryWetMidiPackagesInDeps,
    IReadOnlyList<string> BenchmarkPackagesInDeps,
    IReadOnlyList<string> AvaloniaPackagesInDeps,
    IReadOnlyList<string> BenchmarkHookMarkersInAppAssembly);

internal sealed record ProjectAssetPackage(
    string Id,
    string Version,
    bool HasNativeAssets,
    IReadOnlyList<string> NativeRids);

internal static class PackagingProbe
{
    /// <summary>Licence files expected beside the executable in every release archive.</summary>
    public static readonly string[] LicenceCompanionFiles = ["THIRD_PARTY_NOTICES.md", "LICENSE.txt"];

    /// <summary>Self-contained WinUI 3 + Windows App SDK + SkiaSharp + .NET 10 R2R zip cap (150 MiB).</summary>
    public const long MaxPublishedZipBytes = 157_286_400L;

    public static readonly string[] ExpectedSamples =
    [
        "c_major_scale.mid",
        "simple_two_hands.mid",
        "tempo_and_meter_changes.mid"
    ];

    public static readonly string[] RequiredWinUiNativeDlls =
    [
        "libSkiaSharp.dll",
        "SkiaSharp.Views.WinUI.Native.dll",
        "Microsoft.ui.xaml.dll"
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
        bool hasResourcesPri = false;
        bool hasBravuraFont = false;
        bool hasAppIcon = false;
        bool hasPdbFiles = false;
        var licenceCompanionEntries = new List<string>();
        var nativeBinaries = new List<NativeBinaryInspection>();
        var keyManagedAssemblies = new List<ManagedAssemblyInspection>();
        IReadOnlyList<string> benchmarkHookMarkers = [];
        bool foundAppDll = false;
        ZipArchiveEntry? exeEntry = null;
        ZipArchiveEntry? depsEntry = null;

        foreach (ZipArchiveEntry entry in zip.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            zipFileEntryCount++;
            string normalized = entry.FullName.Replace('\\', '/');

            if (LicenceCompanionFiles.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                licenceCompanionEntries.Add(normalized);
                continue;
            }

            if (normalized.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
            {
                hasPdbFiles = true;
            }

            if (normalized.Equals("resources.pri", StringComparison.OrdinalIgnoreCase))
            {
                hasResourcesPri = true;
            }
            else if (normalized.Equals("Assets/Fonts/Bravura.otf", StringComparison.OrdinalIgnoreCase))
            {
                hasBravuraFont = true;
            }
            else if (normalized.Equals("Assets/stavefall.ico", StringComparison.OrdinalIgnoreCase))
            {
                hasAppIcon = true;
            }
            else if (normalized.Equals("Stavefall.App.exe", StringComparison.OrdinalIgnoreCase))
            {
                exeEntry = entry;
            }
            else if (normalized.Equals("Stavefall.App.deps.json", StringComparison.OrdinalIgnoreCase))
            {
                depsEntry = entry;
            }
            else if (normalized.Equals("Stavefall.App.dll", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Stavefall.Core.dll", StringComparison.OrdinalIgnoreCase) ||
                normalized.Equals("Stavefall.Midi.dll", StringComparison.OrdinalIgnoreCase))
            {
                byte[] managedBytes = ReadEntryBytes(entry);
                if (normalized.Equals("Stavefall.App.dll", StringComparison.OrdinalIgnoreCase))
                {
                    foundAppDll = true;
                    benchmarkHookMarkers = FindBenchmarkHookMarkers(managedBytes);
                }

                using var managedStream = new MemoryStream(managedBytes, writable: false);
                using var managedPe = new PEReader(managedStream);
                CorHeader? cor = managedPe.PEHeaders.CorHeader;
                int nativeHeaderSize = cor?.ManagedNativeHeaderDirectory.Size ?? 0;
                keyManagedAssemblies.Add(new ManagedAssemblyInspection(
                    normalized,
                    managedPe.PEHeaders.CoffHeader.Machine,
                    cor is not null,
                    nativeHeaderSize > 0,
                    nativeHeaderSize));
            }
            else if (RequiredWinUiNativeDlls.Contains(entry.Name, StringComparer.OrdinalIgnoreCase))
            {
                byte[] nativeBytes = ReadEntryBytes(entry);
                using var nativeStream = new MemoryStream(nativeBytes, writable: false);
                using var nativePe = new PEReader(nativeStream);
                nativeBinaries.Add(new NativeBinaryInspection(
                    normalized,
                    nativePe.PEHeaders.CoffHeader.Machine,
                    nativeBytes.LongLength));
            }
        }

        if (exeEntry is null)
        {
            throw new InvalidDataException($"Archive '{zipPath}' does not contain Stavefall.App.exe.");
        }

        if (depsEntry is null)
        {
            throw new InvalidDataException($"Archive '{zipPath}' does not contain Stavefall.App.deps.json.");
        }

        if (!foundAppDll)
        {
            throw new InvalidDataException($"Archive '{zipPath}' does not contain Stavefall.App.dll.");
        }

        byte[] exeBytes = ReadEntryBytes(exeEntry);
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

        byte[] depsBytes = ReadEntryBytes(depsEntry);
        (Dictionary<string, IReadOnlyList<string>> depsTargets, List<string> dryWetMidiPackages, List<string> benchmarkPackages, List<string> avaloniaPackages) =
            ParseDepsJson(depsBytes);

        return new PublishedArchiveInspection(
            ZipPath: zipPath,
            ZipSizeBytes: zipSizeBytes,
            ExeSizeBytes: exeBytes.LongLength,
            ZipFileEntryCount: zipFileEntryCount,
            HasResourcesPri: hasResourcesPri,
            HasBravuraFont: hasBravuraFont,
            HasAppIcon: hasAppIcon,
            HasPdbFiles: hasPdbFiles,
            LicenceCompanionEntries: licenceCompanionEntries,
            HostMachine: hostMachine,
            HostSubsystem: hostSubsystem,
            HostHasCorHeader: hostHasCorHeader,
            NativeBinaries: nativeBinaries,
            KeyManagedAssemblies: keyManagedAssemblies,
            DepsRuntimeTargetsByPackage: depsTargets,
            DryWetMidiPackagesInDeps: dryWetMidiPackages,
            BenchmarkPackagesInDeps: benchmarkPackages,
            AvaloniaPackagesInDeps: avaloniaPackages,
            BenchmarkHookMarkersInAppAssembly: benchmarkHookMarkers);
    }

    public static IReadOnlyList<string> FindBenchmarkHookMarkers(byte[] assemblyBytes)
    {
        ArgumentNullException.ThrowIfNull(assemblyBytes);

        var hits = new List<string>();
        string latin1 = Encoding.Latin1.GetString(assemblyBytes);
        if (latin1.Contains("BenchmarkHook", StringComparison.Ordinal))
        {
            hits.Add("Latin1:BenchmarkHook");
        }

        if (latin1.Contains("STAVEFALL_BENCHMARK_", StringComparison.Ordinal))
        {
            hits.Add("Latin1:STAVEFALL_BENCHMARK_");
        }

        string utf16 = Encoding.Unicode.GetString(assemblyBytes);
        string utf16Shifted = assemblyBytes.Length > 1
            ? Encoding.Unicode.GetString(assemblyBytes, 1, assemblyBytes.Length - 1)
            : string.Empty;
        if (utf16.Contains("STAVEFALL_BENCHMARK_", StringComparison.Ordinal) ||
            utf16Shifted.Contains("STAVEFALL_BENCHMARK_", StringComparison.Ordinal))
        {
            hits.Add("UTF16:STAVEFALL_BENCHMARK_");
        }

        return hits;
    }

    public static IReadOnlyList<string> FindBenchmarkHookMarkersInFile(string assemblyPath)
    {
        if (!File.Exists(assemblyPath))
        {
            throw new FileNotFoundException($"Assembly not found: '{assemblyPath}'.", assemblyPath);
        }

        return FindBenchmarkHookMarkers(File.ReadAllBytes(assemblyPath));
    }

    public static IReadOnlyList<string> GetDisallowedBenchmarkEntriesInDepsFile(string depsJsonPath)
    {
        if (!File.Exists(depsJsonPath))
        {
            throw new FileNotFoundException($"deps.json not found: '{depsJsonPath}'.", depsJsonPath);
        }

        byte[] bytes = File.ReadAllBytes(depsJsonPath);
        (_, _, List<string> benchmarkPackages, _) = ParseDepsJson(bytes);
        return benchmarkPackages;
    }

    public static string ExtractExeFromZip(string zipPath, string destinationDirectory)
    {
        if (Directory.Exists(destinationDirectory))
        {
            Directory.Delete(destinationDirectory, recursive: true);
        }

        Directory.CreateDirectory(destinationDirectory);
        ZipFile.ExtractToDirectory(zipPath, destinationDirectory, overwriteFiles: true);

        string destExe = Path.Combine(destinationDirectory, "Stavefall.App.exe");
        if (!File.Exists(destExe))
        {
            throw new InvalidDataException($"Archive '{zipPath}' did not contain Stavefall.App.exe at root.");
        }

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
                    entry.NativeRids.Add(targetSlash > 0 ? target.Name[(targetSlash + 1)..] : "rid-agnostic");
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
            string? licenseUrl = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "licenseUrl")?.Value.Trim();
            bool isMicrosoftSdkUrl = !string.IsNullOrWhiteSpace(licenseUrl) &&
                (licenseUrl.Contains("aka.ms/WinSDKLicenseURL", StringComparison.OrdinalIgnoreCase) ||
                 licenseUrl.Contains("microsoft.com", StringComparison.OrdinalIgnoreCase));
            return (true, licenseUrl, "url", isMicrosoftSdkUrl);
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
            return (true, licenseValue, licenseType, IsPermissiveSpdxExpression(licenseValue));
        }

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

                bool looksAcceptable =
                    licenseText.Contains("Redistribution and use in source and binary forms", StringComparison.OrdinalIgnoreCase) ||
                    licenseText.Contains("Permission is hereby granted, free of charge", StringComparison.OrdinalIgnoreCase) ||
                    licenseText.Contains("Apache License", StringComparison.OrdinalIgnoreCase) ||
                    licenseText.Contains("MICROSOFT SOFTWARE LICENSE TERMS", StringComparison.OrdinalIgnoreCase);
                return (true, licenseValue, licenseType, looksAcceptable);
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

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry)
    {
        using Stream stream = entry.Open();
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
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

    private static (Dictionary<string, IReadOnlyList<string>> RuntimeTargets, List<string> DryWetMidiPackages, List<string> BenchmarkPackages, List<string> AvaloniaPackages) ParseDepsJson(byte[] depsBytes)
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
        if (!string.IsNullOrWhiteSpace(runtimeTargetName) && targets.TryGetProperty(runtimeTargetName, out _))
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
        var avaloniaPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static bool IsDisallowedBenchmarkName(string name) =>
            name.Contains("Stavefall.Benchmarks", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("BenchmarkDotNet", StringComparison.OrdinalIgnoreCase);

        foreach (JsonProperty pkg in target.Value.EnumerateObject())
        {
            if (IsDisallowedBenchmarkName(pkg.Name))
            {
                benchmarkPackages.Add(pkg.Name);
            }

            if (pkg.Name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase))
            {
                avaloniaPackages.Add(pkg.Name);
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

                if (lib.Name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase))
                {
                    avaloniaPackages.Add(lib.Name);
                }
            }
        }

        return (
            runtimeTargetsByPkg,
            dryWetMidiPackages,
            benchmarkPackages.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(),
            avaloniaPackages.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList());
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
}
