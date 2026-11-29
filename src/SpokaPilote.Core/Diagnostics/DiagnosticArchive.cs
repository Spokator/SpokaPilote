using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace SpokaPilote.Core.Diagnostics;

/// <summary>Réglages d'un export de diagnostic (« spokapilote diagnostic », Outils › Exporter un diagnostic).</summary>
public sealed class DiagnosticOptions
{
    /// <summary>Remplace les valeurs identifiantes par des pseudonymes stables (voir <see cref="DiagnosticAnonymizer"/>).</summary>
    public bool Anonymize { get; init; }
    /// <summary>Journaux des N derniers jours (1 à 90).</summary>
    public int Days { get; init; } = 7;
    /// <summary>Taille maximale de l'archive : la somme des fichiers (avant compression) ne la dépasse jamais.</summary>
    public long MaxArchiveBytes { get; init; } = 20L * 1024 * 1024;
    /// <summary>Taille maximale d'un fichier (journal, sortie de commande) : au-delà, son début est retiré.</summary>
    public long MaxFileBytes { get; init; } = 4L * 1024 * 1024;
    /// <summary>Taille totale maximale des journaux de SpokaPilote.</summary>
    public long MaxLogBytes { get; init; } = 8L * 1024 * 1024;
    /// <summary>Fin du journal d'installation des pilotes de Windows (setupapi.dev.log) conservée.</summary>
    public long SetupApiTailBytes { get; init; } = 1024L * 1024;
    /// <summary>Rapport d'analyse à inclure en plus du dernier rapport enregistré (analyse lancée pour le diagnostic, ou analyse de la session de l'interface).</summary>
    public string? ScanJson { get; init; }
    /// <summary>Origine de <see cref="ScanJson"/> (« analyse lancée pour ce diagnostic »...).</summary>
    public string? ScanLabel { get; init; }
    /// <summary>Date de l'export (tests).</summary>
    public DateTime? Now { get; init; }

    internal int EffectiveDays => Math.Clamp(Days, 1, 90);
}

/// <summary>Fichier texte d'un diagnostic, avant anonymisation et contrôle de taille.</summary>
public sealed class DiagnosticFile
{
    /// <summary>Chemin dans l'archive (séparateur « / »).</summary>
    public required string Path { get; init; }
    public required string Content { get; set; }
    /// <summary>Origine : chemin du fichier lu ou commande exécutée (anonymisée dans le sommaire).</summary>
    public string Source { get; set; } = "";
    /// <summary>Document JSON : anonymisé valeur par valeur.</summary>
    public bool IsJson { get; init; }
    /// <summary>Début retiré (fichier trop gros).</summary>
    public bool Truncated { get; set; }
    /// <summary>Ordre de priorité face à la limite de taille (0 = gardé en premier).</summary>
    public int Priority { get; init; } = 5;
}

/// <summary>Fichier écrit dans l'archive.</summary>
public sealed record DiagnosticEntry(string Path, long Bytes, bool Truncated, string Source);

/// <summary>Résultat d'un export.</summary>
public sealed class DiagnosticResult
{
    public required string ArchivePath { get; init; }
    public required IReadOnlyList<DiagnosticEntry> Entries { get; init; }
    public long ArchiveBytes { get; init; }
    public long ContentBytes { get; init; }
    public bool Anonymized { get; init; }
    public IReadOnlyDictionary<PseudonymKind, int> Pseudonyms { get; init; } = new Dictionary<PseudonymKind, int>();
    public int SecretsRemoved { get; init; }
    public IReadOnlyList<string> Notes { get; init; } = [];
    public IReadOnlyList<string> Omitted { get; init; } = [];

    public string Summary => string.Format(CultureInfo.GetCultureInfo("fr-FR"),
        "Diagnostic {0} : {1} fichier(s), {2:0.0} Mo{3}.", Anonymized ? "anonymisé" : "non anonymisé", Entries.Count,
        ArchiveBytes / 1048576.0, Notes.Count > 0 ? $", {Notes.Count} élément(s) non collecté(s) (voir README.txt)" : "");
}

/// <summary>
/// Écrit l'archive d'un diagnostic : secrets retirés de chaque fichier (toujours), anonymisation (si demandée), limite de
/// taille (fichiers tronqués par le début, avec un marqueur), sommaire « contenu.txt » et « README.txt ».
/// </summary>
public static class DiagnosticArchive
{
    public const string ReadmeName = "README.txt";
    public const string ManifestName = "contenu.txt";
    /// <summary>Place gardée pour README.txt et contenu.txt.</summary>
    internal const long Reserve = 128 * 1024;
    /// <summary>En deçà, un fichier qui ne tient plus est omis plutôt que réduit à presque rien.</summary>
    internal const long MinimumUsefulBytes = 8 * 1024;

    private static readonly UTF8Encoding Utf8 = new(false);

    public static DiagnosticResult Write(IReadOnlyList<DiagnosticFile> files, IReadOnlyList<string> notes, string outputPath,
        DiagnosticOptions options, DiagnosticAnonymizer? anonymizer, SecretRedactor redactor, DiagnosticHeader header)
    {
        var notesOut = notes.ToList();
        // 1. Secrets : toujours, avant tout le reste.
        foreach (var f in files)
        {
            f.Content = redactor.Apply(f.Content);
            f.Source = redactor.Apply(f.Source);
        }
        for (var i = 0; i < notesOut.Count; i++) notesOut[i] = redactor.Apply(notesOut[i]);

        // 2. Anonymisation en deux passes : relevé des valeurs dans tous les fichiers, puis remplacement partout.
        if (anonymizer is not null)
        {
            foreach (var f in files)
            {
                if (f.IsJson) anonymizer.DiscoverJson(f.Content); else anonymizer.Discover(f.Content);
                anonymizer.Discover(f.Source);
            }
            foreach (var n in notesOut) anonymizer.Discover(n);
            foreach (var f in files)
            {
                f.Content = redactor.Apply(f.IsJson ? anonymizer.ApplyJson(f.Content) : anonymizer.Apply(f.Content));
                f.Source = anonymizer.Apply(f.Source);
            }
            for (var i = 0; i < notesOut.Count; i++) notesOut[i] = anonymizer.Apply(notesOut[i]);
        }

        // 3. Taille : priorité, plafond par fichier, budget total.
        var budget = Math.Max(0, options.MaxArchiveBytes - Reserve);
        var kept = new List<DiagnosticFile>();
        var omitted = new List<string>();
        foreach (var f in files.Select((f, i) => (f, i)).OrderBy(x => x.f.Priority).ThenBy(x => x.i).Select(x => x.f))
        {
            var limit = Math.Min(options.MaxFileBytes, budget);
            var bytes = Utf8.GetByteCount(f.Content);
            if (bytes > limit)
            {
                if (limit < MinimumUsefulBytes)
                {
                    omitted.Add($"{f.Path} ({bytes / 1024:N0} Ko) : omis, limite de taille du diagnostic atteinte");
                    continue;
                }
                f.Content = TruncateStart(f.Content, limit);
                f.Truncated = true;
                bytes = Utf8.GetByteCount(f.Content);
            }
            budget -= bytes;
            kept.Add(f);
        }

        // 4. Archive : fichier temporaire à côté, puis remplacement (jamais d'archive à moitié écrite).
        var full = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp-" + Environment.ProcessId;
        var entries = kept.Select(f => new DiagnosticEntry(f.Path, Utf8.GetByteCount(f.Content), f.Truncated, f.Source)).ToList();
        for (var i = 0; i < omitted.Count; i++) omitted[i] = anonymizer?.Apply(omitted[i]) ?? omitted[i];
        var pseudonyms = anonymizer is null ? new Dictionary<PseudonymKind, int>()
            : DiagnosticAnonymizer.CountUsed(kept.Select(f => f.Content).Concat(kept.Select(f => f.Source)).Concat(notesOut));
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                var now = options.Now ?? DateTime.Now;
                var readme = Readme(header, options, entries, pseudonyms, redactor.Redactions, notesOut, omitted, now);
                // README et sommaire : textes de SpokaPilote, notes et origines déjà traitées ci-dessus (le README cite
                // les formes de secrets retirées : il ne repasse pas par le retrait).
                var manifest = Manifest(entries, omitted, now);
                AddEntry(zip, ReadmeName, readme, now);
                AddEntry(zip, ManifestName, manifest, now);
                foreach (var f in kept) AddEntry(zip, f.Path, f.Content, now);
            }
            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { /* sans gravité */ }
        }

        return new DiagnosticResult
        {
            ArchivePath = full,
            Entries = entries,
            ArchiveBytes = new FileInfo(full).Length,
            ContentBytes = entries.Sum(e => e.Bytes),
            Anonymized = anonymizer is not null,
            Pseudonyms = pseudonyms,
            SecretsRemoved = redactor.Redactions,
            Notes = notesOut,
            Omitted = omitted,
        };
    }

    private static void AddEntry(ZipArchive zip, string path, string content, DateTime now)
    {
        var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
        entry.LastWriteTime = now;
        using var s = entry.Open();
        var bytes = Utf8.GetBytes(content);
        s.Write(bytes);
    }

    /// <summary>
    /// Garde la fin d'un texte (les lignes les plus récentes d'un journal), coupée au début d'une ligne, précédée d'un
    /// marqueur qui dit combien a été retiré. Le résultat fait au plus <paramref name="maxBytes"/> octets en UTF-8.
    /// </summary>
    public static string TruncateStart(string text, long maxBytes)
    {
        var bytes = Utf8.GetBytes(text);
        if (bytes.Length <= maxBytes) return text;
        var markerBudget = 200;
        var keep = (int)Math.Max(0, maxBytes - markerBudget);
        var start = bytes.Length - keep;
        while (start < bytes.Length && (bytes[start] & 0xC0) == 0x80) start++; // milieu d'un caractère
        var newline = Array.IndexOf(bytes, (byte)'\n', start, Math.Min(4096, bytes.Length - start));
        if (newline >= 0) start = newline + 1;
        var marker = string.Format(CultureInfo.GetCultureInfo("fr-FR"),
            "[… début tronqué : {0:N0} octets plus anciens retirés (limite de taille du diagnostic) …]\n", start);
        return marker + Utf8.GetString(bytes, start, bytes.Length - start);
    }

    private static string Manifest(IReadOnlyList<DiagnosticEntry> entries, IReadOnlyList<string> omitted, DateTime now)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Contenu du diagnostic ({now:dd/MM/yyyy HH:mm})");
        sb.AppendLine();
        sb.AppendLine($"{"Fichier",-52} {"Taille",10}  Origine");
        foreach (var e in entries)
            sb.AppendLine($"{e.Path,-52} {FormatSize(e.Bytes),10}  {e.Source}{(e.Truncated ? "  (début tronqué)" : "")}");
        if (omitted.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Omis (limite de taille) :");
            foreach (var o in omitted) sb.AppendLine($"  {o}");
        }
        return sb.ToString();
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} o",
        < 1048576 => string.Format(CultureInfo.GetCultureInfo("fr-FR"), "{0:0.#} Ko", bytes / 1024.0),
        _ => string.Format(CultureInfo.GetCultureInfo("fr-FR"), "{0:0.#} Mo", bytes / 1048576.0),
    };

    private static string Readme(DiagnosticHeader header, DiagnosticOptions options, IReadOnlyList<DiagnosticEntry> entries,
        IReadOnlyDictionary<PseudonymKind, int> pseudonyms, int secrets, IReadOnlyList<string> notes, IReadOnlyList<string> omitted, DateTime now)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"DIAGNOSTIC {header.Product.ToUpperInvariant()} {header.Version}");
        sb.AppendLine($"Créé le {now:dd/MM/yyyy à HH:mm} — exécution {(header.Elevated ? "administrateur (élevée)" : "non élevée")}{(header.Portable ? ", copie portable" : "")}.");
        sb.AppendLine(options.Anonymize
            ? "ANONYMISÉ : les valeurs identifiantes sont remplacées par des pseudonymes (voir « Anonymisation »)."
            : "NON ANONYMISÉ : nom du poste, comptes, adresses et serveurs apparaissent tels quels. Ne le transmettez qu'à une personne de confiance.");
        sb.AppendLine("Lecture seule : rien n'a été installé ni modifié sur le poste pour produire ce diagnostic.");
        sb.AppendLine();
        sb.AppendLine("CONTENU (détail et tailles : contenu.txt)");
        sb.AppendLine("  systeme.txt                       Windows (édition, build), modèle, BIOS, architecture, version de " + header.Product + ",");
        sb.AppendLine("                                    élévation, mode portable, emplacements des données, espace disque");
        sb.AppendLine("  configuration/settings.json       configuration du poste (jeton de la console jamais inclus, ni sa longueur)");
        sb.AppendLine("  configuration/politique.txt       résumé de la politique de pilotes en cache (origine, règles, anneau)");
        sb.AppendLine("  configuration/diffusion.txt       résumé des décisions de diffusion par anneaux en cache");
        sb.AppendLine("  configuration/quarantaine.txt     marqueur de quarantaine et NOMS des fichiers mis en quarantaine (jamais leur contenu)");
        sb.AppendLine("  configuration/taches-planifiees.txt   état des tâches Maintenance et Agent");
        sb.AppendLine("  configuration/console.txt         test de connexion à la console centrale");
        sb.AppendLine("  historique/interventions.json     historique des interventions (métadonnées : pilotes, paquets, sauvegardes)");
        sb.AppendLine("  rapports/                         dernier rapport d'analyse enregistré (et analyse du diagnostic s'il y en a une)");
        sb.AppendLine($"  journaux/                         journaux de {header.Product} des {options.EffectiveDays} dernier(s) jour(s) (poste et utilisateur)");
        sb.AppendLine("  windows/pnputil-pilotes.txt       pnputil /enum-drivers (magasin de pilotes)");
        sb.AppendLine("  windows/pnputil-peripheriques-en-erreur.txt   pnputil /enum-devices /problem /deviceids");
        sb.AppendLine("  windows/setupapi.dev.log          fin du journal d'installation des pilotes de Windows");
        sb.AppendLine("  windows/strategies-pilotes.txt    stratégies (GPO, Intune, WSUS) qui concernent les pilotes, lues dans le registre");
        sb.AppendLine();

        sb.AppendLine("SECRETS — jamais inclus, que le diagnostic soit anonymisé ou non");
        sb.AppendLine("  - Jeton d'enrôlement de la console (server-token.dat, ServerToken) : ni sa valeur, ni sa longueur.");
        sb.AppendLine("  - Fichiers du dossier Quarantaine (anciens settings.json ou jetons, parfois en clair) : seuls leurs noms.");
        sb.AppendLine("  - Retirés de chaque fichier : en-têtes « Authorization: Bearer », propriétés JSON « token / password / secret »,");
        sb.AppendLine("    SPOKAPILOTE_ADMIN_TOKEN / SPOKAPILOTE_AGENT_TOKEN, « config set ServerToken <jeton> », paramètres d'URL");
        sb.AppendLine("    (token=, key=, sig=, password=...), identifiants dans une URL (https://utilisateur:mdp@...).");
        sb.AppendLine($"  Remplacements effectués : {secrets} (marqueur {SecretRedactor.Marker}).");
        sb.AppendLine();

        sb.AppendLine("ANONYMISATION");
        if (!options.Anonymize)
        {
            sb.AppendLine("  Non demandée. Relancez avec l'option d'anonymisation (« spokapilote diagnostic --anonymize ») avant de");
            sb.AppendLine("  transmettre ce diagnostic hors de votre organisation.");
        }
        else
        {
            sb.AppendLine("  Chaque valeur est remplacée par un pseudonyme stable dans toute l'archive (le même poste s'appelle POSTE-1");
            sb.AppendLine("  dans tous les fichiers). La table de correspondance n'est écrite nulle part.");
            sb.AppendLine("  Remplacés :");
            sb.AppendLine("  - nom de l'ordinateur (NetBIOS et DNS), MachineGuid et UUID SMBIOS, numéros de série du PC et de la carte mère ;");
            sb.AppendLine("  - comptes locaux, nom complet, utilisateur courant, dossiers de profil (C:\\Users\\<nom>, y compris d'autres comptes) ;");
            sb.AppendLine("  - domaine Active Directory et suffixe DNS, machines de ces domaines et des domaines internes (.local, .lan, .corp...) ;");
            sb.AppendLine("  - adresses MAC (cartes réseau, adresses Bluetooth des identifiants de périphériques), IPv6, IPv4 (voir ci-dessous) ;");
            sb.AppendLine("  - console centrale, serveur WSUS, hôte de la politique, serveurs des chemins UNC (\\\\serveur\\partage), hôte de");
            sb.AppendLine("    toute URL qui n'est pas un domaine public d'éditeur (microsoft.com, dell.com, hp.com, lenovo.com, nvidia.com...) ;");
            sb.AppendLine("  - adresses e-mail, SID de domaine ou de poste (S-1-5-21-…, le numéro de compte final est gardé), numéros de");
            sb.AppendLine("    série des périphériques USB et des disques USB dans les identifiants d'instance.");
            sb.AppendLine("  IPv4 : remplacées si elles appartiennent au poste (cartes, passerelle, DNS, DHCP), si elles sont privées (10/8,");
            sb.AppendLine("  172.16/12, 192.168/16, 169.254/16, 100.64/10) ou citées comme une adresse (URL, \\\\, « :port », « /masque »,");
            sb.AppendLine("  après « IP », « adresse », « serveur »...). Un numéro de version de pilote de même forme (« 22.200.0.6 ») est");
            sb.AppendLine("  conservé quand il suit « version », « v » ou la date du pilote.");
            sb.AppendLine("  NON remplacés (utiles au diagnostic, non identifiants) : fabricant, modèle, référence SKU, version du BIOS,");
            sb.AppendLine("  version et build de Windows, identifiants matériels (PCI\\VEN_…&DEV_…), noms et versions des pilotes, dates,");
            sb.AppendLine("  domaines publics des sources officielles, chemins système (C:\\Windows\\...).");
            sb.AppendLine("  Limites connues : un nom de machine ou de personne cité librement dans un message (sans être un compte de ce");
            sb.AppendLine("  poste, un serveur d'URL ou de chemin UNC), un nom d'hôte public hors URL, une adresse IPv4 publique citée sans");
            sb.AppendLine("  contexte, et les numéros de série d'autres périphériques (moniteurs, disques internes) ne sont pas reconnus.");
            if (pseudonyms.Count > 0)
            {
                sb.AppendLine("  Valeurs distinctes remplacées dans cette archive :");
                foreach (var (kind, count) in pseudonyms.OrderBy(kv => kv.Key))
                    sb.AppendLine($"    {count,4} {DiagnosticAnonymizer.Describe(kind)} ({DiagnosticAnonymizer.Label(kind)}-n)");
            }
        }
        sb.AppendLine();

        sb.AppendLine("TAILLE");
        sb.AppendLine($"  Au plus {options.MaxArchiveBytes / 1048576} Mo de texte ; un fichier de plus de {options.MaxFileBytes / 1048576} Mo, et les journaux au-delà de {options.MaxLogBytes / 1048576} Mo au total,");
        sb.AppendLine("  sont tronqués par le début (les lignes les plus récentes sont gardées, un marqueur l'indique).");
        sb.AppendLine($"  Cette archive : {entries.Count + 2} fichier(s), {FormatSize(entries.Sum(e => e.Bytes))} de texte" +
                      $"{(entries.Any(e => e.Truncated) ? $", {entries.Count(e => e.Truncated)} tronqué(s)" : "")}{(omitted.Count > 0 ? $", {omitted.Count} omis" : "")}.");
        sb.AppendLine();

        sb.AppendLine("NON COLLECTÉ OU INCOMPLET");
        if (notes.Count == 0) sb.AppendLine("  Rien : tout a pu être collecté.");
        foreach (var n in notes) sb.AppendLine($"  - {n}");
        if (!header.Elevated)
            sb.AppendLine("  Pour un diagnostic complet, relancez depuis une console administrateur (ou « Redémarrer en administrateur »).");
        return sb.ToString();
    }
}

/// <summary>En-tête du README : produit, version, conditions de la collecte.</summary>
public sealed record DiagnosticHeader(string Product, string Version, bool Elevated, bool Portable);
