//    ________________________________________
//   | _id | _recno | _deleted | NAME | QTY | |    ProjectThunder :: Thunder.Dbf.Sql
//   |-----|--------|----------|------|-----| |    The SQL twin of a DBF table: the same fields,
//   |  1  |   1    |    0     | ...  | ... | |    plus _id (the SQL key), _recno (which DBF
//   |  2  |  NULL  |    0     | ...  | ... | |    record it mirrors; NULL until a new SQL row
//   |_____|________|__________|______|_____|_|    reaches the DBF) and _deleted.

using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Thunder.Dbf.Sql;

/// <summary>The SQL table that mirrors one DBF table, and the SQL to read and write it.</summary>
internal sealed class SqlTable
{
    public const string IdColumn = "_id";
    public const string RecnoColumn = "_recno";
    public const string DeletedColumn = "_deleted";

    private readonly DbConnection _connection;
    private readonly SqlDialect _dialect;

    private readonly Encoding _encoding;

    public SqlTable(DbConnection connection, SqlDialect dialect, string name, DbfTable table)
    {
        var fields = table.Fields;
        _encoding = table.Encoding;
        _connection = connection;
        _dialect = dialect;
        Name = name;
        Fields = fields.Where(f => !f.IsSystem).ToList();

        // A DBF field called _ID, _RECNO or _DELETED would collide with the mirror's own columns.
        if (Fields.FirstOrDefault(f => IsReserved(f.Name)) is { } clash)
            throw new DbfException(DbfErrorCode.UnsupportedFormat,
                $"The table has a field named {clash.Name}, which the SQL mirror uses for its own column.",
                $"The mirror adds {IdColumn}, {RecnoColumn} and {DeletedColumn}. Rename the DBF field, or copy the table to one without it first.");
    }

    public static bool IsReserved(string name) =>
        name.Equals(IdColumn, StringComparison.OrdinalIgnoreCase)
        || name.Equals(RecnoColumn, StringComparison.OrdinalIgnoreCase)
        || name.Equals(DeletedColumn, StringComparison.OrdinalIgnoreCase);

    public string Name { get; }

    /// <summary>The DBF fields mirrored as columns (Visual FoxPro's hidden _NullFlags is left out).</summary>
    public IReadOnlyList<DbfField> Fields { get; }

    private string Q(string identifier) => _dialect.Quote(identifier);

    public bool Exists(DbTransaction? transaction = null)
    {
        try
        {
            using var command = Command($"select count(*) from {Q(Name)} where 1 = 0", transaction);
            command.ExecuteScalar();
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    public void Create(DbTransaction? transaction = null)
    {
        var columns = new List<string>
        {
            _dialect.IdentityColumn(IdColumn),
            _dialect.UniqueAllowsManyNulls ? $"{Q(RecnoColumn)} bigint null unique" : $"{Q(RecnoColumn)} bigint null",
            $"{Q(DeletedColumn)} {_dialect.BooleanType} not null default {(_dialect.BooleanType == "boolean" ? "false" : "0")}",
        };
        columns.AddRange(Fields.Select(f => $"{Q(f.Name)} {_dialect.TypeFor(f)} null"));
        using (var command = Command($"create table {Q(Name)} ({string.Join(", ", columns)})", transaction))
            command.ExecuteNonQuery();

        // SQL Server's UNIQUE allows only one NULL, and every row added on the SQL side starts with a
        // NULL _recno, so it gets a unique index that leaves the NULLs out instead.
        if (!_dialect.UniqueAllowsManyNulls)
        {
            using var index = Command($"create unique index {Q("ux_" + Name + RecnoColumn)} on {Q(Name)} ({Q(RecnoColumn)}) " +
                $"where {Q(RecnoColumn)} is not null", transaction);
            index.ExecuteNonQuery();
        }
    }

    public void Drop(DbTransaction? transaction = null)
    {
        using var command = Command($"drop table {Q(Name)}", transaction);
        command.ExecuteNonQuery();
    }

    public void Insert(int? recno, bool deleted, IReadOnlyList<object?> values, DbTransaction? transaction)
    {
        var names = new[] { RecnoColumn, DeletedColumn }.Concat(Fields.Select(f => f.Name)).ToList();
        using var command = Command($"insert into {Q(Name)} ({string.Join(", ", names.Select(Q))}) " +
            $"values ({string.Join(", ", names.Select((_, i) => $"@p{i}"))})", transaction);
        AddParameter(command, "@p0", recno.HasValue ? (long)recno.Value : null);
        AddParameter(command, "@p1", deleted);
        for (var i = 0; i < values.Count; i++)
            AddParameter(command, $"@p{i + 2}", values[i], Fields[i]);
        command.ExecuteNonQuery();
    }

    public void UpdateByRecno(int recno, bool deleted, IReadOnlyList<object?> values, DbTransaction? transaction)
    {
        var sets = new List<string> { $"{Q(DeletedColumn)} = @deleted" };
        sets.AddRange(Fields.Select((f, i) => $"{Q(f.Name)} = @p{i}"));
        using var command = Command($"update {Q(Name)} set {string.Join(", ", sets)} where {Q(RecnoColumn)} = @recno", transaction);
        AddParameter(command, "@deleted", deleted);
        for (var i = 0; i < values.Count; i++)
            AddParameter(command, $"@p{i}", values[i], Fields[i]);
        AddParameter(command, "@recno", (long)recno);
        command.ExecuteNonQuery();
    }

    public void SetRecno(long id, int recno, DbTransaction? transaction)
    {
        using var command = Command($"update {Q(Name)} set {Q(RecnoColumn)} = @recno where {Q(IdColumn)} = @id", transaction);
        AddParameter(command, "@recno", (long)recno);
        AddParameter(command, "@id", id);
        command.ExecuteNonQuery();
    }

    /// <summary>Every row: its _id, _recno, _deleted and field values (converted to DBF types).</summary>
    public List<SqlRow> ReadAll(DbTransaction? transaction = null) => ReadRows(IdColumn, null, transaction);

    /// <summary>The row with this _id, or null when it's gone.</summary>
    public SqlRow? ReadById(long id, DbTransaction? transaction) => ReadRows(IdColumn, id, transaction).SingleOrDefault();

    /// <summary>The row that mirrors this record, or null when it's gone.</summary>
    public SqlRow? ReadByRecno(int recno, DbTransaction? transaction) => ReadRows(RecnoColumn, recno, transaction).SingleOrDefault();

    private List<SqlRow> ReadRows(string column, long? key, DbTransaction? transaction)
    {
        var columns = new[] { IdColumn, RecnoColumn, DeletedColumn }.Concat(Fields.Select(f => f.Name));
        using var command = Command($"select {string.Join(", ", columns.Select(Q))} from {Q(Name)}" +
            (key is null ? "" : $" where {Q(column)} = @key"), transaction);
        if (key is not null)
            AddParameter(command, "@key", key.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<SqlRow>();
        while (reader.Read())
        {
            var values = new object?[Fields.Count];
            for (var i = 0; i < Fields.Count; i++)
                values[i] = AsText(Fields[i], _dialect.FromDatabase(reader.GetValue(i + 3), Fields[i]));
            rows.Add(new SqlRow(
                System.Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture),
                reader.IsDBNull(1) ? null : System.Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
                reader.GetValue(2) is bool b ? b : System.Convert.ToInt64(reader.GetValue(2), CultureInfo.InvariantCulture) != 0,
                values));
        }
        return rows;
    }

    /// <summary>The DBF record's field values in column order, ready for SQL.</summary>
    public object?[] ValuesOf(DbfRecord record, DbfTable table)
    {
        var values = new object?[Fields.Count];
        for (var i = 0; i < Fields.Count; i++)
            values[i] = AsText(Fields[i], record[IndexIn(table, Fields[i])]);
        return values;
    }

    // A text memo stored in a block marked as a picture reads as bytes. Its SQL column holds text.
    private object? AsText(DbfField field, object? value) =>
        field.Type == 'M' && !field.IsBinary && value is byte[] bytes ? _encoding.GetString(bytes) : value;

    public static int IndexIn(DbfTable table, DbfField field)
    {
        for (var i = 0; i < table.Fields.Count; i++)
        {
            if (ReferenceEquals(table.Fields[i], field) || table.Fields[i].Name == field.Name)
                return i;
        }
        throw new KeyNotFoundException(field.Name);
    }

    /// <summary>
    /// A fingerprint of a row's content (deleted flag included), the same whichever side it was read
    /// from: values are first put in a canonical form, so 1.50 from SQL and 1.5 from the DBF agree.
    /// Each value is written as its length and text, and null has its own marker, so no two different
    /// rows can produce the same input to the hash.
    /// </summary>
    public string Fingerprint(bool deleted, IReadOnlyList<object?> values)
    {
        var text = new StringBuilder(deleted ? "D" : "L");
        for (var i = 0; i < Fields.Count; i++)
        {
            if (values[i] is null)
            {
                text.Append('|').Append('N');
                continue;
            }
            var canonical = Canonical(Fields[i], values[i]);
            text.Append('|').Append(canonical.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(canonical);
        }
        return System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    /// <summary>
    /// The fingerprint the row has when read back from SQL. It differs from <see cref="Fingerprint"/> only
    /// for values SQL can't hold as they are, whose loss on the way mustn't be taken for an edit made in SQL.
    /// </summary>
    public string SqlFingerprint(bool deleted, IReadOnlyList<object?> values) =>
        Fingerprint(deleted, values.Select((v, i) => Comparable(Fields[i], v)).ToArray());

    /// <summary>Whether a DBF value and a SQL value of this field are the same, as far as SQL can tell.</summary>
    public bool SameInSql(DbfField field, object? dbf, object? sql) =>
        dbf is null || sql is null ? dbf is null && sql is null
            : Canonical(field, Comparable(field, dbf)!) == Canonical(field, Comparable(field, sql)!);

    // What's left of a value once SQL has held it. A float field is a double there (9007199254740993 comes
    // back as 9007199254740992), and long text with a NUL in it comes back from the SQLite
    // driver cut at the NUL, so only the part before the NUL is compared. Shorter text comes back whole.
    private object? Comparable(DbfField field, object? value) => value switch
    {
        decimal d when field.Type == 'F' => Nearest(d),
        string text when text.Contains('\0') && Encoding.UTF8.GetByteCount(text) > _dialect.WholeTextWithNul => text[..text.IndexOf('\0')],
        _ => value,
    };

    // Through the number's text, which rounds to the nearest double on every runtime.
    private static double Nearest(decimal d) => double.Parse(d.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static string Canonical(DbfField field, object? value) => value switch
    {
        string s => field.Type is 'C' ? s.TrimEnd(' ') : s,
        decimal d => CanonicalDecimal(d),
        double d when field.Type == 'N' && SqlDialect.NumberFrom(d.ToString("R", CultureInfo.InvariantCulture)) is decimal exact => CanonicalDecimal(exact),
        double d => d == 0 ? "0" : d.ToString("R", CultureInfo.InvariantCulture), // -0 comes back from SQL as 0
        int n => n.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "T" : "F",
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime t => t.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        byte[] bytes => System.Convert.ToBase64String(bytes),
        _ => System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    // 1.50 and 1.5 are the same number; decimal remembers the trailing zero, so drop it.
    private static string CanonicalDecimal(decimal d)
    {
        var text = d.ToString(CultureInfo.InvariantCulture);
        return text.Contains('.') ? text.TrimEnd('0').TrimEnd('.') : text;
    }

    private DbCommand Command(string sql, DbTransaction? transaction)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private void AddParameter(DbCommand command, string name, object? value, DbfField? field = null)
    {
        if (field is { Type: 'F' } && value is decimal number)
            value = Nearest(number);
        else if (field is { Type: 'N' } && value is double wide && _dialect.TypeFor(field) == "text")
            value = wide.ToString("R", CultureInfo.InvariantCulture); // a text column would keep 15 digits of a double
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        if (field is not null && _dialect.ParameterTypeFor(field) is { } type)
            parameter.DbType = type;
        parameter.Value = _dialect.ToDatabase(value);
        command.Parameters.Add(parameter);
    }
}

/// <summary>One row of a mirrored SQL table.</summary>
internal sealed record SqlRow(long Id, int? Recno, bool Deleted, object?[] Values);
