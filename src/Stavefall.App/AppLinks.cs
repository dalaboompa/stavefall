using System.Reflection;

namespace Stavefall.App;

/// <summary>
/// Public web addresses shown in the app. They point at the project's GitHub Pages site (built from <c>docs/</c>), so
/// the privacy policy and support pages stay in version control next to the code they describe.
/// </summary>
internal static class AppLinks
{
    /// <summary>GitHub repository that hosts the source and the Pages site.</summary>
    public static readonly Uri Repository = new("https://github.com/dalaboompa/stavefall");

    /// <summary>Privacy policy (also entered in Partner Center).</summary>
    public static readonly Uri PrivacyPolicy = new("https://dalaboompa.github.io/stavefall/privacy/");

    /// <summary>Support page: troubleshooting and how to report a problem.</summary>
    public static readonly Uri Support = new("https://dalaboompa.github.io/stavefall/support/");

    /// <summary>Resource name of the embedded third-party licence notices.</summary>
    internal const string ThirdPartyNoticesResource = "Stavefall.ThirdPartyNotices.md";

    /// <summary>Reads the third-party licence notices embedded in the app assembly.</summary>
    public static string ReadThirdPartyNotices()
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ThirdPartyNoticesResource);
        if (stream is null)
        {
            return "Third-party notices are not available in this build.";
        }
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
