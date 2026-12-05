using System.Globalization;
using System.Text.RegularExpressions;
using DocAnon.Core.Detection;
using DocAnon.Core.Model;
using DocAnon.Core.Pseudonymization;

namespace DocAnon.Core.Quantities;

/// <summary>
/// Numbers written without a unit that repeat a value scaled elsewhere ("1.200 kg/h" in the text
/// and "1200" in a table without units). If one is scaled and the other is not, the pair gives the
/// secret factor away, so these numbers are scaled too.
/// </summary>
public static partial class OrphanNumbers
{
    [GeneratedRegex(@"(?:n[ºo°]\.?|n\.|p[áa]g\.?|p[áa]gina|page|p\.|rev\.?|item|fig\.?|figura|figure|tab\.?|tabela|table|anexo|norma|#)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceBeforeRx();

    [GeneratedRegex(@"^\s*[-−]?\d[\d.,  ]*\s*$")]
    private static partial Regex NumericCellRx();

    [GeneratedRegex(@"^\s*\|?\s*:?-{2,}")]
    private static partial Regex SeparatorRowRx();

    private static string Key(double value) => value.ToString("G9", CultureInfo.InvariantCulture);

    /// <summary>
    /// True for a number that is specific enough to be the same value as a scaled quantity: three
    /// significant digits or more, and not a year, a page, an item or the start of a date or a ratio.
    /// </summary>
    public static bool Eligible(string text, NumberToken n)
    {
        // The zeros that only pad the decimals do not make "5,00" a specific number.
        int padding = 0;
        for (int i = n.End - 1; padding < n.Style.Decimals && text[i] == '0'; i--) padding++;
        if (n.Style.SignificantDigits - padding < 3) return false;
        if (n.Length == 4 && n.Value is >= 1900 and <= 2100 && n.Value == Math.Floor(n.Value)) return false;
        if (n.End < text.Length)
        {
            char next = text[n.End];
            if (next is '%' or '°' or 'º' or 'ª') return false;
            if (next is '/' or ':' or '-' && n.End + 1 < text.Length && char.IsAsciiDigit(text[n.End + 1])) return false;
        }
        int from = Math.Max(0, n.Start - 12);
        return !ReferenceBeforeRx().IsMatch(text.AsSpan(from, n.Start - from));
    }

    /// <summary>The values that are being scaled, each with the dimension that scales it. A value seen with two dimensions is left out.</summary>
    private static Dictionary<string, (ScaleDimension Dimension, QuantityKind Kind, string Source)> References(DetectionContext ctx, IEnumerable<DetectedSpan> spans, EntityRegistry? registry)
    {
        var refs = new Dictionary<string, (ScaleDimension, QuantityKind, string)>(StringComparer.Ordinal);
        var ambiguous = new HashSet<string>(StringComparer.Ordinal);

        void Add(double value, ScaleDimension dimension, QuantityKind kind, string source)
        {
            string k = Key(value);
            if (ambiguous.Contains(k)) return;
            if (!refs.TryGetValue(k, out var existing)) refs[k] = (dimension, kind, source);
            else if (existing.Item1 != dimension)
            {
                refs.Remove(k);
                ambiguous.Add(k);
            }
        }

        foreach (var s in spans)
        {
            if (!s.Include || s.Action != SpanAction.Scale || s.Quantity is not { Dimension.IsScalable: true, Bare: false } q) continue;
            foreach (var n in q.Numbers) Add(n.Value, q.Dimension, q.Kind, s.Text);
        }
        if (registry is not null)
        {
            foreach (var (dimension, original) in registry.ScaledOriginals())
            {
                if (NumberText.TryParse(original, ctx.CommaIsDecimal, out double v, out _))
                    Add(v, dimension, dimension.Money != 0 ? QuantityKind.Monetary : QuantityKind.Extensive, "um número já escalado na sessão");
            }
        }
        return refs;
    }

    private sealed record Cell(NumberToken Number, int Table, int Row, int Column);

    /// <summary>The cells of Markdown tables that hold only a number.</summary>
    private static List<Cell> NumericCells(DetectionContext ctx)
    {
        var cells = new List<Cell>();
        string text = ctx.Text;
        int pos = 0, table = -1, row = 0;
        bool inTable = false;
        while (pos <= text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            if (nl < 0) nl = text.Length;
            string line = text[pos..nl];
            if (!line.TrimStart().StartsWith('|')) inTable = false;
            else
            {
                if (!inTable)
                {
                    inTable = true;
                    table++;
                    row = 0;
                }
                if (!SeparatorRowRx().IsMatch(line))
                {
                    int column = 0;
                    int bar = line.IndexOf('|');
                    while (bar >= 0)
                    {
                        int next = line.IndexOf('|', bar + 1);
                        if (next < 0) break;
                        string raw = line[(bar + 1)..next];
                        string trimmed = raw.Trim();
                        if (trimmed.Length > 0 && NumericCellRx().IsMatch(trimmed) && NumberText.TryParse(trimmed, ctx.CommaIsDecimal, out double v, out var style))
                        {
                            int lead = raw.Length - raw.TrimStart().Length;
                            cells.Add(new Cell(new NumberToken(pos + bar + 1 + lead, trimmed.Length, v, style), table, row, column));
                        }
                        column++;
                        bar = next;
                    }
                }
                row++;
            }
            pos = nl + 1;
        }
        return cells;
    }

    /// <summary>
    /// The spans for the numbers without a unit that must be scaled with the rest. In running text
    /// each number that repeats a scaled value becomes a span. In a table, a column or a row is
    /// scaled as a whole when two different numbers of it repeat scaled values of one dimension, so
    /// the table does not end up half scaled. A single coincidence in a table is left for the leak check.
    /// </summary>
    public static List<DetectedSpan> Find(DetectionContext ctx, IReadOnlyList<DetectedSpan> spans, EntityRegistry? registry = null)
    {
        var result = new List<DetectedSpan>();
        var refs = References(ctx, spans, registry);
        if (refs.Count == 0) return result;
        string text = ctx.Text;
        var taken = spans.Select(s => (s.Start, s.End)).OrderBy(s => s.Start).ToList();
        bool Free(NumberToken n) => !taken.Any(t => t.Start < n.End && n.Start < t.End);

        var done = new HashSet<int>();
        void Emit(NumberToken n, ScaleDimension dimension, QuantityKind kind, string note)
        {
            if (!done.Add(n.Start)) return;
            result.Add(new DetectedSpan(n.Start, n.Length, EntityType.QUANTIDADE, text.Substring(n.Start, n.Length), "quantidade", 0.6)
            {
                Quantity = new QuantityInfo([n], "", dimension, kind, Bare: true),
                Action = SpanAction.Scale,
                Note = note,
            });
        }

        // Tables first: a line or a column is decided as a whole.
        var cells = NumericCells(ctx).Where(c => Free(c.Number)).ToList();
        var inCells = cells.Select(c => c.Number.Start).ToHashSet();
        foreach (var group in cells.GroupBy(c => (c.Table, c.Column, Row: -1)).Concat(cells.GroupBy(c => (c.Table, Column: -1, c.Row))))
        {
            var members = group.ToList();
            var matching = members.Where(c => Eligible(text, c.Number) && refs.ContainsKey(Key(c.Number.Value))).ToList();
            var matches = matching.Select(c => refs[Key(c.Number.Value)]).ToList();
            if (matches.Count == 0 || matches.Any(m => m.Dimension != matches[0].Dimension)) continue;
            // The same value twice is one coincidence, not two.
            if (matching.Select(c => Key(c.Number.Value)).Distinct().Count() < 2) continue;
            string where = group.Key.Row < 0 ? "coluna" : "linha";
            foreach (var c in members)
                Emit(c.Number, matches[0].Dimension, matches[0].Kind, $"sem unidade; {where} com valores escalados em outro ponto");
        }

        foreach (var n in QuantityDetector.Numbers(text, ctx.CommaIsDecimal))
        {
            if (inCells.Contains(n.Start) || !Eligible(text, n) || !Free(n)) continue;
            if (refs.TryGetValue(Key(n.Value), out var r))
                Emit(n, r.Dimension, r.Kind, $"sem unidade; mesmo valor de {r.Source}");
        }
        return result;
    }

    /// <summary>
    /// The numbers of <paramref name="output"/> that still show the original value of a number the
    /// session scaled, outside quantities with a unit and outside <paramref name="scaled"/> regions.
    /// </summary>
    public static List<NumberToken> StillOriginal(DetectionContext output, EntityRegistry registry, IEnumerable<(int Start, int Length)>? scaled = null)
    {
        var found = new List<NumberToken>();
        var originals = new HashSet<string>(StringComparer.Ordinal);
        foreach (string original in registry.ScaledOriginals().Select(o => o.Original).Concat(registry.BareScaled().Select(b => b.Original)))
            if (NumberText.TryParse(original, output.CommaIsDecimal, out double v, out _)) originals.Add(Key(v));
        if (originals.Count == 0) return found;

        var skip = new QuantityDetector().Detect(output).Select(s => (s.Start, s.End))
            .Concat((scaled ?? []).Select(r => (r.Start, End: r.Start + r.Length)))
            .ToList();
        foreach (var n in QuantityDetector.Numbers(output.Text, output.CommaIsDecimal))
        {
            if (!Eligible(output.Text, n) || !originals.Contains(Key(n.Value))) continue;
            if (skip.Any(s => s.Start < n.End && n.Start < s.End)) continue;
            found.Add(n);
        }
        return found;
    }
}
