using System.Reflection.PortableExecutable;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

[Collection("MemoryAndPackagingSerial")]
public sealed class AreaHPackagingArm64AndHygieneTests
{
    [Fact]
    public void T1_H_01_SamplesDirectoryAndThirdPartyNotices_StrictCompliance()
    {
        PackagingProbe.VerifySamplesDirectoryHygiene(E2ERepoPaths.SamplesDirectory);

        string noticesPath = E2ERepoPaths.GetRepoRootFilePath("THIRD_PARTY_NOTICES.md");
        Assert.True(File.Exists(noticesPath), $"Missing '{noticesPath}'.");
        string noticesText = File.ReadAllText(noticesPath);

        Assert.Contains("Bravura.otf", noticesText, StringComparison.Ordinal);
        Assert.Contains("Segoe UI Variable", noticesText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".NET 10", noticesText, StringComparison.Ordinal);
        Assert.Contains("SIL Open Font License, Version 1.1", noticesText, StringComparison.Ordinal);
        Assert.DoesNotContain("Avalonia", noticesText, StringComparison.OrdinalIgnoreCase);

        string[] projectNames = ["Stavefall.App", "Stavefall.Core", "Stavefall.Midi"];
        var allRuntimePackages = new Dictionary<string, ProjectAssetPackage>(StringComparer.OrdinalIgnoreCase);

        foreach (string projectName in projectNames)
        {
            string assetsPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", projectName, "obj", "project.assets.json");
            IReadOnlyList<ProjectAssetPackage> packages = PackagingProbe.GetProjectAssetsPackages(assetsPath);
            if (string.Equals(projectName, "Stavefall.App", StringComparison.Ordinal))
            {
                Assert.NotEmpty(packages);
            }

            foreach (ProjectAssetPackage pkg in packages)
            {
                Assert.False(
                    pkg.Id.StartsWith("Melanchall.DryWetMidi", StringComparison.OrdinalIgnoreCase),
                    $"Runtime project '{projectName}' must not depend on '{pkg.Id}'.");
                allRuntimePackages.TryAdd(pkg.Id, pkg);
            }
        }

        foreach (ProjectAssetPackage pkg in allRuntimePackages.Values)
        {
            Assert.Contains($"`{pkg.Id}`", noticesText, StringComparison.OrdinalIgnoreCase);
            Assert.False(pkg.Id.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase), $"Unexpected Avalonia package '{pkg.Id}'.");

            var licenseCheck = PackagingProbe.InspectLocalNuSpecLicense(pkg.Id, pkg.Version);
            Assert.True(licenseCheck.FoundNuSpec, $"NuGet .nuspec missing for {pkg.Id}/{pkg.Version}.");
            Assert.True(
                licenseCheck.IsPermissive,
                $"Package {pkg.Id}/{pkg.Version} license '{licenseCheck.LicenseExpression}' (type={licenseCheck.LicenseType}) is not verified acceptable.");
        }

        string[] depsCandidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Stavefall.App.deps.json"),
            Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "Stavefall.App.deps.json"),
            Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "bin", "x64", "Release", "net10.0-windows10.0.19041.0", "win-x64", "Stavefall.App.deps.json")
        ];
        string? appDepsPath = depsCandidates.Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        Assert.NotNull(appDepsPath);

        IReadOnlyList<string> disallowedDeps = PackagingProbe.GetDisallowedBenchmarkEntriesInDepsFile(appDepsPath!);
        Assert.Empty(disallowedDeps);

        string appDllPath = Path.Combine(Path.GetDirectoryName(appDepsPath!)!, "Stavefall.App.dll");
        Assert.True(File.Exists(appDllPath), $"Expected Stavefall.App.dll beside deps.json at '{appDllPath}'.");
        Assert.Empty(PackagingProbe.FindBenchmarkHookMarkersInFile(appDllPath));

        string[] hygieneScanDirs = ["src", "tests", "benchmarks", "docs", "scripts", "packaging"];
        string[] forbiddenHygieneTokens = ["HandsFree", "C:\\Users\\zhaor"];
        foreach (string dirName in hygieneScanDirs)
        {
            string dirPath = Path.Combine(E2ERepoPaths.RepoRoot, dirName);
            if (!Directory.Exists(dirPath))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(dirPath, "*.*", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
                    file.Contains($"{Path.DirectorySeparatorChar}__pycache__{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string ext = Path.GetExtension(file);
                if (ext is ".png" or ".ico" or ".otf" or ".mid" or ".dll" or ".exe" or ".pyc")
                {
                    continue;
                }

                string content = File.ReadAllText(file);
                foreach (string token in forbiddenHygieneTokens)
                {
                    // Allow this test file's own forbiddenHygieneTokens literal list.
                    if (string.Equals(Path.GetFileName(file), nameof(AreaHPackagingArm64AndHygieneTests) + ".cs", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    Assert.DoesNotContain(token, content, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    [Trait("Category", "PublishedArtifacts")]
    public void T1_H_02_PublishedWinUiArchives_WinX64AndWinArm64_UnderBudgetAndNativeParity()
    {
        string x64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-x64.zip");
        string arm64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-arm64.zip");
        Assert.True(File.Exists(x64Zip), $"Missing '{x64Zip}'.");
        Assert.True(File.Exists(arm64Zip), $"Missing '{arm64Zip}'.");

        PublishedArchiveInspection x64 = PackagingProbe.InspectPublishedArchive(x64Zip);
        PublishedArchiveInspection arm64 = PackagingProbe.InspectPublishedArchive(arm64Zip);

        Assert.True(x64.ZipSizeBytes < PackagingProbe.MaxPublishedZipBytes, $"win-x64 zip {x64.ZipSizeBytes} >= {PackagingProbe.MaxPublishedZipBytes}.");
        Assert.True(arm64.ZipSizeBytes < PackagingProbe.MaxPublishedZipBytes, $"win-arm64 zip {arm64.ZipSizeBytes} >= {PackagingProbe.MaxPublishedZipBytes}.");

        Assert.Equal(Machine.Amd64, x64.HostMachine);
        Assert.Equal(Subsystem.WindowsGui, x64.HostSubsystem);
        Assert.False(x64.HostHasCorHeader);

        Assert.Equal(Machine.Arm64, arm64.HostMachine);
        Assert.Equal(Subsystem.WindowsGui, arm64.HostSubsystem);
        Assert.False(arm64.HostHasCorHeader);

        Assert.True(x64.HasResourcesPri && arm64.HasResourcesPri, "WinUI 3 resources.pri must be shipped in both archives.");
        Assert.True(x64.HasBravuraFont && arm64.HasBravuraFont, "Assets/Fonts/Bravura.otf must be shipped in both archives.");
        Assert.True(x64.HasAppIcon && arm64.HasAppIcon, "Assets/stavefall.ico must be shipped in both archives.");
        Assert.False(x64.HasPdbFiles, "win-x64 archive must not ship debug .pdb files.");
        Assert.False(arm64.HasPdbFiles, "win-arm64 archive must not ship debug .pdb files.");

        string[] x64NativeNames = x64.NativeBinaries.Select(n => Path.GetFileName(n.RelativePath)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        string[] arm64NativeNames = arm64.NativeBinaries.Select(n => Path.GetFileName(n.RelativePath)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        string[] expectedNativeNames = [.. PackagingProbe.RequiredWinUiNativeDlls.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];

        Assert.Equal(expectedNativeNames, x64NativeNames);
        Assert.Equal(expectedNativeNames, arm64NativeNames);
        Assert.All(x64.NativeBinaries, native => Assert.Equal(Machine.Amd64, native.Machine));
        Assert.All(arm64.NativeBinaries, native => Assert.Equal(Machine.Arm64, native.Machine));

        Assert.Empty(x64.DryWetMidiPackagesInDeps);
        Assert.Empty(arm64.DryWetMidiPackagesInDeps);

        Assert.Equal(3, x64.KeyManagedAssemblies.Count);
        Assert.Equal(3, arm64.KeyManagedAssemblies.Count);
        Assert.Equal(PackagingProbe.LicenceCompanionFiles.Order(), x64.LicenceCompanionEntries.Order());
        Assert.Equal(PackagingProbe.LicenceCompanionFiles.Order(), arm64.LicenceCompanionEntries.Order());
        Assert.Empty(x64.BenchmarkPackagesInDeps);
        Assert.Empty(arm64.BenchmarkPackagesInDeps);
        Assert.Empty(x64.BenchmarkHookMarkersInAppAssembly);
        Assert.Empty(arm64.BenchmarkHookMarkersInAppAssembly);
        Assert.Empty(x64.AvaloniaPackagesInDeps);
        Assert.Empty(arm64.AvaloniaPackagesInDeps);
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T1_H_03_PublishedWinUiArchives_ReadyToRunHeaderVerifiedForWinX64AndWinArm64()
    {
        string x64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-x64.zip");
        string arm64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-arm64.zip");

        PublishedArchiveInspection x64 = PackagingProbe.InspectPublishedArchive(x64Zip);
        PublishedArchiveInspection arm64 = PackagingProbe.InspectPublishedArchive(arm64Zip);

        Assert.Equal(3, x64.KeyManagedAssemblies.Count);
        Assert.All(x64.KeyManagedAssemblies, asm =>
        {
            Assert.True(asm.HasCorHeader, $"Missing COR header in win-x64 {asm.RelativePath}.");
            Assert.True(asm.IsReadyToRun, $"ReadyToRun native header missing in win-x64 {asm.RelativePath} (ManagedNativeHeaderSize={asm.ManagedNativeHeaderSize}).");
            Assert.Equal(Machine.Amd64, asm.Machine);
        });

        Assert.Equal(3, arm64.KeyManagedAssemblies.Count);
        Assert.All(arm64.KeyManagedAssemblies, asm =>
        {
            Assert.True(asm.HasCorHeader, $"Missing COR header in win-arm64 {asm.RelativePath}.");
            Assert.True(asm.IsReadyToRun, $"ReadyToRun native header missing in win-arm64 {asm.RelativePath} (ManagedNativeHeaderSize={asm.ManagedNativeHeaderSize}).");
            Assert.Equal(Machine.Arm64, asm.Machine);
        });
    }
}
