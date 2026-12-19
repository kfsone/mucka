using Mucka.Commands;
using Mucka.Store;

namespace Mucka.Combat;

/// <summary>
/// The open login's <c>persona_sessions</c> row: opened on game-mode entry, named once the character
/// is identified, and closed on game-mode exit with how the login ended, as <see cref="EndWatcher"/>
/// classified it. Not thread-safe; the connection drives it from the Feed thread, where every
/// game-mode and character event arrives.
/// </summary>
public sealed class PersonaSessionTracker
{
    private readonly MuckaStore _store;
    private readonly Action _worldEnded;

    /// <param name="worldEnded">Called when a login ends in a world reset, before its row is closed.</param>
    public PersonaSessionTracker(MuckaStore store, Action worldEnded)
    {
        _store = store;
        _worldEnded = worldEnded;
    }

    /// <summary>Classifier of how the open login is ending, fed the server's lines and codes by the caller.</summary>
    public SessionEndWatcher EndWatcher { get; } = new();

    /// <summary>The open login's row id, or null at the shell or when the store could not open one.</summary>
    public long? Id { get; private set; }

    /// <summary>
    /// How the login that ended last finished.
    ///
    /// <para>Captured at the exit: a reader on another thread may ask after the next login has
    /// begun.</para>
    /// </summary>
    public SessionDropReason LastEndReason { get; private set; } = SessionDropReason.Unknown;

    /// <summary>The open login's id on <see cref="Begin"/>, null on <see cref="End"/>. Rows recorded
    /// at the shell belong to no login, and saying so is better than attributing them to the character
    /// who just left.</summary>
    public event Action<long?>? Changed;

    /// <summary>Opens a row for a login that has just reached game mode.</summary>
    public void Begin(long startedMs, string? host)
    {
        // Defensive: two entries with no exit between them would otherwise strand the first row with
        // no end. Closing it here keeps every row's span meaningful even when the parser hiccups.
        if (Id is not null)
            End(startedMs);

        EndWatcher.Begin();
        Id = _store.BeginPersonaSession(startedMs, host);
        Changed?.Invoke(Id);
    }

    /// <summary>Closes the open row, if any, with the note for <see cref="EndWatcher"/>'s reason.</summary>
    public void End(long endedMs)
    {
        LastEndReason = EndWatcher.Reason;
        // The world is gone; the next banner names the new one. Covers a reset recognised by its
        // landing line when the C06 C06 was not corroborated.
        if (LastEndReason == SessionDropReason.Reset)
            _worldEnded();

        if (Id is long id)
            _store.EndPersonaSession(id, endedMs, PersonaSessionEndNote.For(LastEndReason));

        Id = null;
        EndWatcher.Begin();
        Changed?.Invoke(null);
    }

    /// <summary>Names the character on the open row; a blank name or no open row writes nothing.</summary>
    public void Name(string name)
    {
        if (Id is long id && !string.IsNullOrWhiteSpace(name))
            _store.NamePersonaSession(id, name);
    }

    /// <summary>Records the post-login score sheet on the open row; no open row writes nothing.</summary>
    public void RecordScoreSheet(long ts, int total, string rawText)
    {
        if (Id is long id)
            _store.RecordScoreSheet(id, ts, total, rawText);
    }
}
