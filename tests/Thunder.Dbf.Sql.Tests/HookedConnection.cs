//      [ bridge ] --> ( hook ) --> [ SQLite ]     ProjectThunder :: Thunder.Dbf.Sql tests
//                        |                        A pass-through connection that lets a test fail a
//                     *snip*                      commit, or do something just before or after it.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.Sqlite;

namespace Thunder.Dbf.Sql.Tests;

internal sealed class CutOffException() : Exception("The sync was cut off here.");

internal sealed class HookedConnection(SqliteConnection inner) : DbConnection
{
    private int _commits;

    /// <summary>Called with the number of the commit (from 1) about to be made. Throw to fail it.</summary>
    public Action<int> BeforeCommit { get; init; } = _ => { };
    public Action<int> AfterCommit { get; init; } = _ => { };

    /// <summary>Called with each command's parameters before it changes anything.</summary>
    public Action<DbParameterCollection> BeforeWrite { get; init; } = _ => { };

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new Transaction(this, inner.BeginTransaction(isolationLevel));
    protected override DbCommand CreateDbCommand() => new Command(this, inner.CreateCommand());

    [AllowNull]
    public override string ConnectionString { get => inner.ConnectionString; set => throw new NotSupportedException(); }
    public override string Database => inner.Database;
    public override string DataSource => inner.DataSource;
    public override string ServerVersion => inner.ServerVersion;
    public override ConnectionState State => inner.State;
    public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
    public override void Open() { }
    public override void Close() { } // the test owns the real one

    private sealed class Transaction(HookedConnection connection, SqliteTransaction inner) : DbTransaction
    {
        public SqliteTransaction Inner => inner;
        public override IsolationLevel IsolationLevel => inner.IsolationLevel;
        protected override DbConnection DbConnection => connection;
        public override void Rollback() => inner.Rollback();

        public override void Commit()
        {
            var number = ++connection._commits;
            connection.BeforeCommit(number);
            inner.Commit();
            connection.AfterCommit(number);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private sealed class Command(HookedConnection connection, SqliteCommand inner) : DbCommand
    {
        [AllowNull]
        public override string CommandText { get => inner.CommandText; set => inner.CommandText = value; }
        public override int CommandTimeout { get => inner.CommandTimeout; set => inner.CommandTimeout = value; }
        public override CommandType CommandType { get => inner.CommandType; set => inner.CommandType = value; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get => connection; set => throw new NotSupportedException(); }
        protected override DbParameterCollection DbParameterCollection => inner.Parameters;
        protected override DbTransaction? DbTransaction { get => null; set => inner.Transaction = ((Transaction?)value)?.Inner; }
        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => inner.CreateParameter();
        public override object? ExecuteScalar() => inner.ExecuteScalar();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => inner.ExecuteReader(behavior);

        public override int ExecuteNonQuery()
        {
            connection.BeforeWrite(inner.Parameters);
            return inner.ExecuteNonQuery();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
