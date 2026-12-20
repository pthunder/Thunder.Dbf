//      ______        ______           ProjectThunder :: Thunder.Dbf.Sql tests
//     | .dbf |  =><= | SQL  |         What the bridge does when things go wrong: a lost mirror,
//     |______|       |______|         a packed table, a sync cut off, an edit made mid-sync.

using System.Data;
using System.Globalization;
using System.Reflection;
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
        Assert.Contains("all 2 of their records", error.Message);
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

    [Fact]
    public void A_new_row_in_an_emptied_mirror_doesnt_get_it_past_the_refusal()
    {
        using var table = Open();
        Sql("delete from T");
        Sql("insert into T (NAME, AMT) values ('New', '3')");
        Assert.Throws<DbfException>(() => Bridge(table).Sync());
        Assert.Equal(["Alice 1", "Bob 2"], Live(table));

        Bridge(table, allowEmpty: true).Sync();
        AssertInStep(table, "New 3");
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
    public void A_pack_between_the_migration_and_the_first_sync_is_refused()
    {
        using (var db = DbfDatabase.Open(_dir.FullName))
            DbfMigrator.Migrate(db, _sqlite, SqlDialect.Sqlite, new DbfMigrationOptions { ReplaceExisting = true });
        using var table = Open(exclusive: true);
        table.Delete(0);
        table.Pack();
        table.Append("Chris", 3m);

        Assert.Throws<DbfException>(() => Bridge(table, DbfConflictPolicy.SqlWins).Sync());
        Assert.Equal(["Bob 2", "Chris 3"], Live(table));
    }

    [Fact]
    public void Records_that_changed_places_are_edits()
    {
        using var table = Open();
        table.Update(0, "Bob", 2m);
        table.Update(1, "Alice", 1m);
        Assert.Equal(2, Bridge(table).Sync().ToSql);
        AssertInStep(table, "Bob 2", "Alice 1");
    }

    [Fact]
    public void A_deleted_record_used_again_for_the_one_after_it_is_an_edit()
    {
        using var table = Open();
        table.Append("Carol", 3m);
        table.Delete(1);
        Bridge(table).Sync();

        table.Recall(1);
        table.Update(1, "Carol", 3m);
        table.Delete(2);
        Assert.Equal(2, Bridge(table).Sync().ToSql);
        AssertInStep(table, "Alice 1", "Carol 3");
    }

    [Theory]
    [InlineData(1)] // noted, but not written
    [InlineData(2)] // written, but not recorded in SQL
    public void A_cut_off_syncs_own_writes_dont_look_like_a_pack(int commit)
    {
        using var table = Open();
        Sql("update T set NAME = case _recno when 1 then 'Bob' else 'Chris' end, AMT = case _recno when 1 then '2' else '3' end");
        if (commit == 2)
            CutOffAtCommit(table, 2);
        else
            CutOffAfterCommit(table, 1);
        Assert.Equal(commit == 2 ? "Bob" : "Alice", table.Read(0)["NAME"]);

        Bridge(table).Sync();
        AssertInStep(table, "Bob 2", "Chris 3");
    }

    [Fact]
    public void A_pack_after_a_cut_off_sync_is_still_refused()
    {
        using (var table = Open())
        {
            table.Append("Carol", 3m);
            table.Append("Dave", 4m);
            Bridge(table).Sync();
            Sql("update T set NAME = 'Ann' where _recno = 1");
            CutOffAtCommit(table, 2);
            table.Delete(1);
        }
        using var packed = Open(exclusive: true);
        packed.Pack();
        packed.Append("Erin", 5m);
        var error = Assert.Throws<DbfException>(() => Bridge(packed).Sync());
        Assert.Contains("looks packed", error.Message);
        Assert.Equal(["Ann 1", "Carol 3", "Dave 4", "Erin 5"], Live(packed));
    }

    [Fact]
    public void A_noted_write_doesnt_hide_a_pack_that_left_the_same_values_there()
    {
        using (var table = Open())
        {
            table.Append("Carol", 3m);
            Bridge(table).Sync();
            Sql("update T set NAME = 'Carol', AMT = '3' where _recno = 2");
            CutOffAfterCommit(table, 1); // noted, but never written
            table.Delete(0);
        }
        using var packed = Open(exclusive: true);
        packed.Pack();
        packed.Append("Dave", 4m);
        Sql("delete from T where _recno = 2"); // Bob, whose record number is Carol's now
        var error = Assert.Throws<DbfException>(() => Bridge(packed).Sync());
        Assert.Contains("looks packed", error.Message);
        Assert.Equal(["Bob 2", "Carol 3", "Dave 4"], Live(packed));
    }

    [Theory]
    [InlineData(false)] // the write that copies Carol was noted only
    [InlineData(true)]  // it was made, but not recorded in SQL
    public void A_pack_whose_only_sign_is_a_noted_write_is_refused(bool written)
    {
        using (var table = Open())
        {
            table.Append("Carol", 3m);
            Bridge(table).Sync();
            Sql("update T set NAME = 'Carol', AMT = '3' where _recno = 2");
            if (written)
                CutOffAtCommit(table, 2);
            else
                CutOffAfterCommit(table, 1);
            table.Delete(1);
        }
        using var packed = Open(exclusive: true);
        packed.Pack();
        packed.Append("Kate", 9m);
        Sql("delete from T where _recno = 3"); // Carol, whose record number is Kate's now
        Assert.Throws<DbfException>(() => Bridge(packed, DbfConflictPolicy.SqlWins).Sync());
        Assert.Equal(["Alice 1", "Carol 3", "Kate 9"], Live(packed));
    }

    [Fact]
    public void Edits_that_look_just_like_a_pack_can_be_allowed()
    {
        using var table = Open();
        table.Update(0, "Bob", 2m);
        table.Update(1, "Chris", 3m);
        var error = Assert.Throws<DbfException>(() => Bridge(table).Sync());
        Assert.Contains("AllowMovedRecords", error.Hint);

        new DbfBridge(table, _sqlite, SqlDialect.Sqlite, "T") { AllowMovedRecords = true }.Sync();
        AssertInStep(table, "Bob 2", "Chris 3");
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

    // Another program holds the whole table for longer than the bridge waits, so the append never happens.
    private void FailToAppend(DbfTable table)
    {
        using (table.LockTable())
        {
            using var blocked = Open();
            blocked.LockTimeout = TimeSpan.FromMilliseconds(50);
            Assert.Throws<DbfException>(() => Bridge(blocked).Sync());
        }
        Assert.Equal(2, table.RecordCount);
        Assert.Equal(0L, Sql("select count(*) from _thunder_sync where recno < 0"));
    }

    [Fact]
    public void An_append_that_never_happened_doesnt_claim_the_same_sale_made_in_the_DBF()
    {
        using var table = Open();
        Sql("insert into T (NAME, AMT) values ('Sale', '5')");
        FailToAppend(table);
        table.Append("Sale", 5m);

        Assert.Equal(1, Bridge(table).Sync().AddedToDbf);
        AssertInStep(table, "Alice 1", "Bob 2", "Sale 5", "Sale 5");
    }

    [Fact]
    public void A_row_cancelled_before_its_append_doesnt_delete_the_same_sale_made_in_the_DBF()
    {
        using var table = Open();
        Sql("insert into T (NAME, AMT) values ('Sale', '5')");
        FailToAppend(table);
        table.Append("Sale", 5m);
        Sql("delete from T where NAME = 'Sale'");

        Assert.Equal(0, Bridge(table).Sync().DeletedInDbf);
        AssertInStep(table, "Alice 1", "Bob 2", "Sale 5");
    }

    // Syncs through a connection whose given commit fails; between the sync's two transactions, meanwhile runs.
    private void CutOffAfterCommit(DbfTable table, int commit)
    {
        using var connection = new HookedConnection(_sqlite) { AfterCommit = number => { if (number == commit) throw new CutOffException(); } };
        Assert.Throws<CutOffException>(() => new DbfBridge(table, connection, SqlDialect.Sqlite, "T").Sync());
    }

    private void CutOffAtCommit(DbfTable table, int commit, DbfConflictPolicy policy = DbfConflictPolicy.DbfWins, Action? meanwhile = null, string name = "T")
    {
        using var connection = new HookedConnection(_sqlite)
        {
            BeforeCommit = number => { if (number == commit) throw new CutOffException(); },
            AfterCommit = number => { if (number == 1) meanwhile?.Invoke(); },
        };
        Assert.Throws<CutOffException>(() => new DbfBridge(table, connection, SqlDialect.Sqlite, name) { ConflictPolicy = policy }.Sync());
    }

    [Theory]
    [InlineData("update T set AMT = '9' where NAME = 'One'", "Alice 1", "Bob 2", "Two 6", "One 9")]
    [InlineData("delete from T where NAME = 'One'", "Alice 1", "Bob 2", "Two 6")]
    public void A_row_that_lands_below_its_noted_number_is_still_found(string betweenTransactions, params string[] rows)
    {
        using var table = Open();
        Sql("insert into T (NAME, AMT) values ('One', '5'), ('Two', '6')");
        CutOffAtCommit(table, 2, meanwhile: () => Sql(betweenTransactions));
        Assert.Equal(3, table.RecordCount); // Two took the number noted for One

        Bridge(table).Sync();
        AssertInStep(table, rows);
    }

    [Fact]
    public void A_row_that_lands_below_its_noted_number_is_found_when_the_append_itself_fails()
    {
        using var table = Open();
        Sql("insert into T (NAME, AMT) values ('One', '5'), ('Two', '6')");
        // As when the disk fills up once the record is in, but before the append is done.
        var crashPoint = typeof(DbfTable).GetProperty("CrashPoint", BindingFlags.NonPublic | BindingFlags.Instance)!;
        crashPoint.SetValue(table, (Action<string>)(step => { if (step == "counted") throw new IOException("The disk is full."); }));
        using (var connection = new HookedConnection(_sqlite) { AfterCommit = number => { if (number == 1) Sql("delete from T where NAME = 'One'"); } })
            Assert.Throws<IOException>(() => new DbfBridge(table, connection, SqlDialect.Sqlite, "T").Sync());
        crashPoint.SetValue(table, null);
        Assert.Equal(3, table.RecordCount);

        Assert.Equal(1, Bridge(table).Sync().AddedToDbf);
        AssertInStep(table, "Alice 1", "Bob 2", "Two 6");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Finishing_a_cut_off_append_can_itself_be_cut_off(int commit)
    {
        using var table = Open();
        CutOffAppending(table, "Sale", "5");
        Sql("update T set AMT = '7' where NAME = 'Sale'");
        CutOffAtCommit(table, commit);

        Bridge(table).Sync();
        AssertInStep(table, "Alice 1", "Bob 2", "Sale 7");
    }

    [Fact]
    public void A_cut_off_append_keeps_the_number_the_table_gave_it()
    {
        using var table = DbfTable.Create(Path.Combine(_dir.FullName, "AUTO.dbf"), DbfTableFormat.VisualFoxPro,
            [new DbfFieldDefinition("ID", 'I', 4) { AutoIncrement = true }, DbfFieldDefinition.Character("NAME", 10)]);
        table.Append(null, "Alice");
        Bridge(table, name: "AUTO").Sync();
        Sql("insert into AUTO (NAME) values ('Bob')");
        CutOffAtCommit(table, 2, name: "AUTO");
        Sql("update AUTO set NAME = 'Bobby' where NAME = 'Bob'");

        Bridge(table, name: "AUTO").Sync();
        Assert.Equal([2, "Bobby"], table.Read(1).Values);
        Assert.Equal(2L, Sql("select ID from AUTO where NAME = 'Bobby'"));
        Assert.Equal(2, table.RecordCount);
    }

    // ---- the bridge's own writes --------------------------------------------------------------

    [Fact]
    public void A_write_made_by_a_sync_that_failed_later_isnt_taken_for_a_legacy_edit()
    {
        using var table = Open();
        table.LockTimeout = TimeSpan.FromMilliseconds(50);
        Sql("update T set AMT = AMT + 5");
        using (var legacy = Open())
        using (legacy.LockRecord(1))
            Assert.Throws<DbfException>(() => Bridge(table).Sync()); // Alice is written, Bob is locked
        Assert.Equal(["Alice 6", "Bob 2"], Live(table));
        Sql("update T set AMT = '9' where NAME = 'Alice'");

        Assert.Empty(Bridge(table).Sync().Conflicts);
        AssertInStep(table, "Alice 9", "Bob 7");
    }

    [Theory]
    [InlineData("update T set AMT = '6.004' where NAME = 'Alice'", "Alice 6", "Bob 2")]
    [InlineData("update T set AMT = '6', _deleted = 1 where NAME = 'Alice'", "Bob 2")]
    [InlineData("delete from T where NAME = 'Alice'", "Bob 2")]
    public void A_sync_cut_off_after_writing_the_DBF_is_finished_without_a_conflict(string change, params string[] rows)
    {
        using var table = Open();
        Sql(change);
        CutOffAtCommit(table, 2);

        Assert.Empty(Bridge(table).Sync().Conflicts);
        AssertInStep(table, rows);
    }

    [Fact]
    public void A_newer_SQL_edit_survives_a_cut_off_sync()
    {
        using var table = Open();
        Sql("update T set AMT = '6' where NAME = 'Alice'");
        CutOffAtCommit(table, 2);
        Sql("update T set AMT = '9' where NAME = 'Alice'");

        Assert.Empty(Bridge(table).Sync().Conflicts);
        AssertInStep(table, "Alice 9", "Bob 2");
    }

    [Fact]
    public void A_value_the_DBF_cant_hold_stops_the_sync_before_anything_is_written()
    {
        using var table = Open();
        Sql("update T set AMT = '7' where NAME = 'Alice'");
        Sql("update T set AMT = '9999999' where NAME = 'Bob'");
        Assert.ThrowsAny<Exception>(() => Bridge(table).Sync());
        Assert.Equal(["Alice 1", "Bob 2"], Live(table));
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

    [Theory]
    [InlineData(DbfConflictPolicy.DbfWins)]
    [InlineData(DbfConflictPolicy.SqlWins)]
    public void Values_SQL_returns_differently_arent_taken_for_edits(DbfConflictPolicy policy)
    {
        using var table = DbfTable.Create(Path.Combine(_dir.FullName, "ODD.dbf"), DbfTableFormat.VisualFoxPro,
        [
            DbfFieldDefinition.Memo("NOTE"), DbfFieldDefinition.Double("REAL", 2), DbfFieldDefinition.Numeric("NUM", 10, 2), DbfFieldDefinition.Character("NAME", 10),
        ]);
        var memo = new string('a', 100) + "\0" + new string('b', 1000); // the SQLite driver cuts long text at a NUL
        table.Append(memo, -0.0, 1.5E-30, "tiny");
        table.Append("text", 1.5, 1.5E+30, "huge");
        table.Append(null, null, 12.5m, "plain");
        object?[][] stored = [.. table.ReadAll().Select(r => r.Values.ToArray())];
        var bridge = Bridge(table, policy, name: "ODD");
        bridge.Sync();
        Assert.Equal(0, bridge.Sync().Changes);

        Sql("update ODD set NAME = 'edited'"); // an edit of another field leaves them alone too
        Assert.Equal(3, bridge.Sync().ToDbf);
        Assert.Equal(0, bridge.Sync().Changes);
        for (var i = 0; i < stored.Length; i++)
            Assert.Equal([.. stored[i][..3], "edited"], table.Read(i).Values.Take(4));
    }

    [Theory]
    [InlineData(1, 'y')]
    [InlineData(510, 'y')]   // 512 bytes with the X and the NUL: the longest the SQLite driver returns whole
    [InlineData(255, 'é')]
    public void An_edit_after_a_NUL_is_carried_over(int length, char fill)
    {
        using var table = DbfTable.Create(Path.Combine(_dir.FullName, "NUL.dbf"), DbfTableFormat.VisualFoxPro, [DbfFieldDefinition.Memo("NOTE")]);
        var end = new string(fill, length);
        table.Append("X\0" + end);
        var bridge = Bridge(table, name: "NUL");
        bridge.Sync();
        Assert.Equal(0, bridge.Sync().Changes);

        Sql($"update NUL set NOTE = 'X' || char(0) || '{end[1..]}z'");
        Assert.Equal(1, bridge.Sync().ToDbf);
        Assert.Equal("X\0" + end[1..] + "z", table.Read(0)["NOTE"]);
        Assert.Equal(0, bridge.Sync().Changes);
    }

    [Fact]
    public void Text_one_byte_past_what_the_driver_returns_whole_isnt_taken_for_an_edit()
    {
        using var table = DbfTable.Create(Path.Combine(_dir.FullName, "NUL.dbf"), DbfTableFormat.VisualFoxPro, [DbfFieldDefinition.Memo("NOTE")]);
        var note = "X\0" + new string('y', 511);
        table.Append(note);
        var bridge = Bridge(table, DbfConflictPolicy.SqlWins, name: "NUL");
        bridge.Sync();
        Assert.Equal(0, bridge.Sync().Changes);
        Assert.Equal(note, table.Read(0)["NOTE"]);
    }

    [Fact]
    public void SQL_Server_gets_dates_and_empty_binary_values_with_their_own_types()
    {
        using var table = DbfTable.Create(Path.Combine(_dir.FullName, "TYPES.dbf"), DbfTableFormat.VisualFoxPro,
            [DbfFieldDefinition.Date("DAY"), DbfFieldDefinition.DateTime("AT"), DbfFieldDefinition.Memo("BYTES") with { Binary = true }]);
        Bridge(table, name: "TYPES").Sync(); // the mirror, made in SQLite
        table.Append(new DateOnly(1205, 1, 2), new DateTime(2026, 1, 2, 3, 4, 5, 678), null);

        var types = new List<DbType>();
        using var connection = new HookedConnection(_sqlite)
        {
            BeforeWrite = parameters =>
            {
                if (parameters.Contains("@p4"))
                    types.AddRange([parameters["@p2"].DbType, parameters["@p3"].DbType, parameters["@p4"].DbType]);
            },
        };
        new DbfBridge(table, connection, SqlDialect.SqlServer, "TYPES").Sync();
        Assert.Equal([DbType.Date, DbType.DateTime2, DbType.Binary], types);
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
