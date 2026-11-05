using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>The gate judges the plan the executor runs, not the word the agent typed.</summary>
public class LaunchTests
{
    static readonly (string Name, string Path)[] StartMenu =
    [
        ("Deploy Tools", @"C:\tools\deploy.bat"),
        ("Dota 2", "steam://rungameid/570"),
        ("Notepad++", @"C:\Program Files\Notepad++\notepad++.exe"),
        ("Python 3.12 (64-bit)", @"C:\Python312\python.exe"),
        ("Python 3.12 Manuals", @"C:\Python312\Doc\python3120.chm"),
        ("Calculator", "Microsoft.WindowsCalculator_8wekyb3d8bbwe!App"),
        ("Windows PowerShell", @"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe"),
        ("notepad", @"C:\Users\me\notepad-wrapper.cmd"),
        ("Foo: Bar", @"C:\Foo\bar.exe"),
    ];

    static readonly Dictionary<string, string> OnPath = new(StringComparer.OrdinalIgnoreCase)
    {
        ["python"] = @"C:\Python312\python.exe",
        ["notepad"] = @"C:\Windows\System32\notepad.exe",
        ["build"] = @"C:\tools\build.cmd",
    };

    static LaunchPlan Plan(string app, string? args = null, Func<string, string?>? file = null) =>
        LaunchResolver.Resolve(app, args, () => StartMenu, c => OnPath.GetValueOrDefault(c), file ?? (_ => null));

    static Verdict Judge(string app, string? args = null) => RiskClassifier.Classify(Plan(app, args).Context());

    [Fact]
    public void PartialStartMenuMatchIsJudgedAsItsEntry()
    {
        var plan = Plan("deploy");
        Assert.True(plan.AppsFolder);
        Assert.Equal(@"C:\tools\deploy.bat", plan.Target);
        Assert.Equal("Deploy Tools", plan.Entry);
        Assert.Equal(Kinds.Command, Judge("deploy").Kind); // the word "deploy" alone would pass as R2
    }

    [Fact]
    public void PartialMatchOnALinkIsJudgedAsTheLink() => Assert.Equal(Kinds.Command, Judge("dota").Kind);

    [Fact]
    public void PartialMatchOnAnOrdinaryAppStaysAutomatic()
    {
        var plan = Plan("notepad+");
        Assert.Equal("notepad++", plan.App);
        Assert.Equal(Risk.R2, RiskClassifier.Classify(plan.Context()).Risk);
    }

    [Fact]
    public void SeveralPartialMatchesAreRefusedBeforeTheGate()
    {
        var ex = Assert.Throws<UcaException>(() => Plan("python 3.12"));
        Assert.Equal(ErrorCodes.AmbiguousTarget, ex.Code);
        Assert.Contains("Python 3.12 Manuals", ex.Context);
    }

    [Fact]
    public void ExactStartMenuNameWinsOverPathAsTheExecutorRunsIt()
    {
        // The gate used to judge PATH's notepad.exe while the executor started this Start-menu entry.
        var plan = Plan("Notepad");
        Assert.True(plan.AppsFolder);
        Assert.Equal(@"C:\Users\me\notepad-wrapper.cmd", plan.Target);
        Assert.Equal(Risk.R3, RiskClassifier.Classify(plan.Context()).Risk);
    }

    [Fact]
    public void PathCommandIsNotPartiallyMatched()
    {
        var plan = Plan("python");
        Assert.False(plan.AppsFolder);
        Assert.Equal(@"C:\Python312\python.exe", plan.Target);
        Assert.Equal(Kinds.Command, Judge("python", "-c \"import os\"").Kind);
        Assert.Equal(Kinds.Command, Judge("build").Kind); // a .cmd script found on PATH
    }

    [Fact]
    public void StartMenuEntryWithArgumentsRunsTheNameWithThem()
    {
        var plan = Plan("notepad", @"C:\notes.txt");
        Assert.False(plan.AppsFolder);
        Assert.Equal(@"C:\Windows\System32\notepad.exe", plan.Target);
        Assert.Equal(@"C:\notes.txt", plan.Args);
    }

    [Fact]
    public void AppsFolderEntriesTakeNoArgumentsAndAreJudgedWithout()
    {
        var plan = Plan("Windows PowerShell");
        Assert.True(plan.AppsFolder);
        Assert.Null(plan.Args);
        Assert.Equal("powershell", plan.App);
        Assert.Equal(Risk.R2, RiskClassifier.Classify(plan.Context()).Risk); // a shell with nothing to run
        Assert.Null(Plan("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", "--evil").Args);
    }

    [Theory]
    [InlineData(@"C:\Users\me\run.bat", Risk.R3)]
    [InlineData("ms-settings:privacy", Risk.R3)]
    [InlineData("https://example.com", Risk.R2)]
    [InlineData("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", Risk.R2)]
    public void PathsLinksAndAumidsNeverEnumerateTheStartMenu(string app, Risk risk)
    {
        var plan = LaunchResolver.Resolve(app, null, () => throw new InvalidOperationException("enumerated"), _ => null, _ => null);
        Assert.Equal(app, plan.Target);
        Assert.Equal(risk, RiskClassifier.Classify(plan.Context()).Risk);
    }

    [Fact]
    public void ExistingFileIsJudgedByItsFullPath()
    {
        var plan = Plan("setup.msi", file: f => f == "setup.msi" ? @"C:\work\setup.msi" : null);
        Assert.Equal(@"C:\work\setup.msi", plan.Target);
        Assert.Equal(Kinds.Command, RiskClassifier.Classify(plan.Context()).Kind);
    }

    [Fact]
    public void NameWithAColonIsAStartMenuNameNotALink() => Assert.Equal(@"C:\Foo\bar.exe", Plan("Foo: Bar").Target);

    [Fact]
    public void UnknownNameRunsAsTyped()
    {
        var plan = Plan("wordpad", "x.txt");
        Assert.False(plan.AppsFolder);
        Assert.Equal("wordpad", plan.Target);
    }
}
