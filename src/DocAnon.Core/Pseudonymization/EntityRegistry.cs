using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DocAnon.Core.Model;
using DocAnon.Core.Text;

namespace DocAnon.Core.Pseudonymization;

/// <summary>One real-world entity and the marker that stands for it.</summary>
public sealed class EntityRecord
{
    public EntityType Type { get; set; }
    public int Number { get; set; }
    public string Token => $"[{Type}_{Number}]";

    /// <summary>The form used when the marker is restored. It is the longest variant seen.</summary>
    public string Canonical { get; set; } = "";

    public List<string> Variants { get; set; } = [];

    /// <summary>
    /// Other ways the documents wrote this entity ("MEDEIROS, J. C.", a name broken by a hyphen).
    /// They are searched like the variants, but they do not take part in linking names nor in
    /// choosing the form that is restored.
    /// </summary>
    public List<string> Aliases { get; set; } = [];

    [JsonIgnore]
    public IEnumerable<string> AllTexts => Variants.Concat(Aliases);
}

/// <summary>
/// Gives every entity a stable marker inside a session, and links spelling variants of the same
/// person or company to one marker.
/// </summary>
public sealed partial class EntityRegistry
{
    private readonly List<EntityRecord> _records = [];
    private readonly Dictionary<string, EntityRecord> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<EntityType, int> _counters = [];

    // Folded text to record, for the types that name things. The same text keeps one marker
    // even when a detector gives it another type ("Braskem" as EMPRESA and as LOCAL).
    private readonly Dictionary<string, EntityRecord> _byText = new(StringComparer.Ordinal);

    public IReadOnlyList<EntityRecord> Records => _records;

    /// <summary>
    /// Scaled number text to original number text, keyed by dimension. It lets the answer's
    /// numbers that the AI copied from the document come back exactly. A null value marks a
    /// scaled text that two different originals produced.
    /// </summary>
    public Dictionary<string, string?> ScaledNumbers { get; } = new(StringComparer.Ordinal);

    private static string ScaledKey(ScaleDimension d, string scaledText) => $"{d.Ext},{d.Money}|{scaledText}";

    // Numbers scaled without a unit share the dictionary under this prefix, so they are saved with it.
    private const string BarePrefix = "*|";

    public void RecordScaled(ScaleDimension d, string scaledText, string originalText) => Record(ScaledKey(d, scaledText), originalText);

    /// <summary>Records a number that was scaled without a unit, so the same number in the answer comes back.</summary>
    public void RecordBareScaled(string scaledText, string originalText) => Record(BarePrefix + scaledText, originalText);

    public string? OriginalOfBareScaled(string scaledText) => ScaledNumbers.GetValueOrDefault(BarePrefix + scaledText);

    /// <summary>The numbers scaled without a unit, as scaled text and original text.</summary>
    public IEnumerable<(string Scaled, string Original)> BareScaled()
    {
        foreach (var kv in ScaledNumbers)
            if (kv.Value is not null && kv.Key.StartsWith(BarePrefix, StringComparison.Ordinal)) yield return (kv.Key[BarePrefix.Length..], kv.Value);
    }

    /// <summary>The original text of every number scaled with a unit, with the dimension that scaled it.</summary>
    public IEnumerable<(ScaleDimension Dimension, string Original)> ScaledOriginals()
    {
        foreach (var kv in ScaledNumbers)
        {
            if (kv.Value is null || kv.Key.StartsWith(BarePrefix, StringComparison.Ordinal)) continue;
            int bar = kv.Key.IndexOf('|');
            string[] exps = bar < 0 ? [] : kv.Key[..bar].Split(',');
            if (exps.Length == 2 && int.TryParse(exps[0], out int ext) && int.TryParse(exps[1], out int money))
                yield return (new ScaleDimension(ext, money), kv.Value);
        }
    }

    private void Record(string k, string originalText)
    {
        if (!ScaledNumbers.TryGetValue(k, out var existing)) ScaledNumbers[k] = originalText;
        // "891" and "891,0" are the same number, so the key stays usable and keeps the first text.
        else if (existing is not null && existing != originalText && WithoutTrailingZeros(existing) != WithoutTrailingZeros(originalText)) ScaledNumbers[k] = null;
    }

    private static string WithoutTrailingZeros(string number)
    {
        // Three zeros after the separator may be a thousands group ("1.000"), so only one or two count.
        int sep = number.LastIndexOfAny([',', '.']);
        if (sep < 0) return number;
        string decimals = number[(sep + 1)..];
        return decimals.Length is 1 or 2 && decimals.All(c => c == '0') ? number[..sep] : number;
    }

    public string? OriginalOfScaled(ScaleDimension d, string scaledText) =>
        ScaledNumbers.GetValueOrDefault(ScaledKey(d, scaledText));

    internal static readonly HashSet<string> NameParticles = ["de", "da", "do", "dos", "das", "e", "van", "von", "del", "di", "du", "la", "le"];
    internal static readonly HashSet<string> Honorifics = ["sr", "sra", "srta", "dr", "dra", "prof", "profa", "eng", "mr", "mrs", "ms", "miss", "dr.", "sr.", "sra.", "eng.", "prof.", "mr.", "mrs.", "ms."];

    [GeneratedRegex(@"[\s,]+(?:s\.?\s?a\.?|ltda\.?|me|epp|eireli|inc\.?|llc|ltd\.?|corp\.?|co\.?|gmbh|plc|ag|nv|bv|spa|s\.?a\.?s\.?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompanySuffixRx();

    internal static string StripCompanySuffix(string text) => CompanySuffixRx().Replace(text, "");

    private static bool IsOrgFamily(EntityType t) => t is EntityType.EMPRESA or EntityType.CLIENTE or EntityType.FORNECEDOR;

    private static string Family(EntityType t) => IsOrgFamily(t) ? "ORG" : t.ToString();

    public static string NormalizeKey(EntityType type, string text)
    {
        if (EntityTypeInfo.IsNumericIdentifier(type))
        {
            string an = TextFold.AlnumUpper(text);
            if (an.Length > 0) return Family(type) + ":" + an;
        }
        string k = TextFold.Key(text);
        if (IsOrgFamily(type)) k = TextFold.Key(CompanySuffixRx().Replace(k, ""));
        if (type == EntityType.PESSOA) k = string.Join(' ', NameTokens(k));
        if (type == EntityType.EMAIL) k = k.ToLowerInvariant();
        return Family(type) + ":" + k;
    }

    internal static List<string> NameTokens(string folded) =>
        folded.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('.', ','))
            .Where(t => t.Length > 0 && !Honorifics.Contains(t) && !Honorifics.Contains(t + "."))
            .ToList();

    public EntityRecord? Find(EntityType type, int number) =>
        _records.FirstOrDefault(r => r.Type == type && r.Number == number);

    public EntityRecord? FindByText(EntityType type, string text) =>
        _byKey.GetValueOrDefault(NormalizeKey(type, text)) ?? FindOtherType(type, text);

    private EntityRecord? FindOtherType(EntityType type, string text) =>
        EntityTypeInfo.IsNamed(type) ? _byText.GetValueOrDefault(TextFold.Key(text)) : null;

    /// <summary>Returns the marker for the text, creating a new entity when no match exists.</summary>
    public EntityRecord GetOrCreate(EntityType type, string text)
    {
        string key = NormalizeKey(type, text);
        if (_byKey.TryGetValue(key, out var rec))
        {
            AddVariant(rec, text, key);
            return rec;
        }

        if (FindOtherType(type, text) is { } other)
        {
            AddVariant(other, text, key);
            return other;
        }

        var linked = type == EntityType.PESSOA ? LinkPerson(key) : IsOrgFamily(type) ? LinkOrganization(key) : null;
        if (linked is not null)
        {
            AddVariant(linked, text, key);
            return linked;
        }

        int n = _counters.GetValueOrDefault(type) + 1;
        _counters[type] = n;
        rec = new EntityRecord { Type = type, Number = n, Canonical = text.Trim() };
        _records.Add(rec);
        AddVariant(rec, text, key);
        return rec;
    }

    /// <summary>Records another way of writing <paramref name="rec"/>, so the same text finds it again.</summary>
    public void AddAlias(EntityRecord rec, string text)
    {
        string t = text.Trim();
        string key = NormalizeKey(rec.Type, t);
        if (t.Length == 0 || _byKey.ContainsKey(key)) return;
        rec.Aliases.Add(t);
        _byKey[key] = rec;
    }

    private void AddVariant(EntityRecord rec, string text, string key)
    {
        string t = text.Trim();
        if (!rec.Variants.Contains(t, StringComparer.Ordinal)) rec.Variants.Add(t);
        if (t.Length > rec.Canonical.Length) rec.Canonical = t;
        _byKey[key] = rec;
        if (EntityTypeInfo.IsNamed(rec.Type)) _byText.TryAdd(TextFold.Key(t), rec);
    }

    // "João Silva" and "Sr. Silva" point to "João Carlos Silva" when exactly one person matches.
    // The name must fit every variant of that person, so "Maria Silva" does not join a record
    // that already holds "João Silva" through the shared "Silva".
    private EntityRecord? LinkPerson(string key)
    {
        var tokens = key[(key.IndexOf(':') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !NameParticles.Contains(t)).ToList();
        if (tokens.Count == 0) return null;
        EntityRecord? found = null;
        foreach (var r in _records.Where(r => r.Type == EntityType.PESSOA))
        {
            var variants = r.Variants
                .Select(v => NameTokens(TextFold.Key(v)).Where(t => !NameParticles.Contains(t)).ToList())
                .Where(vt => vt.Count > 0)
                .ToList();
            if (variants.Count == 0 || !variants.All(vt => SamePerson(tokens, vt))) continue;
            if (found is not null) return null;
            found = r;
        }
        return found;
    }

    /// <summary>
    /// One name must be contained in the other, and they must share the surname, unless the
    /// shorter one is a single first name ("João" and "João Silva").
    /// </summary>
    private static bool SamePerson(List<string> a, List<string> b)
    {
        var (small, large) = a.Count <= b.Count ? (a, b) : (b, a);
        if (!small.All(large.Contains)) return false;
        return small[^1] == large[^1] || small.Count == 1 && small[0] == large[0];
    }

    // "Petroquímica Exemplo" links to "Petroquímica Exemplo do Sul" only when the match is unique.
    private EntityRecord? LinkOrganization(string key)
    {
        string k = key[(key.IndexOf(':') + 1)..];
        if (k.Length < 4) return null;
        var candidates = _byKey
            .Where(kv => kv.Key.StartsWith("ORG:", StringComparison.Ordinal))
            .Where(kv =>
            {
                string o = kv.Key[4..];
                return o.StartsWith(k + " ", StringComparison.Ordinal) || k.StartsWith(o + " ", StringComparison.Ordinal);
            })
            .Select(kv => kv.Value)
            .Distinct()
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    /// <summary>Moves every variant of <paramref name="from"/> into <paramref name="into"/>.</summary>
    public void Merge(EntityRecord into, EntityRecord from)
    {
        if (ReferenceEquals(into, from)) return;
        foreach (var v in from.Variants) AddVariant(into, v, NormalizeKey(from.Type, v));
        into.Aliases.AddRange(from.Aliases.Where(a => !into.Aliases.Contains(a, StringComparer.Ordinal)));
        foreach (var kv in _byKey.Where(kv => ReferenceEquals(kv.Value, from)).ToList()) _byKey[kv.Key] = into;
        foreach (var kv in _byText.Where(kv => ReferenceEquals(kv.Value, from)).ToList()) _byText[kv.Key] = into;
        _records.Remove(from);
    }

    /// <summary>Gives <paramref name="variant"/> its own marker again.</summary>
    public EntityRecord Split(EntityRecord rec, string variant)
    {
        rec.Variants.Remove(variant);
        string key = NormalizeKey(rec.Type, variant);
        _byKey.Remove(key);
        if (_byText.TryGetValue(TextFold.Key(variant), out var owner) && ReferenceEquals(owner, rec)) _byText.Remove(TextFold.Key(variant));
        if (rec.Canonical == variant) rec.Canonical = rec.Variants.OrderByDescending(v => v.Length).FirstOrDefault() ?? "";
        int n = _counters.GetValueOrDefault(rec.Type) + 1;
        _counters[rec.Type] = n;
        var created = new EntityRecord { Type = rec.Type, Number = n, Canonical = variant };
        _records.Add(created);
        AddVariant(created, variant, key);
        return created;
    }

    public void Load(IEnumerable<EntityRecord> records)
    {
        foreach (var r in records)
        {
            _records.Add(r);
            _counters[r.Type] = Math.Max(_counters.GetValueOrDefault(r.Type), r.Number);
            foreach (var v in r.Variants)
            {
                _byKey[NormalizeKey(r.Type, v)] = r;
                if (EntityTypeInfo.IsNamed(r.Type)) _byText.TryAdd(TextFold.Key(v), r);
            }
            foreach (var a in r.Aliases) _byKey.TryAdd(NormalizeKey(r.Type, a), r);
        }
    }
}
