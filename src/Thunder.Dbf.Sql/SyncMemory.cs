//     _thunder_sync
//    ______________________________________      ProjectThunder :: Thunder.Dbf.Sql
//   | table | recno | dbf_print | sql_print |    What the bridge remembers between syncs:
//   |-------|-------|-----------|-----------|      recno > 0   the row's fingerprint on each side
//   | CUST  |   1   |  9F2C...  |  9F2C...  |      recno < 0   a note that a SQL row is about to be
//   | CUST  |  -2   |  41AA...  | append:.. |                  appended to the DBF, at that record
//   |_______|_______|___________|___________|                  number or later

using System.Data.Common;
using System.Globalization;

namespace Thunder.Dbf.Sql;

/// <summary>The rows of the sync table that belong to one mirrored table.</summary>
internal sealed class SyncMemory(DbConnection connection, SqlDialect dialect, string table)
{
    public const string TableName = "_thunder_sync";
    private const string AppendPrefix = "append:";

    /// <summary>The fingerprints of one record on both sides at the last sync.</summary>
    public sealed record Prints(string Dbf, string Sql);

    /// <summary>
    /// A SQL row on its way into the DBF: it lands at record <paramref name="From"/> or later, and
    /// <paramref name="Print"/> is what it will look like there. <paramref name="Token"/> is this note's own.
    /// </summary>
    public sealed record AppendNote(int From, long RowId, string Print, string Token);

    private string Sync => dialect.Quote(TableName);
    private string Q(string name) => dialect.Quote(name);

    public bool Exists()
    {
        try
        {
            using var probe = Command($"select count(*) from {Sync} where 1 = 0", null);
            probe.ExecuteScalar();
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    public void Create()
    {
        using var create = Command($"create table {Sync} ({Q("table_name")} varchar(128) not null, {Q("recno")} bigint not null, " +
            $"{Q("dbf_print")} varchar(64) not null, {Q("sql_print")} varchar(64) not null, primary key ({Q("table_name")}, {Q("recno")}))", null);
        create.ExecuteNonQuery();
    }

    public bool IsEmpty()
    {
        using var command = Command($"select count(*) from {Sync} where {Q("table_name")} = @table", null);
        return System.Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 0;
    }

    public (Dictionary<int, Prints> Records, List<AppendNote> Notes) Read(DbTransaction transaction)
    {
        using var command = Command($"select {Q("recno")}, {Q("dbf_print")}, {Q("sql_print")} from {Sync} where {Q("table_name")} = @table", transaction);
        using var reader = command.ExecuteReader();
        var records = new Dictionary<int, Prints>();
        var notes = new List<AppendNote>();
        while (reader.Read())
        {
            var recno = System.Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            var (dbf, sql) = (reader.GetString(1), reader.GetString(2));
            if (recno > 0)
                records[recno] = new Prints(dbf, sql);
            else if (sql.StartsWith(AppendPrefix, StringComparison.Ordinal))
                notes.Add(new AppendNote(-recno, long.Parse(sql.Split(':')[1], CultureInfo.InvariantCulture), dbf, sql));
        }
        return (records, notes.OrderBy(n => n.From).ToList());
    }

    public void Remember(int recno, string dbfPrint, string sqlPrint, DbTransaction transaction)
    {
        using (var delete = Command($"delete from {Sync} where {Q("table_name")} = @table and {Q("recno")} = @recno", transaction))
        {
            AddParameter(delete, "@recno", (long)recno);
            delete.ExecuteNonQuery();
        }
        using var insert = Command($"insert into {Sync} ({Q("table_name")}, {Q("recno")}, {Q("dbf_print")}, {Q("sql_print")}) " +
            "values (@table, @recno, @dbf, @sql)", transaction);
        AddParameter(insert, "@recno", (long)recno);
        AddParameter(insert, "@dbf", dbfPrint);
        AddParameter(insert, "@sql", sqlPrint);
        insert.ExecuteNonQuery();
    }

    public AppendNote NoteAppend(int from, long rowId, string print, DbTransaction transaction)
    {
        var note = new AppendNote(from, rowId, print,
            AppendPrefix + rowId.ToString(CultureInfo.InvariantCulture) + ":" + Guid.NewGuid().ToString("N"));
        Remember(-from, print, note.Token, transaction);
        return note;
    }

    /// <summary>Takes a note back. False when it's no longer there: another sync has dealt with it.</summary>
    public bool TakeNote(AppendNote note, DbTransaction transaction)
    {
        using var command = Command($"delete from {Sync} where {Q("table_name")} = @table and {Q("recno")} = @recno and {Q("sql_print")} = @token", transaction);
        AddParameter(command, "@recno", -(long)note.From);
        AddParameter(command, "@token", note.Token);
        return command.ExecuteNonQuery() == 1;
    }

    /// <summary>Forgets the table, whatever case its name was written in.</summary>
    public void Clear(DbTransaction transaction)
    {
        using var command = Command($"delete from {Sync} where lower({Q("table_name")}) = lower(@table)", transaction);
        command.ExecuteNonQuery();
    }

    private DbCommand Command(string sql, DbTransaction? transaction)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        if (sql.Contains("@table", StringComparison.Ordinal))
            AddParameter(command, "@table", table);
        return command;
    }

    private static void AddParameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }
}
