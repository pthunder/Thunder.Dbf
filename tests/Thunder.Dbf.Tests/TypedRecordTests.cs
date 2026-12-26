//      record  ->  new Change { Id = 2, User = "admin", Level = 1 }      ProjectThunder :: Thunder.Dbf tests
//      LINQ    ->  .Where(c => c.Id == 2)  -->  seek ID_TAG              Typed records and LINQ: the same answer
//                  .Where(c => c.Level > 0) -->  scan                    whether an index helps or not.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Thunder.Dbf.Tests;

public sealed class TypedRecordTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("thunder-typed-");
    private readonly string _path;

    public TypedRecordTests()
    {
        foreach (var file in new[] { "CHANGELOG.DBF", "CHANGELOG.DBT", "CHANGELOG.MDX" })
            File.Copy(Path.Combine(Fixtures.Root, "siemens-step7/siprom", file), Path.Combine(_dir.FullName, file));
        _path = Path.Combine(_dir.FullName, "CHANGELOG.DBF");
    }

    public void Dispose() => _dir.Delete(recursive: true);

    public enum Severity { Info = 0, Warning = 1, Error = 2 }

    public sealed class Change
    {
        public int Id { get; set; }
        public string? User { get; set; }
        [DbfField("LEVEL")] public Severity Severity { get; set; }
        public long? ObjectId { get; set; }
        public string? Event { get; set; }                // a memo
        [DbfRecordNumber] public int Recno { get; set; }
        [DbfDeleted] public bool Deleted { get; set; }
        [DbfIgnore] public string Note { get; set; } = "not a field";
        public string? NotAField { get; set; }            // plain extra property: ignored
    }

    [Fact]
    public void Records_read_as_objects_with_converted_values()
    {
        using var table = DbfTable.Open(_path);
        var all = table.ReadAll<Change>().ToList();

        Assert.Equal(table.ReadAll().Count(r => !r.IsDeleted), all.Count);
        var first = table.Read<Change>(0);
        Assert.Equal(Convert.ToInt32(table.Read(0)["ID"]), first.Id);
        Assert.Equal(table.Read(0)["USER"], first.User);
        Assert.Equal(1, first.Recno);
        Assert.Equal("not a field", first.Note);
        Assert.Null(first.NotAField);
    }

    public sealed class Indexed
    {
        public int Id { get; set; }
        public string? User { get; set; }
        [DbfRecordIndex] public int Index { get; set; }
    }

    public sealed class IndexedAndNumbered
    {
        [DbfRecordIndex] public long? Id { get; set; } // named after a field, but holds the index and is never written to it
        public string? User { get; set; }
        [DbfRecordNumber] public int Recno { get; set; }
    }

    [Fact]
    public void A_record_index_goes_straight_back_to_update_and_delete()
    {
        using var table = DbfTable.Open(_path, writable: true);
        table.Delete(0); // so a record's place among the live ones isn't its index
        var expected = table.ReadAll().Where(r => !r.IsDeleted).Select(r => (r.Index, Convert.ToInt32(r["ID"]))).ToList();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, table.ReadAll<Indexed>().Select(c => (c.Index, c.Id)));
        Assert.Equal(expected.Order(), table.AsQueryable<Indexed>().ToList().Select(c => (c.Index, c.Id)).Order());

        var (index, id) = expected[^1];
        var one = table.AsQueryable<Indexed>().Where(c => c.Id == id && c.Index == index).Single();
        Assert.Equal(one.Id, table.Read<Indexed>(one.Index).Id);
        one.User = "by index";
        table.UpdateRecord(one.Index, one);
        Assert.Equal("by index", table.Read(one.Index)["USER"]);
        table.Delete(one.Index);
        Assert.DoesNotContain(table.ReadAll<Indexed>(), c => c.Index == one.Index);
    }

    [Fact]
    public void A_record_index_and_number_work_side_by_side_and_neither_is_written()
    {
        using var table = DbfTable.Open(_path, writable: true);
        var id = table.Read(1)["ID"];
        var item = table.Read<IndexedAndNumbered>(1);
        Assert.Equal((1L, 2), (item.Id, item.Recno));
        item.Id = 77;
        table.UpdateRecord(1, item);
        Assert.Equal(id, table.Read(1)["ID"]);
    }

    [Fact]
    public void A_typo_in_DbfField_is_reported_not_ignored()
    {
        using var table = DbfTable.Open(_path);
        var error = Assert.Throws<ArgumentException>(() => table.ReadAll<Typo>().ToList());
        Assert.Contains("NOPE", error.Message);
    }

    public sealed class Typo
    {
        [DbfField("NOPE")] public int Id { get; set; }
    }

    [Fact]
    public void Objects_append_and_update_through_the_index()
    {
        using (var table = DbfTable.Open(_path, writable: true))
        {
            var index = table.AppendRecord(new Change { Id = 900, User = "typed", Severity = Severity.Error, ObjectId = 7 });
            var added = table.Read<Change>(index);
            Assert.Equal((900, "typed", Severity.Error), (added.Id, added.User, added.Severity));

            added.User = "renamed";
            table.UpdateRecord(index, added);
        }

        using var reopened = DbfTable.Open(_path);
        using var mdx = reopened.OpenProductionIndex()!;
        Assert.Equal("renamed", reopened.Seek(mdx["ID_TAG"], 900m)!["USER"]);
        Assert.Equal(4, reopened.Seek(mdx["USER_TAG"], "renamed")!.RecordNumber);
    }

    [Fact]
    public void An_equality_on_an_indexed_field_seeks_and_gives_the_scans_answer()
    {
        using var table = DbfTable.Open(_path);
        var objectId = table.Read<Change>(1).ObjectId;

        var query = table.AsQueryable<Change>().Where(c => c.ObjectId == objectId);
        Assert.StartsWith("seek CHANGELOG index tag OBJECTID_T for OBJECTID = ", query.Explain());
        Assert.Equal(table.ReadAll<Change>().Where(c => c.ObjectId == objectId).Select(c => c.Recno), query.Select(c => c.Recno).ToList());

        // ID_TAG is UNIQUE: it keeps one record per key, so seeking through it could miss rows.
        var id = table.Read<Change>(1).Id;
        Assert.StartsWith("scan", table.AsQueryable<Change>().Where(c => c.Id == id).Explain());

        var user = table.Read<Change>(0).User;
        var byUser = table.AsQueryable<Change>().Where(c => c.User == user && c.Severity >= Severity.Info);
        Assert.Contains("USER_TAG", byUser.Explain());
        Assert.Equal(table.ReadAll<Change>().Count(c => c.User == user), byUser.Count());
    }

    [Fact]
    public void Everything_else_scans_and_still_composes()
    {
        using var table = DbfTable.Open(_path);

        var query = table.AsQueryable<Change>().Where(c => c.Id > 0).OrderByDescending(c => c.Id).Select(c => c.Id);
        Assert.StartsWith("scan CHANGELOG", query.Explain());
        Assert.Equal(table.ReadAll<Change>().Where(c => c.Id > 0).OrderByDescending(c => c.Id).Select(c => c.Id), query.ToList());
        Assert.Equal(table.ReadAll<Change>().Max(c => c.Id), table.AsQueryable<Change>().Max(c => c.Id));
        Assert.False(table.AsQueryable<Change>().Any(c => c.Id == -1));
    }

    [Fact]
    public void A_condition_after_Skip_or_Select_isnt_used_to_seek()
    {
        using var table = DbfTable.Open(_path);
        var second = table.Read<Change>(1);

        // Where after Skip filters what's left after skipping. Seeking first would hand Skip only the
        // matching records, and Skip(1) would then throw away the very record we're looking for.
        var skipped = table.AsQueryable<Change>().Skip(1).Where(c => c.ObjectId == second.ObjectId);
        Assert.StartsWith("scan", skipped.Explain());
        Assert.Equal([2], skipped.Select(c => c.Recno).ToList());
    }

    [Fact]
    public void Deleted_records_are_left_out_of_seeks_and_scans()
    {
        using (var table = DbfTable.Open(_path, writable: true))
            table.Delete(0);

        using var reopened = DbfTable.Open(_path);
        var id = reopened.Read<Change>(0).Id;
        Assert.True(reopened.Read<Change>(0).Deleted);
        Assert.Empty(reopened.AsQueryable<Change>().Where(c => c.Id == id).ToList());
        Assert.DoesNotContain(reopened.AsQueryable<Change>().ToList(), c => c.Recno == 1);
    }

    // ---- cases where a seek could disagree with a scan (from an automated review) ------------

    public sealed class Narrow
    {
        [DbfField("OBJECTID")] public int ObjectId { get; set; }  // N(10,0) into int: may not fit, so no seek
        [DbfField("USER")] public string User { get; } = "fixed"; // get-only: never holds the field
        [DbfRecordNumber] public int Recno { get; set; }
    }

    [Fact]
    public void Lossy_or_unpopulated_properties_scan()
    {
        using var table = DbfTable.Open(_path);
        var objectId = (int)table.Read<Change>(0).ObjectId!.Value;

        Assert.StartsWith("scan", table.AsQueryable<Narrow>().Where(n => n.ObjectId == objectId).Explain());
        // A get-only property always reads "fixed", so a scan matches every live record; a seek on USER wouldn't.
        var fixedUser = table.AsQueryable<Narrow>().Where(n => n.User == "fixed");
        Assert.StartsWith("scan", fixedUser.Explain());
        Assert.Equal(table.ReadAll<Narrow>().Count(), fixedUser.Count());
    }

    public sealed class TwoViews
    {
        [DbfField("AMOUNT")] public decimal Exact { get; set; }   // mapped first, and exact enough to seek
        [DbfField("AMOUNT")] public int Rounded { get; set; }     // 1.4 reads as 1
    }

    [Fact]
    public void A_field_mapped_twice_seeks_only_through_the_property_that_holds_it_exactly()
    {
        var path = Path.Combine(_dir.FullName, "TWOVIEWS.DBF");
        using var table = DbfTable.Create(path, [DbfFieldDefinition.Numeric("AMOUNT", 6, 1)]);
        foreach (var amount in new[] { 1.4m, 1.0m, 2.0m })
            table.Append(amount);
        table.CreateIndexTag("AMOUNT", "AMOUNT");

        var exact = table.AsQueryable<TwoViews>().Where(v => v.Exact == 1.4m);
        Assert.StartsWith("seek", exact.Explain());
        Assert.Equal([1.4m], exact.Select(v => v.Exact).ToList());

        var rounded = table.AsQueryable<TwoViews>().Where(v => v.Rounded == 1);
        Assert.StartsWith("scan", rounded.Explain());
        Assert.Equal([1.4m, 1.0m], rounded.Select(v => v.Exact).ToList());
    }

    public sealed class Doubled
    {
        public int Id { get; set; }
        [DbfRecordIndex] public int Index { get; set; }
        [DbfRecordIndex] public long? Position { get; set; }
        [DbfRecordNumber] public int Recno { get; set; }
        [DbfRecordNumber] public long Number { get; set; }
        [DbfDeleted] public bool Deleted { get; set; }
        [DbfDeleted] public bool Gone { get; set; }
    }

    [Fact]
    public void Two_properties_with_the_same_record_attribute_are_both_filled()
    {
        using var table = DbfTable.Open(_path, writable: true);
        table.Delete(1);
        var item = table.Read<Doubled>(1);
        Assert.Equal((1, 1L, 2, 2L, true, true), (item.Index, item.Position, item.Recno, item.Number, item.Deleted, item.Gone));
    }

    [Fact]
    public void Values_that_arent_plain_constants_or_captured_variables_scan()
    {
        using var table = DbfTable.Open(_path);
        var users = new[] { table.Read<Change>(0).User };
        Assert.StartsWith("scan", table.AsQueryable<Change>().Where(c => c.User == users.First()).Explain());

        var user = users[0];
        Assert.Contains("USER_TAG", table.AsQueryable<Change>().Where(c => c.User == user).Explain());
    }

    [Fact]
    public void A_query_that_uses_the_table_twice_scans_and_keeps_both_halves()
    {
        using var table = DbfTable.Open(_path);
        var (a, b) = (table.Read<Change>(0).ObjectId, table.Read<Change>(1).ObjectId);
        var source = table.AsQueryable<Change>();

        var both = source.Where(c => c.ObjectId == a).Concat(source.Where(c => c.ObjectId == b));
        Assert.StartsWith("scan", both.Explain());
        Assert.Equal([1, 2], both.Select(c => c.Recno).ToList());
    }

    [Fact]
    public void A_single_result_that_is_an_array_comes_back_as_a_value()
    {
        using var table = DbfTable.Open(_path);
        int[] first = table.AsQueryable<Change>().Select(c => new[] { c.Id }).First();
        Assert.Equal([table.Read<Change>(0).Id], first);
    }

    [Fact]
    public void Blank_fields_read_as_the_default_into_value_type_properties()
    {
        var path = Path.Combine(_dir.FullName, "BLANKS.DBF");
        using var table = DbfTable.Create(path,
            [DbfFieldDefinition.Numeric("ID", 4), DbfFieldDefinition.Numeric("LEVEL", 1), DbfFieldDefinition.Date("SEEN"), DbfFieldDefinition.Logical("OK")]);
        table.Append(null, null, null, null);

        var blank = table.Read<Blank>(0);
        Assert.Equal((0, Severity.Info, default(DateTime), false), (blank.Id, blank.Level, blank.Seen, blank.Ok));
        Assert.Null(blank.Maybe);
    }

    [Fact]
    public void A_blank_field_into_a_struct_with_its_own_constructor_runs_it_as_before()
    {
        // 0.3.1 made the value with Activator.CreateInstance, so the struct's parameterless constructor ran.
        var path = Path.Combine(_dir.FullName, "BLANKS.DBF");
        using var table = DbfTable.Create(path, [DbfFieldDefinition.Numeric("ID", 4), DbfFieldDefinition.Numeric("CODE", 4)]);
        table.Append(1, null);

        var read = table.Read<WithCode>(0);
        Assert.Equal((1, 7), (read.Id, read.Code.Value));
    }

    public struct Code
    {
        public Code() => Value = 7;
        public int Value;
    }

    public sealed class WithCode
    {
        public int Id { get; set; }
        public Code Code { get; set; }
    }

    public sealed class Blank
    {
        public int Id { get; set; }
        public Severity Level { get; set; }
        public DateTime Seen { get; set; }
        public bool Ok { get; set; }
        [DbfField("ID")] public int? Maybe { get; set; }
    }

    [Fact]
    public void Trimmed_apps_are_told_what_typed_records_need_and_that_LINQ_needs_more()
    {
        // These attributes are what a trimmed or Native AOT app's build reads: typed records keep the
        // class's properties, and AsQueryable warns there instead of failing at run time.
        var typed = typeof(DbfTypedRecords);
        foreach (var name in new[] { nameof(DbfTypedRecords.Read), nameof(DbfTypedRecords.ReadAll), nameof(DbfTypedRecords.AppendRecord), nameof(DbfTypedRecords.UpdateRecord), nameof(DbfTypedRecords.AsQueryable) })
        {
            var t = typed.GetMethod(name)!.GetGenericArguments()[0];
            var kept = t.GetCustomAttribute<DynamicallyAccessedMembersAttribute>()!.MemberTypes;
            Assert.True(kept.HasFlag(DynamicallyAccessedMemberTypes.PublicProperties), name);
        }

        var queryable = typed.GetMethod(nameof(DbfTypedRecords.AsQueryable))!;
        Assert.Contains("ReadAll<T>()", queryable.GetCustomAttribute<RequiresUnreferencedCodeAttribute>()!.Message);
        Assert.NotNull(queryable.GetCustomAttribute<RequiresDynamicCodeAttribute>());
        Assert.Null(typed.GetMethod(nameof(DbfTypedRecords.ReadAll))!.GetCustomAttribute<RequiresUnreferencedCodeAttribute>());
    }
}
