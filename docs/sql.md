# SQL: migrate and bridge

```
     ______                    ______        ProjectThunder :: Thunder.Dbf.Sql
    | .dbf |  <== changes ==> | SQL  |       Copy legacy tables into SQLite, SQL Server or
    |______|                  |______|       PostgreSQL once, or keep them in step both ways.
```

`Thunder.Dbf.Sql` works through any ADO.NET provider (Microsoft.Data.Sqlite, Microsoft.Data.SqlClient, Npgsql) and adds no dependencies of its own. The core library stays dependency-free.

## The mirror table

Each DBF table becomes a SQL table with the same fields, plus three columns:

| Column | Meaning |
|---|---|
| `_id` | the SQL primary key (identity) |
| `_recno` | the DBF record number it mirrors; NULL for a new SQL row not yet in the DBF |
| `_deleted` | the dBASE delete mark |

The types used:

| DBF | SQLite | SQL Server | PostgreSQL |
|---|---|---|---|
| `C(n)` | varchar(n) | nvarchar(n) | varchar(n) |
| `N(n,0)`, up to 18 digits | bigint | bigint | bigint |
| `N(n,d)` | text (exact) | decimal(n,d) | decimal(n,d) |
| `F(n,d)` | double | float | double precision |
| `D` | text (`yyyy-MM-dd`) | date | date |
| `L` | integer | bit | boolean |
| `M` | text | nvarchar(max) | text |
| binary memo | blob | varbinary(max) | bytea |

SQLite has no exact decimal or date type, so those travel as text and nothing is rounded through a double. `F` fields are doubles in SQL, so one with more than 15 digits may look rounded there; the bridge knows that, and leaves the DBF's digits alone unless the SQL value is changed.

## Migrate: one shot

```csharp
using var db = DbfDatabase.Open(@"\\server\legacy\data");
using var sql = new SqliteConnection("Data Source=legacy.db");
sql.Open();

var result = DbfMigrator.Migrate(db, sql, SqlDialect.Sqlite, new DbfMigrationOptions
{
    Tables = ["CONTACT1", "CONTACT2"],   // or null for every table
    TablePrefix = "legacy_",
    IncludeDeleted = false,
});
```

```bash
thunder-dbf migrate \\server\legacy\data legacy.db
```

The legacy files are only read. Rows go in batched transactions (5,000 by default). An existing SQL table is an error unless `ReplaceExisting` is set. Creating a table also clears what the bridge remembered about an earlier one of that name.

## Bridge: live, both ways

```csharp
using var table = db.OpenTable("CONTACT1");               // a writable DbfDatabase
var bridge = new DbfBridge(table, sql, SqlDialect.SqlServer, "CONTACT1")
{
    ConflictPolicy = DbfConflictPolicy.DbfWins,
};

while (!stopping)
{
    var result = bridge.Sync();          // moves only what changed, either way
    await Task.Delay(TimeSpan.FromSeconds(30));
}
```

A `_thunder_sync` table remembers each row's fingerprint on both sides at the last sync. Each sync then:

| Since the last sync | Sync does |
|---|---|
| Only the DBF record changed | copies it to SQL |
| Only the SQL row changed | writes it to the DBF (locked, index maintained) and copies the DBF's stored form back, so both agree |
| Both changed | `ConflictPolicy` picks the winner, and the result lists the conflict |
| New SQL row (`_recno` NULL) | appended to the DBF; the row learns its record number. A DBF record with the same values is a separate row |
| SQL row deleted | the DBF record gets the dBASE delete mark |
| DBF record deleted or recalled | `_deleted` changes in SQL |
| Nothing | nothing is written |

Writes into the DBF go through `DbfTable`, so they take the legacy app's locks, keep the production `.mdx` exact, and leave untouched fields alone. The `LiveBridge` sample shows a full round trip.

**Edits during a sync.** Before a SQL change is written to a DBF record, the record is locked and read again. If the legacy app changed it in the meantime, that counts as a change on both sides and the policy decides.

**A sync cut off partway.** Each new SQL row is noted in `_thunder_sync` before it's appended to the DBF. If the program stops before SQL records the new record's number, the next sync finds the record by that note instead of appending it again. If the legacy app edits that record before the next sync, the bridge can't recognize it and adds the row again.

### When a sync is refused

Each of these throws a `DbfException` and changes nothing:

| What the bridge found | What to do |
|---|---|
| The mirror table is gone, but `_thunder_sync` remembers its rows | Restore it, or run the migrator to build it again from the DBF |
| The mirror has no rows left | If it was recreated or restored empty, run the migrator with `ReplaceExisting`. If your application really does empty the table, set `AllowEmptyMirror = true` |
| The DBF has fewer records than at the last sync, or its records have moved: it was packed | Run the migrator with `ReplaceExisting` |

Rebuilding the mirror loses SQL changes that hadn't been synced, so copy those out first.

**Don't pack a bridged table without rebuilding its mirror.** Rows are paired by record number, and `PACK` changes those. The bridge notices most packs, but some look just like edits: if the last records were deleted, packed away and replaced by new ones before the next sync, nothing in the file says so. Sync, pack, then rebuild the mirror.

**Choosing the policy.** `DbfWins` (the default) treats the legacy system as the system of record, which suits a migration where the old app is still in charge. Switch to `SqlWins` once the new app takes over.
