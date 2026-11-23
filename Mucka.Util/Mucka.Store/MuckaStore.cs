using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace Mucka.Store;

/// <summary>
/// The one owner of the one database. Opens <c>~/.mucka/mucka.db</c>, writes its <c>mucka_runs</c> row,
/// and runs the single background writer thread that owns the only write connection for as long as the store
/// lives. Every producer - the swing ledger, the fight history store, the clog writer, the wire log -
/// builds a row on its own thread and hands it over; none of them touches SQLite.
///
/// <para><b>Lifetime is one connection to MUD2</b>, not one app run: MuckaConnection is constructed per
/// connection attempt and constructs this with itself. One store is one <c>mucka_runs</c> row, which spans every login inside it.</para>
///
/// <para><b>Threading.</b> <see cref="Enqueue"/> is called from the socket read loop, the socket write
/// loop and the Feed thread, concurrently. It serialises nothing and does no I/O - it is a channel
/// write. Exactly one thread reads, batching whatever is queued into one transaction. This is Invariant
/// #1 at the storage layer.</para>
///
/// <para><b>The queue is unbounded.</b> The bound it used to have defended against a writer wedged
/// behind SQLite's own lock, which was a real failure when four writers shared the file; with one
/// writer there is no such lock to lose. What is left is a stalled disk, and at the measured average
/// wire rate of 0.156 KB/s (13 sessions, 18.11 play-hours, 10-13 Sep 2026) an hour of total write
/// stall is about half a megabyte of backlog.</para>
///
/// <para><b>A dead writer stops accepting.</b> If the task falls over - the disk fills, the file is
/// deleted underneath it - <see cref="IsFaulted"/> is set, whatever is queued is discarded and
/// <see cref="Enqueue"/> becomes a no-op. Continuing to accept would be worse - a queue with no reader
/// is a memory leak whose size is the rest of the session.</para>
///
/// <para><b>Only a locked database is retried.</b> A batch that fails with SQLITE_BUSY or
/// SQLITE_LOCKED (another process holds the write lock past <see cref="MuckaDb.BusyTimeoutMs"/>) is
/// rolled back and written again, whole and in order, after a backoff
/// (<see cref="StoreWriterPolicy"/>); it stays in the writer's hands, and rows queued meanwhile follow
/// it. Any other failure, and a lock still held after the last attempt, faults the store. Retrying
/// anything else would turn one failure into one per row forever.</para>
/// </summary>
public sealed class MuckaStore : IDisposable
{
    /// <summary>How long <see cref="Dispose"/> waits for the writer to drain. Bounded so an app exit
    /// cannot hang; long enough that the handful of rows normally in flight always land.</summary>
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    private readonly Channel<IStoreRow> _queue =
        Channel.CreateUnbounded<IStoreRow>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly string _path;
    private readonly string _host;
    private readonly string? _accountId;
    private readonly SqliteConnection? _connection;
    private readonly StoreWrite? _write;
    private readonly Thread? _writerThread;
    private readonly Action<string, Exception>? _onError;

    // Set by every Enqueue, and by Dispose; the writer thread waits on it and resets it before each
    // pass. A thread of its own waits on an event rather than on the channel's async wait, because
    // that wait resumes on a thread-pool thread, and a pool whose threads are all blocked would hold
    // the writer back past DrainTimeout.
    private readonly ManualResetEventSlim _wake = new(false);
    private volatile bool _stopping;

    // Held by the writer for each batch, so the writer's connection is never used by two threads.
    private readonly object _batchGate = new();

    private readonly StoreWriterPolicy _policy;

    // Rows taken off the queue and not yet committed: what a retry writes again. Writer thread only.
    private readonly List<IStoreRow> _batch = [];

    private volatile bool _disposed;
    private volatile bool _faulted;

    /// <summary>
    /// Opens the store and begins a session against <paramref name="host"/>.
    ///
    /// <para><b>The database is opened here, on the caller's thread, and a failure to open it is
    /// reported here.</b> A failure that is not reported at start is a failure that is never reported:
    /// this is a store that is switched on once and then trusted forever. The session row is written
    /// before the writer thread starts, so <see cref="SessionId"/> is available immediately and nothing
    /// has to reach into the connection behind the writer's back.</para>
    ///
    /// <para>A store that could not be opened does not throw and does not block the connection - the
    /// point of the client is to play MUD2. It comes up <see cref="IsFaulted"/>, and every
    /// <see cref="Enqueue"/> is a no-op for the rest of the session.</para>
    /// </summary>
    /// <param name="wireHealedAtStart">Writes the run with <c>wire_healed_ms</c> already set, for a
    /// writer that joins the reads of each prompt-bounded unit as it records, so the heal at launch has
    /// nothing to do for it. A crash leaves the few rows of the unit open as the reads they arrived in,
    /// and they stay that way. Every run is written with its <c>wire_unwrapped</c> row: the client sends
    /// no width (<c>ClientModeEntry</c>), so the server wraps nothing in it.</param>
    /// <param name="writerPolicy">How the writer waits on a locked database; null is
    /// <see cref="StoreWriterPolicy.Default"/>.</param>
    public MuckaStore(string path, string host, string? clientVersion = null,
        Action<string, Exception>? onError = null, string? accountId = null, bool wireHealedAtStart = false,
        StoreWriterPolicy? writerPolicy = null)
    {
        _path = path;
        _onError = onError;
        _host = host;
        _accountId = AccountBackfill.Normalize(accountId);
        _policy = writerPolicy ?? StoreWriterPolicy.Default;

        SqliteConnection? connection = null;
        try
        {
            connection = MuckaDb.Open(path);
            MuckaDb.SetBusyTimeout(connection, _policy.BusyTimeoutMs);
            // SQLite gives up on a lock after busy_timeout; Microsoft.Data.Sqlite then retries the
            // statement until the command timeout, whose default is 30 s. The writer's batch is
            // retried here instead, so the command timeout is brought down to the same figure.
            connection.DefaultTimeout = Math.Max(1, (int)Math.Ceiling(_policy.BusyTimeoutMs / 1000.0));
            SessionId = InsertSession(connection, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                host, clientVersion, _accountId, wireHealedAtStart);
        }
        catch (Exception ex)
        {
            connection?.Dispose();
            _faulted = true;
            _onError?.Invoke("MuckaStore.Open (nothing will be recorded this session)", ex);
            return;
        }

        _connection = connection;
        _write = new StoreWrite(connection);
        _writerThread = new Thread(Drain) { IsBackground = true, Name = "MuckaStore writer" };
        _writerThread.Start();
    }

    /// <summary>Where this store is writing. Shown to the player.</summary>
    public string Path => _path;

    /// <summary>This store's row in <c>mucka_runs</c> - one run of the client, spanning every login,
    /// logout and world reset inside it. What <c>wire.mucka_run_id</c> points at, and what a
    /// <c>persona_sessions</c> row belongs to.</summary>
    public long SessionId { get; }

    /// <summary>True once the background writer has died. Nothing more is recorded after this; the
    /// failure has been handed to the error callback.</summary>
    public bool IsFaulted => _faulted;

    /// <summary>
    /// Opens a persona session - one login of one character - and returns its id, which every row
    /// recorded until the next login carries. Null if the store is faulted or the insert fails; a
    /// recording gap is preferable to taking the connection down.
    ///
    /// <para><b>Its own short-lived connection, not the writer's.</b> The id has to come back
    /// immediately so rows can be stamped with it, and the writer's connection is deliberately not
    /// reachable from outside the drain loop - see the constructor. This runs once per login, not on
    /// any hot path, and WAL plus the 5-second busy timeout cover the overlap with the writer.</para>
    /// </summary>
    public long? BeginPersonaSession(long startedMs, string? host)
    {
        if (_disposed || _faulted) return null;
        try
        {
            using var connection = new SqliteConnection(MuckaDb.ConnectionString(_path));
            connection.Open();
            MuckaDb.SetBusyTimeout(connection);
            using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO persona_sessions (mucka_run_id, started_ms, host) VALUES ($run, $started, $host); " +
                "SELECT last_insert_rowid();";
            command.Parameters.AddWithValue("$run", SessionId);
            command.Parameters.AddWithValue("$started", startedMs);
            command.Parameters.AddWithValue("$host", string.IsNullOrWhiteSpace(host) ? DBNull.Value : host.Trim());
            return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        catch (Exception ex)
        {
            _onError?.Invoke("MuckaStore.BeginPersonaSession (this login will not be attributed)", ex);
            return null;
        }
    }

    /// <summary>Names the character on an open persona session, once the post-login score reply has
    /// identified it. Separate from <see cref="BeginPersonaSession"/> because game mode is entered
    /// before the game says who you are.</summary>
    public void NamePersonaSession(long personaSessionId, string persona)
        => UpdatePersonaSession(personaSessionId,
            "UPDATE persona_sessions SET persona = $value WHERE id = $id;", persona,
            "MuckaStore.NamePersonaSession");

    /// <summary>Records the total the post-login score sheet printed on an open persona session: what
    /// the character's score is as the Session starts, whatever it earned where nothing recorded it
    /// (<c>score_sheets</c>).</summary>
    public void RecordScoreSheet(long personaSessionId, long ts, int total, string rawText)
    {
        if (_disposed || _faulted) return;
        try
        {
            using var connection = new SqliteConnection(MuckaDb.ConnectionString(_path));
            connection.Open();
            MuckaDb.SetBusyTimeout(connection);
            using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO score_sheets (persona_session_id, ts, total, raw_text) VALUES ($id, $ts, $total, $raw);";
            command.Parameters.AddWithValue("$id", personaSessionId);
            command.Parameters.AddWithValue("$ts", ts);
            command.Parameters.AddWithValue("$total", total);
            command.Parameters.AddWithValue("$raw", rawText);
            command.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _onError?.Invoke("MuckaStore.RecordScoreSheet", ex);
        }
    }

    /// <summary>Closes a persona session. <paramref name="note"/> is advisory only - see the column
    /// comment in 0003_persona_sessions.sql; a crash leaves both it and ended_ms empty.</summary>
    public void EndPersonaSession(long personaSessionId, long endedMs, string? note)
    {
        UpdatePersonaSession(personaSessionId,
            "UPDATE persona_sessions SET ended_ms = $ended, ended_note = $value WHERE id = $id;",
            note, "MuckaStore.EndPersonaSession", endedMs);
    }

    /// <summary>
    /// Ends every earlier run of this store's account on this host that never ended, and its logins,
    /// at the last wire record the run holds. Called when a login reaches game mode.
    ///
    /// <para>What makes it safe is that an account is logged in once: a new login of an account that is
    /// reaching game mode means no earlier run of that account is still playing, whatever its
    /// <c>ended_ms</c> says. Anything else is left alone, however old - another account's run may be
    /// alive, and so may one of this account on another host. A store with no account id (a login typed
    /// by hand) closes nothing.</para>
    ///
    /// <para>The end is the run's own last wire record, never the new login's time: the gap between the
    /// two is exactly the stretch nobody recorded. A run with no wire at all ends at its start.</para>
    ///
    /// <para>Its own short-lived connection, in two steps: the last-record scan of <c>wire</c>, which has
    /// no index on its run, reads without holding the write lock, and only the small UPDATEs write.
    /// Returns how many runs were ended. Must not run on the Feed thread.</para>
    /// </summary>
    public int CloseAbandonedRuns()
    {
        if (_disposed || _faulted || _accountId is null) return 0;
        try
        {
            using var connection = new SqliteConnection(MuckaDb.ConnectionString(_path));
            connection.Open();
            MuckaDb.SetBusyTimeout(connection);

            var abandoned = new List<(long Id, long StartedMs)>();
            using (var find = connection.CreateCommand())
            {
                find.CommandText = """
                    SELECT id, started_ms FROM mucka_runs
                    WHERE ended_ms IS NULL AND id <> $self AND account_id = $account AND host IS $host;
                    """;
                find.Parameters.AddWithValue("$self", SessionId);
                find.Parameters.AddWithValue("$account", _accountId);
                find.Parameters.AddWithValue("$host", _host);
                using var reader = find.ExecuteReader();
                while (reader.Read())
                    abandoned.Add((reader.GetInt64(0), reader.GetInt64(1)));
            }
            if (abandoned.Count == 0) return 0;

            var lastRecord = new Dictionary<long, long>();
            using (var scan = connection.CreateCommand())
            {
                scan.CommandText = "SELECT mucka_run_id, MAX(ts_ms) FROM wire GROUP BY mucka_run_id;";
                using var reader = scan.ExecuteReader();
                while (reader.Read())
                    lastRecord[reader.GetInt64(0)] = reader.GetInt64(1);
            }

            using var transaction = connection.BeginTransaction();
            foreach (var (id, startedMs) in abandoned)
            {
                var endedMs = lastRecord.TryGetValue(id, out var last) ? Math.Max(last, startedMs) : startedMs;
                // Only a run that is still open: a second client closing the same run first is not
                // overwritten.
                using var close = connection.CreateCommand();
                close.Transaction = transaction;
                close.CommandText = """
                    UPDATE persona_sessions SET ended_ms = $ended
                    WHERE mucka_run_id = $id AND ended_ms IS NULL
                      AND EXISTS (SELECT 1 FROM mucka_runs WHERE id = $id AND ended_ms IS NULL);
                    UPDATE mucka_runs SET ended_ms = $ended WHERE id = $id AND ended_ms IS NULL;
                    """;
                close.Parameters.AddWithValue("$ended", endedMs);
                close.Parameters.AddWithValue("$id", id);
                close.ExecuteNonQuery();
            }
            transaction.Commit();
            return abandoned.Count;
        }
        catch (Exception ex)
        {
            _onError?.Invoke("MuckaStore.CloseAbandonedRuns (earlier runs stay open)", ex);
            return 0;
        }
    }

    private void UpdatePersonaSession(long id, string sql, string? value, string what, long? endedMs = null)
    {
        if (_disposed || _faulted) return;
        try
        {
            using var connection = new SqliteConnection(MuckaDb.ConnectionString(_path));
            connection.Open();
            MuckaDb.SetBusyTimeout(connection);
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
            if (endedMs is long ended)
                command.Parameters.AddWithValue("$ended", ended);
            command.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            _onError?.Invoke($"{what} (the session row stays as it is)", ex);
        }
    }

    /// <summary>Hands one row to the writer. Cheap, thread-safe, never blocks, never throws.</summary>
    public void Enqueue(IStoreRow row)
    {
        if (_disposed || _faulted) return;
        _queue.Writer.TryWrite(row);
        // Once per pass: while the writer is busy the event is already set, so a producer pays a read.
        // The fence orders the write before that read, as the writer's Reset orders its read of the queue.
        Interlocked.MemoryBarrier();
        if (!_wake.IsSet) _wake.Set();
    }

    /// <summary>Stops accepting, drains what is queued and stamps the session's end time. Blocks up
    /// to <see cref="DrainTimeout"/>, so an app exit cannot lose what is buffered and cannot hang on
    /// it either.
    ///
    /// <para>What that does NOT cover: a producer that passed the <c>_disposed</c> check just before
    /// this ran can call <c>TryWrite</c> after the channel is completed, and that row is dropped
    /// silently. It is bounded to whatever one producer emits in the instant of shutdown, and
    /// <c>MuckaConnection</c> disposes every writer before the store precisely so the producers have
    /// stopped first. Closing the hole properly means a lock on the enqueue path, which is a lock on
    /// the socket threads' path, and that is a worse trade than losing a record at disconnect.</para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _queue.Writer.TryComplete();
        _stopping = true;
        _wake.Set();
        try
        {
            _writerThread?.Join(DrainTimeout);
        }
        catch
        {
            // Best-effort: Dispose must never throw during shutdown.
        }
    }

    /// <summary>The single background writer, on a thread of its own. Owns the only write connection for
    /// the store's lifetime. Each pass writes everything queued; the pass after <see cref="Dispose"/>
    /// sets <c>_stopping</c> is the last, and it reads the flag before it drains, so every row queued
    /// before the flag was set is in it - the "nothing queued is lost on shutdown" property
    /// <see cref="Dispose"/> relies on.</summary>
    private void Drain()
    {
        var reader = _queue.Reader;
        try
        {
            bool last;
            do
            {
                _wake.Wait();
                // Reset first, then read the flag: a Dispose that sets it after the reset leaves the
                // event set for the next pass, and one that set it before is seen here.
                _wake.Reset();
                last = _stopping;
                lock (_batchGate)
                    WriteBatch(reader);
            }
            while (!last);
            lock (_batchGate)
                CloseSession();
        }
        catch (Exception ex)
        {
            _faulted = true;
            // The batch that threw rolled back whole - one transaction, so the rows before the bad
            // one in it are gone too, not just the ones behind it in the queue.
            var discarded = _batch.Count + DiscardQueued(reader);
            _batch.Clear();
            _onError?.Invoke(
                $"MuckaStore.Drain (recording stopped for this session; {discarded} queued rows dropped)",
                ex);
        }
        finally
        {
            _write!.DisposeCommands();
            _connection!.Dispose();
        }
    }

    /// <summary>
    /// Writes everything already queued in one transaction, and again after a backoff while the
    /// database is locked, up to <see cref="StoreWriterPolicy.MaxAttempts"/> attempts.
    ///
    /// <para><b>A row that throws takes the store down with it</b>, through <see cref="Drain"/>'s
    /// handler: one failure policy, not two. The writers this replaced caught per row and carried on,
    /// which reads as resilience and is not - with one arbiter the only two things that make a row
    /// throw are a dead database and a schema bug, and swallowing either produces an error per row
    /// forever with nothing that ever says the recording has stopped being trustworthy. Faulting
    /// reports once, to the terminal, at the moment it happens. A locked database is neither: the
    /// batch is kept and retried (<see cref="IsLocked"/>).</para>
    /// </summary>
    private void WriteBatch(ChannelReader<IStoreRow> reader)
    {
        while (reader.TryRead(out var row))
            _batch.Add(row);
        if (_batch.Count == 0)
            return;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                CommitBatch();
                _batch.Clear();
                return;
            }
            catch (Exception ex) when (attempt < _policy.MaxAttempts && IsLocked(ex))
            {
                Thread.Sleep(_policy.RetryBackoff * (1 << (attempt - 1)));
            }
        }
    }

    /// <summary>Whether <paramref name="ex"/> is, or wraps, SQLITE_BUSY or SQLITE_LOCKED: another
    /// connection holds the lock the write needs.</summary>
    private static bool IsLocked(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is SqliteException { SqliteErrorCode: SqliteBusy or SqliteLocked })
                return true;
        return false;
    }

    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;

    /// <summary>One attempt: <see cref="_batch"/> in one transaction, rolled back whole if anything throws.</summary>
    private void CommitBatch()
    {
        using var transaction = _connection!.BeginTransaction();
        _write!.Begin(transaction);

        foreach (var row in _batch)
        {
            try
            {
                row.Write(_write);
            }
            catch (Exception ex)
            {
                // Name the row type. The two things that make a row throw are a dead database and a
                // schema bug, and for a schema bug the type IS the answer - "FOREIGN KEY constraint
                // failed" with nothing else said costs an instrumented rebuild to turn into "the
                // swings insert". The batch still dies; it just says what killed it.
                throw new InvalidOperationException(
                    $"{row.GetType().Name} could not be written: {ex.Message}", ex);
            }
        }

        transaction.Commit();
    }

    /// <summary>Empties the queue after a fault so the rows already in it can be collected. Without
    /// this, completing the channel still holds every queued blob alive. Returns how many rows went
    /// with it, so the one error this store ever reports can say what the recording actually lost -
    /// the rows behind the bad one are unrelated to it and are dropped anyway, and a silent count of
    /// zero reads identically to a silent count of four hundred.</summary>
    private int DiscardQueued(ChannelReader<IStoreRow> reader)
    {
        _queue.Writer.TryComplete();
        var discarded = 0;
        while (reader.TryRead(out _))
            discarded++;
        return discarded;
    }

    private static long InsertSession(SqliteConnection connection, long startedMs, string host,
        string? clientVersion, string? accountId, bool wireHealed)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "INSERT INTO mucka_runs (uid, started_ms, host, client_version, account_id, wire_healed_ms) " +
            "VALUES ($uid, $started, $host, $version, $account, $healed); " +
            // wire_unwrapped's rowid is the run's id, so the last rowid is still the run's.
            "INSERT INTO wire_unwrapped (mucka_run_id, unwrapped_ms) VALUES (last_insert_rowid(), $started); " +
            "SELECT last_insert_rowid();";
        command.Parameters.AddWithValue("$healed", wireHealed ? (object)startedMs : DBNull.Value);
        command.Parameters.AddWithValue("$account", (object?)accountId ?? DBNull.Value);
        command.Parameters.AddWithValue("$uid", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$started", startedMs);
        command.Parameters.AddWithValue("$host", host);
        command.Parameters.AddWithValue("$version", (object?)clientVersion ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private void CloseSession()
    {
        using var command = _connection!.CreateCommand();
        command.CommandText = "UPDATE mucka_runs SET ended_ms = $ended WHERE id = $id;";
        command.Parameters.AddWithValue("$ended", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$id", SessionId);
        command.ExecuteNonQuery();
    }
}
