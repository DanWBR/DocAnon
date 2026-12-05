using DocAnon.Core.Detection;
using DocAnon.Core.Export;
using DocAnon.Core.Model;
using DocAnon.Core.Profiles;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Quantities;

namespace DocAnon.Core.Tests;

public class NameFormTests
{
    private static DetectedSpan Ner(string text, string find, EntityType type, int nth = 0)
    {
        int i = -1;
        for (int k = 0; k <= nth; k++) i = text.IndexOf(find, i + 1, StringComparison.Ordinal);
        return new DetectedSpan(i, find.Length, type, find, "ner", 0.9);
    }

    private static (string Output, EntityRegistry Registry, List<DetectedSpan> Spans) Run(string text, params DetectedSpan[] spans)
    {
        var resolved = DetectionPipeline.Propagate(new DetectionContext(text), DetectionPipeline.Resolve(spans));
        var reg = new EntityRegistry();
        return (Anonymizer.Apply(text, resolved, reg, ScaleFactors.Identity).Text, reg, resolved);
    }

    [Fact]
    public void SingleWordNameDoesNotSpreadToTheCommonWord()
    {
        const string text = "A Vale contratou o estudo. Convém ressaltar que o vale do rio é extenso e isso vale para a VALE. Site: www.vale.com.";
        var (output, _, _) = Run(text, Ner(text, "Vale", EntityType.EMPRESA));
        Assert.Equal("A [EMPRESA_1] contratou o estudo. Convém ressaltar que o vale do rio é extenso e isso vale para a [EMPRESA_1]. Site: www.[EMPRESA_1].com.", output);
    }

    [Fact]
    public void LowercaseSeedStillSpreadsInAnyCase()
    {
        const string text = "O aditivo xilenox foi usado. XILENOX e Xilenox são o mesmo produto.";
        var (output, _, _) = Run(text, Ner(text, "xilenox", EntityType.PRODUTO));
        Assert.DoesNotContain("xilenox", output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NameSplitByALineBreakGetsTheMarkerOfTheWholeName()
    {
        const string text = "Aprovado por João Carlos Silva.\nResponsável: João Carlos\nSilva, gerente.";
        var second = Ner(text, "João Carlos", EntityType.PESSOA, 1);
        var surname = Ner(text, "Silva", EntityType.PESSOA, 1);
        var (output, reg, _) = Run(text, Ner(text, "João Carlos Silva", EntityType.PESSOA), second, surname);
        Assert.Equal("Aprovado por [PESSOA_1].\nResponsável: [PESSOA_1], gerente.", output);
        Assert.Single(reg.Records);
    }

    [Fact]
    public void SurnameInitialsAndInvertedNameFollowTheFullName()
    {
        const string text = "Aprovado por João Carlos Medeiros. Conforme Medeiros indicou, a vazão é alta. Visto: MEDEIROS, J. C. e J. C. Medeiros. O Eng. Medeiros e João Medeiros assinam.";
        var (output, reg, _) = Run(text, Ner(text, "João Carlos Medeiros", EntityType.PESSOA));
        Assert.DoesNotContain("medeiros", output, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Aprovado por [PESSOA_1]. Conforme [PESSOA_1] indicou, a vazão é alta. Visto: [PESSOA_1] e [PESSOA_1]. O Eng. [PESSOA_1] e [PESSOA_1] assinam.", output);
        var rec = Assert.Single(reg.Records);
        Assert.Equal("João Carlos Medeiros", rec.Canonical);
        Assert.Contains("MEDEIROS, J. C.", rec.Aliases);
        Assert.Equal("Visto: João Carlos Medeiros.", Reidentifier.Restore("Visto: [PESSOA_1].", reg, ScaleFactors.Identity).Text);
    }

    [Fact]
    public void SurnameInsideAnotherNameIsLeftForTheLeakCheck()
    {
        const string text = "Aprovado por João Carlos Medeiros. A engenheira Kátia Medeiros revisou. Maria Medeiros conferiu. Medeiros Filho assinou.";
        var (output, reg, _) = Run(text, Ner(text, "João Carlos Medeiros", EntityType.PESSOA));
        Assert.Equal("Aprovado por [PESSOA_1]. A engenheira Kátia Medeiros revisou. Maria Medeiros conferiu. Medeiros Filho assinou.", output);
        var leaks = LeakChecker.Check(output, reg);
        Assert.Equal(3, leaks.Count);
        Assert.All(leaks, l => Assert.Equal("sobrenome de [PESSOA_1]", l.Reason));
    }

    [Fact]
    public void LongerNameFromAnotherDetectorWinsOverTheSurname()
    {
        const string text = "Aprovado por João Carlos Medeiros. Kátia Medeiros revisou.";
        var (output, reg, _) = Run(text, Ner(text, "João Carlos Medeiros", EntityType.PESSOA), Ner(text, "Kátia Medeiros", EntityType.PESSOA));
        Assert.Equal("Aprovado por [PESSOA_1]. [PESSOA_2] revisou.", output);
        Assert.Empty(LeakChecker.Check(output, reg));
    }

    [Fact]
    public void UncheckedSurnameStaysUnchecked()
    {
        const string text = "Aprovado por João Santos. O porto de Santos recebe a carga.";
        var ctx = new DetectionContext(text);
        var spans = DetectionPipeline.Propagate(ctx, DetectionPipeline.Resolve([Ner(text, "João Santos", EntityType.PESSOA)]));
        var surname = Assert.Single(spans, s => s.Derived);
        surname.Include = false;
        spans = DetectionPipeline.Propagate(ctx, DetectionPipeline.Resolve(spans));
        Assert.False(Assert.Single(spans, s => s.Text == "Santos").Include);
    }

    [Fact]
    public void CompanyIsFoundWithoutSuffixWithHyphenAndAcrossALineHyphen()
    {
        const string text = "A Petroquímica Exemplo S.A. fica no polo. A PETROQUIMICA EXEMPLO SA, a Petroquímica-Exemplo, a Petroquímica Exemplo e a Petroquí-\nmica Exemplo S. A. são a mesma.";
        var (output, reg, _) = Run(text, Ner(text, "Petroquímica Exemplo S.A.", EntityType.EMPRESA));
        Assert.Equal("A [EMPRESA_1] fica no polo. A [EMPRESA_1], a [EMPRESA_1], a [EMPRESA_1] e a [EMPRESA_1] são a mesma.", output);
        var rec = Assert.Single(reg.Records);
        Assert.Equal("Petroquímica Exemplo S.A.", rec.Canonical);
        Assert.Empty(LeakChecker.Check(output, reg));
    }

    [Fact]
    public void IdentifiersKeepTheExactSearch()
    {
        const string text = "Servidor 10.0.0.1 e contador 10001 e 10 0 0 1.";
        var (output, _, _) = Run(text, new DetectedSpan(text.IndexOf("10.0.0.1", StringComparison.Ordinal), 8, EntityType.IP, "10.0.0.1", "regex"));
        Assert.Equal("Servidor [IP_1] e contador 10001 e 10 0 0 1.", output);
    }

    [Fact]
    public void SessionFindsTheOtherFormsInTheNextDocument()
    {
        var reg = new EntityRegistry();
        reg.GetOrCreate(EntityType.PESSOA, "João Carlos Medeiros");
        reg.GetOrCreate(EntityType.EMPRESA, "Vale S.A.");
        const string text = "VISTO: MEDEIROS, J. C.\nA Vale informou que isso vale para todos. Conforme Medeiros, a Kátia Medeiros revisou.";
        var ctx = new DetectionContext(text);
        var spans = new DetectionPipeline().Add(new SessionTermsDetector(reg)).Run(ctx);
        string output = Anonymizer.Apply(text, spans, reg, ScaleFactors.Identity).Text;
        Assert.Equal("VISTO: [PESSOA_1]\nA [EMPRESA_1] informou que isso vale para todos. Conforme [PESSOA_1], a Kátia Medeiros revisou.", output);
        Assert.Equal(2, reg.Records.Count);

        // The alias survives a save and finds the same record again.
        var loaded = new EntityRegistry();
        loaded.Load(reg.Records);
        Assert.Equal("[PESSOA_1]", loaded.FindByText(EntityType.PESSOA, "MEDEIROS, J. C.")!.Token);
    }

    [Fact]
    public void KnownSurnameDoesNotCutTheFullNameNorAnEmail()
    {
        var reg = new EntityRegistry();
        reg.GetOrCreate(EntityType.PESSOA, "Mendes");
        const string text = "O engenheiro Carlos Eduardo Mendes responde em carlos.mendes@horizonte.example.";
        var ctx = new DetectionContext(text);
        var spans = new DetectionPipeline().Add(new SessionTermsDetector(reg)).Add(new PersonalDataDetector()).Run(ctx);
        spans = DetectionPipeline.Resolve(spans.Append(Ner(text, "Carlos Eduardo Mendes", EntityType.PESSOA)));
        string output = Anonymizer.Apply(text, spans, reg, ScaleFactors.Identity).Text;
        Assert.Equal("O engenheiro [PESSOA_1] responde em [EMAIL_1].", output);
        Assert.Equal("Carlos Eduardo Mendes", reg.FindByText(EntityType.PESSOA, "Mendes")!.Canonical);
    }

    [Fact]
    public void ProfileTermFollowsTheSameRules()
    {
        var profile = new CompanyProfile
        {
            Terms = [new ProfileTerm { Text = "Vale", Type = EntityType.EMPRESA }, new ProfileTerm { Text = "Refinaria Exemplo", Type = EntityType.PLANTA }],
            Exceptions = ["Medeiros"],
        };
        const string text = "A Vale opera a Refinaria-Exemplo e a REFINARIA  EXEMPLO; isso vale sempre.";
        var spans = DetectionPipeline.CreateDefault().Run(new DetectionContext(text, profile));
        var reg = new EntityRegistry();
        string output = Anonymizer.Apply(text, spans, reg, ScaleFactors.Identity).Text;
        Assert.Equal("A [EMPRESA_1] opera a [PLANTA_1] e a [PLANTA_1]; isso vale sempre.", output);
        Assert.Empty(LeakChecker.Check(output, reg, profile));

        // A surname listed as an exception is not reported.
        reg.GetOrCreate(EntityType.PESSOA, "João Medeiros");
        Assert.Empty(LeakChecker.Check("O Medeiros da esquina.", reg, profile));
        Assert.Single(LeakChecker.Check("O Medeiros da esquina.", reg));
    }
}
