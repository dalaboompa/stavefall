using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Stavefall.E2E.Tests.Support;
using Xunit;

namespace Stavefall.E2E.Tests.Tier1;

/// <summary>Static checks on packaging/msix so a broken manifest or a missing image fails CI, not certification.</summary>
public sealed partial class MsixPackagingTests
{
    private static readonly string MsixDir = Path.Combine(E2ERepoPaths.RepoRoot, "packaging", "msix");

    [Fact]
    public void Manifest_DeclaresOnlyFullTrust_AndAllTokensAreKnown()
    {
        string text = File.ReadAllText(Path.Combine(MsixDir, "AppxManifest.xml"));
        string[] tokens = [.. TokenPattern().Matches(text).Select(m => m.Value).Distinct().Order(StringComparer.Ordinal)];
        Assert.Equal(["$ARCH$", "$IDENTITY_NAME$", "$PUBLISHER$", "$PUBLISHER_DISPLAY_NAME$", "$VERSION$"], tokens);

        XDocument doc = XDocument.Parse(text);
        string[] capabilities = [.. doc.Descendants().Where(e => e.Name.LocalName == "Capability").Select(e => (string)e.Attribute("Name")!)];
        Assert.Equal(["runFullTrust"], capabilities);

        XElement app = doc.Descendants().Single(e => e.Name.LocalName == "Application");
        Assert.Equal("Stavefall.App.exe", (string?)app.Attribute("Executable"));
        Assert.Equal("Windows.FullTrustApplication", (string?)app.Attribute("EntryPoint"));

        string[] registeredFileTypes =
        [
            .. doc.Descendants()
                .Where(e => e.Name.LocalName == "FileType")
                .Select(e => e.Value.Trim())
        ];
        Assert.Contains(".mid", registeredFileTypes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(".midi", registeredFileTypes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(".musicxml", registeredFileTypes, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(".mxl", registeredFileTypes, StringComparer.OrdinalIgnoreCase);

        Assert.Contains("runFullTrust justification", text, StringComparison.OrdinalIgnoreCase);

        string[] manifestLanguages =
        [
            .. doc.Descendants()
                .Where(e => e.Name.LocalName == "Resource" && e.Attribute("Language") is not null)
                .Select(e => e.Attribute("Language")!.Value.Trim().ToLowerInvariant())
        ];
        Assert.Equal(["en-us", "zh-cn", "ja-jp", "ko-kr", "es-es", "fr-fr", "de-de", "ar-sa"], manifestLanguages);

        string resourcesDir = Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Resources");
        foreach (string lang in manifestLanguages.Skip(1))
        {
            string[] matches = Directory.GetFiles(resourcesDir, $"Strings.{lang}.resx");
            Assert.True(matches.Length == 1, $"Expected matching .resx file for manifest language '{lang}'.");
        }
    }

    [Fact]
    public void BuildMsixScript_EnforcesSdkToolFallbackAssetHygieneAndSizeGates()
    {
        string script = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "scripts", "build-msix.ps1"));
        Assert.Contains("microsoft.windows.sdk.buildtools", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Verify-ProjectAssets", script, StringComparison.Ordinal);
        Assert.Contains("AllowedReferenceRelatedFileExtensions=none", script, StringComparison.Ordinal);
        Assert.Contains("Assert-NoBenchmarkHook", script, StringComparison.Ordinal);
        Assert.Contains("293601280", script, StringComparison.Ordinal);
        Assert.Contains("209715200", script, StringComparison.Ordinal);
        Assert.Contains("367001600", script, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryManifestImage_HasScaleOrTargetSizeVariants()
    {
        string text = File.ReadAllText(Path.Combine(MsixDir, "AppxManifest.xml"));
        string imagesDir = Path.Combine(MsixDir, "Images");
        string[] referenced = [.. ImagePattern().Matches(text).Select(m => m.Groups["name"].Value).Distinct()];
        Assert.Contains("Square44x44Logo", referenced);
        Assert.Contains("Square150x150Logo", referenced);
        Assert.Contains("StoreLogo", referenced);

        foreach (string name in referenced)
        {
            string[] variants = Directory.GetFiles(imagesDir, $"{name}.scale-*.png");
            Assert.True(variants.Length >= 5, $"Images/{name}: expected scale-100..400 variants, found {variants.Length}.");
        }

        Assert.True(Directory.GetFiles(imagesDir, "Square44x44Logo.targetsize-*_altform-unplated.png").Length >= 8);
    }

    [Fact]
    public void IdentityFile_IsWellFormed()
    {
        using JsonDocument identity = JsonDocument.Parse(File.ReadAllText(Path.Combine(MsixDir, "identity.json")));
        JsonElement root = identity.RootElement;
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("name").GetString()));
        Assert.StartsWith("CN=", root.GetProperty("publisher").GetString(), StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("publisherDisplayName").GetString()));
        Assert.True(root.GetProperty("isPlaceholder").ValueKind is JsonValueKind.True or JsonValueKind.False);
    }

    [Fact]
    public void AppIcon_IsWiredIntoTheExecutableAndWindow()
    {
        string csproj = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Stavefall.App.csproj"));
        Assert.Contains(@"<ApplicationIcon>Assets\stavefall.ico</ApplicationIcon>", csproj, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Assets", "stavefall.ico")));

        string mainWindowCs = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "MainWindow.xaml.cs"));
        Assert.Contains("ConfigureInitialWindowBounds", mainWindowCs, StringComparison.Ordinal);

        string subclassCs = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "Platform", "Win32WindowSubclass.cs"));
        Assert.Contains("SetIcon", subclassCs, StringComparison.Ordinal);
        Assert.Contains("stavefall.ico", subclassCs, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildMsixScript_UsesResfilesPriIndexingAndValidatesManifestImageUrisInMakepriDump()
    {
        string script = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "scripts", "build-msix.ps1"));
        string manifest = File.ReadAllText(Path.Combine(MsixDir, "AppxManifest.xml"));

        string[] manifestLogos =
        [
            .. ImagePattern().Matches(manifest)
                .Select(m => $"{m.Groups["name"].Value}.png")
                .Distinct(StringComparer.Ordinal)
        ];
        Assert.Equal(7, manifestLogos.Length);

        Assert.Matches(ResfilesIndexerPattern(), script);
        Assert.DoesNotContain("startIndexAt=\"Images\"", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("type=\"folder\"", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(".resfiles", script, StringComparison.OrdinalIgnoreCase);

        Assert.Matches(MakepriDumpPattern(), script);
        Assert.Contains("Files/Images/", script, StringComparison.Ordinal);
        Assert.DoesNotContain("dalaboompa.Stavefall", script, StringComparison.OrdinalIgnoreCase);

        bool listsExplicitManifestLogos = manifestLogos.Any(logo => script.Contains(logo, StringComparison.Ordinal));
        if (listsExplicitManifestLogos)
        {
            foreach (string logoFileName in manifestLogos)
            {
                Assert.Contains(logoFileName, script, StringComparison.Ordinal);
            }
        }
        else
        {
            Assert.Contains("AppxManifest.xml", script, StringComparison.Ordinal);
            Assert.Matches(DynamicManifestLogoExtractPattern(), script);
        }
    }

    [Fact]
    public void BuildMsixScript_StripsUnreferencedWinmdFilesBeforePriAndPack()
    {
        string script = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "scripts", "build-msix.ps1"));

        int runtimeLoopStart = script.IndexOf("foreach ($rid in $Runtime)", StringComparison.Ordinal);
        Assert.True(runtimeLoopStart >= 0, "Expected 'foreach ($rid in $Runtime)' loop in scripts/build-msix.ps1.");
        string runtimeLoop = script[runtimeLoopStart..];

        Assert.Contains("Stavefall.App.deps.json", runtimeLoop, StringComparison.Ordinal);
        bool matchesDepsByFilename =
            runtimeLoop.Contains("GetFileName", StringComparison.Ordinal) ||
            runtimeLoop.Contains("Split-Path", StringComparison.Ordinal);
        Assert.True(matchesDepsByFilename, "Expected .winmd filtering to match Stavefall.App.deps.json entries by filename.");

        Match winmdStripMatch = WinmdStripPattern().Match(runtimeLoop);
        Assert.True(winmdStripMatch.Success, "Expected scripts/build-msix.ps1 to enumerate and remove unreferenced *.winmd files from $layout.");
        Assert.Matches(MicrosoftWinmdAssertionPattern(), runtimeLoop);

        Match makepriNewMatch = MakepriNewPattern().Match(runtimeLoop);
        Assert.True(makepriNewMatch.Success, "Expected makepri 'new' invocation inside runtime packaging loop.");

        Match makeappxPackMatch = MakeappxPackPattern().Match(runtimeLoop);
        Assert.True(makeappxPackMatch.Success, "Expected makeappx 'pack' invocation inside runtime packaging loop.");

        Assert.True(
            winmdStripMatch.Index < makepriNewMatch.Index,
            "Unreferenced .winmd files must be stripped before makepri generates resources.pri.");
        Assert.True(
            winmdStripMatch.Index < makeappxPackMatch.Index,
            "Unreferenced .winmd files must be stripped before makeappx packs the MSIX.");
    }

    [Fact]
    public void BuildMsixScript_RunsFullWackWithoutSuppressionAndValidatesPerTestResults()
    {
        string script = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "scripts", "build-msix.ps1"));

        Assert.DoesNotContain("-testid", script, StringComparison.OrdinalIgnoreCase);

        int runWackIndex = script.IndexOf("if ($RunWack)", StringComparison.Ordinal);
        Assert.True(runWackIndex >= 0, "Expected 'if ($RunWack)' block in scripts/build-msix.ps1.");
        string runWackBlock = script[runWackIndex..];

        Assert.Contains("appcert.exe", runWackBlock, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-appxpackagepath", runWackBlock, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("-reportoutputpath", runWackBlock, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OVERALL_RESULT", runWackBlock, StringComparison.Ordinal);

        Match appcertResetMatch = AppcertResetPattern().Match(runWackBlock);
        Assert.True(appcertResetMatch.Success, "Expected appcert.exe reset invocation in $RunWack block.");

        Match removeReportMatch = RemoveStaleWackReportPattern().Match(runWackBlock);
        Assert.True(removeReportMatch.Success, "Expected removal of any pre-existing $report file before running appcert.exe test.");

        Match appcertTestMatch = AppcertTestPattern().Match(runWackBlock);
        Assert.True(appcertTestMatch.Success, "Expected appcert.exe test invocation in $RunWack block.");

        Assert.True(
            appcertResetMatch.Index < removeReportMatch.Index && removeReportMatch.Index < appcertTestMatch.Index,
            "Any pre-existing WACK report ($report) must be removed after appcert.exe reset and before appcert.exe test.");

        Assert.Contains("REQUIREMENT", runWackBlock, StringComparison.Ordinal);
        Assert.Contains("TEST", runWackBlock, StringComparison.Ordinal);
        Assert.Contains("InnerText", runWackBlock, StringComparison.Ordinal);
        Assert.Matches(XmlMessageSelectPattern(), runWackBlock);
        Assert.Contains("88", runWackBlock, StringComparison.Ordinal);
        Assert.Contains("PASS", runWackBlock, StringComparison.Ordinal);
        Assert.Matches(StavefallDllCheckPattern(), runWackBlock);
        Assert.Contains("Stavefall.App.exe", runWackBlock, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ShellExecuteW", runWackBlock, StringComparison.Ordinal);
        Assert.Contains("throw", runWackBlock, StringComparison.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"\$[A-Z_]+\$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"Images\\(?<name>[A-Za-z0-9]+)\.png")]
    private static partial Regex ImagePattern();

    [GeneratedRegex(@"<indexer-config\b[^>]*type\s*=\s*(?:`|""|')resfiles(?:`|""|')", RegexOptions.IgnoreCase)]
    private static partial Regex ResfilesIndexerPattern();

    [GeneratedRegex(@"(?:\$makepri\b[\s\S]{0,400}(?:""|')?dump(?:""|')?\b|\b(?:""|')?dump(?:""|')?[\s\S]{0,400}\$makepri\b)", RegexOptions.IgnoreCase)]
    private static partial Regex MakepriDumpPattern();

    [GeneratedRegex(@"Images[\\/].*\.png", RegexOptions.IgnoreCase)]
    private static partial Regex DynamicManifestLogoExtractPattern();

    [GeneratedRegex(@"Get-ChildItem[^\r\n]*\.winmd[\s\S]{0,600}?Remove-Item", RegexOptions.IgnoreCase)]
    private static partial Regex WinmdStripPattern();

    [GeneratedRegex(@"Microsoft\.\*\.winmd|Microsoft\\\.\.\*\\\.winmd", RegexOptions.IgnoreCase)]
    private static partial Regex MicrosoftWinmdAssertionPattern();

    [GeneratedRegex(@"(?:""new""[\s\S]{0,250}\$makepri\b|\$makepri\b[\s\S]{0,250}""new"")", RegexOptions.IgnoreCase)]
    private static partial Regex MakepriNewPattern();

    [GeneratedRegex(@"(?:\$makeappx\b[\s\S]{0,250}""pack""|""pack""[\s\S]{0,250}\$makeappx\b)", RegexOptions.IgnoreCase)]
    private static partial Regex MakeappxPackPattern();

    [GeneratedRegex(@"(?:SelectNodes|GetElementsByTagName)")]
    private static partial Regex XmlMessageSelectPattern();

    [GeneratedRegex(@"Stavefall[^\r\n]*\.dll", RegexOptions.IgnoreCase)]
    private static partial Regex StavefallDllCheckPattern();

    [GeneratedRegex(@"appcert[\s\S]{0,160}""reset""", RegexOptions.IgnoreCase)]
    private static partial Regex AppcertResetPattern();

    [GeneratedRegex(@"Remove-Item[^\r\n]*\$report\b", RegexOptions.IgnoreCase)]
    private static partial Regex RemoveStaleWackReportPattern();

    [GeneratedRegex(@"appcert[\s\S]{0,160}""test""[\s\S]{0,160}-reportoutputpath[\s,""']+\$report\b", RegexOptions.IgnoreCase)]
    private static partial Regex AppcertTestPattern();
}
