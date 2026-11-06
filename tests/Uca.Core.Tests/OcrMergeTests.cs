using Uca.Core;

namespace Uca.Core.Tests;

/// <summary>ru/en OCR merge (rule unchanged since CaptureService) and the split of far-apart words into columns.</summary>
public class OcrMergeTests
{
    static OcrRead Line(params (string Text, int X, int W)[] words)
    {
        var ws = words.Select(w => (w.Text, new Rect(w.X, 100, w.W, 20))).ToList();
        int l = words.Min(w => w.X), r = words.Max(w => w.X + w.W);
        return new(string.Join(' ', words.Select(w => w.Text)), new Rect(l, 100, r - l, 20), ws);
    }

    [Fact]
    public void CyrillicRuleIsUnchanged()
    {
        Assert.True(OcrMerge.LooksRussian("Привет мир"));
        Assert.False(OcrMerge.LooksRussian("Ореп")); // Latin look-alikes only
        Assert.False(OcrMerge.LooksRussian("123 !"));
        Assert.True(OcrMerge.LooksRussian("Open файл")); // enough letters only Cyrillic has
    }

    [Fact]
    public void LatinLinesTakeTheEnglishRead()
    {
        var ru = new[] { Line(("Ореп", 10, 40)), Line(("Привет", 10, 60)) };
        var en = new[] { Line(("Open", 10, 40)) };
        var merged = OcrMerge.Merge(ru, en);
        Assert.Equal(["Open", "Привет"], merged.Select(m => m.Text));
        Assert.Equal(["Open"], OcrMerge.Merge([], en).Select(m => m.Text)); // no ru engine: the English read as is
    }

    [Fact]
    public void FarApartWordsSplitIntoColumns()
    {
        // "Имя  Анна" next to each other stay one line; a value 300 px away (15 line heights) is a column of its own.
        var row = Line(("Имя", 10, 40), ("Анна", 60, 50), ("Изменить", 400, 90));
        var parts = OcrMerge.SplitColumns([row]);
        Assert.Equal(["Имя Анна", "Изменить"], parts.Select(p => p.Text));
        Assert.Equal(new Rect(10, 100, 100, 20), parts[0].Box);
        Assert.Equal(new Rect(400, 100, 90, 20), parts[1].Box);
        var tight = Line(("Сохранить", 10, 90), ("как", 105, 30));
        Assert.Same(tight, OcrMerge.SplitColumns([tight]).Single()); // no gap: the engine's own line
    }

    static OcrRead Tall(int h, params (string Text, int X, int W)[] words)
    {
        var ws = words.Select(w => (w.Text, new Rect(w.X, 100, w.W, h))).ToList();
        int l = words.Min(w => w.X), r = words.Max(w => w.X + w.W);
        return new(string.Join(' ', words.Select(w => w.Text)), new Rect(l, 100, r - l, h), ws);
    }

    [Theory]
    [InlineData(16, 20)] // ru splits the row (45 px > 2.5 x 16), en does not (< 2.5 x 20)
    [InlineData(20, 16)] // the reverse
    public void EnginesThatSplitDifferentlyNeitherDuplicateNorLose(int ruH, int enH)
    {
        var ru = new[] { Tall(ruH, ("Ореп", 10, 40), ("Ѕаvе", 95, 40)) }; // Latin read by the ru engine as look-alikes
        var en = new[] { Tall(enH, ("Open", 10, 40), ("Save", 95, 40)) };
        var merged = OcrMerge.Merge(ru, en).Select(m => m.Text).ToList();
        Assert.Equal(ruH == 16 ? ["Open", "Save"] : ["Open Save"], merged);
    }

    [Fact]
    public void ColumnsMergeOnTheirOwn()
    {
        // The ru engine joined a Latin label and a Russian value across the row; each column picks its own read.
        var ru = new[] { Line(("Ореп", 10, 40), ("Привет", 500, 60)) };
        var en = new[] { Line(("Open", 10, 40), ("Npnbet", 500, 60)) };
        Assert.Equal(["Open", "Привет"], OcrMerge.Merge(ru, en).Select(m => m.Text));
    }
}
