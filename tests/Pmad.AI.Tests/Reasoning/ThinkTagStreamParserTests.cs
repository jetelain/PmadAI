using Pmad.AI.Reasoning;

namespace Pmad.AI.Tests.Reasoning;

public class ThinkTagStreamParserTests
{
    [Fact]
    public void ProcessChunk_SplitsSingleCharacterChunksAcrossOpenAndCloseTags()
    {
        var parser = new ThinkTagStreamParser();
        const string input = "Hello <think>plan step</think> world!";

        var reasoning = new List<string>();
        var text = new List<string>();
        foreach (var ch in input)
        {
            foreach (var (segment, isReasoning) in parser.ProcessChunk(ch.ToString()))
            {
                if (isReasoning) reasoning.Add(segment);
                else text.Add(segment);
            }
        }

        if (parser.Flush() is { } flushed)
        {
            if (flushed.IsReasoning) reasoning.Add(flushed.Text);
            else text.Add(flushed.Text);
        }

        Assert.Equal("plan step", string.Concat(reasoning));
        Assert.Equal("Hello  world!", string.Concat(text));
    }

    [Fact]
    public void ProcessChunk_HandlesCaseInsensitiveTagsAndEmptyAndMultipleBlocks()
    {
        var parser = new ThinkTagStreamParser();
        var segments = parser.ProcessChunk("<THINK></Think>A<think>r1</THINK>B<Think>r2</think>C");
        Assert.Null(parser.Flush());

        Assert.Equal(
            [("A", false), ("r1", true), ("B", false), ("r2", true), ("C", false)],
            segments);
    }

    [Fact]
    public void ProcessChunk_HandlesFalseAlarmPartialTagFollowedByRealTag()
    {
        var parser = new ThinkTagStreamParser();
        var s1 = parser.ProcessChunk("foo<thi");
        var s2 = parser.ProcessChunk("<think>bar</think>baz");

        var all = s1.Concat(s2).ToList();
        Assert.Null(parser.Flush());

        var text = string.Concat(all.Where(s => !s.IsReasoning).Select(s => s.Text));
        var reasoning = string.Concat(all.Where(s => s.IsReasoning).Select(s => s.Text));
        Assert.Equal("foo<thibaz", text);
        Assert.Equal("bar", reasoning);
    }

    [Fact]
    public void Flush_ReturnsUnclosedThinkContentAndTrailingPartialTag()
    {
        var partialParser = new ThinkTagStreamParser();
        var partialSegments = partialParser.ProcessChunk("hi <thi");
        Assert.Equal([("hi ", false)], partialSegments);
        Assert.Equal(("<thi", false), partialParser.Flush());

        var unclosedParser = new ThinkTagStreamParser();
        var unclosedSegments = unclosedParser.ProcessChunk("<think>partial</th");
        Assert.Equal([("partial", true)], unclosedSegments);
        Assert.Equal(("</th", true), unclosedParser.Flush());
    }
}
