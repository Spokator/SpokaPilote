using System.Text.Json;
using SpokaPilote.Core.Engine;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Online;

namespace SpokaPilote.Cli;

/// <summary>Console centrale SpokaPilote Server : envoi des rapports et commande « spokapilote server ».</summary>
internal static partial class Program
{
    /// <summary>
    /// Après « scan » / « install » : envoie le rapport à la console centrale si ServerUrl est configuré.
    /// Un échec n'est jamais bloquant (le code de sortie de l'analyse ou de l'installation est conservé).
    /// </summary>
    private static async Task UploadToServerAsync(Args a, Settings settings, ScanResult scan, IReadOnlyList<InstallOutcome>? outcomes, CancellationToken ct)
    {
        if (!ServerClient.IsConfigured(settings) || a.Flag("no-upload")) return;
        try
        {
            var client = new ServerClient(settings);
            _lastUpload = await client.UploadReportAsync(ScanReport.From(scan, outcomes), ct);
            WriteLine($"Rapport envoyé à la console centrale ({client.BaseUri.Authority}).", ConsoleColor.Gray);
        }
        catch (ServerException ex)
        {
            _lastUploadError = ex.Message;
            WriteLine($"⚠ Rapport non envoyé à la console centrale : {ex.Message}", ConsoleColor.Yellow);
            WriteLine($"  Sans conséquence sur l'analyse ; le rapport local reste dans {AppPaths.Reports}.", ConsoleColor.DarkGray);
            // Niveau Info : consigné dans le journal sans répéter le message déjà affiché en console.
            Log.Info($"Envoi du rapport à la console centrale impossible : {ex.Message}");
        }
    }

    private static async Task<int> ServerAsync(Args a, CancellationToken ct)
    {
        var sub = a.Positional(0) ?? "status";
        return sub switch
        {
            "status" or "etat" or "test" => await ServerStatusAsync(a, ct),
            "upload" or "envoyer" => await ServerUploadAsync(a, ct),
            _ => ServerUsage(),
        };
    }

    private static int ServerUsage()
    {
        WriteLine("Usage : spokapilote server status                         teste l'adresse et le jeton de la console centrale", ConsoleColor.Yellow);
        WriteLine("        spokapilote server upload <rapport.json|dossier>  envoie des rapports existants (ex. \\\\srv\\rapports)", ConsoleColor.Yellow);
        WriteLine("Enrôlement : spokapilote config set ServerUrl https://...  puis  spokapilote config set ServerToken <jeton>", ConsoleColor.Gray);
        return ExitUsage;
    }

    /// <summary>« spokapilote server status » : adresse, certificat, jeton, documents publiés.</summary>
    private static async Task<int> ServerStatusAsync(Args a, CancellationToken ct)
    {
        var settings = LoadSettings(a);
        if (!ServerClient.IsConfigured(settings))
        {
            WriteLine("Aucune console centrale configurée sur ce poste.", ConsoleColor.Yellow);
            return ServerUsage();
        }

        ServerClient client;
        try
        {
            client = new ServerClient(settings);
        }
        catch (ServerException ex)
        {
            WriteLine(ex.Message, ConsoleColor.Red);
            return ExitError;
        }

        WriteLine($"Console centrale : {client.BaseUri}", ConsoleColor.White);
        var status = await client.TestAsync(ct);
        WriteLine($"  {(status.Reachable ? "✓" : "✗")} Joignable{(status.ServerVersion is null ? "" : $" (SpokaPilote Server {status.ServerVersion})")}",
            status.Reachable ? ConsoleColor.Green : ConsoleColor.Red);
        if (status.Reachable)
            WriteLine($"  {(status.Authorized ? "✓" : "✗")} Jeton {(status.Authorized ? "accepté" : "refusé ou absent")}",
                status.Authorized ? ConsoleColor.Green : ConsoleColor.Red);
        WriteLine($"  {status.Message}", status.Authorized && status.Access == "agent" ? ConsoleColor.Gray : ConsoleColor.Yellow);
        if (!status.Authorized) return ExitError;

        // Documents publiés par l'IT : simple présence (le contenu est exploité par l'analyse et les imprimantes).
        foreach (var (label, absent, present, fetch) in new (string, string, string, Func<CancellationToken, Task<string?>>)[]
                 {
                     ("Politique de pilotes", "aucune publiée", "publiée", client.GetPolicyJsonAsync),
                     ("Profil d'imprimantes", "aucun publié", "publié", client.GetPrinterProfileJsonAsync),
                 })
        {
            try
            {
                var json = await fetch(ct);
                WriteLine($"  · {label} : {(json is null ? absent : $"{present} ({json.Length:N0} caractères)")}", ConsoleColor.Gray);
            }
            catch (ServerException ex)
            {
                WriteLine($"  ⚠ {label} : {ex.Message}", ConsoleColor.Yellow);
            }
        }
        await CacheStatusAsync(settings, ct);
        await UpdateRelayStatusAsync(settings, client, ct);
        return ExitOk;
    }

    /// <summary>Lignes « Mises à jour » de « server status » : source configurée et relais de la console (consoles 4.2).</summary>
    private static async Task UpdateRelayStatusAsync(Settings settings, ServerClient client, CancellationToken ct)
    {
        WriteLine($"  · Source des mises à jour : {UpdateChecker.DescribeSource(settings)}", ConsoleColor.Gray);
        try
        {
            var answer = await client.GetUpdateReleaseAsync(AppIdentity.Current.ProductName.ToLowerInvariant(), ct);
            if (answer.Status != RelayStatus.Ok || answer.Json is null)
            {
                WriteLine($"  · Relais des mises à jour : indisponible ({answer.Message}) — vérification directe auprès de GitHub", ConsoleColor.Gray);
                return;
            }
            using var doc = JsonDocument.Parse(answer.Json);
            var root = doc.RootElement;
            var tag = root.TryGetProperty("release", out var r) && r.ValueKind == JsonValueKind.Object && r.TryGetProperty("tag", out var t) ? t.GetString() : null;
            var checkedAt = root.TryGetProperty("checkedAt", out var c) && c.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(c.GetString(),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : (DateTimeOffset?)null;
            var stale = root.TryGetProperty("stale", out var s) && s.ValueKind == JsonValueKind.True;
            WriteLine($"  {(stale ? "⚠" : "✓")} Relais des mises à jour : dernière version {tag ?? "inconnue"}" +
                      (checkedAt is { } when ? $" (vérifiée sur GitHub le {when.ToLocalTime():dd/MM HH:mm})" : "") +
                      (stale ? " — GitHub injoignable depuis la console, information ancienne" : ""),
                stale ? ConsoleColor.Yellow : ConsoleColor.Green);
        }
        catch (Exception ex) when (ex is ServerException or JsonException)
        {
            WriteLine($"  ⚠ Relais des mises à jour : {ex.Message}", ConsoleColor.Yellow);
        }
    }

    /// <summary>Ligne « Cache de pilotes » de « server status » (consoles 4.0 et ultérieures).</summary>
    private static async Task CacheStatusAsync(Settings settings, CancellationToken ct)
    {
        var fr = System.Globalization.CultureInfo.GetCultureInfo("fr-FR");
        if (ConsoleCache.ParseMode(settings.UseConsoleCache) == ConsoleCacheMode.Off)
        {
            WriteLine("  · Cache de pilotes : non utilisé par ce poste (UseConsoleCache = off)", ConsoleColor.Gray);
            return;
        }
        if (ConsoleCache.From(settings) is not { } cache) return;
        var status = await cache.GetStatusAsync(ct);
        if (status is null)
        {
            WriteLine($"  · Cache de pilotes : indisponible ({cache.UnavailableReason ?? "console injoignable"}) — téléchargements directs", ConsoleColor.Gray);
            return;
        }
        if (!status.Enabled)
        {
            WriteLine("  · Cache de pilotes : désactivé sur la console — téléchargements directs", ConsoleColor.Gray);
            return;
        }
        var size = (status.SizeBytes / 1073741824.0).ToString("0.0", fr);
        var max = (status.MaxBytes / 1073741824.0).ToString("0.#", fr);
        var ratio = status.HitRatio is { } r ? $", {Math.Round(r * 100).ToString("0", fr)} % de réussite" : ", aucune demande pour l'instant";
        var saved = status.BytesSaved > 0 ? $", {(status.BytesSaved / 1073741824.0).ToString("0.0", fr)} Go évités" : "";
        WriteLine($"  ✓ Cache de pilotes : actif, {size} Go sur {max}{ratio}{saved}" +
                  (status.Catalogs && settings.ConsoleCacheCatalogs ? " ; catalogues relayés" : " ; catalogues en direct"),
            ConsoleColor.Green);
        if (status.DiskGuardActive)
            WriteLine("  ⚠ Cache de pilotes : espace disque insuffisant sur la console, plus aucun nouveau fichier n'est mis en cache", ConsoleColor.Yellow);
    }

    /// <summary>« spokapilote server upload » : reprise de rapports JSON existants (fichier ou dossier, ex. un partage --output-dir).</summary>
    private static async Task<int> ServerUploadAsync(Args a, CancellationToken ct)
    {
        var target = a.Positional(1);
        if (target is null) return ServerUsage();
        var settings = LoadSettings(a);
        ServerClient client;
        try
        {
            client = new ServerClient(settings);
        }
        catch (ServerException ex)
        {
            WriteLine(ex.Message, ConsoleColor.Red);
            return ExitError;
        }

        var files = Directory.Exists(target)
            ? Directory.GetFiles(target, "*.json", SearchOption.AllDirectories)
            : File.Exists(target) ? [target] : [];
        if (files.Length == 0)
        {
            WriteLine($"Aucun rapport JSON trouvé : {target}", ConsoleColor.Yellow);
            return ExitError;
        }

        WriteLine($"Envoi vers {client.BaseUri} :", ConsoleColor.White);
        int sent = 0, failed = 0, ignored = 0;
        foreach (var file in files)
        {
            ScanReport report;
            try
            {
                report = ScanReport.Load(file);
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or IOException)
            {
                ignored++;
                Log.Debug($"Ignoré ({file}) : {ex.Message}");
                continue;
            }
            try
            {
                var result = await client.UploadReportAsync(report, ct);
                sent++;
                WriteLine($"  ✓ {result.Machine} ({report.Timestamp:dd/MM/yyyy HH:mm}) — {Path.GetFileName(file)}", ConsoleColor.Gray);
            }
            catch (ServerException ex)
            {
                failed++;
                WriteLine($"  ✗ {Path.GetFileName(file)} : {ex.Message}", ConsoleColor.Red);
                // Jeton refusé ou console injoignable : inutile d'insister sur les fichiers suivants.
                if (ex.StatusCode is null or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden) break;
            }
        }
        WriteLine($"{sent} rapport(s) envoyé(s){(failed > 0 ? $", {failed} en échec" : "")}{(ignored > 0 ? $", {ignored} fichier(s) ignoré(s) (pas un rapport SpokaPilote complet)" : "")}.",
            failed > 0 ? ConsoleColor.Yellow : sent > 0 ? ConsoleColor.Green : ConsoleColor.Yellow);
        return sent == 0 ? ExitError : failed > 0 ? ExitPartial : ExitOk;
    }
}
