//      ______                    ______        ProjectThunder :: Thunder.Dbf.Sql
//     | .dbf |  <== changes ==> | SQL  |       Keeps a live DBF table and a SQL table in step,
//     |______|                  |______|       both ways, while the legacy app keeps running.
//          \                      /
//           '---- _thunder_sync -'             The sync table remembers each row's fingerprint
//                 recno | dbf | sql            on both sides at the last sync, so a sync moves
//                                              only what changed since, in either direction.
//
//   DBF changed only   -> copy to SQL          both changed  -> the conflict policy decides
//   SQL changed only   -> copy to DBF          new SQL row   -> appended to the DBF
//   SQL row removed    -> DBF delete mark      DBF record deleted -> _deleted set in SQL

using System.Data;
using System.Data.Common;

namespace Thunder.Dbf.Sql;

/// <summary>Which side wins when a row changed on both sides since the last sync.</summary>
public enum DbfConflictPolicy
{
    /// <summary>The legacy DBF is the system of record (the default).</summary>
    DbfWins,
    /// <summary>The SQL side is the system of record: its change is kept and copied to the DBF.</summary>
    SqlWins,
}

/// <summary>What one sync did.</summary>
public sealed record DbfSyncResult(int ToSql, int ToDbf, int AddedToDbf, int DeletedInDbf, IReadOnlyList<DbfSyncConflict> Conflicts)
{
    /// <summary>Every change the sync made, on both sides.</summary>
    public int Changes => ToSql + ToDbf + AddedToDbf + DeletedInDbf;
}

/// <summary>A row both sides changed; <see cref="Winner"/> says which change was kept.</summary>
public sealed record DbfSyncConflict(int RecordNumber, string Winner);

/// <summary>Two-way sync between one DBF table and its SQL mirror (as created by <see cref="DbfMigrator"/>).</summary>
public sealed class DbfBridge
{
    private readonly DbfTable _table;
    private readonly DbConnection _connection;
    private readonly SqlTable _sql;
    private readonly SyncMemory _memory;

    /// <summary>Pairs a DBF table with its SQL mirror.</summary>
    /// <param name="table">The DBF table, opened writable (so SQL-side changes can be applied).</param>
    /// <param name="connection">An open connection to the SQL database.</param>
    /// <param name="dialect">The SQL database's dialect, for quoting and types.</param>
    /// <param name="sqlTableName">The mirror table's name, as the migrator made it (its TablePrefix included).</param>
    public DbfBridge(DbfTable table, DbConnection connection, SqlDialect dialect, string sqlTableName)
    {
        _table = table;
        _connection = connection;
        _sql = new SqlTable(connection, dialect, sqlTableName, table);
        _memory = new SyncMemory(connection, dialect, sqlTableName);
    }

    /// <summary>Which side wins when a row changed on both sides since the last sync. The DBF wins by default.</summary>
    public DbfConflictPolicy ConflictPolicy { get; init; } = DbfConflictPolicy.DbfWins;

    /// <summary>
    /// Let a SQL mirror that has lost every row it mirrored mark those DBF records deleted. Off by default:
    /// such a mirror is more often a table that was recreated or restored without its data, so the sync is
    /// refused instead. Turn it on when the application really does empty the table.
    /// </summary>
    public bool AllowEmptyMirror { get; init; }

    /// <summary>
    /// Sync a table whose records look as if a PACK had moved them. Off by default: after a PACK, SQL rows
    /// would be paired with the wrong records, so the sync is refused. Turn it on for one sync when you know
    /// the table wasn't packed: the legacy app moved values from one record to another itself.
    /// </summary>
    public bool AllowMovedRecords { get; init; }

    /// <summary>
    /// Brings both sides up to date. Safe to call on a timer: when nothing changed, nothing is written.
    /// The first sync creates the mirror and sync tables if they don't exist yet.
    /// </summary>
    /// <remarks>
    /// <para>The SQL side is read and written inside serializable transactions, so a SQL change made while
    /// a sync runs either waits or is seen. Every write to the DBF is noted in the sync table first, so a
    /// sync cut off partway knows its own writes the next time: it doesn't add a row twice or take its own
    /// change for one the legacy app made. A DBF record is locked and read again before it's written, so an
    /// edit the legacy app makes meanwhile counts as a change like any other.</para>
    /// <para>Rows are paired by record number, and a PACK changes those. A table with fewer records than the
    /// last sync saw, or whose records look moved, is refused. A PACK can't always be told from edits (when
    /// the last records were deleted, packed away and replaced by new ones, say), so don't pack a bridged
    /// table without rebuilding its mirror.</para>
    /// </remarks>
    public DbfSyncResult Sync()
    {
        // A pass that finished an earlier sync's writes, or met a row that changed under it, is followed by
        // another that starts from what's there now. On a busy table the rest waits for the next sync.
        var run = new Run();
        for (var pass = 0; pass < 5 && Pass(run); pass++)
        {
        }
        return new DbfSyncResult(run.ToSql, run.ToDbf, run.Added, run.Deleted, run.Conflicts);
    }

    private sealed class Run
    {
        public int ToSql, ToDbf, Added, Deleted;
        public readonly List<DbfSyncConflict> Conflicts = [];
    }

    // A write the DBF is about to get. Before and RowPrint are the record and the SQL row it was decided on
    // (null for a new record, and for a SQL row that's gone).
    private sealed record Planned(SyncMemory.Note Note, string? Before, string? RowPrint, bool Conflict);

    // True when another pass is needed.
    private bool Pass(Run run)
    {
        EnsureTables();
        var planned = new List<Planned>();
        using (var transaction = _connection.BeginTransaction(IsolationLevel.Serializable))
        {
            var (memory, notes) = _memory.Read(transaction);
            var sqlRows = _sql.ReadAll(transaction);
            // Only now: another bridge that was writing the DBF has finished, so its records are counted too.
            _table.Refresh();

            var byRecno = sqlRows.Where(r => r.Recno is not null).ToDictionary(r => r.Recno!.Value);
            RefuseShrunk(memory, byRecno);
            var prints = memory.Count == 0 ? null : CurrentPrints(_sql.Fingerprint);
            if (!AllowMovedRecords)
                RefuseMoved(memory, byRecno, prints, notes);
            RefuseEmptied(memory, byRecno, prints);

            if (notes.Count > 0)
            {
                // Committed before anything else is written: these notes are what tells the bridge's own
                // writes from the legacy app's, and the next write to the same record would spoil that.
                FinishCutOffWrites(notes, sqlRows, memory, byRecno, run, transaction);
                transaction.Commit();
                return true;
            }

            foreach (var record in prints is null ? _table.ReadAll() : ChangedRecords(prints, memory, byRecno))
            {
                memory.TryGetValue(record.RecordNumber, out var last);
                byRecno.TryGetValue(record.RecordNumber, out var sqlRow);
                if (Reconcile(record, last, sqlRow, run, transaction) is { } write)
                    planned.Add(write);
            }

            // Rows added on the SQL side become new records. The number is the lowest each can get.
            var next = Math.Max(_table.RecordCount, prints?.Length ?? 0) + 1;
            foreach (var row in sqlRows.Where(r => r.Recno is null))
                planned.Add(new Planned(_memory.NoteAppend(next++, row.Id, AppendPrint(row)), null, RowPrint(row), false));

            foreach (var write in planned)
                _memory.Keep(write.Note, transaction);
            transaction.Commit();
        }
        return planned.Count > 0 && WriteToDbf(planned, run);
    }

    // SQL can't hold every value exactly, so a row is always judged by what SQL can.
    private string RowPrint(SqlRow row) => _sql.SqlFingerprint(row.Deleted, row.Values);

    // ---- one record -------------------------------------------------------------------------

    private enum Step { Nothing, Remember, InsertInSql, UpdateSql, DeleteInDbf, UpdateDbf }

    private Step Decide(DbfRecord record, object?[] values, SyncMemory.Prints? last, SqlRow? sqlRow, out bool conflict)
    {
        conflict = false;
        var dbfMoved = last is null || last.Dbf != _sql.Fingerprint(record.IsDeleted, values);
        var dbfWins = ConflictPolicy == DbfConflictPolicy.DbfWins;

        if (sqlRow is null)
        {
            if (last is null)
                return Step.InsertInSql; // new in the DBF
            if (last.Sql == Missing && !dbfMoved)
                return Step.Nothing; // removed in SQL earlier and already marked deleted here

            // The SQL row is gone. If the DBF record also changed since (edited, or recalled after
            // the delete), that's a conflict like any other, and the policy decides.
            conflict = dbfMoved;
            return dbfMoved && dbfWins ? Step.InsertInSql : Step.DeleteInDbf;
        }

        var sqlPrint = RowPrint(sqlRow);
        var sqlMoved = last is null || last.Sql != sqlPrint;
        if (!dbfMoved && !sqlMoved)
            return Step.Nothing; // they may differ, but neither moved since the last sync: nothing to carry
        if (_sql.SqlFingerprint(record.IsDeleted, values) == sqlPrint)
            return Step.Remember;

        conflict = dbfMoved && sqlMoved;
        return dbfMoved && (!sqlMoved || dbfWins) ? Step.UpdateSql : Step.UpdateDbf;
    }

    // Does what SQL needs, and returns what the DBF needs, to be written once it's noted.
    private Planned? Reconcile(DbfRecord record, SyncMemory.Prints? last, SqlRow? sqlRow, Run run, DbTransaction transaction)
    {
        var recno = record.RecordNumber;
        var values = _sql.ValuesOf(record, _table);
        var step = Decide(record, values, last, sqlRow, out var conflict);
        var before = _sql.Fingerprint(record.IsDeleted, values);

        if (step == Step.UpdateDbf)
        {
            var after = AfterUpdate(record, values, sqlRow!);
            if (after != before)
                return new Planned(_memory.NoteWrite(recno, record.IsDeleted != sqlRow!.Deleted, after), before, RowPrint(sqlRow!), conflict);
        }
        else if (step == Step.DeleteInDbf && !record.IsDeleted)
        {
            return new Planned(_memory.NoteWrite(recno, false, _sql.Fingerprint(true, values)), before, null, conflict);
        }

        if (conflict)
            run.Conflicts.Add(new DbfSyncConflict(recno, step is Step.InsertInSql or Step.UpdateSql ? "DBF" : "SQL"));
        switch (step)
        {
            case Step.Nothing:
                return null;
            case Step.DeleteInDbf: // it already is
                _memory.Remember(recno, before, Missing, transaction);
                return null;
            case Step.InsertInSql:
                _sql.Insert(recno, record.IsDeleted, values, transaction);
                run.ToSql++;
                break;
            case Step.UpdateSql:
                _sql.UpdateByRecno(recno, record.IsDeleted, values, transaction);
                run.ToSql++;
                break;
            case Step.UpdateDbf: // the DBF stores the SQL value as what it already holds (5.121 in two decimals)
                _sql.UpdateByRecno(recno, record.IsDeleted, values, transaction);
                run.ToDbf++;
                break;
        }
        RememberInStep(recno, record.IsDeleted, values, transaction);
        return null;
    }

    private void RememberInStep(int recno, bool deleted, object?[] values, DbTransaction transaction) =>
        _memory.Remember(recno, _sql.Fingerprint(deleted, values), _sql.SqlFingerprint(deleted, values), transaction);

    // The fields a SQL row would change in a record. A value SQL can't hold exactly, and nobody changed, isn't
    // one of them, and neither is an autoincrement number SQL hasn't learned yet.
    private IEnumerable<int> Changes(object?[] dbfValues, SqlRow row) =>
        Enumerable.Range(0, _sql.Fields.Count).Where(i => !_sql.SameInSql(_sql.Fields[i], dbfValues[i], row.Values[i])
            && !(row.Values[i] is null && _sql.Fields[i].IsAutoIncrement));

    private string AfterUpdate(DbfRecord record, object?[] dbfValues, SqlRow row)
    {
        var after = (object?[])dbfValues.Clone();
        var changes = Changes(dbfValues, row).ToList();
        var given = new object?[_table.Fields.Count];
        foreach (var i in changes)
            given[SqlTable.IndexIn(_table, _sql.Fields[i])] = row.Values[i];
        var stored = _table.AsStored(given);
        foreach (var i in changes)
            after[i] = stored[SqlTable.IndexIn(_table, _sql.Fields[i])];
        return _sql.Fingerprint(row.Deleted, after);
    }

    private string[] CurrentPrints(Func<bool, IReadOnlyList<object?>, string> print)
    {
        var prints = new List<string>(_table.RecordCount);
        foreach (var record in _table.ReadAll())
            prints.Add(print(record.IsDeleted, _sql.ValuesOf(record, _table)));
        return [.. prints];
    }

    // The records with something to look at: changed on either side since the last sync.
    private IEnumerable<DbfRecord> ChangedRecords(string[] prints, Dictionary<int, SyncMemory.Prints> memory, Dictionary<int, SqlRow> byRecno)
    {
        for (var index = 0; index < prints.Length; index++)
        {
            if (memory.TryGetValue(index + 1, out var last) && last.Dbf == prints[index]
                && last.Sql == (byRecno.TryGetValue(index + 1, out var row) ? RowPrint(row) : Missing))
                continue;
            yield return _table.Read(index);
        }
    }

    // ---- writing to the DBF -----------------------------------------------------------------

    // Makes the writes that were noted. Each note is taken back inside this transaction, so if that fails
    // the notes are there again for the next sync to check. True when a row changed since the write was
    // planned, so it was left for another pass.
    private bool WriteToDbf(List<Planned> planned, Run run)
    {
        var again = false;
        using var transaction = _connection.BeginTransaction(IsolationLevel.Serializable);
        for (var i = 0; i < planned.Count; i++)
        {
            var write = planned[i];
            var note = write.Note;
            if (!_memory.Take(note, transaction))
            {
                again = true; // another bridge on this table got here first
                continue;
            }
            var row = note.RowId is { } id ? _sql.ReadById(id, transaction) : _sql.ReadByRecno(note.Recno, transaction);
            if ((row is null ? null : RowPrint(row)) != write.RowPrint || (note.RowId is not null && row!.Recno is not null))
            {
                again = true;
                continue;
            }

            DbfRecord? written;
            try
            {
                written = note.RowId is null ? Change(write, row) : Append(row!);
            }
            catch (Exception)
            {
                // The DBF refused it (a lock, a duplicate key) or failed partway. Keep what's done so far,
                // and the notes of writes that may have happened; the rest never did, and a note left for
                // one of those could later claim a record the legacy app adds.
                // A new record can be below its own number when a row before it was left out, so its note
                // goes back with the first number of them all.
                var first = note.RowId is null ? note : note with { Recno = planned.First(p => p.Note.RowId is not null).Note.Recno };
                if (MayHaveHappened(first))
                    _memory.Keep(first, transaction);
                foreach (var later in planned.Skip(i + 1))
                    _memory.Take(later.Note, transaction);
                transaction.Commit();
                throw;
            }
            if (written is null)
            {
                again = true;
                continue;
            }

            // The DBF holds what it can store (text padded or trimmed, numbers rounded to the field's
            // decimals, blanks for SQL NULLs). Copy that back, so both sides agree and the next sync sees
            // nothing to do.
            var recno = written.RecordNumber;
            var values = _sql.ValuesOf(written, _table);
            if (write.Conflict)
                run.Conflicts.Add(new DbfSyncConflict(recno, "SQL"));
            if (row is null)
            {
                _memory.Remember(recno, _sql.Fingerprint(written.IsDeleted, values), Missing, transaction);
                run.Deleted++;
                continue;
            }
            if (note.RowId is null)
                run.ToDbf++;
            else
            {
                _sql.SetRecno(row.Id, recno, transaction);
                run.Added++;
            }
            _sql.UpdateByRecno(recno, written.IsDeleted, values, transaction);
            RememberInStep(recno, written.IsDeleted, values, transaction);
        }
        transaction.Commit();
        return again;
    }

    // The record is locked and read again first: the legacy app may have changed it since, or be changing
    // it now. Null when it did, so what to do is decided again.
    private DbfRecord? Change(Planned write, SqlRow? row)
    {
        var index = write.Note.Recno - 1;
        using var held = _table.LockRecord(index);
        var record = _table.Read(index);
        var values = _sql.ValuesOf(record, _table);
        if (_sql.Fingerprint(record.IsDeleted, values) != write.Before)
            return null;

        if (row is not null)
        {
            var changes = Changes(values, row).ToDictionary(i => _sql.Fields[i].Name, i => row.Values[i], StringComparer.OrdinalIgnoreCase);
            if (changes.Count > 0)
                _table.UpdateFields(index, changes);
        }
        var deleted = row is null || row.Deleted;
        if (deleted && !record.IsDeleted)
            _table.Delete(index);
        else if (!deleted && record.IsDeleted)
            _table.Recall(index);
        return _table.Read(index);
    }

    private DbfRecord Append(SqlRow row)
    {
        var index = _table.Append(ValuesForDbf(row));
        if (row.Deleted)
            _table.Delete(index);
        return _table.Read(index);
    }

    // SQL columns map onto DBF fields; fields that aren't mirrored (the hidden _NullFlags) start empty.
    private object?[] ValuesForDbf(SqlRow row)
    {
        var values = new object?[_table.Fields.Count];
        for (var i = 0; i < _sql.Fields.Count; i++)
            values[SqlTable.IndexIn(_table, _sql.Fields[i])] = row.Values[i];
        return values;
    }

    private bool MayHaveHappened(SyncMemory.Note note)
    {
        if (note.RowId is null)
            return true; // kept for a change that never happened, the note does no harm: see FinishCutOffWrites
        try
        {
            _table.Refresh();
            for (var index = note.Recno - 1; index < _table.RecordCount; index++)
            {
                if (AppendPrint(_table.Read(index)) == note.Print)
                    return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is DbfException or IOException or UnauthorizedAccessException)
        {
            return true; // can't tell now; the next sync can
        }
    }

    // What a SQL row will look like as a DBF record. The delete mark is set after the append and an
    // autoincrement number picked during it, so neither can be part of it.
    private string AppendPrint(SqlRow row)
    {
        var stored = _table.AsStored(ValuesForDbf(row));
        return AppendPrint(_sql.Fields.Select(f => stored[SqlTable.IndexIn(_table, f)]));
    }

    private string AppendPrint(DbfRecord record) => AppendPrint(_sql.ValuesOf(record, _table));

    private string AppendPrint(IEnumerable<object?> stored) =>
        _sql.Fingerprint(false, stored.Select((v, i) => _sql.Fields[i].IsAutoIncrement ? null : v).ToArray());

    // ---- after a sync that was cut off --------------------------------------------------------

    // A note still here belongs to a sync that was cut off: its write may or may not have reached the DBF.
    // This only works out which, and remembers it; the pass after this one carries over what's left.
    private void FinishCutOffWrites(List<SyncMemory.Note> notes, List<SqlRow> sqlRows, Dictionary<int, SyncMemory.Prints> memory,
        Dictionary<int, SqlRow> byRecno, Run run, DbTransaction transaction)
    {
        foreach (var note in notes)
            _memory.Take(note, transaction);

        foreach (var note in notes.Where(n => n.RowId is null && n.Recno <= _table.RecordCount))
        {
            // The record looks as the bridge was going to leave it (or its fields do, and the delete mark was
            // to follow), so this is the bridge's write and not an edit in the legacy app.
            var record = _table.Read(note.Recno - 1);
            if (IsAsNoted(record, note))
                _memory.Remember(note.Recno, _sql.Fingerprint(record.IsDeleted, _sql.ValuesOf(record, _table)), Edited, transaction);
        }

        // An appended row is the first record that looks like it and isn't paired yet, from the first number
        // noted on: it can land below its own when a row before it was left out. Only a noted row is looked
        // for; a record that merely has the same values as a new SQL row is one of its own (two sales of the
        // same amount are two sales).
        var appends = notes.Where(n => n.RowId is not null).ToList();
        if (appends.Count == 0)
            return;
        var unpaired = new Dictionary<string, Queue<DbfRecord>>();
        for (var index = appends[0].Recno - 1; index < _table.RecordCount; index++)
        {
            if (memory.ContainsKey(index + 1) || byRecno.ContainsKey(index + 1))
                continue;
            var record = _table.Read(index);
            var print = AppendPrint(record);
            if (!unpaired.TryGetValue(print, out var alike))
                unpaired[print] = alike = [];
            alike.Enqueue(record);
        }
        var waiting = sqlRows.Where(r => r.Recno is null).ToDictionary(r => r.Id);
        foreach (var note in appends)
        {
            if (!unpaired.TryGetValue(note.Print, out var alike) || !alike.TryDequeue(out var record))
                continue; // it never got there: its row, if it's still in SQL, is new again in the next pass
            if (waiting.TryGetValue(note.RowId!.Value, out var row))
            {
                Link(record, row, note, transaction);
                run.Added++;
            }
            else
            {
                // Deleted in SQL since: remembered as if it had been mirrored, so the delete is carried over.
                _memory.Remember(record.RecordNumber, _sql.Fingerprint(record.IsDeleted, _sql.ValuesOf(record, _table)), Edited, transaction);
            }
        }
    }

    private bool IsAsNoted(DbfRecord record, SyncMemory.Note change)
    {
        var values = _sql.ValuesOf(record, _table);
        return _sql.Fingerprint(record.IsDeleted, values) == change.Print
            || (change.ChangesFlag && _sql.Fingerprint(!record.IsDeleted, values) == change.Print);
    }

    // Pairs an appended record with the SQL row it came from. If that was edited since, or the delete mark
    // differs, what's remembered differs from that side, so the next pass carries it over as an edit.
    private void Link(DbfRecord record, SqlRow row, SyncMemory.Note note, DbTransaction transaction)
    {
        var recno = record.RecordNumber;
        var values = _sql.ValuesOf(record, _table);
        _sql.SetRecno(row.Id, recno, transaction);
        var asAppended = SameAsNoted(row, note);
        if (asAppended && record.IsDeleted == row.Deleted)
        {
            _sql.UpdateByRecno(recno, record.IsDeleted, values, transaction);
            RememberInStep(recno, record.IsDeleted, values, transaction);
            return;
        }
        _memory.Remember(recno,
            row.Deleted || !record.IsDeleted ? _sql.Fingerprint(record.IsDeleted, values) : Edited,
            asAppended && !row.Deleted ? RowPrint(row) : Edited, transaction);
    }

    private bool SameAsNoted(SqlRow row, SyncMemory.Note note)
    {
        try
        {
            return AppendPrint(row) == note.Print;
        }
        catch (Exception ex) when (ex is ArgumentException or OverflowException or DbfException)
        {
            return false; // edited to something the DBF can't hold, which the next pass reports
        }
    }

    // ---- what stops a sync ------------------------------------------------------------------

    private const string RebuildMirror = "Run the migrator with ReplaceExisting to rebuild the SQL mirror from the DBF. SQL changes not synced yet are lost, so copy them out first.";

    private void EnsureTables()
    {
        var remembers = _memory.Exists();
        if (!remembers)
            _memory.Create();
        if (_sql.Exists())
            return;

        // A new, empty mirror next to an old memory would read as every row deleted in SQL.
        if (remembers && !_memory.IsEmpty())
            throw new DbfException(DbfErrorCode.TableNotFound,
                $"The SQL mirror '{_sql.Name}' is gone, but {SyncMemory.TableName} still remembers its rows. Syncing now would mark the DBF's records deleted.",
                $"Run the migrator to build it again from the DBF. Don't restore it from a backup on its own: next to a newer {SyncMemory.TableName}, its old rows would be copied over the DBF.");
        _sql.Create();
    }

    // Rows the application has added since don't count: they say nothing about the ones that are gone.
    private void RefuseEmptied(Dictionary<int, SyncMemory.Prints> memory, Dictionary<int, SqlRow> byRecno, string[]? prints)
    {
        if (AllowEmptyMirror || byRecno.Count > 0 || prints is null)
            return;
        var lost = memory.Count(m => m.Value.Sql != Missing && !_table.Read(m.Key - 1).IsDeleted);
        if (lost > 0)
            throw new DbfException(DbfErrorCode.IncompleteTransaction,
                $"The SQL mirror '{_sql.Name}' has none of the rows it mirrored left. Syncing now would mark all {lost} of their records deleted in the DBF.",
                "If the mirror was recreated or restored empty, run the migrator with ReplaceExisting to fill it again (copy out rows added to it since first). If the rows really were deleted in SQL, set AllowEmptyMirror.");
    }

    // PACK removes deleted records and renumbers the rest, which would pair every SQL row with the
    // wrong record. A record number the bridge remembers that's now past the end is the plain tell.
    private void RefuseShrunk(Dictionary<int, SyncMemory.Prints> memory, Dictionary<int, SqlRow> byRecno)
    {
        var count = _table.RecordCount;
        var highest = Math.Max(memory.Count == 0 ? 0 : memory.Keys.Max(), byRecno.Count == 0 ? 0 : byRecno.Keys.Max());
        if (highest > count)
            throw new DbfException(DbfErrorCode.IncompleteTransaction,
                $"The DBF table has {count} records, but the bridge last synced record {highest}. It looks packed or truncated, so record numbers no longer match.",
                RebuildMirror);
    }

    // Records appended after a PACK bring the count back up, but the PACK moved every record after the first
    // one it removed to a lower number, and kept their order. So, going back from the end to the last record
    // that's still where it was: a record that holds what a later one held has moved, unless others went up
    // or changed places, which a PACK can't do and edits can. Contents several records had say nothing.
    private void RefuseMoved(Dictionary<int, SyncMemory.Prints> memory, Dictionary<int, SqlRow> byRecno, string[]? prints,
        List<SyncMemory.Note> notes)
    {
        // Before the first sync of a migrated table, the mirror itself is what the records were.
        Dictionary<int, string> then;
        Func<bool, IReadOnlyList<object?>, string> print = _sql.Fingerprint;
        if (prints is not null)
            then = memory.ToDictionary(m => m.Key, m => m.Value.Dbf);
        else if (byRecno.Count > 0)
        {
            then = byRecno.ToDictionary(r => r.Key, r => RowPrint(r.Value));
            print = _sql.SqlFingerprint;
            prints = CurrentPrints(print);
        }
        else
            return;
        if (then.All(t => prints[t.Key - 1] == t.Value))
            return;

        var where = new Dictionary<string, int>();
        foreach (var (recno, was) in then)
        {
            if (!where.TryAdd(was, recno))
                where[was] = 0; // held by several records
        }

        // Records that look as a sync that was cut off was going to leave them: the bridge may have written
        // them. One that holds what a later record held says nothing, as long as the bridge was changing that
        // later record too. If it wasn't, something else took the values from there.
        var own = notes.Where(n => n.RowId is null && n.Recno <= prints.Length && IsAsNoted(_table.Read(n.Recno - 1), n))
            .Select(n => n.Recno).ToHashSet();

        (int To, int From)? moved = null;
        var above = int.MaxValue; // where the last moved record seen, with a higher number, came from
        for (var recno = prints.Length; recno > 0; recno--)
        {
            var known = then.TryGetValue(recno, out var held);
            if (known && where[held!] == recno && (prints[recno - 1] == held || OnlyMarkChanged(recno, held!, print)))
                break; // still where it was, so nothing before it was removed
            var from = where.GetValueOrDefault(prints[recno - 1]);
            if (own.Contains(recno) && (from <= recno || from >= above || own.Contains(from)))
                continue;
            if (!known || from == 0 || prints[from - 1] == then[from])
                continue; // new, or a copy of a record that's still there
            if (from < recno || from >= above)
                return; // went up, or changed places: edits
            above = from;
            moved ??= (recno, from);
        }
        if (moved is var (to, origin))
            throw new DbfException(DbfErrorCode.IncompleteTransaction,
                $"Record {to} of the DBF table holds what record {origin} held at the last sync. The table looks packed, so record numbers no longer match.",
                RebuildMirror + " If you know the table wasn't packed, set AllowMovedRecords for one sync.");
    }

    private bool OnlyMarkChanged(int recno, string held, Func<bool, IReadOnlyList<object?>, string> print)
    {
        var record = _table.Read(recno - 1);
        return print(!record.IsDeleted, _sql.ValuesOf(record, _table)) == held;
    }

    // ---- the sync table's marks ---------------------------------------------------------------

    private const string Missing = "missing"; // the SQL row was deleted, and the DBF record marked deleted for it
    private const string Edited = "edited";   // this side changed since the two were last in step: equal to no fingerprint
}
