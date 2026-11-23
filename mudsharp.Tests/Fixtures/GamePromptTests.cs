using MudSharp.Models;

namespace MudSharp.Tests.Fixtures;

/// <summary>
/// Tests for the game prompt: in game mode it is the C01 container, which arrives WITHOUT a
/// trailing newline, so its text must never accumulate in the span buffer and leak into the next
/// real game line. A complete line of asterisks is ordinary game text and is shown.
/// "The prompt" is the ENTIRE outer C01 container
/// ("invisibility brackets around the prompt", mud2_fe4 codes section), and is contextual:
///   visible:    {C01}{C255}{C01}{C02}{C255}*{C255}{C255}          -> "*"
///   invisible:  {C01}{C255}({C01}{C02}{C255}*{C255}){C255}        -> "(*)"
/// The whole container is shown or suppressed atomically.
///
/// The emission rule: a wire prompt is shown only when the same received TCP packet
/// (Feed() call) contains a '\n' before the preamble. FES heartbeat responses arrive
/// as a bare prompt preamble (no '\n') and are always suppressed.
/// </summary>
public class GamePromptTests
{
    // Helper: enter game mode (0x9D 0x9C 0xFF 0xFF)
    private static ParserHarness InGameMode()
    {
        var h = new ParserHarness();
        h.Feed(0x9D, 0x9C, 0xFF, 0xFF);
        h.Lines.Clear();
        return h;
    }

    // Wire-format prompt preamble: C01+C255, C01+C02+C255, '*', C255, C255
    // Matches the server packet observed in session captures:
    //   0x9C 0xFF 0xFF  0x9C 0x9D 0xFF 0xFF  *  0xFF 0xFF  0xFF 0xFF
    private static readonly byte[] WirePromptPreamble =
    [
        0x9C, 0xFF, 0xFF,        // C01+C255  -> BLUE push
        0x9C, 0x9D, 0xFF, 0xFF, // C01+C02+C255 -> LT_BLUE push, game-mode
        (byte)'*',              // prompt char
        0xFF, 0xFF,             // C255 -> pop LT_BLUE
        0xFF, 0xFF,             // C255 -> pop BLUE
    ];

    // Invisible-player prompt: the '(' ')' invisibility brackets are TEXT inside the
    // outer C01 container, outside the inner C01+C02 core. Observed in a session capture:
    //   0x9C 0xFF 0xFF  (  0x9C 0x9D 0xFF 0xFF  *  0xFF 0xFF  )  0xFF 0xFF
    private static readonly byte[] WireInvisiblePromptPreamble =
    [
        0x9C, 0xFF, 0xFF,        // C01+C255  -> outer prompt container (BLUE push)
        (byte)'(',              // invisibility bracket -- part of the prompt
        0x9C, 0x9D, 0xFF, 0xFF, // C01+C02+C255 -> inner mortal prompt core (LT_BLUE push)
        (byte)'*',              // prompt char
        0xFF, 0xFF,             // C255 -> pop LT_BLUE
        (byte)')',              // invisibility bracket -- part of the prompt
        0xFF, 0xFF,             // C255 -> pop BLUE, closes the container
    ];

    private static byte[] WithInvisiblePrompt(string text)
        => [..System.Text.Encoding.Latin1.GetBytes(text), ..WireInvisiblePromptPreamble];

    /// <summary>
    /// Return a single byte[] combining Latin-1 encoded <paramref name="text"/> with the
    /// wire prompt preamble. This simulates a server packet that contains game output
    /// followed immediately by the prompt (the normal case: same TCP segment).
    /// </summary>
    private static byte[] WithPrompt(string text)
        => [..System.Text.Encoding.Latin1.GetBytes(text), ..WirePromptPreamble];

    // In game mode the prompt is the C01 container and nothing else: a complete line made only of
    // asterisks is the game's own text (a banner, a note, a divider) and is shown. Across every
    // recorded run no such line arrives as a prompt, and game mode exists only where the C1 codes do.

    [Fact]
    public void AllAsteriskLine_InGameMode_IsAnOrdinaryLine()
    {
        var h = InGameMode();
        h.Feed("*\n");
        var line = Assert.Single(h.Lines);
        Assert.False(line.IsPartial);
        Assert.Equal("*", line.PlainText);
    }

    [Fact]
    public void MultipleAsterisksNewline_InGameMode_IsAnOrdinaryLine()
    {
        var h = InGameMode();
        h.Feed("*********\n");
        Assert.Equal("*********", Assert.Single(h.Lines).PlainText);
    }

    [Fact]
    public void RepeatedAsteriskLines_InGameMode_AreBothShown()
    {
        var h = InGameMode();
        h.Feed("*\n");
        h.Feed("*\n");
        Assert.Equal(2, h.Lines.Count);
    }

    [Fact]
    public void AsterisksNewline_NotInGameMode_EmittedAsComplete()
    {
        // Before game mode is entered the * lines are NOT game prompts -- display normally.
        var h = new ParserHarness();
        h.Feed("*\n");
        Assert.Single(h.Lines);
        Assert.False(h.Lines[0].IsPartial);
    }

    [Fact]
    public void AsteriskMixedLine_InGameMode_NotSuppressed()
    {
        var h = InGameMode();
        h.Feed("**wave\n");
        Assert.Single(h.Lines);
        Assert.False(h.Lines[0].IsPartial);
    }

    [Fact]
    public void MixedAsterisksAndText_InGameMode_EmittedAsComplete()
    {
        var h = InGameMode();
        h.Feed("*****You feel stronger.\n");
        Assert.Single(h.Lines);
        Assert.False(h.Lines[0].IsPartial);
    }

    [Fact]
    public void NormalGameLine_InGameMode_EmittedAsComplete()
    {
        var h = InGameMode();
        h.Feed("You see a wizard here.\n");
        Assert.Single(h.Lines);
        Assert.False(h.Lines[0].IsPartial);
    }

    [Fact]
    public void EmptyLineNewline_InGameMode_EmittedAsComplete()
    {
        var h = InGameMode();
        h.Feed("\n");
        Assert.Single(h.Lines);
        Assert.False(h.Lines[0].IsPartial);
    }

    [Fact]
    public void AsterisksNewlineAfterGameLine_InGameMode_BothLinesEmitted()
    {
        var h = InGameMode();
        h.Feed("You see a wizard here.\n");
        h.Feed("*\n");
        Assert.Equal(["You see a wizard here.", "*"], h.Lines.Select(l => l.PlainText));
        Assert.All(h.Lines, l => Assert.False(l.IsPartial));
    }

    // -- Wire-format C01-based prompt preamble tests --

    [Fact]
    public void WirePrompt_FirstAfterNewline_EmittedAsPartial()
    {
        // Newline and wire prompt arrive in the same TCP packet -- the prompt is shown.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n"));
        var line = Assert.Single(h.Lines, l => l.IsPartial);
        Assert.Equal("*", string.Concat(line.Spans.Select(s => s.Text)));
    }

    [Fact]
    public void WirePrompt_SecondInSameFrame_Suppressed_NoLine()
    {
        // After the first wire prompt, PromptAllowed=false; subsequent ones must be swallowed.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n")); // first -> partial '*' emitted
        h.Lines.Clear();
        h.Feed(WirePromptPreamble); // second (bare, no '\n') -> suppress
        Assert.Empty(h.Lines);
    }

    [Fact]
    public void WirePrompt_DoesNotLeakIntoNextRealLine()
    {
        // '*' from the wire prompt must NOT appear at the start of the next game line.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n")); // emit '*' as partial, clear spans
        h.Lines.Clear();
        h.Feed("OK, you wave.\n");  // real game output
        Assert.Single(h.Lines);
        var text = string.Concat(h.Lines[0].Spans.Select(s => s.Text));
        Assert.DoesNotContain("*", text);
        Assert.Contains("OK, you wave.", text);
    }

    [Fact]
    public void WirePrompt_Suppressed_DoesNotLeakIntoNextRealLine()
    {
        // Same regression check but via the suppressed (second) prompt path.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n")); // first
        h.Feed(WirePromptPreamble); // second -> suppressed
        h.Lines.Clear();
        h.Feed("Drizzle the wobbly mage arrives.\n");
        Assert.Single(h.Lines);
        var text = string.Concat(h.Lines[0].Spans.Select(s => s.Text));
        Assert.DoesNotContain("*", text);
        Assert.Contains("Drizzle", text);
    }

    [Fact]
    public void WirePrompt_NewlineResetsAllowed_PromptVisibleAgain()
    {
        // After a real game line (which emits \n and resets PromptAllowed), the next
        // wire prompt in the same packet must again be shown as a partial.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n")); // first -> partial
        h.Feed(WirePromptPreamble); // second -> suppressed
        h.Lines.Clear();
        h.Feed(WithPrompt("OK, you wave.\n")); // newline + prompt in same packet -> partial again
        var line = Assert.Single(h.Lines, l => l.IsPartial);
        Assert.Equal("*", string.Concat(line.Spans.Select(s => s.Text)));
    }

    // -- Frame boundary (MudStreamParser.FrameClosed) --

    /// <summary>
    /// A shown prompt ends a frame. This is the signal Mucka.Combat.KillAwardLedger uses to
    /// conclude that a line MUD2 owed an ending is never coming - the only sound way to conclude it,
    /// since the arrival is guaranteed rather than raced.
    /// </summary>
    [Fact]
    public void WirePrompt_Shown_ClosesTheFrame()
    {
        var h = InGameMode();
        h.Feed(WithPrompt("You have killed the billy goat.\n"));
        Assert.Equal(1, h.FrameClosedCount);
    }

    /// <summary>The invisible-player form is the same container and closes the frame the same way -
    /// "the prompt" is the whole outer C01 container, not the '*'.</summary>
    [Fact]
    public void WireInvisiblePrompt_Shown_ClosesTheFrame()
    {
        var h = InGameMode();
        h.Feed(WithInvisiblePrompt("You have killed the billy goat.\n"));
        Assert.Equal(1, h.FrameClosedCount);
    }

    /// <summary>
    /// A suppressed FES heartbeat is NOT a frame boundary. It arrives precisely when no game output
    /// has occurred since the last prompt, so there is no frame for it to close - and closing one
    /// would discard an ending still legitimately waiting for its award.
    /// </summary>
    [Fact]
    public void WirePrompt_FesHeartbeat_DoesNotCloseTheFrame()
    {
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n"));
        Assert.Equal(1, h.FrameClosedCount);
        h.Feed(WirePromptPreamble);           // heartbeat: no '\n' since the last prompt
        Assert.Equal(1, h.FrameClosedCount);  // still one
    }

    /// <summary>The wire log's unit boundary is the prompt container closing, shown or not: unlike
    /// <see cref="MudSharp.Protocol.MudStreamParser.FrameClosed"/> it also fires for the naked prompt
    /// that ends a heartbeat, because that response is a unit of reads too.</summary>
    [Fact]
    public void PromptClosed_FiresForAShownPrompt_AndForAHeartbeatThatClosesNoFrame()
    {
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n"));
        Assert.Equal(1, h.PromptClosedCount);
        Assert.Equal(1, h.FrameClosedCount);

        h.Feed(WirePromptPreamble);
        Assert.Equal(2, h.PromptClosedCount);
        Assert.Equal(1, h.FrameClosedCount);
    }

    /// <summary>The wire log closes a unit on every <see cref="MudSharp.Protocol.MudStreamParser.PromptClosed"/>
    /// and does not ask whether the parser is in game mode, so it must never be raised outside it: a C01
    /// container before game mode is entered, and one after the session has ended, close nothing.</summary>
    [Fact]
    public void PromptClosed_NeverFiresOutsideGameMode()
    {
        var h = new ParserHarness();
        var closedInGameMode = new List<bool>();
        h.Parser.PromptClosed += () => closedInGameMode.Add(h.Parser.InGameMode);

        h.Feed(0x9C, 0xFF, 0xFF);
        h.Feed("*");
        h.Feed(0xFF, 0xFF);
        Assert.False(h.Parser.InGameMode);
        Assert.Empty(closedInGameMode);

        h.Feed(0x9D, 0x9C, 0xFF, 0xFF);
        h.Feed(WithPrompt("You arrive in the tearoom.\n"));
        h.Feed("Option (H for help)");
        Assert.False(h.Parser.InGameMode);
        h.Feed(0x9C, 0xFF, 0xFF);
        h.Feed("*");
        h.Feed(0xFF, 0xFF);

        Assert.Equal([true], closedInGameMode);
    }

    /// <summary>
    /// The boundary falls AFTER every line of the frame it closes, which is what lets a consumer
    /// process a frame's endings and its awards before being told the frame ended.
    ///
    /// <para>This is the exact shape of a goat kill: the ending line, the award, then the prompt. Had
    /// the close arrived between the two, the pairing would drop every award it has.</para>
    /// </summary>
    [Fact]
    public void FrameCloses_AfterTheScoreLineItCarries()
    {
        var h = InGameMode();
        h.Feed(System.Text.Encoding.Latin1.GetBytes("You have killed the billy goat."));
        h.Feed(0x0D, 0x00, 0x0D, 0x0A);
        h.Feed(WithPrompt("(Persona saved on +118 = " + StatCodes.Score("12,459") + ").\n"));

        Assert.Equal(["+118", "frame"], h.ScoringOrder);
    }

    /// <summary>
    /// Quitting to the option menu mid-frame CLOSES the frame. The award pairing concludes at the
    /// boundary that a line it was owed is never coming, so a session-ending path that stayed silent
    /// would leave an ending waiting across a relog and let it take the next login's award - the same
    /// drift KillAwardLedger exists to prevent, through another door.
    /// </summary>
    [Fact]
    public void ExitingGameMode_MidFrame_ClosesTheFrame()
    {
        var h = InGameMode();
        h.Feed(System.Text.Encoding.Latin1.GetBytes("You have killed the thief."));
        h.Feed(0x0D, 0x00, 0x0D, 0x0A);
        Assert.Equal(0, h.FrameClosedCount);     // no prompt yet: the frame is still open

        h.Feed(0x9B, 0xFF, 0xFF);                                            // {C00}{C255}
        h.Feed(System.Text.Encoding.Latin1.GetBytes("Option (H for help): "));

        Assert.Equal(1, h.GameModeExitedCount);
        Assert.Equal(1, h.FrameClosedCount);
    }

    /// <summary>A disconnect takes the same path - MudSession.Reset calls straight into the parser,
    /// and the session and its view models are reused across reconnects.</summary>
    [Fact]
    public void ResettingTheParser_MidFrame_ClosesTheFrame()
    {
        var h = InGameMode();
        h.Feed(System.Text.Encoding.Latin1.GetBytes("You have killed the thief."));
        h.Feed(0x0D, 0x00, 0x0D, 0x0A);
        Assert.Equal(0, h.FrameClosedCount);

        h.Parser.Reset();

        Assert.Equal(1, h.FrameClosedCount);
    }

    // -- FES heartbeat suppression tests --

    [Fact]
    public void WirePrompt_FesHeartbeat_BarePromptPacket_Suppressed()
    {
        // FES heartbeat scenario: the last wire prompt was shown (PromptAllowed=false).
        // A subsequent bare wire prompt preamble -- no preceding '\n' in this packet -- must
        // be suppressed because PromptAllowed is still false from the last shown prompt.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n")); // first prompt -> shown, PromptAllowed=false
        h.Lines.Clear();
        h.Feed(WirePromptPreamble); // FES heartbeat: no '\n' before preamble -> suppress
        Assert.DoesNotContain(h.Lines, l => l.IsPartial);
    }

    [Fact]
    public void WirePrompt_FesHeartbeat_DoesNotConsumePromptAllowed()
    {
        // A suppressed FES heartbeat must not consume PromptAllowed -- the next real game
        // packet containing '\n' and a wire prompt in the same segment must still show the prompt.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n")); // first prompt -> shown, PromptAllowed=false
        h.Lines.Clear();
        h.Feed(WirePromptPreamble); // FES heartbeat -> suppressed
        h.Lines.Clear();
        h.Feed(WithPrompt("You scored 42 points.\n")); // '\n' re-allows; prompt in same packet -> shown
        var line = Assert.Single(h.Lines, l => l.IsPartial);
        Assert.Equal("*", string.Concat(line.Spans.Select(s => s.Text)));
    }

    [Fact]
    public void WirePrompt_FesHeartbeat_DoesNotLeakAsteriskIntoNextLine()
    {
        // Suppressed FES heartbeat must not leave '*' in the span buffer.
        var h = InGameMode();
        h.Feed(WithPrompt("You arrive in the tearoom.\n")); // first prompt
        h.Lines.Clear();
        h.Feed(WirePromptPreamble); // FES heartbeat -> suppressed
        h.Lines.Clear();
        h.Feed("You scored 42 points.\n");
        Assert.Single(h.Lines);
        var text = string.Concat(h.Lines[0].Spans.Select(s => s.Text));
        Assert.DoesNotContain("*", text);
        Assert.Contains("42 points", text);
    }

    // -- Invisible-player prompt: '(*)' is THE prompt, not '(' + prompt + ')' --

    [Fact]
    public void InvisiblePrompt_FirstAfterNewline_EmittedAsPartialWithBrackets()
    {
        // The whole outer C01 container is the prompt -- brackets included.
        var h = InGameMode();
        h.Feed(WithInvisiblePrompt("ZZZzzz...\n"));
        var line = Assert.Single(h.Lines, l => l.IsPartial);
        Assert.Equal("(*)", string.Concat(line.Spans.Select(s => s.Text)));
    }

    [Fact]
    public void InvisiblePrompt_FesHeartbeat_Suppressed_NoParenLeak()
    {
        // While invisible, every suppressed FES heartbeat must not leak its '(' ')' container
        // text into the display stream (the '()()()()...' spam case).
        var h = InGameMode();
        h.Feed(WithInvisiblePrompt("ZZZzzz...\n")); // prompt shown, PromptAllowed=false
        h.Lines.Clear();
        for (int i = 0; i < 30; i++)
            h.Feed(WireInvisiblePromptPreamble);    // FES heartbeats -> all swallowed whole
        Assert.Empty(h.Lines);
        h.Feed("You have just woken up!\n");
        var line = Assert.Single(h.Lines);
        Assert.Equal("You have just woken up!", string.Concat(line.Spans.Select(s => s.Text)));
    }

    [Fact]
    public void InvisiblePrompt_ShownPrompt_DoesNotLeakIntoNextRealLine()
    {
        var h = InGameMode();
        h.Feed(WithInvisiblePrompt("You arrive in the tearoom.\n"));
        h.Lines.Clear();
        h.Feed("OK, you wave.\n");
        var line = Assert.Single(h.Lines);
        var text = string.Concat(line.Spans.Select(s => s.Text));
        Assert.Equal("OK, you wave.", text);
    }

    [Fact]
    public void InvisiblePrompt_BracketAndCoreKeepTheirOwnColors()
    {
        // '(' and ')' carry the outer container color (BLUE); '*' the inner core (LT_BLUE).
        var h = InGameMode();
        h.Feed(WithInvisiblePrompt("You arrive in the tearoom.\n"));
        var line = Assert.Single(h.Lines, l => l.IsPartial);
        Assert.Collection(line.Spans,
            s => { Assert.Equal("(", s.Text); Assert.Equal(AnsiColor.Blue,       s.Style.Foreground); },
            s => { Assert.Equal("*", s.Text); Assert.Equal(AnsiColor.BrightBlue, s.Style.Foreground); },
            s => { Assert.Equal(")", s.Text); Assert.Equal(AnsiColor.Blue,       s.Style.Foreground); });
    }

    [Fact]
    public void InvisiblePrompt_VisibilityRegained_PromptRevertsToBareAsterisk()
    {
        // Wake-up sequence from session capture: invisible heartbeats while asleep, then
        // visibility returns and the next prompt is the plain '*' form again.
        var h = InGameMode();
        h.Feed(WithInvisiblePrompt("ZZZzzz...\n"));
        h.Feed(WireInvisiblePromptPreamble);  // heartbeat -> suppressed
        h.Lines.Clear();
        h.Feed(WithPrompt("You have suddenly and magically regained your visibleness!\n"));
        var prompt = Assert.Single(h.Lines, l => l.IsPartial);
        Assert.Equal("*", string.Concat(prompt.Spans.Select(s => s.Text)));
        var msg = Assert.Single(h.Lines, l => !l.IsPartial);
        Assert.Contains("visibleness", msg.PlainText);
    }

    [Fact]
    public void WirePrompt_AfterPrompt_NextTextIsNotPromptColor()
    {
        // After the wire prompt's two C1 pops complete, subsequent text must not inherit
        // the prompt's BLUE or LT_BLUE color.  The PopColor() stack unwind must restore
        // either the pre-prompt color (if any) or TextStyle.Default (if the stack is empty),
        // never stale prompt blue.
        var h = InGameMode();   // pushes LT_GREEN (BrightGreen) as base game-mode color
        h.Feed(WithPrompt("You arrive in the tearoom.\n"));
        h.Lines.Clear();
        h.Feed("go north\r\n");
        var line = Assert.Single(h.Lines);
        Assert.All(line.Spans, span => {
            Assert.NotEqual(AnsiColor.Blue,       span.Style.Foreground);
            Assert.NotEqual(AnsiColor.BrightBlue, span.Style.Foreground);
        });
    }
}
