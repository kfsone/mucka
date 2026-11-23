using MudSharp.Combat;
using MudSharp.Models;
using MudSharp.Protocol;

namespace MudSharp.Tests.Fixtures;

/// <summary>
/// A line that ends in a bare CR LF (<see cref="StyledLine.IsEcho"/>) is the server's echo of a typed
/// command or one of its own few bare-terminated texts (terminal-width notices, mail notice, banner
/// and menu). Most server lines end CR NUL CR LF (telnet) or CR CR LF. The gates that read a sentence
/// from a line holding no code (<see cref="StyledLine.HasNoCode"/>), the darkness readers, and the
/// parser's stat, task, score-save, room-entry, exit and sound readers refuse a flagged line, so a
/// typed "Bouncy-ball dropped." is not the game's report.
///
/// <para>The flag changes nothing else about a line: its text, kind, codes and every event the parser
/// raises are as before.</para>
/// </summary>
public class TypedEchoTests
{
    private const string Telnet = CombatWire.ServerEol;
    private const string Ssh = "\r\r\n";
    private const string Bare = "\r\n";

    private static readonly byte[] GameModeEntry = [0x9D, 0x9C, 0xFF, 0xFF, 0xFF, 0xFF];

    private static List<StyledLine> Complete(ParserHarness h) => h.Lines.Where(l => !l.IsPartial).ToList();

    private static List<StyledLine> Parse(params string[] reads)
    {
        var h = new ParserHarness();
        foreach (var read in reads)
            h.Feed(read);
        return Complete(h);
    }

    // -- the terminator forms ------------------------------------------------------------------------

    [Fact]
    public void ATelnetTerminatedLine_IsNotAnEcho()
    {
        var line = Assert.Single(Parse("Axe0 dropped." + Telnet));

        Assert.False(line.IsEcho);
        Assert.Equal("Axe0 dropped.", line.PlainText);
    }

    [Fact]
    public void AnSshTerminatedLine_IsNotAnEcho()
    {
        var line = Assert.Single(Parse("Axe0 dropped." + Ssh));

        Assert.False(line.IsEcho);
        Assert.Equal("Axe0 dropped.", line.PlainText);
    }

    [Fact]
    public void ABareCrLfLine_IsAnEcho()
    {
        var line = Assert.Single(Parse("Axe0 dropped." + Bare));

        Assert.True(line.IsEcho);
        Assert.Equal("Axe0 dropped.", line.PlainText);
    }

    [Fact]
    public void ALineEndingInALoneLf_IsNotAnEcho()
    {
        Assert.False(Assert.Single(Parse("Axe0 dropped.\n")).IsEcho);
    }

    [Theory]
    [InlineData("\r\0\r\n")]
    [InlineData("\r\r\n")]
    public void AServerTerminatorSplitAcrossReads_IsNotAnEchoAtAnyCut(string terminator)
    {
        var bytes = "Axe0 dropped." + terminator;
        for (var cut = 1; cut < bytes.Length; cut++)
        {
            var line = Assert.Single(Parse(bytes[..cut], bytes[cut..]));
            Assert.False(line.IsEcho, $"flagged when cut after {cut} characters");
        }
    }

    [Fact]
    public void ABareCrLfSplitAcrossReads_IsStillAnEcho()
    {
        var line = Assert.Single(Parse("Axe0 dropped.\r", "\n"));

        Assert.True(line.IsEcho);
    }

    [Fact]
    public void TheFlagBelongsToItsOwnLine()
    {
        var lines = Parse("qscan" + Bare, "Axe0 dropped." + Telnet, "score" + Bare, "Axe0 taken." + Ssh);

        Assert.Equal([true, false, true, false], lines.Select(l => l.IsEcho));
    }

    [Fact]
    public void ALineBrokenAtTheCap_IsNotAnEcho()
    {
        var lines = Parse(new string('x', MudStreamParser.MaxLineChars + 5) + Telnet);

        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.False(l.IsEcho));
    }

    [Fact]
    public void AnEchoHoldsNoCode_AndAServerLineWithNoneDoes()
    {
        var span = new StyledSpan("Axe0 dropped.", TextStyle.Default);

        Assert.False(new StyledLine([span], isEcho: true).HasNoCode);
        Assert.True(new StyledLine([span]).HasNoCode);
        Assert.True(new StyledLine([span], isEcho: true).WithSpans([span]).IsEcho);
    }

    // -- what the flag does not change ---------------------------------------------------------------

    /// <summary>The client's setup commands and the shell's own text come back in the echo form. They
    /// are flagged, and are delivered with the text, kind and codes they had.</summary>
    [Theory]
    [InlineData("score")]
    [InlineData("identify")]
    [InlineData("fightbrief")]
    [InlineData("auto fex")]
    [InlineData("Option (H for help): Option unavailable.")]
    public void ASetupOrMenuLineInTheEchoForm_IsFlaggedAndOtherwiseDelivered(string text)
    {
        var h = new ParserHarness();

        h.Feed(text + Bare);

        var line = Assert.Single(Complete(h));
        Assert.True(line.IsEcho);
        Assert.Equal(text, line.PlainText);
        Assert.Equal(LineKind.Normal, line.Kind);
        Assert.Empty(line.Codes);
    }

    [Fact]
    public void TheTerminalWidthNotice_IsSwallowedBeforeGameMode_AndAFlaggedLineInIt()
    {
        var h = new ParserHarness();
        h.Feed("[New terminal width is 90]" + Bare);
        Assert.Empty(Complete(h));

        h.Feed(GameModeEntry);
        h.Feed("[New terminal width is 90]" + Bare);

        var line = Assert.Single(Complete(h));
        Assert.True(line.IsEcho);
        Assert.Equal("[New terminal width is 90]", line.PlainText);
    }

    /// <summary>A prompt frame followed by the echo of the next command: the prompt is held apart from
    /// the line, so the echo is the whole line, and the prompt is closed once.</summary>
    [Fact]
    public void AnEchoBehindAPrompt_IsTheWholeLine_AndThePromptIsUnchanged()
    {
        var h = new ParserHarness();
        h.Feed(GameModeEntry);
        h.Feed(0x9C, 0xFF, 0xFF, 0x9C, 0x9D, 0xFF, 0xFF, 0x2A, 0xFF, 0xFF, 0xFF, 0xFF);

        h.Feed("qscan" + Bare);

        var line = Assert.Single(Complete(h));
        Assert.True(line.IsEcho);
        Assert.Equal("qscan", line.PlainText);
        Assert.Equal(1, h.PromptClosedCount);
    }

    [Fact]
    public void TheShellMenuPrompt_IsStillAPartialLine_AndLeavesGameMode()
    {
        var h = new ParserHarness();
        h.Feed(GameModeEntry);
        h.Feed(" " + Bare);

        h.Feed(0x9B, 0xFF, 0xFF);
        h.Feed("Option (H for help): ");

        Assert.Equal(1, h.GameModeExitedCount);
        Assert.All(h.Lines.Where(l => l.IsPartial), l => Assert.False(l.IsEcho));
    }

    /// <summary>The flag is read only by the no-code gates. A line under a code is the game's whatever
    /// its terminator, so a coded combat line is read from either form.</summary>
    [Theory]
    [InlineData(CombatWire.ServerEol)]
    [InlineData(Bare)]
    public void ACodedCombatLine_IsReadWhateverItsTerminator(string terminator)
    {
        var (tracker, events) = Tracker();
        var h = new ParserHarness();
        h.Feed(CombatWire.Frames("You attack the rat17, using the axe0 as a weapon.\r\n"));
        Observe(tracker, h, 0);
        var seen = Complete(h).Count;

        h.Feed(CombatWire.Frame("You hit the rat17 (5-9).") + terminator);
        Observe(tracker, h, seen);

        Assert.Contains(events, e => e.Kind == CombatEventKind.Hit);
    }

    // -- the gates -----------------------------------------------------------------------------------

    private static (CombatTracker Tracker, List<CombatEvent> Events) Tracker()
    {
        var tracker = new CombatTracker();
        var events = new List<CombatEvent>();
        tracker.EventOccurred += events.Add;
        return (tracker, events);
    }

    private static void Observe(CombatTracker tracker, ParserHarness h, int from)
    {
        var lines = Complete(h);
        for (var i = from; i < lines.Count; i++)
            tracker.Observe(lines[i], DateTime.UtcNow);
    }

    /// <summary>A sentence the game sends with no code, typed as a command: the echo carries the words
    /// and fires nothing; the game's own line fires.</summary>
    [Theory]
    [InlineData("You are now using the falchion to fight!", CombatEventKind.WeaponEquip)]
    [InlineData("You're using the falchion anyway...", CombatEventKind.WeaponEquip)]
    [InlineData("The knife1 breaks to bits.", CombatEventKind.WeaponBroke)]
    [InlineData("You cannot use the sceptre to fight now!", CombatEventKind.WeaponUnusable)]
    [InlineData("You drop your guard as you switch from using the dagger0 to the axe0.", CombatEventKind.DroppedGuard)]
    [InlineData("Your guard drops momentarily in your confusion.", CombatEventKind.DroppedGuard)]
    [InlineData("The rat17 has started to use the staff0 to fight!", CombatEventKind.NpcWeaponEquip)]
    [InlineData("Bouncy-ball dropped.", CombatEventKind.ItemDropped)]
    [InlineData("Bouncy-ball taken.", CombatEventKind.ItemTaken)]
    [InlineData("Glass bottle7 inserted in piano stool.", CombatEventKind.ItemStowed)]
    [InlineData("Apricot removed from dish.", CombatEventKind.ItemRetrieved)]
    [InlineData("The rat17 drops dead, poisoned...", CombatEventKind.NpcDied)]
    [InlineData("The rat17 has just passed on.", CombatEventKind.NpcDied)]
    public void AnEchoOfANoCodeSentence_FiresNothing_AndTheGamesOwnLineFires(string text, CombatEventKind kind)
    {
        foreach (var (terminator, fires) in new[] { (Bare, false), (Telnet, true), (Ssh, true) })
        {
            var (tracker, events) = Tracker();
            var h = new ParserHarness();
            h.Feed(CombatWire.Frames("You attack the rat17, using the axe0 as a weapon.\r\n"));
            Observe(tracker, h, 0);
            var seen = Complete(h).Count;

            h.Feed(text + terminator);
            Observe(tracker, h, seen);

            Assert.Equal(fires, events.Any(e => e.Kind == kind));
        }
    }

    // -- the parser's own readers --------------------------------------------------------------------

    [Fact]
    public void ATaskLineThatEndedInABareCrLf_FiresNoTaskCompletion()
    {
        var h = new ParserHarness();
        h.Feed(GameModeEntry);

        h.Feed("You have completed a Task. This makes a total of 999." + Bare);
        Assert.Empty(h.TaskCompletions);

        h.Feed("You have completed a Task. This makes a total of 7." + Telnet);
        Assert.Equal(7, Assert.Single(h.TaskCompletions).TotalCompleted);
    }

    /// <summary>A save line is the game's only with its total in the C89 code, which a typed line cannot
    /// carry. The gate is on the terminator as well, so a coded total on a bare line is refused.</summary>
    [Fact]
    public void ASaveLineThatEndedInABareCrLf_FiresNoScoreSave()
    {
        string Save(string terminator) =>
            "(Persona saved on " + (char)0xF4 + (char)0x9C + (char)0xFF + (char)0xFF
            + (char)0xFE + (char)0x9E + (char)0xFF + (char)0xFF + "18,402"
            + (char)0xFF + (char)0xFF + (char)0xFF + (char)0xFF + ")." + terminator;
        var h = new ParserHarness();
        h.Feed(GameModeEntry);

        h.Feed(Save(Bare));
        Assert.Empty(h.ScoreSaves);

        h.Feed(Save(Telnet));
        Assert.Single(h.ScoreSaves);
    }

    [Fact]
    public void AStatReadingFromALineThatEndedInABareCrLf_IsRefused()
    {
        var h = new ParserHarness();
        h.Feed(GameModeEntry);
        h.Feed(0xA7, 0x9D, 0xFF, 0xFF);   // 12 02: the frame a score sheet is in

        h.Feed("sex:            male" + Bare);
        Assert.DoesNotContain(h.Stats, s => s.Sex == "male");

        h.Feed("sex:            male" + Telnet);
        Assert.Contains(h.Stats, s => s.Sex == "male");
    }

    [Fact]
    public void ASoundTriggerLineThatEndedInABareCrLf_PlaysNoSound()
    {
        var h = new ParserHarness();
        h.Feed(GameModeEntry);
        h.Feed("Cellar." + Telnet);
        h.ClearCounters();

        h.Feed("Out from the end of the cannon flies a projectile, which smashes the wall." + Bare);
        Assert.Empty(h.Sounds);

        h.Feed("Out from the end of the cannon flies a projectile, which smashes the wall." + Telnet);
        Assert.Single(h.Sounds);
    }

    [Fact]
    public void AnExitLineThatEndedInABareCrLf_FiresNoExitLine()
    {
        void ExitLine(string terminator)
        {
            var h = new ParserHarness();
            h.Feed(0x9D, 0x9C, 0xFF, 0xFF);
            h.ClearCounters();
            h.Feed("north: ");
            h.Feed(0x9D, 0x9C, 0xFF, 0xFF);
            h.Feed("Foothills");
            h.Feed(0xFF, 0xFF);
            h.Feed("." + terminator);
            Assert.Equal(terminator == Bare ? 0 : 1, h.ExitLines.Count);
        }

        ExitLine(Bare);
        ExitLine(Telnet);
    }

    /// <summary>Speech is player text: a shout that reads like the darkness line raises no room entry.</summary>
    [Fact]
    public void ASpokenTooDarkLine_RaisesNoRoomEntry()
    {
        var h = new ParserHarness();
        h.Feed(GameModeEntry);
        h.Feed("Cellar." + Telnet);          // the room short the entry code leaves pending
        var before = h.RoomEnteredCount;

        h.Feed(0xA4, 0x9C, 0xFF, 0xFF);      // 09 01 shouted message
        h.Feed("It's too dark to see now.");
        h.Feed(0xFF, 0xFF);
        h.Feed(Telnet);

        Assert.Equal(before, h.RoomEnteredCount);
    }

    [Fact]
    public void AnEchoOfTheTooDarkLine_RaisesNoRoomEntry_AndTheGamesOwnLineDoes()
    {
        var h = new ParserHarness();
        h.Feed(GameModeEntry);
        h.Feed("Cellar." + Telnet);          // the room short the entry code leaves pending
        var before = h.RoomEnteredCount;

        h.Feed("It's too dark to see now." + Bare);
        Assert.Equal(before, h.RoomEnteredCount);

        h.Feed("It's too dark to see now." + Telnet);
        Assert.Equal(before + 1, h.RoomEnteredCount);
    }
}
