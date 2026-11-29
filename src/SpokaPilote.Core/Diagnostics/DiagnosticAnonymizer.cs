using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace SpokaPilote.Core.Diagnostics;

/// <summary>Catégorie d'une valeur remplacée par un pseudonyme (préfixe du pseudonyme : « POSTE-1 », « IP-3 »...).</summary>
public enum PseudonymKind
{
    Computer,
    User,
    Domain,
    Serial,
    Guid,
    Mac,
    IPv4,
    IPv6,
    Server,
    Email,
    Sid,
    UsbSerial,
}

/// <summary>
/// Valeurs propres au poste connues d'avance (nom de l'ordinateur, comptes, domaine, numéros de série, adresses des cartes
/// réseau, console...) : remplacées partout, quel que soit le contexte, en plus des formats reconnus par motif.
/// </summary>
public sealed class AnonymizationSeeds
{
    public List<string> ComputerNames { get; } = new();
    /// <summary>Comptes, noms complets, dossiers de profil.</summary>
    public List<string> UserNames { get; } = new();
    /// <summary>
    /// Noms d'une même personne (compte « Pierre », nom complet, dossier de profil « pierr ») : un seul pseudonyme. Les
    /// groupes passent avant <see cref="UserNames"/>.
    /// </summary>
    public List<IReadOnlyList<string>> UserAliasGroups { get; } = new();
    public List<string> Domains { get; } = new();
    public List<string> SerialNumbers { get; } = new();
    /// <summary>MachineGuid, UUID SMBIOS.</summary>
    public List<string> Guids { get; } = new();
    public List<string> MacAddresses { get; } = new();
    public List<string> IpAddresses { get; } = new();
    /// <summary>Console centrale, serveur WSUS, hôtes de la politique ou du catalogue d'imprimantes, serveurs des dépôts.</summary>
    public List<string> Servers { get; } = new();
}

/// <summary>
/// Anonymisation d'un diagnostic : chaque valeur identifiante est remplacée par un pseudonyme stable dans l'archive
/// (« PC-COMPTA » devient « POSTE-1 » dans tous les fichiers). Deux passes : <see cref="Discover"/> sur tous les textes
/// (les valeurs trouvées par motif sont ensuite remplacées partout, même hors contexte), puis <see cref="Apply"/>.
/// Aucune table de correspondance n'est écrite dans l'archive.
/// Remplacés : valeurs connues (<see cref="AnonymizationSeeds"/>), adresses e-mail, hôtes des URL (sauf domaines publics
/// des éditeurs), serveurs des chemins UNC, noms de machine des domaines internes (.local, .lan, .corp...), dossiers de
/// profil (C:\Users\&lt;nom&gt;), SID de domaine ou de poste, adresses MAC, IPv6, IPv4 (voir <see cref="ReplaceIpv4"/>),
/// numéros de série des périphériques USB et adresses Bluetooth des identifiants d'instance.
/// </summary>
public sealed partial class DiagnosticAnonymizer
{
    private static readonly HashSet<string> NonPersonalNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Public", "Default", "Default User", "All Users", "defaultuser0", "defaultuser100000", "SYSTEM", "SYSTÈME", "LOCAL SERVICE",
        "NETWORK SERVICE", "SERVICE LOCAL", "SERVICE RÉSEAU", "Administrateur", "Administrateurs", "Administrator",
        "Administrators", "Admin", "Utilisateur", "Utilisateurs", "User", "Users", "Invité", "Invités", "Guest", "Guests",
        "DefaultAccount", "WDAGUtilityAccount", "WsiAccount", "TrustedInstaller", "WORKGROUP", "GROUPE", "GROUPE DE TRAVAIL",
        "MSHOME", "localhost", "AUTORITE NT", "NT AUTHORITY", "BUILTIN", "Window Manager", "Font Driver Host", "SpokaPilote",
        "Microsoft", "Windows", "Intel", "Dell", "Lenovo", "NVIDIA", "Realtek",
    };

    /// <summary>Domaines publics conservés dans les URL (sources officielles, éditeurs, autorités de certification).</summary>
    internal static readonly string[] PublicHostSuffixes =
    [
        "microsoft.com", "windowsupdate.com", "windows.com", "msftconnecttest.com", "live.com", "office.com", "bing.com",
        "msedge.net", "azureedge.net", "github.com", "githubusercontent.com", "github.io", "dell.com", "hp.com", "lenovo.com",
        "nvidia.com", "geforce.com", "intel.com", "amd.com", "digicert.com", "verisign.com", "globalsign.com", "globalsign.net",
        "sectigo.com", "usertrust.com", "entrust.net", "letsencrypt.org", "lencr.org", "w3.org", "xmlsoap.org",
        "openxmlformats.org", "purl.org", "schema.org", "example.com", "example.org", "example.net", "localhost",
        "ghcr.io", "docker.com", "nuget.org", "dot.net", "spokator.github.io",
    ];

    private readonly Dictionary<(PseudonymKind, string), string> _pseudonyms = new();
    private readonly Dictionary<PseudonymKind, int> _counters = new();
    /// <summary>Valeurs remplacées partout (connues d'avance ou trouvées par motif) → pseudonyme.</summary>
    private readonly Dictionary<string, (PseudonymKind Kind, string Pseudonym)> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _domains = new();
    private Regex? _knownRegex;
    private Regex? _domainHostRegex;
    /// <summary>Valeur d'une propriété JSON « …version… » en cours de traitement (voir <see cref="Ipv4Replacement"/>).</summary>
    private bool _versionValue;

    public DiagnosticAnonymizer(AnonymizationSeeds? seeds = null)
    {
        if (seeds is null) return;
        foreach (var v in seeds.ComputerNames) AddKnown(PseudonymKind.Computer, v);
        foreach (var v in seeds.Domains) AddDomain(v);
        foreach (var group in seeds.UserAliasGroups)
        {
            string? pseudonym = null;
            foreach (var v in group) pseudonym = AddUser(v, pseudonym) ?? pseudonym;
        }
        foreach (var v in seeds.UserNames) AddUser(v);
        foreach (var v in seeds.SerialNumbers) AddKnown(PseudonymKind.Serial, v, minLength: 4);
        foreach (var v in seeds.Guids) AddGuid(v);
        foreach (var v in seeds.MacAddresses) AddMac(v);
        foreach (var v in seeds.IpAddresses) AddIp(v);
        foreach (var v in seeds.Servers) AddServer(v);
    }

    /// <summary>Nombre de pseudonymes attribués, par catégorie (valeurs connues d'avance comprises, même absentes des textes).</summary>
    public IReadOnlyDictionary<PseudonymKind, int> Counts => _counters;

    /// <summary>Pseudonymes distincts réellement présents dans ces textes anonymisés, par catégorie (README).</summary>
    public static Dictionary<PseudonymKind, int> CountUsed(IEnumerable<string> texts)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var text in texts)
            foreach (Match m in UsedPseudonymPattern().Matches(text)) used.Add(m.Value);
        var labels = Enum.GetValues<PseudonymKind>().ToDictionary(Label);
        return used.Select(u => u.StartsWith("S-1-5-21-", StringComparison.Ordinal) ? PseudonymKind.Sid : labels[u[..u.LastIndexOf('-')]])
            .GroupBy(k => k).ToDictionary(g => g.Key, g => g.Count());
    }

    [GeneratedRegex(@"(?<![\w-])(?:NUMERO-SERIE|SERIE-USB|GUID-POSTE|UTILISATEUR|COURRIEL|SERVEUR|DOMAINE|POSTE|IPV6|MAC|IP)-\d+(?![\w])|S-1-5-21-ANONYME-\d+", RegexOptions.CultureInvariant)]
    private static partial Regex UsedPseudonymPattern();

    /// <summary>Libellé du pseudonyme d'une catégorie.</summary>
    public static string Label(PseudonymKind kind) => kind switch
    {
        PseudonymKind.Computer => "POSTE",
        PseudonymKind.User => "UTILISATEUR",
        PseudonymKind.Domain => "DOMAINE",
        PseudonymKind.Serial => "NUMERO-SERIE",
        PseudonymKind.Guid => "GUID-POSTE",
        PseudonymKind.Mac => "MAC",
        PseudonymKind.IPv4 => "IP",
        PseudonymKind.IPv6 => "IPV6",
        PseudonymKind.Server => "SERVEUR",
        PseudonymKind.Email => "COURRIEL",
        PseudonymKind.Sid => "ANONYME",
        PseudonymKind.UsbSerial => "SERIE-USB",
        _ => "VALEUR",
    };

    /// <summary>Description d'une catégorie (README).</summary>
    public static string Describe(PseudonymKind kind) => kind switch
    {
        PseudonymKind.Computer => "nom(s) de l'ordinateur",
        PseudonymKind.User => "compte(s), nom(s) d'utilisateur ou dossier(s) de profil",
        PseudonymKind.Domain => "domaine(s) (Active Directory, suffixe DNS)",
        PseudonymKind.Serial => "numéro(s) de série (PC, carte mère)",
        PseudonymKind.Guid => "identifiant(s) unique(s) du poste (MachineGuid, UUID SMBIOS)",
        PseudonymKind.Mac => "adresse(s) MAC (cartes réseau, Bluetooth)",
        PseudonymKind.IPv4 => "adresse(s) IPv4",
        PseudonymKind.IPv6 => "adresse(s) IPv6",
        PseudonymKind.Server => "serveur(s) (console, WSUS, partages UNC, URL internes)",
        PseudonymKind.Email => "adresse(s) e-mail",
        PseudonymKind.Sid => "SID de domaine ou de poste (S-1-5-21-…)",
        PseudonymKind.UsbSerial => "numéro(s) de série de périphériques USB",
        _ => "valeur(s)",
    };

    // ------------------------------------------------------------------ valeurs connues

    private string Pseudonym(PseudonymKind kind, string normalized)
    {
        if (_pseudonyms.TryGetValue((kind, normalized), out var existing)) return existing;
        var n = _counters.GetValueOrDefault(kind) + 1;
        _counters[kind] = n;
        var value = kind == PseudonymKind.Sid ? $"S-1-5-21-{Label(kind)}-{n}" : $"{Label(kind)}-{n}";
        _pseudonyms[(kind, normalized)] = value;
        return value;
    }

    private void Register(string token, PseudonymKind kind, string pseudonym)
    {
        if (string.IsNullOrWhiteSpace(token) || _known.ContainsKey(token)) return;
        _known[token] = (kind, pseudonym);
        _knownRegex = null;
        // Variante échappée en JSON (« H\u00E9l\u00E8ne ») : fichier JSON illisible traité comme du texte.
        var escaped = JavaScriptEncoder.Default.Encode(token);
        if (escaped != token && !_known.ContainsKey(escaped)) _known[escaped] = (kind, pseudonym);
    }

    private string? AddKnown(PseudonymKind kind, string? value, int minLength = 3, string? pseudonym = null)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v) || v.Length < minLength || NonPersonalNames.Contains(v) || IsPseudonym(v)) return null;
        if (_known.TryGetValue(v, out var existing)) return existing.Pseudonym;
        pseudonym ??= Pseudonym(kind, v.ToUpperInvariant());
        Register(v, kind, pseudonym);
        return pseudonym;
    }

    private string? AddUser(string? value, string? pseudonym = null)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        // « PC\bob », « CORP\bob » : le compte seul (le domaine ou le poste sont des valeurs à part).
        var slash = v.LastIndexOf('\\');
        if (slash >= 0) v = v[(slash + 1)..];
        pseudonym = AddKnown(PseudonymKind.User, v, pseudonym: pseudonym);
        if (pseudonym is null) return null;
        // Nom complet « Pierre Dupont » : chaque mot aussi (« Pierre » seul, dans un message ou un nom de dossier).
        foreach (var word in v.Split([' ', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (word.Length >= 3 && word != v) AddKnown(PseudonymKind.User, word, pseudonym: pseudonym);
        return pseudonym;
    }

    private void AddDomain(string? value)
    {
        var v = value?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(v) || v.Length < 2 || NonPersonalNames.Contains(v)) return;
        if (_known.TryGetValue(v, out var k) && k.Kind == PseudonymKind.Computer) return; // compte local : domaine = poste
        if (AddKnown(PseudonymKind.Domain, v, minLength: 2) is null) return;
        if (v.Contains('.')) { _domains.Add(v); _domainHostRegex = null; }
    }

    private void AddGuid(string? value)
    {
        if (!Guid.TryParse(value?.Trim(), out var g) || g == Guid.Empty) return;
        var pseudonym = Pseudonym(PseudonymKind.Guid, g.ToString("N"));
        Register(g.ToString("D"), PseudonymKind.Guid, pseudonym);
        Register(g.ToString("N"), PseudonymKind.Guid, pseudonym);
        // Dossier d'un poste sur la clé portable : « PC-COMPTA_3f2a9c1b » (8 premiers caractères du MachineGuid).
        Register(g.ToString("N")[..8], PseudonymKind.Guid, pseudonym);
    }

    private string? AddMac(string? value)
    {
        var hex = new string((value ?? "").Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 12 || hex.All(c => c == '0') || hex.All(c => c == 'F')) return null;
        var pseudonym = Pseudonym(PseudonymKind.Mac, hex);
        Register(hex, PseudonymKind.Mac, pseudonym);
        Register(string.Join("-", hex.Chunk(2).Select(c => new string(c))), PseudonymKind.Mac, pseudonym);
        Register(string.Join(":", hex.Chunk(2).Select(c => new string(c))), PseudonymKind.Mac, pseudonym);
        return pseudonym;
    }

    private string? AddIp(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        var percent = v.IndexOf('%');
        if (percent > 0) v = v[..percent]; // fe80::1%12 : la zone n'identifie rien
        if (!System.Net.IPAddress.TryParse(v, out var ip) || System.Net.IPAddress.IsLoopback(ip) ||
            ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any) || ip.Equals(System.Net.IPAddress.None)) return null;
        var kind = ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? PseudonymKind.IPv6 : PseudonymKind.IPv4;
        var pseudonym = Pseudonym(kind, ip.ToString().ToLowerInvariant());
        Register(ip.ToString(), kind, pseudonym);
        if (!string.Equals(v, ip.ToString(), StringComparison.OrdinalIgnoreCase)) Register(v, kind, pseudonym);
        return pseudonym;
    }

    private string? AddServer(string? value)
    {
        var v = value?.Trim().Trim('\\', '/').ToLowerInvariant();
        if (string.IsNullOrEmpty(v)) return null;
        if (Uri.TryCreate(value!.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)) v = uri.Host.ToLowerInvariant();
        if (System.Net.IPAddress.TryParse(v.Trim('[', ']'), out _)) return AddIp(v.Trim('[', ']'));
        if (IsPublicHost(v) || v.Length < 2) return null;
        if (_known.TryGetValue(v, out var existing)) return existing.Pseudonym;
        return AddKnown(PseudonymKind.Server, v, minLength: 2);
    }

    /// <summary>Pseudonyme déjà attribué (texte anonymisé deux fois, valeur en double) : jamais remplacé de nouveau.</summary>
    private static bool IsPseudonym(string value) => PseudonymPattern().IsMatch(value);

    [GeneratedRegex(@"^(?:POSTE|UTILISATEUR|DOMAINE|NUMERO-SERIE|GUID-POSTE|MAC|IP|IPV6|SERVEUR|COURRIEL|SERIE-USB)-\d+$|^S-1-5-21-ANONYME-\d+", RegexOptions.IgnoreCase)]
    private static partial Regex PseudonymPattern();

    internal static bool IsPublicHost(string host)
    {
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        return Infrastructure.OfficialHosts.Matches(host, Infrastructure.OfficialHosts.Download.Concat(Infrastructure.OfficialHosts.MetadataOnly)) ||
               PublicHostSuffixes.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ passes

    /// <summary>Première passe : relève les valeurs reconnues par motif (remplacées ensuite dans tous les fichiers).</summary>
    public void Discover(string text) => Transform(text);

    /// <summary>Anonymise un texte (journal, sortie de commande...).</summary>
    public string Apply(string text) => Transform(text);

    /// <summary>Première passe sur un document JSON (valeurs et noms de propriétés).</summary>
    public void DiscoverJson(string json) => TransformJson(json);

    /// <summary>
    /// Anonymise un document JSON chaîne par chaîne (sans souci d'échappement), réécrit lisible (accents, « &amp; ») ;
    /// un texte qui n'est pas du JSON valide est traité comme du texte.
    /// </summary>
    public string ApplyJson(string json) => TransformJson(json);

    private static readonly JsonSerializerOptions JsonOut = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions JsonIn = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 256 };

    private string TransformJson(string json)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(json, documentOptions: JsonIn);
        }
        catch (JsonException)
        {
            return Transform(json);
        }
        if (node is null) return json;
        var result = TransformNode(node);
        return result?.ToJsonString(JsonOut) ?? "null";
    }

    private JsonNode? TransformNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
            {
                var copy = new JsonObject();
                foreach (var (key, value) in obj.ToList())
                {
                    var newKey = Transform(key);
                    var i = 2;
                    var unique = newKey;
                    while (copy.ContainsKey(unique)) unique = $"{newKey} ({i++})";
                    // « "version": "10.1.1.38" » : un numéro de version, pas une adresse.
                    var wasVersion = _versionValue;
                    _versionValue = key.Contains("version", StringComparison.OrdinalIgnoreCase);
                    try { copy[unique] = TransformNode(value?.DeepClone()); }
                    finally { _versionValue = wasVersion; }
                }
                return copy;
            }
            case JsonArray array:
            {
                var copy = new JsonArray();
                foreach (var item in array) copy.Add(TransformNode(item?.DeepClone()));
                return copy;
            }
            case JsonValue value when value.GetValueKind() == JsonValueKind.String:
                return JsonValue.Create(Transform(value.GetValue<string>()));
            default:
                return node;
        }
    }

    private string Transform(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        text = EmailPattern().Replace(text, m => FromPattern(PseudonymKind.Email, m.Value.ToLowerInvariant(), m.Value));
        text = UrlPattern().Replace(text, ReplaceUrlHost);
        text = UncPattern().Replace(text, ReplaceUncHost);
        text = ReplaceDomainHosts(text);
        text = InternalHostPattern().Replace(text, m => KnownOrNew(PseudonymKind.Server, m.Value));
        text = ReplaceKnown(text);
        text = ProfilePathPattern().Replace(text, ReplaceProfile);
        text = SidPattern().Replace(text, m => FromPattern(PseudonymKind.Sid, m.Value, m.Value));
        text = BluetoothIdPattern().Replace(text, m => Hex12Pattern().Replace(m.Value, h => AddOrGetMac(h.Value) ?? h.Value));
        text = MacPattern().Replace(text, m => AddOrGetMac(m.Value) ?? m.Value);
        text = Ipv6Pattern().Replace(text, ReplaceIpv6);
        text = ReplaceIpv4(text);
        text = UsbSerialPattern().Replace(text, m => m.Groups["prefix"].Value + FromPattern(PseudonymKind.UsbSerial, m.Groups["serial"].Value.ToUpperInvariant(), m.Groups["serial"].Value));
        text = UsbStorSerialPattern().Replace(text, m => m.Groups["prefix"].Value + FromPattern(PseudonymKind.UsbSerial, m.Groups["serial"].Value.ToUpperInvariant(), m.Groups["serial"].Value));
        return text;
    }

    /// <summary>
    /// Valeur trouvée par motif : pseudonyme attribué une fois, et valeur retenue pour être remplacée partout (même là où
    /// aucun motif ne la reconnaît, y compris dans les fichiers relus à la seconde passe).
    /// </summary>
    private string FromPattern(PseudonymKind kind, string normalized, string original)
    {
        if (IsPseudonym(original)) return original;
        if (_known.TryGetValue(original, out var known)) return known.Pseudonym;
        var pseudonym = Pseudonym(kind, normalized);
        Register(original, kind, pseudonym);
        return pseudonym;
    }

    private string KnownOrNew(PseudonymKind kind, string value)
    {
        if (IsPseudonym(value)) return value;
        if (_known.TryGetValue(value, out var known)) return known.Pseudonym;
        // Nom complet de ce poste (« PC-COMPTA.corp.local ») : remplacé morceau par morceau (POSTE-1.DOMAINE-1).
        var firstLabel = value.Split('.')[0];
        if (_known.TryGetValue(firstLabel, out var label) && label.Kind == PseudonymKind.Computer) return value;
        return FromPattern(kind, value.ToLowerInvariant(), value);
    }

    private string ReplaceUrlHost(Match m)
    {
        var host = m.Groups["host"].Value;
        var bare = host.Trim('[', ']');
        if (host.Length == 0 || IsPseudonym(host)) return m.Value;
        string replacement;
        if (System.Net.IPAddress.TryParse(bare, out var ip))
        {
            if (System.Net.IPAddress.IsLoopback(ip)) return m.Value;
            replacement = AddOrGetIp(bare) ?? bare;
            if (host.StartsWith('[')) replacement = $"[{replacement}]";
        }
        else if (IsPublicHost(host)) return m.Value;
        else replacement = KnownOrNew(PseudonymKind.Server, host);
        return m.Groups["scheme"].Value + replacement;
    }

    private string ReplaceUncHost(Match m)
    {
        var host = m.Groups["host"].Value;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" ||
            host.Equals("tsclient", StringComparison.OrdinalIgnoreCase) || IsPseudonym(host))
            return m.Value;
        var replacement = System.Net.IPAddress.TryParse(host, out _) ? AddOrGetIp(host) ?? host : KnownOrNew(PseudonymKind.Server, host);
        return m.Groups["lead"].Value + replacement;
    }

    /// <summary>Machines des domaines connus (« srv01.corp.contoso.com ») : remplacées en entier.</summary>
    private string ReplaceDomainHosts(string text)
    {
        if (_domains.Count == 0) return text;
        _domainHostRegex ??= new Regex(
            @"(?<![\w.-])[A-Za-z0-9][A-Za-z0-9-]*(?:\.[A-Za-z0-9-]+)*\.(?:" + string.Join("|", _domains.OrderByDescending(d => d.Length).Select(Regex.Escape)) + @")(?![\w-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return _domainHostRegex.Replace(text, m => KnownOrNew(PseudonymKind.Server, m.Value));
    }

    private string ReplaceKnown(string text)
    {
        if (_known.Count == 0) return text;
        _knownRegex ??= new Regex(
            @"(?<![A-Za-z0-9\u00C0-\u024F])(?:" + string.Join("|", _known.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape)) + @")(?![A-Za-z0-9\u00C0-\u024F])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return _knownRegex.Replace(text, m =>
        {
            var (kind, pseudonym) = _known[m.Value];
            // Adresse IP connue au milieu d'un nombre plus long (« 1.10.0.0.5 ») : laissée telle quelle.
            if (kind == PseudonymKind.IPv4 &&
                ((m.Index > 1 && text[m.Index - 1] == '.' && char.IsDigit(text[m.Index - 2])) ||
                 (m.Index + m.Length + 1 < text.Length && text[m.Index + m.Length] == '.' && char.IsDigit(text[m.Index + m.Length + 1]))))
                return m.Value;
            return pseudonym;
        });
    }

    private string ReplaceProfile(Match m)
    {
        var name = m.Groups["name"].Value;
        if (NonPersonalNames.Contains(name) || IsPseudonym(name) || name.StartsWith('%') || name.StartsWith('<')) return m.Value;
        // Nom court (« jo ») : remplacé dans le chemin seulement, jamais partout (il apparaîtrait dans des mots ordinaires).
        return m.Groups["root"].Value + (AddKnown(PseudonymKind.User, name) ?? Pseudonym(PseudonymKind.User, name.ToUpperInvariant()));
    }

    private string? AddOrGetMac(string value)
    {
        var hex = new string(value.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        return _known.TryGetValue(hex, out var known) ? known.Pseudonym : AddMac(value);
    }

    private string? AddOrGetIp(string value) => _known.TryGetValue(value, out var known) ? known.Pseudonym : AddIp(value);

    private string ReplaceIpv6(Match m)
    {
        var value = m.Value;
        var bare = value.Split('%')[0];
        if (!System.Net.IPAddress.TryParse(bare, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return value;
        if (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.IPv6Any)) return value;
        return AddOrGetIp(bare) is { } p ? p + value[bare.Length..] : value;
    }

    /// <summary>
    /// IPv4 : les numéros de version des pilotes ont souvent la même forme (« 22.200.0.6 »). Remplacées : les adresses
    /// connues (cartes réseau, passerelle, DNS, console) et celles déjà relevées ailleurs dans l'archive, toute adresse
    /// privée (10/8, 172.16/12, 192.168/16, 169.254/16, 100.64/10) et toute autre adresse citée comme une adresse (URL,
    /// chemin UNC, « :port », « /masque », après « IP », « adresse », « serveur », « hôte », « passerelle », « DNS »...).
    /// Conservées : 0.0.0.0, 127.x, 255.x et multicast, et une valeur précédée d'un contexte de version (« version »,
    /// « v », « DriverVer », date du pilote « 06/21/2006 »).
    /// </summary>
    private string ReplaceIpv4(string text)
    {
        var matches = Ipv4Pattern().Matches(text);
        if (matches.Count == 0) return text;
        var sb = new StringBuilder(text.Length);
        var last = 0;
        foreach (Match m in matches)
        {
            sb.Append(text, last, m.Index - last);
            sb.Append(Ipv4Replacement(text, m));
            last = m.Index + m.Length;
        }
        sb.Append(text, last, text.Length - last);
        return sb.ToString();
    }

    private string Ipv4Replacement(string text, Match m)
    {
        var value = m.Value;
        if (!System.Net.IPAddress.TryParse(value, out var ip)) return value;
        var b = ip.GetAddressBytes();
        if (b[0] is 0 or 127 or 255 || b[0] >= 224) return value;
        if (_known.TryGetValue(value, out var known)) return known.Pseudonym;
        var before = text[Math.Max(0, m.Index - 40)..m.Index];
        if (_versionValue || VersionContextPattern().IsMatch(before)) return value;
        var end = m.Index + m.Length;
        var after = text[end..Math.Min(text.Length, end + 6)];
        var isPrivate = b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) ||
                        (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
        if (!isPrivate && !AddressContextPattern().IsMatch(before) && !AddressSuffixPattern().IsMatch(after)) return value;
        return AddIp(value) ?? value;
    }

    // ------------------------------------------------------------------ motifs

    [GeneratedRegex(@"(?<![\w.+%-])[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}(?![\w-])", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    /// <summary>« https://hôte » (l'éventuel « utilisateur:mot-de-passe@ » est retiré avant, par <see cref="SecretRedactor"/>).</summary>
    [GeneratedRegex(@"(?<scheme>\b[a-zA-Z][a-zA-Z0-9+.-]{1,15}://(?:[^/\s@""'<>]+@)?)(?<host>\[[0-9A-Fa-f:.]+\]|[^/\s:""'<>\\?#\[\]]+)", RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    /// <summary>« \\serveur\partage » (et sa forme échappée « \\\\serveur\\partage » d'un JSON lu comme du texte).</summary>
    [GeneratedRegex(@"(?<=^|[\s""'(=,;\[<>|*])(?<lead>\\\\(?:\\\\)?)(?<host>[A-Za-z0-9_][A-Za-z0-9_.$-]*)(?=\\|/|\s|""|'|\)|,|;|$)", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex UncPattern();

    [GeneratedRegex(@"(?<![\w.-])[A-Za-z0-9][A-Za-z0-9-]*(?:\.[A-Za-z0-9-]+)*\.(?:local|lan|corp|intra|intranet|internal|home|localdomain|priv|private)(?![\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InternalHostPattern();

    /// <summary>Dossier de profil : « C:\Users\nom\ », « C:\Utilisateurs\Prénom Nom\ » (une espace permise si un « \ » suit).</summary>
    [GeneratedRegex(@"(?<root>[A-Za-z]:(?:\\{1,2}|/)(?:Users|Utilisateurs|Documents and Settings)(?:\\{1,2}|/))(?<name>[^\\/:*?""<>|\r\n\s]+(?: [^\\/:*?""<>|\r\n\s]+)?(?=\\|/)|[^\\/:*?""<>|\r\n\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProfilePathPattern();

    /// <summary>Partie « domaine ou poste » d'un SID de compte (le RID qui suit, 500, 1001..., est conservé).</summary>
    [GeneratedRegex(@"S-1-5-21-\d+-\d+-\d+(?=-\d|\b)", RegexOptions.CultureInvariant)]
    private static partial Regex SidPattern();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:-])[0-9A-Fa-f]{2}([:-])(?:[0-9A-Fa-f]{2}\1){4}[0-9A-Fa-f]{2}(?![0-9A-Fa-f:-])", RegexOptions.CultureInvariant)]
    private static partial Regex MacPattern();

    /// <summary>Identifiant d'instance Bluetooth (adresse de l'appareil appairé en 12 chiffres hexadécimaux).</summary>
    [GeneratedRegex(@"\bBTH(?:ENUM|LE|LEDEVICE|HFENUM|HIDENUM)?\\{1,2}[^\s""',;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BluetoothIdPattern();

    /// <summary>12 chiffres hexadécimaux isolés (jamais le dernier groupe d'un GUID, « …-00805f9b34fb} »).</summary>
    [GeneratedRegex(@"(?<![0-9A-Fa-f-])[0-9A-Fa-f]{12}(?![0-9A-Fa-f}])", RegexOptions.CultureInvariant)]
    private static partial Regex Hex12Pattern();

    [GeneratedRegex(@"(?<![\w:.])(?:(?:[0-9A-Fa-f]{1,4}:){7}[0-9A-Fa-f]{1,4}|(?:[0-9A-Fa-f]{1,4}:){1,7}:(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6})?|::(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4}){0,6}))(?:%\w+)?(?![\w:])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6Pattern();

    [GeneratedRegex(@"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?!\w|\.\d)", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Pattern();

    [GeneratedRegex(@"(?:\bversion\b|\bver\b|DriverVer|\bv)[\s""'=:,]{0,4}$|\d{1,2}/\d{1,2}/\d{4}[\s,]{1,3}$|""[A-Za-z]*version""\s*:\s*""$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionContextPattern();

    [GeneratedRegex(@"(?:\b(?:ip|ipv4|adresse|address|addr|host|hôte|hote|serveur|server|passerelle|gateway|dns|dhcp|proxy|console|imprimante|printer|peer|remote|client)\b[^\r\n]{0,12}|://|\\\\|@)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AddressContextPattern();

    [GeneratedRegex(@"^(?::\d{1,5}\b|/\d{1,2}\b)", RegexOptions.CultureInvariant)]
    private static partial Regex AddressSuffixPattern();

    /// <summary>« USB\VID_xxxx&amp;PID_xxxx\&lt;numéro de série&gt; » (un identifiant généré par Windows contient des « &amp; »).</summary>
    [GeneratedRegex(@"(?<prefix>\bUSB\\{1,2}VID_[0-9A-Fa-f]{4}(?:&|\\u0026)PID_[0-9A-Fa-f]{4}(?:(?:&|\\u0026)MI_[0-9A-Fa-f]{2})?\\{1,2})(?<serial>[A-Za-z0-9_.-]{4,})(?![\w&]|\\u0026)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsbSerialPattern();

    /// <summary>« USBSTOR\Disk&amp;Ven_..&amp;Prod_..\&lt;numéro de série&gt;&amp;0 ».</summary>
    [GeneratedRegex(@"(?<prefix>\bUSBSTOR\\{1,2}[^\\\s""]+\\{1,2})(?<serial>[A-Za-z0-9_.-]{4,})(?=(?:&|\\u0026)\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UsbStorSerialPattern();
}
