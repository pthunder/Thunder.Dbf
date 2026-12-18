//      ______        ______           ProjectThunder :: Thunder.Dbf.Sql tests
//     | .dbf |  =><= | SQL  |         What the bridge does when things go wrong: a lost mirror,
//     |______|       |______|         a packed table, a sync cut off, an edit made mid-sync.

using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Thunder.Dbf.Sql.Tests;

public sealed class BridgeSafetyTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("thunder-bridge-");
    private readonly SqliteConnection _sqlite = new("Data Source=:memory:");
    private readonly string _path;

    public BridgeSafetyTests()
    {
        _sqlite.Open();
        _path = Path.Combine(_dir.FullName, "T.dbf");
        using var table = DbfTable.Create(_path, [DbfFieldDefinition.Character("NAME", 12), DbfFieldDefinition.Numeric("AMT", 6, 2)]);
        table.Append("Alice", 1m);
        table.Append("Bob", 2m);
        Bridge(table).Sync();
    }

    public void Dispose()
    {
        _sqlite.Dispose();
        _dir.Delete(recursive: true);
    }

    private DbfTable Open(bool exclusive = false) => DbfTable.Open(_path, writable: true, exclusive: exclusive);

    private DbfBridge Bridge(DbfTable table, DbfConflictPolicy policy = DbfConflictPolicy.DbfWins, bool allowEmpty = false, string name = "T") =>
        new(table, _sqlite, SqlDialect.Sqlite, name) { ConflictPolicy = policy, AllowEmptyMirror = allowEmpty };

    private object? Sql(string sql)
    {
        using var command = _sqlite.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static List<string> Live(DbfTable table) =>
        table.ReadAll().Where(r => !r.IsDeleted).Select(r => Text(r["NAME"], r["AMT"])).ToList();

    private static string Text(object? name, object? amount) => // 1.00 and 1 are the same amount
        $"{name} {Convert.ToDecimal(amount, CultureInfo.InvariantCulture).ToString("0.##", CultureInfo.InvariantCulture)}";

    private List<string> Mirror()
    {
        using var command = _sqlite.CreateCommand();
        command.CommandText = "select NAME, AMT from T where _deleted = 0 order by _recno";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
            rows.Add(Text(reader.GetString(0), reader.GetString(1)));
        return rows;
    }

    // Both sides hold the same rows, and another sync finds nothing to do.
    private void AssertInStep(DbfTable table, params string[] rows)
    {
        Assert.Equal(rows, Live(table));
        Assert.Equal(rows, Mirror());
        Assert.Equal(0, Bridge(table).Sync().Changes);
        Assert.Equal(0L, Sql("select count(*) from _thunder_sync where recno < 0"));
    }

    // ---- a lost mirror ------------------------------------------------------------------------

    [Theory]
    [InlineData(DbfConflictPolicy.DbfWins)]
    [InlineData(DbfConflictPolicy.SqlWins)]
    public void A_mirror_that_disappeared_is_refused_and_nothing_is_deleted(DbfConflictPolicy policy)
    {
        using var table = Open();
        Sql("drop table T");

        for (var attempt = 0; attempt < 2; attempt++) // the refusal leaves no empty mirror behind for the next timer tick
        {
            var error = Assert.Throws<DbfException>(() => Bridge(table, policy).Sync());
            Assert.Equal(DbfErrorCode.TableNotFound, error.Code);
        }
        Assert.Equal(2, Live(table).Count);
    }

    [Fact]
    public void An_emptied_mirror_is_refused_unless_allowed()
    {
        using var table = Open();
        Sql("delete from T");

        var error = Assert.Throws<DbfException>(() => Bridge(table).Sync());
        Assert.Contains("all 2 records", error.Message);
        Assert.Equal(2, Live(table).Count);

        Assert.Equal(2, Bridge(table, allowEmpty: true).Sync().DeletedInDbf);
        Assert.Empty(Live(table));
        Assert.Equal(0, Bridge(table).Sync().Changes); // deleted on both sides now, so nothing is left to refuse
    }

    [Fact]
    public void Migrating_again_forgets_the_old_mirror()
    {
        using (var table = Open(exclusive: true))
        {
            table.Delete(0);
            table.Pack();
            table.Append("Chris", 3m);
        }
        using (var db = DbfDatabase.Open(_dir.FullName))
            DbfMigrator.Migrate(db, _sqlite, SqlDialect.Sqlite, new DbfMigrationOptions { ReplaceExisting = true });

        using var packed = Open();
        Assert.Equal(0, Bridge(packed).Sync().Changes);
        AssertInStep(packed, "Bob 2", "Chris 3");
    }

    // ---- a packed table -----------------------------------------------------------------------

    [Theory]
    [InlineData(DbfConflictPolicy.DbfWins)]
    [InlineData(DbfConflictPolicy.SqlWins)]
    public void A_pack_hidden_by_new_records_is_refused(DbfConflictPolicy policy)
    {
        using var table = Open(exclusive: true);
        table.Delete(0);
        table.Pack();
        table.Append("Chris", 3m);
        Sql("update T set AMT = '9' where NAME = 'Alice'");

        var error = Assert.Throws<DbfException>(() => Bridge(table, policy).Sync());
        Assert.Contains("packed", error.Message);
        Assert.Equal(["Bob 2", "Chris 3"], Live(table));
    }

    [Fact]
    public void Edits_that_look_a_little_like_a_pack_are_synced()
    {
        using var table = Open();
        table.Append("Carol", 3m);
        Bridge(table).Sync();

        table.Update(0, "Bob", 2m);      // now the same as record 2, which is still there
        Assert.Equal(1, Bridge(table).Sync().ToSql);

        table.Update(0, "Carol", 3m);    // and now 1 and 2 are both what others were...
        table.Update(1, "Carol", 3m);    // ...but record 3 hasn't moved
        Assert.Equal(2, Bridge(table).Sync().ToSql);
        AssertInStep(table, "Carol 3", "Carol 3", "Carol 3");
    }

    // ---- rows added in SQL --------------------------------------------------------------------

    [Fact]
    public void Identical_rows_added_on_both_sides_are_two_rows()
    {
        using var table = Open();
        table.Append("Sale", 5m);
        Sql("insert into T (NAME, AMT) values ('Sale', '5')");

        var result = Bridge(table).Sync();
        Assert.Equal((1, 1), (result.AddedToDbf, result.ToSql));
        AssertInStep(table, "Alice 1", "Bob 2", "Sale 5", "Sale 5");
    }

    // The append reaches the DBF, then the SQL transaction that records it fails.
    private void CutOffAppending(DbfTable table, string name, string amount)
    {
        Sql($"insert into T (NAME, AMT) values ('{name}', '{amount}')");
        Sql("create trigger stop before update on T begin select raise(abort, 'cut off'); end");
        Assert.Throws<SqliteException>(() => Bridge(table).Sync());
        Sql("drop trigger stop");
        Assert.Equal(3, table.RecordCount);
    }

    [Fact]
    public void A_cut_off_append_is_finished_not_repeated_even_when_the_DBF_rounded_it()
    {
        using var table = Open();
        CutOffAppending(table, "Sale", "5.124");

        var retry = Bridge(table).Sync();
        Assert.Equal((1, 0, 0), (retry.AddedToDbf, retry.ToSql, retry.ToDbf));
        AssertInStep(table, "Alice 1", "Bob 2", "Sale 5.12");
    }

    [Fact]
    public void A_cut_off_append_whose_row_was_edited_in_SQL_carries_the_edit()
    {
        using var table = Open();
        CutOffAppending(table, "Sale", "5.124");
        Sql("update T set AMT = '7' where NAME = 'Sale'");

        Bridge(table).Sync();
        AssertInStep(table, "Alice 1", "Bob 2", "Sale 7");
    }

    [Fact]
    public void A_cut_off_append_whose_row_was_deleted_in_SQL_is_deleted_in_the_DBF()
    {
        using var table = Open();
        CutOffAppending(table, "Sale", "5");
        Sql("delete from T where NAME = 'Sale'");

        Assert.Equal(1, Bridge(table).Sync().DeletedInDbf);
        AssertInStep(table, "Alice 1", "Bob 2");
    }

    [Fact]
    public void A_cut_off_append_deleted_in_the_DBF_since_is_deleted_in_SQL()
    {
        using var table = Open();
        CutOffAppending(table, "Sale", "5");
        table.Delete(2);

        Bridge(table).Sync();
        AssertInStep(table, "Alice 1", "Bob 2");
    }

    [Fact]
    public void A_sync_cut_off_before_the_append_adds_the_row_once()
    {
        using var table = Open();
        Sql("insert into T (NAME, AMT) values ('Sale', '5')");
        using (table.LockTable()) // what another program's lock does to the append, whose note is already committed
        {
            using var blocked = Open();
            blocked.LockTimeout = TimeSpan.FromMilliseconds(50);
            Assert.Throws<DbfException>(() => Bridge(blocked).Sync());
        }
        Assert.Equal(1L, Sql("select count(*) from _thunder_sync where recno = -3"));
        table.Append("Other", 6m); // the number the row was meant to get goes to someone else

        Assert.Equal(1, Bridge(table).Sync().AddedToDbf);
        Assert.Equal(["Alice 1", "Bob 2", "Other 6", "Sale 5"], Live(table));
        AssertInStep(table, "Alice 1", "Bob 2", "Other 6", "Sale 5");
    }

    [Fact]
    public void A_row_added_already_deleted_stays_deleted()
    {
        using var table = Open();
        Sql("insert into T (NAME, AMT, _deleted) values ('Gone', '5', 1)");
        Assert.Equal(1, Bridge(table).Sync().AddedToDbf);
        Assert.True(table.Read(2).IsDeleted);
        AssertInStep(table, "Alice 1", "Bob 2");
    }

    [Fact]
    public void Many_rows_added_in_SQL_each_learn_their_own_record()
    {
        using var table = Open();
        for (var i = 0; i < 50; i++)
            Sql($"insert into T (NAME, AMT) values ('Sale', '{i % 5}')");
        Assert.Equal(50, Bridge(table).Sync().AddedToDbf);
        Assert.Equal(52, table.RecordCount);
        Assert.Equal(52L, Sql("select count(distinct _recno) from T"));
        Assert.Equal(0, Bridge(table).Sync().Changes);
    }

    [Fact]
    public void Two_bridges_on_one_table_add_each_row_once()
    {
        var database = $"Data Source={Path.Combine(_dir.FullName, "two.db")};Pooling=False";
        var path = Path.Combine(_dir.FullName, "TWO.dbf");
        DbfTable.Create(path, [DbfFieldDefinition.Character("NAME", 12)]).Dispose();

        void WithBridge(Action<DbfBridge, SqliteConnection> work)
        {
            using var connection = new SqliteConnection(database);
            connection.Open();
            using var table = DbfTable.Open(path, writable: true);
            table.LockTimeout = TimeSpan.FromSeconds(30);
            work(new DbfBridge(table, connection, SqlDialect.Sqlite, "TWO"), connection);
        }

        WithBridge((bridge, _) => bridge.Sync());
        Parallel.For(0, 2, new ParallelOptions { MaxDegreeOfParallelism = 2 }, worker => WithBridge((bridge, connection) =>
        {
            for (var round = 0; round < 10; round++)
            {
                using (var insert = connection.CreateCommand())
                {
                    insert.CommandText = $"insert into TWO (NAME) values ('{worker}-{round}')";
                    insert.ExecuteNonQuery();
                }
                bridge.Sync();
            }
        }));

        WithBridge((bridge, _) =>
        {
            bridge.Sync();
            Assert.Equal(0, bridge.Sync().Changes);
        });
        using var result = DbfTable.Open(path);
        Assert.Equal(20, result.ReadAll().Count(r => !r.IsDeleted));
        Assert.Equal(20, result.ReadAll().Select(r => r["NAME"]).Distinct().Count());
    }

    // ---- an edit made during a sync -----------------------------------------------------------

    [Theory]
    [InlineData(DbfConflictPolicy.DbfWins, "Alicia 1")]
    [InlineData(DbfConflictPolicy.SqlWins, "Alice 7")]
    public void An_edit_made_while_the_sync_waits_for_the_record_is_a_conflict(DbfConflictPolicy policy, string expected)
    {
        using var table = Open();
        table.LockTimeout = TimeSpan.FromSeconds(30);
        Sql("update T set AMT = '7' where NAME = 'Alice'");
        var result = SyncWhileLegacyHolds(table, policy, legacy => legacy.UpdateFields(0, new Dictionary<string, object?> { ["NAME"] = "Alicia" }));

        Assert.Equal([new DbfSyncConflict(1, policy == DbfConflictPolicy.DbfWins ? "DBF" : "SQL")], result.Conflicts);
        AssertInStep(table, expected, "Bob 2");
    }

    [Fact]
    public void A_SQL_delete_doesnt_win_over_an_edit_made_while_the_sync_waits()
    {
        using var table = Open();
        table.LockTimeout = TimeSpan.FromSeconds(30);
        Sql("delete from T where NAME = 'Alice'");
        var result = SyncWhileLegacyHolds(table, DbfConflictPolicy.DbfWins,
            legacy => legacy.UpdateFields(0, new Dictionary<string, object?> { ["NAME"] = "Alicia" }));

        Assert.Equal([new DbfSyncConflict(1, "DBF")], result.Conflicts);
        Assert.Equal(0, result.DeletedInDbf);
        AssertInStep(table, "Alicia 1", "Bob 2");
    }

    private DbfSyncResult SyncWhileLegacyHolds(DbfTable table, DbfConflictPolicy policy, Action<DbfTable> edit)
    {
        using var legacy = Open();
        DbfSyncResult? result = null;
        Exception? failure = null;
        var worker = new Thread(() =>
        {
            try { result = Bridge(table, policy).Sync(); }
            catch (Exception ex) { failure = ex; }
        });
        using (legacy.LockRecord(0))
        {
            worker.Start();
            Assert.True(SpinWait.SpinUntil(() => (worker.ThreadState & ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(20)), "The sync never waited for the record.");
            edit(legacy);
        }
        Assert.True(worker.Join(TimeSpan.FromSeconds(60)));
        Assert.Null(failure);
        return result!;
    }

    // ---- numbers SQL can't hold ---------------------------------------------------------------

    [Fact]
    public void A_float_with_more_digits_than_a_double_keeps_them()
    {
        using var table = DbfTable.Create(Path.Combine(_dir.FullName, "F.dbf"), [DbfFieldDefinition.Float("VALUE", 20), DbfFieldDefinition.Character("NOTE", 10)]);
        table.Append(9007199254740993m, "a");
        table.Append(1.5m, "b");
        var bridge = Bridge(table, DbfConflictPolicy.SqlWins, name: "F");
        bridge.Sync();
        Assert.Equal(0, bridge.Sync().Changes);

        Sql("update F set NOTE = 'edited' where _recno = 1"); // another field's edit leaves it alone too
        Assert.Equal(1, bridge.Sync().ToDbf);
        Assert.Equal([9007199254740993m, "edited"], table.Read(0).Values);

        table.UpdateFields(0, new Dictionary<string, object?> { ["VALUE"] = 9007199254740995m }); // a DBF edit isn't a conflict
        var result = bridge.Sync();
        Assert.Equal((1, 0), (result.ToSql, result.Conflicts.Count));
        Assert.Equal(9007199254740995m, table.Read(0)["VALUE"]);

        Sql("update F set VALUE = 42 where _recno = 1"); // and a real SQL edit still arrives
        Assert.Equal(1, bridge.Sync().ToDbf);
        Assert.Equal(42m, table.Read(0)["VALUE"]);
        Assert.Equal(0, bridge.Sync().Changes);
    }

    [Fact]
    public void AsStored_matches_what_an_append_reads_back()
    {
        using var table = DbfTable.Create(Path.Combine(_dir.FullName, "V.dbf"), DbfTableFormat.VisualFoxPro,
        [
            new DbfFieldDefinition("ID", 'I', 4) { AutoIncrement = true },
            DbfFieldDefinition.Character("NAME", 12) with { Nullable = true },
            DbfFieldDefinition.Numeric("AMT", 6, 2),
            DbfFieldDefinition.Currency("PRICE"),
            DbfFieldDefinition.DateTime("AT"),
            DbfFieldDefinition.Logical("OK"),
            DbfFieldDefinition.Memo("NOTE"),
        ]);
        object?[][] rows =
        [
            [7, "Café  ", 5.124m, 1.00005m, new DateTime(2026, 1, 2, 3, 4, 5, 678), true, "text"],
            [8, null, null, null, null, null, ""],
        ];
        foreach (var row in rows)
        {
            var stored = table.AsStored(row);
            var count = table.RecordCount;
            Assert.Equal(count, table.Append(row)); // AsStored wrote nothing
            Assert.Equal(table.Read(count).Values.Take(7), stored.Take(7));
        }
        Assert.Throws<ArgumentException>(() => table.AsStored(9, "far too long a name", 1m, 1m, null, null, null));
    }
}
