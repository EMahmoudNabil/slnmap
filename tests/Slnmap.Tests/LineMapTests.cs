using Slnmap.Core.Freshness;
using Slnmap.Core.Graph;
using Xunit;

namespace Slnmap.Tests;

/// <summary>
/// The line fingerprints and the map from recorded lines to current ones: an offset on a line that is still
/// there is exact whatever happened around it, and one on an edited line is found by name or reported as gone.
/// </summary>
public sealed class LineMapTests
{
    private static readonly string Before = """
        public class Orders
        {
            public void Load()
            {
                Read();
            }

            public void Save()
            {
                Write();
            }
        }
        """.ReplaceLineEndings("\n");

    [Theory]
    [InlineData("")]
    [InlineData("one line")]
    [InlineData("a\nb\n")]
    [InlineData("a\r\nb\r\n\r\nc")]
    [InlineData("mixed\nends\r\nhere\r")]
    public void Fingerprints_GiveBackTheLinesOfTheText(string text) =>
        Assert.Equal(LineFingerprints.Split(text), LineFingerprints.Read(LineFingerprints.Of(text)));

    [Fact]
    public void AnUneditedText_HasNoChangedLines_AndEveryOffsetStays()
    {
        var map = LineMap.Create(LineFingerprints.Of(Before), Before);

        Assert.Empty(map.ChangedLines());
        Assert.All(Enumerable.Range(0, Before.Length), at => Assert.Equal(at, map.Offset(at)));
    }

    [Fact]
    public void OtherLineEndings_AreNotAChange()
    {
        string unix = Before.ReplaceLineEndings("\n"), windows = Before.ReplaceLineEndings("\r\n");
        var map = LineMap.Create(LineFingerprints.Of(unix), windows);

        Assert.Empty(map.ChangedLines());
        Assert.Equal(windows.IndexOf("Save", StringComparison.Ordinal), map.Offset(unix.IndexOf("Save", StringComparison.Ordinal)));
    }

    [Fact]
    public void LinesAddedAbove_MoveTheOffset()
    {
        string now = "using System;\n// a note\n" + Before.Replace("    public void Save", "    // saves\n    public void Save", StringComparison.Ordinal);
        var map = LineMap.Create(LineFingerprints.Of(Before), now);

        Assert.Equal(now.IndexOf("Save", StringComparison.Ordinal), map.Offset(Before.IndexOf("Save", StringComparison.Ordinal)));
        Assert.Equal(["using System;", "// a note", "    // saves"], map.ChangedLines().Select(static l => l.Text));
    }

    [Fact]
    public void AnEditedDeclaration_IsFoundByItsName_AndEndsWhereItEndsNow()
    {
        string now = Before.Replace("public void Save()", "public async Task Save(int id)", StringComparison.Ordinal).Replace("Write();", "Write(id);\n        Log();", StringComparison.Ordinal);
        var map = LineMap.Create(LineFingerprints.Of(Before), now);
        int start = Before.IndexOf("Save", StringComparison.Ordinal);
        int end = Before.IndexOf('}', start) + 1;

        var span = map.Declaration(new SourceSpan(start, end), "Save");

        Assert.Equal(now.IndexOf("Save", StringComparison.Ordinal), span?.Start);
        Assert.Equal(now.IndexOf('}', span!.Value.Start) + 1, span.Value.End);
        Assert.Null(map.Offset(start));
    }

    [Fact]
    public void ARenamedOrRemovedDeclaration_IsGone()
    {
        int start = Before.IndexOf("Save", StringComparison.Ordinal);
        var span = new SourceSpan(start, Before.IndexOf('}', start) + 1);

        Assert.Null(LineMap.Create(LineFingerprints.Of(Before), Before.Replace("Save", "Store", StringComparison.Ordinal)).Declaration(span, "Save"));
        Assert.Null(LineMap.Create(LineFingerprints.Of(Before), "public class Orders { }").Declaration(span, "Save"));
    }

    [Fact]
    public void AReferenceInTheHeaderOfADeclaration_IsFound_AndItsOwnNameIsNot()
    {
        const string Text = "class A\n{\n    [Checked]\n    public Order Order(\n        Money price)\n    {\n    }\n}";
        int start = Text.IndexOf("Order(", StringComparison.Ordinal);
        var span = new SourceSpan(start, Text.LastIndexOf("    }", StringComparison.Ordinal) + 5);
        var map = LineMap.Create(LineFingerprints.Of(Text), Text);

        Assert.Equal(Text.IndexOf("Checked", StringComparison.Ordinal), map.IndexOfReference("Checked", span));
        Assert.Equal(Text.IndexOf("Order Order", StringComparison.Ordinal), map.IndexOfReference("Order", span));
        Assert.Equal(Text.IndexOf("Money", StringComparison.Ordinal), map.IndexOfReference("Money", span));
        Assert.Equal(-1, map.IndexOfReference("Mone", span));

        string only = Text.Replace("public Order Order", "public void Order", StringComparison.Ordinal);
        Assert.Equal(-1, LineMap.Create(LineFingerprints.Of(only), only).IndexOfReference("Order", new SourceSpan(only.IndexOf("Order(", StringComparison.Ordinal), only.Length)));
    }

    /// <summary>Random edits of known effect: every line that is still there has to be found, at its exact place.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomEdits_EveryUniqueLineThatStayed_IsFoundExactly(int seed)
    {
        var random = new Random(seed);
        for (int round = 0; round < 100; round++)
        {
            var before = Enumerable.Range(0, random.Next(1, 120))
                .Select(i => random.Next(3) switch { 0 => "        }", 1 => string.Empty, _ => $"        call number {i};" }).ToList();
            var now = before.Select(static (text, i) => (Text: text, From: i)).ToList();
            for (int edit = random.Next(1, 8); edit > 0; edit--)
            {
                int at = random.Next(now.Count + 1);
                if (random.Next(2) == 0 || at == now.Count)
                {
                    now.InsertRange(at, Enumerable.Range(0, random.Next(1, 6)).Select(_ => (random.Next(2) == 0 ? "        }" : $"        added {random.Next()};", -1)));
                }
                else
                {
                    now.RemoveRange(at, Math.Min(random.Next(1, 6), now.Count - at));
                }
            }

            string old = string.Join('\n', before), text = string.Join('\n', now.Select(static l => l.Text));
            var map = LineMap.Create(LineFingerprints.Of(old), text);
            var starts = LineFingerprints.Split(text);
            var oldStarts = LineFingerprints.Split(old);
            var stayed = now.Select(static (line, i) => (line.From, Now: i)).Where(static l => l.From >= 0).ToDictionary(static l => l.From, static l => l.Now);
            for (int i = 0; i < before.Count; i++)
            {
                if (before[i].Contains("call", StringComparison.Ordinal))
                {
                    int? expected = stayed.TryGetValue(i, out int line) ? starts[line].Start + 8 : null;
                    Assert.Equal(expected, map.Offset(oldStarts[i].Start + 8));
                }
            }
        }
    }
}
