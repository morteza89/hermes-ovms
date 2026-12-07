using HermesOvms.Setup;
using Xunit;

namespace HermesOvms.Setup.Tests;

public sealed class BoundedUiLogBufferTests
{
    [Fact]
    public void Append_TrimToBoundedCharacters_DropsOldestEntries()
    {
        var buffer = new BoundedUiLogBuffer(maxCharacters: 10);

        buffer.Append("abcd");
        buffer.Append("efgh");
        buffer.Append("ijkl");

        Assert.Equal("efghijkl", buffer.GetText());
        Assert.True(buffer.CharacterCount <= 10);
    }

    [Fact]
    public void AppendRange_BuildsStableCachedText()
    {
        var buffer = new BoundedUiLogBuffer(maxCharacters: 32);
        buffer.AppendRange(["line1\n", "line2\n"]);

        var first = buffer.GetText();
        var second = buffer.GetText();

        Assert.Equal("line1\nline2\n", first);
        Assert.Same(first, second);
    }

    [Fact]
    public void Append_SingleOversizedEntry_DoesNotGrowUnbounded()
    {
        var buffer = new BoundedUiLogBuffer(maxCharacters: 8);
        buffer.Append("0123456789");

        Assert.Equal(string.Empty, buffer.GetText());
        Assert.Equal(0, buffer.EntryCount);
        Assert.Equal(0, buffer.CharacterCount);
    }
}
