using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SpokaPilote.Core.Sources.Oem;

/// <summary>Catalogue Dell d'un modèle, tel que décrit par l'index (CatalogIndexPC.cab).</summary>
/// <param name="SystemId">Identifiant système Dell (« 0C0C »), comparé sans tenir compte de la casse.</param>
/// <param name="Version">Version du catalogue du modèle (« 2026.11.25 »).</param>
/// <param name="Path">Chemin relatif sur downloads.dell.com (« FOLDER15282271M/1/Latitude_0C0C.cab »).</param>
/// <param name="Sha256">Empreinte publiée par l'index signé : elle épingle le fichier, quelle que soit sa date de signature.</param>
internal sealed record DellModelCatalog(string SystemId, string Version, string Path, long? Size, string Sha256, string? Sha1, string? Md5,
    string? Name, DateTimeOffset? CreatedAt, bool IsLatest)
{
    /// <summary>Adresse officielle du catalogue du modèle (toujours downloads.dell.com, quel que soit baseLocation).</summary>
    public Uri Url => new($"https://{DellCatalogIndex.Host}/{Path}");
}

/// <summary>
/// Index des catalogues Dell par modèle (https://downloads.dell.com/catalog/CatalogIndexPC.cab, celui de Dell Command |
/// Update depuis que CatalogPC.cab n'est plus régénéré, juin 2026). L'index, signé Authenticode par Dell, liste pour
/// chaque modèle (&lt;GroupManifest&gt;, &lt;Model systemID&gt;) le catalogue à télécharger, sa version et ses empreintes
/// (&lt;ManifestInformation path version&gt;&lt;Cryptography&gt;). Le catalogue d'un modèle reprend le format
/// &lt;Manifest&gt;/&lt;SoftwareComponent&gt; de CatalogPC (schéma 3.0, espace de noms « openmanage/cm/dm »).
/// <para>
/// Partagé avec la console (préchargement du cache, lien de fichier dans SpokaPilote.Server.csproj) : bibliothèque de
/// base uniquement. Les entrées dont le chemin n'est pas un simple chemin relatif vers un .cab, ou sans SHA-256, sont
/// ignorées : une entrée de l'index ne peut désigner qu'un fichier de downloads.dell.com, épinglé par son empreinte.
/// </para>
/// </summary>
internal static partial class DellCatalogIndex
{
    public const string Host = "downloads.dell.com";
    public const string Url = "https://downloads.dell.com/catalog/CatalogIndexPC.cab";
    /// <summary>Ancien catalogue général : plus régénéré par Dell depuis juin 2026 (version 26.06.12), gardé en repli.</summary>
    public const string LegacyCatalogUrl = "https://downloads.dell.com/catalog/CatalogPC.cab";
    /// <summary>Taille maximale lue pour l'index décompressé (quelques Mo en 2026).</summary>
    public const long MaxIndexBytes = 128L * 1024 * 1024;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-.]*(/[A-Za-z0-9_\-.]+)*\.cab$", RegexOptions.CultureInvariant)]
    private static partial Regex SafePath();

    [GeneratedRegex("^[0-9A-Fa-f]{1,8}$", RegexOptions.CultureInvariant)]
    private static partial Regex SystemIdPattern();

    /// <summary>Chemin acceptable : relatif, sans « .. », sans requête ni hôte, vers un fichier .cab.</summary>
    internal static bool IsSafePath(string? path) =>
        path is { Length: > 0 and <= 260 } && SafePath().IsMatch(path) && !path.Contains("..", StringComparison.Ordinal);

    /// <summary>Identifiant système Dell plausible (hexadécimal court, « 0C0C ») : seul format cherché dans l'index.</summary>
    internal static bool IsSystemId(string? value) => value is not null && SystemIdPattern().IsMatch(value.Trim());

    /// <summary>Entrées de l'index (une par modèle et par catalogue), lues au fil de l'eau.</summary>
    public static IEnumerable<DellModelCatalog> Read(Stream xml)
    {
        using var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true });
        reader.MoveToContent();
        if (reader.LocalName != "ManifestIndex") throw new InvalidDataException($"index Dell inattendu (racine « {reader.LocalName} »)");
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "GroupManifest")
            {
                reader.Read();
                continue;
            }
            if (XNode.ReadFrom(reader) is not XElement group) continue;
            foreach (var entry in FromGroup(group)) yield return entry;
        }
    }

    public static IEnumerable<DellModelCatalog> Read(string xmlPath)
    {
        using var stream = File.OpenRead(xmlPath);
        foreach (var entry in Read(stream)) yield return entry;
    }

    /// <summary>
    /// Catalogue du modèle <paramref name="systemId"/> : un modèle peut figurer dans plusieurs groupes (ou marques) ; la
    /// version la plus récente l'emporte, puis celle que son groupe désigne comme « latest », puis la plus récente.
    /// </summary>
    public static DellModelCatalog? Find(IEnumerable<DellModelCatalog> entries, string systemId)
    {
        var id = systemId.Trim();
        return Newest(entries.Where(e => string.Equals(e.SystemId, id, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Catalogue retenu pour chaque modèle de l'index (clé : identifiant système en majuscules).</summary>
    public static Dictionary<string, DellModelCatalog> LatestByModel(IEnumerable<DellModelCatalog> entries) =>
        entries.GroupBy(e => e.SystemId.ToUpperInvariant())
            .ToDictionary(g => g.Key, g => Newest(g)!, StringComparer.OrdinalIgnoreCase);

    private static DellModelCatalog? Newest(IEnumerable<DellModelCatalog> entries) =>
        entries.OrderByDescending(e => e, VersionOrder.Instance)
            .ThenByDescending(e => e.IsLatest)
            .ThenByDescending(e => e.CreatedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

    private static IEnumerable<DellModelCatalog> FromGroup(XElement group)
    {
        var latest = group.Attribute("latest")?.Value;
        var models = Children(Child(group, "SupportedSystems"), "Brand").SelectMany(b => Children(b, "Model"))
            .Where(m => m.Attribute("systemIDType")?.Value is null or "BIOS")
            .Select(m => m.Attribute("systemID")?.Value?.Trim())
            .Where(IsSystemId)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (models.Count == 0) yield break;
        foreach (var info in Children(group, "ManifestInformation"))
        {
            var path = info.Attribute("path")?.Value?.Trim();
            var version = info.Attribute("version")?.Value?.Trim();
            var hashes = Children(Child(info, "Cryptography"), "Hash")
                .GroupBy(h => (h.Attribute("algorithm")?.Value ?? "").ToUpperInvariant())
                .ToDictionary(g => g.Key, g => g.First().Value.Trim());
            var sha256 = hashes.GetValueOrDefault("SHA256");
            if (!IsSafePath(path) || string.IsNullOrEmpty(version) || !IsHex(sha256, 64)) continue;
            var size = long.TryParse(info.Attribute("size")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0 ? s : (long?)null;
            var created = DateTimeOffset.TryParse(info.Attribute("creationDateTime")?.Value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var c)
                ? c
                : (DateTimeOffset?)null;
            var name = (Child(info, "Display")?.Value ?? Child(group, "Display")?.Value)?.Trim();
            var isLatest = latest is not null && string.Equals(info.Attribute("id")?.Value, latest, StringComparison.OrdinalIgnoreCase);
            var sha1 = hashes.GetValueOrDefault("SHA1") is { } h1 && IsHex(h1, 40) ? h1 : null;
            var md5 = hashes.GetValueOrDefault("MD5") is { } h5 && IsHex(h5, 32) ? h5 : null;
            foreach (var id in models)
                yield return new DellModelCatalog(id!.ToUpperInvariant(), version, path!, size, sha256!.ToUpperInvariant(), sha1, md5, name, created, isLatest);
        }
    }

    private static bool IsHex(string? value, int length) => value is not null && value.Length == length && value.All(Uri.IsHexDigit);

    // L'index a un espace de noms par défaut (« openmanage/cm/dm ») : lecture par nom local, quel qu'il soit.
    private static XElement? Child(XElement? parent, string name) => parent?.Elements().FirstOrDefault(e => e.Name.LocalName == name);

    private static IEnumerable<XElement> Children(XElement? parent, string name) =>
        parent?.Elements().Where(e => e.Name.LocalName == name) ?? [];

    /// <summary>Versions « 2026.11.25 » comparées numériquement ; à défaut, ordre ordinal.</summary>
    private sealed class VersionOrder : IComparer<DellModelCatalog>
    {
        public static readonly VersionOrder Instance = new();

        public int Compare(DellModelCatalog? x, DellModelCatalog? y)
        {
            if (x is null || y is null) return x is null ? (y is null ? 0 : -1) : 1;
            if (System.Version.TryParse(x.Version, out var a) && System.Version.TryParse(y.Version, out var b)) return a.CompareTo(b);
            return string.CompareOrdinal(x.Version, y.Version);
        }
    }
}
