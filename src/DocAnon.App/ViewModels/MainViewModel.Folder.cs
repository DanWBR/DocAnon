using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DocAnon.Services;

namespace DocAnon.App.ViewModels;

/// <summary>The folder round trip: anonymize a folder, let the AI work on the copy, restore what it changed.</summary>
public sealed partial class MainViewModel
{
    private const string AnonymizedSuffix = "-anon";
    private const string RestoredSuffix = "-restaurado";

    [ObservableProperty]
    private string folderSource = "";

    [ObservableProperty]
    private string folderAnonymized = "";

    [ObservableProperty]
    private string folderRestored = "";

    [ObservableProperty]
    private bool folderOverwrite;

    [ObservableProperty]
    private string folderSummary = "";

    public ObservableCollection<FolderItemView> FolderItems { get; } = [];

    private static string Trimmed(string folder) => Path.TrimEndingDirectorySeparator(folder.Trim());

    private static string Suggested(string folder, string suffix) => Trimmed(folder).Length == 0 ? "" : Trimmed(folder) + suffix;

    // Each folder suggests the next one, until the user types a different path there.
    partial void OnFolderSourceChanged(string? oldValue, string newValue)
    {
        if (FolderAnonymized == Suggested(oldValue ?? "", AnonymizedSuffix)) FolderAnonymized = Suggested(newValue, AnonymizedSuffix);
    }

    partial void OnFolderAnonymizedChanged(string? oldValue, string newValue)
    {
        if (FolderRestored == Suggested(oldValue ?? "", RestoredSuffix)) FolderRestored = Suggested(newValue, RestoredSuffix);
    }

    private bool CanUseFolders() => !IsBusy && Session is not null;

    private void FolderProgress(string message) => Dispatcher.UIThread.Post(() => Status = message);

    [RelayCommand(CanExecute = nameof(CanUseFolders))]
    private Task AnonymizeFolder() => RunBusy("Anonimizando a pasta...", async ct =>
    {
        string source = Trimmed(FolderSource), output = Trimmed(FolderAnonymized);
        if (source.Length == 0 || output.Length == 0)
        {
            Status = "Escolha a pasta original e a pasta anonimizada.";
            return;
        }
        var session = Session!;
        var profile = Profile;
        var engine = EnsureEngine();
        await ConfigureLlmAsync(engine, ct);
        var result = await Task.Run(() => new FolderWorkflow(engine).AnonymizeAsync(source, output, session, profile, images: true, FolderProgress, ct), ct);
        SaveSession();

        FolderItems.Clear();
        foreach (var (file, error) in result.Failed) FolderItems.Add(new FolderItemView(file, "", "erro: " + error));
        foreach (var f in result.Files.OrderByDescending(f => f.Leaks.Count > 0))
        {
            string detail = $"{f.Markers} marcadores, {f.Scaled} números escalados → {string.Join(", ", f.Written)}";
            FolderItems.Add(new FolderItemView(f.Original, detail, string.Join("; ", f.Leaks.Concat(f.Notes))));
        }
        foreach (string s in result.Skipped) FolderItems.Add(new FolderItemView(s, "não copiado: o DocAnon não lê este formato", ""));

        int leaking = result.Files.Count(f => f.Leaks.Count > 0);
        FolderSummary = $"{result.Files.Count} arquivo(s) anonimizado(s) em {output}."
                        + (result.Skipped.Count > 0 ? $" Arquivos não copiados, porque o DocAnon não lê o formato: {result.Skipped.Count}." : "")
                        + (result.Failed.Count > 0 ? $" Arquivos com erro: {result.Failed.Count}." : "")
                        + (leaking > 0
                            ? $" A checagem encontrou pontos para revisar em {leaking} arquivo(s); confira-os antes de entregar a pasta à IA."
                            : " A checagem de vazamento não encontrou problemas.");
        Status = FolderSummary;
    });

    [RelayCommand(CanExecute = nameof(CanUseFolders))]
    private Task RestoreFolder() => RunBusy("Procurando o que mudou na pasta anonimizada...", async ct =>
    {
        string anonymized = Trimmed(FolderAnonymized), output = Trimmed(FolderRestored);
        if (anonymized.Length == 0 || output.Length == 0)
        {
            Status = "Escolha a pasta anonimizada e a pasta restaurada.";
            return;
        }
        var session = Session!;
        if (session.FolderFiles.Count == 0)
        {
            Status = "Esta sessão não anonimizou nenhuma pasta. Abra a sessão em que a pasta foi anonimizada.";
            return;
        }
        bool overwrite = FolderOverwrite;
        var result = await Task.Run(() => FolderWorkflow.RestoreAsync(anonymized, output, session, overwrite, FolderProgress, ct), ct);

        FolderItems.Clear();
        foreach (var (file, error) in result.Failed) FolderItems.Add(new FolderItemView(file, "", "erro: " + error));
        foreach (var f in result.Files)
        {
            string change = f.Change == FolderChange.Created ? "criado pela IA" : "alterado pela IA";
            string detail = $"{change} ({f.Anonymized}): {f.Markers} marcadores, {f.Quantities} números";
            string problem = string.Join("; ", (f.UnknownMarkers.Count > 0 ? new[] { "marcadores que a sessão não conhece: " + string.Join(", ", f.UnknownMarkers) } : []).Concat(f.Notes));
            FolderItems.Add(new FolderItemView(f.Restored, detail, problem));
        }
        foreach (string d in result.Deleted) FolderItems.Add(new FolderItemView(d, "apagado na pasta anonimizada; o original não foi tocado", ""));

        FolderSummary = $"{result.Files.Count} arquivo(s) restaurado(s) em {output}: {result.Files.Count(f => f.Change == FolderChange.Created)} criado(s) e {result.Files.Count(f => f.Change == FolderChange.Modified)} alterado(s) pela IA."
                        + $" Arquivos sem mudança, que ficaram de fora: {result.Unchanged}."
                        + (result.Deleted.Count > 0 ? $" Arquivos apagados na pasta anonimizada: {result.Deleted.Count}." : "")
                        + (result.Failed.Count > 0 ? $" Arquivos com erro: {result.Failed.Count}." : "")
                        + (result.HasUnknownMarkers ? " Há marcadores que a sessão não conhece." : "");
        Status = FolderSummary;
    });
}
