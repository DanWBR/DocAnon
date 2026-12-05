using System.Text.Json;
using System.Text.Json.Serialization;
using DocAnon.Core.Pseudonymization;
using DocAnon.Core.Quantities;

namespace DocAnon.Core.Vault;

/// <summary>
/// One file that the folder workflow wrote to the anonymized folder: where it came from and the
/// hash of what was written, so the way back can tell what the AI changed.
/// </summary>
public sealed class FolderEntry
{
    /// <summary>Path of the source file, relative to the source folder, with forward slashes.</summary>
    public string Original { get; set; } = "";

    /// <summary>Path of the written file, relative to the anonymized folder.</summary>
    public string Anonymized { get; set; } = "";

    public string Sha256 { get; set; } = "";

    /// <summary>True for the copy in the format of the source. The text and the images written next to it are not primary.</summary>
    public bool Primary { get; set; }
}

/// <summary>
/// A conversation with an external AI. All documents of a session share the same markers and
/// the same scale factors, so the AI sees one consistent picture.
/// </summary>
public sealed class Session
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Label written in the file name. It is not encrypted, so it should not contain sensitive names.</summary>
    public string Label { get; set; } = "sessao";

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string? ProfileId { get; set; }
    public double KExt { get; set; } = 1;
    public double KMoney { get; set; } = 1;
    public List<EntityRecord> Entities { get; set; } = [];
    public List<string> Documents { get; set; } = [];
    public Dictionary<string, string?> ScaledNumbers { get; set; } = [];

    /// <summary>The files of the anonymized folder, when the session anonymized a whole folder.</summary>
    public List<FolderEntry> FolderFiles { get; set; } = [];

    [JsonIgnore]
    public EntityRegistry Registry { get; private set; } = new();

    [JsonIgnore]
    public ScaleFactors Factors => new(KExt, KMoney);

    public static Session CreateNew(string label, double min = 0.4, double max = 2.5)
    {
        var f = ScaleFactors.Random(min, max);
        return new Session { Label = label, KExt = f.KExt, KMoney = f.KMoney };
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    public byte[] Serialize()
    {
        Entities = Registry.Records.ToList();
        ScaledNumbers = new Dictionary<string, string?>(Registry.ScaledNumbers);
        return JsonSerializer.SerializeToUtf8Bytes(this, Json);
    }

    public static Session Deserialize(byte[] utf8)
    {
        var s = JsonSerializer.Deserialize<Session>(utf8, Json) ?? throw new InvalidDataException("Sessão vazia.");
        s.Registry = new EntityRegistry();
        s.Registry.Load(s.Entities);
        foreach (var kv in s.ScaledNumbers) s.Registry.ScaledNumbers[kv.Key] = kv.Value;
        return s;
    }
}
