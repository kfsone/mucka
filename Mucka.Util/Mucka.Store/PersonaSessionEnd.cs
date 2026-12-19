namespace Mucka.Store;

/// <summary>
/// The vocabulary of <c>persona_sessions.ended_note</c>: how a login finished, as far as the client
/// could tell.
///
/// <para>Advisory. A crash leaves both this and <c>ended_ms</c> empty, and a deliberate logout timed
/// just before a reset is indistinguishable from one unrelated to it. A missing note does not mean
/// none of these happened (see the column comment in 0003_persona_sessions.sql); a
/// <see cref="Died"/> note does mean a death.</para>
/// </summary>
public static class PersonaSessionEnd
{
    /// <summary>The world reset: the server terminated and logged everyone out. Live, taken from the
    /// C06 C06 landing code; a replay takes it from the landing line
    /// (ShellText.IsWorldResetLandingLine).</summary>
    public const string Reset = "reset";

    /// <summary>The player quit (MUD2 prints <c>Cheerio!</c>).</summary>
    public const string Quit = "quit";

    /// <summary>
    /// An ordinary death: the persona survives and is still in the list at the next login.
    ///
    /// <para>Detected by an end-of-game summary ("Overall, you scored/lost N points this game.")
    /// with no <c>Cheerio!</c>. EVIDENCE: over the whole wire corpus every such summary is paired
    /// with a <c>Cheerio!</c> except two, the operator's two known deaths (a drowning and a marsh-gas
    /// explosion).</para>
    ///
    /// <para>No C1 code marks death. The nearest, C18, also precedes scripted events (a lever trap, a
    /// chute ride) across at least fourteen runs.</para>
    /// </summary>
    public const string Died = "died";

    /// <summary>The persona was wiped - the touchstone, and whatever else MUD2 does this for. Taken
    /// from the server's own C08+C13 (MudSession.PersonaWiped), not from the "Not updating persona."
    /// line that accompanies it.</summary>
    public const string Permadeath = "permadeath";
}
