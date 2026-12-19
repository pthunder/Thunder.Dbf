//    _
//   / |__     ProjectThunder :: Thunder.Dbf
//  /_   /     Bytes in, values out (and back again).
//    | /
//    |/
//
// +------+-----------------------+---------------------------+
// | type | on disk               | in .NET                   |
// +------+-----------------------+---------------------------+
// |  C   | text, space padded    | string (trailing trimmed) |
// | N  F | ASCII, right aligned  | decimal?                  |
// |  D   | YYYYMMDD              | DateOnly?                 |
// |  L   | T F Y N ?             | bool?                     |
// | MGPB | memo block, 10 ASCII  | int? (block number)       |
// +------+-----------------------+---------------------------+
// |  Visual FoxPro binary types, all little-endian           |
// +------+-----------------------+---------------------------+
// | MGP  | 4-byte block number   | int?                      |
// |  I   | int32                 | int                       |
// |  Y   | int64 / 10,000        | decimal                   |
// |  B   | IEEE double           | double                    |
// |  T   | Julian day + millis   | DateTime?                 |
// +------+-----------------------+---------------------------+
// |  ??  | whatever it is        | byte[] (untouched)        |
// +------+-----------------------+---------------------------+

using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Thunder.Dbf;

/// <summary>Converts field bytes to .NET values and back.</summary>
internal static class DbfValueCodec
{
    private const byte Space = (byte)' ';
    private const int JulianDayOfDayNumberZero = 1721426; // Julian day of 0001-01-01
    private const int MillisecondsPerDay = 86_400_000;
    private const decimal CurrencyScale = 10_000m;

    /// <summary>Fields whose bytes in the .dbf are only a pointer into the memo file.</summary>
    public static bool IsMemoField(DbfField field) => field.Type is 'M' or 'G' or 'P' || (field.Type == 'B' && field.Length == 10);

    // Visual FoxPro stores memo pointers as 4-byte integers; every other dialect uses 10 ASCII digits.
    private static bool IsBinaryMemo(DbfField field) => field.Type is 'M' or 'G' or 'P' && field.Length == 4;

    public static object? Decode(DbfField field, ReadOnlySpan<byte> raw, Encoding encoding)
    {
        if (IsBinaryMemo(field))
        {
            var block = BinaryPrimitives.ReadInt32LittleEndian(raw);
            return block <= 0 ? null : block;
        }

        switch (field.Type)
        {
            case 'I' when field.Length == 4:
                return BinaryPrimitives.ReadInt32LittleEndian(raw);

            case 'Y' when field.Length == 8:
                return BinaryPrimitives.ReadInt64LittleEndian(raw) / CurrencyScale;

            case 'B' when field.Length == 8:
                return BinaryPrimitives.ReadDoubleLittleEndian(raw);

            case 'T' when field.Length == 8:
            {
                var julianDay = BinaryPrimitives.ReadInt32LittleEndian(raw);
                if (julianDay == 0)
                    return null;
                var dayNumber = julianDay - JulianDayOfDayNumberZero;
                var millis = BinaryPrimitives.ReadInt32LittleEndian(raw[4..]);
                if (dayNumber < 0 || dayNumber > DateOnly.MaxValue.DayNumber || millis < 0 || millis >= MillisecondsPerDay)
                    throw new FormatException($"Field {field.Name} holds an impossible datetime (day {julianDay}, {millis} ms).");
                // DBF datetimes carry no time zone, so they come back as Unspecified wall-clock times.
                // Visual FoxPro keeps whole seconds and often stores one a millisecond short (03:42:47 as
                // 13,366,999 ms), which VFP and its OLE DB provider read as the second it meant. A time
                // within a millisecond of a whole second is that second; any other keeps its milliseconds.
                var offSecond = millis % 1000;
                if (offSecond is 1 or 999)
                {
                    millis += offSecond == 1 ? -1 : 1;
                    if (millis == MillisecondsPerDay)
                    {
                        if (dayNumber == DateOnly.MaxValue.DayNumber)
                            millis--; // no day after the last one: keep its last millisecond
                        else
                            (dayNumber, millis) = (dayNumber + 1, 0);
                    }
                }
                return DateOnly.FromDayNumber(dayNumber).ToDateTime(TimeOnly.FromTimeSpan(TimeSpan.FromMilliseconds(millis)));
            }

            case 'C':
                return encoding.GetString(raw).TrimEnd(' ', '\0');

            case 'N' or 'F':
            {
                var bytes = Trimmed(raw);
                if (bytes.Length == 0 || bytes.IndexOfAnyExcept((byte)'*') < 0)
                    return null;
                // Most values are plain ("-123.45"): parsed straight from the bytes, no strings. A
                // decimal holds any plain number of 28 digits or fewer exactly, so it needs no check.
                if (IsPlainDecimal(bytes) && decimal.TryParse(bytes, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
                    return plain;
                var text = Encoding.ASCII.GetString(bytes);
                // decimal when it holds the value exactly; otherwise double. decimal.TryParse rounds
                // quietly (1.5E-28 becomes 2E-28, 1E-100 becomes 0), so compare digits, not success.
                if (decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                    && SameDigits(text, number.ToString(CultureInfo.InvariantCulture)))
                    return number;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var asDouble))
                    return asDouble;
                throw new FormatException($"Field {field.Name} holds '{text}', which isn't a number.");
            }

            case 'D':
            {
                var bytes = Trimmed(raw);
                if (bytes.Length == 0 || bytes.SequenceEqual("00000000"u8))
                    return null;
                if (bytes.Length == 8)
                {
                    Span<char> digits = stackalloc char[8];
                    for (var i = 0; i < 8; i++)
                        digits[i] = bytes[i] < 0x80 ? (char)bytes[i] : '?'; // as Encoding.ASCII reads it
                    if (DateOnly.TryParseExact(digits, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                        return date;
                }
                throw new FormatException($"Field {field.Name} holds '{Encoding.ASCII.GetString(bytes)}', which isn't a YYYYMMDD date.");
            }

            case 'L':
                return (char)raw[0] switch
                {
                    'T' or 't' or 'Y' or 'y' => true,
                    'F' or 'f' or 'N' or 'n' => false,
                    _ => null,
                };

            case 'M' or 'G' or 'P' or 'B':
            {
                var bytes = Trimmed(raw);
                if (bytes.Length == 0)
                    return null;
                if (TryMemoBlock(raw, out var block))
                    return block == 0 ? null : block;
                throw new FormatException($"Field {field.Name} holds '{Encoding.ASCII.GetString(bytes)}', which isn't a memo block number.");
            }

            default:
                return raw.ToArray();
        }
    }

    public static void Encode(DbfField field, object? value, Span<byte> target, Encoding encoding)
    {
        if (IsBinaryMemo(field))
        {
            BinaryPrimitives.WriteInt32LittleEndian(target, value is null ? 0 : CheckedMemoBlock(field, value));
            return;
        }

        if ((field.Type == 'I' && field.Length == 4) || (field.Type is 'Y' or 'B' or 'T' && field.Length == 8))
        {
            EncodeBinary(field, value, target);
            return;
        }

        if (field.Type == '0')
        {
            // Visual FoxPro's _NullFlags: raw bits, zero when nothing is null. DbfTable sets the bits.
            target.Clear();
            if (value is byte[] flags && flags.Length == target.Length)
                flags.CopyTo(target);
            return;
        }

        target.Fill(Space);
        if (value is null)
        {
            if (field.Type == 'L')
                target[0] = (byte)'?';
            return;
        }

        switch (field.Type)
        {
            case 'C':
            {
                var text = value as string ?? Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                var encoded = StrictBytes(field, text, encoding);
                if (encoded.Length > target.Length)
                    throw new ArgumentException($"Field {field.Name} holds {target.Length} bytes; '{text}' needs {encoded.Length}.");
                encoded.CopyTo(target);
                break;
            }

            case 'N' or 'F':
            {
                WriteRightAligned(field, FormatNumber(field, value), target);
                break;
            }

            case 'D':
            {
                if (value is string text && string.IsNullOrWhiteSpace(text))
                    break; // empty text is a blank date, as it is a blank character field: blank, and not .NULL.
                var date = value switch
                {
                    DateOnly d => d,
                    DateTime dt => DateOnly.FromDateTime(dt),
                    DateTimeOffset dto => DateOnly.FromDateTime(dto.Date),
                    _ => throw new ArgumentException($"Field {field.Name} needs a DateOnly or DateTime, not {value.GetType().Name}."),
                };
                Encoding.ASCII.GetBytes(date.ToString("yyyyMMdd", CultureInfo.InvariantCulture), target);
                break;
            }

            case 'L':
                target[0] = value is bool b
                    ? (byte)(b ? 'T' : 'F')
                    : throw new ArgumentException($"Field {field.Name} needs a bool, not {value.GetType().Name}.");
                break;

            case 'M' or 'G' or 'P' or 'B':
            {
                WriteRightAligned(field, CheckedMemoBlock(field, value).ToString(CultureInfo.InvariantCulture), target);
                break;
            }

            default:
                if (value is not byte[] bytes || bytes.Length != target.Length)
                    throw new ArgumentException($"Field {field.Name} has type '{field.Type}', so it needs exactly {target.Length} raw bytes.");
                bytes.CopyTo(target);
                break;
        }
    }

    // Visual FoxPro has no blank for these types; null writes zeros, which VFP shows as 0 or an empty datetime.
    private static void EncodeBinary(DbfField field, object? value, Span<byte> target)
    {
        target.Clear();
        if (value is null)
            return;

        switch (field.Type)
        {
            case 'I':
                BinaryPrimitives.WriteInt32LittleEndian(target, Convert.ToInt32(value, CultureInfo.InvariantCulture));
                break;
            case 'Y':
                // Ten-thousandths, rounded half away from zero as Visual FoxPro 9 does: 1.00005 is 1.0001.
                var scaled = decimal.Round(ToDecimal(value) * CurrencyScale, MidpointRounding.AwayFromZero);
                BinaryPrimitives.WriteInt64LittleEndian(target, decimal.ToInt64(scaled));
                break;
            case 'B':
                BinaryPrimitives.WriteDoubleLittleEndian(target, Convert.ToDouble(value, CultureInfo.InvariantCulture));
                break;
            case 'T':
                if (value is string empty && string.IsNullOrWhiteSpace(empty))
                    break; // a blank datetime (zeros), and not .NULL.
                var moment = value switch
                {
                    DateTime dt => dt,
                    DateOnly d => d.ToDateTime(TimeOnly.MinValue),
                    DateTimeOffset dto => dto.DateTime,
                    _ => throw new ArgumentException($"Field {field.Name} needs a DateTime, not {value.GetType().Name}."),
                };
                // Whole days and milliseconds from integer ticks; sub-millisecond ticks are dropped, never rounded into tomorrow.
                BinaryPrimitives.WriteInt32LittleEndian(target, DateOnly.FromDateTime(moment).DayNumber + JulianDayOfDayNumberZero);
                BinaryPrimitives.WriteInt32LittleEndian(target[4..], (int)(moment.TimeOfDay.Ticks / TimeSpan.TicksPerMillisecond));
                break;
        }
    }

    // True when two numeric strings hold the same value: same sign, significant digits and magnitude.
    internal static bool SameDigits(string a, string b) => Normalize(a) == Normalize(b);

    private static (bool Negative, string Digits, int Exponent) Normalize(string text)
    {
        text = text.Trim();
        var negative = text.StartsWith('-');
        text = text.TrimStart('-', '+');
        var mark = text.IndexOfAny(['E', 'e']);
        var power = mark < 0 ? 0 : int.Parse(text[(mark + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = mark < 0 ? text : text[..mark];
        var point = mantissa.IndexOf('.');
        var digits = mantissa.Replace(".", "", StringComparison.Ordinal);
        var leading = digits.Length - digits.TrimStart('0').Length;
        var significant = digits[leading..].TrimEnd('0');
        if (significant.Length == 0)
            return (false, "", 0);
        return (negative, significant, (point < 0 ? mantissa.Length : point) + power - leading);
    }

    /// <summary>Encodes text, turning "this code page has no such character" into a clear error.</summary>
    public static byte[] StrictBytes(DbfField field, string text, Encoding encoding)
    {
        try
        {
            return encoding.GetBytes(text);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException($"Field {field.Name} can't store '{text}': {encoding.WebName} has no code for '{ex.CharUnknown}'. " +
                "Open the table with an encoding that has it, or change the text.", ex);
        }
    }

    /// <summary>Memo block numbers must be 1..int.MaxValue, the range every memo reader accepts.</summary>
    public static int CheckedMemoBlock(DbfField field, object value)
    {
        var block = Convert.ToInt64(value, CultureInfo.InvariantCulture);
        if (block is < 1 or > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(value), $"Field {field.Name} can't point at memo block {block}.");
        return (int)block;
    }

    /// <summary>
    /// A number as a decimal. A double or float that's a whole number is exactly that number: 123456792f
    /// prints as 1.2345679E+08, which is another record's ID. Any other is taken as the number it prints
    /// as (its shortest round-trip text: 1.23 is 1.23). .NET 11 converts a double to decimal exactly (1.23 becomes
    /// 1.2299999999999999822...), where earlier versions rounded to 15 digits; going through the text
    /// gives the number the caller wrote, on every runtime.
    /// </summary>
    internal static decimal ToDecimal(object value) => value switch
    {
        decimal d => d,
        double d when IsWholeLong(d) => (long)d,
        float f when IsWholeLong(f) => (long)f,
        double d => double.IsFinite(d)
            ? decimal.Parse(d.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
            : throw new OverflowException($"{d} has no decimal value."),
        float f => float.IsFinite(f)
            ? decimal.Parse(f.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
            : throw new OverflowException($"{f} has no decimal value."),
        _ => Convert.ToDecimal(value, CultureInfo.InvariantCulture),
    };

    private static bool IsWholeLong(double d) => Math.Abs(d) < 9.2e18 && d == Math.Truncate(d);

    private static string FormatNumber(DbfField field, object value)
    {
        if (value is double or float)
        {
            var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            if (!double.IsFinite(d))
                throw new ArgumentException($"Field {field.Name} can't store {d}.");
            if (Math.Abs(d) >= 7.9e28 || (d != 0 && Math.Abs(d) < 1e-28))
            {
                // Too big for decimal: scientific notation, as FoxPro writes it, at the most precision that fits.
                for (var digits = field.Length; digits >= 0; digits--)
                {
                    var scientific = d.ToString("0." + new string('#', digits) + "E+0", CultureInfo.InvariantCulture);
                    if (scientific.Length <= field.Length)
                        return scientific;
                }
                throw new OverflowException($"Field {field.Name} holds {field.Length} characters; {d} doesn't fit.");
            }
        }

        var number = ToDecimal(value);
        // Like FoxPro, a value whose whole part fits but whose decimals don't keeps as many decimals as
        // fit: N(10,2) stores 12345678.9 as "12345678.9". A whole part that doesn't fit still overflows.
        var text = number.ToString("F" + field.DecimalCount, CultureInfo.InvariantCulture);
        for (var decimals = field.DecimalCount - 1; text.Length > field.Length && decimals >= 0; decimals--)
            text = number.ToString("F" + decimals, CultureInfo.InvariantCulture);
        return text;
    }

    /// <summary>
    /// The block number in a memo field's bytes: four binary ones, or digits with blanks or NULs around
    /// them. False when there's none.
    /// </summary>
    internal static bool TryMemoBlock(ReadOnlySpan<byte> raw, out int block)
    {
        if (raw.Length == 4)
        {
            block = BinaryPrimitives.ReadInt32LittleEndian(raw);
            return true;
        }
        return int.TryParse(Trimmed(raw), NumberStyles.None, CultureInfo.InvariantCulture, out block);
    }

    // A field's bytes without the blanks and NULs around them, as the old text-based reads trimmed them.
    private static ReadOnlySpan<byte> Trimmed(ReadOnlySpan<byte> raw) => raw.Trim(" \0"u8);

    // An optional minus, then digits with at most one point: no exponent, no other characters, and
    // 28 digits or fewer, so a decimal holds it exactly.
    private static bool IsPlainDecimal(ReadOnlySpan<byte> text)
    {
        var digits = 0;
        var point = false;
        for (var i = text[0] == (byte)'-' ? 1 : 0; i < text.Length; i++)
        {
            var b = text[i];
            if (b is >= (byte)'0' and <= (byte)'9')
                digits++;
            else if (b == (byte)'.' && !point)
                point = true;
            else
                return false;
        }
        return digits is > 0 and <= 28;
    }

    private static void WriteRightAligned(DbfField field, string text, Span<byte> target)
    {
        if (text.Length > target.Length)
            throw new OverflowException($"Field {field.Name} holds {target.Length} characters; '{text}' doesn't fit.");
        Encoding.ASCII.GetBytes(text, target[(target.Length - text.Length)..]);
    }
}
