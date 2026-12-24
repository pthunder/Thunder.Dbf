# Locking

```
     ____                          ProjectThunder :: Thunder.Dbf
    |    |  record 3 is mine       The same byte-range locks dBASE IV takes (and the
    | () |  ...wait your turn      Borland Database Engine is assumed to), so Thunder.Dbf
    |____|                         and a running dBASE app can share one set of files.
```

## The schemes

xBase programs lock bytes far past the end of the file, so locks never cover real data. Each family picked its own offsets, and a lock only protects anything when every program uses the same ones:

| Scheme | Header and append | Record *n* | Whole table |
|---|---|---|---|
| **dBASE** (dBASE III/IV, the Borland Database Engine) | 4,026,531,838 (header), 4,026,531,839 (append) | 4,026,531,838 − *n* | 3,026,531,838 for 1,000,000,000 bytes, plus header and append |
| **Jet** (Microsoft Access, Jet and ACE: ADO or ODBC with the dBASE driver) | 4,026,531,839 (the append byte, for both) | 4,026,531,838 − *n* | as dBASE |
| **Clipper** (and Harbour's default) | 1,000,000,000 | 1,000,000,000 + *n* | 1,000,000,001 for 1,000,000,000 bytes |
| **Visual FoxPro**, no `.cdx` | 0x40000000 | 0x40000000 + the record's byte offset | 0x40000001 for 0x3FFFFFFD bytes |
| **Visual FoxPro**, with a `.cdx` | 0x7FFFFFFE | 0x7FFFFFFE − *n* | 0x77FFFFFF for 0x07FFFFFF bytes |

The Clipper and Visual FoxPro offsets follow Harbour's DBF driver (read, not copied). Choose **Jet** when Access, or any program using Microsoft's Jet or ACE dBASE driver, **reads** the tables while Thunder.Dbf writes them (reports, exports, linked tables). Jet reads a held header byte, 4,026,531,838, as "the table is opened exclusively by another user" and fails at once, so under the dBASE scheme its users get that error whenever Thunder.Dbf appends or updates. The Jet scheme makes those header changes under the append byte, which Jet itself takes to append, and only holds the header byte as part of the whole-table lock. It also takes Jet's own lock in the `.mdx` for the changes that need it, described [below](#what-the-locks-dont-cover). Measured against Jet 4.0 on Windows; Jet also honors the record locks and the whole-table range. `Auto` never picks Jet: a dBASE table doesn't say which program writes it, and the Borland Database Engine (GoldMine) hasn't been measured, so dBASE stays the default.

**Don't let a Jet or ACE program write a dBASE table while anything else writes it, another Jet program included.** Concurrent writers tear the `.mdx`, even though Jet locks it while it changes it: in the Windows tests, two Jet processes alone left a tag with a key too many, and Jet writing beside Thunder.Dbf (with the Jet scheme) crashed Jet and left a page pointer made of key bytes. Thunder.Dbf notices a torn `.mdx` and stops writing rather than build on it; rebuild it with the table opened exclusively. Jet's writes are safe only when nothing else writes at the same time. (ACE 16.0 fails on its own after a few thousand single-row INSERTs with "System resource exceeded".)

`Auto`, the default, picks Visual FoxPro for FoxPro tables and dBASE for everything else. Clipper tables look like dBASE ones from the outside, so a Clipper app needs the scheme set explicitly, and so do tables Access or Jet programs read (`Jet`):

```csharp
var db = DbfDatabase.Open(folder, new DbfDatabaseOptions { ReadOnly = false, LockScheme = DbfLockScheme.Clipper });
// or in a connection string:
var db2 = DbfDatabase.Open(@"Data Source=\\server\app\data;Read Only=false;Lock Scheme=Clipper");
// or per table:
table.LockScheme = DbfLockScheme.Clipper;
```

Inside one process, every `DbfTable` open on the same file shares one set of locks, so two connections in the same web app see each other's locks too (the operating system wouldn't tell them apart).

## What Thunder.Dbf locks

| Operation | Locks |
|---|---|
| `Append`, `AppendRange` | header + append, for the whole batch; the record count is re-read first |
| `Update`, `Delete`, `Recall` | that record + the header lock (the append byte in the Jet scheme) |
| `RebuildIndex` | the whole table |
| Splitting a full `.mdx` page (when writes are forced to disk: `FlushWritesToDisk` or `UseJournal`), writing a batch of deferred index changes to an `.mdx`, `Pack`, `RebuildIndex`, `CreateIndexTag` and `DropIndexTag`, in the Jet scheme | also byte 4,026,531,838 of the `.mdx` |
| Reads | nothing, like dBASE |

Files are opened shared, as dBASE opens them in multi-user mode, so the legacy app keeps working. If another program holds a lock, a write waits up to `LockTimeout` (3 seconds by default), then fails with `RecordLocked` or `TableLocked` (HTTP 423).

For several steps that must happen together, hold the lock yourself:

```csharp
using (table.LockRecord(5))      // like RLOCK()
{
    var current = table.Read(5);
    table.Update(5, Adjusted(current));
}
using (table.LockTable()) { }    // like FLOCK()
```

Locks nest: a write inside your own lock on the same record doesn't wait for itself.

### What the locks don't cover

Locks are taken on the `.dbf`, as dBASE does. Apart from the index locks below, the memo and index files have no locks of their own; they're protected because every program that writes them holds the table's header or record lock while it does. A program that changes a `.dbt` or `.mdx` without taking those locks (some old repair tools do) isn't held off.

Jet locks an `.mdx` itself, at byte 4,026,531,838, for moments at a time while it reads or changes it. Its readers also keep the index pages they've read until the tag's change counter moves ([mdx format notes](formats/mdx.md#tag-header-one-block-at-the-tag-header-page)), and one that follows an old page into a changed index can crash the program it runs in. Thunder.Dbf moves the counter with every key it adds or removes, under every scheme, and makes each single change in an order that never leaves another key out of the tree, so most writes take no lock on the `.mdx` and don't hold Jet's readers up. Two kinds of change can still crash a reader that looks partway, so with `DbfLockScheme.Jet` they're made under Jet's lock: a full page splitting in two, when writes are forced to disk, by `FlushWritesToDisk` or `UseJournal` (each step then waits for the disk, which leaves a reader time to meet it), and a batch of deferred index writes (`DeferIndexWrites`), which isn't whole until its last page is out. A batch first checks it can have the lock: one that can't within `LockTimeout` fails with `TableLocked` and changes nothing. If a program takes the lock and hangs after a batch or any other write has started, the write waits 10 seconds once (or `LockTimeout`, if that's longer) and then finishes without it, rather than leave records without their index entries. The other schemes don't take the lock, so choose Jet when Jet programs read a dBASE table while Thunder.Dbf writes it. This makes a crash rare, not impossible: beside a writer that never pauses, a Jet reader that read one page just before a split may still go wrong. The counter is one byte, so a reader that looks away while exactly 256 keys change in single writes (or a multiple of 256) misses them, beside Thunder.Dbf as beside Jet's own writers; a batch always leaves the counter moved, and so does each commit of an `AppendRange`, from both the commit before and the start of the call, but over several commits it can come back to an earlier value. A Jet reader can also now and then get a stale row or a "record is deleted" error, as it does beside Jet's own writers.

Clipper and Harbour also lock an `.ntx` file itself while they change it (byte 1,000,000,000, or Harbour's 64-bit position for large-file indexes). Thunder.Dbf takes the same lock around every `.ntx` change, so the two programs never rewrite the same index page at once. dBASE III doesn't lock `.ndx` files; it relies on the table's locks, and so does Thunder.Dbf. Visual FoxPro locks a `.cdx` or `.idx` the same way at byte 0x7FFFFFFE of the index file (Harbour's `IDX_LOCKPOS_VFP`), for reads and writes alike; Thunder.Dbf takes that lock around every `.cdx` change and every reload of its tag list (see [cdx format notes](formats/cdx.md#locking)).

Single-file indexes (`.ndx`, `.ntx`, `.idx`) don't record which table they belong to. See [Which indexes are kept](indexes.md#which-indexes-are-kept).

## Where it works

| Platform | Locks |
|---|---|
| Windows, local or on a file share | Enforced |
| Linux, local or NFS | Enforced (POSIX record locks) |
| macOS | **Not enforced:** .NET can't lock part of a file on macOS, and macOS doesn't pass byte-range locks over SMB anyway |

`table.LocksEnforced` tells you which you have, and `Check()` warns when locks aren't enforced. Set `table.RequireLocks = true` to refuse writes rather than write uncoordinated. For anything that shares files with a live legacy app, run on Windows (on or next to the file server) or Linux.

## Windows file shares

Opportunistic locking ("oplocks") lets a client cache a file, which defeats byte-range locks between machines. It caused much of the classic dBASE and GoldMine corruption on busy networks. On the server that holds the data, turn it off for the data files:

- **Samba:** add `veto oplock files = /*.dbf/*.DBF/*.dbt/*.DBT/*.mdx/*.MDX/*.cdx/*.CDX/*.fpt/*.FPT/` to the share.
- **Windows Server:** disable oplocks or leasing for the share (see Microsoft's guidance for database files on SMB shares).

Better still, run the [web service](web-service.md) on the file server itself, so only one process writes and the network carries JSON rather than file locks.
