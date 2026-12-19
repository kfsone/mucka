using System.Globalization;
using Microsoft.Data.Sqlite;
using MudSharp.Models;
using MudSharp.Session;
using Mucka.Commands;
using Mucka.Store;

namespace Mucka.Combat;

/// <summary>
/// Reconstructs <c>persona_sessions</c> for rows recorded before the table existed by replaying the
/// wire log through the parser that produced them, then attributes every unclaimed fact row to the
/// login it happened in. Reconstruction skips a run that already has sessions; attribution does not,
/// because the live path can leave rows unclaimed behind its own sessions.
///
/// <para>A login boundary is the server's game-mode transition, which only the C1 decoder sees, so it
/// is recovered by replay; nothing is inferred from timestamps or gaps. <c>Mucka.Store</c> has no
/// game model, so this is not a migration: it is idempotent, fills only what is empty and runs after
/// migration.</para>
///
/// <para>EVIDENCE: a login is unrecoverable where the bytes that announced it did not survive. A run's
/// wire can be pruned while it was still playing (run 1 of the operator's store: 8,905 wire records
/// ending an hour in, then swings for two more days). A run killed rather than closed never wrote
/// <c>mucka_runs.ended_ms</c> and is ineligible for replay (five of the operator's 38 runs). Those
/// leave 1,762 of 9,732 swings with no login. A fact row with no login is kept.</para>
///
/// <para>Opens its own short-lived connections; run off the UI thread (Invariant #1). WAL and the
/// busy timeout every connection sets cover the live writer.</para>
/// </summary>
public static class PersonaSessionBackfill
{
    /// <summary>One reconstructed login: when game mode was entered and left, who was playing, and
    /// how it finished.</summary>
    internal readonly record struct Login(long StartedMs, long? EndedMs, string? Persona, string? EndNote);

    /// <summary>
    /// Fills in every login the wire log can account for, then attributes unclaimed fact rows.
    /// Returns the number of <c>persona_sessions</c> rows created; attribution runs regardless.
    /// </summary>
    /// <param name="liveRunId">Run being recorded now; excluded from the replay. The backfill starts
    /// fire-and-forget while the connection feeds bytes, and a login completing in the wire log before
    /// the live insert would give this run a duplicate session row.</param>
    public static int Run(string databasePath, long? liveRunId = null,
        Action<string, Exception>? onError = null)
    {
        try
        {
            using var connection = MuckaDb.Open(databasePath);

            var created = 0;
            foreach (var runId in RunsNeedingBackfill(connection, liveRunId))
                created += ReconstructSessions(connection, runId);

            // Separate phase: reconstruction skips a run that has sessions, so rows the live path left
            // unclaimed there are reached only by attribution, which keys on the sessions themselves.
            AttributeUnclaimedRows(connection, liveRunId);

            return created;
        }
        catch (Exception ex)
        {
            // Best-effort: unattributed history is worse than attributed history and better than a
            // client that will not start.
            onError?.Invoke("PersonaSessionBackfill (older rows stay unattributed)", ex);
            return 0;
        }
    }

    /// <summary>
    /// Runs that still have wire bytes and no logins recorded against them, excluding the live one.
    ///
    /// <para>"No logins" is the idempotence guard for a finished run. A run still going passes
    /// through "has wire, no sessions yet" before its first login, and replaying it would add a
    /// session for a login the live path is about to record.</para>
    ///
    /// <para>Every unfinished run is excluded, not only <paramref name="liveRunId"/>: a
    /// <c>mucka_runs</c> row gets its <c>ended_ms</c> when its store is disposed, so a null one may
    /// belong to a live process, and several clients can run at once (0003_persona_sessions.sql). A run
    /// left unfinished by a crash is never backfilled and keeps its rows unattributed.</para>
    /// </summary>
    private static List<long> RunsNeedingBackfill(SqliteConnection connection, long? liveRunId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT DISTINCT w.mucka_run_id
            FROM wire w
            JOIN mucka_runs r ON r.id = w.mucka_run_id
            WHERE r.ended_ms IS NOT NULL
              AND w.mucka_run_id IS NOT $live
              AND NOT EXISTS (SELECT 1 FROM persona_sessions p WHERE p.mucka_run_id = w.mucka_run_id)
            ORDER BY w.mucka_run_id;
            """;
        command.Parameters.AddWithValue("$live", (object?)liveRunId ?? DBNull.Value);
        var runs = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            runs.Add(reader.GetInt64(0));
        return runs;
    }

    private static int ReconstructSessions(SqliteConnection connection, long runId)
    {
        var logins = ReplayLogins(connection, runId);
        if (logins.Count == 0)
            return 0;

        var host = HostOf(connection, runId);
        using var transaction = connection.BeginTransaction();

        foreach (var login in logins)
            InsertSession(connection, transaction, runId, host, login);

        transaction.Commit();
        return logins.Count;
    }

    /// <summary>One login's span: the rows it may claim.</summary>
    private readonly record struct Window(long Id, long From, long To);

    /// <summary>
    /// Hands every still-unclaimed fact row to the login it happened in.
    ///
    /// <para>Idempotent: it fills only nulls, so a second run over the same rows does nothing.</para>
    ///
    /// <para>The <see cref="AnythingUnattributed"/> guard bounds the cost, it does not reach zero.
    /// Rows that no login can ever claim stay null for ever - see the note on this class - so on a
    /// store that holds any, the guard passes on every start-up and the full pass runs every time.
    /// That is five short UPDATEs per login against an indexed column, which is cheap; the guard is
    /// there for the store that has none, not as a promise that work eventually stops.</para>
    /// </summary>
    private static void AttributeUnclaimedRows(SqliteConnection connection, long? liveRunId)
    {
        if (!AnythingUnattributed(connection))
            return;

        var windows = BoundedSessions(connection, liveRunId);
        if (windows.Count == 0)
            return;

        using var transaction = connection.BeginTransaction();
        foreach (var window in windows)
            AttributeRows(connection, transaction, window);
        transaction.Commit();
    }

    private static bool AnythingUnattributed(SqliteConnection connection)
    {
        foreach (var (table, _) in FactTables)
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT EXISTS(SELECT 1 FROM {table} WHERE persona_session_id IS NULL);";
            if (Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Every login that has a definite end, oldest first.
    ///
    /// <para>A login with no recorded exit (Mucka closed while logged in) ends where the next login in
    /// the same run begins, or failing that where the run ended.</para>
    ///
    /// <para>Unfinished runs are excluded, so <c>r.ended_ms</c> is never null and a window always has
    /// an upper bound; <see cref="AttributeRows"/> takes a <c>long</c> for that reason.</para>
    ///
    /// <para>Concurrent runs are not resolvable here. The fact tables carry the login but not the run,
    /// so where two runs overlap, a row inside both windows goes to the login that started first
    /// (ordered by <c>started_ms</c>). EVIDENCE: 81 swings of 9,461 in the operator's store. Stamping
    /// the run on every fact row would resolve it.</para>
    /// </summary>
    private static List<Window> BoundedSessions(SqliteConnection connection, long? liveRunId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT p.id, p.started_ms,
                   COALESCE(
                       p.ended_ms,
                       (SELECT MIN(q.started_ms) - 1 FROM persona_sessions q
                         WHERE q.mucka_run_id = p.mucka_run_id AND q.started_ms > p.started_ms),
                       r.ended_ms) AS ends
            FROM persona_sessions p
            JOIN mucka_runs r ON r.id = p.mucka_run_id
            WHERE r.ended_ms IS NOT NULL
              AND p.mucka_run_id IS NOT $live
              AND COALESCE(r.client_version, '') NOT LIKE '%' || $imported
            ORDER BY p.started_ms, p.id;
            """;
        command.Parameters.AddWithValue("$live", (object?)liveRunId ?? DBNull.Value);
        command.Parameters.AddWithValue("$imported", RunTransfer.ImportedMark);
        var windows = new List<Window>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            windows.Add(new Window(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        return windows;
    }

    /// <summary>
    /// Feeds one run's received bytes back through <see cref="MudSession"/> and records where game
    /// mode opened and closed. Each boundary is stamped with the timestamp of the wire record that
    /// carried it, so the reconstructed instants are the ones the rows were written against rather
    /// than today's.
    /// </summary>
    private static List<Login> ReplayLogins(SqliteConnection connection, long runId)
        => ReplayLogins(ReadReceived(connection, runId));

    private static IEnumerable<(long Ts, byte[] Data)> ReadReceived(SqliteConnection connection, long runId)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT ts_ms, data FROM wire WHERE mucka_run_id = $run AND direction = 0 ORDER BY seq;";
        command.Parameters.AddWithValue("$run", runId);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetInt64(0), (byte[])reader[1]);
    }

    /// <summary>
    /// The replay itself, over a run's received records.
    /// </summary>
    private static List<Login> ReplayLogins(IEnumerable<(long Ts, byte[] Data)> received)
    {
        var logins = new List<Login>();
        long? openedAt = null;
        string? persona = null;
        var watcher = new SessionEndWatcher();
        var ts = 0L;   // the wire record being fed; every instant recorded comes from this

        using var session = new MudSession(new MudSessionOptions
        {
            // No probes: there is no socket to send them on, and a replay must not invent traffic
            // that was never in the log.
            FesHeartbeatInterval = TimeSpan.FromDays(1),
            StaleProbeDelay = TimeSpan.FromDays(1),
        });
        // The combat clock is left alone - it is internal to mudsharp, and nothing here reads a combat
        // event. Game mode and character identity come off the C1 stream and the score sheet, neither
        // of which consults a clock. Every instant recorded below is the WIRE record's own ts.
        // A run that never asked for the score sheet leaves CharacterIdentified silent, so the login is
        // named from the persona menu and the slot number answered at it.
        var menu = new System.Text.StringBuilder();
        IReadOnlyList<PersonaSlot>? slots = null;
        string? picked = null;
        session.GameModeEntered += () => { openedAt = ts; persona = picked; picked = null; watcher.Begin(); };
        session.CharacterIdentified += name => persona = name;

        // WorldResetLanded is not subscribed: MudSession corroborates it against DateTime.UtcNow
        // before raising it, which cannot pass on recorded bytes. The watcher takes the reset from
        // its own line instead (ShellText.IsWorldResetLandingLine).
        session.PersonaWiped += watcher.NotePersonaWiped;
        session.LineReady += line =>
        {
            if (openedAt is not null)
            {
                watcher.NoteLine(line.PlainText);
                return;
            }

            if (slots is null)
            {
                // The buffer restarts at the menu's own opening line, so a long splash before it can
                // never push the marker out; with no marker in it, it is only ever pre-menu text.
                const string marker = "personae available to you";
                if (line.PlainText.Contains(marker, StringComparison.OrdinalIgnoreCase)
                    || (menu.Length > 4096 && menu.ToString().IndexOf(marker, StringComparison.OrdinalIgnoreCase) < 0))
                    menu.Clear();
                menu.Append(line.PlainText).Append(' ');
                slots = ShellText.TryParsePersonaSlots(ShellText.NormalizeWhitespace(menu.ToString()));
                if (slots is not null)
                    menu.Clear();
            }
            else if (line.PlainText.TrimStart('*').Trim() is { Length: > 0 } answer)
            {
                // The first non-empty line after the menu is the server's echo of the answer, and it
                // arrives on the end of the unterminated "*" prompt: the wire carries "*2".
                // A slot number, or the persona's name typed in full.
                picked = int.TryParse(answer, out var number)
                    ? slots.FirstOrDefault(s => s.Slot == number && !s.IsUnused)?.Name
                    : slots.FirstOrDefault(s => !s.IsUnused
                        && string.Equals(s.Name, answer, StringComparison.OrdinalIgnoreCase))?.Name;
                slots = null;
            }
        };

        session.GameModeExited += () =>
        {
            if (openedAt is long started)
                logins.Add(new Login(started, ts, persona, PersonaSessionEndNote.For(watcher.Reason)));
            openedAt = null;
            persona = null;
            slots = null;
            menu.Clear();
            watcher.Begin();
        };

        foreach (var (recordTs, data) in received)
        {
            ts = recordTs;
            session.Feed(data);
        }

        // A run whose log ends mid-game - the client was killed, or the capture was truncated.
        if (openedAt is long stillOpen)
            logins.Add(new Login(stillOpen, null, persona, PersonaSessionEndNote.For(watcher.Reason)));

        return logins;
    }

    private static string? HostOf(SqliteConnection connection, long runId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT host FROM mucka_runs WHERE id = $run;";
        command.Parameters.AddWithValue("$run", runId);
        return command.ExecuteScalar() as string;
    }

    private static long InsertSession(SqliteConnection connection, SqliteTransaction transaction,
        long runId, string? host, Login login)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO persona_sessions (mucka_run_id, persona, host, started_ms, ended_ms, ended_note)
            VALUES ($run, $persona, $host, $started, $ended, $note);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$persona", (object?)login.Persona ?? DBNull.Value);
        command.Parameters.AddWithValue("$host", (object?)host ?? DBNull.Value);
        command.Parameters.AddWithValue("$started", login.StartedMs);
        command.Parameters.AddWithValue("$ended", (object?)login.EndedMs ?? DBNull.Value);
        command.Parameters.AddWithValue("$note", (object?)login.EndNote ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>The fact tables and the column each stamps its own time in.</summary>
    private static readonly (string Table, string Column)[] FactTables =
    [
        ("swings", "ts"),
        ("fights", "started_at_ms"),
        ("score_events", "ts"),
        ("npc_stamina_reads", "ts"),
        ("encounters", "started_at_ms"),
    ];

    private static void AttributeRows(SqliteConnection connection, SqliteTransaction transaction,
        Window window)
    {
        foreach (var (table, column) in FactTables)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // IS NULL is what makes this idempotent AND what stops it stealing rows a live login
            // already claimed. Identifiers are compile-time literals from FactTables above.
            command.CommandText =
                $"UPDATE {table} SET persona_session_id = $id " +
                $"WHERE persona_session_id IS NULL AND {column} BETWEEN $from AND $to;";
            command.Parameters.AddWithValue("$id", window.Id);
            command.Parameters.AddWithValue("$from", window.From);
            command.Parameters.AddWithValue("$to", window.To);
            command.ExecuteNonQuery();
        }
    }
}
