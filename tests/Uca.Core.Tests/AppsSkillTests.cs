using Uca.Core;

namespace Uca.Core.Tests;

public class AppsSkillTests
{
    static readonly string Md = AppsSkill.Render("1.2.3");

    [Fact]
    public void StartsWithFrontmatterNamingTheSkill()
    {
        var lines = Md.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        Assert.Equal("---", lines[0]);
        Assert.Equal("name: uca-apps", lines[1]);
        Assert.StartsWith("description: ", lines[2]);
        Assert.Equal("---", lines[3]);
        Assert.StartsWith(AppsSkill.Marker, lines[4]);
        Assert.Contains("(UCA 1.2.3)", lines[4]);
    }

    [Fact]
    public void DescriptionIsOneLineWithinClaudeCodesLimit()
    {
        var desc = Md.Split('\n')[2].TrimEnd('\r')["description: ".Length..];
        Assert.InRange(desc.Length, 100, 1024);
        // One YAML plain scalar: ": " would start a mapping and " #" a comment.
        Assert.DoesNotContain(": ", desc);
        Assert.DoesNotContain(" #", desc);
        Assert.Matches("^[A-Za-z]", desc);
    }

    [Fact]
    public void NoPlaceholderLeftAndNoIndentLeak()
    {
        Assert.DoesNotContain("{{", Md);
        Assert.DoesNotContain("\n        ", Md.Replace("\r", "")); // the raw literal's indentation is stripped
    }

    [Theory]
    [InlineData("Office through COM")]
    [InlineData("VBoxManage")]
    [InlineData("Shell.Application")]
    [InlineData("close to taskbar")]
    [InlineData("accessibilitySupport")]
    public void CoversTheRoadmapTopics(string topic) => Assert.Contains(topic, Md);

    /// <summary>The acceptance's "no user content": the template is fixed, nothing of this machine or user is put in.</summary>
    [Fact]
    public void NoUserContent()
    {
        Assert.DoesNotContain(Environment.UserName, Md, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, Md, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\Users", Md, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Md, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(AppsSkill.Render("1.2.3"), Md); // deterministic
    }

    [Fact]
    public void VersionCannotBreakTheMarkerComment()
    {
        var md = AppsSkill.Render("9 --> <script>\n---");
        var marker = md.Split('\n')[4];
        Assert.EndsWith("-->", marker.TrimEnd('\r'));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(marker, "-->"));
    }

    [Fact]
    public void LfLineEnds() => Assert.DoesNotContain("\r", Md);

    /// <summary>Reading must never run a document's macros or close what the user has open.</summary>
    [Fact]
    public void OfficeReadsAreSafe()
    {
        var office = Md[Md.IndexOf("## Office", StringComparison.Ordinal)..Md.IndexOf("## VirtualBox", StringComparison.Ordinal)];
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(office, @"AutomationSecurity = 3").Count); // Excel, Word, PowerPoint
        Assert.Contains("already has open", office);
        Assert.Contains("never close it", office);
        Assert.DoesNotContain("$w.Documents.Open", office); // the user's own instance never opens files
    }

    [Fact]
    public void DestructiveVmCommandsOnlyWhenAsked()
    {
        var vm = Md[Md.IndexOf("## VirtualBox", StringComparison.Ordinal)..Md.IndexOf("## Explorer", StringComparison.Ordinal)];
        var asked = vm[vm.IndexOf("Only when the user asked", StringComparison.Ordinal)..];
        foreach (var cmd in new[] { "snapshot <vm> restore", "snapshot delete", "unregistervm --delete", "poweroff" })
            Assert.Contains(cmd, asked);
    }

    [Fact]
    public void WritesOnlyAMissingOrStillGeneratedFile()
    {
        Assert.True(AppsSkill.ShouldWrite(null));
        Assert.True(AppsSkill.ShouldWrite(AppsSkill.Render("0.9.0")));
        Assert.False(AppsSkill.ShouldWrite("---\nname: uca-apps\n---\nmy own notes"));
        Assert.False(AppsSkill.ShouldWrite(""));
    }
}
