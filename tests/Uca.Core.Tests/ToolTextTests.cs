using System.Globalization;
using System.Text.Json;
using Uca.Core;

namespace Uca.Core.Tests;

public class ToolTextTests
{
    // The tool text may grow by at most this many calibrated tokens over the baseline (golden/tooltext.baseline.txt,
    // the text as it was before the move into Core). Every growth must be paid for by a saving listed in the ledger.
    // 40 until 2026-11-06, when the owner said accuracy outweighs these tokens: 80, every growth still in the ledger.
    const int Cap = 80;

    // Every change since the baseline, applied in order to the baseline text: why, old bytes, new bytes.
    // An edit to ToolText without its ledger row fails Golden; a row that grows the text must name what pays for it.
    static readonly (string Why, string Old, string New)[] Ledger =
    [
        ("saving: the condition grammar is written once, in wait; run points to it",
         "stopOnError:false. Condition: {window:{process,title~}} exists | {fg:{...}} | {gone:\"w9\"|{...}} | " +
         "{exists:{window?:\"w9\"|{...},role,name~,...}} | {text:\"Saved\",window?} | {stable:ms} | {any:[..]} | {all:[..]} | {not:{..}}",
         "stopOnError:false. cond: grammar in wait."),
        // P1.T18: the rows below spend the dedupe saving above on behaviour the model cannot guess.
        ("P1.T18 (pays: moved shell hint below): files and CLI go to the model's own shell first",
         "user's own sessions. Cheapest path first:", "user's own sessions. Files/CLI: your shell first. GUI, cheapest path:"),
        ("P1.T18 saving: the shell hint moved to the first line", " Files/shell: use your own tools.\n", "\n"),
        ("P1.T18 (pays: dedupe): wait results carry their evidence, so no observe after wait",
         "act/run results already show what changed", "act/run/wait results already show what changed"),
        ("P1.T18 (pays: dedupe): wait shows what matched",
         "new page heads): do not observe", "new page heads; wait: what matched): do not observe"),
        ("P1.T18 (pays: dedupe): observe's schema lists changes, which its description offers",
         "\"text\":{\"type\":\"boolean\"},\"full\"", "\"text\":{\"type\":\"boolean\"},\"changes\":{\"type\":\"boolean\"},\"full\""),
        ("P1.T18 (pays: dedupe): windows on other virtual desktops are read-only (OTHER_DESKTOP)",
         "Read UI state. No args: windows + active", "Read UI state. No args: windows (deskN: read-only) + active"),
        ("P1.T18 (pays: dedupe): text:true pages by char offset; changes:true returns only the diff",
         "text:true: text content of element/page.",
         "text:true: plain text (offset = char). changes:true: only what changed since your last look."),
        ("P1.T18 (pays: dedupe): a press needs an element ref or at:[x,y], never a bare window",
         "select/focus on a target;", "select/focus on a ref (or w9/c7 + at);"),
        ("P1.T18 (pays: dedupe): a partial Start-menu name works when unique (else AMBIGUOUS_TARGET)",
         "app = Start-menu name, exe", "app = Start-menu name or unique part, exe"),
        ("P1.T18 (pays: dedupe): element/tab scopes, new:true and changed conditions",
         "{exists:{window?:\"w9\"|{...},role,name~,...}} | {text:\"Saved\",window?} | {stable:ms}",
         "{exists:{window?:\"w9\"|\"w9.e4\"|\"t3\"|{...},role,name~,...,new?}} | {text:\"Saved\",window?,new?} | " +
         "{changed:\"w9\"|\"w9.e4\"|\"t3\",role?} | {stable:ms}"),
        ("P1.T18 (pays: dedupe): what new:true means", "{not:{..}}", "{not:{..}}. new:true = appeared during the wait"),
        ("P1.T18 (pays: dedupe, and 'works when covered'): covered/protected windows may refuse (OCCLUDED, " +
         "CAPTURE_BLOCKED); screen is your window's monitor",
         "Screenshot of a window (works when covered), element, region or screen, for UI observe cannot read.",
         "Screenshot of a window, element, region or screen (your window's monitor), for UI observe cannot read; " +
         "covered/protected windows may refuse."),
        // Batch 3: output forms the model meets in observe and cannot guess (within the cap, nothing left to dedupe).
        ("P3.T5 (pays: cap): observe shows canvas/RDP text as OCR refs, capture is for what it still cannot read",
         "and costs far less than screenshots. Only UI that observe cannot read (canvas, games) →",
         "and costs far less than screenshots; canvas text shows as \"eN … ocr\" refs. Else (games) →"),
        ("P3.T8 (pays: cap): folded lists say how to read them, and an explicit max shows every line",
         "interactive elements. query: search.",
         "interactive elements; lists fold (\"+N folded (observe eN)\"; max:N unfolds). query: search."),
        ("P3.T9 (pays: cap, and a turn per item read): a plan's read takes every match and can show what it read",
         "prop?:value|name|text,as:\"x\"}", "prop?:value|name|text,as?:\"x\",all?,show?}"),
        ("saving: \"in one call\" already says there are no model round trips",
         "Run steps locally in one call (no model round trips).", "Run steps locally in one call."),
        ("saving: how act acts is said once, in the closing paragraph (background UIA, keys behind the user's " +
         "window, real mouse in front)",
         "acts by ref or selector: UIA patterns first, real mouse/keys as fallback.", "acts by ref or selector."),
        ("saving: the instructions already say to act on \"c7.o3\" or c7 + at", " (cheap). Returns ref c7 for act.", " (cheap)."),
        ("P3.T9 (pays: the three savings above, and a turn per item): a plan acts on every match of a query",
         "{retry:n,steps:[..],delayMs?} | {read:",
         "{retry:n,steps:[..],delayMs?} | {foreach:{target|window+query},steps:[..]} (${item}=ref) | {read:"),
        ("measured 2026-11-06 (pays: cap): a browser tab wholly covered by other windows is hidden to the browser, which " +
         "drops real input to it, so real keys there show its window for a moment too, not only mouse input",
         "keyboard behind the user's window. Only real mouse input (canvas spots, hover, drag) brings the window to the\n" +
         "front for a moment: prefer refs.",
         "keyboard behind the user's window. Real mouse input (canvas spots, hover, drag) and real keys into a browser tab\n" +
         "covered by other windows (browsers drop input to hidden pages) bring the window to the front for a moment: prefer refs."),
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

    // The grammar in wait promises these forms (P1.T18): each must parse to what it says, or the text lies.
    [Theory]
    [InlineData("{\"exists\":{\"window\":\"w9.e4\",\"role\":\"listitem\",\"new\":true}}", ConditionKind.Exists, true)]
    [InlineData("{\"exists\":{\"window\":\"t3\",\"name~\":\"Pay\"}}", ConditionKind.Exists, false)]
    [InlineData("{\"text\":\"Saved\",\"window\":\"t3\",\"new\":true}", ConditionKind.Text, true)]
    [InlineData("{\"changed\":\"w9.e4\",\"role\":\"text\"}", ConditionKind.Changed, false)]
    [InlineData("{\"changed\":\"t3\"}", ConditionKind.Changed, false)]
    public void DocumentedConditionFormsParse(string json, ConditionKind kind, bool isNew)
    {
        Assert.Contains("{changed:\"w9\"|\"w9.e4\"|\"t3\",role?}", Current());
        using var doc = JsonDocument.Parse(json);
        var spec = ConditionSpec.Parse(doc.RootElement);
        Assert.Equal(kind, spec.Kind);
        Assert.Equal(isNew, spec.New);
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
