using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpokaPilote.Core.Infrastructure;

namespace SpokaPilote.Core.Online;

public enum UpdateCheckStatus
{
    /// <summary>Aucune version plus récente.</summary>
    UpToDate,
    /// <summary>Version plus récente trouvée (<see cref="UpdateCheckResult.Update"/>) ; installable sauf si <see cref="UpdateInfo.TrustProblem"/>.</summary>
    Available,
    /// <summary>Réponse remise à plus tard (limite de l'API GitHub) : <see cref="UpdateCheckResult.RetryAt"/>.</summary>
    Deferred,
    /// <summary>Vérification impossible (source injoignable, mal configurée).</summary>
    Failed,
    /// <summary>Édition Microsoft Store : les mises à jour viennent du Store, aucune source n'est interrogée.</summary>
    ManagedByStore,
}

/// <summary>Résultat d'une vérification : état, mise à jour éventuelle et message prêt à afficher.</summary>
public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateInfo? Update, string Message)
{
    /// <summary>Dernière version publiée connue (même si elle n'est pas installable ici).</summary>
    public Version? LatestVersion { get; init; }
    /// <summary>Limitation : prochaine tentative utile.</summary>
    public DateTimeOffset? RetryAt { get; init; }
    /// <summary>Vérification automatique pas encore due : dernier résultat connu, sans requête.</summary>
    public bool FromCache { get; init; }
    /// <summary>Source utilisée (« GitHub », « console », « dossier \\srv\maj »...).</summary>
    public string Source { get; init; } = "";
    /// <summary>Version plus récente annoncée, mais aucune empreinte de confiance : rien ne sera téléchargé.</summary>
    public bool Blocked => Update?.TrustProblem is not null;
}

/// <summary>Réponse du relais des mises à jour de la console (GET /api/updates/{produit}).</summary>
public enum RelayStatus { Ok, Unavailable }

public sealed record RelayAnswer(RelayStatus Status, string? Json = null, string? Message = null);

/// <summary>Accès externes du moteur de mise à jour (remplaçables par les tests : jamais de vrai réseau).</summary>
internal sealed class UpdateEnvironment
{
    /// <summary>Client vers github.com / api.github.com, SANS redirection automatique (chaque saut est contrôlé).</summary>
    public required HttpClient GitHub { get; init; }
    /// <summary>Relais de la console (jeton d'enrôlement) ; null = pas de console utilisable par ce processus.</summary>
    public Func<string, CancellationToken, Task<RelayAnswer>>? Relay { get; init; }
    /// <summary>Lecture du SHA256SUMS d'un dossier interne (UNC, local ou HTTPS).</summary>
    public Func<string, CancellationToken, Task<string>>? ReadShareFile { get; init; }
    public TimeProvider Clock { get; init; } = TimeProvider.System;
    public Random Random { get; init; } = Random.Shared;
    /// <summary>Fichier d'état (cache de la dernière vérification) ; null = rien n'est gardé.</summary>
    public string? StatePath { get; init; }
    /// <summary>Éditeur de l'exécutable en cours s'il est signé (signature valide), sinon null.</summary>
    public Func<string?> RunningPublisher { get; init; } = () => null;
    public string Architecture { get; init; } = UpdateChecker.HostArchitecture;
    /// <summary>Délai d'une requête directe vers GitHub ; plus court en mode « console » (GitHub souvent injoignable).</summary>
    public TimeSpan GitHubTimeout { get; init; } = TimeSpan.FromSeconds(20);
}

/// <summary>
/// Moteur de vérification des mises à jour, pour toutes les sources (<see cref="UpdateSourceKind"/>). Règle de confiance :
/// la DÉCOUVERTE d'une version (quelle est la dernière ?) peut venir de n'importe où — au pire une source malveillante
/// cache une version ou en annonce une qui sera refusée ; l'EMPREINTE qui authentifie l'installeur ne vient que :
/// <list type="number">
/// <item>de GitHub, interrogé directement par le poste (page de la Release, hors limite de l'API, puis l'API) ;</item>
/// <item>du SHA256SUMS du dossier interne configuré par l'administrateur (<see cref="Settings.UpdateSource"/>) ;</item>
/// <item>à défaut, de rien : l'installeur doit alors être signé (Authenticode) par l'éditeur de la version en cours,
///   et déclarer le même produit et la version annoncée, plus récente (pas de rejeu d'un ancien installeur signé) ;</item>
/// <item>ou, par choix explicite (<see cref="UpdateSourceTrust.Console"/>), de la console.</item>
/// </list>
/// Sinon rien n'est téléchargé. Les octets, eux, peuvent passer par n'importe quel transport (cache de la console,
/// serveurs de GitHub, partage) : ils sont vérifiés avant d'être renommés, puis de nouveau sous verrou avant le lancement.
/// </summary>
internal sealed class UpdateService(UpdateSourceConfig config, AppIdentity identity, UpdateEnvironment env)
{
    private string Repository => identity.UpdateRepository;
    private DateTimeOffset Now => env.Clock.GetUtcNow();

    /// <summary>Nom du produit pour le relais de la console (« spokapilote », « spokaprint »).</summary>
    internal static string ProductKey(AppIdentity identity) => identity.ProductName.ToLowerInvariant();

    public async Task<UpdateCheckResult> CheckAsync(Version current, bool automatic, CancellationToken ct)
    {
        var state = LoadState();
        if (automatic && state.NextCheckAt is { } due && Now < due && state.Result is not null)
            return FromCached(state, current);

        UpdateCheckResult result;
        try
        {
            result = config.Kind switch
            {
                UpdateSourceKind.Share => await FromShareAsync(current, ct).ConfigureAwait(false),
                UpdateSourceKind.Console => await FromConsoleAsync(current, state, consoleOnly: true, ct).ConfigureAwait(false)
                                            ?? Failed("UpdateSource = console, mais aucune console n'est utilisable par ce processus " +
                                                      "(ServerUrl et jeton d'enrôlement : exécution administrateur ou SYSTEM)."),
                _ => await FromConsoleAsync(current, state, consoleOnly: false, ct).ConfigureAwait(false)
                     ?? await FromGitHubAsync(current, state, ct).ConfigureAwait(false),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or FormatException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            result = Failed(ex is OperationCanceledException ? "source des mises à jour trop lente (délai dépassé)" : ex.Message);
        }

        var interval = config.CheckInterval;
        // Étalement : les postes qui vérifient ensemble (démarrage à 9 h) ne reviennent pas ensemble.
        var jitter = TimeSpan.FromSeconds(env.Random.NextDouble() * Math.Min(interval.TotalSeconds / 4, TimeSpan.FromHours(4).TotalSeconds));
        state.CheckedAt = Now;
        // Limitation : retour dès la reprise (déjà étalée de 0 à 5 minutes, voir Spread), si elle précède l'échéance normale.
        state.NextCheckAt = result is { Status: UpdateCheckStatus.Deferred, RetryAt: { } retry } && retry < Now + interval
            ? retry
            : Now + interval + jitter;
        state.Result = new CachedResult
        {
            Status = result.Status,
            Message = result.Message,
            Latest = result.LatestVersion?.ToString(),
            RetryAt = result.RetryAt,
            Update = result.Update is { } u ? CachedUpdate.From(u) : null,
        };
        SaveState(state);
        return result with { Source = SourceLabel };
    }

    private string SourceLabel => config.Kind switch
    {
        UpdateSourceKind.Share => $"dossier {config.Location}",
        UpdateSourceKind.Console => "console",
        _ => env.Relay is null ? "GitHub" : "GitHub (par la console)",
    };

    private UpdateCheckResult FromCached(UpdateState state, Version current)
    {
        var cached = state.Result!;
        var update = cached.Update?.ToUpdateInfo();
        if (update is not null && Normalize(update.Version) <= Normalize(current))
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, $"{identity.ProductName} est à jour.") { FromCache = true, Source = SourceLabel };
        var latest = cached.Latest is { } l && Version.TryParse(l, out var v) ? v : null;
        return new UpdateCheckResult(cached.Status, update, cached.Message)
        {
            LatestVersion = latest, RetryAt = cached.RetryAt, FromCache = true, Source = SourceLabel,
        };
    }

    // ------------------------------------------------------------------ dossier interne

    private async Task<UpdateCheckResult> FromShareAsync(Version current, CancellationToken ct)
    {
        var location = config.Location!;
        if (env.ReadShareFile is null) return Failed("lecture du dossier interne indisponible");
        var sums = Sha256Sums.Parse(await env.ReadShareFile(Sha256Sums.FileName, ct).ConfigureAwait(false));
        var manifest = ReleaseManifest.FromShare(sums, identity.ProductName, env.Architecture, name => ShareFile(location, name), location);
        if (manifest is null)
            return Failed($"aucun installeur de {identity.ProductName} pour {env.Architecture} listé dans {Path.Combine(location, Sha256Sums.FileName)} " +
                          $"(noms attendus : {identity.ProductName}-Setup-X.Y.Z.exe, {identity.ProductName}-Installer-X.Y.Z-arm64.exe).");
        var update = UpdateChecker.Select(manifest, current, env.Architecture);
        if (update is null) return UpToDate(manifest.Version);
        return Available(update with { Origin = UpdateOrigin.Share, DigestSource = UpdateDigestSource.Share });
    }

    internal static string ShareFile(string location, string name) =>
        location.Contains("://", StringComparison.Ordinal) ? location + Uri.EscapeDataString(name) : Path.Combine(location, name);

    // ------------------------------------------------------------------ console (relais des Releases)

    /// <summary>
    /// Version annoncée par le relais de la console, empreinte confirmée selon les règles de confiance. Null : pas de
    /// relais utilisable (pas de console, console ancienne ou relais désactivé) — en mode « github », vérification directe.
    /// </summary>
    private async Task<UpdateCheckResult?> FromConsoleAsync(Version current, UpdateState state, bool consoleOnly, CancellationToken ct)
    {
        if (env.Relay is null) return null;
        RelayAnswer answer;
        try
        {
            answer = await env.Relay(ProductKey(identity), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ServerException or HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            if (consoleOnly) return Failed($"console injoignable ({ex.Message})");
            Log.Info($"Relais des mises à jour de la console indisponible ({ex.Message}) : vérification directe auprès de GitHub.");
            return null;
        }
        if (answer.Status != RelayStatus.Ok || answer.Json is null)
        {
            if (consoleOnly) return Failed($"relais des mises à jour de la console indisponible ({answer.Message ?? "console antérieure à 4.2 ou relais désactivé"}).");
            Log.Debug($"Relais des mises à jour indisponible ({answer.Message}) : vérification directe auprès de GitHub.");
            return null;
        }
        ReleaseManifest? manifest;
        string? problem;
        using (var doc = JsonDocument.Parse(answer.Json))
            manifest = ReleaseManifest.FromRelayJson(doc.RootElement, Repository, out problem);
        if (manifest is null)
        {
            Log.Warn($"⚠ Réponse du relais des mises à jour REFUSÉE : {problem}. Vérifiez l'intégrité de la console.");
            return consoleOnly ? Failed($"réponse du relais de la console refusée ({problem})") : null;
        }

        var update = UpdateChecker.Select(manifest, current, env.Architecture);
        if (update is null) return UpToDate(manifest.Version);
        return Available(await ConfirmAsync(update, state, consoleOnly, ct).ConfigureAwait(false));
    }

    /// <summary>
    /// Empreinte de confiance d'une version annoncée par la console (qui ne fait jamais foi seule) : GitHub directement,
    /// sinon signature de l'éditeur, sinon — choix explicite — l'empreinte de la console, sinon refus.
    /// </summary>
    private async Task<UpdateInfo> ConfirmAsync(UpdateInfo relayed, UpdateState state, bool consoleOnly, CancellationToken ct)
    {
        var name = Path.GetFileName(new Uri(relayed.DownloadUrl).AbsolutePath);
        var unconfirmed = relayed with
        {
            Sha256 = null, PortableSha256 = null, DigestSource = UpdateDigestSource.None, TransportSha256 = relayed.Sha256,
        };

        // Release déjà lue chez GitHub par ce poste (même contexte) : pas de nouvelle requête.
        var lookup = state.Confirmed is { } known && known.Tag == relayed.Tag &&
                     known.Assets.Any(a => a.Sha256 is not null && a.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ? new GitHubLookup(GitHubLookupStatus.Found, known)
            : await ReleaseByTagAsync(relayed.Tag, state, ct).ConfigureAwait(false);
        switch (lookup.Status)
        {
            case GitHubLookupStatus.Found:
            {
                var gh = lookup.Manifest!;
                var asset = gh.Assets.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (asset is null)
                {
                    Log.Warn($"⚠ La console annonce {name}, absent de la Release {relayed.Tag} sur GitHub : mise à jour refusée. Vérifiez l'intégrité de la console.");
                    return unconfirmed with { TrustProblem = $"{name} est annoncé par la console mais absent de la Release {relayed.Tag} sur GitHub : mise à jour refusée." };
                }
                if (asset.Sha256 is null)
                    return unconfirmed with { TrustProblem = $"GitHub n'annonce pas l'empreinte SHA-256 de {name} : mise à jour refusée. Voir {relayed.ReleaseUrl}." };
                if (relayed.Sha256 is not null && !relayed.Sha256.Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    Log.Warn($"⚠ Empreinte de {name} relayée par la console DIFFÉRENTE de celle publiée sur GitHub : seule celle de GitHub est retenue. " +
                             "Vérifiez l'intégrité de la console.");
                state.Confirmed = gh;
                var portable = relayed.PortableUrl is { } p
                    ? gh.Assets.FirstOrDefault(a => a.Name.Equals(Path.GetFileName(new Uri(p).AbsolutePath), StringComparison.OrdinalIgnoreCase))
                    : null;
                return relayed with
                {
                    Sha256 = asset.Sha256, Size = asset.Size, DigestSource = UpdateDigestSource.GitHub, TransportSha256 = null,
                    PortableSha256 = portable?.Sha256, PortableSize = portable?.Size ?? 0,
                };
            }
            case GitHubLookupStatus.NotFound:
                Log.Warn($"⚠ La console annonce la version {relayed.Tag}, introuvable sur GitHub : mise à jour refusée. Vérifiez l'intégrité de la console.");
                return unconfirmed with { TrustProblem = $"la version {relayed.Tag} annoncée par la console n'existe pas sur GitHub : mise à jour refusée." };
            default:
                break;
        }

        // GitHub injoignable (ou limité) : pas d'empreinte indépendante.
        if (env.RunningPublisher() is { } publisher)
        {
            Log.Info($"Version {relayed.Tag} : GitHub injoignable, l'installeur devra être signé par {publisher} (produit et version vérifiés).");
            return unconfirmed with { DigestSource = UpdateDigestSource.Signature };
        }
        if (config.Trust == UpdateSourceTrust.Console && relayed.Sha256 is not null)
        {
            Log.Info($"Version {relayed.Tag} : GitHub injoignable, empreinte de la console acceptée (UpdateSourceTrust = console).");
            return relayed with { DigestSource = UpdateDigestSource.Console };
        }
        var why = lookup.Status == GitHubLookupStatus.RateLimited ? "limite de l'API GitHub atteinte" : "GitHub injoignable depuis ce poste";
        return unconfirmed with
        {
            TrustProblem = $"la version {relayed.Version.ToString(3)} est annoncée par la console, mais son empreinte n'a pu être confirmée ni par GitHub " +
                           $"({why}) ni par une signature de l'éditeur (la version en cours n'est pas signée) : rien n'est téléchargé. Solutions : " +
                           "autoriser github.com depuis les postes, un dossier interne (UpdateSource = \\\\serveur\\partage\\..., avec SHA256SUMS), " +
                           "ou UpdateSourceTrust = console (l'empreinte de la console fait alors foi : voir docs/DEPLOIEMENT-ENTREPRISE.md).",
        };
    }

    // ------------------------------------------------------------------ GitHub directement

    private async Task<UpdateCheckResult> FromGitHubAsync(Version current, UpdateState state, CancellationToken ct)
    {
        // 1. Dernière version : redirection de https://github.com/<dépôt>/releases/latest (hors limite de l'API).
        var tag = await LatestTagFromWebAsync(state, ct).ConfigureAwait(false);
        if (tag is null)
        {
            // 2. Repli : API GitHub (limitée à 60 requêtes par heure et par adresse IP publique).
            var latest = await ApiAsync($"repos/{Repository}/releases/latest", state, useETag: true, ct).ConfigureAwait(false);
            switch (latest.Status)
            {
                case GitHubLookupStatus.Found:
                    var update = UpdateChecker.Select(latest.Manifest!, current, env.Architecture);
                    if (update is null) return UpToDate(latest.Manifest!.Version);
                    state.Confirmed = latest.Manifest;
                    return Available(update);
                case GitHubLookupStatus.NotFound:
                    return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, $"Aucune version publiée sur GitHub ({Repository}).");
                case GitHubLookupStatus.RateLimited:
                    return Deferred(null, state.ApiBackoffUntil);
                default:
                    return Failed("GitHub injoignable");
            }
        }
        var version = ReleaseManifest.ParseTag(tag)!;
        if (Normalize(version) <= Normalize(current)) return UpToDate(version);

        // 3. Version plus récente : ses fichiers et leurs empreintes (page de la Release, puis API).
        var lookup = state.Confirmed is { } known && known.Tag == tag
            ? new GitHubLookup(GitHubLookupStatus.Found, known)
            : await ReleaseByTagAsync(tag, state, ct).ConfigureAwait(false);
        switch (lookup.Status)
        {
            case GitHubLookupStatus.Found:
                var update = UpdateChecker.Select(lookup.Manifest!, current, env.Architecture);
                if (update is null)
                    return new UpdateCheckResult(UpdateCheckStatus.UpToDate, null,
                        $"La version {version.ToString(3)} ne publie pas d'installeur pour {env.Architecture}.") { LatestVersion = version };
                state.Confirmed = lookup.Manifest;
                return Available(update);
            case GitHubLookupStatus.RateLimited:
                return Deferred(version, Min(state.ApiBackoffUntil, state.WebBackoffUntil));
            default:
                return Failed($"version {version.ToString(3)} publiée, mais ses fichiers sont illisibles sur GitHub");
        }
    }

    internal enum GitHubLookupStatus { Found, NotFound, RateLimited, Unreachable }

    internal sealed record GitHubLookup(GitHubLookupStatus Status, ReleaseManifest? Manifest = null);

    /// <summary>Fichiers et empreintes d'une Release : page de la Release sur github.com (hors limite), sinon l'API.</summary>
    private async Task<GitHubLookup> ReleaseByTagAsync(string tag, UpdateState state, CancellationToken ct)
    {
        var page = await ReleasePageAsync(tag, state, ct).ConfigureAwait(false);
        if (page.Status == GitHubLookupStatus.Found) return page;
        // « Absente » seulement si l'API le confirme : une page 404 suivie d'une API limitée reste indéterminée. GitHub
        // injoignable : l'API ne l'est pas davantage, elle n'est pas essayée (ApiAsync).
        return await ApiAsync($"repos/{Repository}/releases/tags/{Uri.EscapeDataString(tag)}", state, useETag: false, ct).ConfigureAwait(false);
    }

    /// <summary>Requête réseau vers GitHub impossible (pas d'accès Internet) : pas de second essai pendant cette vérification.</summary>
    private bool _gitHubUnreachable;

    private async Task<GitHubLookup> ReleasePageAsync(string tag, UpdateState state, CancellationToken ct)
    {
        if (Now < state.WebBackoffUntil) return new GitHubLookup(GitHubLookupStatus.RateLimited);
        var url = new Uri($"https://{GitHubReleases.WebHost}/{Repository}/releases/expanded_assets/{Uri.EscapeDataString(tag)}");
        using var response = await SendAsync(url, null, ct).ConfigureAwait(false);
        if (response is null) return new GitHubLookup(GitHubLookupStatus.Unreachable);
        if (GitHubReleases.RateLimitedUntil(response, Now) is { } limited)
        {
            state.WebBackoffUntil = Spread(limited);
            return new GitHubLookup(GitHubLookupStatus.RateLimited);
        }
        if (response.StatusCode == HttpStatusCode.NotFound) return new GitHubLookup(GitHubLookupStatus.NotFound);
        if (response.StatusCode != HttpStatusCode.OK) return new GitHubLookup(GitHubLookupStatus.Unreachable);
        var html = await ReadLimitedAsync(response, 2 * 1024 * 1024, ct).ConfigureAwait(false);
        var manifest = ReleaseManifest.FromGitHubReleasePage(html, Repository, tag);
        // Page lue mais sans empreinte exploitable (mise en page différente) : l'API prend le relais.
        return manifest is not null && manifest.Assets.Any(a => a.Sha256 is not null)
            ? new GitHubLookup(GitHubLookupStatus.Found, manifest)
            : new GitHubLookup(GitHubLookupStatus.Unreachable);
    }

    /// <summary>Tag de la dernière Release d'après la redirection de github.com/&lt;dépôt&gt;/releases/latest ; null si illisible.</summary>
    private async Task<string?> LatestTagFromWebAsync(UpdateState state, CancellationToken ct)
    {
        if (Now < state.WebBackoffUntil) return null;
        var url = new Uri($"https://{GitHubReleases.WebHost}/{Repository}/releases/latest");
        using var response = await SendAsync(url, null, ct).ConfigureAwait(false);
        if (response is null) return null;
        if (GitHubReleases.RateLimitedUntil(response, Now) is { } limited)
        {
            var until = Spread(limited);
            state.WebBackoffUntil = until;
            Log.Info($"github.com limite les requêtes de cette adresse : prochaine vérification directe après {Local(until)}.");
            return null;
        }
        if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location) return null;
        var target = location.IsAbsoluteUri ? location : new Uri(url, location);
        var prefix = $"/{Repository}/releases/tag/";
        if (target.Scheme != Uri.UriSchemeHttps || !target.Host.Equals(GitHubReleases.WebHost, StringComparison.OrdinalIgnoreCase) ||
            !target.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var tag = Uri.UnescapeDataString(target.AbsolutePath[prefix.Length..]);
        return tag.Length is > 0 and <= 100 && !tag.Contains('/') && ReleaseManifest.ParseTag(tag) is not null ? tag : null;
    }

    /// <summary>
    /// API GitHub, avec reprise après limitation (403/429 : aucune requête avant l'heure de reprise annoncée) et, pour la
    /// dernière Release, requête conditionnelle (If-None-Match) : une réponse 304 évite de retransférer la Release, mais
    /// compte quand même dans la limite sans jeton (mesuré).
    /// </summary>
    private async Task<GitHubLookup> ApiAsync(string path, UpdateState state, bool useETag, CancellationToken ct)
    {
        if (Now < state.ApiBackoffUntil) return new GitHubLookup(GitHubLookupStatus.RateLimited);
        if (_gitHubUnreachable) return new GitHubLookup(GitHubLookupStatus.Unreachable);
        var url = new Uri($"https://{GitHubReleases.ApiHost}/{path}");
        var etag = useETag && state.ApiBody is not null ? state.ApiETag : null;
        using var response = await SendAsync(url, etag, ct).ConfigureAwait(false);
        if (response is null) return new GitHubLookup(GitHubLookupStatus.Unreachable);
        if (GitHubReleases.RateLimitedUntil(response, Now) is { } limited)
        {
            var until = Spread(limited);
            state.ApiBackoffUntil = until;
            Log.Info($"Limite de l'API GitHub atteinte pour cette adresse IP : pas de nouvel appel avant {Local(until)} (dernier résultat connu conservé).");
            return new GitHubLookup(GitHubLookupStatus.RateLimited);
        }
        string body;
        if (response.StatusCode == HttpStatusCode.NotModified && etag is not null) body = state.ApiBody!;
        else if (response.StatusCode == HttpStatusCode.NotFound) return new GitHubLookup(GitHubLookupStatus.NotFound);
        else if (response.StatusCode != HttpStatusCode.OK) return new GitHubLookup(GitHubLookupStatus.Unreachable);
        else
        {
            body = await ReadLimitedAsync(response, 1024 * 1024, ct).ConfigureAwait(false);
            if (useETag && response.Headers.ETag is { } tag)
            {
                state.ApiETag = tag.ToString();
                state.ApiBody = body;
            }
        }
        using var doc = JsonDocument.Parse(body);
        var manifest = ReleaseManifest.FromGitHubJson(doc.RootElement);
        return manifest is null ? new GitHubLookup(GitHubLookupStatus.NotFound) : new GitHubLookup(GitHubLookupStatus.Found, manifest);
    }

    /// <summary>GET sans suivre les redirections ; null si GitHub est injoignable (pas d'accès Internet, délai dépassé).</summary>
    private async Task<HttpResponseMessage?> SendAsync(Uri url, string? etag, CancellationToken ct)
    {
        if (_gitHubUnreachable) return null;
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (url.Host == GitHubReleases.ApiHost)
        {
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        }
        if (etag is not null && EntityTagHeaderValue.TryParse(etag, out var parsed)) request.Headers.IfNoneMatch.Add(parsed);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(env.GitHubTimeout);
        try
        {
            return await env.GitHub.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            _gitHubUnreachable = true;
            Log.Debug($"GitHub injoignable ({url.Host}) : {(ex is OperationCanceledException ? "délai dépassé" : ex.Message)}.");
            return null;
        }
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, int max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > max) throw new IOException($"réponse trop volumineuse ({response.RequestMessage?.RequestUri?.Host})");
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + n > max) throw new IOException($"réponse trop volumineuse ({response.RequestMessage?.RequestUri?.Host})");
            memory.Write(buffer, 0, n);
        }
        return System.Text.Encoding.UTF8.GetString(memory.GetBuffer(), 0, (int)memory.Length);
    }

    // ------------------------------------------------------------------ résultats

    private UpdateCheckResult UpToDate(Version? latest) =>
        new(UpdateCheckStatus.UpToDate, null, $"{identity.ProductName} est à jour.") { LatestVersion = latest };

    private static UpdateCheckResult Available(UpdateInfo update) =>
        new(UpdateCheckStatus.Available, update, update.TrustProblem ?? $"Nouvelle version disponible : {update.Version.ToString(3)}.")
        {
            LatestVersion = update.Version,
        };

    private UpdateCheckResult Deferred(Version? latest, DateTimeOffset? retryAt) =>
        new(UpdateCheckStatus.Deferred, null,
            (latest is null ? "" : $"Version {latest.ToString(3)} publiée ; ") +
            $"limite de GitHub atteinte pour cette adresse IP{(retryAt is { } r ? $", nouvel essai après {Local(r)}" : "")}. " +
            "Pour un parc derrière une même adresse IP, utilisez le relais de la console (voir docs/DEPLOIEMENT-ENTREPRISE.md).")
        {
            LatestVersion = latest, RetryAt = retryAt,
        };

    private static UpdateCheckResult Failed(string reason) =>
        new(UpdateCheckStatus.Failed, null, $"Vérification des mises à jour impossible : {reason.TrimEnd('.')}.");

    private static string Local(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.GetCultureInfo("fr-FR"));

    /// <summary>Reprise après limitation, plus 0 à 5 minutes au hasard : les postes d'un même site ne reviennent pas à la même seconde.</summary>
    private DateTimeOffset Spread(DateTimeOffset until) => until + TimeSpan.FromSeconds(env.Random.NextDouble() * 300);

    private static DateTimeOffset? Min(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a < b ? a : b;

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));

    // ------------------------------------------------------------------ état (cache de la dernière vérification)

    /// <summary>
    /// Dernière vérification, propre au processus : processus élevé ou SYSTEM → %ProgramData%\SpokaPilote\Cache\updates
    /// (dossier privé, Administrateurs et SYSTEM) ; interface non élevée → %LocalAppData%. Une empreinte gardée ici n'est
    /// réutilisée que par le même contexte : un utilisateur ne peut pas en glisser une aux tâches SYSTEM.
    /// </summary>
    internal sealed class UpdateState
    {
        public int Version { get; set; } = 1;
        public string? Key { get; set; }
        public DateTimeOffset? CheckedAt { get; set; }
        public DateTimeOffset? NextCheckAt { get; set; }
        public DateTimeOffset? ApiBackoffUntil { get; set; }
        public DateTimeOffset? WebBackoffUntil { get; set; }
        public string? ApiETag { get; set; }
        public string? ApiBody { get; set; }
        /// <summary>Dernière Release lue directement chez GitHub (empreintes de confiance) : évite de la relire tant qu'elle est la dernière.</summary>
        public ReleaseManifest? Confirmed { get; set; }
        public CachedResult? Result { get; set; }
    }

    internal sealed class CachedResult
    {
        public UpdateCheckStatus Status { get; set; }
        public string Message { get; set; } = "";
        public string? Latest { get; set; }
        public DateTimeOffset? RetryAt { get; set; }
        public CachedUpdate? Update { get; set; }
    }

    internal sealed class CachedUpdate
    {
        public string Version { get; set; } = "";
        public string Tag { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string ReleaseUrl { get; set; } = "";
        public long Size { get; set; }
        public string? Sha256 { get; set; }
        public string? PortableUrl { get; set; }
        public long PortableSize { get; set; }
        public string? PortableSha256 { get; set; }
        public UpdateOrigin Origin { get; set; }
        public UpdateDigestSource DigestSource { get; set; }
        public string? TransportSha256 { get; set; }
        public string? TrustProblem { get; set; }

        public static CachedUpdate From(UpdateInfo u) => new()
        {
            Version = u.Version.ToString(), Tag = u.Tag, DownloadUrl = u.DownloadUrl, ReleaseUrl = u.ReleaseUrl, Size = u.Size, Sha256 = u.Sha256,
            PortableUrl = u.PortableUrl, PortableSize = u.PortableSize, PortableSha256 = u.PortableSha256, Origin = u.Origin,
            DigestSource = u.DigestSource, TransportSha256 = u.TransportSha256, TrustProblem = u.TrustProblem,
        };

        public UpdateInfo? ToUpdateInfo() => System.Version.TryParse(Version, out var v)
            ? new UpdateInfo(v, Tag, DownloadUrl, ReleaseUrl, "", Size, Sha256)
            {
                PortableUrl = PortableUrl, PortableSize = PortableSize, PortableSha256 = PortableSha256, Origin = Origin,
                DigestSource = DigestSource, TransportSha256 = TransportSha256, TrustProblem = TrustProblem,
            }
            : null;
    }

    private static readonly JsonSerializerOptions StateJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private UpdateState LoadState()
    {
        var fresh = new UpdateState { Key = StateKey };
        if (env.StatePath is not { } path || !File.Exists(path)) return fresh;
        try
        {
            // Processus élevé : fichier écrit par un administrateur ou SYSTEM uniquement (dossier privé).
            if (!DataProtection.IsTrustedForElevatedUse(path)) return fresh;
            var state = JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(path), StateJson);
            // Source, dépôt ou confiance changés : rien du dernier résultat n'est réutilisé.
            return state is not null && state.Key == StateKey ? state : fresh;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return fresh;
        }
    }

    private void SaveState(UpdateState state)
    {
        if (env.StatePath is not { } path) return;
        try
        {
            DataProtection.WriteTextAtomically(path, JsonSerializer.Serialize(state, StateJson));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"État des mises à jour non enregistré ({path}) : {ex.Message}");
        }
    }

    private string StateKey => $"{config.Key}|{Repository.ToLowerInvariant()}|{env.Architecture}";
}
