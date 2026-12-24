//      ____                          ProjectThunder :: Thunder.Dbf
//     |    |  record 3 is mine       Byte-range locks far past the end of the file, at the
//     | () |  ...wait your turn      offsets each family of xBase apps agreed on, so Thunder.Dbf
//     |____|                         and a running legacy app see each other's locks.
//
//   scheme          header/append     record n                       whole file
//   dBASE           4,026,531,838     4,026,531,838 - n              3,026,531,838 for 1e9, + 4,026,531,838-839
//   Jet (Access)    4,026,531,839     (append byte; header byte reads to Jet as an exclusive open)
//                   and, in the .mdx, 4,026,531,838 while a node splits or a batch is written
//   Clipper         1,000,000,000     1,000,000,000 + n              1,000,000,001 for 1e9
//   VFP (no .cdx)   0x40000000        0x40000000 + record's offset   0x40000001 for 0x3FFFFFFD
//   VFP (.cdx)      0x7FFFFFFE        0x7FFFFFFE - n                 0x77FFFFFF for 0x07FFFFFF
//
// Clipper and Visual FoxPro offsets follow Harbour's include/hbrdddbf.h and src/rdd/dbf1.c
// (read, not copied). Locks only work when every program agrees to take them, and only where
// the operating system passes them through: Windows (with opportunistic locking off on shares)
// and Linux do; .NET can't lock part of a file on macOS. See docs/locking.md.

using System.Diagnostics;

namespace Thunder.Dbf;

/// <summary>Which family of xBase applications' lock positions to use.</summary>
public enum DbfLockScheme
{
    /// <summary>Pick from the table: FoxPro and Visual FoxPro tables use <see cref="VisualFoxPro"/>, everything else <see cref="Dbase"/>.</summary>
    Auto,

    /// <summary>
    /// dBASE IV, and the Borland Database Engine (GoldMine) as far as is known: header changes under
    /// the header byte.
    /// </summary>
    Dbase,

    /// <summary>Clipper (and Harbour's default). Clipper tables look like dBASE ones, so choose this explicitly.</summary>
    Clipper,

    /// <summary>FoxPro and Visual FoxPro. Positions differ with and without a structural .cdx.</summary>
    VisualFoxPro,

    /// <summary>
    /// Microsoft's Jet and ACE (Access, and ADO or ODBC with the dBASE driver): dBASE's positions, but header
    /// changes under the append byte. Jet reads a held header byte as "opened exclusively" and fails at once,
    /// so choose this when Access or Jet programs read the tables while Thunder.Dbf writes. It also takes the
    /// lock Jet takes in the .mdx for the changes that can crash a Jet reader partway: a node splitting
    /// (when writes are forced to disk: FlushWritesToDisk or UseJournal), a batch of deferred changes, and a rewrite of the index. Jet itself mustn't write while any other program writes: that
    /// tears the .mdx. Never picked by Auto.
    /// </summary>
    Jet,
}

/// <summary>A held lock. Dispose it to release the lock.</summary>
public sealed class DbfLock : IDisposable
{
    private Action? _release;

    internal DbfLock(Action release) => _release = release;

    /// <inheritdoc />
    public void Dispose()
    {
        _release?.Invoke();
        _release = null;
    }
}

/// <summary>Takes and releases legacy-compatible byte-range locks on one table file.</summary>
internal sealed class DbfLocks
{
    internal const long HeaderByte = 4_026_531_838;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(25);

    private readonly FileStream? _file;
    private readonly string? _path;
    private readonly FileRegistry? _registry;
    private readonly bool _withCdx;
    private readonly int _recordLength;
    private readonly int _headerLength;
    private bool _unsupported;

    public DbfLocks(FileStream? file, string? path, DbfLockScheme scheme, DbfHeader header)
    {
        _file = file;
        _path = path;
        Scheme = Resolve(scheme, header);
        _withCdx = header.HasStructuralCdx;
        _recordLength = header.RecordLength;
        _headerLength = header.HeaderLength;
        if (file is not null)
            _registry = FileRegistry.For(file.Name);
    }

    /// <summary>
    /// Locks for a file that isn't a table (an index), where the caller names every range itself
    /// through <see cref="Range"/>. Same registry, timeout and RequireLocks rules as a table's.
    /// </summary>
    public DbfLocks(FileStream? file, string? path)
    {
        _file = file;
        _path = path;
        Scheme = DbfLockScheme.Clipper;
        if (file is not null)
            _registry = FileRegistry.For(file.Name);
    }

    public DbfLockScheme Scheme { get; }

    /// <summary>The scheme <see cref="DbfLockScheme.Auto"/> stands for on this table.</summary>
    internal static DbfLockScheme Resolve(DbfLockScheme scheme, DbfHeader header) =>
        scheme == DbfLockScheme.Auto ? (header.IsFoxPro || header.IsFoxProByCompanion ? DbfLockScheme.VisualFoxPro : DbfLockScheme.Dbase) : scheme;

    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Refuse to write when locks can't be taken, instead of writing uncoordinated.</summary>
    public bool RequireLocks { get; set; }

    /// <summary>False on platforms where .NET can't lock part of a file (macOS).</summary>
    public static bool PlatformSupportsLocks => !OperatingSystem.IsMacOS();

    /// <summary>
    /// True when locks really reach the operating system. False for memory streams, and on platforms
    /// that can't lock part of a file (macOS), where locks only coordinate tables in this process.
    /// </summary>
    public bool Enforced => _file is not null && !_unsupported && PlatformSupportsLocks;

    // ---- positions ---------------------------------------------------------------------

    internal (long Offset, long Length) HeaderRange => Scheme switch
    {
        DbfLockScheme.Clipper => (1_000_000_000, 1),
        DbfLockScheme.VisualFoxPro => (_withCdx ? 0x7FFFFFFEL : 0x40000000L, 1),
        // Microsoft's Jet and ACE (Access) read a held dBASE header byte as "the table is opened
        // exclusively by another user" and fail at once, so their scheme makes header changes under
        // the append byte after it, which Jet itself takes to append; the header byte is only held
        // as part of the whole-table lock (measured against Jet 4.0 on Windows).
        DbfLockScheme.Jet => (HeaderByte + 1, 1),
        _ => (HeaderByte, 1),
    };

    // Harbour's schemes take the header byte for appends too; dBASE uses the byte after it (and Jet
    // has only that byte).
    internal (long Offset, long Length) AppendRange => Scheme == DbfLockScheme.Dbase ? (HeaderByte + 1, 1) : HeaderRange;

    /// <summary>True when this table holds no lock, so its scheme can still change.</summary>
    internal bool HoldsNothing => _registry is null || !_registry.HeldBy(this);

    internal (long Offset, long Length) RecordRange(int recordNumber) => Scheme switch
    {
        DbfLockScheme.Clipper => (1_000_000_000L + recordNumber, 1),
        DbfLockScheme.VisualFoxPro when _withCdx => (0x7FFFFFFEL - recordNumber, 1),
        DbfLockScheme.VisualFoxPro => (0x40000000L + (long)(recordNumber - 1) * _recordLength + _headerLength, 1),
        _ => (HeaderByte - recordNumber, 1),
    };

    internal (long Offset, long Length)[] TableRanges => Scheme switch
    {
        DbfLockScheme.Clipper => [(1_000_000_001, 1_000_000_000)],
        DbfLockScheme.VisualFoxPro when _withCdx => [(0x7FFFFFFEL - 0x07FFFFFFL, 0x07FFFFFF)],
        DbfLockScheme.VisualFoxPro => [(0x40000001L, 0x3FFFFFFD)],
        _ => [(3_026_531_838, 1_000_000_000), (HeaderByte, 2)],
    };

    // ---- the kinds of lock --------------------------------------------------------------

    // timeout: how long this one call waits, instead of Timeout; nothing shared is changed for it.
    public DbfLock Record(int recordNumber, string purpose, TimeSpan? timeout = null) =>
        Take(RecordRange(recordNumber), DbfErrorCode.RecordLocked,
            $"Record {recordNumber} is locked by another program, so it can't be {purpose} right now.", timeout);

    public DbfLock Header(TimeSpan? timeout = null) =>
        Take(HeaderRange, DbfErrorCode.TableLocked, "Another program is changing this table's header (adding records or locking the whole table).", timeout);

    public DbfLock Append(TimeSpan? timeout = null) =>
        Take(AppendRange, DbfErrorCode.TableLocked, "Another program is adding records to this table.", timeout);

    /// <summary>Every record lock plus the header and append locks: nobody else can change the table.</summary>
    public DbfLock Table()
    {
        var taken = new List<DbfLock>();
        try
        {
            foreach (var range in TableRanges)
                taken.Add(Take(range, DbfErrorCode.TableLocked, "Another program has this table, or some of its records, locked."));
            taken.Add(Header());
            return new DbfLock(() =>
            {
                for (var i = taken.Count - 1; i >= 0; i--)
                    taken[i].Dispose();
            });
        }
        catch
        {
            for (var i = taken.Count - 1; i >= 0; i--)
                taken[i].Dispose();
            throw;
        }
    }

    /// <summary>An exclusive lock on any range of the file, for formats with their own lock positions.</summary>
    public DbfLock Range((long Offset, long Length) range, DbfErrorCode code, string message, TimeSpan? timeout = null) =>
        Take(range, code, message, timeout);

    /// <summary>
    /// The byte Jet holds in an .mdx while it reads or changes it. Its readers take it for moments at a
    /// time, one after another, so this looks again at once instead of after a pause they'd win every time.
    /// </summary>
    public DbfLock JetIndex(TimeSpan? timeout = null) =>
        Take((HeaderByte, 1), DbfErrorCode.TableLocked, "Another program is using this table's .mdx index.", timeout, contended: true);

    // ---- taking and releasing -----------------------------------------------------------

    private DbfLock Take((long Offset, long Length) range, DbfErrorCode code, string message, TimeSpan? timeout = null, bool contended = false)
    {
        var wait = timeout ?? Timeout;
        if (_file is null || _registry is null)
            return new DbfLock(() => { });
        if (RequireLocks && !Enforced)
            throw Unsupported(null);

        var timer = Stopwatch.StartNew();
        for (var attempt = 0; ; attempt++)
        {
            // Other tables in this process count as other programs: operating-system locks can't
            // tell them apart on Linux, so the registry does.
            if (_registry.TryClaim(this, range, out var needsOsLock))
            {
                if (!needsOsLock || !Enforced)
                    return new DbfLock(() => Release(range));
                if (TryOsLock(range))
                {
                    _registry.MarkOsLock(this, range);
                    return new DbfLock(() => Release(range));
                }
                _registry.Release(this, range);
            }

            if (timer.Elapsed >= wait)
                throw new DbfException(code, message,
                    $"Waited {wait.TotalSeconds:0.#} s. Try again in a moment, or raise LockTimeout if the other program holds locks for long.",
                    _path);
            if (!contended)
                Thread.Sleep(RetryDelay);
            else if (attempt < 20)
                Thread.Yield();
            else
                Thread.Sleep(1);
        }
    }

    private bool TryOsLock((long Offset, long Length) range)
    {
        try
        {
#pragma warning disable CA1416 // only reached when Enforced, which is false on macOS
            _file!.Lock(range.Offset, range.Length);
#pragma warning restore CA1416
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (PlatformNotSupportedException ex)
        {
            _unsupported = true;
            if (RequireLocks)
                throw Unsupported(ex);
            return true; // no OS locks here; the registry still coordinates this process
        }
    }

    private void Release((long Offset, long Length) range)
    {
        if (_registry!.Release(this, range) && Enforced)
        {
            try
            {
#pragma warning disable CA1416 // only reached for locks the OS granted, so never on macOS
                _file!.Unlock(range.Offset, range.Length);
#pragma warning restore CA1416
            }
            catch (IOException)
            {
                // Already released (the handle may be closing); nothing more to do.
            }
        }
        _registry.CloseDeferredIfIdle();
    }

    private DbfException Unsupported(Exception? inner) =>
        new(DbfErrorCode.LockingUnsupported, "This platform or file system can't lock part of a file, and RequireLocks is on.",
            "Writing safely next to another program needs byte-range locks: run on Windows (against the share) or Linux.", _path, inner);

    /// <summary>
    /// Closes a stream to a table file. On Linux, closing any handle to a file drops every lock this
    /// process holds on it, so while locks are held the close waits until they're all released.
    /// </summary>
    internal static void CloseWhenSafe(FileStream stream)
    {
        if (FileRegistry.TryGet(stream.Name) is { } registry)
            registry.CloseOrDefer(stream);
        else
            stream.Dispose();
    }

    /// <summary>
    /// <see cref="CloseWhenSafe"/> for any stream: a handle that took no lock itself (a reader, a
    /// probe, an open that failed) still drops the process's locks on its file when it closes.
    /// </summary>
    internal static void Close(Stream? stream)
    {
        if (stream is FileStream file)
            CloseWhenSafe(file);
        else
            stream?.Dispose();
    }

    /// <summary>
    /// An unshared open of a file that may be open in this process. While locks are held on it here
    /// it's refused without being tried: it would fail anyway, but off Windows a failed open closes
    /// its descriptor on the way out, and that close drops those locks. The look and the open happen
    /// under the file's gate, so no lock can be taken between them.
    /// </summary>
    internal static FileStream OpenUnshared(string path, Func<FileStream> open) =>
        OperatingSystem.IsWindows() ? open() : FileRegistry.For(path).OpenUnlessHeld(open);

    private const int SharingViolation = unchecked((int)0x80070020);

    /// <summary>Process-wide bookkeeping for one file: who holds which range, and handles waiting to close.</summary>
    private sealed class FileRegistry
    {
        private static readonly Dictionary<string, FileRegistry> All = new(StringComparer.Ordinal);
        private readonly object _gate = new();
        private readonly List<Holding> _held = [];
        private readonly List<FileStream> _deferred = [];

        private sealed class Holding(DbfLocks owner, long offset, long length)
        {
            public DbfLocks Owner { get; } = owner;
            public long Offset { get; } = offset;
            public long Length { get; } = length;
            public int Count { get; set; } = 1;
            public bool OsLock { get; set; }

            public bool Overlaps((long Offset, long Length) r) => Offset < r.Offset + r.Length && r.Offset < Offset + Length;
            public bool Contains((long Offset, long Length) r) => Offset <= r.Offset && r.Offset + r.Length <= Offset + Length;
            public bool Is((long Offset, long Length) r) => Offset == r.Offset && Length == r.Length;
        }

        public static FileRegistry For(string path)
        {
            var key = Key(path);
            lock (All)
            {
                if (!All.TryGetValue(key, out var registry))
                    All[key] = registry = new FileRegistry();
                return registry;
            }
        }

        public static FileRegistry? TryGet(string path)
        {
            lock (All)
                return All.GetValueOrDefault(Key(path));
        }

        private static string Key(string path)
        {
            var full = Path.GetFullPath(path);
            return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? full.ToUpperInvariant() : full;
        }

        public bool HeldBy(DbfLocks owner)
        {
            lock (_gate)
            {
                foreach (var h in _held)
                {
                    if (ReferenceEquals(h.Owner, owner))
                        return true;
                }
                return false;
            }
        }

        // Claims a range for owner. False when another owner in this process holds an overlapping
        // range. needsOsLock is false when owner already holds this range, or an OS lock covering it.
        public bool TryClaim(DbfLocks owner, (long Offset, long Length) range, out bool needsOsLock)
        {
            lock (_gate)
            {
                // Plain loops, not LINQ: every write claims ranges here, and closures over owner and
                // range would allocate on each one.
                needsOsLock = true;
                Holding? same = null;
                var covered = false;
                foreach (var h in _held)
                {
                    if (!ReferenceEquals(h.Owner, owner))
                    {
                        if (h.Overlaps(range))
                            return false;
                        continue;
                    }
                    if (same is null && h.Is(range))
                        same = h;
                    if (h.OsLock && h.Contains(range))
                        covered = true;
                }
                if (same is not null)
                {
                    same.Count++;
                    needsOsLock = false;
                    return true;
                }

                needsOsLock = !covered;
                _held.Add(new Holding(owner, range.Offset, range.Length));
                return true;
            }
        }

        public void MarkOsLock(DbfLocks owner, (long Offset, long Length) range)
        {
            lock (_gate)
            {
                for (var i = _held.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(_held[i].Owner, owner) && _held[i].Is(range))
                    {
                        _held[i].OsLock = true;
                        break;
                    }
                }
            }
        }

        // Returns true when the caller should release the operating-system lock for this range.
        public bool Release(DbfLocks owner, (long Offset, long Length) range)
        {
            lock (_gate)
            {
                for (var i = 0; i < _held.Count; i++)
                {
                    var holding = _held[i];
                    if (!ReferenceEquals(holding.Owner, owner) || !holding.Is(range))
                        continue;
                    if (--holding.Count > 0)
                        return false;
                    _held.RemoveAt(i);
                    return holding.OsLock;
                }
                return false;
            }
        }

        public FileStream OpenUnlessHeld(Func<FileStream> open)
        {
            lock (_gate)
            {
                if (_held.Count > 0)
                    throw new IOException("The file is being used by another process: this one, which holds locks on it through another table.", SharingViolation);
                return open();
            }
        }

        // Closed under the gate: a lock claimed between the look and the close would be dropped by it.
        public void CloseOrDefer(FileStream stream)
        {
            lock (_gate)
            {
                if (_held.Count == 0)
                    stream.Dispose();
                else if (!_deferred.Contains(stream))
                    _deferred.Add(stream);
            }
        }

        public void CloseDeferredIfIdle()
        {
            // Closed under the gate, like CloseOrDefer: a lock claimed while these close would be dropped.
            lock (_gate)
            {
                if (_held.Count != 0 || _deferred.Count == 0)
                    return;
                foreach (var stream in _deferred)
                    stream.Dispose();
                _deferred.Clear();
            }
        }
    }
}
