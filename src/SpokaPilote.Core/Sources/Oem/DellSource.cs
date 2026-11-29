using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using SpokaPilote.Core.Firmware;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Models;

namespace SpokaPilote.Core.Sources.Oem;

/// <summary>
/// Catalogues officiels Dell (ceux de Dell Command | Update) : d'abord le catalogue du MODÈLE désigné par l'index signé
/// CatalogIndexPC.cab (<see cref="DellModelCatalogs"/>), à défaut l'ancien catalogue général CatalogPC.cab, que Dell ne
/// régénère plus depuis juin 2026 (repli journalisé). Filtré par l'identifiant système (SKU) de la machine ; paquets DUP
/// signés Dell, contrôle SHA-256 (catalogue du modèle) ou MD5 (CatalogPC).
/// </summary>
public sealed class DellSource : IDriverSource
{
    private readonly DellModelCatalogs _catalogs;

    public DellSource() : this(new DellModelCatalogs()) { }

    /// <summary>Tests : téléchargements, signature et extraction imposés.</summary>
    internal DellSource(DellModelCatalogs catalogs) => _catalogs = catalogs;

    public string Name => "Dell";
    public DriverSourceKind Kind => DriverSourceKind.Dell;

    public bool IsEnabled(ScanContext context) =>
        context.Settings.UseOemCatalogs && context.System.Vendor == OemVendor.Dell && !string.IsNullOrWhiteSpace(context.System.SystemSku);

    public async Task<IReadOnlyList<DriverCandidate>> FindAsync(ScanContext context, CancellationToken ct)
    {
        var sku = context.System.SystemSku!.Trim();
        context.Report(Name, "Téléchargement de l'index des catalogues Dell...");
        DellModelCatalogFile? model = null;
        string? failure = null;
        try
        {
            model = await _catalogs.GetAsync(sku, context.Settings, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or XmlException or SecurityException
                                       or UnauthorizedAccessException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            failure = ex.Message;
            Log.Warn($"Catalogue Dell du système {sku} indisponible : {ex.Message}");
        }
        if (model is not null)
        {
            context.Report(Name, $"Analyse du catalogue Dell du système {sku} (version {model.Entry.Version})...");
            return await Task.Run(() => Parse(model.XmlPath, context), ct).ConfigureAwait(false);
        }

        // Repli : ancien catalogue général, figé depuis juin 2026 (pilotes et BIOS possiblement anciens).
        Log.Warn($"Dell : repli sur l'ancien catalogue général CatalogPC.cab pour le système {sku} " +
                 $"({failure ?? "modèle absent de l'index CatalogIndexPC.cab"}) ; Dell ne le met plus à jour depuis juin 2026 : " +
                 "pilotes et BIOS proposés possiblement anciens.");
        if (failure is not null)
            context.Warnings.TryAdd(Name, $"Catalogue Dell du modèle indisponible ({failure}) : ancien catalogue général CatalogPC.cab utilisé (figé depuis juin 2026).");
        context.Report(Name, "Téléchargement de l'ancien catalogue général Dell...");
        var cab = await _catalogs.GetCachedFile(DellCatalogIndex.LegacyCatalogUrl, "dell-CatalogPC.cab", TimeSpan.FromHours(24), ct).ConfigureAwait(false);
        var xmlPath = await _catalogs.Extract(cab, "dell-CatalogPC", ct).ConfigureAwait(false);
        context.Report(Name, $"Analyse du catalogue Dell pour le système {sku}...");
        return await Task.Run(() => Parse(xmlPath, context), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Lecture d'un catalogue Dell : CatalogPC (schéma 2.0, sans espace de noms, hashMD5, PCIInfo) ou catalogue d'un
    /// modèle (schéma 3.0, espace de noms « openmanage/cm/dm », empreintes &lt;Cryptography&gt;, périphériques
    /// &lt;SupportedDCHDevices&gt; avec la version d'INF de chacun, BIOS sans liste de systèmes d'exploitation).
    /// </summary>
    internal static List<DriverCandidate> Parse(string xmlPath, ScanContext context)
    {
        var sku = context.System.SystemSku!.Trim();
        var wantWin11 = context.System.IsWindows11;
        var wantArch = context.System.Architecture == "arm64" ? "arm64" : "x64";
        var includeFirmware = context.Settings.IncludeBiosAndFirmware;

        var latest = new Dictionary<string, (XElement El, DateTime Date)>(StringComparer.OrdinalIgnoreCase);
        using var reader = XmlReader.Create(xmlPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true });
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "SoftwareComponent")
            {
                reader.Read();
                continue;
            }
            if (XNode.ReadFrom(reader) is not XElement el) continue;
            WithoutNamespace(el);

            var type = el.Element("ComponentType")?.Attribute("value")?.Value;
            var isFirmware = type is "BIOS" or "FRMW";
            if (type != "DRVR" && !isFirmware) continue;

            var forThisModel = el.Element("SupportedSystems")?.Descendants("Model")
                .Any(m => string.Equals(m.Attribute("systemID")?.Value, sku, StringComparison.OrdinalIgnoreCase)) ?? false;
            if (!forThisModel) continue;

            // État du BIOS et firmwares d'accessoires : toujours évalués (information), même sans --include-firmware.
            if (type == "BIOS") context.BiosEntries.Add(BiosEntry(el));
            else if (type == "FRMW") RecordAccessory(el, context);
            if (isFirmware && !includeFirmware) continue;

            var oses = el.Element("SupportedOperatingSystems")?.Elements("OperatingSystem").ToList() ?? new();
            // BIOS / firmware du catalogue d'un modèle : sans liste de systèmes d'exploitation (indépendant de Windows).
            var osOk = (isFirmware && oses.Count == 0) || oses.Any(os =>
                string.Equals(os.Attribute("osArch")?.Value, wantArch, StringComparison.OrdinalIgnoreCase) &&
                (os.Element("Display")?.Value ?? "").Contains(wantWin11 ? "Windows 11" : "Windows 10", StringComparison.OrdinalIgnoreCase));
            if (!osOk) continue;

            var name = el.Element("Name")?.Element("Display")?.Value ?? "";
            var key = (name.Split(',')[0] + "|" + el.Element("Category")?.Attribute("value")?.Value).Trim();
            var date = ParseDate(el.Attribute("dateTime")?.Value) ?? DateTime.MinValue;
            if (!latest.TryGetValue(key, out var existing) || date > existing.Date) latest[key] = (el, date);
        }

        var results = new List<DriverCandidate>();
        var skippedFirmware = 0;
        foreach (var (el, date) in latest.Values)
        {
            var type = el.Element("ComponentType")?.Attribute("value")?.Value;
            var version = el.Attribute("vendorVersion")?.Value;
            var dellVersion = el.Attribute("dellVersion")?.Value;
            var path = el.Attribute("path")?.Value ?? "";
            var name = (el.Element("Name")?.Element("Display")?.Value ?? path).Split(',')[0].Trim();

            var candidate = new DriverCandidate
            {
                Id = CandidateId(el),
                Source = DriverSourceKind.Dell,
                PackageKind = DriverPackageKind.VendorInstaller,
                Title = name,
                Manufacturer = "Dell",
                Category = el.Element("Category")?.Element("Display")?.Value,
                Version = string.IsNullOrEmpty(dellVersion) ? version : $"{version} ({dellVersion})",
                Date = date == DateTime.MinValue ? null : date,
                SizeBytes = long.TryParse(el.Attribute("size")?.Value, out var size) ? size : null,
                DownloadUrl = $"https://downloads.dell.com/{path.TrimStart('/')}",
                Sha256 = Hash(el, "SHA256", 64),
                Md5 = el.Attribute("hashMD5")?.Value ?? Hash(el, "MD5", 32),
                SilentCommand = "\"%FILE%\" /s /l=\"%PACKAGEPATH%\\dup.log\"",
                SuccessExitCodes = new[] { 0, 2, 6 },
                RebootExitCodes = new[] { 2, 6 },
                NotApplicableExitCodes = new[] { 3, 5 },
                RebootRequired = string.Equals(el.Attribute("rebootRequired")?.Value, "true", StringComparison.OrdinalIgnoreCase),
                SourceItemId = el.Attribute("releaseID")?.Value,
                InfoUrl = $"https://www.dell.com/support/home/drivers/driversdetails?driverid={el.Attribute("releaseID")?.Value}",
                Kind = type is "BIOS" or "FRMW" ? CandidateKind.Firmware : CandidateKind.Update,
            };
            // Le DUP est lancé tel quel : un fichier que l'installation refuserait toujours (.msi, .zip...) est écarté ici.
            if (VendorCommand.Validate(candidate.SilentCommand, Path.GetFileName(path)) is { } problem)
            {
                Log.Warn($"Paquet Dell écarté ({path}) : commande refusée ({problem}).");
                continue;
            }

            var targets = DeviceTargets(el);
            if (targets.Count > 0)
            {
                // Version d'INF propre à chaque périphérique quand le catalogue la donne (SupportedDCHDevices), sinon
                // version du paquet.
                var matches = targets
                    .SelectMany(t => OemHelpers.MatchDevices(context.Devices, t.Id).Select(m => (m.Device, m.Rank, Version: t.Version ?? version)))
                    .ToList();
                if (matches.Count == 0) continue; // composant destiné à une autre variante matérielle du modèle
                if (!matches.Any(m => OemHelpers.IsNewerForAny(m.Version, [m.Device]))) continue;
                OemHelpers.Attach(candidate, matches.Select(m => (m.Device, m.Rank)));
            }
            else if (candidate.Kind != CandidateKind.Firmware)
            {
                // Pas d'identification matérielle dans le catalogue : proposé mais non coché par défaut.
                candidate.Kind = CandidateKind.Optional;
            }
            else if (type == "FRMW")
            {
                // Firmware de SSD ou de station d'accueil sans identifiant matériel (le catalogue d'un modèle en liste
                // des dizaines, pour toutes les variantes) : présence du matériel invérifiable, non proposé.
                skippedFirmware++;
                continue;
            }
            else if (candidate.Kind == CandidateKind.Firmware && type == "BIOS" &&
                     string.Equals(version, context.System.BiosVersion, StringComparison.OrdinalIgnoreCase))
            {
                continue; // BIOS déjà à jour
            }

            results.Add(candidate);
        }
        // BIOS déjà à jour (comparaison fiable) : candidat retiré ; état publié dans le rapport.
        BiosEvaluator.Finish(context, OemVendor.Dell, results);
        Log.Info($"Catalogue Dell : {results.Count} paquet(s) pour le système {sku}" +
                 (skippedFirmware > 0 ? $" ; {skippedFirmware} firmware(s) sans identifiant matériel non proposé(s) (SSD, stations d'accueil)." : "."));
        return results;
    }

    internal static string CandidateId(XElement el) => $"dell:{el.Attribute("releaseID")?.Value ?? el.Attribute("path")?.Value ?? ""}";

    private static string DetailsUrl(XElement el) =>
        el.Element("ImportantInfo")?.Attribute("URL")?.Value is { Length: > 0 } info
            ? TrustPolicy.NormalizeUrl(info).ToString()
            : $"https://www.dell.com/support/home/drivers/driversdetails?driverid={el.Attribute("releaseID")?.Value}";

    /// <summary>Criticité Dell : &lt;Criticality value="n"&gt;&lt;Display&gt;Urgent-Dell highly recommends...&lt;/Display&gt;.</summary>
    private static (VendorImportance Importance, string? Label) Criticality(XElement el)
    {
        var text = el.Element("Criticality")?.Element("Display")?.Value?.Trim();
        if (string.IsNullOrEmpty(text)) return (VendorImportance.Unknown, null);
        var label = text.Split('-', 2)[0].Trim();
        return (BiosEvaluator.ImportanceFromText(label), label);
    }

    private static BiosCatalogEntry BiosEntry(XElement el)
    {
        var (importance, label) = Criticality(el);
        var path = el.Attribute("path")?.Value ?? "";
        return new BiosCatalogEntry
        {
            Title = (el.Element("Name")?.Element("Display")?.Value ?? path).Split(',')[0].Trim(),
            Version = el.Attribute("vendorVersion")?.Value?.Trim(),
            Date = ParseDate(el.Attribute("dateTime")?.Value),
            Importance = importance,
            ImportanceLabel = label,
            DownloadUrl = $"https://downloads.dell.com/{path.TrimStart('/')}",
            InfoUrl = DetailsUrl(el),
            CandidateId = CandidateId(el),
        };
    }

    /// <summary>Firmware de station d'accueil (catégorie « Docks/Stands ») ou Thunderbolt : listé si le matériel est présent.</summary>
    private static void RecordAccessory(XElement el, ScanContext context)
    {
        var name = (el.Element("Name")?.Element("Display")?.Value ?? "").Split(',')[0].Trim();
        var kind = BiosEvaluator.AccessoryKind(name, el.Element("Category")?.Element("Display")?.Value);
        if (kind is null) return;
        var ids = DeviceTargets(el).Select(t => t.Id).ToList();
        var (importance, label) = Criticality(el);
        var path = el.Attribute("path")?.Value ?? "";
        BiosEvaluator.AddComponent(context, kind, name, el.Attribute("vendorVersion")?.Value, ParseDate(el.Attribute("dateTime")?.Value),
            importance, label, $"https://downloads.dell.com/{path.TrimStart('/')}", DetailsUrl(el), ids);
    }

    /// <summary>
    /// Identifiants matériels visés : PCIInfo de &lt;SupportedDevices&gt; (CatalogPC) et, dans le catalogue d'un modèle,
    /// PCIInfo et identifiants &lt;Generic&gt; (USB, ACPI, HDAUDIO...) de &lt;SupportedDCHDevices&gt;, avec la version d'INF
    /// annoncée pour chaque périphérique (attribut version). Un identifiant n'apparaît qu'une fois.
    /// </summary>
    internal static List<(string Id, string? Version)> DeviceTargets(XElement el)
    {
        var targets = new List<(string Id, string? Version)>();
        void Add(XElement device, string? version)
        {
            foreach (var p in device.Descendants("PCIInfo"))
            {
                var ven = p.Attribute("vendorID")?.Value?.Trim();
                var dev = p.Attribute("deviceID")?.Value?.Trim();
                if (!string.IsNullOrEmpty(ven) && !string.IsNullOrEmpty(dev)) targets.Add(($"PCI\\VEN_{ven}&DEV_{dev}", version));
            }
            foreach (var g in device.Descendants("Generic"))
                if (g.Value.Trim() is { Length: >= 4 } id) targets.Add((id, version));
        }
        if (el.Element("SupportedDevices") is { } legacy) Add(legacy, null);
        foreach (var device in el.Element("SupportedDCHDevices")?.Elements("Device") ?? [])
            Add(device, device.Attribute("version")?.Value?.Trim() is { Length: > 0 } v ? v : null);
        return targets
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => (g.Key, g.Select(t => t.Version).FirstOrDefault(v => v is not null)))
            .ToList();
    }

    /// <summary>Empreinte &lt;Cryptography&gt;&lt;Hash algorithm="..."&gt; (catalogue d'un modèle), si bien formée.</summary>
    private static string? Hash(XElement el, string algorithm, int length) =>
        el.Element("Cryptography")?.Elements("Hash")
            .FirstOrDefault(h => string.Equals(h.Attribute("algorithm")?.Value, algorithm, StringComparison.OrdinalIgnoreCase))?.Value.Trim() is { } h &&
        h.Length == length && h.All(Uri.IsHexDigit)
            ? h
            : null;

    /// <summary>Catalogue d'un modèle : espace de noms par défaut retiré, pour lire les deux formats de la même façon.</summary>
    private static void WithoutNamespace(XElement el)
    {
        if (el.Name.Namespace == XNamespace.None) return;
        foreach (var e in el.DescendantsAndSelf()) e.Name = e.Name.LocalName;
        foreach (var a in el.DescendantsAndSelf().Attributes().Where(a => a.IsNamespaceDeclaration).ToList()) a.Remove();
    }

    private static DateTime? ParseDate(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var d) ? d : null;
}
