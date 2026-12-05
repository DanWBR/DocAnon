using System.Text.RegularExpressions;
using DocAnon.Core.Model;
using DocAnon.Core.Vault;
using DocAnon.Services;

namespace DocAnon.Integration.Tests;

/// <summary>
/// The folder round trip: a folder is anonymized, an AI changes and creates files in the anonymized
/// folder, and only those files come back with the real values.
/// </summary>
public class FolderWorkflowTests(EngineFixture fx) : IClassFixture<EngineFixture>
{
    private const string Notes = "Projeto Boreal/Carlos Eduardo Mendes - notas.md";

    private string MakeSource(string name)
    {
        string source = Path.Combine(fx.Folder, name);
        Directory.CreateDirectory(Path.Combine(source, "Projeto Boreal"));
        File.WriteAllText(Path.Combine(source, "ata.txt"), "Conforme Mendes indicou, a vazão 51300 foi mantida.\n");
        File.WriteAllText(Path.Combine(source, "Projeto Boreal", "relatorio.txt"),
            $"Relatório do {FixtureFactory.Project} para a {FixtureFactory.Client}.\nA carga é de 51.300 kg/h.\n");
        File.WriteAllText(Path.Combine(source, Notes), $"Responsável: {FixtureFactory.Person1}.\n");
        File.Copy(fx.Files.Single(f => f.EndsWith("contrato.docx", StringComparison.Ordinal)), Path.Combine(source, "contrato.docx"));
        File.WriteAllBytes(Path.Combine(source, "dados.bin"), [1, 0, 2, 0, 3]);
        return source;
    }

    private static string AnonymizedOf(Session session, string original) =>
        session.FolderFiles.Single(e => e.Original == original && e.Primary).Anonymized;

    [Fact]
    public async Task FolderGoesOutAnonymizedAndOnlyTheChangesComeBack()
    {
        string source = MakeSource("pasta");
        string anon = Path.Combine(fx.Folder, "pasta-anon");
        string back = Path.Combine(fx.Folder, "pasta-restaurado");
        var session = Session.CreateNew("pasta");
        var workflow = new FolderWorkflow(fx.Engine);

        var result = await workflow.AnonymizeAsync(source, anon, session, FixtureFactory.Profile());
        Assert.Empty(result.Failed);
        Assert.Equal(["dados.bin"], result.Skipped);
        Assert.Equal(4, result.Files.Count);
        Assert.Empty(result.Files.Single(f => f.Original == "ata.txt").Leaks);

        // The session was saved and loaded in between, as the two commands of the CLI do.
        session = Session.Deserialize(session.Serialize());

        string[] secrets = [FixtureFactory.Person1, "Carlos Eduardo", "Mendes", FixtureFactory.Client, "Boreal", "51300", "51.300"];
        var written = Directory.GetFiles(anon, "*", SearchOption.AllDirectories);
        Assert.DoesNotContain(written, f => f.EndsWith("dados.bin", StringComparison.Ordinal));
        foreach (string file in written)
        {
            Assert.DoesNotContain(secrets, s => Path.GetRelativePath(anon, file).Contains(s, StringComparison.OrdinalIgnoreCase));
            if (Path.GetExtension(file) is not (".txt" or ".md")) continue;
            string text = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain(secrets, s => text.Contains(s, StringComparison.OrdinalIgnoreCase));
        }

        // The name that only the notes spell out is replaced in the minutes too, which were read
        // first, and so is the flow rate that only the report gives a unit to.
        string person = session.Registry.FindByText(EntityType.PESSOA, FixtureFactory.Person1)!.Token;
        string client = session.Registry.FindByText(EntityType.CLIENTE, FixtureFactory.Client)!.Token;
        string minutes = Path.Combine(anon, AnonymizedOf(session, "ata.txt"));
        string report = Path.Combine(anon, AnonymizedOf(session, "Projeto Boreal/relatorio.txt"));
        Assert.Contains(person, await File.ReadAllTextAsync(minutes));
        string scaled = Regex.Match(await File.ReadAllTextAsync(report), @"(\S+) kg/h").Groups[1].Value;
        Assert.Contains(scaled.Replace(".", ""), await File.ReadAllTextAsync(minutes));

        // The AI changes one file, creates three and deletes one.
        await File.AppendAllTextAsync(minutes, $"Revisado por {person}.\n");
        string projectFolder = Path.GetDirectoryName(report)!;
        await File.WriteAllTextAsync(Path.Combine(projectFolder, "resumo.md"), $"Resumo para {person}: a carga é de {scaled} kg/h.\n");
        Directory.CreateDirectory(Path.Combine(anon, "novos"));
        await File.WriteAllTextAsync(Path.Combine(anon, "novos", "analise.py"), $"# autor: {person}\nprint('{client}')\n");
        await File.WriteAllBytesAsync(Path.Combine(anon, "novos", "figura.bin"), [9, 0, 9]);
        File.Delete(Path.Combine(anon, AnonymizedOf(session, Notes)));

        var restored = await FolderWorkflow.RestoreAsync(anon, back, session);
        Assert.Empty(restored.Failed);
        Assert.Equal(2, restored.Unchanged);
        Assert.Equal([Notes], restored.Deleted);
        Assert.Equal(4, restored.Files.Count);
        Assert.Equal(FolderChange.Modified, restored.Files.Single(f => f.Restored == "ata.txt").Change);
        Assert.False(restored.HasUnknownMarkers);

        // A marker comes back as the longest form of the name that the session saw.
        Assert.Equal($"Conforme {FixtureFactory.Person1} indicou, a vazão 51300 foi mantida.\nRevisado por {FixtureFactory.Person1}.\n", await File.ReadAllTextAsync(Path.Combine(back, "ata.txt")));
        Assert.Equal($"Resumo para {FixtureFactory.Person1}: a carga é de 51.300 kg/h.\n", await File.ReadAllTextAsync(Path.Combine(back, "Projeto Boreal", "resumo.md")));
        Assert.Equal($"# autor: {FixtureFactory.Person1}\nprint('{FixtureFactory.Client}')\n", await File.ReadAllTextAsync(Path.Combine(back, "novos", "analise.py")));
        Assert.Equal([9, 0, 9], await File.ReadAllBytesAsync(Path.Combine(back, "novos", "figura.bin")));
        Assert.False(File.Exists(Path.Combine(back, "Projeto Boreal", "relatorio.txt")));
        Assert.False(File.Exists(Path.Combine(back, "contrato.docx")));

        // A second run does not replace what is already there.
        await FolderWorkflow.RestoreAsync(anon, back, session);
        Assert.True(File.Exists(Path.Combine(back, "ata.restaurado.txt")));
        await FolderWorkflow.RestoreAsync(anon, back, session, overwrite: true);
        Assert.Single(Directory.GetFiles(back, "ata*"), f => f.EndsWith("ata.restaurado.txt", StringComparison.Ordinal));
    }
}
