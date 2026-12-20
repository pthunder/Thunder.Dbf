//      record 2  |####|             ProjectThunder :: Thunder.Dbf tests
//      key 2     |    |  <- owed    What a cut-off write, a held lock or a full file leaves behind,
//      next ID   |  2 |             and that the next write doesn't build on it.

using Thunder.Dbf.Data;

namespace Thunder.Dbf.Tests;

public sealed class CutOffStateTests : IDisposable
{
    private sealed class CutOffException : Exception;

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("thunder-cutoff-");
    private readonly string _path;

    public CutOffStateTests() => _path = Path.Combine(_dir.FullName, "PEOPLE.DBF");

    public void Dispose() => _dir.Delete(recursive: true);

    private void CreateIndexed()
    {
        using var table = DbfTable.Create(_path, [DbfFieldDefinition.Character("NAME", 8)]);
        table.Append("first");
        table.CreateIndexTag("NAME", "NAME");
    }

    // An append stopped once the header counts the record, before its key is in.
    private void CutOffAppend(string name, bool journal)
    {
        using var table = DbfTable.Open(_path, writable: true);
        table.UseJournal = journal;
        table.CrashPoint = step => { if (step == "counted") throw new CutOffException(); };
        Assert.Throws<CutOffException>(() => table.Append(name));
    }

    private int[] Indexed()
    {
        using var table = DbfTable.Open(_path);
        using var index = table.OpenProductionIndex()!;
        return [.. index["NAME"].Entries().Select(e => e.RecordNumber).Order()];
    }

    // ---- a batch begun on a table opened earlier ----------------------------------------------

    [Fact]
    public void A_deferred_batch_finishes_an_append_cut_off_since_its_table_was_opened()
    {
        CreateIndexed();
        using (var early = DbfTable.Open(_path, writable: true))
        {
            CutOffAppend("second", journal: true);
            early.DeferIndexWrites = true;
            using (early.LockTable())
                early.Append("third");
        }
        Assert.Equal([1, 2, 3], Indexed());
        Assert.False(DbfJournal.IsPending(_path));
    }

    [Fact]
    public void A_deferred_batch_finishes_a_key_change_on_a_record_added_since_its_table_was_opened()
    {
        CreateIndexed();
        using (var early = DbfTable.Open(_path, writable: true))
        {
            using (var other = DbfTable.Open(_path, writable: true))
            {
                other.Append("second");
                other.UseJournal = true;
                other.CrashPoint = step => { if (step == "record") throw new CutOffException(); };
                Assert.Throws<CutOffException>(() => other.Update(1, "changed"));
            }
            early.DeferIndexWrites = true;
            using (early.LockTable())
                early.Append("third");
        }
        Assert.Equal([1, 2, 3], Indexed()); // the old key is out, and only the new one is left
    }

    // ---- a lock held while the table opens ----------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_index_that_couldnt_be_checked_at_open_is_checked_by_the_first_write(bool deferred)
    {
        CreateIndexed();
        using var legacy = DbfTable.Open(_path, writable: true);
        CutOffAppend("second", journal: false);

        DbfTable late;
        using (legacy.LockRecord(0)) // someone has a record open in the legacy app
            late = DbfTable.Open(_path, writable: true);
        using (late)
        {
            late.DeferIndexWrites = deferred;
            using var batch = deferred ? late.LockTable() : null;
            for (var attempt = 0; attempt < 2; attempt++)
                Assert.Equal(DbfErrorCode.IndexDamaged, Assert.Throws<DbfException>(() => late.Append("third")).Code);
        }
        using var read = DbfTable.Open(_path);
        Assert.Equal(2, read.RecordCount);
    }

    [Fact]
    public void An_index_with_a_note_waiting_at_open_is_checked_once_the_note_is_finished()
    {
        CreateIndexed();
        using (var journaled = DbfTable.Open(_path, writable: true))
        {
            CutOffAppend("second", journal: false); // its key is missing, and no note says so
            journaled.UseJournal = true;
            journaled.CrashPoint = step => { if (step == "record") throw new CutOffException(); };
            Assert.Throws<CutOffException>(() => journaled.Update(0, "changed"));
        }
        using var late = DbfTable.Open(_path, writable: true);
        Assert.Equal(DbfErrorCode.IndexDamaged, Assert.Throws<DbfException>(() => late.Append("third")).Code);
        Assert.Equal(2, late.RecordCount);
    }

    [Fact]
    public void A_note_written_while_an_open_waits_for_its_lock_is_finished_by_the_first_write()
    {
        CreateIndexed();
        using var journaled = DbfTable.Open(_path, writable: true);
        journaled.UseJournal = true;
        journaled.CrashPoint = step => { if (step == "record") throw new CutOffException(); };
        DbfTable? late = null;
        var opening = new Thread(() => late = DbfTable.Open(_path, writable: true));
        using (journaled.LockRecord(0))
        {
            opening.Start();
            Thread.Sleep(500); // it has looked for a note, and waits for the table
            Assert.Throws<CutOffException>(() => journaled.Update(0, "changed"));
        }
        opening.Join();
        using (late)
            late!.Append("second");
        Assert.Equal([1, 2], Indexed());
    }

    [Fact]
    public void A_record_held_open_the_whole_time_doesnt_stop_writes_to_the_others()
    {
        CreateIndexed();
        using var legacy = DbfTable.Open(_path, writable: true);
        using (legacy.LockRecord(0))
        {
            using var late = DbfTable.Open(_path, writable: true);
            late.Append("second");
            late.Update(1, "changed");
        }
        Assert.Equal([1, 2], Indexed());
    }

    [Fact]
    public void A_legacy_write_in_progress_at_the_first_write_isnt_taken_for_damage()
    {
        CreateIndexed();
        using var legacy = DbfTable.Open(_path, writable: true);
        DbfTable late;
        using (legacy.LockRecord(0))
            late = DbfTable.Open(_path, writable: true);
        using (late)
        using (var mdx = MdxIndex.Open(new FileStream(Path.ChangeExtension(_path, ".MDX"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)))
        {
            var key = System.Text.Encoding.ASCII.GetBytes("changing");
            mdx["NAME"].Insert(key, 1); // the new key is in; the old one goes a moment later
            mdx.Commit();
            var finish = new Thread(() =>
            {
                Thread.Sleep(250);
                mdx["NAME"].Remove(key, 1);
                mdx.Commit();
            });
            finish.Start();
            late.Append("second");
            finish.Join();
        }
        Assert.Equal([1, 2], Indexed());
    }

    // ---- autoincrement ------------------------------------------------------------------------

    [Theory]
    [InlineData("counters")]
    [InlineData("new keys")]
    [InlineData("record")]
    public void A_number_given_by_hand_is_never_handed_out_again(string cutOffAt)
    {
        using (var table = DbfTable.Create(_path, DbfTableFormat.VisualFoxPro,
                   [DbfFieldDefinition.Integer("ID") with { AutoIncrement = true }, DbfFieldDefinition.Character("NAME", 8)]))
        {
            table.Append(null, "first");
            table.CrashPoint = step => { if (step == cutOffAt) throw new CutOffException(); };
            Assert.Throws<CutOffException>(() => table.Update(0, 2, "first"));
        }
        using var reopened = DbfTable.Open(_path, writable: true);
        reopened.Append(null, "second");
        var ids = reopened.ReadAll().Select(r => r["ID"]).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    // ---- memos --------------------------------------------------------------------------------

    [Fact]
    public void A_cut_memo_is_noticed_when_its_pointer_is_padded_with_NULs()
    {
        using (var table = DbfTable.Create(_path, DbfTableFormat.DbaseIII, [DbfFieldDefinition.Memo("NOTE")]))
            table.Append("original memo");
        using (var file = File.OpenWrite(_path))
        {
            file.Position = 32 + 32 + 1 + 1; // header, one field, its end mark, the delete flag
            while (file.Position < 32 + 32 + 1 + 1 + 9)
                file.WriteByte(0);
        }
        using (var memo = File.OpenWrite(Path.ChangeExtension(_path, ".dbt")))
            memo.SetLength(512 + 8);

        using var cut = DbfTable.Open(_path, writable: true);
        Assert.True(cut.MemoCutThrough);
        Assert.Equal(DbfErrorCode.MemoFileDamaged, Assert.Throws<DbfException>(() => cut.Append("another customer")).Code);
    }

    [Theory]
    [InlineData(60, false)]  // two 64-byte blocks: one past the limit
    [InlineData(40, true)]   // one block, which still fits
    public void A_memo_file_doesnt_grow_past_2_GB(int length, bool fits)
    {
        DbfTable.Create(_path, DbfTableFormat.VisualFoxPro, [DbfFieldDefinition.Memo("NOTE")]).Dispose();
        var fpt = Path.ChangeExtension(_path, ".fpt");
        var size = DbfMemoFile.MaxFileBytes + 1 - 64 * 2;
        using (var file = File.OpenWrite(fpt)) // sparse: it takes no room on disk
        {
            SparseFile.Mark(file);
            file.SetLength(size);
            file.Write([0x01, 0xFF, 0xFF, 0xFE]); // the next free block: the end of the file
        }

        using var table = DbfTable.Open(_path, writable: true);
        if (fits)
        {
            table.Append(new string('A', length));
            Assert.Equal(new string('A', length), table.Read(0)["NOTE"]);
        }
        else
        {
            Assert.Equal(DbfErrorCode.InvalidValue, Assert.Throws<DbfException>(() => table.Append(new string('A', length))).Code);
            Assert.Equal(0, table.RecordCount);
            Assert.Equal(size, new FileInfo(fpt).Length);
        }
    }

    [Fact]
    public void A_record_whose_memos_dont_all_fit_writes_none_of_them()
    {
        DbfTable.Create(_path, DbfTableFormat.VisualFoxPro, [DbfFieldDefinition.Memo("A"), DbfFieldDefinition.Memo("B")]).Dispose();
        var fpt = Path.ChangeExtension(_path, ".fpt");
        var size = DbfMemoFile.MaxFileBytes + 1 - 64 * 4; // room for three blocks; each memo takes two
        using (var file = File.OpenWrite(fpt))
        {
            SparseFile.Mark(file);
            file.SetLength(size);
            file.Write([0x01, 0xFF, 0xFF, 0xFC]);
        }
        using var table = DbfTable.Open(_path, writable: true);
        var memo = new string('A', 100);
        Assert.Equal(DbfErrorCode.InvalidValue, Assert.Throws<DbfException>(() => table.Append(memo, memo)).Code);
        Assert.Equal(size, new FileInfo(fpt).Length);
        table.Append(memo, null);
        Assert.Equal(memo, table.Read(0)["A"]);
    }

    [Fact]
    public void Empty_memos_need_no_room_in_a_full_memo_file()
    {
        DbfTable.Create(_path, DbfTableFormat.VisualFoxPro, [DbfFieldDefinition.Memo("A"), DbfFieldDefinition.Memo("B")]).Dispose();
        var fpt = Path.ChangeExtension(_path, ".fpt");
        using (var file = File.OpenWrite(fpt))
        {
            SparseFile.Mark(file);
            file.SetLength(DbfMemoFile.MaxFileBytes);
        }
        using var table = DbfTable.Open(_path, writable: true);
        table.Append(null, null);
        table.Update(0, null, null);
        Assert.Equal(1, table.RecordCount);
        Assert.Equal(DbfMemoFile.MaxFileBytes, new FileInfo(fpt).Length);
    }

    // ---- an index of the same name somewhere else ---------------------------------------------

    [Fact]
    public void An_index_of_the_same_name_in_another_folder_doesnt_stand_in_for_the_tables_own()
    {
        var cdx = CreateFoxProIndexed();
        var elsewhere = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir.FullName, "backup")).FullName, Path.GetFileName(cdx));
        File.Move(cdx, elsewhere);

        using var table = DbfTable.Open(_path, writable: true, exclusive: true, maintainFoxProIndexes: true);
        Assert.Equal(DbfErrorCode.IndexWouldGoStale, Assert.Throws<DbfException>(() => table.Append("B")).Code);
        table.MaintainIndex(elsewhere);
        Assert.Equal(DbfErrorCode.IndexWouldGoStale, Assert.Throws<DbfException>(() => table.Append("B")).Code);
        Assert.Equal(1, table.RecordCount);
    }

    [Fact]
    public void A_table_opened_from_a_stream_can_still_keep_an_index()
    {
        var (dbf, ndx) = CopyDbase3Indexed();
        using var table = DbfTable.Open(new FileStream(dbf, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite));
        table.MaintainIndex(ndx);
        Assert.True(table.MaintainsIndex);
    }

    [SymlinkFact]
    public void The_tables_own_index_is_known_through_a_link_to_its_folder()
    {
        var (dbf, ndx) = CopyDbase3Indexed();
        var link = Path.Combine(Path.GetTempPath(), "thunder-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateSymbolicLink(link, _dir.FullName);
        try
        {
            using var table = DbfTable.Open(Path.Combine(link, Path.GetFileName(dbf)), writable: true);
            var count = table.RecordCount;
            Assert.Equal(DbfErrorCode.IndexWouldGoStale, Assert.Throws<DbfException>(() => table.Append(table.Read(0).Values.ToArray())).Code);
            table.MaintainIndex(ndx);
            table.Append(table.Read(0).Values.ToArray());
            Assert.Equal(count + 1, table.RecordCount);
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    [SymlinkFact]
    public void An_index_already_kept_isnt_kept_again_when_its_folder_is_named_through_a_link()
    {
        var (dbf, ndx) = CopyDbase3Indexed();
        File.Move(dbf, Path.ChangeExtension(ndx, ".DBF")); // the .ndx now has the table's name, so opening keeps it
        dbf = Path.ChangeExtension(ndx, ".DBF");
        var link = Path.Combine(Path.GetTempPath(), "thunder-link-" + Guid.NewGuid().ToString("N"));
        Directory.CreateSymbolicLink(link, _dir.FullName);
        try
        {
            int count;
            using (var table = DbfTable.Open(Path.Combine(link, Path.GetFileName(dbf)), writable: true))
            {
                table.MaintainIndex(ndx);
                for (var i = 0; i < 40; i++)
                {
                    table.Update(i, table.Read(i + 40).Values.ToArray());
                    table.Append(table.Read(i).Values.ToArray());
                }
                count = table.RecordCount;
            }
            using var index = NdxIndex.Open(ndx);
            Assert.Equal(Enumerable.Range(1, count), index.Tags.Single().Entries().Select(e => e.RecordNumber).Order());
        }
        finally
        {
            Directory.Delete(link);
        }
    }

    // A dBASE III table with an .ndx of another name, which blocks writes until MaintainIndex names it.
    private (string Dbf, string Ndx) CopyDbase3Indexed()
    {
        foreach (var name in new[] { "BIG.DBF", "BIG2.NDX" })
            File.Copy(IndexTestSupport.Fixture(Path.Combine("retroinv", name)), Path.Combine(_dir.FullName, name));
        return (Path.Combine(_dir.FullName, "BIG.DBF"), Path.Combine(_dir.FullName, "BIG2.NDX"));
    }

    private string CreateFoxProIndexed()
    {
        using (var table = DbfTable.Create(_path, DbfTableFormat.VisualFoxPro, [DbfFieldDefinition.Character("NAME", 12)]))
            table.Append("A");
        using (var table = DbfTable.Open(_path, writable: true, exclusive: true, maintainFoxProIndexes: true))
            table.CreateIndexTag("BYNAME", "NAME");
        return Directory.GetFiles(_dir.FullName).Single(f => Path.GetExtension(f).Equals(".cdx", StringComparison.OrdinalIgnoreCase));
    }

    // ---- numbers ------------------------------------------------------------------------------

    [Theory]
    [InlineData("ID = @id", "9007199254740992")]
    [InlineData("@id = ID", "9007199254740992")]
    [InlineData("ID > @id", "9007199254740993")]
    [InlineData("ID <= @id", "9007199254740992")]
    [InlineData("ID <> @id", "9007199254740993")]
    public void A_double_matches_the_same_records_by_scan_and_by_seek(string where, string expected)
    {
        using (var table = DbfTable.Create(_path, [DbfFieldDefinition.Numeric("ID", 18)]))
        {
            table.Append(9007199254740992m);
            table.Append(9007199254740993m);
            table.CreateIndexTag("BYID", "ID");
        }
        foreach (var trustIndex in new[] { false, true })
            Assert.Equal([decimal.Parse(expected)], Query("SELECT ID FROM people WHERE " + where, 9007199254740992d, trustIndex));
    }

    [Theory]
    [InlineData(1.23d)]
    [InlineData(1.23f)]
    public void A_double_or_float_matches_the_number_it_prints_as(object value)
    {
        using (var table = DbfTable.Create(_path, [DbfFieldDefinition.Numeric("ID", 10, 2)]))
        {
            table.Append(1.23m);
            table.Append(1.24m);
            table.CreateIndexTag("BYID", "ID");
        }
        foreach (var trustIndex in new[] { false, true })
        {
            Assert.Equal([1.23m], Query("SELECT ID FROM people WHERE ID = @id", value, trustIndex));
            Assert.Empty(Query("SELECT ID FROM people WHERE ID = @id", 1E+300, trustIndex));
            Assert.Equal(2, Query("SELECT ID FROM people WHERE ID > @id", 1E-300, trustIndex).Count);
        }
    }

    [Theory]
    [InlineData('I', false)]
    [InlineData('Y', false)]
    [InlineData('N', false)]
    [InlineData('N', true)]
    public void A_float_changes_the_record_it_was_stored_in(char type, bool indexed)
    {
        var field = type switch { 'I' => DbfFieldDefinition.Integer("ID"), 'Y' => DbfFieldDefinition.Currency("ID"), _ => DbfFieldDefinition.Numeric("ID", 12) };
        using (var table = DbfTable.Create(_path, indexed ? DbfTableFormat.DbaseIV : DbfTableFormat.VisualFoxPro, [field]))
        {
            table.Append(123456790);
            if (indexed)
                table.CreateIndexTag("BYID", "ID");
        }
        using var connection = new DbfConnection($"Data Source={_dir.FullName};Read Only=false");
        connection.Open();
        foreach (var sql in new[] { "INSERT INTO people (ID) VALUES (@id)", "DELETE FROM people WHERE ID = @id" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.Add(new DbfParameter("@id", 123456792f)); // prints as 1.2345679E+08
            Assert.Equal(1, command.ExecuteNonQuery());
        }
        using var read = DbfTable.Open(_path);
        Assert.Equal([false, true], new[] { read.Read(0).IsDeleted, read.Read(1).IsDeleted });
        Assert.Empty(Query("SELECT ID FROM people WHERE ID = @id", 123456790.5d, trustIndex: true));
    }

    [Fact]
    public void A_large_whole_double_is_stored_found_and_deleted_as_the_number_it_is()
    {
        const double value = 1152921504606846976; // 2^60, which prints as 1152921504606847000
        using (var table = DbfTable.Create(_path, [DbfFieldDefinition.Numeric("ID", 19)]))
        {
            table.Append(1152921504606847000m);
            table.Append(value);
            table.CreateIndexTag("BYID", "ID");
        }
        foreach (var trustIndex in new[] { false, true })
            Assert.Equal([1152921504606846976m], Query("SELECT ID FROM people WHERE ID = @id", value, trustIndex));
    }

    [Fact]
    public void An_integer_column_refuses_a_float_with_a_fraction()
    {
        DbfTable.Create(_path, DbfTableFormat.VisualFoxPro, [DbfFieldDefinition.Integer("ID")]).Dispose();
        Assert.Throws<DbfException>(() => Query("INSERT INTO people (ID) VALUES (@id)", 1.5f, trustIndex: false));
    }

    [Fact]
    public void A_number_too_small_for_a_decimal_still_equals_itself()
    {
        using (var table = DbfTable.Create(_path, [DbfFieldDefinition.Numeric("ID", 10, 2)]))
            table.Append(1m);
        using (var file = File.OpenWrite(_path))
        {
            file.Position = 32 + 32 + 1 + 1;
            file.Write("   1.5E-28"u8);
        }
        Assert.Single(Query("SELECT ID FROM people WHERE ID = @id", 1.5E-28, trustIndex: true));
        Assert.Empty(Query("SELECT ID FROM people WHERE ID < @id", 1.5E-28, trustIndex: true));
    }

    private List<object> Query(string sql, object value, bool trustIndex)
    {
        using var connection = new DbfConnection($"Data Source={_dir.FullName};Read Only=false;Allow Unmaintained Indexes={!trustIndex}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.Add(new DbfParameter("@id", value));
        using var reader = command.ExecuteReader();
        var rows = new List<object>();
        while (reader.Read())
            rows.Add(reader.GetValue(0));
        return rows;
    }
}
