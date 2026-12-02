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

        string mainWindow = File.ReadAllText(Path.Combine(E2ERepoPaths.RepoRoot, "src", "Stavefall.App", "MainWindow.axaml"));
        Assert.Contains("Icon=\"avares://Stavefall.App/Assets/stavefall.ico\"", mainWindow, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"\$[A-Z_]+\$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex(@"Images\\(?<name>[A-Za-z0-9]+)\.png")]
    private static partial Regex ImagePattern();
}
