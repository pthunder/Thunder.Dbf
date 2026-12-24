//      tag header                              ProjectThunder :: Thunder.Dbf tests
//      | root | ... | 183 | ... |              Byte 20 of a tag's header moves on by one for every key added
//                      ^                       or removed. Jet's readers trust the index pages they remember
//                      184 after one insert    until it does, and crashed when Thunder.Dbf left it alone.

namespace Thunder.Dbf.Tests;

public sealed class MdxChangeCounterTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("thunder-mdx-counter-");
    private readonly string _path;

    public MdxChangeCounterTests()
    {
        _path = Path.Combine(_dir.FullName, "PEOPLE.DBF");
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

    private DbfTable OpenWritable(DbfLockScheme scheme = DbfLockScheme.Auto)
    {
        var table = DbfTable.Open(_path, writable: true);
        table.LockScheme = scheme;
        table.FlushWritesToDisk = false;
        return table;
    }

    private byte Counter(string tag)
    {
        var bytes = SharedFile.ReadAllBytes(Path.ChangeExtension(_path, ".MDX"));
        using var index = MdxIndex.Open(new MemoryStream(bytes));
        return bytes[index[tag].HeaderPage * 512 + 20];
    }

    // How far each tag's counter moves on, round the end of the byte.
    private (int ById, int ByName) Moves(Action change)
    {
        var (id, name) = (Counter("BYID"), Counter("BYNAME"));
        change();
        return ((byte)(Counter("BYID") - id), (byte)(Counter("BYNAME") - name));
    }

    // A program that sets no scheme gets it too: the counter is part of the file, not of the locking.
    [Theory]
    [InlineData(DbfLockScheme.Auto)]
    [InlineData(DbfLockScheme.Jet)]
    public void Every_key_added_or_removed_moves_its_tags_counter_by_one(DbfLockScheme scheme)
    {
        using var table = OpenWritable(scheme);
        Assert.Equal((1, 1), Moves(() => table.Append(900, "added")));
        Assert.Equal((0, 2), Moves(() => table.Update(4, 5, "changed"))); // one key out, one in; ID stays 5
        Assert.Equal((2, 2), Moves(() => table.Update(4, 905, "again")));
        Assert.Equal((0, 0), Moves(() => table.Delete(4))); // the keys of a deleted record stay
        Assert.Equal((44, 44), Moves(() => table.AppendRange(Enumerable.Range(0, 300).Select(i => new object?[] { 1000 + i, $"row{i}" })))); // 300 - 256
    }

    [Theory]
    [InlineData(255, 255)]
    [InlineData(256, 1)] // round to where it was, so one more
    [InlineData(257, 1)]
    [InlineData(512, 1)]
    public void A_batch_always_leaves_the_counter_moved(int rows, int moved)
    {
        using var table = OpenWritable();
        table.DeferIndexWrites = true;
        Assert.Equal((moved, moved), Moves(() =>
        {
            using (table.LockTable())
            {
                for (var i = 0; i < rows; i++)
                    table.Append(1000 + i, $"row{i}");
            }
        }));
    }

    [Theory]
    [InlineData(255, 10_000, 255)]
    [InlineData(256, 10_000, 1)]
    [InlineData(256, 100, 1)] // counted over the whole call, not commit by commit
    [InlineData(512, 256, 2)] // and one more at each commit
    [InlineData(511, 256, 2)] // back at the start, and one more would be the last commit's
    public void An_import_always_leaves_the_counter_moved(int rows, int commitEvery, int moved)
    {
        using var table = OpenWritable();
        Assert.Equal((moved, moved), Moves(() => table.AppendRange(Rows(rows), commitEvery)));
        Assert.Equal((1, 1), Moves(() => table.Append(5000, "one more")));
    }

    // The index stands still between commits, so that's where a reader finds the counter.
    [Theory]
    [InlineData(1024, 256)]
    [InlineData(511, 256)]
    [InlineData(512, 255)]
    [InlineData(300, 1)]
    [InlineData(1100, 257)]
    public void An_import_leaves_the_counter_moved_at_every_commit(int rows, int commitEvery)
    {
        using var table = OpenWritable();
        var seen = new List<byte>();
        table.AppendRange(Rows(rows).Select((row, i) =>
        {
            if (i % commitEvery == 0)
                seen.Add(Counter("BYID"));
            return row;
        }), commitEvery);
        seen.Add(Counter("BYID"));
        for (var i = 1; i < seen.Count; i++)
        {
            Assert.NotEqual(seen[0], seen[i]);
            Assert.NotEqual(seen[i - 1], seen[i]);
        }
    }

    [Fact]
    public void An_import_that_fails_partway_leaves_the_counter_moved()
    {
        using var table = OpenWritable();
        Assert.Equal((1, 1), Moves(() =>
            Assert.Throws<InvalidOperationException>(() => table.AppendRange(Rows(256).Concat(
                Enumerable.Range(0, 1).Select<int, object?[]>(_ => throw new InvalidOperationException("the source failed")))))));
        Assert.Equal(556, table.RecordCount);
    }

    [Fact]
    public void A_failed_import_leaves_nothing_behind_for_the_next_write()
    {
        using var table = DbfTable.Open(_path, writable: true, exclusive: true);
        table.FlushWritesToDisk = false;
        table.CreateIndexTag("ONCE", "name", unique: true);
        var commits = 0;
        table.CrashPoint = point =>
        {
            if (point == "committing" && ++commits > 1)
                throw new IOException("the disk is full");
        };
        Assert.Throws<IOException>(() => table.AppendRange(Rows(213), commitEvery: 212));
        table.CrashPoint = null;
        Assert.Equal(512, table.RecordCount);
        table.RebuildIndex(); // 512 keys, so the rebuild moves the counter by itself
        var once = Counter("ONCE");
        Assert.Equal((1, 1), Moves(() => table.Append(5000, "name5")));
        Assert.Equal(once, Counter("ONCE")); // it has that name already: no key changed, so the counter doesn't move
    }

    private static IEnumerable<object?[]> Rows(int count) => Enumerable.Range(0, count).Select(i => new object?[] { 1000 + i, $"row{i}" });

    [Fact]
    public void Keys_taken_out_count_towards_a_batchs_256_too()
    {
        using var table = OpenWritable();
        table.DeferIndexWrites = true;
        Assert.Equal((0, 1), Moves(() =>
        {
            using (table.LockTable())
            {
                for (var i = 0; i < 128; i++)
                    table.Update(i, i + 1, $"moved{i}");
            }
        }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(256)]
    [InlineData(300)]
    public void A_rebuild_and_a_pack_leave_the_counter_moved(int records)
    {
        using var table = DbfTable.Open(_path, writable: true, exclusive: true);
        table.FlushWritesToDisk = false;
        for (var i = records; i < 300; i++)
            table.Delete(i);
        var (id, name) = Moves(() => table.Pack());
        Assert.NotEqual(0, id);
        Assert.NotEqual(0, name);
        (id, name) = Moves(table.RebuildIndex);
        Assert.NotEqual(0, id);
        Assert.NotEqual(0, name);
    }

    // Keeps the file as it stood after each write.
    private sealed class RecordingStream : MemoryStream
    {
        public readonly List<(long Offset, byte[] After)> Writes = [];

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            var at = Position;
            base.Write(bytes.ToArray(), 0, bytes.Length);
            Writes.Add((at, ToArray()));
        }
    }

    // No lock keeps Jet's readers out of a single write, so its writes have to come in an order they can
    // live with: the counter once the tree is as it will be, and a page wiped only when nothing points at it.
    [Fact]
    public void The_counter_moves_after_the_tree_and_before_emptied_pages_are_wiped()
    {
        using var stream = new RecordingStream();
        stream.Write(SharedFile.ReadAllBytes(Path.ChangeExtension(_path, ".MDX")));
        using var index = MdxIndex.Open(stream, leaveOpen: true);
        var tag = index["BYID"];
        var counterAt = tag.HeaderPage * 512L + 20;
        var (splits, wipes) = (0, 0);

        void Check(Action change, int keysAfter, bool adding)
        {
            stream.Writes.Clear();
            var before = tag.OwnPages();
            change();
            var counted = Assert.Single(stream.Writes, w => w.Offset == counterAt);
            var at = stream.Writes.IndexOf(counted);
            splits += adding && at > 1 ? 1 : 0;
            wipes += !adding && at < stream.Writes.Count - 1 ? 1 : 0;
            using (var then = MdxIndex.Open(new MemoryStream(counted.After)))
                Assert.Equal(tag.OwnPages(), then["BYID"].OwnPages());
            // A reader that remembers the old tree may still follow it until the counter moves.
            Assert.All(before.Except(tag.OwnPages()), p => Assert.False(IsWiped(counted.After, p), $"page {p} was wiped before the counter moved"));
            if (adding)
                Assert.Equal(stream.Writes.Count - 1, at);
            foreach (var (_, after) in stream.Writes)
            {
                using var seen = MdxIndex.Open(new MemoryStream(after));
                var pages = seen["BYID"].OwnPages(); // throws for a page reached twice
                if (pages.Count > 1)
                    Assert.All(pages, p => Assert.False(IsWiped(after, p), $"page {p} is reachable but wiped"));
            }
            Assert.Equal(keysAfter, tag.CountKeys());
        }

        for (var i = 0; i < 300; i++)
            Check(() => tag.Insert(MdxKeys.EncodeNumeric(1000m + i, NumericKeyStyle.Jet), 5), 301 + i, adding: true);
        for (var i = 0; i < 300; i++)
            Check(() => Assert.True(tag.Remove(MdxKeys.EncodeNumeric(1000m + i, NumericKeyStyle.Jet), 5)), 599 - i, adding: false);
        for (var i = 1; i <= 299; i++)
            Check(() => Assert.True(tag.Remove(MdxKeys.EncodeNumeric((decimal)i, NumericKeyStyle.Jet), i)), 300 - i, adding: false);
        Assert.True(splits > 3 && wipes > 3, $"{splits} splits, {wipes} wipes");
        Assert.False(tag.Remove(MdxKeys.EncodeNumeric(1m, NumericKeyStyle.Jet), 1));

        // The first key in a tag that never had one: the flag that says it has keys goes first too.
        var name = index["BYNAME"];
        var flagAt = name.HeaderPage * 512L + 246;
        name.Clear();
        stream.Position = flagAt;
        stream.Write([0]);
        stream.Writes.Clear();
        name.Insert(new byte[20], 1);
        Assert.Contains(stream.Writes, w => w.Offset == flagAt);
        Assert.Equal(name.HeaderPage * 512L + 20, stream.Writes[^1].Offset);
    }

    [Fact]
    public void A_rebuild_moves_the_counter_before_it_wipes_the_pages_it_has_left_over()
    {
        using var stream = new RecordingStream();
        stream.Write(SharedFile.ReadAllBytes(Path.ChangeExtension(_path, ".MDX")));
        using var index = MdxIndex.Open(stream, leaveOpen: true);
        var tag = index["BYID"];
        var before = tag.OwnPages();
        stream.Writes.Clear();
        tag.Clear();
        var counted = Assert.Single(stream.Writes, w => w.Offset == tag.HeaderPage * 512L + 20);
        var left = before.Except(tag.OwnPages()).ToList();
        Assert.NotEmpty(left);
        Assert.All(left, p => Assert.False(IsWiped(counted.After, p)));
    }

    private static bool IsWiped(byte[] file, int page) =>
        BitConverter.ToInt32(file, page * 512) == 0 && BitConverter.ToInt32(file, page * 512 + 8) == 0;
}
