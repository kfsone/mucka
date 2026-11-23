using MudSharp.Models;
using MudSharp.Protocol;

namespace MudSharp.Tests.Fixtures;

/// <summary>
/// Hostile input never makes the parser's buffers grow without end. Each test feeds a stream built to
/// do that and observes what the bound changes: a stream the cap cuts leaves the parser ready for the
/// next ordinary line, and a name, phrase or colour stack that was not capped would still hold what
/// the stream put there.
/// </summary>
public class ParserBoundsTests
{
    private const byte Iac = 0xFF;

    /// <summary>A C1 payload of FF-then-not-FF pairs is accumulated by a path no cap used to cover. Cut,
    /// the parser is back in plain text when the real terminator arrives, which then pops a colour
    /// frame and sounds nothing; uncut, the terminator would dispatch the C06 code over the whole
    /// payload and play its sound.</summary>
    [Fact]
    public void AC1PayloadMadeOfFalseTerminators_IsCutAtTheBuffersCap()
    {
        var h = new ParserHarness();
        h.Feed(0xA1);                                   // C06, which plays a sound when it dispatches
        for (var i = 0; i < 6000; i++)
            h.Feed(Iac, 0x41);                          // FF x: the FF is payload, not the C255 pair
        h.Feed(Iac, Iac);                               // the terminator, long after the cap
        h.Feed("\r\n");

        Assert.Empty(h.Sounds);
    }

    [Fact]
    public void AnOversizedSubnegotiation_IsDroppedUpToItsIacSe_AndNeverLeaksAsText()
    {
        var h = new ParserHarness();
        h.Feed(Iac, 250, 24, 1);                        // IAC SB TTYPE SEND
        h.Feed(System.Text.Encoding.ASCII.GetBytes(new string('A', 3000)));
        h.Feed(Iac, 240);                               // IAC SE
        h.Feed("ok\r\n");

        Assert.Equal("ok", Assert.Single(h.Lines).PlainText);
        Assert.Empty(h.Outgoing);                       // an overlong request is not answered
    }

    [Fact]
    public void AnOversizedSubnegotiation_WithEscapedIacs_IsDroppedToo()
    {
        var h = new ParserHarness();
        h.Feed(Iac, 250, 24, 1);
        for (var i = 0; i < 1500; i++)
            h.Feed(Iac, Iac);                           // an escaped 0xFF each
        h.Feed(Iac, 240);
        h.Feed("ok\r\n");

        Assert.Equal("ok", Assert.Single(h.Lines).PlainText);
        Assert.Empty(h.Outgoing);                       // an overlong request is not answered
    }

    [Fact]
    public void ASubnegotiationWithinTheCap_IsStillAnswered()
    {
        var h = new ParserHarness();
        h.Feed(Iac, 250, 24, 1, Iac, 240);              // IAC SB TTYPE SEND IAC SE

        Assert.NotEmpty(h.Outgoing);
    }

    [Fact]
    public void AnOversizedFewName_IsCapturedUpToItsCap_AndShownInFull()
    {
        var h = new ParserHarness();
        h.Feed(0xA0, 0x9B, 0xA1, Iac, Iac);             // C05 06: a WHO-list player's name follows
        h.Feed(new string('x', 500));
        h.Feed("\n");

        var name = Assert.Single(h.FewPlayers);
        Assert.InRange(name.Length, 1, 128);
        Assert.Contains(h.Lines, l => l.PlainText.Contains(new string('x', 500), StringComparison.Ordinal));
    }

    [Fact]
    public void AnOversizedPresenceName_IsCapturedUpToItsCap()
    {
        var h = new ParserHarness();
        h.Feed(0x9D, 0x9C, Iac, Iac);                   // game mode
        h.Feed(0xA0, 0x9B, 0x9D, Iac, Iac);             // C05 00 02: a mortal arriving
        h.Feed(new string('y', 500));
        h.Feed("\n");

        var name = Assert.Single(h.PresenceNames);
        Assert.InRange(name.Length, 1, 128);
    }

    [Fact]
    public void AStatusPhrasePastItsCap_IsNotMatched()
    {
        var h = new ParserHarness();
        h.Feed(0x9D, 0x9C, Iac, Iac);                   // game mode
        h.Feed(0xA6, 0x9D, Iac, Iac);                   // C11 02: an enhancing spell starts
        h.Feed("You have suddenly and magically become " + new string('z', 400) + " stronger!");
        h.Feed(Iac, Iac);
        h.Feed("\r\n");

        Assert.Empty(h.StatusEffects);
    }

    [Fact]
    public void AStatusPhraseWithinItsCap_IsStillMatched()
    {
        var h = new ParserHarness();
        h.Feed(0x9D, 0x9C, Iac, Iac);
        h.Feed(0xA6, 0x9D, Iac, Iac);
        h.Feed("You have suddenly and magically become stronger!");
        h.Feed(Iac, Iac);
        h.Feed("\r\n");

        Assert.Single(h.StatusEffects);
    }

    [Fact]
    public void ColourFramesPushedWithoutPops_AreBoundedByTheStackCap()
    {
        var h = new ParserHarness();
        for (var i = 0; i < 1000; i++)
            h.Feed(0xFE, 0x9C, Iac, Iac);               // C99: red, never popped
        for (var i = 0; i < 300; i++)
            h.Feed(Iac, Iac);                           // more pops than the stack is allowed to hold
        h.Feed("x\r\n");

        var line = Assert.Single(h.Lines);
        Assert.NotEqual(AnsiColor.Red, line.Spans[0].Style.Foreground);
    }

    [Fact]
    public void ColourCatchesBeyondTheCap_AreIgnored()
    {
        var h = new ParserHarness();
        h.Feed(0xFE, 0x9C, Iac, Iac);                   // one red frame
        for (var i = 0; i < 100; i++)
            h.Feed(0xF5, Iac, Iac);                     // C90 catch: each records the same depth
        for (var i = 0; i < 64; i++)
            h.Feed(0xF5, 0x9C, Iac, Iac);               // C90 throw: as many as were kept
        h.Feed(Iac, Iac);                               // a bare pop, with no catch floor left
        h.Feed("x\r\n");

        var line = Assert.Single(h.Lines);
        Assert.NotEqual(AnsiColor.Red, line.Spans[0].Style.Foreground);
    }

    [Fact]
    public void ALineThatNeverEnds_IsBrokenAtTheLineCap_WithNothingLost()
    {
        var h = new ParserHarness();
        const int total = 20_000;
        h.Feed(new string('a', total));
        h.Feed("\n");

        Assert.True(h.Lines.Count >= 3, $"expected the line to be cut, got {h.Lines.Count} line(s)");
        Assert.All(h.Lines, l => Assert.True(l.PlainText.Length <= MudStreamParser.MaxLineChars));
        Assert.Equal(total, h.Lines.Sum(l => l.PlainText.Length));
    }

    [Fact]
    public void ALineBelowTheCap_IsOneLine()
    {
        var h = new ParserHarness();
        h.Feed(new string('a', MudStreamParser.MaxLineChars - 1));
        h.Feed("\n");

        Assert.Single(h.Lines);
    }
}
