using RevitWrite.Protocol;

namespace RevitWrite.Tests;

public class FramingTests
{
    [Fact]
    public async Task Round_trips_unicode_and_large_payloads()
    {
        var text = "{\"note\":\"Fire door - 30 min / ½ hour ✓\",\"pad\":\"" + new string('x', 300_000) + "\"}";
        using var ms = new MemoryStream();
        await Framing.WriteAsync(ms, text);
        ms.Position = 0;
        Assert.Equal(text, await Framing.ReadAsync(ms));
        Assert.Null(await Framing.ReadAsync(ms)); // clean end of stream
    }

    [Fact]
    public async Task A_truncated_frame_is_an_error_not_a_short_message()
    {
        using var ms = new MemoryStream();
        await Framing.WriteAsync(ms, "{\"a\":1234567}");
        var cut = new MemoryStream(ms.ToArray()[..^3]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => Framing.ReadAsync(cut));
    }

    [Fact]
    public async Task An_oversized_header_is_refused()
    {
        var ms = new MemoryStream(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });
        await Assert.ThrowsAsync<InvalidDataException>(() => Framing.ReadAsync(ms));
    }
}

public class DocumentNameTests
{
    private static readonly string?[] Local =
    {
        "105428-Model_dcallaghan",
        @"C:\Users\dc\Documents\105428-Model_dcallaghan.rvt",
        @"\\server\projects\105428\105428-Model.rvt",
    };

    [Theory]
    [InlineData("105428-Model")]                                  // central name
    [InlineData("105428-model.RVT")]                              // case and extension
    [InlineData("105428-Model_dcallaghan")]                       // local title
    [InlineData(@"\\server\projects\105428\105428-Model.rvt")]    // central path
    [InlineData("//server/projects/105428/105428-Model.rvt")]     // forward slashes
    public void Matches_the_same_model(string wanted) => Assert.True(DocumentNames.Matches(wanted, Local));

    [Theory]
    [InlineData("105428-Model-OLD")]
    [InlineData(@"\\server\projects\105429\105428-Model.rvt")]    // same name, different folder
    [InlineData("")]
    public void Does_not_match_another_model(string wanted) => Assert.False(DocumentNames.Matches(wanted, Local));
}
