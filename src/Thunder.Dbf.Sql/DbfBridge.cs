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
    /// <param name="sqlTableName">The mirror table's name; defaults to the DBF table's name.</param>
    public DbfBridge(DbfTable table, DbConnection connection, SqlDialect dialect, string sqlTableName)
    {
        _table = table;
        _connection = connection;
        _sql = new SqlTable(connection, dialect, sqlTableName, table.Fields);
        _memory = new SyncMemory(connection, dialect, sqlTableName);
    }

    /// <summary>Which side wins when a row changed on both sides since the last sync. The DBF wins by default.</summary>
    public DbfConflictPolicy ConflictPolicy { get; init; } = DbfConflictPolicy.DbfWins;

    /// <summary>
    /// Let a SQL mirror with no rows left mark every DBF record deleted. Off by default: an empty mirror is
    /// more often a table that was recreated or restored without its data, so the sync is refused instead.
    /// Turn it on when the application really does empty the table.
    /// </summary>
    public bool AllowEmptyMirror { get; init; }

    /// <summary>
    /// Brings both sides up to date. Safe to call on a timer: when nothing changed, nothing is written.
    /// The first sync creates the mirror and sync tables if they don't exist yet.
    /// </summary>
    /// <remarks>
    /// <para>The SQL side is read and written inside serializable transactions, so a SQL change made while
    /// a sync runs either waits or is seen. A DBF record is locked and read again before a SQL change is
    /// written to it, so an edit the legacy app makes meanwhile counts as a change like any other. New SQL
    /// rows are noted in the sync table before they're appended to the DBF, so a sync cut off partway
    /// finishes them the next time instead of adding them twice.</para>
    /// <para>Rows are paired by record number, and a PACK changes those. A table with fewer records than the
    /// last sync saw, or whose records have moved, is refused. A PACK can't always be told from edits (when
    /// the last records were deleted, packed away and replaced by new ones, say), so don't pack a bridged
    /// table without rebuilding its mirror.</para>
    /// </remarks>
    public DbfSyncResult Sync()
    {
        EnsureTables();
        _table.Refresh();

        var run = new Run();
        List<(SyncMemory.AppendNote Note, string RowPrint)> appends;
        using (var transaction = _connection.BeginTransaction(IsolationLevel.Serializable))
        {
            var (memory, notes) = _memory.Read(transaction);
            var sqlRows = _sql.ReadAll(transaction);
            var byRecno = sqlRows.Where(r => r.Recno is not null).ToDictionary(r => r.Recno!.Value);
            RefuseShrunk(memory, byRecno);

            // The first sync has nothing to compare with, so it reads the table once, below.
            var prints = memory.Count == 0 ? null : CurrentPrints();
            if (prints is not null)
            {
                RefuseRenumbered(memory, prints);
                RefuseEmptied(memory, sqlRows, prints);
            }

            FinishCutOffAppends(notes, sqlRows, memory, byRecno, run, transaction);

            // Worked out before anything is written, so a value the DBF can't hold stops the sync here.
            var newRows = sqlRows.Where(r => r.Recno is null).Select(r => (Row: r, Print: AppendPrint(r))).ToList();

            foreach (var record in prints is null ? _table.ReadAll() : ChangedRecords(prints, memory, byRecno))
            {
                memory.TryGetValue(record.RecordNumber, out var last);
                byRecno.TryGetValue(record.RecordNumber, out var sqlRow);
                Reconcile(record, last, sqlRow, run, transaction);
            }

            // Rows added on the SQL side become new records. Each is noted first, and the note committed,
            // because the append can't be undone if the SQL transaction that records it fails.
            var next = _table.RecordCount + 1;
            appends = newRows.Select(n => (_memory.NoteAppend(next++, n.Row.Id, n.Print, transaction), RowPrint(n.Row))).ToList();
            transaction.Commit();
        }

        if (appends.Count > 0)
            AppendNewRows(appends, run);
        return new DbfSyncResult(run.ToSql, run.ToDbf, run.Added, run.Deleted, run.Conflicts);
    }

    private sealed class Run
    {
        public int ToSql, ToDbf, Added, Deleted;
        public readonly List<DbfSyncConflict> Conflicts = [];
    }

    private string RowPrint(SqlRow row) => _sql.Fingerprint(row.Deleted, row.Values);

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

    private void Reconcile(DbfRecord record, SyncMemory.Prints? last, SqlRow? sqlRow, Run run, DbTransaction transaction)
    {
        var recno = record.RecordNumber;
        var values = _sql.ValuesOf(record, _table);
        var step = Decide(record, values, last, sqlRow, out var conflict);

        if (step is Step.DeleteInDbf or Step.UpdateDbf)
        {
            // The legacy app may have changed the record since it was read, or be changing it now. Decide
            // again with the record locked, and keep the lock until the change is in.
            using var held = _table.LockRecord(record.Index);
            record = _table.Read(record.Index);
            values = _sql.ValuesOf(record, _table);
            step = Decide(record, values, last, sqlRow, out conflict);
            if (step == Step.UpdateDbf)
            {
                ApplyToDbf(record, values, sqlRow!);
                record = _table.Read(record.Index);
                values = _sql.ValuesOf(record, _table);
            }
            else if (step == Step.DeleteInDbf && !record.IsDeleted)
            {
                _table.Delete(record.Index);
                run.Deleted++;
            }
        }

        if (conflict)
            run.Conflicts.Add(new DbfSyncConflict(recno, step is Step.InsertInSql or Step.UpdateSql ? "DBF" : "SQL"));

        switch (step)
        {
            case Step.Nothing:
                return;
            case Step.DeleteInDbf:
                _memory.Remember(recno, _sql.Fingerprint(true, values), Missing, transaction);
                return;
            case Step.InsertInSql:
                _sql.Insert(recno, record.IsDeleted, values, transaction);
                run.ToSql++;
                break;
            case Step.UpdateSql:
                _sql.UpdateByRecno(recno, record.IsDeleted, values, transaction);
                run.ToSql++;
                break;
            case Step.UpdateDbf:
                // The DBF holds what it can store (text padded or trimmed, numbers rounded to the field's
                // decimals, blanks for SQL NULLs). Copy that back so both sides agree and the next sync
                // sees nothing to do.
                _sql.UpdateByRecno(recno, record.IsDeleted, values, transaction);
                run.ToDbf++;
                break;
        }
        RememberInStep(recno, record.IsDeleted, values, transaction);
    }

    private void RememberInStep(int recno, bool deleted, object?[] values, DbTransaction transaction) =>
        _memory.Remember(recno, _sql.Fingerprint(deleted, values), _sql.SqlFingerprint(deleted, values), transaction);

    // Only the fields that differ are written, so one SQL can't hold exactly, and nobody changed, keeps its
    // value. The caller holds the record's lock.
    private void ApplyToDbf(DbfRecord record, object?[] dbfValues, SqlRow row)
    {
        var changes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _sql.Fields.Count; i++)
        {
            if (!SqlTable.SameInSql(_sql.Fields[i], dbfValues[i], row.Values[i]))
                changes[_sql.Fields[i].Name] = row.Values[i];
        }
        if (changes.Count > 0)
            _table.UpdateFields(record.Index, changes);
        if (row.Deleted && !record.IsDeleted)
            _table.Delete(record.Index);
        else if (!row.Deleted && record.IsDeleted)
            _table.Recall(record.Index);
    }

    private string[] CurrentPrints()
    {
        var prints = new List<string>(_table.RecordCount);
        foreach (var record in _table.ReadAll())
            prints.Add(_sql.Fingerprint(record.IsDeleted, _sql.ValuesOf(record, _table)));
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

    // ---- rows added in SQL ------------------------------------------------------------------

    // What a SQL row will look like as a DBF record. The delete mark is set after the append and an
    // autoincrement number picked during it, so neither can be part of it.
    private string AppendPrint(SqlRow row)
    {
        var values = new object?[_table.Fields.Count];
        for (var i = 0; i < _sql.Fields.Count; i++)
            values[SqlTable.IndexIn(_table, _sql.Fields[i])] = row.Values[i];
        var stored = _table.AsStored(values);
        return AppendPrint(_sql.Fields.Select(f => stored[SqlTable.IndexIn(_table, f)]));
    }

    private string AppendPrint(DbfRecord record) => AppendPrint(_sql.ValuesOf(record, _table));

    private string AppendPrint(IEnumerable<object?> stored) =>
        _sql.Fingerprint(false, stored.Select((v, i) => _sql.Fields[i].IsAutoIncrement ? null : v).ToArray());

    private void AppendNewRows(List<(SyncMemory.AppendNote Note, string RowPrint)> appends, Run run)
    {
        using var transaction = _connection.BeginTransaction(IsolationLevel.Serializable);
        foreach (var (note, rowPrint) in appends)
        {
            // Taken inside the transaction: if it fails, the note is back for the next sync to finish.
            if (!_memory.TakeNote(note, transaction))
                continue; // another bridge on the same table got here first
            if (_sql.ReadById(note.RowId, transaction) is not { Recno: null } row || RowPrint(row) != rowPrint)
                continue; // changed or removed a moment ago: the next sync takes it as it is by then

            var values = new object?[_table.Fields.Count]; // a field that isn't mirrored (the hidden _NullFlags) starts empty
            for (var i = 0; i < _sql.Fields.Count; i++)
                values[SqlTable.IndexIn(_table, _sql.Fields[i])] = row.Values[i];
            var index = _table.Append(values);
            if (row.Deleted)
                _table.Delete(index);
            Link(_table.Read(index), row, note, transaction);
            run.Added++;
        }
        transaction.Commit();
    }

    // Pairs an appended record with the SQL row it came from. Either may have been edited since the
    // append was noted; what's remembered then differs from that side, so it's carried over as an edit.
    private void Link(DbfRecord record, SqlRow row, SyncMemory.AppendNote note, DbTransaction transaction)
    {
        var recno = record.RecordNumber;
        var values = _sql.ValuesOf(record, _table);
        _sql.SetRecno(row.Id, recno, transaction);

        var dbfAsAppended = AppendPrint(record) == note.Print;
        var sqlAsAppended = AppendPrint(row) == note.Print;
        if (dbfAsAppended && sqlAsAppended && record.IsDeleted == row.Deleted)
        {
            _sql.UpdateByRecno(recno, record.IsDeleted, values, transaction);
            RememberInStep(recno, record.IsDeleted, values, transaction);
            return;
        }
        _memory.Remember(recno,
            dbfAsAppended && (row.Deleted || !record.IsDeleted) ? _sql.Fingerprint(record.IsDeleted, values) : Edited,
            sqlAsAppended && !row.Deleted ? RowPrint(row) : Edited, transaction);
    }

    // A note still here belongs to a sync that was cut off: its row may or may not have reached the DBF.
    // If it did, it's the first record from the noted number on that looks like it and isn't paired yet.
    // Only a noted row is looked for: a record that merely has the same values as a new SQL row is one of
    // its own (two sales of the same amount are two sales).
    private void FinishCutOffAppends(List<SyncMemory.AppendNote> notes, List<SqlRow> sqlRows, Dictionary<int, SyncMemory.Prints> memory,
        Dictionary<int, SqlRow> byRecno, Run run, DbTransaction transaction)
    {
        if (notes.Count == 0)
            return;

        var unpaired = new List<(DbfRecord Record, string Print)>();
        for (var index = notes[0].From - 1; index < _table.RecordCount; index++)
        {
            if (memory.ContainsKey(index + 1) || byRecno.ContainsKey(index + 1))
                continue;
            var record = _table.Read(index);
            unpaired.Add((record, AppendPrint(record)));
        }

        foreach (var note in notes)
        {
            _memory.TakeNote(note, transaction);
            var at = unpaired.FindIndex(u => u.Record.RecordNumber >= note.From && u.Print == note.Print);
            if (at < 0)
                continue; // it never got there: its row, if it's still in SQL, is appended below

            var record = unpaired[at].Record;
            unpaired.RemoveAt(at);
            var position = sqlRows.FindIndex(r => r.Id == note.RowId && r.Recno is null);
            if (position >= 0)
            {
                Link(record, sqlRows[position], note, transaction);
                run.Added++;
                sqlRows[position] = _sql.ReadById(note.RowId, transaction)!;
                byRecno[record.RecordNumber] = sqlRows[position];
            }
            else
            {
                // Deleted in SQL since: remembered as if it had been mirrored, so the delete is carried over.
                _memory.Remember(record.RecordNumber, _sql.Fingerprint(record.IsDeleted, _sql.ValuesOf(record, _table)), Edited, transaction);
            }
        }

        var (current, _) = _memory.Read(transaction);
        foreach (var (recno, prints) in current)
            memory[recno] = prints;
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
                $"Restore the SQL table from a backup, or run the migrator to build it again from the DBF.");
        _sql.Create();
    }

    private void RefuseEmptied(Dictionary<int, SyncMemory.Prints> memory, List<SqlRow> sqlRows, string[] prints)
    {
        if (AllowEmptyMirror || sqlRows.Count > 0)
            return;
        var lost = memory.Count(m => m.Value.Sql != Missing && m.Key <= prints.Length && !_table.Read(m.Key - 1).IsDeleted);
        if (lost > 0)
            throw new DbfException(DbfErrorCode.IncompleteTransaction,
                $"The SQL mirror '{_sql.Name}' has no rows left. Syncing now would mark all {lost} records it mirrored deleted in the DBF.",
                "If the mirror was recreated or restored empty, run the migrator with ReplaceExisting to fill it again. If the rows really were deleted in SQL, set AllowEmptyMirror.");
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

    // Records appended after a PACK bring the count back up, but the PACK moved every record after the
    // first one it removed to a lower number. So: past the last record that's still where it was, a
    // record holding what a later one held at the last sync, with the later one holding something else
    // now, has moved. Contents that occurred more than once say nothing either way.
    private static void RefuseRenumbered(Dictionary<int, SyncMemory.Prints> memory, string[] prints)
    {
        bool InPlace(int recno) => memory.TryGetValue(recno, out var last) && last.Dbf == prints[recno - 1];
        if (memory.Keys.All(InPlace))
            return;

        var where = new Dictionary<string, int>();
        foreach (var (recno, last) in memory)
        {
            if (!where.TryAdd(last.Dbf, recno))
                where[last.Dbf] = 0; // held by several records
        }
        for (var recno = prints.Length; recno > 0; recno--)
        {
            var was = where.GetValueOrDefault(prints[recno - 1]);
            if (was == recno)
                return; // nothing before this record was removed
            if (was > recno && memory.ContainsKey(recno) && !InPlace(was))
                throw new DbfException(DbfErrorCode.IncompleteTransaction,
                    $"Record {recno} of the DBF table holds what record {was} held at the last sync. The table looks packed, so record numbers no longer match.",
                    RebuildMirror);
        }
    }

    // ---- the sync table's marks ---------------------------------------------------------------

    private const string Missing = "missing"; // the SQL row was deleted, and the DBF record marked deleted for it
    private const string Edited = "edited";   // this side changed since the two were last in step: equal to no fingerprint
}
