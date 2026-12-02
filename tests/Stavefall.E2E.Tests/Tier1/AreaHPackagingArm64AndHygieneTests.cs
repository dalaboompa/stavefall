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
        Assert.Contains("Inter font", noticesText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SIL Open Font License, Version 1.1", noticesText, StringComparison.Ordinal);

        string[] projectNames = ["Stavefall.App", "Stavefall.Core", "Stavefall.Midi"];
        var allRuntimePackages = new Dictionary<string, ProjectAssetPackage>(StringComparer.OrdinalIgnoreCase);

        foreach (string projectName in projectNames)
        {
            string assetsPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", projectName, "obj", "project.assets.json");
            IReadOnlyList<ProjectAssetPackage> packages = PackagingProbe.GetProjectAssetsPackages(assetsPath);
            Assert.NotEmpty(packages);

            foreach (ProjectAssetPackage pkg in packages)
            {
                allRuntimePackages.TryAdd(pkg.Id, pkg);
            }
        }

        foreach (ProjectAssetPackage pkg in allRuntimePackages.Values)
        {
            Assert.Contains($"`{pkg.Id}`", noticesText, StringComparison.OrdinalIgnoreCase);

            var licenseCheck = PackagingProbe.InspectLocalNuSpecLicense(pkg.Id, pkg.Version);
            Assert.True(licenseCheck.FoundNuSpec, $"NuGet .nuspec missing for {pkg.Id}/{pkg.Version}.");
            Assert.True(
                licenseCheck.IsPermissive,
                $"Package {pkg.Id}/{pkg.Version} license '{licenseCheck.LicenseExpression}' (type={licenseCheck.LicenseType}) is not verified permissive.");
        }

        string appDepsPath = Path.Combine(AppContext.BaseDirectory, "Stavefall.App.deps.json");
        if (!File.Exists(appDepsPath))
        {
            appDepsPath = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "bin", "Release", "net10.0", "Stavefall.App.deps.json");
        }

        Assert.True(File.Exists(appDepsPath), $"Expected Stavefall.App.deps.json at '{appDepsPath}'.");
        IReadOnlyList<string> disallowedDeps = PackagingProbe.GetDisallowedBenchmarkEntriesInDepsFile(appDepsPath);
        Assert.Empty(disallowedDeps);
    }

    [Fact]
    [Trait("Category", "PublishedArtifacts")]
    public void T1_H_02_PublishedSingleFileArchives_WinX64AndWinArm64_Under80MbAndNativeParity()
    {
        string x64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-x64.zip");
        string arm64Zip = Path.Combine(E2ERepoPaths.RepoRoot, "dist", "Stavefall-win-arm64.zip");
        Assert.True(File.Exists(x64Zip), $"Missing '{x64Zip}'.");
        Assert.True(File.Exists(arm64Zip), $"Missing '{arm64Zip}'.");

        PublishedArchiveInspection x64 = PackagingProbe.InspectPublishedArchive(x64Zip);
        PublishedArchiveInspection arm64 = PackagingProbe.InspectPublishedArchive(arm64Zip);

        Assert.True(x64.ZipSizeBytes < PackagingProbe.MaxSingleFileBytes, $"win-x64 zip {x64.ZipSizeBytes} >= 80 MB.");
        Assert.True(x64.ExeSizeBytes < PackagingProbe.MaxSingleFileBytes, $"win-x64 exe {x64.ExeSizeBytes} >= 80 MB.");
        Assert.True(arm64.ZipSizeBytes < PackagingProbe.MaxSingleFileBytes, $"win-arm64 zip {arm64.ZipSizeBytes} >= 80 MB.");
        Assert.True(arm64.ExeSizeBytes < PackagingProbe.MaxSingleFileBytes, $"win-arm64 exe {arm64.ExeSizeBytes} >= 80 MB.");

        Assert.Equal(Machine.Amd64, x64.HostMachine);
        Assert.Equal(Subsystem.WindowsGui, x64.HostSubsystem);
        Assert.False(x64.HostHasCorHeader);

        Assert.Equal(Machine.Arm64, arm64.HostMachine);
        Assert.Equal(Subsystem.WindowsGui, arm64.HostSubsystem);
        Assert.False(arm64.HostHasCorHeader);

        Assert.Equal(6, x64.BundleMajorVersion);
        Assert.Equal(6, arm64.BundleMajorVersion);

        string[] x64NativeNames = x64.NativeBinaries.Select(n => Path.GetFileName(n.RelativePath)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        string[] arm64NativeNames = arm64.NativeBinaries.Select(n => Path.GetFileName(n.RelativePath)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        string[] expectedNativeNames = [.. PackagingProbe.ExpectedWindowsNativeDlls.OrderBy(n => n, StringComparer.OrdinalIgnoreCase)];

        Assert.Equal(expectedNativeNames, x64NativeNames);
        Assert.Equal(expectedNativeNames, arm64NativeNames);
        Assert.All(x64.NativeBinaries, native => Assert.Equal(Machine.Amd64, native.Machine));
        Assert.All(arm64.NativeBinaries, native => Assert.Equal(Machine.Arm64, native.Machine));

        Assert.Contains("Melanchall.DryWetMidi.Nativeless/", string.Join(";", x64.DryWetMidiPackagesInDeps), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Melanchall.DryWetMidi.Native/", string.Join(";", x64.DryWetMidiPackagesInDeps), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Melanchall.DryWetMidi.Nativeless/", string.Join(";", arm64.DryWetMidiPackagesInDeps), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Melanchall.DryWetMidi.Native/", string.Join(";", arm64.DryWetMidiPackagesInDeps), StringComparison.OrdinalIgnoreCase);

        Assert.Equal(3, x64.KeyManagedAssemblies.Count);
        Assert.Equal(3, arm64.KeyManagedAssemblies.Count);
        Assert.Equal(1, x64.ZipFileEntryCount);
        Assert.Empty(x64.LooseUnexpectedEntries);
        Assert.Equal(PackagingProbe.LicenceCompanionFiles.Order(), x64.LicenceCompanionEntries.Order());
        Assert.Equal(PackagingProbe.LicenceCompanionFiles.Order(), arm64.LicenceCompanionEntries.Order());
        Assert.Empty(x64.BenchmarkPackagesInDeps);
        Assert.Equal(1, arm64.ZipFileEntryCount);
        Assert.Empty(arm64.LooseUnexpectedEntries);
        Assert.Empty(arm64.BenchmarkPackagesInDeps);
    }

    [Fact]
    [Trait("Category", "PerformanceTarget")]
    [Trait("Category", "PublishedArtifacts")]
    public void T1_H_03_PublishedSingleFileArchives_ReadyToRunHeaderVerifiedForWinX64AndWinArm64()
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
