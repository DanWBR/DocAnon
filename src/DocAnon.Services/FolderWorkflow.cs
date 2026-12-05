using System.Security.Cryptography;
using System.Text;
using DocAnon.Core.Detection;
using DocAnon.Core.Model;
using DocAnon.Core.Profiles;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Vault;
using DocAnon.Extraction;

namespace DocAnon.Services;

/// <summary>What happened to one file of the source folder.</summary>
public sealed record FolderFileReport(string Original, IReadOnlyList<string> Written, int Markers, int Scaled, IReadOnlyList<string> Leaks, IReadOnlyList<string> Notes);

public sealed class FolderAnonymizeResult
{
    public List<FolderFileReport> Files { get; } = [];

    /// <summary>Files in formats the app does not read. They are not copied to the anonymized folder.</summary>
    public List<string> Skipped { get; } = [];

    public List<(string File, string Error)> Failed { get; } = [];

    public bool HasLeaks => Files.Any(f => f.Leaks.Count > 0);
}

public enum FolderChange
{
    /// <summary>A file that the anonymization did not write.</summary>
    Created,

    /// <summary>A file of the anonymization whose content changed.</summary>
    Modified,
}

public sealed record FolderRestoredFile(string Anonymized, string Restored, FolderChange Change, int Markers, int Quantities, IReadOnlyList<string> UnknownMarkers, IReadOnlyList<string> Notes);

public sealed class FolderRestoreResult
{
    public List<FolderRestoredFile> Files { get; } = [];
    public int Unchanged { get; set; }

    /// <summary>Files of the anonymization that are not in the folder anymore, by their original path.</summary>
    public List<string> Deleted { get; } = [];

    public List<(string File, string Error)> Failed { get; } = [];

    public bool HasUnknownMarkers => Files.Any(f => f.UnknownMarkers.Count > 0);
}

/// <summary>
/// The folder round trip: every document of a folder is anonymized into a second folder with the
/// same layout, an AI works there, and afterwards the files it created or changed get the real
/// values back. The session keeps which file came from which, with a hash of each file written, so
/// the way back knows what the AI touched. Nothing about the originals is written to the anonymized folder.
/// </summary>
public sealed class FolderWorkflow(Engine engine)
{
    private static readonly HashSet<string> ImageExtensions = [".png", ".jpg", ".jpeg", ".tif", ".tiff", ".bmp", ".gif", ".webp"];

    private static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static bool IsInside(string folder, string path)
    {
        string f = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(f, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Anonymizes every readable file under <paramref name="source"/> into <paramref name="output"/>.
    /// All files are detected first and exported afterwards, so a name found in the last file is
    /// also replaced in the first one.
    /// </summary>
    public async Task<FolderAnonymizeResult> AnonymizeAsync(string source, string output, Session session, CompanyProfile? profile,
        bool images = true, Action<string>? log = null, CancellationToken ct = default)
    {
        source = Path.GetFullPath(source);
        output = Path.GetFullPath(output);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException($"Pasta não encontrada: {source}");
        if (string.Equals(Path.TrimEndingDirectorySeparator(source), Path.TrimEndingDirectorySeparator(output), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A pasta de saída tem de ser diferente da pasta de origem.");

        var result = new FolderAnonymizeResult();
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(f => !IsInside(output, f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // First pass: read and detect everything, and fill the session with what was found.
        var docs = new List<(string Rel, ExtractedDocument Doc, List<DetectedSpan> Spans)>();
        foreach (string file in files)
        {
            ct.ThrowIfCancellationRequested();
            string rel = Rel(source, file);
            if (!engine.Extractor.CanRead(file))
            {
                result.Skipped.Add(rel);
                continue;
            }
            log?.Invoke($"lendo {rel}");
            try
            {
                var doc = await engine.ExtractAsync(file, ct);
                var spans = await engine.DetectAsync(doc, profile, ct: ct, session: session);
                Anonymizer.Apply(doc.Text, spans, session.Registry, session.Factors);
                docs.Add((rel, doc, spans));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Failed.Add((rel, ex.Message));
            }
        }

        // Second pass: each file is checked against the whole session and written.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<FolderEntry>();
        foreach (var (rel, doc, found) in docs)
        {
            ct.ThrowIfCancellationRequested();
            log?.Invoke($"anonimizando {rel}");
            try
            {
                var spans = DetectionPipeline.WithSession(new DetectionContext(doc.Text, profile), found, session.Registry);
                var pkg = await engine.ExportAsync(doc, spans, session, profile, images, ct);
                var written = new List<string>();
                string anon = Unique(AnonymizedPath(rel, session, profile), used);

                async Task Write(string relPath, byte[] bytes, bool primary)
                {
                    string full = Path.Combine(output, relPath);
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    await File.WriteAllBytesAsync(full, bytes, ct);
                    entries.Add(new FolderEntry { Original = rel, Anonymized = relPath, Sha256 = Hash(bytes), Primary = primary });
                    written.Add(relPath);
                }

                byte[] text = Encoding.UTF8.GetBytes(pkg.Anonymized.Text);
                bool hasCopy = pkg.NativeCopy is not null && pkg.NativeCopyExtension is not null;
                if (hasCopy)
                {
                    string copyPath = Path.ChangeExtension(anon, null) + pkg.NativeCopyExtension;
                    if (!string.Equals(copyPath, anon, StringComparison.OrdinalIgnoreCase)) copyPath = Unique(copyPath, used);
                    await Write(copyPath, pkg.NativeCopy!, primary: true);
                    // The PDF copy holds only images, so the text goes next to it.
                    if (pkg.NativeCopyExtension == ".pdf") await Write(Unique(copyPath + ".md", used), text, primary: false);
                }
                else if (Path.GetExtension(rel).ToLowerInvariant() is ".md" or ".markdown")
                {
                    // The anonymized text of a Markdown file is the file itself.
                    await Write(anon, text, primary: true);
                }
                else if (ImageExtensions.Contains(Path.GetExtension(rel).ToLowerInvariant()) && pkg.Pages.Count == 1)
                {
                    // A picture becomes the redacted picture, with the text that was read from it next to it.
                    string picture = Path.ChangeExtension(anon, ".png");
                    if (!string.Equals(picture, anon, StringComparison.OrdinalIgnoreCase)) picture = Unique(picture, used);
                    await Write(picture, pkg.Pages[0].Png, primary: true);
                    await Write(Unique(picture + ".md", used), text, primary: false);
                }
                else
                {
                    await Write(Unique(anon + ".md", used), text, primary: false);
                    for (int i = 0; i < pkg.Pages.Count; i++)
                        await Write(Unique($"{anon}.p{i + 1:00}.png", used), pkg.Pages[i].Png, primary: false);
                }

                var leaks = pkg.TextLeaks.Select(l => l.Reason)
                    .Concat(pkg.NativeLeaks.Select(l => $"{l.Reason} (cópia {pkg.NativeCopyExtension})"))
                    .Concat(pkg.VisualLeaks.Select(l => $"ainda legível na imagem {l.Source}"))
                    .GroupBy(r => r).Select(g => g.Count() > 1 ? $"{g.Key} ({g.Count()}x)" : g.Key).ToList();
                var notes = doc.Warnings.Concat(pkg.NativeWarnings).Concat(pkg.SkippedPages.Select(s => "imagem não exportada: " + s)).ToList();
                result.Files.Add(new FolderFileReport(rel, written,
                    pkg.Anonymized.Replacements.Count(x => x.Action == SpanAction.Pseudonymize),
                    pkg.Anonymized.Replacements.Count(x => x.Action == SpanAction.Scale), leaks, notes));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Failed.Add((rel, ex.Message));
            }
        }

        // A second run over the same folder replaces what the first one recorded for these files.
        var redone = entries.Select(e => e.Anonymized).ToHashSet(StringComparer.OrdinalIgnoreCase);
        session.FolderFiles.RemoveAll(e => redone.Contains(e.Anonymized));
        session.FolderFiles.AddRange(entries);
        return result;
    }

    /// <summary>The path in the anonymized folder: every folder name and the file name go through the detectors.</summary>
    private static string AnonymizedPath(string rel, Session session, CompanyProfile? profile)
    {
        string[] parts = rel.Split('/');
        for (int i = 0; i < parts.Length; i++)
        {
            bool file = i == parts.Length - 1;
            string ext = file ? Path.GetExtension(parts[i]) : "";
            string stem = file ? Path.GetFileNameWithoutExtension(parts[i]) : parts[i];
            parts[i] = Engine.SafeFileStem(stem, session, profile).Trim() + ext;
        }
        return string.Join('/', parts);
    }

    private static string Unique(string rel, HashSet<string> used)
    {
        string candidate = rel;
        for (int n = 2; !used.Add(candidate); n++)
        {
            string ext = Path.GetExtension(rel);
            candidate = $"{rel[..^ext.Length]} ({n}){ext}";
        }
        return candidate;
    }

    /// <summary>
    /// Looks at <paramref name="anonymized"/> after the AI worked on it. Files that the
    /// anonymization wrote and that did not change are left alone. Files that changed and files
    /// that are new get the real values back and go to <paramref name="output"/>, under the
    /// original folder names. An existing file is only replaced with <paramref name="overwrite"/>;
    /// otherwise the restored file gets ".restaurado" in its name.
    /// </summary>
    public static async Task<FolderRestoreResult> RestoreAsync(string anonymized, string output, Session session, bool overwrite = false,
        Action<string>? log = null, CancellationToken ct = default)
    {
        anonymized = Path.GetFullPath(anonymized);
        output = Path.GetFullPath(output);
        if (!Directory.Exists(anonymized)) throw new DirectoryNotFoundException($"Pasta não encontrada: {anonymized}");
        var result = new FolderRestoreResult();
        var known = new Dictionary<string, FolderEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in session.FolderFiles) known[e.Anonymized] = e;

        // Anonymized folder to original folder, taken from the files that the session wrote.
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [""] = "" };
        foreach (var e in session.FolderFiles)
        {
            string a = Parent(e.Anonymized), o = Parent(e.Original);
            while (a.Length > 0 && o.Length > 0 && folders.TryAdd(a, o))
            {
                a = Parent(a);
                o = Parent(o);
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = Directory.EnumerateFiles(anonymized, "*", SearchOption.AllDirectories)
            .Where(f => !IsInside(output, f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            ct.ThrowIfCancellationRequested();
            string rel = Rel(anonymized, file);
            seen.Add(rel);
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(file, ct);
                known.TryGetValue(rel, out var entry);
                if (entry is not null && entry.Sha256 == Hash(bytes))
                {
                    result.Unchanged++;
                    continue;
                }
                log?.Invoke($"restaurando {rel}");
                var notes = new List<string>();
                string target = entry is { Primary: true } ? entry.Original : RestoredPath(rel, folders, session);
                string full = Path.Combine(output, target);
                if (File.Exists(full) && !overwrite)
                {
                    full = Path.Combine(Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full) + ".restaurado" + Path.GetExtension(full));
                    notes.Add("já existia um arquivo com esse nome; o restaurado ganhou \".restaurado\"");
                }

                byte[] restored = bytes;
                IReadOnlyList<RestoredItem> items = [];
                string ext = Path.GetExtension(file);
                if (FileReidentifier.IsSupported(file) || LooksLikeText(bytes))
                {
                    var r = FileReidentifier.Restore(bytes, FileReidentifier.IsSupported(file) ? ext : ".txt", session.Registry, session.Factors);
                    restored = r.Bytes;
                    items = r.Items;
                    notes.AddRange(r.Warnings);
                }
                else notes.Add("formato que o app não restaura; copiado como está");

                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                await File.WriteAllBytesAsync(full, restored, ct);
                result.Files.Add(new FolderRestoredFile(rel, Rel(output, full), entry is null ? FolderChange.Created : FolderChange.Modified,
                    items.Count(i => i.Kind == RestoreKind.Marker), items.Count(i => i.Kind == RestoreKind.Quantity),
                    items.Where(i => i.Kind == RestoreKind.UnknownMarker).Select(i => i.Found).Distinct().ToList(), notes));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.Failed.Add((rel, ex.Message));
            }
        }

        result.Deleted.AddRange(session.FolderFiles.Where(e => e.Primary && !seen.Contains(e.Anonymized)).Select(e => e.Original).Distinct());
        return result;
    }

    private static string Parent(string rel)
    {
        int slash = rel.LastIndexOf('/');
        return slash < 0 ? "" : rel[..slash];
    }

    /// <summary>
    /// The path of a file the AI created, or of a companion file such as the text of a PDF. The
    /// closest folder that the session knows gives the original folder, and the markers in the
    /// remaining names are restored.
    /// </summary>
    private static string RestoredPath(string rel, Dictionary<string, string> folders, Session session)
    {
        string folder = Parent(rel);
        var rest = new List<string> { rel[(folder.Length == 0 ? 0 : folder.Length + 1)..] };
        while (!folders.ContainsKey(folder))
        {
            string parent = Parent(folder);
            rest.Insert(0, folder[(parent.Length == 0 ? 0 : parent.Length + 1)..]);
            folder = parent;
        }
        var parts = new List<string>();
        if (folders[folder].Length > 0) parts.Add(folders[folder]);
        foreach (string name in rest)
        {
            string real = Reidentifier.Restore(name, session.Registry, session.Factors, unscaleQuantities: false).Text;
            foreach (char c in Path.GetInvalidFileNameChars()) real = real.Replace(c, '_');
            parts.Add(real);
        }
        return string.Join('/', parts);
    }

    /// <summary>True for files such as source code or notes, which have no zero bytes and are valid UTF-8.</summary>
    private static bool LooksLikeText(byte[] bytes)
    {
        if (bytes.AsSpan(0, Math.Min(bytes.Length, 8192)).Contains((byte)0)) return false;
        try
        {
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
