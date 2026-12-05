using System.Text.RegularExpressions;
using DocAnon.Core.Model;
using DocAnon.Core.Text;

namespace DocAnon.Core.Detection;

/// <summary>Finds the terms of the company profile, ignoring case and accents, and the matches of its patterns.</summary>
public sealed class DictionaryDetector : IDetector
{
    public string Id => "perfil";

    public IEnumerable<DetectedSpan> Detect(DetectionContext context)
    {
        bool lineHyphens = NameForms.HasLineHyphens(context.Folded);
        foreach (var term in context.Profile.Terms)
        {
            // Overlaps between terms ("Refinaria Exemplo Sul" and "Refinaria Exemplo") are settled
            // by the pipeline, where the longer span wins.
            foreach (string s in term.Aliases.Prepend(term.Text))
            {
                string text = s.Trim();
                if (text.Length < 2) continue;
                foreach (var form in NameForms.For(term.Type, text, derived: false, lineHyphens))
                {
                    foreach (Match m in NameForms.Find(form, context.Text, context.Folded))
                    {
                        string surface = context.Text.Substring(m.Index, m.Length);
                        yield return new DetectedSpan(m.Index, m.Length, term.Type, surface, Id, 1.0)
                        {
                            Note = "termo do perfil da empresa",
                            EntityText = TextFold.Key(surface) == TextFold.Key(text) ? null : text,
                        };
                    }
                }
            }
        }

        foreach (var p in context.Profile.Patterns)
        {
            if (string.IsNullOrWhiteSpace(p.Pattern)) continue;
            Regex rx;
            try
            {
                rx = new Regex(p.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            }
            catch (ArgumentException)
            {
                // An invalid expression in the profile must not stop the detection of the rest.
                continue;
            }
            MatchCollection matches;
            try
            {
                matches = rx.Matches(context.Text);
                _ = matches.Count;
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }
            foreach (Match m in matches)
            {
                if (m.Length == 0) continue;
                yield return new DetectedSpan(m.Index, m.Length, p.Type, m.Value, Id, 1.0)
                {
                    Note = "padrão do perfil" + (string.IsNullOrWhiteSpace(p.Label) ? "" : ": " + p.Label),
                };
            }
        }
    }
}
