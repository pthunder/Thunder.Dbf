//      Jet reader          PEOPLE.MDX           ProjectThunder :: Thunder.Dbf tests
//      [ lock ] ---------> 4,026,531,838        Jet locks one byte of the .mdx while it reads or changes
//      reads the tree      [ or waits ]         it, and crashes on a half-changed index. Under the Jet
//      [ unlock ]  <------ Thunder.Dbf's turn   scheme Thunder.Dbf changes the file only while it has that byte.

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

    public static TheoryData<string> Writes => ["append", "append range", "update", "update fields", "delete", "batch"];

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

    [Theory]
    [MemberData(nameof(Writes))]
    public void A_write_waits_for_Jet_and_changes_nothing_when_it_cant_have_the_index(string kind)
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            var index = reader.ReadAll();
            var records = table.ReadAll().Select(r => (r.IsDeleted, r["ID"], r["NAME"])).ToList();
            using (reader.Lock())
            {
                var error = Assert.Throws<DbfException>(() => Write(table, kind));
                Assert.Equal(DbfErrorCode.TableLocked, error.Code);
            }
            Assert.Equal(index, reader.ReadAll());
            table.Refresh();
            Assert.Equal(records, table.ReadAll().Select(r => (r.IsDeleted, r["ID"], r["NAME"])));

            Write(table, kind); // the refusal left nothing behind: the same write goes through now
            Assert.True(reader.CanLock());
        }
        AssertInStep(kind switch { "append" or "batch" => 301, "append range" => 302, _ => 300 });
    }

    [Theory]
    [InlineData(DbfLockScheme.Dbase)]
    [InlineData(DbfLockScheme.Auto)]
    public void Only_the_Jet_scheme_takes_the_lock(DbfLockScheme scheme)
    {
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable(scheme);
        using (reader.Lock())
            Write(table, "append");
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
    public void A_long_import_leaves_the_index_to_Jet_while_it_reads_its_rows()
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            var free = 0;
            IEnumerable<object?[]> Rows()
            {
                for (var i = 0; i < 6; i++)
                {
                    free += reader.CanLock() ? 1 : 0;
                    yield return [910 + i, "row"];
                }
            }
            Assert.Equal(6, table.AppendRange(Rows(), commitEvery: 2));
            Assert.Equal(6, free);
        }
        AssertInStep(306);
    }

    [Fact]
    public void An_import_refused_partway_keeps_the_rows_it_had_committed()
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            DbfLock? held = null;
            IEnumerable<object?[]> Rows()
            {
                for (var i = 0; i < 4; i++)
                {
                    if (i == 2)
                        held = reader.Lock();
                    yield return [920 + i, "row"];
                }
            }
            Assert.Equal(DbfErrorCode.TableLocked, Assert.Throws<DbfException>(() => table.AppendRange(Rows(), commitEvery: 2)).Code);
            Assert.Equal(302, table.RecordCount);
            held!.Dispose();
            table.Append(930, "after");
        }
        AssertInStep(303);
    }

    [Theory]
    [InlineData(2)] // refused at a commit partway
    [InlineData(100)] // refused at the last one
    public void A_refused_commit_takes_its_rows_off_again_and_waits_only_once(int commitEvery)
    {
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable();
        table.LockTimeout = TimeSpan.FromSeconds(1);
        var before = SharedFile.ReadAllBytes(_path);
        DbfLock? held = null;
        IEnumerable<object?[]> Rows()
        {
            held = reader.Lock();
            yield return [960, "row"];
            yield return [961, "row"];
        }
        var timer = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(DbfErrorCode.TableLocked, Assert.Throws<DbfException>(() => table.AppendRange(Rows(), commitEvery)).Code);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(1.8), $"waited {timer.Elapsed}");
        held!.Dispose();
        Assert.Equal(before, SharedFile.ReadAllBytes(_path));
    }

    [Fact]
    public void An_append_after_a_refused_one_is_noted_in_the_journal()
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            table.UseJournal = true;
            DbfLock? held = null;
            IEnumerable<object?[]> Rows()
            {
                held = reader.Lock();
                yield return [970, "row"];
            }
            Assert.Throws<DbfException>(() => table.AppendRange(Rows()));
            held!.Dispose();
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

    [Fact]
    public void A_refused_append_leaves_no_note_and_keeps_rows_that_were_past_the_count()
    {
        using (var file = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            // Two whole rows another program hasn't counted yet, over the end-of-file mark.
            file.Position = file.Length - 1;
            file.Write(System.Text.Encoding.ASCII.GetBytes($" {980,10}{"theirs",-20} {981,10}{"theirs",-20}"));
        }
        var length = new FileInfo(_path).Length;
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable();
        table.UseJournal = true;
        DbfLock? held = null;
        IEnumerable<object?[]> Rows()
        {
            for (var i = 0; i < 4; i++)
            {
                held ??= reader.Lock();
                yield return [982 + i, "ours"];
            }
        }
        Assert.Equal(DbfErrorCode.TableLocked, Assert.Throws<DbfException>(() => table.AppendRange(Rows())).Code);
        held!.Dispose();
        Assert.Equal(length, new FileInfo(_path).Length);
        Assert.Equal(300, table.RecordCount);
        Assert.False(table.HasPendingJournal);
    }

    [Fact]
    public void A_buffered_index_stream_is_written_out_before_the_index_is_let_go()
    {
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable();
        using var stream = new FileStream(_mdx, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 65_536);
        using var index = MdxIndex.Open(stream);
        index.TableLocks = () => table.Locks;
        // Leaves are split and emptied on the way, so the last page written differs from change to change.
        for (var i = 0; i < 600; i++)
        {
            var key = MdxKeys.EncodeNumeric(1000m + i % 300, NumericKeyStyle.Jet);
            using (((IMaintainedIndex)index).Hold())
            {
                if (i < 300)
                    index["BYID"].Insert(key, 5);
                else
                    Assert.True(index["BYID"].Remove(key, 5));
            }
            var letGo = reader.ReadAll();
            stream.Flush();
            Assert.Equal(reader.ReadAll(), letGo);
        }
    }

    [Fact]
    public void After_going_on_without_the_lock_once_the_next_change_waits_for_it_again()
    {
        using var reader = new JetReader(_mdx);
        using var table = OpenWritable();
        using var file = new FileStream(_mdx, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
        using var index = MdxIndex.Open(file, leaveOpen: false);
        index.TableLocks = () => table.Locks;
        var patience = MdxIndex.LockPatience;
        try
        {
            MdxIndex.LockPatience = TimeSpan.FromMilliseconds(250);
            using (reader.Lock())
                Assert.Null(((IMaintainedIndex)index).Hold());
            MdxIndex.LockPatience = TimeSpan.FromSeconds(20);
            ((IMaintainedIndex)index).Hold()!.Dispose();
            var held = reader.Lock();
            var release = new Thread(() =>
            {
                Thread.Sleep(100);
                held.Dispose();
            });
            release.Start();
            using (var again = ((IMaintainedIndex)index).Hold())
                Assert.NotNull(again);
            release.Join();
        }
        finally
        {
            MdxIndex.LockPatience = patience;
        }
    }

    // The point of it all: whoever holds the byte never sees the file change, whatever is being written.
    [Fact]
    public void The_index_never_changes_while_a_reader_has_it()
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
                        // A write is one step to the reader: both tags have it, or neither does.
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
            for (var i = 0; i < 150; i++)
            {
                table.Append(1000 + i, $"new{i * 7919 % 1000}");
                table.Update(i, 2000 + i, $"moved{i * 31 % 1000}");
                table.Delete(i);
                Thread.Sleep(3); // a writer that never pauses can keep a polling reader out
                if (i % 25 == 0)
                {
                    table.DeferIndexWrites = true;
                    using (table.LockTable())
                    {
                        for (var j = 0; j < 40; j++)
                            table.Append(3000 + i * 40 + j, $"batch{j}");
                    }
                    table.DeferIndexWrites = false;
                }
            }
            records = table.RecordCount;
        }
        done.Cancel();
        reading.Join();
        Assert.Null(failure);
        Assert.True(looks > 5 && seen.Count > 5, $"{looks} looks saw {seen.Count} versions");
        AssertInStep(records);
    }

    // Jet looks for the byte about once a second, so a writer that kept it while its record went out and
    // the disk caught up kept Jet's readers out for as long as it went on writing (found on Windows).
    [Fact]
    public void The_index_is_free_while_a_write_does_anything_else()
    {
        using var reader = new JetReader(_mdx);
        using (var table = OpenWritable())
        {
            var points = new List<string>();
            table.CrashPoint = point =>
            {
                points.Add(point);
                Assert.True(reader.CanLock(), $"held at '{point}'");
            };
            table.Append(940, "added");
            table.Update(4, 941, "changed");
            table.Delete(5);
            foreach (var point in new[] { "appended record", "counted", "new keys", "record" })
                Assert.Contains(point, points);
        }
        AssertInStep(301);
    }

    // A program that hangs with the byte held, after a write has started: stopping there would leave a
    // record without its keys, so the write waits once and then goes on without it.
    [Theory]
    [InlineData("append")]
    [InlineData("update")]
    [InlineData("batch")]
    public void A_reader_that_hangs_partway_doesnt_leave_a_record_without_its_keys(string kind)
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
                    if (point is "counted" or "record")
                        held ??= reader.Lock();
                };
                var timer = System.Diagnostics.Stopwatch.StartNew();
                Write(table, kind);
                Assert.True(timer.Elapsed < TimeSpan.FromSeconds(3), $"waited {timer.Elapsed}"); // once, not once a change
                Assert.NotNull(held);

                table.CrashPoint = null;
                Assert.Equal(DbfErrorCode.TableLocked, Assert.Throws<DbfException>(() => table.Append(945, "refused")).Code); // the next write is refused before it starts
                held.Dispose();
                table.Append(946, "after");
            }
            AssertInStep(kind == "update" ? 301 : 302);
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
            table.Append(951, "next"); // finishes the note first, under the same lock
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
