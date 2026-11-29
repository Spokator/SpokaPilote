using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Policy;

namespace SpokaPilote.Core.Diagnostics;

/// <summary>
/// Ce que le diagnostic lit, et comment : chemins des données (selon <see cref="AppLayout"/>) et sondes du système
/// (commandes, registre, tâches, console). <see cref="DiagnosticProbes.ForThisPc"/> donne celui du poste ; les tests en
/// construisent un de toutes pièces (dossiers temporaires, sondes simulées).
/// </summary>
public sealed class DiagnosticEnvironment
{
    public required string Product { get; init; }
    public required string ProductVersion { get; init; }
    public required AppLayout Layout { get; init; }
    public bool IsElevated { get; init; }
    public required string ComputerName { get; init; }
    public Settings Settings { get; init; } = new();
    /// <summary>Dossiers de journaux (libellé dans l'archive, chemin), du poste puis de l'utilisateur.</summary>
    public IReadOnlyList<(string Label, string Path)> LogFolders { get; init; } = [];
    /// <summary>Dossiers des rapports d'analyse enregistrés (le plus récent est inclus).</summary>
    public IReadOnlyList<string> ReportFolders { get; init; } = [];
    public string? HistoryFolder { get; init; }
    /// <summary>Caches de la politique (libellé, chemin).</summary>
    public IReadOnlyList<(string Label, string Path)> PolicyCaches { get; init; } = [];
    /// <summary>Caches des décisions de diffusion (libellé, chemin).</summary>
    public IReadOnlyList<(string Label, string Path)> RolloutCaches { get; init; } = [];
    public string? ReferenceListCache { get; init; }
    public required string SettingsFile { get; init; }
    public string? TokenFile { get; init; }
    public string? QuarantineMarker { get; init; }
    public string? QuarantineFolder { get; init; }
    public string? SetupApiLog { get; init; }
    public AnonymizationSeeds Seeds { get; init; } = new();
    /// <summary>Valeurs exactes à retirer de tous les fichiers (jeton de la console...).</summary>
    public List<string> Secrets { get; init; } = new();
    /// <summary>Résumé du système (systeme.txt, hors emplacements des données ajoutés par le collecteur).</summary>
    public Func<CancellationToken, Task<string>>? SystemSummary { get; init; }
    public Func<CancellationToken, Task<string>>? ScheduledTasks { get; init; }
    public Func<CancellationToken, Task<string>>? ConsoleCheck { get; init; }
    public Func<CancellationToken, Task<string>>? DriverPolicies { get; init; }
    /// <summary>pnputil avec ces arguments : (code de sortie, sortie décodée).</summary>
    public Func<string, CancellationToken, Task<(int ExitCode, string Output)>>? PnpUtil { get; init; }
}

/// <summary>
/// Rassemble les fichiers d'un diagnostic. Lecture seule : rien n'est installé, créé ni modifié (hors l'archive). Une
/// source absente ou illisible n'empêche jamais l'export : elle est signalée dans le README (« non collecté »).
/// </summary>
public static class DiagnosticCollector
{
    private static readonly JsonSerializerOptions JsonOut = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonDocumentOptions JsonIn = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public static async Task<(List<DiagnosticFile> Files, List<string> Notes)> CollectAsync(DiagnosticEnvironment env, DiagnosticOptions options,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var files = new List<DiagnosticFile>();
        var notes = new List<string>();
        var adminNote = env.IsElevated ? "" : " (droits administrateur nécessaires)";
        if (!env.IsElevated)
            notes.Add("Exécution non élevée : l'état des tâches planifiées (compte SYSTEM), le contenu du dossier Quarantaine et le test du " +
                      "jeton de la console (jeton lisible des seuls administrateurs) peuvent manquer.");

        progress?.Report("Résumé du système...");
        files.Add(new DiagnosticFile { Path = "systeme.txt", Content = await SystemTextAsync(env, notes, ct), Source = "inventaire du poste", Priority = 0 });

        progress?.Report("Configuration...");
        files.Add(SettingsFile(env, notes));
        files.Add(new DiagnosticFile { Path = "configuration/politique.txt", Content = PolicySummary(env), Source = "caches de la politique", Priority = 1 });
        files.Add(new DiagnosticFile { Path = "configuration/diffusion.txt", Content = RolloutSummary(env), Source = "caches des décisions de diffusion", Priority = 1 });
        files.Add(new DiagnosticFile { Path = "configuration/quarantaine.txt", Content = QuarantineSummary(env, notes, adminNote), Source = env.QuarantineFolder ?? "", Priority = 1 });

        progress?.Report("Tâches planifiées...");
        files.Add(await ProbeAsync("configuration/taches-planifiees.txt", "schtasks / Get-ScheduledTaskInfo", env.ScheduledTasks, notes, ct, 1));
        progress?.Report("Test de la console centrale...");
        files.Add(await ProbeAsync("configuration/console.txt", "test de connexion à la console", env.ConsoleCheck, notes, ct, 1));
        progress?.Report("Stratégies de pilotes (registre)...");
        files.Add(await ProbeAsync("windows/strategies-pilotes.txt", @"HKLM\SOFTWARE\Policies (lecture)", env.DriverPolicies, notes, ct, 1));

        progress?.Report("Historique des interventions...");
        if (HistorySummary(env, notes) is { } history) files.Add(history);

        progress?.Report("Rapports d'analyse...");
        if (LatestReport(env, options, notes) is { } report) files.Add(report);
        if (options.ScanJson is { } scanJson)
            files.Add(new DiagnosticFile { Path = "rapports/analyse-du-diagnostic.json", Content = scanJson, IsJson = true, Source = options.ScanLabel ?? "analyse lancée pour ce diagnostic", Priority = 3 });

        progress?.Report("Magasin de pilotes et périphériques en erreur (pnputil)...");
        files.Add(await PnpUtilAsync(env, "/enum-drivers", "windows/pnputil-pilotes.txt", options, notes, ct));
        files.Add(await PnpUtilAsync(env, "/enum-devices /problem /deviceids", "windows/pnputil-peripheriques-en-erreur.txt", options, notes, ct));

        progress?.Report("Journaux...");
        files.AddRange(Logs(env, options, notes));

        progress?.Report("Journal d'installation des pilotes de Windows...");
        if (env.SetupApiLog is { } setupApi)
        {
            var (text, truncated, error) = ReadTail(setupApi, options.SetupApiTailBytes);
            if (text is not null)
                files.Add(new DiagnosticFile { Path = "windows/setupapi.dev.log", Content = text, Truncated = truncated, Source = setupApi, Priority = 7 });
            else notes.Add($"Journal d'installation des pilotes de Windows ({setupApi}) : {error}");
        }

        foreach (var secret in QuarantineSecrets(env)) env.Secrets.Add(secret);
        return (files, notes);
    }

    // ------------------------------------------------------------------ système et emplacements

    private static async Task<string> SystemTextAsync(DiagnosticEnvironment env, List<string> notes, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{env.Product} {env.ProductVersion}");
        sb.AppendLine($"Diagnostic du {DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss", Fr)} (UTC{DateTimeOffset.Now:zzz})");
        sb.AppendLine($"Exécution             : {(env.IsElevated ? "élevée (administrateur)" : "non élevée")}");
        sb.AppendLine();
        if (env.SystemSummary is not null)
        {
            try
            {
                sb.AppendLine((await env.SystemSummary(ct).ConfigureAwait(false)).TrimEnd());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                notes.Add($"Inventaire du système incomplet : {ex.Message}");
            }
            sb.AppendLine();
        }
        var l = env.Layout;
        sb.AppendLine("EMPLACEMENTS DES DONNÉES");
        sb.AppendLine($"Mode                  : {l.Mode switch { DataLocationMode.Portable => "portable (clé USB)", DataLocationMode.Override => "SPOKAPILOTE_HOME (redirection)", _ => "version installée" }}");
        sb.AppendLine($"Copie portable        : {(l.IsPortable ? $"oui ({l.PortableHome})" : "non")}");
        sb.AppendLine($"Données communes      : {l.Root}{Exists(l.Root)}");
        if (!string.Equals(l.MachineRoot, l.Root, StringComparison.OrdinalIgnoreCase)) sb.AppendLine($"Données du poste      : {l.MachineRoot}{Exists(l.MachineRoot)}");
        if (l.UserRoot is not null) sb.AppendLine($"Écritures (non élevé) : {l.UserRoot}{Exists(l.UserRoot)}");
        sb.AppendLine($"Configuration         : {env.SettingsFile}{Exists(env.SettingsFile, file: true)}");
        var token = env.TokenFile is not null && File.Exists(env.TokenFile);
        var portableToken = !string.IsNullOrWhiteSpace(env.Settings.ServerToken);
        sb.AppendLine($"Jeton de la console   : {(token ? "enregistré (server-token.dat présent, jamais exporté)" : portableToken ? "défini (jamais exporté)" : "aucun")}");
        sb.AppendLine($"Console centrale      : {(string.IsNullOrWhiteSpace(env.Settings.ServerUrl) ? "non configurée" : env.Settings.ServerUrl)}");
        return sb.ToString();
    }

    private static string Exists(string path, bool file = false) =>
        (file ? File.Exists(path) : Directory.Exists(path)) ? "" : " (absent)";

    /// <summary>settings.json tel qu'il est sur le disque, jeton remplacé (sans indiquer sa longueur).</summary>
    private static DiagnosticFile SettingsFile(DiagnosticEnvironment env, List<string> notes)
    {
        var file = new DiagnosticFile { Path = "configuration/settings.json", Content = "{}", IsJson = true, Source = env.SettingsFile, Priority = 1 };
        if (!File.Exists(env.SettingsFile))
        {
            file.Content = "{ \"_diagnostic\": \"aucun settings.json : valeurs par défaut\" }";
            return file;
        }
        string raw;
        try
        {
            raw = ReadAllShared(env.SettingsFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"Configuration ({env.SettingsFile}) illisible : {ex.Message}");
            file.Content = "{ \"_diagnostic\": \"settings.json illisible\" }";
            return file;
        }
        try
        {
            if (JsonNode.Parse(raw, documentOptions: JsonIn) is JsonObject obj)
            {
                MaskSecrets(obj);
                file.Content = obj.ToJsonString(JsonOut);
                return file;
            }
        }
        catch (JsonException ex)
        {
            notes.Add($"Configuration ({env.SettingsFile}) : JSON invalide ({ex.Message}) ; incluse en texte, secrets retirés.");
        }
        return new DiagnosticFile { Path = "configuration/settings.txt", Content = raw, Source = env.SettingsFile, Priority = 1 };
    }

    /// <summary>Propriétés « token / password / secret... » : valeur remplacée par le marqueur, quelle que soit sa forme.</summary>
    internal static void MaskSecrets(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj.ToList())
                {
                    if (SecretRedactor.IsSecretName(key))
                    {
                        if (value is null || (value is JsonValue v && v.GetValueKind() == JsonValueKind.String && string.IsNullOrWhiteSpace(v.GetValue<string>()))) continue;
                        obj[key] = SecretRedactor.Marker;
                    }
                    else MaskSecrets(value);
                }
                break;
            case JsonArray array:
                foreach (var item in array) MaskSecrets(item);
                break;
        }
    }

    // ------------------------------------------------------------------ politique, diffusion, quarantaine

    private static string PolicySummary(DiagnosticEnvironment env)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Source configurée (PolicySource) : {env.Settings.PolicySource ?? (string.IsNullOrWhiteSpace(env.Settings.ServerUrl) ? "aucune" : "console centrale (api/policy)")}");
        foreach (var (label, path) in env.PolicyCaches)
        {
            sb.AppendLine();
            sb.AppendLine($"[{label}] {path}");
            if (!File.Exists(path)) { sb.AppendLine("  absent"); continue; }
            try
            {
                var node = JsonNode.Parse(ReadAllShared(path), documentOptions: JsonIn);
                sb.AppendLine($"  origine      : {node?["origin"]?.GetValue<string>()}");
                sb.AppendLine($"  enregistrée  : {node?["savedAt"]?.ToString()}");
                var content = node?["content"]?.GetValue<string>() ?? "";
                sb.AppendLine($"  taille       : {content.Length:N0} caractères");
                var parsed = DriverPolicy.Parse(content);
                if (parsed.Policy is { } p)
                {
                    sb.AppendLine($"  politique    : {p.DisplayName}");
                    var rules = p.Rules;
                    sb.AppendLine($"  règles       : {rules.Count} ({string.Join(", ", rules.GroupBy(r => (r.Action ?? "?").ToLowerInvariant()).Select(g => $"{g.Count()} {g.Key}"))})");
                    var rollout = rules.Count(r => r.Id?.StartsWith(PolicyRollout.RulePrefix, StringComparison.Ordinal) == true);
                    if (rollout > 0) sb.AppendLine($"  dont anneaux : {rollout}");
                    if (p.Rollout is { } r)
                        sb.AppendLine($"  diffusion    : anneau {r.RingLabel}{(r.RingCount > 0 ? $" ({r.RingPosition}/{r.RingCount})" : "")}, délai {r.DelayDays} j, " +
                                      $"{(r.Enabled ? "active" : "inactive")}{(r.Decisions ? ", décisions par proposition" : "")}{(r.Conservative ? ", poste non identifié (anneau prudent)" : "")}" +
                                      $"{(r.GeneratedAt is null ? "" : $", générée le {r.GeneratedAt}")}");
                }
                foreach (var e in parsed.Errors.Take(20)) sb.AppendLine($"  erreur       : {e}");
                foreach (var w in parsed.Warnings.Take(20)) sb.AppendLine($"  avertissement: {w}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                sb.AppendLine($"  illisible : {ex.Message}");
            }
        }
        if (env.ReferenceListCache is { } reference)
        {
            sb.AppendLine();
            sb.AppendLine($"[liste de référence des pilotes dangereux] {reference}");
            sb.AppendLine(File.Exists(reference) ? $"  copie du {File.GetLastWriteTime(reference).ToString("dd/MM/yyyy HH:mm", Fr)}" : "  pas de copie téléchargée : liste intégrée");
        }
        return sb.ToString();
    }

    private static string RolloutSummary(DiagnosticEnvironment env)
    {
        var sb = new StringBuilder();
        if (env.RolloutCaches.Count == 0) sb.AppendLine("Aucun cache de décisions de diffusion.");
        foreach (var (label, path) in env.RolloutCaches)
        {
            sb.AppendLine($"[{label}] {path}");
            if (!File.Exists(path)) { sb.AppendLine("  absent"); sb.AppendLine(); continue; }
            try
            {
                var node = JsonNode.Parse(ReadAllShared(path), documentOptions: JsonIn);
                sb.AppendLine($"  origine : {node?["origin"]?.GetValue<string>()}");
                var decisions = node?["decisions"] as JsonObject ?? new JsonObject();
                var rows = decisions.Select(kv => (Key: kv.Key, Status: kv.Value?["status"]?.GetValue<string>() ?? "?",
                    Reason: kv.Value?["reason"]?.GetValue<string>(), DecidedAt: kv.Value?["decidedAt"]?.ToString(), AvailableAt: kv.Value?["availableAt"]?.ToString())).ToList();
                sb.AppendLine($"  décisions : {rows.Count} ({string.Join(", ", rows.GroupBy(r => r.Status).Select(g => $"{g.Count()} {g.Key}"))})");
                if (rows.Count > 0)
                    sb.AppendLine($"  de {rows.Min(r => r.DecidedAt)} à {rows.Max(r => r.DecidedAt)}");
                foreach (var r in rows.Where(r => r.Status != RolloutDecision.Allowed).OrderByDescending(r => r.DecidedAt).Take(100))
                    sb.AppendLine($"  - {r.Status,-9} {r.Key}{(r.Reason is null ? "" : $" — {r.Reason}")}{(r.AvailableAt is null ? "" : $" (disponible le {r.AvailableAt})")}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                sb.AppendLine($"  illisible : {ex.Message}");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>Marqueur (sans secret) et NOMS des fichiers mis en quarantaine : leur contenu n'est jamais inclus.</summary>
    private static string QuarantineSummary(DiagnosticEnvironment env, List<string> notes, string adminNote)
    {
        var sb = new StringBuilder();
        if (env.Layout.Mode == DataLocationMode.Portable)
            return "Mode portable : aucune quarantaine sur la clé.\n";
        sb.AppendLine($"Marqueur : {env.QuarantineMarker}");
        if (env.QuarantineMarker is { } marker && File.Exists(marker))
        {
            try
            {
                var node = JsonNode.Parse(ReadAllShared(marker), documentOptions: JsonIn);
                MaskSecrets(node);
                sb.AppendLine(node?.ToJsonString(JsonOut));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                sb.AppendLine($"  illisible : {ex.Message}");
            }
        }
        else sb.AppendLine("  absent : aucune configuration en attente de restauration.");
        sb.AppendLine();
        sb.AppendLine($"Dossier : {env.QuarantineFolder}");
        sb.AppendLine("Contenu jamais inclus (d'anciens settings.json ou jetons peuvent y être en clair) : noms, tailles et dates seulement.");
        if (env.QuarantineFolder is not { } folder || !Directory.Exists(folder))
        {
            sb.AppendLine("  absent : rien n'a été mis en quarantaine.");
            return sb.ToString();
        }
        try
        {
            var count = 0;
            foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).OrderByDescending(f => f.LastWriteTime))
            {
                if (++count > 200) { sb.AppendLine("  … (liste limitée à 200 fichiers)"); break; }
                sb.AppendLine($"  {Path.GetRelativePath(folder, f.FullName),-60} {DiagnosticArchive.FormatSize(f.Length),10}  {f.LastWriteTime.ToString("dd/MM/yyyy HH:mm", Fr)}");
            }
            if (count == 0) sb.AppendLine("  vide.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            sb.AppendLine($"  illisible{adminNote} : {ex.Message}");
            notes.Add($"Contenu du dossier Quarantaine non listé{adminNote}.");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Jetons contenus dans la quarantaine (settings.json en clair, server-token.dat) : jamais inclus, mais retirés de tous
    /// les fichiers s'ils y apparaissent (journal, rapport...). Lus seulement si le processus y a accès (administrateur).
    /// </summary>
    private static IEnumerable<string> QuarantineSecrets(DiagnosticEnvironment env)
    {
        if (env.QuarantineFolder is not { } folder || !Directory.Exists(folder)) yield break;
        IEnumerable<FileInfo> candidates;
        try
        {
            candidates = new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Where(f => f.Length < 1024 * 1024).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var f in candidates)
        {
            string? secret = null;
            var values = new List<string>();
            try
            {
                if (f.Name.StartsWith(ConfigQuarantine.SettingsFileName, StringComparison.OrdinalIgnoreCase) &&
                    JsonNode.Parse(ReadAllShared(f.FullName), documentOptions: JsonIn) is JsonObject obj)
                    CollectSecretValues(obj, values);
                else if (f.Name.StartsWith(SecretStore.TokenFileName, StringComparison.OrdinalIgnoreCase))
                    secret = SecretStore.Decode(File.ReadAllBytes(f.FullName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
            {
                // illisible ou indéchiffrable : rien à retirer de plus
            }
            if (secret is not null) yield return secret;
            foreach (var v in values) yield return v;
        }
    }

    private static void CollectSecretValues(JsonNode? node, List<string> values)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                    if (SecretRedactor.IsSecretName(key) && value is JsonValue v && v.GetValueKind() == JsonValueKind.String) values.Add(v.GetValue<string>());
                    else CollectSecretValues(value, values);
                break;
            case JsonArray array:
                foreach (var item in array) CollectSecretValues(item, values);
                break;
        }
    }

    // ------------------------------------------------------------------ historique et rapports

    private static DiagnosticFile? HistorySummary(DiagnosticEnvironment env, List<string> notes)
    {
        if (env.HistoryFolder is not { } folder || !Directory.Exists(folder))
            return new DiagnosticFile { Path = "historique/interventions.json", Content = "[]", IsJson = true, Source = env.HistoryFolder ?? "", Priority = 2 };
        var list = new List<(DateTime Timestamp, JsonNode Node)>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
            {
                try
                {
                    var node = JsonNode.Parse(ReadAllShared(file), documentOptions: JsonIn);
                    if (node is not JsonObject obj) continue;
                    var ts = DateTime.TryParse(obj["Timestamp"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) ? t : File.GetLastWriteTime(file);
                    MaskSecrets(obj);
                    list.Add((ts, obj));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    notes.Add($"Entrée d'historique illisible : {Path.GetFileName(file)} ({ex.Message})");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notes.Add($"Historique ({folder}) illisible : {ex.Message}");
            return null;
        }
        var array = new JsonArray(list.OrderByDescending(x => x.Timestamp).Take(100).Select(x => x.Node).ToArray());
        if (list.Count > 100) notes.Add($"Historique : {list.Count} interventions, les 100 plus récentes incluses.");
        return new DiagnosticFile { Path = "historique/interventions.json", Content = array.ToJsonString(JsonOut), IsJson = true, Source = folder, Priority = 2 };
    }

    private static DiagnosticFile? LatestReport(DiagnosticEnvironment env, DiagnosticOptions options, List<string> notes)
    {
        FileInfo? latest = null;
        foreach (var folder in env.ReportFolders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var f in new DirectoryInfo(folder).EnumerateFiles("*.json"))
                    if (!f.Name.StartsWith("injection-", StringComparison.OrdinalIgnoreCase) && (latest is null || f.LastWriteTimeUtc > latest.LastWriteTimeUtc))
                        latest = f;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"Rapports ({folder}) illisibles : {ex.Message}");
            }
        }
        if (latest is null)
        {
            if (options.ScanJson is null) notes.Add("Aucun rapport d'analyse enregistré sur ce poste (lancez une analyse, ou « diagnostic --include-scan »).");
            return null;
        }
        var (text, truncated, error) = ReadTail(latest.FullName, options.MaxFileBytes);
        if (text is null)
        {
            notes.Add($"Dernier rapport ({latest.FullName}) illisible : {error}");
            return null;
        }
        return new DiagnosticFile
        {
            Path = "rapports/dernier-rapport.json", Content = text, IsJson = !truncated, Truncated = truncated, Priority = 3,
            Source = $"{latest.FullName} ({latest.LastWriteTime.ToString("dd/MM/yyyy HH:mm", Fr)})",
        };
    }

    // ------------------------------------------------------------------ commandes et sondes

    private static async Task<DiagnosticFile> ProbeAsync(string path, string source, Func<CancellationToken, Task<string>>? probe, List<string> notes, CancellationToken ct, int priority)
    {
        string content;
        if (probe is null) content = "Non disponible.";
        else
        {
            try
            {
                content = await probe(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                content = $"Non collecté : {ex.Message}";
                notes.Add($"{path} : {ex.Message}");
            }
        }
        return new DiagnosticFile { Path = path, Content = content, Source = source, Priority = priority };
    }

    private static async Task<DiagnosticFile> PnpUtilAsync(DiagnosticEnvironment env, string arguments, string path, DiagnosticOptions options, List<string> notes, CancellationToken ct)
    {
        var file = new DiagnosticFile { Path = path, Content = "", Source = $"pnputil {arguments}", Priority = 4 };
        if (env.PnpUtil is null) { file.Content = "Non disponible."; return file; }
        try
        {
            var (code, output) = await env.PnpUtil(arguments, ct).ConfigureAwait(false);
            file.Content = $"pnputil {arguments}  (code de sortie {code})\n\n{output}";
            if (code != 0) notes.Add($"pnputil {arguments} : code de sortie {code}{(env.IsElevated ? "" : " (certaines informations demandent les droits administrateur)")}.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            file.Content = $"Non collecté : {ex.Message}";
            notes.Add($"pnputil {arguments} : {ex.Message}");
        }
        if (Encoding.UTF8.GetByteCount(file.Content) > options.MaxFileBytes)
        {
            file.Content = DiagnosticArchive.TruncateStart(file.Content, options.MaxFileBytes);
            file.Truncated = true;
        }
        return file;
    }

    // ------------------------------------------------------------------ journaux

    private static List<DiagnosticFile> Logs(DiagnosticEnvironment env, DiagnosticOptions options, List<string> notes)
    {
        var files = new List<DiagnosticFile>();
        var since = (options.Now ?? DateTime.Now).AddDays(-options.EffectiveDays);
        var candidates = new List<(string Label, FileInfo File)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var older = 0;
        foreach (var (label, folder) in env.LogFolders)
        {
            if (!seen.Add(Path.GetFullPath(folder))) continue;
            try
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var f in new DirectoryInfo(folder).EnumerateFiles())
                {
                    if (!f.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase) && !f.Extension.Equals(".txt", StringComparison.OrdinalIgnoreCase)) continue;
                    if (f.LastWriteTime < since) { older++; continue; }
                    candidates.Add((label, f));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notes.Add($"Journaux « {label} » ({folder}) illisibles : {ex.Message}");
            }
        }
        if (candidates.Count == 0) notes.Add($"Aucun journal de moins de {options.EffectiveDays} jour(s).");

        var budget = options.MaxLogBytes;
        foreach (var (label, f) in candidates.OrderByDescending(c => c.File.LastWriteTimeUtc))
        {
            var limit = Math.Min(options.MaxFileBytes, budget);
            if (limit < DiagnosticArchive.MinimumUsefulBytes)
            {
                notes.Add($"Journal {label}/{f.Name} ({DiagnosticArchive.FormatSize(f.Length)}) omis : limite de taille des journaux atteinte.");
                continue;
            }
            var (text, truncated, error) = ReadTail(f.FullName, limit);
            if (text is null)
            {
                notes.Add($"Journal {f.FullName} illisible : {error}");
                continue;
            }
            budget -= Encoding.UTF8.GetByteCount(text);
            files.Add(new DiagnosticFile { Path = $"journaux/{label}/{f.Name}", Content = text, Truncated = truncated, Source = f.FullName, Priority = 6 });
        }
        if (older > 0) notes.Add($"{older} journal(aux) de plus de {options.EffectiveDays} jour(s) non inclus (option --days).");
        return files;
    }

    // ------------------------------------------------------------------ lecture

    internal static string ReadAllShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return TextDecoding.Decode(bytes);
    }

    /// <summary>
    /// Fin d'un fichier (au plus <paramref name="maxBytes"/> octets, coupée au début d'une ligne), lue sans le bloquer
    /// (journal ouvert par une autre exécution). Texte null et message en cas d'échec.
    /// </summary>
    internal static (string? Text, bool Truncated, string? Error) ReadTail(string path, long maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            if (length <= maxBytes)
            {
                var all = new byte[length];
                stream.ReadExactly(all);
                return (TextDecoding.Decode(all), false, null);
            }
            var keep = (int)Math.Max(0, maxBytes - 200);
            stream.Seek(length - keep, SeekOrigin.Begin);
            var tail = new byte[keep];
            stream.ReadExactly(tail);
            var start = 0;
            var newline = Array.IndexOf(tail, (byte)'\n', 0, Math.Min(4096, tail.Length));
            if (newline >= 0) start = newline + 1;
            var removed = length - keep + start;
            var marker = string.Format(Fr, "[… début tronqué : {0:N0} octets plus anciens retirés (limite de taille du diagnostic) …]\n", removed);
            return (marker + TextDecoding.Decode(tail.AsSpan(start).ToArray()), true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, false, ex is UnauthorizedAccessException ? "accès refusé (droits administrateur nécessaires ?)" : ex.Message);
        }
    }
}

/// <summary>Texte d'un fichier ou d'une sortie de commande Windows : UTF-8 / UTF-16 (avec ou sans BOM), sinon page de codes ANSI du poste.</summary>
public static class TextDecoding
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        // UTF-16 sans BOM (sortie de certains outils) : un octet nul sur deux.
        if (bytes.Length >= 8 && bytes[1] == 0 && bytes[3] == 0 && bytes[5] == 0 && bytes[0] != 0) return Encoding.Unicode.GetString(bytes);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Ansi.GetString(bytes);
        }
    }

    private static Encoding Ansi
    {
        get
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                return Encoding.Latin1;
            }
        }
    }
}
