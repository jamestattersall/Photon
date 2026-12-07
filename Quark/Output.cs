using System.Text;

namespace Quark;

/// <summary>Text written by type at screen column X, row Y. Bright: between fgnd and bgnd.</summary>
public sealed record ScreenSegment(int X, int Y, string Text, bool Bright);

/// <summary>
/// What type statements write on the view: positioned text segments. The cursor starts where the
/// previous run's output ended (or 0,3 after the view was refreshed), so the caller sets it.
/// </summary>
public sealed class ScreenOutput
{
    public const int Width = 80;
    public const int FirstRow = 3;

    public int X { get; set; }
    public int Y { get; set; } = FirstRow;
    public bool Bright { get; set; }

    /// <summary>type clear was used: the view and earlier output are blanked before Segments are drawn.</summary>
    public bool Cleared { get; private set; }

    public List<ScreenSegment> Segments { get; } = [];

    /// <summary>Writes at X on row Y. Text past the screen's edge (column 80) isn't shown; the cursor still moves past it.</summary>
    public void Write(string text)
    {
        if (text.Length == 0) return;
        int shown = Math.Min(text.Length, Width - X);
        if (shown > 0) Segments.Add(new ScreenSegment(X, Y, text[..shown], Bright));
        X += text.Length;
    }

    public void NewLine() { X = 0; Y++; }

    /// <summary>Clears to the end of the line without moving the cursor.</summary>
    public void ClearToEndOfLine()
    {
        if (X < Width) Segments.Add(new ScreenSegment(X, Y, new string(' ', Width - X), false));
    }

    public void Clear()
    {
        Segments.Clear();
        Cleared = true;
        X = 0;
        Y = FirstRow;
    }
}

/// <summary>run "SCRN" p1=view st=menu fl=flags: the screen to display for an entity.</summary>
public sealed record ScreenRequest(int ViewId, int MenuId, int Flags, int EntityId);

/// <summary>
/// A report: text written by report statements to one channel (report *n, ...; channel 0 without *),
/// on a grid of lines so x=/y=/tab positions work as they do on the screen.
/// </summary>
public sealed class ReportDocument(int channel)
{
    private readonly List<StringBuilder> _lines = [];

    public int Channel { get; } = channel;
    public string? Title { get; set; }
    public bool NoTitle { get; set; }
    public string? File { get; set; }
    /// <summary>Columns in a line (report width n, e.g. 132 or 512); text past it is cut off.</summary>
    public int Width { get; set; } = 80;

    /// <summary>report end was reached; later output on this channel starts a new report.</summary>
    public bool Closed { get; set; }

    public int X { get; set; }
    public int Y { get; set; }

    /// <summary>Writes at X on line Y. Text past the report's width (report width n; 80 by default) is cut off.</summary>
    public void Write(string text)
    {
        if (text.Length == 0) return;
        if (X >= Width)
        {
            X += text.Length;
            return;
        }
        int cut = Math.Max(0, X + text.Length - Width);   // the cursor still moves past the whole text
        if (cut > 0) text = text[..^cut];
        while (_lines.Count <= Y) _lines.Add(new StringBuilder());
        var line = _lines[Y];
        if (line.Length < X) line.Append(' ', X - line.Length);
        int overlap = Math.Min(text.Length, line.Length - X);
        if (overlap > 0) line.Remove(X, overlap);
        line.Insert(X, text);
        X += text.Length + cut;
    }

    public void NewLine()
    {
        while (_lines.Count <= Y) _lines.Add(new StringBuilder());
        X = 0;
        Y++;
    }

    /// <summary>The lines written so far, without the title (trailing spaces removed).</summary>
    public IReadOnlyList<string> Lines => [.. _lines.Select(l => l.ToString().TrimEnd())];

    /// <summary>The report's text: its title (unless notitle) then its lines.</summary>
    public string Text
    {
        get
        {
            var sb = new StringBuilder();
            if (!NoTitle && !string.IsNullOrWhiteSpace(Title)) sb.Append(Title).Append("\n\n");
            foreach (var line in _lines) sb.Append(line.ToString().TrimEnd()).Append('\n');
            return sb.ToString();
        }
    }
}

/// <summary>
/// A change a run "UPDT" update file asks for. NewRow 0: a value of the entity's own (row 1, record
/// 05); NewRow n: a value inserted in the n-th new row this run adds (records 06 and 07; TableId 0 when
/// a 07 came without an 06).
/// Not written to the database: Photon doesn't apply updates yet.
/// </summary>
public sealed record PendingUpdate(int EntityId, int TableId, int NewRow, int AttributeId, string Value);

/// <summary>Everything a run's type and report statements wrote.</summary>
public sealed class QuarkOutput
{
    public ScreenOutput Screen { get; } = new();
    public List<ReportDocument> Reports { get; } = [];

    /// <summary>Changes asked for by run "UPDT", in order.</summary>
    public List<PendingUpdate> Updates { get; } = [];

    /// <summary>The screen the last run "SCRN" displayed; the run waits there until the user continues.</summary>
    public ScreenRequest? View { get; set; }

    /// <summary>The open report for a channel, starting a new one if there is none.</summary>
    public ReportDocument Report(int channel)
    {
        var doc = Reports.LastOrDefault(r => r.Channel == channel);
        if (doc is null || doc.Closed)
        {
            doc = new ReportDocument(channel);
            Reports.Add(doc);
        }
        return doc;
    }
}
