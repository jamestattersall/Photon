using System.Globalization;

namespace Quark;

public enum QKind { Empty, Number, Text, Date, Time, Lookup, Bad }

/// <summary>
/// An untyped Quark value. Dates are Proton day numbers (days since 1860-01-01),
/// times are minutes since midnight, lookups carry their Id (#n in source) and name. Bad is the result of a failed conversion or
/// calculation: it is never equal to anything and is tested with bad().
/// </summary>
public sealed class QValue
{
    public static readonly DateOnly BaseDate = new(1860, 1, 1);
    public const int Earliest = 0;
    public const int Latest = ushort.MaxValue;

    public static readonly QValue Empty = new(QKind.Empty, 0, null);
    public static readonly QValue Bad = new(QKind.Bad, 0, null);
    public static readonly QValue True = Number(1);
    public static readonly QValue False = Number(0);

    public QKind Kind { get; }
    private readonly double _num;
    private readonly string? _text;

    private QValue(QKind kind, double num, string? text) { Kind = kind; _num = num; _text = text; }

    public static QValue Number(double n) => double.IsFinite(n) ? new(QKind.Number, n, null) : Bad;
    public static QValue Text(string? s) => s is null ? Empty : new(QKind.Text, 0, s);
    public static QValue Date(double dayNumber) => double.IsFinite(dayNumber) ? new(QKind.Date, Math.Floor(dayNumber), null) : Bad;
    public static QValue Date(DateOnly d) => new(QKind.Date, d.DayNumber - BaseDate.DayNumber, null);
    public static QValue Time(double minutes) => double.IsFinite(minutes) ? new(QKind.Time, minutes, null) : Bad;
    public static QValue Bool(bool b) => b ? True : False;
    public static QValue Lookup(int id, string? name) => new(QKind.Lookup, id, name);

    public bool IsBad => Kind == QKind.Bad;
    public bool IsEmpty => Kind == QKind.Empty || (Kind == QKind.Text && _text!.Length == 0);

    /// <summary>Raw number: the value itself, the day number of a date, minutes of a time or a lookup's Id.</summary>
    public double Num => _num;

    public bool IsTrue => Kind switch
    {
        QKind.Number or QKind.Date or QKind.Time or QKind.Lookup => _num != 0,
        QKind.Text => _text!.Trim().Length > 0 && !(TryParseNumber(_text, out double n) && n == 0),
        _ => false,
    };

    // ---- conversions ---------------------------------------------------------

    public bool TryNumber(out double n)
    {
        switch (Kind)
        {
            case QKind.Number: case QKind.Date: case QKind.Time: case QKind.Lookup: n = _num; return true;
            case QKind.Empty: n = 0; return true;
            case QKind.Text:
                if (_text!.Trim().Length == 0) { n = 0; return true; }
                return TryParseNumber(_text, out n);
            default: n = 0; return false;
        }
    }

    public QValue ToNumber() => TryNumber(out double n) ? Number(n) : Bad;

    public QValue ToDate()
    {
        switch (Kind)
        {
            case QKind.Date: return this;
            case QKind.Number: return Date(_num);
            case QKind.Text: return TryParseDate(_text!, out int d) ? Date(d) : Bad;
            default: return Bad;   // date("") is bad, so two missing dates are never equal
        }
    }

    public static bool TryParseNumber(string s, out double n) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out n);

    /// <summary>dd.mm.yy, dd.mm.yyyy (also / or - separated), yyyy-mm-dd, or a day number.</summary>
    public static bool TryParseDate(string s, out int dayNumber)
    {
        dayNumber = 0;
        s = s.Trim();
        if (s.Length == 0) return false;
        if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var iso))
        {
            dayNumber = iso.DayNumber - BaseDate.DayNumber;
            return true;
        }
        var parts = s.Split('.', '/', '-');
        if (parts.Length == 3 && int.TryParse(parts[0], out int d) && int.TryParse(parts[1], out int m) && int.TryParse(parts[2], out int y))
        {
            if (parts[2].Length <= 2) y = TwoDigitYear(y);
            if (y < 1 || m < 1 || m > 12 || d < 1 || d > DateTime.DaysInMonth(y, m)) return false;
            dayNumber = new DateOnly(y, m, d).DayNumber - BaseDate.DayNumber;
            return true;
        }
        if (int.TryParse(s, out int n)) { dayNumber = n; return true; }
        return false;
    }

    /// <summary>Two-digit years: up to 20 years ahead of now is this century, otherwise the last.</summary>
    public static int TwoDigitYear(int yy)
    {
        int y = 2000 + yy;
        return y > DateTime.Today.Year + 20 ? y - 100 : y;
    }

    public DateOnly AsDateOnly() => BaseDate.AddDays((int)_num);

    // ---- display ---------------------------------------------------------------

    /// <summary>Default text form: numbers without trailing zeros, dates dd.MM.yy, times hh:mm.</summary>
    public override string ToString() => Kind switch
    {
        QKind.Number => FormatNumber(_num),
        QKind.Text => _text!,
        QKind.Date => AsDateOnly().ToString("dd.MM.yy", CultureInfo.InvariantCulture),
        QKind.Time => $"{(int)_num / 60:00}:{(int)_num % 60:00}",
        QKind.Lookup => _text ?? "#" + (int)_num,
        _ => "",
    };

    public static string FormatNumber(double n) =>
        n == Math.Floor(n) && Math.Abs(n) < 1e15 ? ((long)n).ToString(CultureInfo.InvariantCulture)
                                                : n.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>
    /// The % operator. Dates: %10 = dd.MM.yyyy, %8 = dd.MM.yy. Numbers: %a.b = b decimal places
    /// (a = digits before the point), %a = integer showing its a most significant digits.
    /// </summary>
    public QValue Format(string spec)
    {
        if (Kind is QKind.Bad or QKind.Empty) return this;
        spec = spec.Trim();
        var parts = spec.Split('.');
        if (!int.TryParse(parts[0], out int width)) return Text(ToString());

        if (Kind == QKind.Date)
        {
            return Text(AsDateOnly().ToString(width >= 10 ? "dd.MM.yyyy" : "dd.MM.yy", CultureInfo.InvariantCulture));
        }
        if (Kind == QKind.Time) return Text(ToString());
        if (!TryNumber(out double n)) return this;   // non-numeric text is left as it is

        if (parts.Length > 1 && int.TryParse(parts[1], out int decimals))
        {
            // forms like %5.202 occur; their meaning is unknown, so the leading digit is used as the places
            while (decimals > 15) decimals /= 10;
            if (decimals > 9 && parts[1].Length > 1) decimals = parts[1][0] - '0';
            return Text(Math.Round(n, decimals, MidpointRounding.AwayFromZero).ToString("F" + decimals, CultureInfo.InvariantCulture));
        }
        string s = Math.Round(n, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
        int digits = s.StartsWith('-') ? s.Length - 1 : s.Length;
        if (width > 0 && digits > width) s = s[..(s.Length - (digits - width))];
        return Text(s);
    }

    // ---- comparison --------------------------------------------------------------

    /// <summary>Compares two values: numerically when both can be numbers (or dates), otherwise as text. Null if either is bad.</summary>
    public static int? Compare(QValue a, QValue b)
    {
        if (a.IsBad || b.IsBad) return null;
        if (a.IsEmpty && b.IsEmpty) return 0;
        // lookups: by Id against another lookup (#n) or a number, otherwise by name
        if (a.Kind == QKind.Lookup || b.Kind == QKind.Lookup)
        {
            QValue o = a.Kind == QKind.Lookup ? b : a;
            if (o.Kind is QKind.Lookup or QKind.Number) return a._num.CompareTo(b._num);
            if (o.IsEmpty) return a.Kind == QKind.Lookup ? 1 : -1;
            return string.Compare(a.ToString().TrimEnd(), b.ToString().TrimEnd(), StringComparison.OrdinalIgnoreCase);
        }
        // a missing value compared with text ("") is compared as text, so var(n) <> "" tests for a value
        if (a.IsEmpty && b.Kind == QKind.Text) return string.Compare("", b._text, StringComparison.OrdinalIgnoreCase);
        if (b.IsEmpty && a.Kind == QKind.Text) return string.Compare(a._text, "", StringComparison.OrdinalIgnoreCase);

        if (a.Kind == QKind.Date || b.Kind == QKind.Date)
        {
            QValue da = a.Kind == QKind.Number || a.IsEmpty ? a : a.ToDate();
            QValue db = b.Kind == QKind.Number || b.IsEmpty ? b : b.ToDate();
            if (!da.IsBad && !db.IsBad) return da.TryNumber(out double x) && db.TryNumber(out double y) ? x.CompareTo(y) : null;
        }
        if (a.TryNumber(out double na) && b.TryNumber(out double nb)
            && !(a.Kind == QKind.Text && b.Kind == QKind.Text && !(IsNumeric(a._text!) && IsNumeric(b._text!))))
        {
            return na.CompareTo(nb);
        }
        return string.Compare(a.ToString().TrimEnd(), b.ToString().TrimEnd(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNumeric(string s) => TryParseNumber(s, out _);
}
