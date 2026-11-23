using Mucka.Commands;

namespace Mucka.Util.Tests;

/// <summary>
/// Watchword rules from mucka.ini: a slot's trigger captures text out of a game line, the capture is
/// either echoed or looked up in the slot's answer table, and <c>$slot</c> in outgoing text takes the
/// queued answer once.
/// </summary>
public sealed class WatchwordStoreTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "mucka-watchword-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private WatchwordStore Store(string ini)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "mucka.ini");
        File.WriteAllText(path, ini);
        return WatchwordStore.Load(path);
    }

    private const string Ini = """
        [settings]
        volume = 80

        [watch]
        word = The scroll reads: ...!
        door = The door hums ...

        [watch door]
        red... = open
        blue = close
        "green sky" = wait
        """;

    [Fact]
    public void AMissingFile_IsAnEmptyStore()
    {
        var store = WatchwordStore.Load(Path.Combine(_directory, "nothing.ini"));

        Assert.True(store.IsEmpty);
        Assert.Empty(store.ScanAll("The scroll reads: orchid!"));
    }

    [Fact]
    public void ASlotWithNoAnswerTable_EchoesTheCapture()
    {
        var store = Store(Ini);

        var matches = store.ScanAll("The scroll reads: orchid!");

        Assert.Equal([("word", "orchid")], matches);
        Assert.Equal("say orchid", store.ExpandSlots("say $word"));
    }

    [Fact]
    public void AnAnswerIsGivenOnce()
    {
        var store = Store(Ini);
        store.ScanAll("The scroll reads: orchid!");

        Assert.Equal("say orchid", store.ExpandSlots("say $word"));
        Assert.Equal("say $word", store.ExpandSlots("say $word"));
    }

    [Fact]
    public void Speak_ReturnsAndClearsTheQueuedAnswer()
    {
        var store = Store(Ini);
        store.ScanAll("The scroll reads: orchid!");

        Assert.Equal("orchid", store.Speak("word"));
        Assert.Null(store.Speak("word"));
        Assert.Null(store.Speak("nothing"));
    }

    [Theory]
    [InlineData("The door hums redstone", "open")]       // prefix key: red...
    [InlineData("The door hums red", "open")]
    [InlineData("The door hums blue", "close")]          // exact key
    [InlineData("The door hums green sky", "wait")]      // a quoted key
    public void AKeyedSlot_AnswersFromItsTable(string line, string answer)
    {
        var store = Store(Ini);

        Assert.Equal([("door", answer)], store.ScanAll(line));
    }

    [Theory]
    [InlineData("The door hums blueish")]                // exact key does not match a longer capture
    [InlineData("The door hums violet")]
    [InlineData("The door is quiet")]
    public void AKeyedSlot_QueuesNothingWhenNoKeyMatches(string line)
    {
        var store = Store(Ini);

        Assert.Empty(store.ScanAll(line));
        Assert.Equal("go $door", store.ExpandSlots("go $door"));
    }

    /// <summary>The server wraps lines at the terminal's width and may double a space; whitespace
    /// differences must not defeat a trigger or a key.</summary>
    [Fact]
    public void Whitespace_IsNormalisedOnBothSides()
    {
        var store = Store(Ini);

        Assert.Equal([("word", "orchid")], store.ScanAll("The  scroll\r\nreads:   orchid  !"));
    }

    [Fact]
    public void AnOverlongCapture_IsClampedRatherThanRejected()
    {
        var store = Store(Ini);
        var long200 = new string('a', 200);

        var match = Assert.Single(store.ScanAll($"The scroll reads: {long200}!"));

        Assert.Equal(80, match.Answer.Length);
    }

    [Fact]
    public void ExpandSlots_LeavesUnknownTokensAndLinesWithNoDollarAlone()
    {
        var store = Store(Ini);
        store.ScanAll("The scroll reads: orchid!");

        Assert.Equal("say hello", store.ExpandSlots("say hello"));
        Assert.Equal("say $nothing", store.ExpandSlots("say $nothing"));
    }

    [Fact]
    public void ASubsectionForAnUndeclaredSlot_IsIgnored()
    {
        var store = Store("""
            [watch]
            word = reads: ...!

            [watch ghost]
            a = b
            """);

        Assert.Equal(["word"], store.SlotNames);
    }

    [Fact]
    public void SlotsAndAnswersAreCapped()
    {
        var slots = string.Join("\n", Enumerable.Range(0, 25).Select(i => $"s{i} = pre{i}: ..."));
        var answers = string.Join("\n", Enumerable.Range(0, 40).Select(i => $"k{i} = a{i}"));
        var store = Store($"[watch]\n{slots}\n\n[watch s0]\n{answers}\n");

        Assert.Equal(20, store.SlotNames.Length);
        // The 33rd answer and later were not kept; the first 32 were.
        Assert.Equal([("s0", "a31")], store.ScanAll("pre0: k31"));
        Assert.Empty(store.ScanAll("pre0: k32"));
    }

    [Fact]
    public void AnAnswerLongerThanTheLimit_IsCut()
    {
        var store = Store("[watch]\nw = reads: ...!\n\n[watch w]\nk = " + new string('x', 100) + "\n");

        var match = Assert.Single(store.ScanAll("reads: k!"));

        Assert.Equal(48, match.Answer.Length);
    }

    [Fact]
    public void CommentsAndBlankLinesAreSkipped()
    {
        var store = Store("""
            ; a comment
            # another

            [watch]
            ; skipped
            word = reads: ...!
            """);

        Assert.Equal(["word"], store.SlotNames);
    }
}
