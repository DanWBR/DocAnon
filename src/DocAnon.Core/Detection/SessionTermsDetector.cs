using System.Text.RegularExpressions;
using DocAnon.Core.Model;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Text;

namespace DocAnon.Core.Detection;

/// <summary>
/// Marks every value that the session already anonymized in another document, so that a name
/// found by NER in the report is also replaced in the drawing where NER did not see it.
/// </summary>
public sealed class SessionTermsDetector(EntityRegistry registry) : IDetector
{
    public string Id => "sessao";

    public IEnumerable<DetectedSpan> Detect(DetectionContext context)
    {
        bool lineHyphens = NameForms.HasLineHyphens(context.Folded);
        foreach (var rec in registry.Records.Where(r => r.Type != EntityType.VALOR))
        {
            // The variants are searched in every form of the name; an alias is already one of those forms.
            var entries = rec.Variants.Select(v => (Text: v.Trim(), Derived: true)).Concat(rec.Aliases.Select(a => (Text: a.Trim(), Derived: false)));
            foreach (var (text, derived) in entries)
            {
                if (text.Length < 3) continue;
                foreach (var form in NameForms.For(rec.Type, text, derived, lineHyphens))
                {
                    foreach (Match m in NameForms.Find(form, context.Text, context.Folded))
                    {
                        string surface = context.Text.Substring(m.Index, m.Length);
                        bool surname = form.Kind == NameFormKind.Surname;
                        yield return new DetectedSpan(m.Index, m.Length, rec.Type, surface, Id, 1.0)
                        {
                            Note = surname ? $"sobrenome de {rec.Token}, já anonimizado na sessão" : $"já anonimizado na sessão como {rec.Token}",
                            EntityText = surname || registry.FindByText(rec.Type, surface) == rec ? null : text,
                            Derived = surname,
                        };
                    }
                }
            }
        }
    }
}
