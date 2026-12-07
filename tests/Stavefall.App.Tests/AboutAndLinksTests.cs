using Stavefall.App;
using Xunit;

namespace Stavefall.Core.Tests;

public sealed class AboutAndLinksTests
{
    [Fact]
    public void ThirdPartyNotices_AreEmbeddedInTheApp()
    {
        string notices = AppLinks.ReadThirdPartyNotices();

        Assert.Contains("Microsoft.WindowsAppSDK", notices, StringComparison.Ordinal);
        Assert.Contains("SkiaSharp.Views.WinUI", notices, StringComparison.Ordinal);
        Assert.Contains("Bravura", notices, StringComparison.Ordinal);
        Assert.Contains("SIL Open Font License", notices, StringComparison.Ordinal);
    }

    [Fact]
    public void PublicLinks_UseHttps_AndMatchThePagesSiteInDocs()
    {
        Uri[] links = [AppLinks.Repository, AppLinks.PrivacyPolicy, AppLinks.Support];
        Assert.All(links, uri => Assert.Equal(Uri.UriSchemeHttps, uri.Scheme));

        // docs/*.md are published by GitHub Pages; their permalinks must match the URLs the app opens.
        string docs = Path.Combine(TestRepoPaths.GetRepoRoot(), "docs");
        Assert.Contains($"permalink: {AppLinks.PrivacyPolicy.AbsolutePath["/stavefall".Length..]}", File.ReadAllText(Path.Combine(docs, "privacy.md")), StringComparison.Ordinal);
        Assert.Contains($"permalink: {AppLinks.Support.AbsolutePath["/stavefall".Length..]}", File.ReadAllText(Path.Combine(docs, "support.md")), StringComparison.Ordinal);
    }
}
