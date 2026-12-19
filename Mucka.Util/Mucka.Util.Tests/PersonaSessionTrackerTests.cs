using Mucka.Combat;
using Mucka.Commands;
using Mucka.Store;

namespace Mucka.Util.Tests;

/// <summary>
/// One <c>persona_sessions</c> row per login: opened on entry, closed on exit with the note for how the
/// watcher classified the login, and never left open by a second entry. Consumers are told the open
/// row's id, and null at the shell.
/// </summary>
public sealed class PersonaSessionTrackerTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "mucka-persona-session-tests", Guid.NewGuid().ToString("N"));
    private readonly MuckaStore _store;
    private readonly PersonaSessionTracker _tracker;
    private readonly List<long?> _changes = [];
    private int _worldsEnded;

    public PersonaSessionTrackerTests()
    {
        Directory.CreateDirectory(_directory);
        _store = TestStore.Open(Path.Combine(_directory, MuckaDb.DefaultFileName));
        _tracker = new PersonaSessionTracker(_store, () => _worldsEnded++);
        _tracker.Changed += _changes.Add;
    }

    public void Dispose()
    {
        TestStore.Close(_store);
        TestStore.ReleasePools(_directory);
        try { Directory.Delete(_directory, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private sealed record Row(long Id, long StartedMs, string? Host, string? Persona, long? EndedMs, string? EndedNote);

    private List<Row> Rows()
    {
        using var connection = MuckaDb.OpenRead(_store.Path);
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT id, started_ms, host, persona, ended_ms, ended_note FROM persona_sessions ORDER BY id;";
        using var reader = command.ExecuteReader();
        var rows = new List<Row>();
        while (reader.Read())
            rows.Add(new Row(reader.GetInt64(0), reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        return rows;
    }

    [Fact]
    public void BeginOpensARowAndTellsTheConsumersItsId()
    {
        _tracker.Begin(1_000, "mud2.co.uk");

        var row = Assert.Single(Rows());
        Assert.Equal(row.Id, _tracker.Id);
        Assert.Equal([row.Id], _changes);
        Assert.Equal(1_000, row.StartedMs);
        Assert.Equal("mud2.co.uk", row.Host);
        Assert.Null(row.EndedMs);
    }

    [Fact]
    public void EndClosesTheRowWithTheWatchersNote()
    {
        _tracker.Begin(1_000, "h");
        _tracker.EndWatcher.NotePersonaWiped();
        _tracker.End(2_000);

        var row = Assert.Single(Rows());
        Assert.Equal(2_000, row.EndedMs);
        Assert.Equal(PersonaSessionEnd.Permadeath, row.EndedNote);
        Assert.Equal(SessionDropReason.Permadeath, _tracker.LastEndReason);
        Assert.Null(_tracker.Id);
        Assert.Equal([row.Id, null], _changes);
        Assert.Equal(0, _worldsEnded);
    }

    [Fact]
    public void AnUnclassifiedEndLeavesTheNoteEmpty()
    {
        _tracker.Begin(1_000, "h");
        _tracker.End(2_000);

        var row = Assert.Single(Rows());
        Assert.Equal(2_000, row.EndedMs);
        Assert.Null(row.EndedNote);
        Assert.Equal(SessionDropReason.Unknown, _tracker.LastEndReason);
    }

    [Fact]
    public void ASecondEntryClosesTheFirstRow()
    {
        _tracker.Begin(1_000, "h");
        _tracker.Begin(5_000, "h");

        var rows = Rows();
        Assert.Equal(2, rows.Count);
        Assert.Equal(5_000, rows[0].EndedMs);
        Assert.Null(rows[1].EndedMs);
        Assert.Equal(rows[1].Id, _tracker.Id);
        Assert.Equal([rows[0].Id, null, rows[1].Id], _changes);
    }

    [Fact]
    public void AResetEndsTheWorldAndTheNextLoginStartsUnclassified()
    {
        _tracker.Begin(1_000, "h");
        _tracker.EndWatcher.NoteWorldResetLanded();
        _tracker.End(2_000);

        Assert.Equal(1, _worldsEnded);
        Assert.Equal(PersonaSessionEnd.Reset, Rows()[0].EndedNote);

        _tracker.Begin(3_000, "h");
        _tracker.End(4_000);

        Assert.Equal(1, _worldsEnded);
        Assert.Equal(SessionDropReason.Unknown, _tracker.LastEndReason);
        Assert.Null(Rows()[1].EndedNote);
    }

    [Fact]
    public void AQuitIsNotTheEndOfTheWorld()
    {
        _tracker.Begin(1_000, "h");
        _tracker.EndWatcher.NoteLine("Cheerio!");
        _tracker.End(2_000);

        Assert.Equal(0, _worldsEnded);
        Assert.Equal(PersonaSessionEnd.Quit, Rows()[0].EndedNote);
    }

    [Fact]
    public void AQuitSeenAtTheShellDoesNotClassifyTheNextLogin()
    {
        _tracker.End(500);
        _tracker.EndWatcher.NoteLine("Cheerio!");
        _tracker.Begin(1_000, "h");
        _tracker.End(2_000);

        Assert.Equal(SessionDropReason.Unknown, _tracker.LastEndReason);
        Assert.Null(Assert.Single(Rows()).EndedNote);
    }

    [Fact]
    public void AnEndAtTheShellWritesNothingAndStillTellsTheConsumers()
    {
        _tracker.End(2_000);

        Assert.Empty(Rows());
        Assert.Equal([null], _changes);
    }

    [Fact]
    public void ANameIsWrittenOnlyToAnOpenRowAndOnlyWhenNotBlank()
    {
        _tracker.Name("Nobody");
        _tracker.Begin(1_000, "h");
        _tracker.Name("   ");
        Assert.Null(Rows()[0].Persona);

        _tracker.Name("Ollie");
        _tracker.End(2_000);
        _tracker.Name("Awlie");

        Assert.Equal("Ollie", Assert.Single(Rows()).Persona);
    }

    [Fact]
    public void AScoreSheetIsRecordedOnlyOnAnOpenRow()
    {
        _tracker.RecordScoreSheet(500, 100, "before");
        _tracker.Begin(1_000, "h");
        _tracker.RecordScoreSheet(1_500, 19_214, "Score: 19,214");

        using var connection = MuckaDb.OpenRead(_store.Path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT persona_session_id, total, raw_text FROM score_sheets;";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(_tracker.Id, reader.GetInt64(0));
        Assert.Equal(19_214, reader.GetInt32(1));
        Assert.Equal("Score: 19,214", reader.GetString(2));
        Assert.False(reader.Read());
    }
}
