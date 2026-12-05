using DocAnon.Core.Detection;
using DocAnon.Core.Export;
using DocAnon.Core.Model;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Quantities;

namespace DocAnon.Core.Tests;

public class OrphanNumberTests
{
    private static readonly ScaleFactors Factors = new(1.7, 2);

    private static (string Output, EntityRegistry Registry, List<LeakFinding> Leaks) Run(string text, EntityRegistry? registry = null, Action<List<DetectedSpan>>? review = null)
    {
        var reg = registry ?? new EntityRegistry();
        var pipeline = DetectionPipeline.CreateDefault();
        pipeline.SessionRegistry = reg;
        var spans = pipeline.Run(new DetectionContext(text));
        review?.Invoke(spans);
        var result = Anonymizer.Apply(text, spans, reg, Factors);
        var scaled = result.Replacements.Where(r => r.Action == SpanAction.Scale).Select(r => (r.OutputStart, r.OutputLength));
        return (result.Text, reg, LeakChecker.Check(result.Text, reg, scaled: scaled));
    }

    [Fact]
    public void NumberWithoutUnitFollowsTheScaledValue()
    {
        const string text = "A vazão de projeto é 1.200 kg/h. Na simulação, a corrente 3 tem vazão 1200 e a carga térmica é de 350 kW, ou seja, 350,0.";
        var (output, _, leaks) = Run(text);
        Assert.Equal("A vazão de projeto é 2.040 kg/h. Na simulação, a corrente 3 tem vazão 2040 e a carga térmica é de 595 kW, ou seja, 595,0.", output);
        Assert.Empty(leaks);
    }

    [Fact]
    public void YearsReferencesAndShortNumbersAreLeftAlone()
    {
        const string text = "Em 2024 a planta produziu 2.024 t, 45 t/d e 5 kg/h. Ver item 2024, pág. 2.024, a razão 2024/3, o lote 45 e o fator 5,00. A norma cita 2024% e 2024-1.";
        var (output, _, _) = Run(text);
        Assert.Equal("Em 2024 a planta produziu 3.441 t, 76,5 t/d e 8,5 kg/h. Ver item 2024, pág. 2.024, a razão 2024/3, o lote 45 e o fator 5,00. A norma cita 2024% e 2024-1.", output);
    }

    [Fact]
    public void ValueWithTwoDimensionsIsNotScaledButIsReported()
    {
        const string text = "A carga é de 1.500 kg/h e o custo é de R$ 1.500. O relatório cita 1500 sem unidade.";
        var (output, _, leaks) = Run(text);
        Assert.EndsWith("O relatório cita 1500 sem unidade.", output);
        var leak = Assert.Single(leaks);
        Assert.Equal("1500", leak.Text);
        Assert.Equal(EntityType.QUANTIDADE, leak.Type);
    }

    [Fact]
    public void ColumnWithoutUnitIsScaledAsAWhole()
    {
        const string text = """
            As correntes 1 e 2 têm 1.200 kg/h e 800,5 kg/h, e a corrente 3 soma as duas.

            | Corrente | Vazão | Temperatura |
            |---|---|---|
            | 1 | 1.200 | 350 |
            | 2 | 800,5 | 350 |
            | 3 | 2.000,5 | 40 |
            """;
        var (output, _, leaks) = Run(text);
        Assert.Contains("| 1 | 2.040 | 350 |", output);
        Assert.Contains("| 2 | 1361 | 350 |", output);
        Assert.Contains("| 3 | 3.400,9 | 40 |", output);
        Assert.Empty(leaks);
    }

    [Fact]
    public void RowWithoutUnitIsScaledAsAWhole()
    {
        const string text = """
            A carga é de 1.200 kg/h e o produto é de 950 kg/h.

            | Propriedade | S1 | S2 | S3 |
            |---|---|---|---|
            | Vazão | 1.200 | 950 | 250 |
            | Temperatura | 120 | 950 | 40 |
            """;
        var (output, _, leaks) = Run(text);
        Assert.Contains("| Vazão | 2.040 | 1615 | 425 |", output);
        // One coincidence in a line of other numbers does not scale the line; the check points at it.
        Assert.Contains("| Temperatura | 120 | 950 | 40 |", output);
        Assert.Equal("950", Assert.Single(leaks).Text);
    }

    [Fact]
    public void UncheckedOrphanIsReportedByTheLeakCheck()
    {
        const string text = "A vazão é 1.200 kg/h. O relatório repete 1200.";
        var (output, _, leaks) = Run(text, review: spans => spans.Single(s => s.Quantity is { Bare: true }).Include = false);
        Assert.Equal("A vazão é 2.040 kg/h. O relatório repete 1200.", output);
        Assert.Equal("1200", Assert.Single(leaks).Text);
    }

    [Fact]
    public void SecondDocumentOfTheSessionScalesTheSameNumber()
    {
        var (_, reg, _) = Run("A vazão é 1.200 kg/h.");
        var (output, _, leaks) = Run("Anexo: a corrente tem 1200 na saída e 777 na entrada.", reg);
        Assert.Equal("Anexo: a corrente tem 2040 na saída e 777 na entrada.", output);
        Assert.Empty(leaks);
    }

    [Fact]
    public void AnswerRestoresTheNumberWithoutUnit()
    {
        var (output, reg, _) = Run("A vazão é 1.200 kg/h. O relatório repete 1200.");
        Assert.Equal("A vazão é 2.040 kg/h. O relatório repete 2040.", output);
        string answer = "O valor 2040 aparece duas vezes; 2.040 kg/h é a vazão, e 2.040 é o mesmo número. O total 9999 não muda.";
        var restored = Reidentifier.Restore(answer, reg, Factors);
        Assert.Equal("O valor 1200 aparece duas vezes; 1.200 kg/h é a vazão, e 1200 é o mesmo número. O total 9999 não muda.", restored.Text);

        // The record of the numbers without a unit is saved with the session.
        var session = new DocAnon.Core.Vault.Session();
        foreach (var kv in reg.ScaledNumbers) session.Registry.ScaledNumbers[kv.Key] = kv.Value;
        var loaded = DocAnon.Core.Vault.Session.Deserialize(session.Serialize());
        Assert.Equal("1200", loaded.Registry.OriginalOfBareScaled("2040"));
    }
}
