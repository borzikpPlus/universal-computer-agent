using System.Globalization;
using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

public class ToolTextTests
{
    // The tool text may grow by at most this many calibrated tokens over the baseline (golden/tooltext.baseline.txt,
    // the text as it was before the move into Core). Every growth must be paid for by a saving listed in the ledger.
    const int Cap = 40;

    // Every change since the baseline, applied in order to the baseline text: why, old bytes, new bytes.
    // An edit to ToolText without its ledger row fails Golden; a row that grows the text must name what pays for it.
    static readonly (string Why, string Old, string New)[] Ledger =
    [
        ("saving: the condition grammar is written once, in wait; run points to it",
         "stopOnError:false. Condition: {window:{process,title~}} exists | {fg:{...}} | {gone:\"w9\"|{...}} | " +
         "{exists:{window?:\"w9\"|{...},role,name~,...}} | {text:\"Saved\",window?} | {stable:ms} | {any:[..]} | {all:[..]} | {not:{..}}",
         "stopOnError:false. cond: grammar in wait."),
    ];

    static string Baseline() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "golden", "tooltext.baseline.txt")).ReplaceLineEndings("\n");

    static string Current(string workflows = "") => ToolText.Canonical(ToolText.Render(workflows));

    [Fact]
    public void GoldenBaselinePlusLedgerIsTheCurrentText()
    {
        var text = Baseline();
        foreach (var (why, old, @new) in Ledger)
        {
            int at = text.IndexOf(old, StringComparison.Ordinal);
            Assert.True(at >= 0 && text.IndexOf(old, at + 1, StringComparison.Ordinal) < 0, $"ledger row must match exactly once: {why}");
            text = text.Replace(old, @new, StringComparison.Ordinal);
        }
        Assert.Equal(text, Current());
    }

    [Fact]
    public void StaysWithinTokenBudget()
    {
        int baseline = Tokens.Estimate(Baseline()), now = Tokens.Estimate(Current());
        int ledger = Ledger.Sum(r => Tokens.Estimate(r.New) - Tokens.Estimate(r.Old));
        Assert.True(now <= baseline + Cap, $"tool text {now} tokens > baseline {baseline} + {Cap}");
        Assert.True(ledger <= Cap, $"ledger rows add {ledger} tokens > {Cap}");
    }

    [Fact]
    public void TwoRendersAreByteIdentical()
    {
        var first = Current(" Saved: a(x)");
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR"); // culture-sensitive formatting must not leak in
            Assert.Equal(first, Current(" Saved: a(x)"));
        }
        finally { CultureInfo.CurrentCulture = culture; }
        Assert.Equal(first, Current(" Saved: a(x)"));
    }

    [Fact]
    public void MidSessionWorkflowSaveLeavesTheSessionBytesUnchanged()
    {
        var saved = "";
        var session = new SessionToolText(() => saved);
        var before = ToolText.Canonical(session.Defs);
        saved = " Saved: login(user)";
        Assert.Equal(before, ToolText.Canonical(session.Defs));
        // The next session sees the save.
        Assert.Contains("login(user)", ToolText.Canonical(new SessionToolText(() => saved).Defs));
    }

    [Fact]
    public void SchemasAreValidMinifiedJsonAndInstructionsUseLf()
    {
        foreach (var d in ToolText.Render())
        {
            using var doc = JsonDocument.Parse(d.Schema);
            Assert.Equal(d.Schema, ToolText.Minify(d.Schema));
            Assert.DoesNotContain('%', d.Schema); // placeholders substituted
        }
        Assert.DoesNotContain('\r', ToolText.Instructions);
    }

    [Fact]
    public void MinifyKeepsStringContent() =>
        Assert.Equal("{\"a b\":\"x\\\" { y\",\"n\":[1,2]}", ToolText.Minify("{ \"a b\" : \"x\\\" { y\",\n \"n\": [1, 2] }"));
}

public class TokenTests
{
    // Synthetic per-script samples for the one-time calibration of the ratios in Tokens (no real user content).
    public static readonly string[] Samples =
    [
        "Click the Save button in the toolbar and wait until the window title changes.",
        "Нажмите кнопку «Сохранить» на панели инструментов и дождитесь смены заголовка окна.",
        "{\"type\":\"object\",\"properties\":{\"target\":{\"type\":\"string\"}}}",
        "⟦untrusted⟧ → ≥ Δ — ⟦/untrusted⟧",
    ];

    [Fact]
    public void EmptyIsZero() => Assert.Equal(0, Tokens.Estimate(""));

    [Fact]
    public void CyrillicAndMultiByteSymbolsCostMoreThanFlatCharsPerToken()
    {
        Assert.True(Tokens.Estimate(Samples[1]) > Samples[1].Length / 3.5);
        Assert.True(Tokens.Estimate(Samples[3]) > Samples[3].Length / 3.5);
        Assert.True(Tokens.Estimate("⟦⟧") >= 2); // a fence character is never cheaper than one token
        // Per char: Latin < Cyrillic < ASCII symbols < other non-ASCII.
        Assert.True(Tokens.Estimate(new string('a', 90)) < Tokens.Estimate(new string('я', 90)));
        Assert.True(Tokens.Estimate(new string('я', 90)) < Tokens.Estimate(new string('{', 90)));
        Assert.True(Tokens.Estimate(new string('{', 90)) < Tokens.Estimate(new string('→', 90)));
    }

    [Fact]
    public void LatinLettersBeyondAsciiCountAsLatin() =>
        Assert.Equal(Tokens.Estimate("cafe resume"), Tokens.Estimate("café résumé"));
}
