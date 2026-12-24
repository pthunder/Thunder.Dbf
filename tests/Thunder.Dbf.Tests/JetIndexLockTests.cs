//      Jet reader          PEOPLE.MDX           ProjectThunder :: Thunder.Dbf tests
//      [ lock ] ---------> 4,026,531,838        Jet locks one byte of the .mdx while it reads or changes
//      reads the tree      [ or waits ]         it, and crashes on a half-written batch. Under the Jet
//      [ unlock ]  <------ a batch's turn       scheme Thunder.Dbf writes a batch only while it has that byte.
//                                               Single writes go by the change counter (MdxChangeCounterTests)
//                                               and take the byte only while a page splits, step by forced step.

namespace Thunder.Dbf.Tests;

public sealed class JetIndexLockTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("thunder-jet-mdx-");
    private readonly string _path;
    private readonly string _mdx;

    public JetIndexLockTests()
    {
        _path = Path.Combine(_dir.FullName, "PEOPLE.DBF");
        _mdx = Path.ChangeExtension(_path, ".MDX");
        using (var table = DbfTable.Create(_path, [DbfFieldDefinition.Numeric("ID", 10), DbfFieldDefinition.Character("NAME", 20)]))
        {
            table.FlushWritesToDisk = false;
            for (var i = 1; i <= 300; i++)
                table.Append(i, $"name{i}");
        }
        using (var table = DbfTable.Open(_path, writable: true, exclusive: true))
        {
            table.CreateIndexTag("BYID", "id");
            table.CreateIndexTag("BYNAME", "name");
        }
    }

    public void Dispose() => _dir.Delete(recursive: true);

    private DbfTable OpenWritable(DbfLockScheme scheme = DbfLockScheme.Jet)
    {
        var table = DbfTable.Open(_path, writable: true);
        table.LockScheme = scheme;
        table.LockTimeout = TimeSpan.FromMilliseconds(200);
        table.FlushWritesToDisk = false;
        return table;
    }

    // A Jet reader stands in as a second handle on the .mdx with its own locks.
    private sealed class JetReader(string mdx) : IDisposable
    {
        private readonly FileStream _file = new(mdx, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
        private DbfLocks? _locks;

        public DbfLock Lock(TimeSpan? timeout = null) =>
            (_locks ??= new DbfLocks(_file, _file.Name)).JetIndex(timeout ?? TimeSpan.FromSeconds(20));

        public bool CanLock()
        {
            try
            {
                Lock(TimeSpan.Zero).Dispose();
                return true;
            }
            catch (DbfException)
            {
                return false;
            }
        }

        public byte[] ReadAll()
        {
            var bytes = new byte[_file.Length];
            _file.Position = 0;
            _file.ReadExactly(bytes);
            return bytes;
        }

        public void Dispose() => DbfLocks.CloseWhenSafe(_file);
    }

    private void AssertInStep(int records)
    {
        using var table = DbfTable.Open(_path);
        using var index = table.OpenProductionIndex()!;
        Assert.Equal(records, table.RecordCount);
        Assert.Null(index.OutOfStep(table));
    }

    public static TheoryData<string> OrdinaryWrites => ["append", "append range", "update", "update fields", "delete"];

    private static void Write(DbfTable table, string kind)
    {
        switch (kind)
        {
            case "append":
                table.Append(900, "added");
                break;
            case "append range":
                table.AppendRange([[901, "added"], [902, "added too"]]);
                break;
            case "update":
                table.Update(4, 905, "changed");
                break;
            case "update fields":
                table.UpdateFields(4, new Dictionary<string, object?> { ["NAME"] = "changed" });
                break;
            case "delete":
                table.Delete(4);
                break;
            case "batch":
                table.DeferIndexWrites = true;
                using (table.LockTable())
                    table.Append(903, "added");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    // Jet's readers hold the byte much of the time, so a write that waited for it, or kept it, starved one of the two.
    [Theory]
    [MemberData(nameof(OrdinaryWrites))]
    public void An_ordinary_write_neither_waits_for_Jet_nor_keeps_it_out(string kind)
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            table.LockTimeout = TimeSpan.FromSeconds(5);
            var points = 0;
            table.CrashPoint = point =>
            {
                points++;
                Assert.True(reader.CanLock(), $"held at '{point}'");
            };
            Write(table, kind);
            Assert.True(points > 0);

            table.CrashPoint = null;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            using (reader.Lock())
                Write(table, kind == "delete" ? "update" : kind);
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(4), $"waited {timer.Elapsed}");
        }
        AssertInStep(kind switch { "append" => 302, "append range" => 304, _ => 300 });
    }

    [Fact]
    public void A_batch_that_cant_have_the_index_is_refused_before_it_starts()
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            var index = reader.ReadAll();
            var records = SharedFile.ReadAllBytes(_path);
            using (reader.Lock())
                Assert.Equal(DbfErrorCode.TableLocked, Assert.Throws<DbfException>(() => Write(table, "batch")).Code);
            Assert.Equal(index, reader.ReadAll());
            Assert.Equal(records, SharedFile.ReadAllBytes(_path));

            Write(table, "batch"); // the refusal left nothing behind: the same batch goes through now
            Assert.True(reader.CanLock());
        }
        AssertInStep(301);
    }

    [Theory]
    [InlineData(DbfLockScheme.Dbase)]
    [InlineData(DbfLockScheme.Auto)]
    public void Only_the_Jet_scheme_takes_the_lock(DbfLockScheme scheme)
    {
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable(scheme);
        using (reader.Lock())
            Write(table, "batch");
        Assert.Equal(301, table.RecordCount);
    }

    [Fact]
    public void A_batch_takes_the_index_only_to_write_it_at_the_end()
    {
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable();
        table.DeferIndexWrites = true;
        using (table.LockTable())
        {
            var index = reader.ReadAll();
            using (reader.Lock())
                table.Append(903, "added"); // only the .dbf changes until the batch ends
            Assert.True(reader.CanLock());
            Assert.Equal(index, reader.ReadAll());
        }
        Assert.True(reader.CanLock());

        // A table closed with its batch still open writes it, and lets the index go too.
        var abandoned = OpenWritable();
        abandoned.DeferIndexWrites = true;
        var batch = abandoned.LockTable();
        abandoned.Append(904, "added");
        abandoned.Dispose();
        batch.Dispose(); // the .dbf stays open until its last lock is let go
        Assert.True(reader.CanLock());
        AssertInStep(302);
    }

    [Fact]
    public void An_append_after_a_failed_import_is_noted_in_the_journal()
    {
        using (var table = OpenWritable())
        {
            table.UseJournal = true;
            table.CrashPoint = point =>
            {
                if (point == "committing")
                    throw new IOException("the disk is full");
            };
            Assert.Throws<IOException>(() => table.AppendRange([[970, "row"]]));
            table.CrashPoint = point =>
            {
                if (point == "counted")
                    throw new InvalidOperationException("killed");
            };
            Assert.Throws<InvalidOperationException>(() => table.Append(971, "counted, no keys"));
            Assert.True(table.HasPendingJournal);
        }
        using (var table = OpenWritable())
            table.Append(972, "next"); // finishes the noted one first
        AssertInStep(302);
    }

    // Whoever holds the byte never sees the file change while a batch is being written.
    [Fact]
    public void A_batch_never_changes_the_index_while_a_reader_has_it()
    {
        using var done = new CancellationTokenSource();
        Exception? failure = null;
        var looks = 0;
        var seen = new HashSet<string>();
        var reading = new Thread(() =>
        {
            try
            {
                using var reader = new JetReader(_mdx);
                while (!done.IsCancellationRequested)
                {
                    using (reader.Lock())
                    {
                        var first = reader.ReadAll();
                        Thread.Sleep(1);
                        // A batch puts its new pages past the end first; nothing points at them until it has the byte.
                        Assert.Equal(first, reader.ReadAll()[..first.Length]);
                        using var index = MdxIndex.Open(new MemoryStream(first));
                        // A batch is one step to the reader: both tags have it, or neither does.
                        Assert.Equal(index["BYID"].CountKeys(), index["BYNAME"].CountKeys());
                        seen.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(first)));
                    }
                    looks++;
                    Thread.Sleep(1);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        int records;
        using (var table = OpenWritable())
        {
            table.LockTimeout = TimeSpan.FromSeconds(20);
            reading.Start();
            table.DeferIndexWrites = true;
            for (var i = 0; i < 40; i++)
            {
                using (table.LockTable())
                {
                    for (var j = 0; j < 20; j++)
                        table.Append(3000 + i * 40 + j, $"batch{j}");
                    table.Update(i, 2000 + i, $"moved{i * 31 % 1000}");
                    table.Delete(i);
                }
                Thread.Sleep(3); // a writer that never pauses can keep a polling reader out
            }
            records = table.RecordCount;
        }
        done.Cancel();
        reading.Join();
        Assert.Null(failure);
        Assert.True(looks > 5 && seen.Count > 5, $"{looks} looks saw {seen.Count} versions");
        AssertInStep(records);
    }

    // A program that hangs with the byte held once a batch is under way: stopping there would leave its
    // records without their keys, so the batch waits, then goes on without it.
    [Fact]
    public void A_reader_that_hangs_partway_doesnt_leave_a_batch_without_its_keys()
    {
        var patience = MdxIndex.LockPatience;
        MdxIndex.LockPatience = TimeSpan.FromMilliseconds(300);
        try
        {
            using var reader = new JetReader(_mdx);
            using (var table = OpenWritable())
            {
                DbfLock? held = null;
                table.CrashPoint = point =>
                {
                    if (point == "counted")
                        held ??= reader.Lock();
                };
                Write(table, "batch");
                Assert.NotNull(held);

                table.CrashPoint = null;
                Assert.Equal(DbfErrorCode.TableLocked, Assert.Throws<DbfException>(() => Write(table, "batch")).Code); // the next one is refused before it starts
                held.Dispose();
                Write(table, "batch");
            }
            AssertInStep(302);
        }
        finally
        {
            MdxIndex.LockPatience = patience;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_batch_that_changed_no_key_doesnt_wait_for_the_index(bool delete)
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            table.DeferIndexWrites = true;
            var batch = table.LockTable();
            using var held = reader.Lock();
            if (delete)
                table.Delete(4);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            batch.Dispose();
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5), $"waited {timer.Elapsed}"); // LockPatience is 10
        }
        AssertInStep(300);
    }

    [Theory]
    [InlineData("pack")]
    [InlineData("rebuild")]
    [InlineData("create")]
    [InlineData("drop")]
    public void A_step_that_rewrites_the_index_is_refused_while_a_reader_has_it(string step)
    {
        using var reader = new JetReader(_mdx);
        using var table = DbfTable.Open(_path, writable: true, exclusive: true);
        table.LockScheme = DbfLockScheme.Jet;
        table.LockTimeout = TimeSpan.FromMilliseconds(200);
        table.Delete(0);
        var before = SharedFile.ReadAllBytes(_mdx);
        Action run = step switch
        {
            "pack" => () => table.Pack(),
            "rebuild" => table.RebuildIndex,
            "create" => () => table.CreateIndexTag("BYBOTH", "name + str(id, 10)"),
            _ => () => table.DropIndexTag("BYNAME"),
        };
        using (reader.Lock())
            Assert.Equal(DbfErrorCode.TableLocked, Assert.Throws<DbfException>(run).Code);
        Assert.Equal(before, SharedFile.ReadAllBytes(_mdx));
        run();
    }

    // A split forced to disk step by step leaves a reader time to meet it half done, which crashed Jet.
    [Theory]
    [InlineData(DbfLockScheme.Jet, true)]
    [InlineData(DbfLockScheme.Jet, false)] // unforced, holding the byte for every split shut the readers out
    [InlineData(DbfLockScheme.Dbase, true)]
    public void A_split_forced_to_disk_has_the_index_from_its_first_visible_step_to_its_last(DbfLockScheme scheme, bool forced)
    {
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable(scheme);
        using var file = new WatchedFile(_mdx, () => !reader.CanLock());
        using var index = MdxIndex.Open(file, leaveOpen: true);
        index.TableLocks = () => table.Locks;
        var counterAt = index["BYID"].HeaderPage * 512L + 20;
        var splits = 0;
        var before = reader.ReadAll();
        var (heldLooks, freeLooks) = (0, 0);
        index.ForcesWrites = () => // asked at each step of a split
        {
            if (!reader.CanLock())
                heldLooks++;
            else
            {
                freeLooks++;
                if (scheme == DbfLockScheme.Jet && forced)
                    Assert.Equal(Tree(before), Tree(reader.ReadAll())); // nothing a reader can reach has changed yet
            }
            return forced;
        };
        for (var i = 0; i < 1500; i++) // enough for interior nodes and the root to split too
        {
            var length = file.Length;
            file.Writes.Clear();
            index["BYID"].Insert(MdxKeys.EncodeNumeric(1000m + i * 7919 % 1500, NumericKeyStyle.Jet), 5);
            Assert.True(reader.CanLock());
            var split = file.Length > length;
            splits += split ? 1 : 0;
            // New pages go out before the byte is taken, and it's kept until the counter has moved.
            Assert.All(file.Writes.Where(w => w.Offset >= length), w => Assert.False(w.Held));
            Assert.Equal(counterAt, file.Writes[^1].Offset);
            Assert.Equal(split && forced && scheme == DbfLockScheme.Jet, file.Writes[^1].Held);
            before = reader.ReadAll();
        }
        Assert.True(splits > 20 && freeLooks > 20, $"{splits} splits, {freeLooks} looks");
        Assert.Equal(scheme == DbfLockScheme.Jet && forced, heldLooks > 20);

        static (string Pages, long Keys) Tree(byte[] file)
        {
            using var index = MdxIndex.Open(new MemoryStream(file));
            return (string.Join(",", index["BYID"].OwnPages()), index["BYID"].CountKeys());
        }
    }

    // Notes for each write whether the byte was held at the time.
    private sealed class WatchedFile(string path, Func<bool> held) : FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0)
    {
        public readonly List<(long Offset, bool Held)> Writes = [];

        public override void Write(ReadOnlySpan<byte> buffer) => Write(buffer.ToArray(), 0, buffer.Length);

        public override void Write(byte[] buffer, int offset, int count)
        {
            Writes.Add((Position, held()));
            base.Write(buffer, offset, count);
        }
    }

    [Fact]
    public void A_reader_that_hangs_holds_an_import_up_once_not_at_every_split()
    {
        var patience = MdxIndex.LockPatience;
        MdxIndex.LockPatience = TimeSpan.FromSeconds(2);
        try
        {
            using var reader = new JetReader(_mdx);
            using (var table = OpenWritable())
            {
                table.FlushWritesToDisk = true;
                var timer = System.Diagnostics.Stopwatch.StartNew();
                using (reader.Lock())
                    table.AppendRange(Enumerable.Range(0, 600).Select(i => new object?[] { 1000 + i, $"row{i}" }));
                Assert.True(timer.Elapsed >= TimeSpan.FromSeconds(1.9), $"waited {timer.Elapsed}"); // it waited
                Assert.True(timer.Elapsed < TimeSpan.FromSeconds(60), $"waited {timer.Elapsed}"); // 40-odd splits at 2 s each would be 90

                // That program is gone, and the next write waits for a reader that's only slow.
                var held = reader.Lock();
                var stillHeld = true;
                var release = new Thread(() =>
                {
                    Thread.Sleep(800);
                    Volatile.Write(ref stillHeld, false);
                    held.Dispose();
                });
                release.Start();
                table.AppendRange(Enumerable.Range(0, 60).Select(i => new object?[] { 2000 + i, $"more{i}" }));
                Assert.False(Volatile.Read(ref stillHeld), "it went on without waiting");
                release.Join();
            }
            AssertInStep(960);
        }
        finally
        {
            MdxIndex.LockPatience = patience;
        }
    }

    [Fact]
    public void Exclusive_steps_and_a_cut_off_writes_note_still_go_through()
    {
        using (var table = OpenWritable())
        {
            table.UseJournal = true;
            table.CrashPoint = point =>
            {
                if (point == "record")
                    throw new InvalidOperationException("killed");
            };
            Assert.Throws<InvalidOperationException>(() => table.Update(7, 950, "half"));
        }
        using (var table = OpenWritable())
            table.Append(951, "next"); // finishes the note first
        AssertInStep(301);

        using (var table = DbfTable.Open(_path, writable: true, exclusive: true))
        {
            table.LockScheme = DbfLockScheme.Jet;
            table.Delete(0);
            table.CreateIndexTag("BYBOTH", "name + str(id, 10)");
            table.DropIndexTag("BYBOTH");
            table.RebuildIndex();
            Assert.Equal(1, table.Pack());
        }
        AssertInStep(300);
    }
}
