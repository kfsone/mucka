# Persistence - design

What Mucka writes to disk, where, and who owns the write. This is the governing document for the
store; the code answers to it.

Read `CLAUDE.md` first. Two things from it are load-bearing here and are not restated in every
section: the AI-written corpus is not evidence (every claim below that came off a code comment has
been re-read against the code, and the ones that are measurements carry their conditions), and there
is no shared database - each install has its own local file, and only code travels between machines.

## The shape, in one paragraph

One SQLite file, `~/.mucka/mucka.db`. It holds the combat corpus, the raw wire log and the
per-encounter combat logs. Everything is always on; nothing is armed by hand and no setting turns
anything off. One writer thread owns the only write connection; every producer thread does nothing
but build a row and hand it over. Readers open their own short-lived connections and never run on the
UI thread.

Nothing writes a text-file log of any kind. The one capture file left in the tree is the committed
wyvern fixture under `mudsharp.Tests/Fixtures/Data/` - six verbatim rx frames that three test
projects replay through the production parser. It is evidence, and the only reason its format
survives.

## The decisions this implements

These came from the operator and are decisions, not options.

DECISION Client usability outranks raw-capture purity. The heal, the unwrap and the trim may rewrite
or remove a player's stored `wire` rows when the player's needs call for it, and those rows are the
player's data, not evidence by being stored. The rejected option is a byte-exact wire log that no
pass may touch: a log the player cannot afford to keep or read serves nobody, and a capture that has
to stay byte-exact is exported (`RunTransfer`) or committed as a fixture first. CLAUDE.md, "What
counts as evidence", carries the same decision and the rule that follows from it.

- One database. Wire log, clogs, combat - all of it, one file: `~/.mucka/mucka.db`.
- Logging is not optional. There is no `logwiresession` setting, no hand-armed capture and no UI
  for either.
- The wire log is tidied by two kinds of pass, described under "Wire log upkeep": the ones the client
  starts itself (the heal joins the reads of a unit; the unwrap rewrites rows whose lines the server
  wrapped, keeping no copy) and the ones the player starts from the Logs page (the trim, reversible
  until it is deleted for good). Client usability outranks raw-capture purity: a pass may rewrite or
  remove stored rows when the player's needs call for it, and the rows are the player's data, not
  evidence by being stored (CLAUDE.md, "What counts as evidence").
  Consolidating text so that beyond a few weeks the store no longer holds raw literal text is not
  done.

### What "parse-once" means here, and what it does not

The wire log captures the raw line; there is no parsed `lines` table.

The parse-once layer is the *clog* content - encounter events, stats snapshots, room contents,
creature values - which is parsed at capture time and lands in tables rather than in loose text
files that every analysis pass has to re-read and re-interpret.

The wire log is raw bytes (`wire.data`), one row per record, as the tap wrote them. Running the
client's own parsers over it offline is how the parsers get found to be wrong. A raw line is
recoverable from it by decode, until a pass in "Wire log upkeep" has rewritten its row: the heal moves
the bytes of a unit into its last row and takes that read's `ts_ms`, the unwrap changes the bytes of a
row the server wrapped, and the trim removes rows. A row so changed is a view of the capture, and
where an answer depends on read boundaries, arrival times or the server's own line ends it is not
evidence. The run's markers cannot say which rows are views: `wire_healed_ms` is set for every run the
live writer joins as well as for a run the heal joined, and `wire_unwrapped` has a row written at
insert for a run that never held a wrapped row. A copy of the operator's database (239,665,152 bytes,
528 runs) has `wire_healed_ms` on 523 runs and 523 `wire_unwrapped` rows. Only the rows a trim removed
are recorded, in `trimmed`.

A table of every line with its C1 codes does not exist. The parser does put the codes on the line:
`StyledLine.Codes` holds, once each, the code of the innermost colour frame each run of the line's
text arrived in (`Mud2C1Decoder.OpenCode`, set by the dispatch that pushed the frame), beside
`LineKind` (`mudsharp/Models/LineKind.cs`), a semantic reduction of a few codes. The Logs viewer's
filters read them from a recording, parsed when a Session is opened; nothing stores them. Per
CLAUDE.md the code is the authority where the prose is not, so a `lines` table would carry them.

### Why the wire log has no framing

The wire log used to pack runs of records into one blob behind a varint framing: a `MWL1` magic, then
per record a zigzag timestamp delta and a length-plus-direction varint, then the payload. That is
gone. `wire` has one row per record, `ts_ms` and `direction` are columns, and `data` is the bytes and
nothing else.

The framing's own rationale was legibility - it argued against compression on the grounds that "a blob
you cannot look at without writing a decoder first is a corpus in name only" - and then defeated the
same property itself. The demonstration is one line: `SELECT data FROM batches` printed `MWL1` and
stopped, because the fifth byte of every batch is the first record's zero timestamp delta and sqlite3
renders a blob as a C string. Every batch in the corpus looked identical.

What the framing bought, weighed honestly:

- **Direction** - real, and now a column, which is strictly better than two bits inside a varint.
- **Per-record arrival time** - real, and now a column. It was never the reason for the framing.
- **Read boundaries** - where one read of the transport ended: TCP segmentation over telnet, and over
  SSH whatever the shell stream had buffered when the read was made. Neither is protocol structure;
  `MudStreamParser` handles arbitrary splits, so a replay never needed them. `seq` preserves the order
  the records were handed over, which is the part that is evidence.

What it cost, beyond legibility: the framing carries no redundancy at all, so damage that leaves the
buffer parseable decodes into a well-formed run of records that is not what was written - over 200,000
mutated batches, 39,789 decoded into silent garbage. `batches.records` existed as the only guard
against that, and the guard is unnecessary once damaged bytes are just damaged bytes in one row.

The price is storage: unindexed, one row per record costs about 23.5 bytes of SQLite page overhead, so
the same measured corpus is 13.4 MB rather than 11.4 MB - 0.74 MB per play-hour against 0.63. That is
the trade, made deliberately and in that direction.

### Why `wire` carries one index, and only that one

`ix_wire_run` on `(mucka_run_id)` (migration `0009_wire_run_index.sql`) is the one index, added for
`WireHeal`, which reads one run's rows at a time and walked the whole table for each. The migration
records what it was measured to cost. It is the only one: the two below were dropped for being
unqueried, and the rest of this section is the measurement that dropped them.

Two measurements, kept apart because they answer different questions. Rebuilt and vacuumed over the
123,933-row corpus, the `wire` table is **13,783,040 bytes with no indexes and 17,207,296 with the
two it used to carry** - `(session_id, seq)` and `(ts_ms)`. They cost **3,424,256 bytes, 19.9%**, and
took a row from 26.7 bytes of overhead above its payload to 54.3. Separately, `dbstat` on the live
file before the drop put those two indexes at 2,093,056 and 1,798,144 bytes of pages - 3,891,200
between them, higher than the rebuilt figure because a live file carries free space the rebuild does
not. Nothing queried either index.

The two reads that existed were covered without them. `ReadSession` walks `id`, which is the rowid, so
it is the table's own order - no index and no sort. A time-range question scans 13 MB, tens of
milliseconds, on no path a human waits for. The schema policy is additive, so `CREATE INDEX` is
there the day something needs one, justified on that day's corpus; `ix_wire_run` is that day.

Two things were measured and NOT done:

- **`WITHOUT ROWID` keyed on `(session_id, seq)`** is *worse* - 13,869,056 bytes against 13,783,040
  for a plain rowid table, both rebuilt and vacuumed over the same rows - because SQLite's own
  guidance is that it suits rows below about 1/20 of a page (204 bytes here) and the wire log's p90
  is 187 with a 3,464-byte maximum. It fragments. This was expected to win and did not; the
  measurement is recorded so it is not re-attempted from first principles.
- **Dropping `seq`** saves a further 299 KB, and is refused. `seq` is per-session and assigned by that
  session's own writer, so it stays gapless however many clients run; `id` is global and interleaves,
  because the operator runs two Muckas side by side. That makes `seq` the only thing that can show a
  record went missing, and 299 KB is not worth the only integrity signal the table has. That holds for
  a run written one row per read; joining leaves gaps on purpose (the FACT at the end of "Wire log
  upkeep").

`id`, `seq` and `ts_ms` are all the same order, and that is load-bearing now that a reader walks `id`.
`WireLogWriter.Emit` reads the clock, takes the `seq` and hands the row to the store under one lock
for exactly that reason. Both halves of that were wrong before it:

- With the increment outside the lock, a thread preempted between it and the hand-over lets a later
  `seq` reach the queue first. Reproducible on every run, a few records per ten thousand.
- With the clock reading outside the lock, an earlier `seq` can carry a later timestamp. Reproducible
  on about half of runs. Nothing would have caught this one: no index ever covered `ts_ms` ordering
  and no test looked at it.

So all three come from one serialization point and describe the same moment - when the record entered
the log, a few microseconds after the byte arrived rather than at it. That is the right trade: an
order that disagrees with itself is worse than one that is uniformly a hair late, and cross-stream
ordering is the evidence a swing, a diagnose reading and an award are attributed by.
`Seq_id_and_timestamp_all_agree_even_under_concurrent_taps` is the test; it fails without the lock.

## Why one file

One database, because the logging and the combat data are one corpus and are most useful together.
The wire log lived in a file of its own while it was being developed, which was a scaffold for that
work and never an architectural position.

The figures that bound the decision, measured 2026-09-14:

- **Volume.** Over 13 sessions, 18.11 play-hours, 10-13 Sep 2026: 119,921 records, 10,141,176 bytes
  of payload, an average wire rate of 0.156 KB/s. One row per record stores that in about 13.4 MB -
  0.74 MB per play-hour, or about 1.1 GB a year at four hours of daily play. Against that, the combat
  tables are thousands of small rows. MUD2 is a small, frozen, 32-bit game and this is the only
  installation.
- **The four stores as they stood:** `mucka.db` 6.1 MB (24,402 swings, 2,790 fights, 2,285 score
  events and no `diagnose` readings at all, spanning 14 Aug to 13 Sep), `wire.db` 11.4 MB (13
  sessions, 10 Sep to 13 Sep, 1,074 framed batches, 119,921 records), 21 clog files, and 40 loose
  captures totalling 17 MB. The combat file itself was 6,123,520 bytes.
- **The traffic is lopsided, and that is what makes the volume small.** The same corpus in `wire`:
  76,633 Rx rows (9,668,270 bytes), 42,946 Tx rows (465,243 bytes - a typed command is about 11
  bytes), 342 annotations. Over 18.11 play-hours that is 0.156 KB/s.
- **Writer contention** was a property of four independent writers, not of one file. This design
  replaces them with one, which removes the collision `busy_timeout` (`MuckaDb.BusyTimeoutMs`)
  exists for rather than adding to it. See "One writer" below.
- **Blast radius is per-table, not per-file.** With one schema policy (below) nothing in the code
  drops anything, and clearing the wire log is `DELETE FROM wire` run by hand.

What one file does NOT buy, stated so it is not claimed: nothing in the store joins `swings` to
`fights`. All six views aggregate `swings` alone, and `encounter_uid` is a column and an index, not
a join anyone runs. The join is *possible*, across those two tables and the seven encounter tables;
that is the honest statement of the benefit.

## One owner

Nothing persistence-related is in the DI container; `MauiProgram.cs` registers only
`ConnectViewModel` and `ConnectPage`.

**`MuckaConnection` owns one store instance, for the life of one connection:**

- `MuckaConnection` is `new`ed per connection attempt (in `ConnectViewModel`), and `ConnectAsync`
  has exactly one call site, on a freshly constructed instance. So one
  `MuckaConnection` is one `mucka_runs` row, and store lifetime is one connection - not one app run.
  A LOGIN is a separate thing again: `persona_sessions`, opened on game-mode entry, and what every
  fact table keys to.
- Inside a game, the two readers are `FightHistoryStore.LoadAsync` and the swing ledger's warm-up
  (`SwingLedger.WarmCore`), both fired from `MuckaConnection` and both opening their own short-lived
  connection.
- Outside one, the connect page's Score and Logs pages each open a short-lived connection of
  their own: `ScoreHistoryReader` and `SessionHistoryReader` read, and `SessionLabels` writes one
  Session's title or tags in one transaction (`docs/logs-design.md`).
- No DI registration is added. A container entry would claim an app-run lifetime the store does not
  have.

The type is `MuckaStore`. It owns the write connection, the writer thread, and the row queue; it is
constructed in `MuckaConnection` and disposed by it, and the writer classes (`SwingLedger`,
`FightHistoryStore`, `ClogWriter`, `WireLogWriter`) take it as a constructor argument rather than a
database path. `MuckaConnection` takes the host as a constructor argument for the same reason: the
store opens with the connection, so the login exchange is in the wire log like everything else.

`MuckaStore`, `MuckaDb` (schema and pragmas) and `IStoreRow` live in their own library,
`Mucka.Util/Mucka.Store`. It has to be its own: `Mucka.WireLog` and `Mucka.Combat` both write through
it, `Mucka.Combat` references `Mucka.WireLog`, and one database means one schema, applied once. A
command-line reader can take this library alone.

## One writer

The discipline, which is Invariant #1 in concrete form:

> The Feed/socket thread only serializes a row and `TryWrite`s it onto a `Channel<T>`. Exactly one
> writer thread owns a write connection and batches whatever is queued into one transaction.
> Readers take a lock only to swap an in-memory snapshot. `Dispose` blocks up to 5 s to drain. The
> live combat rail reads a warmed in-memory cache, never SQL.

There is **one** such thread, not one per store.

### The arbiter

One `Channel<IStoreRow>`, unbounded, single-reader. One thread, `Drain`, owning one
`SqliteConnection` for the store's whole lifetime. Each pass drains whatever is queued into one
transaction, dispatching each row to the prepared statement for its own table.

**A thread of its own, not a pool task.** `Drain` waits on an event that `Enqueue` sets, never on the
channel's async wait, so the writer needs no thread-pool thread at any point.
`MuckaStoreStarvedPoolTests` blocks every pool thread and requires `Dispose` to drain regardless; a
pool-task writer failed it with an empty table after `MuckaStore.DrainTimeout`.

`IStoreRow` is the seam: a row knows its own INSERT statement and how to bind itself. Row *building*
stays with the class that understands the data - the ledger still builds swing rows, the clog writer
still builds encounter rows - and only the connection and the transaction move.

**One channel, not one per producer.** Cross-stream ordering is evidence: `SwingLedger.AppendLocked`
notes that the order between a swing, a diagnose reading and a score announcement made in the same
breath is the whole basis on which an award is later attributed to a kill. Separate queues lose it, and with
the clog and wire streams joining, more of it is worth keeping.

**Unbounded, not bounded.** A bounded queue that drops the oldest on overflow defends against a
writer that is wedged rather than dead, and the wedge cause is SQLite lock contention, which one
arbiter removes. What is left is a stalled disk, and the arithmetic says that is not worth
machinery: at the measured 0.156 KB/s an hour of total write stall is about half a megabyte of
backlog. A gapless `seq` is still worth keeping as a per-session ordinal, because it is the order
things happened and a replay walks it.

**A dead writer stops accepting.** If the writer thread falls over it sets a faulted flag,
discards what is queued, and every producer's enqueue becomes a no-op. Without that, an unbounded
channel with no reader is a memory leak whose size is the rest of the session.

**A locked database is retried; nothing else is.** A batch that fails with SQLITE_BUSY or
SQLITE_LOCKED - another process holds the write lock past the writer's wait - is rolled back and
written again, whole and in order, after a backoff: `StoreWriterPolicy.Default` makes five attempts a
quarter second apart, doubling. The batch stays in the writer's hands (`MuckaStore`'s `_batch`) and
the rows queued meanwhile follow it. The store faults when the last attempt fails, and at once on
any other error, because retrying a dead database or a schema bug turns one failure into one a
minute forever. What an attempt waits is `MuckaDb.BusyTimeoutMs` in SQLite, and the writer's
connection also takes it as its command timeout (`DefaultTimeout`, whole seconds): Microsoft.Data.Sqlite
retries a busy statement itself until that timeout, whose documented default is 30 seconds. Observed
with a lock held on a second connection: a 20 ms `busy_timeout` and the library's default command
timeout produced no error in three seconds, and with a 1 s command timeout the three attempts
ended in the fault after about three seconds.

**One failure policy, not two.** A row that throws faults the store; there is no per-row catch that
reports and carries on with the batch. That reads as resilience and is not: with one arbiter, the
only two things that make a row throw are a dead database and a schema bug, and swallowing either
produces an error per row forever with nothing that ever says the recording has stopped being
trustworthy. Tested - drop `wire` out from under a live writer and the store
must go faulted rather than writing an error line per record for the rest of the session.

### What the per-encounter drains become

With tables there are no files, so `ClogWriter` runs no channel and no drain task of its own;
`OpenEncounter` carries `Closing`, `EndedUtc` and `ValuedNames` and no file path, queue or writer
task. The overlapping-clog machinery is what it always meant - at most two encounter keys in
flight, one live and one draining its tail - as two keys in a list rather than two files with two
background tasks.

### Connection pragmas

`journal_mode=WAL` (readers and the one
writer never block each other; a crash mid-write rolls back to the last commit),
`synchronous=NORMAL` (one fsync per checkpoint rather than per commit; the exposure is the last
transaction or two), `foreign_keys=ON`.

`busy_timeout` is `MuckaDb.BusyTimeoutMs`, set on every connection by `MuckaDb.SetBusyTimeout`. It
does not arbitrate between two client writers - there is one - it covers a reader (a warm-up query,
or an offline tool) overlapping the writer, and any second instance of the client the operator
happens to start. The writer's wait is the policy in "A locked database is retried" above.

### Open eagerly

The store opens its connection in its constructor, not lazily on the first row. Lazy opening bought
"a session with no combat in it never creates a database file at all", and that property is gone
regardless: the wire log is always on, so the file exists from the first byte of every session.
Eager is also the right reason - a database that cannot be written says so at the one moment a
human is watching, rather than dying quietly on a background thread.

### Failure reporting

The crash log is not somewhere the operator looks, so the store reports its own failure to the
terminal, through `StoreFailed` / `StoreFailure`.

A store that cannot be opened does **not** block the connection, and does not throw out of the
constructor either - it reports through the same callback, comes up faulted, and swallows every row
for the rest of the session. Reported-and-carry-on rather than abort-the-connect, because the point
of the client is to play MUD2. It also keeps every writer in `MuckaConnection` non-nullable, so no
call site has to check.

## Schema

**Every schema change is a numbered, forward-only script** in `Mucka.Util/Mucka.Store/Migrations/`,
run once per database and recorded in DbUp's journal. `MuckaDb.ApplySchema` is the whole entry point.
There is no second description of the current shape anywhere - see `MigrationScripts` for why, and
for the rule that a script which has already been released is never edited.

- **Why a journal rather than converging on the file's own shape.** Releases go out on GitHub, so
  databases created by this client live on machines nobody here can inspect. Converging is a standing
  instruction re-evaluated at every open: a rule that drops a dead column keeps dropping it, on a
  stranger's file, unprompted and with no backup. Ordered replay runs a change once and then stops
  being a rule at all.
- **A file predating the journal is brought to one known shape by `LegacySchemaAdopter`**, once, and
  never again. It does only the thing no idempotent script can express - the two columns v0.20.0
  added by probe, because SQLite has no ADD COLUMN IF NOT EXISTS - and is frozen at that. Every
  database in the world therefore enters the journaled era at the same rung.
- **No migration deletes rows.** Pruning a player's data is a local action on the operator's own
  file, never something shipped to a file nobody can see. `0004_prune_unattributable.sql` keeps its
  name because the name is its key in the journal, and now only creates an index; a fact row with no
  login stays, so "every fact row belongs to a login" is not a property queries may rely on. Filling
  attribution is `PersonaSessionBackfill.Run`, which is idempotent and runs after migration because
  `Mucka.Store` has no game model and a DbUp script cannot reach the parser. `RunTransfer` counts the
  rows with no login in an import's source and leaves them behind.
  enforced_by: `NoMigrationDeletesRowsTests`, which fails the build on a `DELETE` or a `DROP TABLE` in
  any registered script. The two frozen scripts that already drop a table (a dead `lab_` table, and a
  TEMP table the script made itself) are an explicit allowlist there.
- **No `PRAGMA user_version`.** The journal is the version, and it records what actually ran rather
  than what someone asserted.

The guards are build failures, not policy: DDL outside `Migrations/` fails the build, released
scripts are SHA-256 pinned, script names must sort into execution order, the registered set must
equal the files on disk, the adopter's list is content-pinned, and a fresh file must reach the same
schema as an adopted one.

### Tables

The fact tables, and where each came from:

| Table | Came from | Notes |
|---|---|---|
| `swings` | the combat database | one row per blow, brackets kept as brackets |
| `fights` | the combat database | one row per per-NPC fight; the unseen group of an encounter (`AnonymousOpponent.Group`, `<unseen>`) is one row holding every anonymous blow, `Unresolved` unless the player's flight ended the encounter or the group killed the player (`Died`), plus one swing-less row per unseen conclusion with that ending's outcome (`FightHistoryRecorder`): under the Creature's name when a named line concluded the slot (`CombatEvent.ConcludedName`), else `<unseen>`; its points are the `score_events` row as for any kill. A conclusion row never has `narrative_mode` set: it carries no swings by construction, so its zero is not the signature of a character without fightbrief. A Creature whose outcome only counting placed stays `Unresolved`: counting is an inference, and with a start missed it can be wrong, so it never persists a kill. At the player's death only the killer's row (the named Creature, or the group's) is `Died`; every other fight open then is `Unresolved`, as at a force end. Rows written before the group carry "someone" / "something" as names |
| `npc_stamina_reads` | the combat database | every `diagnose` reading |
| `score_events` | the combat database | every `(Persona saved on ...)` line |
| `mucka_runs` | the wire log | one row per run of the client - every login, logout and world reset inside one process - and one per run merged in from another database by `mucka -import` |
| `persona_sessions` | added with the session key | one row per LOGIN, with its persona, host and how it ended; what every fact table above points at |
| `wire` | the wire log | one row per read, or per prompt-bounded unit once joined: `ts_ms`, `direction`, and the bytes |

Plus the combat database's six views and the wire log's `v_mucka_run_sizes`. Everything
above is created by the baseline migration script, `Migrations/0001_baseline.sql`; later scripts in
that directory carry every change since. See `MuckaDb.ApplySchema`.

Added by later scripts:

| Table | Script | Notes |
|---|---|---|
| `trimmed` | `0008_wire_heal_and_trim.sql` | rows a trim (the Logs page) took out of `wire`, and the originals of rows `$trimdb unwrap` changed: its columns, the same ids, plus `trimmed_ms` and `reason`. Empty until a trim runs |
| `session_names`, `session_tags` | `0010_session_names_and_tags.sql` | the title (`session_names.name`) and tags a player gives a Session on the Logs page (`SessionLabels`). Keyed on `persona_session_id` like the fact tables, so `RunTransfer` carries them by the same id rewrite; tags are rows, one per tag. Empty until a player titles or tags something |
| `wire_unwrapped` | `0011_wire_unwrap.sql` | one row per run `WireHeal`'s unwrap has been over, keyed on `mucka_run_id`, with `unwrapped_ms`; a run this client records gets its row when it is written. `RunTransfer` carries it (`CarryUnwrapped`), and also writes it for a run a trim in the source file took rows from, because `trimmed` is not carried and the heal here could not see the gap |
| `score_sheets` | `0012_score_sheets.sql` | one row per login whose post-login score sheet printed a total: `persona_session_id`, `ts`, `total` (0 for a new character) and `raw_text`, the line. Written by `MuckaStore.RecordScoreSheet` from `MudSession.ScoreSheetRead`, never from a sheet the player asks for. Kept out of `score_events`, whose rows are the save lines as printed and whose null `delta` means a reset or exit save. `ScoreHistoryReader` reads it alongside `score_events`; `RunTransfer` carries it with the login |
| `some_kinds` | `0005_some_kinds.sql` | one row per species: whether MUD2 calls it "someone" or "something" when unseen. Nothing in the client reads or writes it; it stays because shipped schema is frozen, and `RunTransfer` carries its rows between databases. The unseen book's class lookup is `SomeKindKnowledge.Known`, seeded and read-only |

The seven encounter tables, which hold what the clog files used to:

```
encounters                  one row per encounter; the clog's "encounter_start" + "encounter_end"
encounter_lines             the 30-line pre-roll and the post-close tail ("line")
encounter_stats             "stats" - an absolute snapshot when a load-relevant value moved
encounter_contents          "contents" - the FEI list, when it changed
encounter_contents_items    one row per item in that list
encounter_events            "event" - every classified CombatEvent
creature_values             "creature_value" - the (creature, points) pairs
```

Every one of them except `encounters` carries `encounter_uid`, which is the `uid` of its encounter and
the reference `swings`, `fights`, `score_events` and `npc_stamina_reads` carry too. Column sets come
straight from `ClogWriter`'s payloads: its stats block and its seven effect booleans for
`encounter_stats`, its reset block for `encounters`, and `OnCombatEvent`'s payload for
`encounter_events`.

`encounters.uid` is unique (`ix_encounters_uid`), so a second copy of one encounter - the same
history merged in twice - is refused instead of doubling its rows. The instant the encounter began is
`encounters.started_at_ms`, an ordinary column: nothing joins on it, and `PersonaSessionBackfill`
uses it as that table's time.

Five shape decisions, each of which had a real alternative:

- **`encounters` carries no stats or contents snapshot of its own.** Inlining both in the encounter
  row is the rejected alternative: it means one shape for the opening reading and a different one
  for every later reading of the same thing, and about twenty-five duplicated columns. The writer
  emits an ordinary `encounter_stats` row with `reason = 'start'` and an ordinary
  `encounter_contents` row when an encounter opens, so "the stats at encounter start" is
  `WHERE reason = 'start'` rather than a second representation.

- **`encounter_events` stores every kind, including the hit and miss kinds that `swings` also
  records.** They are different projections, not duplicates: `swings` carries the full player and
  world state at the blow and is indexed for aggregate questions, while `encounter_events` is the
  complete ordered narrative of one encounter with the server's own `raw` text on each row. Dropping
  the swing kinds would make "replay this encounter" a UNION of two differently-shaped tables. The
  duplication is 24,402 rows over a month of play.
- **Pre-roll and tail share one table**, with a `phase` column (`preroll` / `tail`) and an `ord`.
  They are the same thing - plain lines around the encounter - and the pre-roll carries no timestamp
  of its own, so `ts` is nullable on that half.
- **Room contents get a child table** rather than a delimited string. `fights.effects` sets the
  comma-separated precedent, but "which encounters had a thief in the room" is precisely the kind of
  question the merge is for, and it is a query against a child table and a string scan against a blob.
  One row per item, with `is_creature` (from the game's own C04 presence sentences) and `is_carried`
  (the FEI list's `========` split).
- **`encounter_stats` stores the seven effect booleans, not the tooltip messages.** Serializing the
  whole `StatusEffectState` carries eleven `string?` message fields
  (`MudSharp.Models.StatusEffectState`); a boolean flip is the whole of what a stats row needs.

### Identity: uids, never instants

`MuckaConnection` mints one uid per encounter in `OnInCombatChanged` - a GUID rendered as 32 hex
digits - and passes it to the fight recorder, the swing ledger and the clog writer alike. **A writer
that mints its own joins to nothing**, for the same reason a clock reading did: two values for one
encounter. `ClogWriter` and `FightHistoryRecorder` mint a fallback only on the unit-test and
design-time path.

The uid is minted by the client, not assigned by the store, because it is needed on the Feed thread
at the instant combat starts and the store's single writer cannot be waited for. A row id would
also be a local number, meaningless in the database a run is merged into.

A run has a uid too (`mucka_runs.uid`, set by `MuckaStore` and `RunTransfer`), and a
run is identified by it. The one place a start time is still compared is the lookalike check in
`RunTransfer` (below), which is a detection and never a key.

**Nothing in the database is keyed on a timestamp.** Before `0006_uids.sql` an encounter was
identified by the millisecond combat began and a run by `(started_ms, host)`; two clients can reach
the same millisecond, and every row of one then belonged to both. `0006_uids.sql` records what the
backfill could and could not tell apart: encounter-table rows carry no login, so where two logins
shared a key all such rows went to the lower login id, and rows whose encounter was never written
(before the encounter tables existed) were given a uid of their own per key so their grouping
survives. Run over a snapshot of the operator's database it changed no row count, and the
snapshot held no duplicate keys at all.

What still uses time, and why nothing else is available there:

- **Legacy rows with no login** are attributed by `PersonaSessionBackfill` to the login whose time
  window contains them. They carry no key of any kind, so position in time is all there is.
- **Fights are paired with their swings** by `PoolObservationBuilder.BuildAll` on (login, instance
  name, time window) and not on the encounter uid, because a swing recorded before the client
  noticed the encounter has no uid. The login keeps two clients' fights against the same name apart;
  inside one login the clock is the only order the rows have.
- **The lookalike check** in `RunTransfer`, above: a detection, never a key.

A time used as a filter or an attribute (`ScoreHistory`'s since-date, `started_at_ms`,
`fights.prev_same_name_ended_ms`) identifies nothing.

### Timestamps

Everything is unix milliseconds UTC. The clog writer stamps `DateTimeOffset.UtcNow` on the Feed
thread; the wire capture stamps `DateTimeOffset.UtcNow` on the read and write loops
(`WireLogWriter`'s own emit path); the ledger stamps on the Feed
thread. Same clock, different threads - so a
wire record and the swing parsed out of it are comparable to within the parse, which is what any
cross-stream question needs.

### Runs that never ended

A killed client leaves a run with no `ended_ms`, and nothing in the row says whether its process is
gone or only quiet. One fact settles it: an account is logged in once. When a login reaches game
mode, `MuckaConnection` asks `MuckaStore.CloseAbandonedRuns` (off the Feed thread) to end every
earlier run with the same `account_id` on the same host that never ended, and its logins, at the
run's own last wire record - never at the new login's time, because the gap is the stretch nobody
recorded. A run with no wire ends at its start.

- **Only the same account and host.** Another account's open run may be alive, and so may this
  account's on another host, however old. A run with no `account_id` is never touched, and a store
  with no account id (a login typed by hand) closes nothing.
- **Older runs get their account from the wire.** `AccountBackfill` runs at start-up and reads it out
  of what the server printed back: what the client sent is in clear for some runs and asterisks for
  others, but the server echoes the id after `Account ID:` and prints it in the `<id> logged in on pts/N.` banner. The banner is
  read first and the echo is the fallback, within the first `AccountBackfill.LoginRecords` records of
  a run, since one run is one connection. The id is stored and compared upper-case. A finished run
  that names none is marked with the empty string and not read again; an unfinished one is never
  marked, because it may be mid-login. EVIDENCE: over a copy of the operator's database, 291 of 297
  runs were filled (three accounts, ids of one letter and eight digits), including 10 of the 15 that
  never ended, in 2.7 s; the second pass filled none in 0.16 s.
- **A run ended this way is an ordinary finished run**: `$EXPORT` carries it, `RunTransfer` imports
  it, and `PersonaSessionBackfill` may attribute its logins.
- **Scenario tests** in `CloseAbandonedRunsTests` pin the cases that decide it: a run killed after its
  last record, another account's run left alone, two runs ended by their own account's next login, and
  two accounts writing in the same millisecond told apart by account rather than time.

### Moving the corpus between machines

`$EXPORT [path]` in a running client writes a snapshot; `mucka -import <file>` merges one into the
database at the next start (`RunTransfer`, `DatabaseImport`, `StartupImport`). The export path
defaults to `mucka-export.db` in the data directory.

- **Export is a whole-database snapshot** (`VACUUM INTO` over a read-only connection), not a
  selection, and it refuses to overwrite a file that exists. Filtering is import's job, because
  import cannot know where a file came from.
- **Import is a start-up step, not a command.** A command inside a running client would write into
  the live database under its live writer, and a write that is still locked after the writer's
  last attempt (`StoreWriterPolicy`) faults the store for the rest of the session. `DatabaseImport` instead builds a new file beside the live
  one: it takes the database out of WAL mode, copies it with `VACUUM INTO`, merges the export into
  the copy, runs `integrity_check` and `foreign_key_check` on the result, and only then deletes
  `mucka.old.db`, renames `mucka.db` to `mucka.old.db` and the new file to `mucka.db`. Windows
  only; the result is shown in a message box and the client then starts normally.
- **Every failure leaves the live database where it was.** Another Mucka holding the database open
  (an exclusive open of the file fails), a failed check, a file from a newer release, or a live file
  whose size or write time moved during the merge each abandon the new file. A failed second rename
  puts the first back.
- **Import merges finished runs.** One run is copied with its whole tree in one transaction: wire
  records, logins with their names and tags, the five fact tables keyed to a login, those logins'
  encounters and every child row. Row ids are renumbered and every foreign key to one rewritten (`mucka_run_id`,
  `persona_session_id`, `encounter_contents_items.contents_id`). Encounter references are uids and
  copy unchanged.
- **The key is `mucka_runs.uid`**, so importing a file twice, or importing into A the export of a B
  that holds A's runs, adds nothing.
- **A lookalike is left out and reported.** A file older than the uid migration is migrated afresh,
  and so numbered afresh, every time it is read, which would double its history. A run whose uid is
  new but whose start, host and wire record count match a run already held is therefore skipped.
  This is a detection, not a key: a run that merely resembles one here is skipped too.
- **A run with no `ended_ms` is left out and reported.** The exporting client's own run is in every
  snapshot, still open; copying it would freeze part of it, and its uid would then refuse the rest.
- **Rows with no login stay behind and are counted.** They belong to no run, so there is nothing to
  key them by.
- **The file handed over is never modified.** Import copies it to a scratch path and migrates the
  copy with `MuckaDb.Open`, so a file from an older release arrives in this release's shape. A file
  whose journal names a script this build lacks came from a newer release and is refused; a SQLite
  file with no journal is refused before `MuckaDb.Open` can build a schema into it.
- **`some_kinds` is upserted**, the larger `learned_ms` winning.
- **Imported runs carry `RunTransfer.ImportedMark` in `client_version`**, and
  `PersonaSessionBackfill` builds no attribution window from them: their logins are exact, and a
  window would claim this database's own unattributed rows from the same hours.
- **A run is copied in one transaction**, so a failure part-way leaves none of it.

## Wire log upkeep

`mucka_runs.wire_healed_ms` (added by `0008_wire_heal_and_trim.sql`) says that a run needs no join by
`WireHeal`: it has had its one pass, or it was written already joined. A `wire_unwrapped` row
(`0011_wire_unwrap.sql`) says the same of the unwrap.

**Joined as it is written.** The tap writes one row per socket read, as it arrives. The parser's
`PromptClosed` (the prompt container closing, shown or not, so a heartbeat's naked prompt counts) ends
a unit: the rx rows since the last close. `WireLogWriter.CloseUnit` then queues one operation behind
those rows that puts the bytes of every row of the unit, in order, into the unit's last rx row and
removes the others. The text sits where the player was shown it - after a command sent while it was
still arriving - and carries the last read's `ts_ms`; tx rows and annotations are not touched. The
closing read is part of its unit, so a message and its prompt share a row. Only a prompt in game mode
closes a unit, and a login or logout abandons the open one, so what comes before is left as it arrived,
as is a unit past `WireUnit.MaxBytes` or `WireUnit.MaxSpan`. The operation finds its rows by `seq`
in the last `MergeWindowRows` rows of the table and changes nothing unless it finds exactly them. A
crash before it runs leaves that unit as the reads it arrived in, and the run is not revisited: a run
whose writer joins units is written with `wire_healed_ms` set, so the heal skips it.

The `nettimes` key of the global `[settings]` (`SettingsStore.NetTimesKey`) turns this off: every read
stays a row of its own, the run is written with `wire_healed_ms` null, and the heal at launch is skipped
while the key is on. The first launch with it off heals those runs.

**Heal, started by the client.** Runs written before this, and runs written under `nettimes`, have a
row per read. `StartupSequence` calls `WireHeal.RunWithBackup` behind the start-up page, after any
`-import` and before the profile page exists, so no game, and no store of a game's, has opened yet. It
brings the schema of an existing file current first; a missing file is left to the first game to
create. `WireHeal.Run` joins every ended, unhealed run by the rule above: it replays the run's rx
rows through `MudStreamParser` as the connection feeds it, adds each to a `WireUnit` (the class the
live writer uses, so the bounds are the same), closes the unit on a prompt in game mode, and abandons
it on game mode being entered. The unit's bytes go into the row of its last read and the earlier
reads are removed; tx rows and annotations stay, and no byte changes. A gap in `seq` (a row another
pass removed, which a revert has to find the neighbours of as they were) abandons the open unit.
Reads outside game mode are left as they are, as they are live. The joined row carries the last
read's `ts_ms`, so a fragment's own arrival time is lost. Then, for every ended run with no
`wire_unwrapped` row, the unwrap (`WireUnwrap`, docs/line-wrapping.md "Old recordings") rewrites in
place the rx rows whose lines the server wrapped, keeping no copy, and records the run. A run the gate
refuses, and a run a trim has taken probe rows from, is recorded unchanged, so neither is replayed at
every launch. Restore (`WireTrim.Revert`) deletes the `wire_unwrapped` row of every run it gives a
row back to, so the next launch unwraps it: a run passed over for its trim, and a run whose
`$trimdb unwrap` originals went back. Heal has no revert of its own: what undoes a heal is the backup it takes first (below).

**Backup, and the overlay.** When `WireHeal.PendingRuns` is not zero, `RunWithBackup` takes
`DatabaseBackup.TakeOnce` before it heals: `VACUUM INTO` from a read-only connection to `mucka.old.db`
beside the database, the same file `DatabaseImport` leaves its previous database in, replacing
whatever was there, so there is one extra copy and never more. A launch takes one: `TakeOnce` takes
none when this process already holds a backup of the file, and an import that kept its previous
database counts as one (`DatabaseBackup.NoteKept`), so a heal after an `-import` leaves the import's
copy, the state before either, where it is. The Logs page's Flush (`WireTrim.Expire`)
and Delete (`SessionRecording.Delete`) use the same call before their first change, and Expire takes
none when it has nothing to change; Trim takes none, because Restore undoes
it, and Restore, Shrink mucka.db and Delete backups take none, because none loses a recorded byte. A schema upgrade of an existing file takes it first as well:
`MuckaDb.ApplySchema` calls `TakeOnce` before the adopter or any script runs, so the backup is the file
as the previous release left it, and a heal after it takes none. An upgrade whose pending scripts all
only add an index or table takes none: they are listed in `MigrationScripts.IsAdditive`, a script
nobody listed backs up, and `MigrationScriptsAreFrozenTests` refuses a listed script with anything but a
`CREATE ... IF NOT EXISTS` in it. `0009_wire_run_index.sql` is one. A scratch copy is opened with
`backUpBeforeUpgrade: false`, which is what the import does for its working copy. The record is per
database path and per process. A backup that cannot be taken - no room for a second copy, or the copy
failing - stops whatever asked for it, a schema upgrade included, so the store does not open, because the
scripts released so far remove columns and tables and a stranger's file has no other copy; the next
launch tries again, and the `never` choice of the Data tab is the way out. Heal holds `WireMaintenance.Gate` from the
backup to the end. While a schema upgrade runs on a file that already has tables (a new file is created
with no overlay), while a heal runs, and for every pass the Logs page starts, the pages show `MaintenanceOverlay`
over the window ("Putting MUD back in the barrel", "Data maintenance", a spinner, and a line saying what is
being done). It is driven by `Maintenance.Current`, which the work opens a job on. It takes the
pointer and not the keyboard: the command box still owns that, and takes focus back when the overlay
goes (Invariant #0).

**How eager: the Data tab.** The player chooses how often a risky change backs up first, under Data in
the settings page: `startup` (every launch that is about to make one), `hourly`, `daily` or `weekly`
(not when the existing backup is that young; its age is the backup file's last-write time), or `never`.
`BackupPolicy` is the choice, kept in the global `[settings]` key `SettingsStore.BackupPolicyKey` and
read first thing at launch into `DatabaseBackup.Policy`; absent means `startup`. `DatabaseBackup.IsDue`
applies it, and `TakeOnce` and the overlay's choice of wording both ask it. A choice is made live and is
not part of Save. The risky changes are a schema upgrade with a script that is not additive, the heal,
Flush and Delete; an additive upgrade, Trim, Restore and Shrink mucka.db
never back up. The Logs page's Delete backups (`DatabaseBackup.Delete`) removes the backup and
forgets that this launch holds one, so the next risky change takes a new one.

**One process at a time.** The upgrade, every backup, the heal and the Logs page's passes run under
`DatabaseLock`: the database's path plus `DatabaseLock.Suffix`, opened with no sharing for the length of
the work, so each database file has a lock of its own. The system owns it, so a Mucka that is killed
releases it and nothing is left stale; the file's existence means nothing and only an open handle on it
does, and the player never has a file to find or delete. `WireHeal.RunWithBackup` takes it before it
opens the file, `MuckaDb.ApplySchema` takes it when a file is new or has a script to run (a scratch copy opened with
`backUpBeforeUpgrade: false` is the caller's own and takes none) and then decides again whether it
still has work, because the holder may have done it, and `DatabaseBackup.Take` and
`TakeOnce` take it themselves, so no caller can back up without it. A second Mucka that starts meanwhile polls for the lock under a maintenance
job reading `DatabaseLock.WaitingDetail`, finds the upgrade done and the runs healed, and takes no
backup over the first one's. A caller that gets the lock at once opens no job. The lock is held per
thread and nests, so the heal's own open does not wait on the heal; it is always taken before
`WireMaintenance.Gate`, never after.

The waiting job can be given up on (`MaintenanceTracker.CanCancel`), except where the player started
the work: the Logs page's passes pass `canGiveUp: false`, because the overlay's exit quits the whole
client. While a giveable job is the newest, `MaintenanceOverlay` says why -
another Mucka has the database and this one waits its turn - and offers `MaintenanceOverlay.ExitText`,
which cancels the wait (`DatabaseLock.Acquire` throws `OperationCanceledException`, which the start-up
sequence does not log) and quits.

SQLite cannot hold this: the backup, the upgrade and the heal are separate transactions on separate
connections, so a write transaction held across them would block the upgrade's own. A row in a table
would survive a crash and need a way to tell it was stale. A Mucka that is only recording a game neither
waits for the lock nor holds it; the work above does. The start-up backfills and
`CloseAbandonedRuns` are each a short transaction and take no lock and no backup.

The passes over the wire log - heal (with its unwrap), trim, expire, revert and delete - hold one in-process gate,
`WireMaintenance.Gate`, so they do not interleave. None runs beside a game of this process: the heal
runs at launch, before there is one, and the rest from the Logs page, which opens only from the
connect page, under which the game page is never kept. Trim, expire and revert commit in
transactions of `WireTrim.RowsPerTransaction` rows, between which a second Mucka recording into the
same file gets the write lock; one kept waiting longer than its busy timeout faults its store. Delete is
one transaction, so a Session's recording goes whole or not at all. A
second Mucka on the same file is not under that gate; heal checks that the row it keeps is still
there before it removes the rows behind it, the unwrap changes a row only by its id, run and seq
together, and trim removes a row only when `trimmed` holds a copy of that same row (id, run and seq),
because the ids of the last rows of `wire` are reused once deleted. A run that has not ended is never touched, because another client may be
writing it. The parser makes the same complete lines of the joined rows as of the fragments
(`WireHealTests`).

`WireHeal` lives in `Mucka.Combat`, not `Mucka.WireLog`, because it needs the parser; `WireUnit` and
`WireMaintenance` are in `Mucka.WireLog`, which the live writer and a command-line reader use without
it.

**Trim, started by the player.** The Logs page's Trim old Sessions (`WireTrim.Trim`) takes, from runs
that ended a number of days or more ago (`WireTrim.DefaultDays` offered) and that heal has joined and unwrapped,
and a Session's own Trim (`WireTrim.TrimSession`) from that Session's slice of its run, every probe send and every response to a
probe (FES alone, or with FEW, FEI or both) that repeated the one before. A response is kept, not
taken, when it is the first after a login (a game-mode entry or a persona wipe), when anything in it
changed (every stats field but the time to reset; each name of the who list with its colour; the
room's items; the carried items), and when it is the last of its part - stats, who list, items -
before the next login or the end of the run. A group of parts is kept whole when any part of it is
kept. Rows go to `trimmed` with the id they had, the time and the rule. A response is taken whole
or not at all, and a row that carries ordinary output as well is never taken.

DECISION Trim works on whole `wire` rows and does not cut a response out of a row that carries
other output. A response need not arrive in one socket read, so a cut within a row cannot see where
the response ends. The reads of a prompt-bounded unit are now joined into one row, which is what a cut
would need; no cut is built, and it would follow the pattern Restore already handles for the reason
`unwrap` (the original row into `trimmed`, revert writing it back over the new bytes). Each run is replayed through `MudStreamParser` before and after, and a
run whose lines would change is left alone. A Session's Trim plans its whole run, as the old-Sessions
pass does, and takes only the planned rows inside the Session's slice (`SessionRecording.RangeOf`); the
run passes the same gate with just those gone. Restore (`WireTrim.Revert`) puts every row back by id;
Flush deletes the whole trim backup: `WireTrim.Expire` at an age of 0, which ages a row by
`trimmed_ms`, not by the row's own time, which is old by construction.

**What `$trimdb unwrap` left.** A file that `$trimdb unwrap` went over holds, in `trimmed` under the
reason `unwrap` (`WireTrim.ReasonUnwrap`), the original bytes of rows that are still in `wire` with
new ones. Restore writes those bytes back over the row, and a row whose id has been taken by another
since is skipped; Flush removes them with the probe rows. Nothing files rows under that reason.

EVIDENCE On a copy of the operator's database (226,390,016 bytes, 1,720,018 wire rows, 499 runs, on
2026-11-01), with the heal that joined up to the line feed under a one-second gap bound and the pauses
between transactions in place (that rule has since been replaced by the prompt-bounded one, which parses
every row and has not been timed): the first heal joined
377,606 lines and removed 452,908 rows in 553.8 s; `trim` at 30 days moved 335,954 rows
(23,277,241 bytes) out of 193 of 212 eligible runs and refused none, in 227.2 s; `revert` restored
all 335,954 in 118.6 s and left the row count where the heal had put it (1,267,110). Before the gap
bound and the pauses, the same heal took 190.5 s and removed 476,192 rows. A dry run of `$trimdb unwrap` over the 499 ended runs of the healed copy would change 56,489 rows in 410 of
them and refuse none (199.6 s). Before the joins were limited to lines that follow each other
directly, the same dry run on the unhealed copy changed 55,632 rows and refused 6; why those 6 were
refused was not established.

DECISION Every probe send is taken, whether or not its response is, and bare FES and FEX sends with
them: the operator asked for the sends to go. The rejected option is the earlier policy of a
probe taken whole or not at all, so that no response is left without its request. A kept response has lost the send that asked for it, and its own row still carries its
`ts_ms`.

FACT `seq` is gapless only in a run written one row per read (`nettimes` on) that no pass has been
over. The live writer's joining, heal and trim leave gaps on purpose and `seq` still orders what is
left; it no longer proves nothing is missing, and a lost record cannot be told from a merge by `seq`
alone. The paragraphs above that call it the table's integrity signal describe the log written one row
per read.

FACT `RunTransfer` finds a copy of a run already held by comparing wire row counts, which heal and
trim change, and it does not copy `trimmed` or `wire_healed_ms`. A run imported twice from a file
made before runs had uids can be missed by that check after one copy has been healed.

DECISION `trimmed` carries a column `wire` does not. Aging an expiry by the row's recorded time was
rejected: every row a trim picks is already older than the default expiry, so expiry would make each
trim final the moment it ran and leave revert nothing to restore.

**Shrink mucka.db.** The Logs page's Shrink mucka.db is `DatabaseVacuum.Shrink`: checkpoint, `ANALYZE`, `VACUUM`
and a checkpoint on a connection of its own, then the pooled connections are dropped. No writer of this
process is recording while the Logs page is open. A second Mucka on the file gives up after the busy
timeout, which faults that store for the rest of its session, and the page says to close any other
Mucka first. It needs room for two copies of the file on its drive and on the temp drive and refuses
without it. It takes `DatabaseLock`, which every pass over the wire log takes first, so none runs beside
it.

DECISION (operator) `$trimdb` is retired: its verbs are the Logs page's Maintenance tab, which is never
open during a game, so the passes no longer pause between transactions for this process's own writer.
The rejected options are keeping the command beside the tab, and putting the tab in the settings page,
which also opens during a game.

## Paths, and what the store is allowed to assume

`MuckaPaths` is the single data-directory resolver: `~/.mucka` on Windows,
`FileSystem.AppDataDirectory` elsewhere, plus the database path inside it. **Nothing hardcodes a
Windows path, and nothing may start.** `MuckaDb` is the one schema file, and there is one
`DefaultFileName`.

### Android writes to app data, not to the cache

The mobile arm of `MuckaPaths.GetDataDirectory` is `FileSystem.AppDataDirectory` - the same
directory `mucka.ini` (`SettingsStore`) and the crash log (`CrashLog`) use. **Never
`FileSystem.Current.CacheDirectory`:** Android reclaims a cache directory under storage pressure
without asking and without telling the app, and "Clear cache" in the settings app empties it. That
is survivable for a hand-armed log and not for the corpus.

The consequence, recorded rather than solved: the wire log is always-on on Android too, so 0.74 MB
per play-hour is unconditional in app data, and nothing prunes it.

### The two recordings, and which is which

There are two, and confusing them is the trap this section exists to prevent.

- The **wire log** is the always-on record: every byte of every session into `wire` as it arrives,
  nothing to arm and no setting. Evidence questions are answered from it for the runs no heal, unwrap
  or trim has been over (see "What parse-once means here").
- **`rec`** is the hand-armed, human-readable one: a plain-text transcript of the screen, governed by
  `docs/session-rec-design.md`. It is lossy by design and answers to the wire log, never the reverse.

Both are current. A `-record` switch and an on-screen chip belong to `rec`; there is no opt-in
setting on the wire log and no text sink beside it.

## What an offline reader takes

One path and no decode step: `~/.mucka/mucka.db`, and the traffic query is
`SELECT ts_ms, direction, data FROM wire ORDER BY seq`. The rows are the records, so nothing has to
be unframed first, and no `ATTACH` is needed for a cross-store question. A question about classified
facts is SQL against `encounter_events`, `encounter_stats` and their siblings; a question that needs
frames goes through `MudStreamParser.Feed` / `FrameClosed` over the raw bytes, because frames come
from the parser.

`MudStreamParser` and `MudSession` are public for that reason. `WireLogExport.ListSessions` /
`ReadSession` are the seed of a CLI over the log. The `lab_` table prefix is reserved for derived
tables an offline tool writes; nothing outside the client may write to a table the client reads.
