using System.Text;
using System.Text.RegularExpressions;
using DocAnon.Core.Model;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Text;

namespace DocAnon.Core.Detection;

public enum NameFormKind
{
    /// <summary>The text as it was found, with any spacing, hyphen or line break between its words.</summary>
    Exact,

    /// <summary>A company name without "S.A.", "Ltda" and the like.</summary>
    WithoutSuffix,

    /// <summary>A person's name with first names as initials or without the middle names ("J. C. Medeiros").</summary>
    Abbreviated,

    /// <summary>Surname first ("MEDEIROS, J. C.").</summary>
    Inverted,

    /// <summary>The surname alone.</summary>
    Surname,
}

/// <summary>One way to write a known name, as a pattern over the folded text.</summary>
public sealed record NameForm(Regex Pattern, NameFormKind Kind, bool RequireCapital, bool SkipAfterSaint = false);

/// <summary>
/// The ways a known name may be written elsewhere in a document. Propagation, the session terms
/// and the leak check all search with these forms, so they agree on what counts as the same name.
/// </summary>
public static partial class NameForms
{
    private const string L = @"(?<![\p{L}\d])";
    private const string R = @"(?![\p{L}\d])";
    private const string Particle = @"(?:(?:de|da|do|dos|das|e)\s+)?";

    [GeneratedRegex(@"(?:sao|santo|santa|s\.)\s+$")]
    private static partial Regex SaintBeforeRx();

    [GeneratedRegex(@"(\S+)[ \t]+$")]
    private static partial Regex WordBeforeRx();

    [GeneratedRegex(@"^[ \t]+\p{Lu}\p{L}+")]
    private static partial Regex NameAfterRx();

    /// <summary>True when the folded text has a word broken by a hyphen at the end of a line.</summary>
    public static bool HasLineHyphens(string folded) => folded.Contains("-\n", StringComparison.Ordinal) || folded.Contains("-\r\n", StringComparison.Ordinal);

    /// <summary>
    /// The forms of <paramref name="text"/>. With <paramref name="derived"/> false only the exact
    /// form is returned, which is what a profile term or an already shortened name needs.
    /// </summary>
    public static List<NameForm> For(EntityType type, string text, bool derived, bool lineHyphens = false)
    {
        var forms = new List<NameForm>();
        string t = text.Trim();
        if (t.Length == 0) return forms;
        bool named = EntityTypeInfo.IsNamed(type);
        forms.Add(new NameForm(Build(L + Literal(t, named, lineHyphens) + R), NameFormKind.Exact, NeedsCapital(t), type == EntityType.PESSOA && IsSingleWord(t)));
        if (!derived) return forms;

        if (type is EntityType.EMPRESA or EntityType.CLIENTE or EntityType.FORNECEDOR)
        {
            string core = EntityRegistry.StripCompanySuffix(t).Trim();
            if (core.Length >= 4 && core.Length < t.Length)
                forms.Add(new NameForm(Build(L + Literal(core, true, lineHyphens) + R), NameFormKind.WithoutSuffix, NeedsCapital(core)));
        }
        if (type == EntityType.PESSOA && !t.Contains(',')) AddPersonForms(forms, t);
        return forms;
    }

    private static void AddPersonForms(List<NameForm> forms, string text)
    {
        var tokens = EntityRegistry.NameTokens(TextFold.Key(text)).Where(x => !EntityRegistry.NameParticles.Contains(x)).ToList();
        if (tokens.Count < 2 || tokens.Any(x => !x.All(char.IsLetter))) return;
        string surname = tokens[^1];
        if (surname.Length < 3) return;
        var given = tokens[..^1];

        // A first name is written in full or as an initial; the middle ones may be missing.
        static string Given(string g)
        {
            string initial = Regex.Escape(g[..1]) + @"(?:\.\s*|\s+)";
            return g.Length == 1 ? initial : $@"(?:{Regex.Escape(g)}\s+|{initial})";
        }
        var abbreviated = new StringBuilder(L).Append(Given(given[0]));
        foreach (string g in given.Skip(1)) abbreviated.Append("(?:").Append(Particle).Append(Given(g)).Append(")?");
        abbreviated.Append(Particle).Append(Regex.Escape(surname)).Append(R);
        forms.Add(new NameForm(Build(abbreviated.ToString()), NameFormKind.Abbreviated, true));

        static string Initial(string g) => g.Length == 1 ? Regex.Escape(g) + @"\.?" : $@"(?:{Regex.Escape(g)}|{Regex.Escape(g[..1])}\.?)";
        string inverted = L + Regex.Escape(surname) + @"\s*,\s*" + Initial(given[0]);
        if (given.Count > 1) inverted += @"(?:\s*(?:" + string.Join('|', given.Skip(1).Select(Initial)) + "))*";
        forms.Add(new NameForm(Build(inverted + R), NameFormKind.Inverted, true));

        if (surname.Length >= 4) forms.Add(new NameForm(Build(L + Regex.Escape(surname) + R), NameFormKind.Surname, true));
    }

    private static Regex Build(string pattern) => new(pattern, RegexOptions.CultureInvariant);

    private static bool IsSingleWord(string t) => !t.Any(c => char.IsWhiteSpace(c) || c == '-');

    /// <summary>
    /// A single capitalized word ("Vale", "Lima") only counts where it is capitalized too, so the
    /// common word with the same letters stays in the text.
    /// </summary>
    private static bool NeedsCapital(string t)
    {
        if (!IsSingleWord(t)) return false;
        foreach (char c in t)
            if (char.IsLetter(c)) return char.IsUpper(c);
        return false;
    }

    /// <summary>
    /// The folded text as a pattern. For names, the words may be separated by any spacing or by a
    /// hyphen, and the dots of an abbreviation are optional ("S.A.", "S. A." and "SA").
    /// </summary>
    private static string Literal(string text, bool flexible, bool lineHyphens)
    {
        string f = TextFold.FoldPreservingLength(text);
        var sb = new StringBuilder();
        for (int i = 0; i < f.Length; i++)
        {
            char c = f[i];
            if (char.IsWhiteSpace(c) || flexible && c == '-')
            {
                while (i + 1 < f.Length && (char.IsWhiteSpace(f[i + 1]) || flexible && f[i + 1] == '-')) i++;
                sb.Append(flexible ? @"[\s\-]+" : @"\s+");
            }
            else if (flexible && c == '.')
            {
                sb.Append(@"\.?");
                if (i + 1 < f.Length && char.IsLetterOrDigit(f[i + 1])) sb.Append(@"\s?");
            }
            else
            {
                if (lineHyphens && flexible && i > 0 && char.IsLetter(c) && char.IsLetter(f[i - 1])) sb.Append(@"(?:-\r?\n[ \t]*)?");
                sb.Append(Regex.Escape(c.ToString()));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// The places where the form occurs. With <paramref name="strict"/>, a surname that is part
    /// of another name ("Kátia Medeiros", "Medeiros Filho") is left out; the leak check passes
    /// false, because it must point at every place where the surname is still readable.
    /// </summary>
    public static IEnumerable<Match> Find(NameForm form, string text, string folded, bool strict = true)
    {
        foreach (Match m in form.Pattern.Matches(folded))
        {
            int end = m.Index + m.Length;
            if (form.RequireCapital && !char.IsUpper(text[m.Index]))
            {
                // Lowercase still counts inside an address ("www.vale.com", "ana@vale.com").
                if (form.Kind is not (NameFormKind.Exact or NameFormKind.WithoutSuffix) || !Embedded(text, m.Index, end)) continue;
            }
            if (form.SkipAfterSaint && SaintBeforeRx().IsMatch(folded[Math.Max(0, m.Index - 7)..m.Index])) continue;
            if (strict && form.Kind == NameFormKind.Surname && PartOfAnotherName(text, m.Index, end)) continue;
            yield return m;
        }
    }

    private static bool Embedded(string text, int start, int end)
    {
        char prev = start > 0 ? text[start - 1] : ' ';
        char next = end < text.Length ? text[end] : ' ';
        if (prev is '@' or '/' or '\\' or '_' or '.' || next is '@' or '/' or '\\' or '_') return true;
        return next == '.' && end + 1 < text.Length && char.IsLetter(text[end + 1]);
    }

    private static bool PartOfAnotherName(string text, int start, int end)
    {
        if (NameAfterRx().IsMatch(text.AsSpan(end, Math.Min(40, text.Length - end)))) return true;
        int from = Math.Max(0, start - 60);
        var before = WordBeforeRx().Match(text[from..start]);
        if (!before.Success) return false;
        string word = before.Groups[1].Value;
        // A label, an abbreviation or a title ("APROV.:", "Eng.", "Sr") does not start a name.
        if (!char.IsUpper(word[0]) || word[^1] is '.' or ':' or ')' or ',' or ';') return false;
        string key = TextFold.Key(word);
        if (EntityRegistry.Honorifics.Contains(key)) return false;
        string lead = text[from..(from + before.Groups[1].Index)].TrimEnd(' ', '\t');
        bool sentenceStart = lead.Length == 0 && from == 0 || lead.Length > 0 && lead[^1] is '.' or '!' or '?' or ':' or ';' or '\n' or '|' or '-' or '–' or '•' or '(' or '"';
        // "Conforme Medeiros indicou" starts a sentence; "Maria Medeiros" is another person.
        return !sentenceStart || FirstNameDetector.IsFirstName(key);
    }
}
