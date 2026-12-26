//      CONTACT1.DBF                    class Contact
//     +------------+------------+      {
//     | COMPANY C  | ZIP  C     |  ==>     public string Company { get; set; }   (by name, any case)
//     | LASTDATE D | CREDIT N   |  ==>     [DbfField("LASTDATE")] public DateTime? LastCall { get; set; }
//     +------------+------------+          [DbfRecordNumber] public int Recno { get; set; }
//                                      }
//     ProjectThunder :: Thunder.Dbf
//     Records as plain C# objects: properties match fields by name, or by [DbfField], and values
//     are converted to the property's type (decimal to int, DateOnly to DateTime, and so on).

using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Thunder.Dbf;

/// <summary>Maps a property to the field with this name, when the names differ.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DbfFieldAttribute(string name) : Attribute
{
    /// <summary>The field's name in the table, in any case.</summary>
    public string Name { get; } = name;
}

/// <summary>Leaves a property out of reading and writing.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DbfIgnoreAttribute : Attribute;

/// <summary>
/// Receives the record's 1-based number (dBASE's RECNO()) when reading. Never written. For the 0-based index
/// that Read, UpdateRecord and Delete take, use <see cref="DbfRecordIndexAttribute"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DbfRecordNumberAttribute : Attribute;

/// <summary>
/// Receives the record's 0-based index when reading: the one Read, UpdateRecord, Delete and Recall take, one
/// less than <see cref="DbfRecordNumberAttribute"/>. Never written. A pack renumbers the records after a
/// deleted one, so read them again after it.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DbfRecordIndexAttribute : Attribute;

/// <summary>Receives the record's deletion mark when reading. Never written; use Delete or Recall.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class DbfDeletedAttribute : Attribute;

/// <summary>How one class maps onto one table's fields, worked out once per class and table layout.</summary>
internal sealed class DbfMapper<[DynamicallyAccessedMembers(DbfMapper.Members)] T> where T : class, new()
{
    private static readonly ConcurrentDictionary<string, DbfMapper<T>> Cache = new();

    private readonly (PropertyInfo Property, int Field)[] _fields;
    // Lists, so a class with two of a kind has both filled: one left at 0 would point at the first record.
    private readonly List<PropertyInfo> _recordNumbers = [];
    private readonly List<PropertyInfo> _recordIndexes = [];
    private readonly List<PropertyInfo> _deletedMarks = [];

    private DbfMapper(IReadOnlyList<DbfField> fields)
    {
        var mapped = new List<(PropertyInfo, int)>();
        foreach (var property in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.IsDefined(typeof(DbfIgnoreAttribute)) || property.GetIndexParameters().Length > 0)
                continue;
            if (property.IsDefined(typeof(DbfRecordNumberAttribute)))
            {
                _recordNumbers.Add(property);
                continue;
            }
            if (property.IsDefined(typeof(DbfRecordIndexAttribute)))
            {
                _recordIndexes.Add(property);
                continue;
            }
            if (property.IsDefined(typeof(DbfDeletedAttribute)))
            {
                _deletedMarks.Add(property);
                continue;
            }

            var explicitName = property.GetCustomAttribute<DbfFieldAttribute>()?.Name;
            var name = explicitName ?? property.Name;
            var index = IndexOf(fields, name);
            if (index < 0)
            {
                // A typo in [DbfField] is a bug worth hearing about; an extra plain property is just unmapped.
                if (explicitName is not null)
                    throw new ArgumentException($"{typeof(T).Name}.{property.Name} is mapped to field {explicitName}, but the table has no such field.");
                continue;
            }
            mapped.Add((property, index));
        }

        if (mapped.Count == 0)
            throw new ArgumentException($"No property of {typeof(T).Name} matches a field of the table. Name properties after fields, or use [DbfField(\"NAME\")].");
        _fields = [.. mapped];
    }

    public static DbfMapper<T> For(DbfTable table)
    {
        var layout = string.Join(",", table.Fields.Select(f => $"{f.Name}:{f.Type}:{f.Length}:{f.DecimalCount}:{f.IsSystem}"));
        return Cache.GetOrAdd(layout, _ => new DbfMapper<T>(table.Fields));
    }

    /// <summary>
    /// The field a property maps to, or -1, for the LINQ provider. Only properties that are set from
    /// the field when reading count: a get-only property never holds the field's value, so a seek on
    /// it could disagree with a scan.
    /// </summary>
    public int FieldOf(MemberInfo member) =>
        _fields.FirstOrDefault(f => f.Property.Name == member.Name && f.Property.DeclaringType == member.DeclaringType) is { Property: { CanWrite: true, CanRead: true } } hit
            ? hit.Field
            : -1;

    public T ToObject(DbfRecord record)
    {
        var item = new T();
        foreach (var (property, field) in _fields)
        {
            if (!property.CanWrite)
                continue;
            property.SetValue(item, Convert(record[field], property.PropertyType, property.Name));
        }
        foreach (var property in _recordNumbers)
            property.SetValue(item, Convert(record.RecordNumber, property.PropertyType, property.Name));
        foreach (var property in _recordIndexes)
            property.SetValue(item, Convert(record.Index, property.PropertyType, property.Name));
        foreach (var property in _deletedMarks)
            property.SetValue(item, record.IsDeleted);
        return item;
    }

    /// <summary>Values in field order for Append; unmapped fields are left empty.</summary>
    public object?[] ToValues(T item, IReadOnlyList<DbfField> fields)
    {
        var values = new object?[fields.Count];
        foreach (var (property, field) in _fields)
            values[field] = ToField(property.GetValue(item), fields[field]);
        return values;
    }

    /// <summary>Every mapped field by name, for UpdateFields.</summary>
    public Dictionary<string, object?> ToChanges(T item, IReadOnlyList<DbfField> fields)
    {
        var changes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (property, field) in _fields)
        {
            if (property.CanRead)
                changes[fields[field].Name] = ToField(property.GetValue(item), fields[field]);
        }
        return changes;
    }

    // Enums are stored as their number, as legacy code stored codes. A blank date or character reads
    // as the property type's default (0001-01-01, '\0'), which no record holds as a real value, so it
    // is written back as blank: reading a record and updating it leaves its blank fields blank.
    private static object? ToField(object? value, DbfField field) => value switch
    {
        Enum e => System.Convert.ChangeType(e, Enum.GetUnderlyingType(e.GetType()), CultureInfo.InvariantCulture),
        DateTime t when t == default => Blank(field, value),
        DateOnly d when d == default => Blank(field, value),
        DateTimeOffset o when o == default => Blank(field, value),
        '\0' => Blank(field, value),
        _ => value,
    };

    // In a field that can hold a Visual FoxPro .NULL., a null means .NULL., and a blank isn't one:
    // there the blank is written as empty text, which a character, date or datetime field takes as blank.
    private static object? Blank(DbfField field, object value) =>
        !field.IsNullable ? null : field.Type is 'C' or 'V' or 'D' or 'T' ? "" : value;

    private static int IndexOf(IReadOnlyList<DbfField> fields, string name)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (!fields[i].IsSystem && fields[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    /// <summary>Converts a field value to a property type: numbers between numeric types, dates both ways, text trimmed.</summary>
    internal static object? Convert(object? value, Type type, string property)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;
        if (value is null)
        {
            if (!type.IsValueType || Nullable.GetUnderlyingType(type) is not null)
                return null;
            return DbfMapper.Blank(type); // a blank field reads as the type's default
        }
        if (target.IsInstanceOfType(value))
            return value;

        try
        {
            return (value, target) switch
            {
                (DateOnly d, _) when target == typeof(DateTime) => d.ToDateTime(TimeOnly.MinValue),
                (DateOnly d, _) when target == typeof(DateTimeOffset) => new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                (DateTime t, _) when target == typeof(DateOnly) => DateOnly.FromDateTime(t),
                (_, _) when target.IsEnum => Enum.ToObject(target, System.Convert.ChangeType(value, Enum.GetUnderlyingType(target), CultureInfo.InvariantCulture)),
                (_, _) when target == typeof(string) => System.Convert.ToString(value, CultureInfo.InvariantCulture),
                (string s, _) when target == typeof(char) => s.Length > 0 ? s[0] : '\0',
                _ => System.Convert.ChangeType(value, target, CultureInfo.InvariantCulture),
            };
        }
        catch (Exception ex) when (ex is InvalidCastException or FormatException or OverflowException)
        {
            throw new InvalidCastException($"Can't put the {value.GetType().Name} value '{value}' into {typeof(T).Name}.{property} ({type.Name}).", ex);
        }
    }
}

internal static class DbfMapper
{
    // What a class mapped onto a table needs kept when an app is trimmed: the properties that match
    // fields, and the constructor Read uses. Annotating T this way keeps both for the class used.
    public const DynamicallyAccessedMemberTypes Members =
        DynamicallyAccessedMemberTypes.PublicProperties | DynamicallyAccessedMemberTypes.PublicParameterlessConstructor;

    private static readonly ConcurrentDictionary<Type, ConstructorInfo?> Constructors = new();

    /// <summary>
    /// What a blank field reads as into a non-nullable value-type property: <c>new T()</c>, as
    /// <see cref="Activator.CreateInstance(Type)"/> gave, so a struct's own parameterless constructor
    /// runs; zeroed storage for a struct that has none (every built-in type), as always.
    /// </summary>
    /// <remarks>
    /// A property's type can't carry trimming annotations, so a trimmed app keeps a struct's
    /// parameterless constructor only when something else asks for it (a <c>[DynamicDependency]</c>,
    /// say). When it's been trimmed away the struct reads as zeroed storage instead of failing.
    /// </remarks>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification =
        "The constructor is looked for, not required: when trimming removed it, the value is zeroed storage, which needs nothing kept.")]
    [UnconditionalSuppressMessage("Trimming", "IL2067", Justification =
        "Only value types get here, and GetUninitializedObject runs no constructor, so none needs keeping.")]
    public static object Blank(Type valueType) =>
        Constructors.GetOrAdd(valueType, t => t.GetConstructor(Type.EmptyTypes)) is { } constructor
            ? constructor.Invoke(null)
            : RuntimeHelpers.GetUninitializedObject(valueType);
}

/// <summary>Reading and writing records as plain C# objects.</summary>
/// <remarks>
/// Safe to trim and compile ahead of time (Native AOT, iOS): the class's public properties are kept
/// for you. <see cref="AsQueryable{T}"/> is the exception; see its remarks.
/// </remarks>
public static class DbfTypedRecords
{
    /// <summary>Reads one record as a <typeparamref name="T"/>.</summary>
    public static T Read<[DynamicallyAccessedMembers(DbfMapper.Members)] T>(this DbfTable table, int index) where T : class, new() =>
        DbfMapper<T>.For(table).ToObject(table.Read(index));

    /// <summary>Every live record as a <typeparamref name="T"/>, streamed in record order. Deleted records are skipped.</summary>
    public static IEnumerable<T> ReadAll<[DynamicallyAccessedMembers(DbfMapper.Members)] T>(this DbfTable table) where T : class, new()
    {
        var mapper = DbfMapper<T>.For(table);
        foreach (var record in table.ReadAll())
        {
            if (!record.IsDeleted)
                yield return mapper.ToObject(record);
        }
    }

    // AppendRecord and UpdateRecord, not Append and Update: DbfTable's own Append(params object?[])
    // would otherwise win overload resolution and treat the object as one field value.

    /// <summary>Appends <paramref name="item"/> and returns the new record's 0-based index. Unmapped fields are left blank.</summary>
    public static int AppendRecord<[DynamicallyAccessedMembers(DbfMapper.Members)] T>(this DbfTable table, T item) where T : class, new() =>
        table.Append(DbfMapper<T>.For(table).ToValues(item, table.Fields));

    /// <summary>
    /// Writes every mapped property of <paramref name="item"/> to record <paramref name="index"/>, through
    /// <see cref="DbfTable.UpdateFields"/>: unmapped fields keep whatever is on disk at that moment.
    /// </summary>
    public static void UpdateRecord<[DynamicallyAccessedMembers(DbfMapper.Members)] T>(this DbfTable table, int index, T item) where T : class, new() =>
        table.UpdateFields(index, DbfMapper<T>.For(table).ToChanges(item, table.Fields));

    /// <summary>
    /// A LINQ query over the table. Conditions like <c>c =&gt; c.Zip == zip</c> on a field with its own
    /// index tag become seeks; everything else runs in memory over a streamed scan. Deleted records are
    /// left out. Use <see cref="DbfQueryable.Explain"/> to see which happened.
    /// </summary>
    /// <remarks>
    /// Not for trimmed or ahead-of-time compiled apps (Native AOT, iOS): LINQ's queryable operators
    /// find their in-memory twins by reflection and may build generic code at run time. There, use
    /// <see cref="ReadAll{T}"/> with ordinary LINQ, or <see cref="DbfTable.Seek(MdxTag, object)"/> for an indexed lookup.
    /// </remarks>
    [RequiresUnreferencedCode(DbfQueryProvider.WhyNot)]
    [RequiresDynamicCode(DbfQueryProvider.WhyNot)]
    public static IQueryable<T> AsQueryable<[DynamicallyAccessedMembers(DbfMapper.Members)] T>(this DbfTable table) where T : class, new() =>
        new DbfQueryable<T>(new DbfQueryProvider<T>(table));
}
