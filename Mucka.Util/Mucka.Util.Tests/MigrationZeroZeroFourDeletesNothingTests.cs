using System.Globalization;
using Microsoft.Data.Sqlite;
using Mucka.Store;

namespace Mucka.Util.Tests;

/// <summary>
/// <c>0004_prune_unattributable.sql</c> deletes no row: it only creates an index. A database on
/// someone else's machine keeps every fact row older than the first record in its wire log.
///
/// <para>The script is executed directly against a file built by running every script before
/// <c>0006_uids.sql</c>, with rows seeded first that no login owns and that predate any wire record.</para>
/// </summary>
public sealed class MigrationZeroZeroFourDeletesNothingTests
{
    private const long Old = 1_700_000_000_000L;

    private static string Script
        => MigrationScripts.All.First(s => s.Name == "0004_prune_unattributable.sql").Contents;

    [Fact]
    public void RowsNoLoginOwns_AndOlderThanAnyWire_AreAllKept()
    {
        var directory = Path.Combine(Path.GetTempPath(), "mucka-0004", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "seeded.db");

        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Pooling = false }.ToString());
            connection.Open();
            foreach (var script in MigrationScripts.All.TakeWhile(s => s.Name != "0006_uids.sql"))
                Execute(connection, script.Contents);

            Execute(connection, $"""
                INSERT INTO encounters (id, encounter_started_at_ms, persona_session_id) VALUES (10, {Old}, NULL);
                INSERT INTO encounter_lines (encounter_started_at_ms, phase, ord, text) VALUES ({Old}, 'tail', 0, 'a');
                INSERT INTO encounter_events (encounter_started_at_ms, ts, kind) VALUES ({Old}, {Old}, 'Hit');
                INSERT INTO encounter_stats (encounter_started_at_ms, ts, reason) VALUES ({Old}, {Old}, 'start');
                INSERT INTO creature_values (encounter_started_at_ms, ts, npc, value, ambiguous) VALUES ({Old}, {Old}, 'rat', 10, 0);
                INSERT INTO encounter_contents (id, encounter_started_at_ms, ts, carried_count) VALUES (20, {Old}, {Old}, 1);
                INSERT INTO encounter_contents_items (contents_id, ord, name, is_creature, is_carried) VALUES (20, 0, 'x', 0, 1);
                INSERT INTO swings (ts, dir, hit, persona_session_id) VALUES ({Old}, 'in', 1, NULL);
                """);

            Execute(connection, Script);

            foreach (var table in new[]
            {
                "encounters", "encounter_lines", "encounter_events", "encounter_stats", "creature_values",
                "encounter_contents", "encounter_contents_items", "swings",
            })
                Assert.Equal(1, Count(connection, table));
        }
        finally
        {
            TestStore.ReleasePools(directory);
            try { Directory.Delete(directory, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static int Count(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table};";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
}
