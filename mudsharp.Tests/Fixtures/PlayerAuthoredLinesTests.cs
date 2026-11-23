using System.Text;
using MudSharp.Combat;
using MudSharp.Session;

namespace MudSharp.Tests.Fixtures;

/// <summary>
/// A line a player wrote is not the game reporting anything. A wrapped row of a long shout starts at
/// column 0, so a row of one can read exactly like the game's own darkness lines or a combat sentence;
/// the session must act on neither.
/// </summary>
public class PlayerAuthoredLinesTests : IDisposable
{
    private static readonly byte[] GameModeEntry = [0x9D, 0x9C, 0xFF, 0xFF];

    private readonly MudSession _session = new(new MudSessionOptions { FesHeartbeatInterval = TimeSpan.Zero });
    private readonly List<CombatEvent> _events = new();

    public PlayerAuthoredLinesTests()
    {
        _session.CombatEventOccurred += _events.Add;
        _session.Feed(GameModeEntry);
        _session.Feed([0xFF, 0xFF]);
    }

    public void Dispose()
    {
        _session.Dispose();
        GC.SuppressFinalize(this);
    }

    private void Feed(string ascii) => _session.Feed(Encoding.Latin1.GetBytes(ascii));

    private void Attack()
    {
        Feed(CombatWire.Frames("You attack the rat17, using the axe0 as a weapon.\r\n"));
        Assert.True(_session.InCombat);
    }

    /// <summary>A shout the server wrapped, whose second row is <paramref name="row"/>.</summary>
    private void ShoutWrappedOnto(string row)
    {
        _session.Feed([0xA4, 0x9C, 0xFF, 0xFF]);   // 09 01 shouted message: opens the chat scope
        Feed("Bob the hero shouts \"this is long enough to wrap and the next row reads" + CombatWire.ServerEol);
        Feed(row + CombatWire.ServerEol);
        Feed("\"");
        _session.Feed([0xFF, 0xFF]);
        Feed(CombatWire.ServerEol);
    }

    [Fact]
    public void AWrappedSpeechRowThatReadsLikeMovingInTheDark_DoesNotEndTheFight()
    {
        Attack();

        ShoutWrappedOnto("You move in the darkness...");

        Assert.True(_session.InCombat);
    }

    [Fact]
    public void TheSameRowAsTheGamesOwnLine_DoesEndIt()
    {
        Attack();

        Feed("You move in the darkness..." + CombatWire.ServerEol);

        Assert.False(_session.InCombat);
    }

    [Fact]
    public void AWrappedSpeechRowThatReadsLikeTheDark_DoesNotBlindThePlayer()
    {
        Attack();
        _events.Clear();

        ShoutWrappedOnto("It's too dark to see now.");

        Assert.DoesNotContain(_events, e => e.Kind == CombatEventKind.SightLost);
    }

    [Fact]
    public void TheSameLineAsTheGamesOwn_DoesBlindThePlayer()
    {
        Attack();
        _events.Clear();

        Feed("It's too dark to see now." + CombatWire.ServerEol);

        Assert.Contains(_events, e => e.Kind == CombatEventKind.SightLost);
    }

    [Fact]
    public void AWrappedSpeechRowThatReadsLikeAKill_DoesNotCloseTheFight()
    {
        Attack();

        ShoutWrappedOnto("You have killed the rat17.");

        Assert.True(_session.InCombat);
    }
}
