using System.Text.RegularExpressions;

namespace SecurityPolicy.UnitTests.Phase6;

/// <summary>
/// Guards the Phase 6 fix P6-D06 (pages scrolled horizontally on phones and tablets). The behaviour itself was verified in
/// Microsoft Edge at 390/820/1440 px (docs/evaluation/phase-6/browser); these checks stop the three rules from being reverted.
/// </summary>
public sealed class ResponsiveLayoutCssTests
{
    private static readonly string Css = File.ReadAllText(FindSiteCss());

    [Fact]
    public void TableWrapperContainsAbsolutelyPositionedHelpers()
    {
        // .visually-hidden is position:absolute; without a positioned scroll container it escapes and widens the page.
        Assert.Matches(new Regex(@"^\.table-wrap \{[^}]*position: relative;[^}]*overflow-x: auto;", RegexOptions.Multiline), Css);
    }

    [Fact]
    public void SingleColumnGridTracksCanShrinkBelowTheirContent()
    {
        Assert.Matches(new Regex(@"^\.grid-2 \{ grid-template-columns: minmax\(0, 1fr\); \}", RegexOptions.Multiline), Css);
        Assert.Matches(new Regex(@"^\.grid-main \{ grid-template-columns: minmax\(0, 1fr\); \}", RegexOptions.Multiline), Css);
        Assert.Matches(new Regex(@"\.grid-2 \{ grid-template-columns: minmax\(0, 1fr\) minmax\(0, 1fr\); \}"), Css);
    }

    [Fact]
    public void CardHeadersWrapOnNarrowScreens()
    {
        Assert.Matches(new Regex(@"^\.card-header \{ display: flex; flex-wrap: wrap;", RegexOptions.Multiline), Css);
    }

    private static string FindSiteCss()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "src", "SecurityPolicy.Web", "wwwroot", "css", "site.css");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("site.css not found above the test output directory.");
    }
}
