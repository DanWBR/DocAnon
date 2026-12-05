using DocAnon.Core.Model;
using DocAnon.Core.Profiles;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Quantities;
using DocAnon.Core.Text;

namespace DocAnon.Core.Detection;

/// <summary>Runs all detectors and keeps one span per region of text.</summary>
public sealed class DetectionPipeline
{
    private readonly List<IDetector> _detectors = [];
    private readonly List<IAsyncDetector> _asyncDetectors = [];

    public DetectionPipeline Add(IDetector d)
    {
        _detectors.Add(d);
        return this;
    }

    public DetectionPipeline Add(IAsyncDetector d)
    {
        _asyncDetectors.Add(d);
        return this;
    }

    /// <summary>The regex, tag, quantity and profile detectors, which do not need any model.</summary>
    public static DetectionPipeline CreateDefault() => new DetectionPipeline()
        .Add(new DictionaryDetector())
        .Add(new PersonalDataDetector())
        .Add(new TagDetector())
        .Add(new QuantityDetector())
        .Add(new FirstNameDetector());

    /// <summary>The session's registry, when there is one. Its scaled numbers are searched without a unit too.</summary>
    public EntityRegistry? SessionRegistry { get; set; }

    public IReadOnlyList<IDetector> Detectors => _detectors;
    public IReadOnlyList<IAsyncDetector> AsyncDetectors => _asyncDetectors;

    public List<DetectedSpan> Run(DetectionContext ctx)
    {
        var all = _detectors.SelectMany(d => d.Detect(ctx)).ToList();
        return Propagate(ctx, WithOrphanNumbers(ctx, Resolve(all, ctx.Profile)));
    }

    /// <summary>
    /// Checks spans that were detected earlier against what the session knows now: the names and
    /// the scaled numbers that came from documents read afterwards.
    /// </summary>
    public static List<DetectedSpan> WithSession(DetectionContext ctx, IEnumerable<DetectedSpan> spans, EntityRegistry registry)
    {
        var merged = Resolve(spans.Concat(new SessionTermsDetector(registry).Detect(ctx)), ctx.Profile);
        merged.AddRange(OrphanNumbers.Find(ctx, merged, registry));
        merged.Sort((a, b) => a.Start.CompareTo(b.Start));
        return Propagate(ctx, merged);
    }

    private List<DetectedSpan> WithOrphanNumbers(DetectionContext ctx, List<DetectedSpan> spans)
    {
        var orphans = OrphanNumbers.Find(ctx, spans, SessionRegistry);
        if (orphans.Count == 0) return spans;
        spans.AddRange(orphans);
        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        return spans;
    }

    /// <summary>
    /// Every value that will be replaced by a marker is searched in the whole text, so a name that
    /// NER found once is also replaced where NER missed it.
    /// </summary>
    public static List<DetectedSpan> Propagate(DetectionContext ctx, List<DetectedSpan> spans)
    {
        UnifyTypes(spans);
        var extra = new List<DetectedSpan>();
        var removed = new HashSet<DetectedSpan>();
        // A span that is itself another way of writing a name does not seed: the name it came from does.
        var seeds = spans
            .Where(s => s.Include && s.Action == SpanAction.Pseudonymize && s.EntityText is null && !s.Derived && s.Text.Trim().Length >= 3)
            .GroupBy(s => TextFold.Key(s.Text))
            .Select(g => g.First())
            .OrderByDescending(s => s.Length);
        bool lineHyphens = NameForms.HasLineHyphens(ctx.Folded);
        var found = new HashSet<(int, int)>();
        foreach (var seed in seeds)
        {
            string seedKey = TextFold.Key(seed.Text);
            foreach (var form in NameForms.For(seed.Type, seed.Text, derived: true, lineHyphens))
            {
                foreach (System.Text.RegularExpressions.Match m in NameForms.Find(form, ctx.Text, ctx.Folded))
                {
                    int start = m.Index, end = m.Index + m.Length;
                    if (found.Contains((start, m.Length))) continue;
                    var clashes = spans.Where(s => s.Start < end && start < s.End).ToList();
                    if (clashes.Any(c => c.Detector == "manual" || c.Validated)) continue;
                    // A propagated span is born checked, so an unchecked one was unchecked in review.
                    if (clashes.Any(c => !c.Include && c.Detector == "propagacao")) continue;
                    // An unchecked or kept span (a low-score NER hit, a generic tag) gives way to a known entity.
                    // Checked spans give way only when the name covers them all, as in a name that a
                    // line break split in two ("João Carlos" and "Silva").
                    var active = clashes.Where(c => c.Include && c.Action != SpanAction.Keep).ToList();
                    bool covers = form.Kind != NameFormKind.Surname && active.All(c => c.Start >= start && c.End <= end && c.Length < m.Length);
                    if (active.Count > 0 && !covers) continue;
                    foreach (var c in clashes) removed.Add(c);
                    found.Add((start, m.Length));
                    string surface = ctx.Text.Substring(start, m.Length);
                    bool surname = form.Kind == NameFormKind.Surname;
                    extra.Add(new DetectedSpan(start, m.Length, seed.Type, surface, "propagacao", seed.Score)
                    {
                        Note = surname ? $"sobrenome de {seed.Text.Trim()}" : "mesma entidade encontrada em outro ponto do documento",
                        EntityText = surname || TextFold.Key(surface) == seedKey ? null : seed.Text.Trim(),
                        Derived = surname,
                    });
                }
            }
        }
        if (extra.Count == 0) return spans;
        return Resolve(spans.Where(s => !removed.Contains(s)).Concat(extra), ctx.Profile);
    }

    /// <summary>
    /// Gives one type to every span with the same text, so "Braskem" does not become an EMPRESA
    /// marker in one sentence and a LOCAL marker in another. The type comes from the checked spans
    /// of the strongest detector, then from the type that appears most often, then from the score.
    /// </summary>
    public static void UnifyTypes(IReadOnlyList<DetectedSpan> spans)
    {
        var groups = spans
            .Where(s => s.Action == SpanAction.Pseudonymize && EntityTypeInfo.IsNamed(s.Type))
            .GroupBy(s => TextFold.Key(s.Text));
        foreach (var g in groups)
        {
            var members = g.ToList();
            if (members.All(s => s.Type == members[0].Type)) continue;
            var voters = members.Any(s => s.Include) ? members.Where(s => s.Include).ToList() : members;
            var type = voters
                .GroupBy(s => s.Type)
                .OrderBy(t => t.Min(Priority))
                .ThenByDescending(t => t.Count())
                .ThenByDescending(t => t.Max(s => s.Score))
                .ThenBy(t => t.Min(s => s.Start))
                .First().Key;
            foreach (var s in members) s.Type = type;
        }
    }

    public async Task<List<DetectedSpan>> RunAsync(DetectionContext ctx, IProgress<(string Stage, double Fraction)>? progress = null, CancellationToken ct = default)
    {
        var all = new List<DetectedSpan>();
        foreach (var d in _detectors)
        {
            ct.ThrowIfCancellationRequested();
            all.AddRange(d.Detect(ctx));
        }
        foreach (var d in _asyncDetectors)
        {
            ct.ThrowIfCancellationRequested();
            var p = progress is null ? null : new Progress<double>(f => progress.Report((d.Id, f)));
            all.AddRange(await d.DetectAsync(ctx, p, ct).ConfigureAwait(false));
        }
        return Propagate(ctx, WithOrphanNumbers(ctx, Resolve(all, ctx.Profile)));
    }

    private static int Priority(DetectedSpan s) => s.Detector switch
    {
        "manual" => 0,
        _ when s.Validated => 1,
        _ when s.Derived => 6,
        "perfil" or "sessao" or "propagacao" => 2,
        "regex" => 3,
        "tag" => 4,
        "quantidade" => 5,
        "ner" or "nomes" => 6,
        "llm" => 7,
        _ => 8,
    };

    /// <summary>
    /// Drops exceptions from the profile and resolves overlaps: manual marks win, then validated
    /// identifiers, profile terms, regex rules, tags, quantities, NER and LLM suggestions. Inside the
    /// same tier the longer span wins, then the higher score.
    /// </summary>
    public static List<DetectedSpan> Resolve(IEnumerable<DetectedSpan> candidates, CompanyProfile? profile = null)
    {
        var exceptions = new HashSet<string>((profile?.Exceptions ?? []).Select(TextFold.Key));
        var kept = TechnicalTerms.Filter(candidates).Where(s => !exceptions.Contains(TextFold.Key(s.Text))).ToList();

        // A known name gives way when it sits inside something longer that will be replaced as a
        // whole: a surname inside the full name that NER found ("Mendes" in "Carlos Eduardo Mendes"),
        // or a name inside an e-mail address. Otherwise the rest of the name or of the address would stay.
        var wholes = kept
            .Where(o => o.Include && o.Action == SpanAction.Pseudonymize && (o.Type == EntityType.EMAIL || o.Type == EntityType.PESSOA && o.Detector is "ner" or "nomes"))
            .ToList();
        if (wholes.Count > 0)
        {
            kept.RemoveAll(s => s.Detector is "sessao" or "propagacao" or "perfil" && wholes.Any(o =>
                o.Start <= s.Start && o.End >= s.End && o.Length > s.Length && (o.Type == EntityType.EMAIL || s.Type == EntityType.PESSOA)));
        }

        var ordered = kept
            .OrderBy(Priority)
            .ThenByDescending(s => s.Length)
            .ThenByDescending(s => s.Score)
            .ThenBy(s => s.Start);

        var accepted = new List<DetectedSpan>();
        foreach (var s in ordered)
        {
            // Accepted spans are few compared with the text, so a linear scan is enough.
            bool clash = false;
            foreach (var a in accepted)
            {
                if (a.Overlaps(s))
                {
                    clash = true;
                    break;
                }
            }
            if (!clash) accepted.Add(s);
        }
        accepted.Sort((a, b) => a.Start.CompareTo(b.Start));
        return accepted;
    }
}
