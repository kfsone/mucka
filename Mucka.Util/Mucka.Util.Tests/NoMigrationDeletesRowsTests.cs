using System.Text.RegularExpressions;
using Mucka.Store;

namespace Mucka.Util.Tests;

/// <summary>
/// No migration deletes a player's rows (<c>docs/persistence-design.md</c>, "No migration deletes
/// rows"; enforced_by this class). A migration runs once on a file nobody here can see, so pruning
/// belongs to a local action on the operator's own file and never to a shipped script.
///
/// <para>The gate reads every registered script with its comments cut out and refuses a
/// <c>DELETE</c> and a <c>DROP TABLE</c>. Two frozen scripts already drop a table, and they are an
/// explicit allowlist by script and table, so a new drop is a line someone writes on purpose:</para>
/// <list type="bullet">
/// <item><c>0003_persona_sessions.sql</c> drops <c>lab_flees</c>, a derived <c>lab_</c> table that
/// nothing read.</item>
/// <item><c>0006_uids.sql</c> drops <c>encounter_uid_map</c>, the TEMP table that script creates for
/// itself.</item>
/// </list>
/// <para>Not covered: <c>DROP COLUMN</c>, <c>DROP INDEX</c> and <c>DROP VIEW</c>, which remove no
/// row. A column drop discards that column's values, and the earlier scripts that do it are frozen.</para>
/// </summary>
public sealed class NoMigrationDeletesRowsTests
{
    private static readonly (string Script, string Table)[] AllowedTableDrops =
    [
        ("0003_persona_sessions.sql", "lab_flees"),
        ("0006_uids.sql", "encounter_uid_map"),
    ];

    private static readonly Regex LineComment = new(@"--[^\r\n]*", RegexOptions.Compiled);
    private static readonly Regex Delete = new(@"\bDELETE\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex DropTable = new(
        @"\bDROP\s+TABLE\b(?:\s+IF\s+EXISTS)?\s+(?<table>[A-Za-z_][A-Za-z0-9_]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The offences in <paramref name="contents"/>, one string each, with the allowlist
    /// applied for <paramref name="script"/>.</summary>
    internal static List<string> Offences(string script, string contents)
    {
        var sql = LineComment.Replace(contents, " ");
        var offences = new List<string>();
        foreach (Match m in Delete.Matches(sql))
            offences.Add($"{script}: DELETE at offset {m.Index}");
        foreach (Match m in DropTable.Matches(sql))
        {
            var table = m.Groups["table"].Value;
            if (!AllowedTableDrops.Any(a => a.Script == script
                    && string.Equals(a.Table, table, StringComparison.OrdinalIgnoreCase)))
                offences.Add($"{script}: DROP TABLE {table}");
        }
        return offences;
    }

    [Fact]
    public void NoRegisteredMigration_DeletesRowsOrDropsATableOutsideTheAllowlist()
    {
        var offences = MigrationScripts.All.SelectMany(s => Offences(s.Name, s.Contents)).ToList();

        Assert.True(offences.Count == 0,
            "A migration deletes rows or drops a table. Shipped scripts must not remove a player's data; "
            + "pruning is a local action on the operator's own file. A table that really is dead may be "
            + "added to AllowedTableDrops here, deliberately:\n  " + string.Join("\n  ", offences));
    }

    [Fact]
    public void EveryAllowlistedDrop_IsStillInItsScript()
    {
        foreach (var (script, table) in AllowedTableDrops)
        {
            var contents = MigrationScripts.All.Single(s => s.Name == script).Contents;
            Assert.Matches(new Regex($@"\bDROP\s+TABLE\b(?:\s+IF\s+EXISTS)?\s+{table}\b", RegexOptions.IgnoreCase),
                LineComment.Replace(contents, " "));
        }
    }

    [Theory]
    [InlineData("DELETE FROM swings WHERE ts < 1;")]
    [InlineData("delete from swings;")]
    [InlineData("DROP TABLE swings;")]
    [InlineData("DROP TABLE IF EXISTS fights;")]
    [InlineData("-- fine\nCREATE INDEX i ON t(c);\nDELETE FROM t;")]
    public void TheGate_CatchesADeleteAndAnUnlistedTableDrop(string sql)
    {
        Assert.NotEmpty(Offences("0099_new.sql", sql));
    }

    [Theory]
    [InlineData("-- DELETE FROM swings; DROP TABLE swings;\nCREATE INDEX i ON t(c);")]
    [InlineData("ALTER TABLE swings DROP COLUMN level;")]
    [InlineData("DROP INDEX IF EXISTS ix; DROP VIEW IF EXISTS v;")]
    [InlineData("INSERT INTO t (name) VALUES ('deleted');")]
    public void TheGate_LeavesCommentsAndStatementsThatRemoveNoRowAlone(string sql)
    {
        Assert.Empty(Offences("0099_new.sql", sql));
    }

    [Fact]
    public void ATableDropIsAllowedOnlyInItsOwnScript()
    {
        Assert.Empty(Offences("0003_persona_sessions.sql", "DROP TABLE IF EXISTS lab_flees;"));
        Assert.NotEmpty(Offences("0099_new.sql", "DROP TABLE IF EXISTS lab_flees;"));
    }
}
