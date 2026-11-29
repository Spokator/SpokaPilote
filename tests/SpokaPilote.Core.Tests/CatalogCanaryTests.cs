using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Models;
using SpokaPilote.Core.Repository;
using SpokaPilote.Core.Sources;
using SpokaPilote.Core.Sources.Gpu;
using SpokaPilote.Core.Sources.Oem;
using Xunit.Abstractions;

namespace SpokaPilote.Core.Tests;

/// <summary>
/// Veille des catalogues constructeurs (workflow hebdomadaire .github/workflows/catalogues.yml) : un petit échantillon
/// RÉEL est téléchargé chez chaque éditeur (Dell, HP, Lenovo, Microsoft Update Catalog, NVIDIA, Microsoft Surface), puis
/// lu par les analyseurs du moteur. Si un éditeur change son format, ses URL, son certificat ou ses lignes de commande,
/// SpokaPilote ne trouverait plus rien SANS ERREUR VISIBLE : ces tests le détectent.
/// <para>
/// Activés seulement si SPOKAPILOTE_CANARY désigne un dossier (créé au besoin) ; ignorés sinon (intégration continue,
/// tests locaux). Les fichiers déjà présents dans le dossier sont réutilisés (relance sans nouveau téléchargement).
/// Respect des éditeurs : une vingtaine de requêtes au total, l'une après l'autre (au moins 1 s d'écart), avec le
/// client HTTP et le User-Agent du moteur.
/// </para>
/// Le nom de chaque test commence par l'éditeur concerné (Dell_, HP_, Lenovo_, MicrosoftCatalog_, Nvidia_, Surface_) :
/// scripts\catalog-canary.ps1 regroupe les échecs par éditeur pour ouvrir un ticket.
/// </summary>
public sealed class CatalogCanaryTests(CatalogCanaryTests.Samples samples, ITestOutputHelper output) : IClassFixture<CatalogCanaryTests.Samples>
{
    public const string FolderVariable = "SPOKAPILOTE_CANARY";
    private static readonly string? Folder = Environment.GetEnvironmentVariable(FolderVariable);

    public sealed class CanaryFactAttribute : FactAttribute
    {
        public CanaryFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Folder)) Skip = $"{FolderVariable} non défini (veille des catalogues constructeurs, réseau requis).";
        }
    }

    // Échantillons choisis pour leur stabilité : modèles professionnels répandus, encore suivis par leur constructeur.
    private const string HpPlatform = "8723";                // HP EliteBook 840 G9
    private static readonly string[] LenovoMtms = ["20XW", "21CB"]; // ThinkPad X1 Carbon Gen 9, ThinkPad T14 Gen 3
    private const int LenovoDescriptors = 6;
    private const string CatalogQuery = "PCI\\VEN_8086&DEV_2725";     // Intel Wi-Fi 6E AX210
    private const string NvidiaDevice = "2882";                     // GeForce RTX 4060
    private static readonly int[] SurfacePages = [104680, 106120];  // Surface Pro 9 (Intel), Surface Laptop 7 (Snapdragon)

    // Organisation (O=) EXACTE relevée sur les certificats réels : un changement de certificat doit être vu, même si la
    // normalisation de TrustPolicy l'accepterait encore.
    private const string DellOrganization = "Dell Technologies Inc.";
    private const string HpOrganization = "HP Inc.";

    /// <summary>Un catalogue que l'éditeur ne régénère plus depuis si longtemps a probablement changé d'adresse.</summary>
    private static readonly TimeSpan MaxCatalogAge = TimeSpan.FromDays(120);

    // ------------------------------------------------------------------ Dell

    /// <summary>Modèles répandus que l'index doit lister : Latitude 7440, Latitude 5440, Latitude 5430, Precision 3581, Latitude 7455 (ARM64).</summary>
    private static readonly string[] DellSystems = ["0C0C", "0C00", "0B05", "0C07", "0C85"];
    /// <summary>Catalogues de modèles téléchargés : un x64 (Latitude 7440) et un ARM64 (Latitude 7455, Snapdragon).</summary>
    private static readonly (string SystemId, string Architecture)[] DellModelSamples = [("0C0C", "amd64"), ("0C85", "arm64")];

    [CanaryFact]
    public async Task Dell_CatalogIndexPC_is_fresh_signed_by_Dell_and_lists_the_model_catalogs()
    {
        var cab = await samples.FileAsync("dell/CatalogIndexPC.cab", DellCatalogIndex.Url);
        // L'index est régénéré chaque jour : au-delà de 30 jours, une copie de la console serait refusée (CatalogFreshness).
        var stale = CheckSignedCatalog(cab, DellCatalogIndex.Url, DellOrganization, Online.CatalogFreshness.MaxAge);
        var xml = await samples.ExtractSingleAsync(cab);

        // Même contenu lu par la console (CabinetReader, sans expand.exe) que par le poste (expand.exe).
        Assert.Equal(await File.ReadAllBytesAsync(xml), CabinetReader.ExtractSingleFile(await File.ReadAllBytesAsync(cab), DellCatalogIndex.MaxIndexBytes));

        int groups = 0, inventory = 0;
        string? version;
        using (var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
        {
            reader.MoveToContent();
            Assert.Equal("ManifestIndex", reader.LocalName);
            Assert.Equal("openmanage/cm/dm", reader.NamespaceURI);
            version = $"{reader.GetAttribute("version")} du {reader.GetAttribute("creationDateTime")}";
            while (reader.Read())
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "GroupManifest") groups++;
                else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "InventoryComponent") inventory++;
        }
        var entries = DellCatalogIndex.Read(xml).ToList();
        var models = DellCatalogIndex.LatestByModel(entries);
        output.WriteLine($"Dell CatalogIndexPC {version} : {groups} groupes, {inventory} InventoryComponent, {entries.Count} entrées valides, " +
                         $"{models.Count} systèmes ; plus récente : {models.Values.Max(m => m.Version)}");
        Assert.True(groups >= 1000, $"Dell : seulement {groups} GroupManifest dans CatalogIndexPC.");
        AssertRatio(models.Count, groups, 0.98, "Dell : groupes de l'index sans systemID, chemin .cab relatif ou SHA-256");
        var missing = DellSystems.Where(s => !models.ContainsKey(s)).ToList();
        Assert.True(missing.Count == 0, $"Dell : systèmes absents de l'index : {string.Join(", ", missing)}.");
        Assert.All(DellSystems, s => Assert.EndsWith($"_{s}.cab", models[s].Path, StringComparison.OrdinalIgnoreCase));
        Assert.True(stale is null, $"{stale} Index : version {version}.");
    }

    [CanaryFact]
    public async Task Dell_model_catalogs_match_the_index_are_signed_by_Dell_and_list_drivers_and_BIOS()
    {
        var index = await samples.ExtractSingleAsync(await samples.FileAsync("dell/CatalogIndexPC.cab", DellCatalogIndex.Url));
        var entries = DellCatalogIndex.Read(index).ToList();
        foreach (var (systemId, architecture) in DellModelSamples)
        {
            var entry = DellCatalogIndex.Find(entries, systemId);
            Assert.True(entry is not null, $"Dell : système {systemId} absent de l'index.");
            var cab = await samples.FileAsync($"dell/modeles/{Path.GetFileName(entry.Path)}", entry.Url.ToString());
            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(cab)));
            Assert.True(sha == entry.Sha256, $"Dell {systemId} : SHA-256 du catalogue ({sha}) différent de celui de l'index ({entry.Sha256}).");
            var stale = CheckSignedCatalog(cab, entry.Url.ToString(), DellOrganization);
            Assert.Null(DellModelCatalogs.DefaultCheckSignature(cab, entry.Url));
            var xml = await samples.ExtractSingleAsync(cab);

            int drivers = 0, bios = 0, firmware = 0, withSha = 0, withDevices = 0, total = 0;
            var refused = new List<string>();
            string? manifest;
            using (var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
            {
                reader.MoveToContent();
                Assert.Equal("Manifest", reader.LocalName);
                manifest = $"{reader.GetAttribute("version")} du {reader.GetAttribute("dateTime")}";
                while (!reader.EOF)
                {
                    if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "SoftwareComponent") { reader.Read(); continue; }
                    if (XNode.ReadFrom(reader) is not XElement el) continue;
                    XName N(string n) => el.Name.Namespace + n;
                    var type = el.Element(N("ComponentType"))?.Attribute("value")?.Value;
                    if (type is not ("DRVR" or "BIOS" or "FRMW")) continue;
                    total++;
                    if (type == "DRVR") drivers++; else if (type == "BIOS") bios++; else firmware++;
                    var hash = el.Element(N("Cryptography"))?.Elements(N("Hash")).FirstOrDefault(h => h.Attribute("algorithm")?.Value == "SHA256")?.Value;
                    if (hash is { Length: 64 } && el.Attribute("path") is not null && el.Attribute("vendorVersion") is not null) withSha++;
                    if (type == "DRVR" && el.Element(N("SupportedDCHDevices"))?.Descendants().Any(d => d.Name.LocalName is "PCIInfo" or "Generic") == true) withDevices++;
                    var file = Path.GetFileName(el.Attribute("path")?.Value ?? "");
                    if (VendorCommand.Validate("\"%FILE%\" /s /l=\"%PACKAGEPATH%\\dup.log\"", file) is { } problem) refused.Add($"{file} ({problem})");
                }
            }
            var context = Context("Dell Inc.", model: entry.Name ?? "Dell", sku: systemId, baseBoard: null, firmware: true, architecture: architecture);
            var candidates = DellSource.Parse(xml, context);
            output.WriteLine($"Dell {systemId} ({entry.Name}) catalogue {manifest} : {drivers} pilotes ({withDevices} avec identifiants matériels), " +
                             $"{bios} BIOS, {firmware} firmwares ; {withSha}/{total} avec SHA-256 ; BIOS le plus récent : {context.Bios?.LatestVersion} " +
                             $"({context.Bios?.LatestDate:yyyy-MM-dd}) ; {candidates.Count} candidat(s) sans matériel ; {refused.Count} refusé(s) : {string.Join(", ", refused.Take(5))}");
            Assert.True(drivers >= 15, $"Dell {systemId} : seulement {drivers} pilotes (DRVR).");
            Assert.True(bios >= 1, $"Dell {systemId} : aucun BIOS.");
            AssertRatio(withSha, total, 0.98, $"Dell {systemId} : composants sans path / vendorVersion / SHA-256");
            AssertRatio(withDevices, drivers, 0.90, $"Dell {systemId} : pilotes sans identifiant matériel (SupportedDCHDevices)");
            AssertRatio(total - refused.Count, total, 0.99, $"Dell {systemId} : paquets refusés par VendorCommand ({string.Join(", ", refused.Take(10))})");
            Assert.NotEmpty(context.BiosEntries);
            Assert.NotNull(context.Bios?.LatestVersion);
            Assert.All(context.BiosEntries, b => Assert.StartsWith("https://downloads.dell.com/", b.DownloadUrl));
            Assert.True(stale is null, $"{stale} Catalogue : version {manifest}.");
        }
    }

    /// <summary>
    /// Ancien catalogue général, gardé en REPLI (modèle absent de l'index, index indisponible) : il doit rester lisible,
    /// mais Dell ne le régénère plus depuis juin 2026 (version 26.06.12) ; sa vieillesse est signalée sans échec.
    /// </summary>
    [CanaryFact]
    public async Task Dell_CatalogPC_fallback_is_signed_by_Dell_and_lists_drivers_and_BIOS_with_valid_commands()
    {
        var cab = await samples.FileAsync("dell/CatalogPC.cab", DellCatalogIndex.LegacyCatalogUrl);
        var stale = CheckSignedCatalog(cab, DellCatalogIndex.LegacyCatalogUrl, DellOrganization);
        var xml = await samples.ExtractSingleAsync(cab);

        var drivers = 0; var bios = 0; var firmware = 0; var complete = 0;
        var systems = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var refused = new List<string>();
        string? manifest;
        using (var reader = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreWhitespace = true }))
        {
            reader.MoveToContent();
            manifest = $"{reader.GetAttribute("version")} du {reader.GetAttribute("dateTime")}";
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element || reader.Name != "SoftwareComponent") { reader.Read(); continue; }
                if (XNode.ReadFrom(reader) is not XElement el) continue;
                var type = el.Element("ComponentType")?.Attribute("value")?.Value;
                if (type is not ("DRVR" or "BIOS" or "FRMW")) continue;
                if (type == "DRVR") drivers++; else if (type == "BIOS") bios++; else firmware++;
                var path = el.Attribute("path")?.Value ?? "";
                if (path.Length > 0 && el.Attribute("hashMD5")?.Value is { Length: 32 } && el.Attribute("vendorVersion") is not null &&
                    el.Attribute("releaseID") is not null && el.Attribute("dateTime") is not null &&
                    el.Element("SupportedSystems")?.Descendants("Model").Any() == true)
                    complete++;
                if (type == "BIOS")
                    foreach (var id in el.Element("SupportedSystems")?.Descendants("Model").Select(m => m.Attribute("systemID")?.Value).OfType<string>() ?? [])
                        systems[id] = systems.GetValueOrDefault(id) + 1;
                var file = Path.GetFileName(path);
                if (VendorCommand.Validate("\"%FILE%\" /s /l=\"%PACKAGEPATH%\\dup.log\"", file) is { } problem) refused.Add($"{file} ({problem})");
            }
        }
        var total = drivers + bios + firmware;
        output.WriteLine($"Dell CatalogPC {manifest} : {drivers} pilotes, {bios} BIOS, {firmware} firmwares ; {complete}/{total} complets ; " +
                         $"{systems.Count} systèmes avec BIOS ; {refused.Count} paquet(s) refusé(s) : {string.Join(", ", refused.Take(10))}");
        Assert.True(drivers >= 2000, $"Dell : seulement {drivers} pilotes (DRVR) dans CatalogPC.");
        Assert.True(bios >= 200, $"Dell : seulement {bios} BIOS dans CatalogPC.");
        Assert.True(systems.Count >= 100, $"Dell : seulement {systems.Count} systèmes (systemID) avec un BIOS.");
        AssertRatio(complete, total, 0.98, "Dell : composants sans path / hashMD5 / vendorVersion / releaseID / dateTime / SupportedSystems");
        AssertRatio(total - refused.Count, total, 0.99, $"Dell : paquets refusés par VendorCommand ({string.Join(", ", refused.Take(10))})");

        // Analyse par le moteur pour le système le plus répandu : au moins un BIOS doit être reconnu.
        var sku = systems.OrderByDescending(s => s.Value).First().Key;
        var context = Context("Dell Inc.", model: "Latitude", sku: sku, baseBoard: null);
        DellSource.Parse(xml, context);
        output.WriteLine($"Dell : système {sku} → {context.BiosEntries.Count} entrée(s) BIOS.");
        Assert.NotEmpty(context.BiosEntries);
        Assert.All(context.BiosEntries, b => Assert.StartsWith("https://downloads.dell.com/", b.DownloadUrl));
        // Repli seulement : vieillesse signalée (résumé de la veille), sans échec.
        if (stale is not null) output.WriteLine($"{Warning} {stale} Manifest : version {manifest} (repli seulement : les postes lisent CatalogIndexPC.cab).");
    }

    /// <summary>Préfixe d'une remarque non bloquante, reprise dans le résumé par scripts\catalog-canary.ps1.</summary>
    public const string Warning = "AVERTISSEMENT :";

    [CanaryFact]
    public async Task Dell_DriverPackCatalog_is_signed_by_Dell_and_lists_hashed_packs()
    {
        var cab = await samples.FileAsync("dell/DriverPackCatalog.cab", OemDriverPacks.DellCatalogUrl);
        var stale = CheckSignedCatalog(cab, OemDriverPacks.DellCatalogUrl, DellOrganization);
        var packs = OemDriverPacks.ParseDell(await samples.ExtractSingleAsync(cab));
        CheckPacks(packs, "Dell", minimum: 300, minimumWin11: 100, "downloads.dell.com", "dl.dell.com");
        Assert.True(stale is null, stale);
    }

    // ------------------------------------------------------------------ HP

    [CanaryFact]
    public async Task HP_platform_reference_is_signed_by_HP_with_SHA256_and_valid_commands()
    {
        // Comme le moteur (HpSource) : version de Windows la plus récente d'abord, puis on redescend.
        string? cab = null; string? url = null;
        foreach (var release in new[] { "25h2", "24h2", "23h2" })
        {
            url = $"https://hpia.hpcloud.hp.com/ref/{HpPlatform}/{HpPlatform}_64_11.0.{release}.cab";
            cab = await samples.TryFileAsync($"hp/{HpPlatform}_64_11.0.{release}.cab", url);
            if (cab is not null) break;
        }
        Assert.True(cab is not null, $"HP : aucune référence HPIA pour la plateforme {HpPlatform} (Windows 11 25H2 / 24H2 / 23H2).");
        var stale = CheckSignedCatalog(cab, url!, HpOrganization);
        var xml = await samples.ExtractSingleAsync(cab);

        var root = XDocument.Load(xml).Root!;
        var updates = root.Element("Solutions")?.Elements("UpdateInfo").ToList() ?? [];
        var devices = root.Element("Devices")?.Elements("Device").ToList() ?? [];
        string? V(XElement u, string name) => u.Element(name)?.Value?.Trim() is { Length: > 0 } s ? s : null;
        var withSha = updates.Count(u => V(u, "SHA256") is { Length: 64 } h && h.All(Uri.IsHexDigit));
        var complete = updates.Count(u => V(u, "Id") is not null && V(u, "Url") is not null && V(u, "Version") is not null && V(u, "Category") is not null);
        var drivers = updates.Count(u => (V(u, "Category") ?? "").Contains("Driver", StringComparison.OrdinalIgnoreCase));
        var commands = updates.Select(u => V(u, "SilentInstall")).OfType<string>().ToList();
        var refused = commands.Where(c => VendorCommand.Validate(c) is not null).ToList();
        output.WriteLine($"HP {Path.GetFileName(cab)} : {updates.Count} SoftPaqs ({drivers} pilotes), {withSha} avec SHA256, {devices.Count} périphériques, " +
                         $"{commands.Count} commandes dont {refused.Count} refusée(s) : {string.Join(" | ", refused.Take(5))}");
        Assert.True(updates.Count >= 30, $"HP : seulement {updates.Count} SoftPaqs (Solutions/UpdateInfo).");
        Assert.True(drivers >= 10, $"HP : seulement {drivers} pilotes.");
        Assert.True(devices.Count >= 20, $"HP : seulement {devices.Count} périphériques (Devices/Device) : association matérielle impossible.");
        AssertRatio(withSha, updates.Count, 0.95, "HP : SoftPaqs sans SHA256");
        AssertRatio(complete, updates.Count, 0.98, "HP : SoftPaqs sans Id / Url / Version / Category");
        AssertRatio(commands.Count, updates.Count, 0.90, "HP : SoftPaqs sans SilentInstall");
        Assert.True(refused.Count == 0, $"HP : commandes refusées par VendorCommand : {string.Join(" | ", refused.Take(5))}");

        var context = Context("HP", model: "HP EliteBook 840 G9", sku: null, baseBoard: HpPlatform);
        HpSource.Parse(xml, context);
        output.WriteLine($"HP : {context.BiosEntries.Count} entrée(s) BIOS reconnue(s) par le moteur.");
        Assert.NotEmpty(context.BiosEntries);
        Assert.True(stale is null, stale);
    }

    [CanaryFact]
    public async Task HP_DriverPackCatalog_is_signed_by_HP_and_lists_hashed_packs()
    {
        var cab = await samples.FileAsync("hp/HPClientDriverPackCatalog.cab", OemDriverPacks.HpCatalogUrl);
        var stale = CheckSignedCatalog(cab, OemDriverPacks.HpCatalogUrl, HpOrganization);
        var packs = OemDriverPacks.ParseHp(await samples.ExtractSingleAsync(cab));
        CheckPacks(packs, "HP", minimum: 200, minimumWin11: 100, "ftp.hp.com", "ftp.ext.hp.com", "hpia.hpcloud.hp.com");
        AssertRatio(packs.Count(p => p.Sha256 is { Length: 64 }), packs.Count, 0.95, "HP : packs sans SHA256");
        Assert.True(stale is null, stale);
    }

    // ------------------------------------------------------------------ Lenovo

    [CanaryFact]
    public async Task Lenovo_model_catalogs_and_descriptors_keep_their_structure_and_valid_commands()
    {
        var problems = new List<string>();
        var read = 0; var withSeverity = 0; var withDetect = 0;
        foreach (var mtm in LenovoMtms)
        {
            var catalogUrl = $"https://download.lenovo.com/catalog/{mtm}_Win11.xml";
            var catalog = await samples.FileAsync($"lenovo/{mtm}_Win11.xml", catalogUrl);
            var packages = XDocument.Load(catalog).Root?.Elements("package").ToList() ?? [];
            var entries = packages
                .Select(p => (Location: p.Element("location")?.Value?.Trim(), Category: p.Element("category")?.Value?.Trim() ?? "",
                              Sha: p.Element("checksum")?.Attribute("type")?.Value == "sha256" ? p.Element("checksum")?.Value?.Trim() : null))
                .ToList();
            var usable = entries.Count(e => !string.IsNullOrEmpty(e.Location) && e.Sha is { Length: 64 });
            output.WriteLine($"Lenovo {mtm} : {packages.Count} paquets, {usable} avec location + SHA-256.");
            Assert.True(packages.Count >= 15, $"Lenovo {mtm} : seulement {packages.Count} paquets (package).");
            AssertRatio(usable, entries.Count, 0.95, $"Lenovo {mtm} : paquets sans location ou checksum sha256");

            // Quelques descripteurs représentatifs : le BIOS, puis les premiers pilotes du catalogue.
            var chosen = entries.Where(e => e.Category.Contains("BIOS", StringComparison.OrdinalIgnoreCase)).Take(1)
                .Concat(entries.Where(e => !e.Category.Contains("BIOS", StringComparison.OrdinalIgnoreCase)))
                .Where(e => !string.IsNullOrEmpty(e.Location) && e.Sha is not null)
                .Take(LenovoDescriptors / LenovoMtms.Length).ToList();
            foreach (var (location, category, sha) in chosen)
            {
                var uri = TrustPolicy.NormalizeUrl(location!);
                if (!new TrustPolicy(new Settings()).IsTrustedHost(uri)) { problems.Add($"descripteur hors domaine officiel : {uri}"); continue; }
                var path = await samples.FileAsync($"lenovo/descripteurs/{Path.GetFileName(uri.AbsolutePath)}", uri.ToString());
                var bytes = await File.ReadAllBytesAsync(path);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(sha, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"SHA-256 du descripteur différent du catalogue : {uri}");
                    continue;
                }
                read++;
                var pkg = XDocument.Parse(Encoding.UTF8.GetString(bytes).TrimStart('﻿')).Root!;
                var file = pkg.Element("Files")?.Element("Installer")?.Element("File");
                var fileName = file?.Element("Name")?.Value?.Trim();
                var install = pkg.Element("Install");
                var cmdline = install?.Element("Cmdline")?.Value?.Trim();
                var isInf = string.Equals(install?.Attribute("type")?.Value, "INF", StringComparison.OrdinalIgnoreCase);
                var label = $"{Path.GetFileName(uri.AbsolutePath)} ({category})";
                if (pkg.Attribute("id") is null || pkg.Attribute("version") is null) problems.Add($"{label} : attributs id / version absents");
                if (pkg.Element("PackageType")?.Attribute("type")?.Value is not ("1" or "2" or "3" or "4")) problems.Add($"{label} : PackageType inattendu");
                if (string.IsNullOrEmpty(fileName)) problems.Add($"{label} : Files/Installer/File/Name absent");
                if (file?.Element("CRC")?.Value?.Trim() is not { Length: 64 }) problems.Add($"{label} : CRC (SHA-256) de l'installeur absent");
                if (install is null || (!isInf && string.IsNullOrEmpty(cmdline))) problems.Add($"{label} : Install/Cmdline absent");
                if (pkg.Element("Severity")?.Attribute("type") is not null) withSeverity++;
                if (pkg.Element("DetectInstall") is not null) withDetect++;
                foreach (var command in new[] { pkg.Element("ExtractCommand")?.Value?.Trim(), isInf ? null : cmdline })
                    if (!string.IsNullOrEmpty(command) && VendorCommand.Validate(command, fileName) is { } problem)
                        problems.Add($"{label} : commande refusée ({problem}) : {command}");

                // Lecture par le moteur (sans matériel correspondant : le paquet n'est pas retenu, mais rien ne doit lever).
                LenovoSource.ParseDescriptor(Encoding.UTF8.GetString(bytes).TrimStart('﻿'), uri, category, Context("LENOVO", mtm + "CTO1WW", null, null, firmware: true));
            }
        }
        output.WriteLine($"Lenovo : {read} descripteur(s) lus, {withSeverity} avec Severity, {withDetect} avec DetectInstall ; problèmes : {string.Join(" | ", problems)}");
        Assert.True(read >= LenovoDescriptors - 1, $"Lenovo : seulement {read} descripteur(s) lisible(s) sur {LenovoDescriptors}.");
        Assert.True(problems.Count == 0, "Lenovo : " + string.Join(" | ", problems));
        Assert.True(withSeverity >= read - 1, $"Lenovo : Severity absent de {read - withSeverity} descripteur(s) (importance du BIOS illisible).");
        Assert.True(withDetect >= read - 1, $"Lenovo : DetectInstall absent de {read - withDetect} descripteur(s) (versions installées illisibles).");
    }

    [CanaryFact]
    public async Task Lenovo_catalogv2_lists_hashed_SCCM_packs()
    {
        var xml = await samples.FileAsync("lenovo/catalogv2.xml", OemDriverPacks.LenovoCatalogUrl);
        var packs = OemDriverPacks.ParseLenovo(xml);
        CheckPacks(packs, "Lenovo", minimum: 300, minimumWin11: 100, "download.lenovo.com");
        AssertRatio(packs.Count(p => p.Sha256 is not null || p.Md5 is not null), packs.Count, 0.90, "Lenovo : packs sans empreinte (crc / md5)");
    }

    // ------------------------------------------------------------------ Microsoft Update Catalog

    [CanaryFact]
    public async Task MicrosoftCatalog_search_details_and_download_links_keep_their_format()
    {
        var search = await samples.FileAsync("mscatalog/search.html",
            $"https://www.catalog.update.microsoft.com/Search.aspx?q={Uri.EscapeDataString(CatalogQuery)}");
        var html = await File.ReadAllTextAsync(search);
        Assert.False(html.Contains("Too many search requests", StringComparison.OrdinalIgnoreCase), "Catalogue Microsoft : recherche limitée (« Too many search requests »).");
        var rows = MicrosoftCatalogClient.ParseSearchResults(html);
        output.WriteLine($"Catalogue Microsoft « {CatalogQuery} » : {rows.Count} entrée(s).");
        Assert.True(rows.Count >= 5, $"Catalogue Microsoft : seulement {rows.Count} entrée(s) lues pour « {CatalogQuery} » (format de la page de recherche ?).");
        AssertRatio(rows.Count(r => r.Title.Length > 0 && r.Products.Length > 0 && r.Classification.Length > 0 && r.LastUpdated is not null && r.SizeBytes > 0),
            rows.Count, 0.95, "Catalogue Microsoft : lignes sans titre / produits / classification / date / taille");
        AssertRatio(rows.Count(r => r.Version is not null), rows.Count, 0.80, "Catalogue Microsoft : lignes sans version");
        Assert.Contains(rows, r => MicrosoftCatalogClient.OsApplicability(r.Products, 26100) > 0);

        // Entrée la plus récente : fiche (titre, version, fournisseur) et lien de téléchargement avec son empreinte.
        var entry = rows.Where(r => r.Version is not null).OrderByDescending(r => r.LastUpdated).First();
        var scoped = await samples.FileAsync($"mscatalog/scoped-{entry.UpdateId}.html",
            $"https://www.catalog.update.microsoft.com/ScopedViewInline.aspx?updateid={entry.UpdateId}");
        var details = MicrosoftCatalogClient.ParseEntryDetails(await File.ReadAllTextAsync(scoped), entry.UpdateId);
        output.WriteLine($"Fiche {entry.UpdateId} : {details}");
        Assert.True(details is not null, $"Catalogue Microsoft : fiche {entry.UpdateId} illisible (ScopedViewHandler_titleText absent ?).");
        Assert.Null(CatalogPackageCheck.CompareWithDetails(entry.Title, entry.Version, details));
        Assert.False(string.IsNullOrEmpty(details.Version), "Catalogue Microsoft : version absente de la fiche.");
        Assert.False(string.IsNullOrEmpty(details.Provider), "Catalogue Microsoft : fournisseur (driverProvider) absent de la fiche.");

        var dialog = await samples.DownloadDialogAsync($"mscatalog/downloaddialog-{entry.UpdateId}.txt", entry.UpdateId);
        var text = await File.ReadAllTextAsync(dialog);
        var urls = MicrosoftCatalogClient.ParseDownloadDialog(text);
        output.WriteLine($"Liens : {string.Join(", ", urls)}");
        Assert.True(Regex.IsMatch(text, @"files\[\d+\]\.digest\s*=\s*'[A-Za-z0-9+/=]{20,}'"), "Catalogue Microsoft : empreinte (files[n].digest) absente de DownloadDialog.");
        Assert.True(urls.Count > 0, "Catalogue Microsoft : aucun lien de téléchargement officiel lu dans DownloadDialog.");
        Assert.All(urls, u => Assert.NotNull(MicrosoftCatalogClient.Sha1FromUrl(u)));
        Assert.All(urls, u => Assert.True(new TrustPolicy(new Settings()).IsTrustedHost(new Uri(u)), $"lien hors domaine officiel : {u}"));
    }

    // ------------------------------------------------------------------ NVIDIA

    [CanaryFact]
    public async Task Nvidia_lookup_service_returns_an_acceptable_DCH_driver()
    {
        var system = new SystemInfo { Manufacturer = "Contoso", Model = "Desktop", OsVersion = new Version(10, 0, 26100), Architecture = "amd64" };
        var json = await samples.FileAsync($"nvidia/lookup-{NvidiaDevice}.json", NvidiaSource.BuildLookupUrl(NvidiaDevice, system, studio: true));
        var text = await File.ReadAllTextAsync(json);
        using (var doc = JsonDocument.Parse(text))
        {
            Assert.True(doc.RootElement.TryGetProperty("DriverAttributes", out var a), "NVIDIA : DriverAttributes absent de la réponse.");
            var missing = new[] { "Version", "Name", "ReleaseDateTime", "DownloadURLAdmin", "DetailsURL", "IsCRD", "IsBeta" }
                .Where(f => !a.TryGetProperty(f, out _)).ToList();
            Assert.True(missing.Count == 0, $"NVIDIA : champs absents de DriverAttributes : {string.Join(", ", missing)}.");
        }
        var driver = NvidiaSource.ParseLookup(text);
        Assert.True(driver is not null, "NVIDIA : réponse illisible par le moteur (ParseLookup).");
        output.WriteLine($"NVIDIA DEV_{NvidiaDevice} : {driver}");
        Assert.Matches(@"^\d{3}\.\d{2}$", driver.Version);
        Assert.True(driver.IsStudio, "NVIDIA : pilote Studio demandé, pilote d'une autre branche renvoyé.");
        Assert.True(NvidiaSource.IsAcceptable(driver, system, out var why), $"NVIDIA : pilote écarté par le moteur ({why}) : {driver.DownloadUrl}");
        Assert.True(new TrustPolicy(new Settings()).IsTrustedHost(new Uri(driver.DownloadUrl)), $"NVIDIA : lien hors domaine officiel : {driver.DownloadUrl}");
        Assert.True(driver.Date > DateTime.UtcNow.AddDays(-365), $"NVIDIA : pilote daté du {driver.Date:d} (service figé ?).");

        // Taille et MD5 (ETag Akamai) lus par une requête HEAD, comme le moteur : la taille est indispensable.
        var head = await samples.HeadAsync($"nvidia/head-{NvidiaDevice}.txt", driver.DownloadUrl);
        output.WriteLine(head);
        Assert.Matches(@"(?m)^Content-Length: \d{8,}", head);
    }

    // ------------------------------------------------------------------ Microsoft Surface

    [CanaryFact]
    public async Task Surface_download_center_pages_still_publish_MSI_packs()
    {
        foreach (var id in SurfacePages)
        {
            var model = Assert.Single(SurfaceDriverPacks.Catalog.Models, m => m.DownloadId == id);
            var html = await samples.FileAsync($"surface/details-{id}.html", SurfaceDriverPacks.PageUrl(id));
            var page = SurfaceDriverPacks.ParsePage(await File.ReadAllTextAsync(html), id);
            var packs = page.Files.Select(f => SurfaceDriverPacks.ToPack(model, f)).OfType<OemDriverPack>().ToList();
            output.WriteLine($"Surface {model.Name} ({id}) : « {page.Title} », {page.Files.Count} fichier(s), {packs.Count} pack(s) : " +
                             string.Join(", ", packs.Select(p => $"{p.FileName} {p.Size} o {p.Date:yyyy-MM-dd}")));
            Assert.True(packs.Count > 0, $"Surface {model.Name} : aucun MSI conforme ([Produit]_Win11_[build]_[version].msi sur download.microsoft.com) sur {SurfaceDriverPacks.PageUrl(id)}.");
            Assert.All(packs, p => Assert.True(p.Size > 100_000_000, $"Surface {p.FileName} : taille absente ou inattendue ({p.Size})."));
            Assert.All(packs, p => Assert.NotNull(p.Date));
            Assert.Contains(packs, p => p.Os == "win11");
        }
    }

    // ------------------------------------------------------------------ outils

    private string? CheckSignedCatalog(string path, string url, string organization, TimeSpan? maxAge = null)
    {
        var limit = maxAge ?? MaxCatalogAge;
        var sig = SignatureVerifier.Verify(path);
        var signedAt = SignatureVerifier.GetSigningTime(path);
        output.WriteLine($"{Path.GetFileName(path)} : {sig} ; signé le {signedAt:O}");
        Assert.True(sig.IsValid, $"{Path.GetFileName(path)} : signature invalide ({sig.Detail}).");
        var o = TrustPolicy.ExtractRdn(sig.Signer ?? "", "O");
        Assert.True(o == organization, $"{Path.GetFileName(path)} : organisation du certificat « {o} » au lieu de « {organization} » ({sig.Signer}).");
        Assert.True(TrustPolicy.IsExpectedPublisher(new Uri(url), sig.Signer), $"{Path.GetFileName(path)} : éditeur inattendu pour {new Uri(url).Host} ({sig.Signer}).");
        Assert.True(new TrustPolicy(new Settings()).IsTrustedPublisher(sig.Signer), $"{Path.GetFileName(path)} : éditeur non approuvé ({sig.Signer}).");
        Assert.True(signedAt is not null, $"{Path.GetFileName(path)} : aucune date de signature (horodatage absent).");
        Assert.True(signedAt <= DateTimeOffset.UtcNow.AddDays(1), $"{Path.GetFileName(path)} : signé dans le futur ({signedAt:O}).");
        // Fraîcheur vérifiée en dernier par chaque test (Assert.Null(stale)) : le reste du contenu est contrôlé quand même.
        return signedAt >= DateTimeOffset.UtcNow - limit ? null :
            $"{Path.GetFileName(path)} : signé le {signedAt:yyyy-MM-dd}, il y a plus de {limit.TotalDays:0} jours " +
            "(l'éditeur ne régénère plus ce catalogue à cette adresse ?).";
    }

    private void CheckPacks(List<OemDriverPack> packs, string vendor, int minimum, int minimumWin11, params string[] hosts)
    {
        var win11 = packs.Count(p => p.Os == "win11");
        var hashed = packs.Count(p => p.HasHash);
        var offHost = packs.Where(p => !hosts.Contains(new Uri(p.Url).Host, StringComparer.OrdinalIgnoreCase)).Select(p => p.Url).ToList();
        output.WriteLine($"{vendor} : {packs.Count} packs ({win11} Windows 11), {hashed} avec empreinte, " +
                         $"{packs.Count(p => p.Size > 0)} avec taille, {offHost.Count} hors {string.Join("/", hosts)} ; " +
                         $"plus récent : {packs.Max(p => p.Date):yyyy-MM-dd}");
        Assert.True(packs.Count >= minimum, $"{vendor} : seulement {packs.Count} packs de pilotes lus (minimum {minimum}).");
        Assert.True(win11 >= minimumWin11, $"{vendor} : seulement {win11} packs Windows 11 (minimum {minimumWin11}).");
        AssertRatio(hashed, packs.Count, 0.95, $"{vendor} : packs sans empreinte");
        Assert.True(offHost.Count == 0, $"{vendor} : packs hors des domaines attendus : {string.Join(", ", offHost.Take(5))}");
        Assert.All(packs, p => Assert.NotEmpty(p.Systems));
        Assert.True(packs.Max(p => p.Date) > DateTime.UtcNow - MaxCatalogAge, $"{vendor} : aucun pack publié depuis {MaxCatalogAge.TotalDays:0} jours.");
    }

    private static void AssertRatio(int good, int total, double minimum, string what)
    {
        Assert.True(total > 0, $"{what} : aucun élément.");
        var ratio = (double)good / total;
        Assert.True(ratio >= minimum, $"{what} : {total - good} sur {total} ({(1 - ratio) * 100:0.#} %, tolérance {(1 - minimum) * 100:0.#} %).");
    }

    private static ScanContext Context(string manufacturer, string model, string? sku, string? baseBoard, bool firmware = false,
        string architecture = "amd64") => new()
    {
        System = new SystemInfo
        {
            Manufacturer = manufacturer,
            Model = model,
            SystemSku = sku,
            BaseBoardProduct = baseBoard,
            OsVersion = new Version(10, 0, 26100),
            OsDisplayVersion = "24H2",
            Architecture = architecture,
        },
        Devices = [],
        Settings = new Settings { IncludeBiosAndFirmware = firmware },
        Options = new ScanOptions(),
    };

    /// <summary>
    /// Échantillons réels, téléchargés à la demande dans SPOKAPILOTE_CANARY (un fichier présent n'est pas retéléchargé),
    /// une requête à la fois, au moins 1 s d'écart, une seule nouvelle tentative après 20 s. Journal : requetes.log.
    /// </summary>
    public sealed class Samples
    {
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static DateTime _last = DateTime.MinValue;
        private readonly string _root = Folder is { Length: > 0 } f ? Path.GetFullPath(f) : Path.GetTempPath();

        public async Task<string> FileAsync(string relative, string url) =>
            await TryFileAsync(relative, url, allowMissing: false) ?? throw new InvalidOperationException(url);

        /// <summary>Comme <see cref="FileAsync"/>, mais null si la source répond 404 (catalogue absent, pas une panne).</summary>
        public Task<string?> TryFileAsync(string relative, string url) => TryFileAsync(relative, url, allowMissing: true);

        private async Task<string?> TryFileAsync(string relative, string url, bool allowMissing)
        {
            var path = Local(relative);
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            if (File.Exists(path + ".404")) return allowMissing ? null : throw new HttpRequestException($"{url} : 404 (déjà constaté).");
            var bytes = await SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), url, allowMissing);
            if (bytes is null) { await File.WriteAllTextAsync(path + ".404", url); return null; }
            await File.WriteAllBytesAsync(path, bytes);
            return path;
        }

        /// <summary>Liens d'une entrée du Microsoft Update Catalog (POST DownloadDialog.aspx, même requête que le moteur).</summary>
        public async Task<string> DownloadDialogAsync(string relative, string updateId)
        {
            var path = Local(relative);
            if (File.Exists(path) && new FileInfo(path).Length > 0) return path;
            const string url = "https://www.catalog.update.microsoft.com/DownloadDialog.aspx";
            var payload = $"[{{\"size\":0,\"languages\":\"\",\"uidInfo\":\"{updateId}\",\"updateID\":\"{updateId}\"}}]";
            var bytes = await SendAsync(() => new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("updateIDs", payload)]),
            }, url, allowMissing: false);
            await File.WriteAllBytesAsync(path, bytes!);
            return path;
        }

        /// <summary>En-têtes d'une requête HEAD (taille et ETag d'un paquet, sans le télécharger).</summary>
        public async Task<string> HeadAsync(string relative, string url)
        {
            var path = Local(relative);
            if (File.Exists(path) && new FileInfo(path).Length > 0) return await File.ReadAllTextAsync(path);
            string? text = null;
            await SendAsync(() => new HttpRequestMessage(HttpMethod.Head, url), url, allowMissing: false, onResponse: r =>
            {
                var lines = new List<string> { $"HTTP {(int)r.StatusCode}" };
                lines.AddRange(r.Headers.Concat(r.Content.Headers).Select(h => $"{h.Key}: {string.Join(", ", h.Value)}"));
                text = string.Join("\n", lines);
            });
            await File.WriteAllTextAsync(path, text);
            return text!;
        }

        /// <summary>Extrait un .cab à fichier unique (expand.exe, comme le moteur) à côté du .cab ; renvoie le fichier.</summary>
        public async Task<string> ExtractSingleAsync(string cab)
        {
            var dir = Path.Combine(Path.GetDirectoryName(cab)!, "x-" + Path.GetFileNameWithoutExtension(cab));
            if (!Directory.Exists(dir) || Directory.GetFiles(dir).Length == 0) await Archive.ExtractCabAsync(cab, dir);
            return Directory.GetFiles(dir).OrderByDescending(f => new FileInfo(f).Length).First();
        }

        private string Local(string relative)
        {
            var path = Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return path;
        }

        private async Task<byte[]?> SendAsync(Func<HttpRequestMessage> build, string url, bool allowMissing, Action<HttpResponseMessage>? onResponse = null)
        {
            await Gate.WaitAsync();
            try
            {
                for (var attempt = 1; ; attempt++)
                {
                    var wait = _last + TimeSpan.FromSeconds(1) - DateTime.UtcNow;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait);
                    _last = DateTime.UtcNow;
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                        using var request = build();
                        // Client et User-Agent du moteur (proxy système, décompression) : la requête est celle d'un poste.
                        using var response = await Http.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                        await LogAsync($"{request.Method} {url} -> {(int)response.StatusCode} {response.Content.Headers.ContentLength}");
                        if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
                        response.EnsureSuccessStatusCode();
                        onResponse?.Invoke(response);
                        return request.Method == HttpMethod.Head ? [] : await response.Content.ReadAsByteArrayAsync(cts.Token);
                    }
                    catch (Exception ex) when (attempt == 1 && ex is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError } or TaskCanceledException)
                    {
                        await LogAsync($"{url} : {ex.Message} — nouvelle tentative dans 20 s");
                        await Task.Delay(TimeSpan.FromSeconds(20));
                    }
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        private Task LogAsync(string line) =>
            File.AppendAllTextAsync(Path.Combine(_root, "requetes.log"), $"{DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture)} {line}{Environment.NewLine}");
    }
}
