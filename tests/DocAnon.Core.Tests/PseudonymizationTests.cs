using System.Security.Cryptography;
using DocAnon.Core.Detection;
using DocAnon.Core.Export;
using DocAnon.Core.Model;
using DocAnon.Core.Profiles;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Quantities;
using DocAnon.Core.Vault;

namespace DocAnon.Core.Tests;

public class PseudonymizationTests
{
    [Fact]
    public void ScaledNumberKeepsItsOriginalWhenTheSameNumberIsWrittenTwoWays()
    {
        var reg = new EntityRegistry();
        var flow = new ScaleDimension(1, 0);
        reg.RecordScaled(flow, "1665", "891");
        reg.RecordScaled(flow, "1665", "891,0");
        Assert.Equal("891", reg.OriginalOfScaled(flow, "1665"));

        // Two different numbers that scale to the same text make the key ambiguous.
        reg.RecordScaled(flow, "2000", "1.000");
        reg.RecordScaled(flow, "2000", "1");
        Assert.Null(reg.OriginalOfScaled(flow, "2000"));
    }

    [Fact]
    public void NumericIdentifiersShareMarkerAcrossFormats()
    {
        var reg = new EntityRegistry();
        var a = reg.GetOrCreate(EntityType.CPF, "529.982.247-25");
        var b = reg.GetOrCreate(EntityType.CPF, "52998224725");
        Assert.Same(a, b);
        Assert.Equal("[CPF_1]", a.Token);
    }

    [Fact]
    public void PersonVariantsLinkWhenUnique()
    {
        var reg = new EntityRegistry();
        var full = reg.GetOrCreate(EntityType.PESSOA, "João Carlos da Silva");
        Assert.Same(full, reg.GetOrCreate(EntityType.PESSOA, "João Silva"));
        Assert.Same(full, reg.GetOrCreate(EntityType.PESSOA, "Sr. Silva"));
        var other = reg.GetOrCreate(EntityType.PESSOA, "Maria Souza");
        Assert.NotSame(full, other);
        Assert.Equal("[PESSOA_2]", other.Token);
        Assert.Equal("João Carlos da Silva", full.Canonical);
    }

    [Fact]
    public void AmbiguousFirstNameGetsItsOwnMarker()
    {
        var reg = new EntityRegistry();
        reg.GetOrCreate(EntityType.PESSOA, "Ana Lima");
        reg.GetOrCreate(EntityType.PESSOA, "Ana Costa");
        var ana = reg.GetOrCreate(EntityType.PESSOA, "Ana");
        Assert.Equal(3, ana.Number);
    }

    [Fact]
    public void CompanySuffixesAndPrefixesLink()
    {
        var reg = new EntityRegistry();
        var a = reg.GetOrCreate(EntityType.EMPRESA, "Petroquímica Exemplo S.A.");
        Assert.Same(a, reg.GetOrCreate(EntityType.EMPRESA, "PETROQUIMICA EXEMPLO"));
        Assert.Same(a, reg.GetOrCreate(EntityType.CLIENTE, "Petroquímica Exemplo do Sul"));
    }

    [Fact]
    public void MergeAndSplit()
    {
        var reg = new EntityRegistry();
        var a = reg.GetOrCreate(EntityType.PESSOA, "Carlos Pereira");
        var b = reg.GetOrCreate(EntityType.PESSOA, "Cadu");
        reg.Merge(a, b);
        Assert.Same(a, reg.GetOrCreate(EntityType.PESSOA, "Cadu"));
        var c = reg.Split(a, "Cadu");
        Assert.NotSame(a, c);
        Assert.Same(c, reg.FindByText(EntityType.PESSOA, "Cadu"));
    }

    [Fact]
    public void SharedSurnameDoesNotMergeTwoPeople()
    {
        var reg = new EntityRegistry();
        var silva = reg.GetOrCreate(EntityType.PESSOA, "Silva");
        var joao = reg.GetOrCreate(EntityType.PESSOA, "João Silva");
        var maria = reg.GetOrCreate(EntityType.PESSOA, "Maria Silva");
        Assert.Same(silva, joao);
        Assert.NotSame(joao, maria);
        Assert.Equal("João Silva", joao.Canonical);
        Assert.Equal("Maria Silva", maria.Canonical);
    }

    [Fact]
    public void FirstNameLinksToTheFullNameInEitherOrder()
    {
        var reg = new EntityRegistry();
        var first = reg.GetOrCreate(EntityType.PESSOA, "João");
        Assert.Same(first, reg.GetOrCreate(EntityType.PESSOA, "João Silva"));
        Assert.NotSame(first, reg.GetOrCreate(EntityType.PESSOA, "João Pereira"));

        reg = new EntityRegistry();
        var full = reg.GetOrCreate(EntityType.PESSOA, "João Silva");
        Assert.Same(full, reg.GetOrCreate(EntityType.PESSOA, "João"));
    }

    [Fact]
    public void SameTextKeepsOneMarkerAcrossTypes()
    {
        var reg = new EntityRegistry();
        var company = reg.GetOrCreate(EntityType.EMPRESA, "Braskem");
        Assert.Same(company, reg.GetOrCreate(EntityType.LOCAL, "BRASKEM"));
        Assert.Same(company, reg.FindByText(EntityType.PLANTA, "Braskem"));
        Assert.Single(reg.Records);

        // Identifiers and unit codes do not share markers with names.
        Assert.NotSame(reg.GetOrCreate(EntityType.UNIDADE, "2100"), reg.GetOrCreate(EntityType.CONTRATO, "2100"));

        var loaded = new EntityRegistry();
        loaded.Load(reg.Records);
        Assert.Same(loaded.FindByText(EntityType.EMPRESA, "Braskem"), loaded.GetOrCreate(EntityType.LOCAL, "Braskem"));
    }

    private static DetectedSpan Ner(string text, string find, EntityType type, int nth = 0, double score = 0.9)
    {
        int i = -1;
        for (int k = 0; k <= nth; k++) i = text.IndexOf(find, i + 1, StringComparison.Ordinal);
        return new DetectedSpan(i, find.Length, type, find, "ner", score);
    }

    [Fact]
    public void SpansWithTheSameTextGetOneType()
    {
        const string text = "A Braskem opera em Camaçari. O contrato com a Braskem foi assinado na Braskem.";
        var spans = new List<DetectedSpan>
        {
            Ner(text, "Braskem", EntityType.LOCAL, 0, 0.95),
            Ner(text, "Braskem", EntityType.EMPRESA, 1),
            Ner(text, "Braskem", EntityType.EMPRESA, 2),
            Ner(text, "Camaçari", EntityType.LOCAL),
        };
        var resolved = DetectionPipeline.Propagate(new DetectionContext(text), DetectionPipeline.Resolve(spans));
        Assert.All(resolved.Where(s => s.Text == "Braskem"), s => Assert.Equal(EntityType.EMPRESA, s.Type));
        string output = Anonymizer.Apply(text, resolved, new EntityRegistry(), ScaleFactors.Identity).Text;
        Assert.Equal("A [EMPRESA_1] opera em [LOCAL_1]. O contrato com a [EMPRESA_1] foi assinado na [EMPRESA_1].", output);
    }

    [Fact]
    public void ManualTypeWinsOverTheMajority()
    {
        const string text = "Braskem, Braskem e Braskem.";
        var spans = new List<DetectedSpan>
        {
            Ner(text, "Braskem", EntityType.LOCAL, 0),
            Ner(text, "Braskem", EntityType.LOCAL, 1),
            new(text.LastIndexOf("Braskem", StringComparison.Ordinal), 7, EntityType.CLIENTE, "Braskem", "manual"),
        };
        DetectionPipeline.UnifyTypes(spans);
        Assert.All(spans, s => Assert.Equal(EntityType.CLIENTE, s.Type));
    }

    [Fact]
    public void ShortNameBeforeTheFullNamesDoesNotChangeTheLinks()
    {
        const string before = "Silva aprovou. João Silva e Maria Silva revisaram.";
        const string after = "João Silva e Maria Silva revisaram. Silva aprovou.";
        foreach (string text in new[] { before, after })
        {
            int lone = text.IndexOf("Silva aprovou", StringComparison.Ordinal);
            var spans = new List<DetectedSpan>
            {
                Ner(text, "João Silva", EntityType.PESSOA),
                Ner(text, "Maria Silva", EntityType.PESSOA),
                new(lone, 5, EntityType.PESSOA, "Silva", "ner", 0.9),
            };
            var reg = new EntityRegistry();
            Anonymizer.Apply(text, spans, reg, ScaleFactors.Identity);
            Assert.Equal(3, reg.Records.Count);
            Assert.Equal("João Silva", reg.FindByText(EntityType.PESSOA, "João Silva")!.Canonical);
            Assert.Equal("Maria Silva", reg.FindByText(EntityType.PESSOA, "Maria Silva")!.Canonical);
            Assert.Equal("Silva", reg.FindByText(EntityType.PESSOA, "Silva")!.Canonical);
        }
    }

    private const string Doc = """
        Contrato entre Petroquímica Exemplo S.A. e João Carlos da Silva, CPF 529.982.247-25.
        A unidade U-2100 produz 1.200 t/d a 350 °C, com receita de R$ 45 milhões por ano.
        O Sr. Silva responde pela bomba 2100-P-101A.
        """;

    private static (AnonymizationResult Result, EntityRegistry Registry, ScaleFactors Factors, List<DetectedSpan> Spans) Anonymize()
    {
        var profile = new CompanyProfile { Terms = [new ProfileTerm { Text = "Petroquímica Exemplo S.A.", Type = EntityType.EMPRESA }] };
        var spans = DetectionPipeline.CreateDefault().Run(new DetectionContext(Doc, profile));
        // Names come from NER in the app. The test marks them by hand.
        int i = Doc.IndexOf("João Carlos da Silva", StringComparison.Ordinal);
        spans.Add(new DetectedSpan(i, "João Carlos da Silva".Length, EntityType.PESSOA, "João Carlos da Silva", "manual"));
        int j = Doc.IndexOf("Sr. Silva", StringComparison.Ordinal) + 4;
        spans.Add(new DetectedSpan(j, 5, EntityType.PESSOA, "Silva", "manual"));
        var reg = new EntityRegistry();
        var f = new ScaleFactors(1.5, 0.5);
        return (Anonymizer.Apply(Doc, spans, reg, f), reg, f, spans);
    }

    [Fact]
    public void AnonymizedTextHasMarkersAndScaledNumbers()
    {
        var (r, _, _, _) = Anonymize();
        Assert.Contains("[EMPRESA_1]", r.Text);
        Assert.Contains("[PESSOA_1]", r.Text);
        Assert.Contains("[CPF_1]", r.Text);
        Assert.Contains("U-[UNIDADE_1]", r.Text);
        Assert.Contains("[UNIDADE_1]-P-101A", r.Text);
        Assert.Contains("1.800 t/d", r.Text);
        Assert.Contains("350 °C", r.Text);
        Assert.Contains("R$ 22,5 milhões", r.Text);
        Assert.Contains("O Sr. [PESSOA_1]", r.Text);
        Assert.DoesNotContain("Silva", r.Text);
        Assert.DoesNotContain("529.982", r.Text);
    }

    [Fact]
    public void RoundTripRestoresOriginal()
    {
        var (r, reg, f, _) = Anonymize();
        var back = Reidentifier.Restore(r.Text, reg, f);
        // "Silva" restores to the canonical full name, which is the only intended difference.
        string expected = Doc.Replace("O Sr. Silva", "O Sr. João Carlos da Silva");
        Assert.Equal(expected, back.Text);
        Assert.Equal(0, back.UnknownMarkers);
    }

    [Fact]
    public void TolerantMarkersInAnswer()
    {
        var (_, reg, f, _) = Anonymize();
        string answer = "Recomendo que **[PESSOA_1]** revise; [Pessoa 1] e PESSOA_1 concordam. The [PERSON_1] at [COMPANY_1] ... [PESSOA_9] não existe. A planta poderia chegar a 2.400 t/d.";
        var back = Reidentifier.Restore(answer, reg, f);
        Assert.Equal(4, back.Items.Count(i => i.Kind == RestoreKind.Marker && i.Restored == "João Carlos da Silva"));
        Assert.Contains("**João Carlos da Silva**", back.Text);
        Assert.Contains("Petroquímica Exemplo S.A.", back.Text);
        Assert.Equal(1, back.UnknownMarkers);
        Assert.Contains("1.600 t/d", back.Text);
    }

    [Fact]
    public void LeakCheckFindsLeftovers()
    {
        var (r, reg, _, _) = Anonymize();
        Assert.Empty(LeakChecker.Check(r.Text, reg));

        string leaked = r.Text + "\nContato: joao@example.com, Silva, CPF 52998224725.";
        var findings = LeakChecker.Check(leaked, reg);
        Assert.Contains(findings, x => x.Text == "Silva");
        Assert.Contains(findings, x => x.Text == "52998224725");
        Assert.Contains(findings, x => x.Type == EntityType.EMAIL);
    }

    [Fact]
    public void ExcludedSpansAreLeftAlone()
    {
        var spans = DetectionPipeline.CreateDefault().Run(new DetectionContext("CPF 529.982.247-25"));
        foreach (var s in spans) s.Include = false;
        var r = Anonymizer.Apply("CPF 529.982.247-25", spans, new EntityRegistry(), ScaleFactors.Identity);
        Assert.Equal("CPF 529.982.247-25", r.Text);
    }

    [Fact]
    public void QuantityTurnedIntoMarker()
    {
        string text = "Temperatura do reator: 412 °C.";
        var spans = DetectionPipeline.CreateDefault().Run(new DetectionContext(text));
        var t = Assert.Single(spans, s => s.Type == EntityType.QUANTIDADE);
        t.Action = SpanAction.Pseudonymize;
        var reg = new EntityRegistry();
        var r = Anonymizer.Apply(text, spans, reg, ScaleFactors.Identity);
        Assert.Equal("Temperatura do reator: [VALOR_1].", r.Text);
        Assert.Equal("Temperatura do reator: 412 °C.", Reidentifier.Restore(r.Text, reg, ScaleFactors.Identity).Text);
    }
}

public class VaultTests
{
    [Fact]
    public void PasswordRoundTripAndWrongPassword()
    {
        byte[] plain = "segredo industrial"u8.ToArray();
        byte[] enc = VaultCrypto.Encrypt(plain, new VaultKey.Password("correta"));
        Assert.Equal(plain, VaultCrypto.Decrypt(enc, new VaultKey.Password("correta")));
        Assert.ThrowsAny<CryptographicException>(() => VaultCrypto.Decrypt(enc, new VaultKey.Password("errada")));
    }

    [Fact]
    public void TamperedHeaderFails()
    {
        byte[] enc = VaultCrypto.Encrypt("x"u8, new VaultKey.Password("p"));
        enc[10] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => VaultCrypto.Decrypt(enc, new VaultKey.Password("p")));
    }

    [Fact]
    public void WindowsUserKey()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] enc = VaultCrypto.Encrypt("abc"u8, new VaultKey.WindowsUser());
        Assert.Equal("abc"u8.ToArray(), VaultCrypto.Decrypt(enc, new VaultKey.WindowsUser()));
    }

    [Fact]
    public void SessionStoreRoundTrip()
    {
        string root = Path.Combine(Path.GetTempPath(), "docanon-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new SessionStore(root);
            var s = Session.CreateNew("teste");
            s.Registry.GetOrCreate(EntityType.PESSOA, "Maria Souza");
            s.Documents.Add("contrato.pdf");
            string path = store.Save(s, new VaultKey.Password("pw"));
            Assert.DoesNotContain("Maria", File.ReadAllText(path));

            var loaded = store.Load(path, new VaultKey.Password("pw"));
            Assert.Equal(s.KExt, loaded.KExt);
            Assert.Equal("[PESSOA_1]", loaded.Registry.FindByText(EntityType.PESSOA, "maria souza")!.Token);
            Assert.Equal("[PESSOA_2]", loaded.Registry.GetOrCreate(EntityType.PESSOA, "Paulo Lima").Token);

            var listed = Assert.Single(store.List());
            Assert.True(listed.PasswordProtected);
            EncryptedStore.SecureDelete(path);
            Assert.Empty(store.List());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ProfileExportAndImport()
    {
        string root = Path.Combine(Path.GetTempPath(), "docanon-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var p = new CompanyProfile
            {
                Name = "Cliente Z",
                Terms = [new ProfileTerm { Text = "Refinaria Exemplo", Type = EntityType.PLANTA }],
                Patterns = [new ProfilePattern { Pattern = @"\bZ-\d{3}\b", Type = EntityType.UNIDADE }],
            };
            string file = Path.Combine(root, "backup.docprofile");
            Assert.Throws<ArgumentException>(() => ProfileStore.Export(p, file, "curta"));
            ProfileStore.Export(p, file, "senha-longa-1");
            Assert.DoesNotContain("Refinaria", File.ReadAllText(file));

            Assert.Null(ProfileStore.ReadFile(file, null));
            Assert.ThrowsAny<CryptographicException>(() => ProfileStore.ReadFile(file, "senha-errada"));
            var back = ProfileStore.ReadFile(file, "senha-longa-1")!;
            Assert.Equal("Refinaria Exemplo", back.Terms[0].Text);
            Assert.Equal(EntityType.UNIDADE, back.Patterns[0].Type);

            // Importing twice keeps one profile, because the second import replaces the first.
            var store = new ProfileStore(root);
            store.Import(back, new VaultKey.Password("pw"));
            store.Import(ProfileStore.ReadFile(file, "senha-longa-1")!, new VaultKey.Password("pw"));
            Assert.Single(store.List());

            string json = Path.Combine(root, "perfil.json");
            File.WriteAllText(json, """{ "Name": "JSON", "Terms": [ { "Text": "X", "Type": "EMPRESA" } ] }""");
            Assert.Equal("JSON", ProfileStore.ReadFile(json, null)!.Name);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public void ProfileStoreRoundTrip()
    {
        string root = Path.Combine(Path.GetTempPath(), "docanon-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ProfileStore(root);
            var p = new CompanyProfile { Name = "Cliente A", Terms = [new ProfileTerm { Text = "Refinaria Exemplo", Type = EntityType.PLANTA }] };
            string path = store.Save(p, new VaultKey.Password("pw"));
            var loaded = store.Load(path, new VaultKey.Password("pw"));
            Assert.Equal(EntityType.PLANTA, loaded.Terms[0].Type);
            p.Name = "Cliente B";
            store.Save(p, new VaultKey.Password("pw"));
            Assert.Single(store.List());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
