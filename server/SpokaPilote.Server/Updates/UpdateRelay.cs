using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Server.Cache;
using SpokaPilote.Server.Security;

namespace SpokaPilote.Server.Updates;

/// <summary>Réglages du relais des mises à jour (variables d'environnement).</summary>
public sealed class UpdateRelayOptions
{
    /// <summary>SPOKAPILOTE_UPDATE_RELAY (défaut true) : relais des Releases de SpokaPilote et SpokaPrint aux postes.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>SPOKAPILOTE_UPDATE_REFRESH_MINUTES (défaut 60, 15 à 1440) : intervalle entre deux interrogations de GitHub par produit.</summary>
    public TimeSpan Refresh { get; init; } = TimeSpan.FromMinutes(60);
    /// <summary>SPOKAPILOTE_GITHUB_TOKEN (facultatif) : jeton GitHub (lecture seule des dépôts publics suffit) — 5 000 requêtes/heure au lieu de 60.</summary>
    public string? GitHubToken { get; init; }

    public const string EnabledVariable = "SPOKAPILOTE_UPDATE_RELAY";
    public const string RefreshVariable = "SPOKAPILOTE_UPDATE_REFRESH_MINUTES";
    public const string TokenVariable = "SPOKAPILOTE_GITHUB_TOKEN";

    public static UpdateRelayOptions FromConfiguration(IConfiguration config, ILogger? log = null)
    {
        var enabled = config[EnabledVariable]?.Trim().ToLowerInvariant() is not ("false" or "0" or "no" or "non" or "off");
        var minutes = int.TryParse(config[RefreshVariable], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? Math.Clamp(m, 15, 1440) : 60;
        var token = config[TokenVariable]?.Trim();
        if (string.IsNullOrEmpty(token)) token = null;
        else if (token.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            log?.LogWarning("{Variable} ignoré : le jeton ne doit contenir ni espace ni retour à la ligne.", TokenVariable);
            token = null;
        }
        return new UpdateRelayOptions { Enabled = enabled, Refresh = TimeSpan.FromMinutes(minutes), GitHubToken = token };
    }
}

/// <summary>
/// Relais des mises à jour (4.2) : la console interroge l'API GitHub pour la dernière Release de SpokaPilote et de
/// SpokaPrint (requête conditionnelle If-None-Match, au plus une fois par <see cref="UpdateRelayOptions.Refresh"/> et par
/// produit, reprise à l'heure annoncée par GitHub en cas de limitation) et sert cette description aux postes
/// (GET /api/updates/{produit}, jeton d'enrôlement) : des milliers de postes derrière une même adresse IP publique ne
/// consomment plus la limite de 60 requêtes par heure de GitHub. Les installeurs passent par le cache de fichiers
/// (<see cref="DriverCacheStore"/>, Releases de ces deux dépôts seulement).
/// <para>
/// La console n'est qu'un TRANSPORT : le poste n'accepte jamais l'empreinte qu'elle relaie sans la confirmer auprès de
/// GitHub (ou, à défaut, sans la signature de l'éditeur ; ou par choix explicite UpdateSourceTrust = console) —
/// voir Online/UpdateService.cs côté poste.
/// </para>
/// Rien n'est demandé à GitHub tant qu'aucun poste n'a demandé ce produit (une console sans poste 4.2 ne sort pas).
/// </summary>
public sealed class UpdateRelay : BackgroundService
{
    public const string Capability = "update-relay";

    /// <summary>Produits relayés (clé de l'URL) → dépôt GitHub. Aucun autre dépôt n'est jamais interrogé.</summary>
    public static readonly IReadOnlyDictionary<string, string> Products = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["spokapilote"] = GitHubReleases.Repositories[0],
        ["spokaprint"] = GitHubReleases.Repositories[1],
    };

    private static readonly TimeSpan WaitForRefresh = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromMinutes(5);

    private readonly UpdateRelayOptions _options;
    private readonly DriverCacheOrigin _origin;
    private readonly TimeProvider _clock;
    private readonly ILogger<UpdateRelay> _log;
    private readonly string _directory;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _inflight = new(StringComparer.OrdinalIgnoreCase);

    public UpdateRelay(UpdateRelayOptions options, ServerOptions server, DriverCacheOrigin origin, TimeProvider clock, ILogger<UpdateRelay> log)
    {
        _options = options;
        _origin = origin;
        _clock = clock;
        _log = log;
        _directory = Path.Combine(server.DataDirectory, "updates");
        foreach (var product in Products.Keys)
        {
            try
            {
                var path = PathOf(product);
                if (File.Exists(path) && JsonSerializer.Deserialize<Entry>(File.ReadAllText(path), Storage.ServerStore.Json) is { } entry)
                    _entries[product] = entry;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _log.LogWarning("Relais des mises à jour : état illisible pour {Product} ({Message}), il sera redemandé à GitHub.", product, ex.Message);
            }
        }
    }

    public UpdateRelayOptions Options => _options;
    private DateTimeOffset Now => _clock.GetUtcNow();
    private string PathOf(string product) => Path.Combine(_directory, product.ToLowerInvariant() + ".json");

    // ------------------------------------------------------------------ état

    /// <summary>Dernière Release connue d'un produit et état des échanges avec GitHub (persisté dans /data/updates).</summary>
    public sealed class Entry
    {
        public string? ETag { get; set; }
        public RelayRelease? Release { get; set; }
        /// <summary>Dernière réponse 200 (Release transférée).</summary>
        public DateTimeOffset? FetchedAt { get; set; }
        /// <summary>Dernière confirmation par GitHub (200 ou 304).</summary>
        public DateTimeOffset? CheckedAt { get; set; }
        public DateTimeOffset? AttemptedAt { get; set; }
        public DateTimeOffset? BackoffUntil { get; set; }
        public string? LastError { get; set; }
        /// <summary>GitHub ne publie aucune Release pour ce dépôt (404).</summary>
        public bool NoRelease { get; set; }

        public Entry Copy() => (Entry)MemberwiseClone();
    }

    public sealed class RelayRelease
    {
        public string Tag { get; set; } = "";
        public string? Name { get; set; }
        public string? HtmlUrl { get; set; }
        public DateTimeOffset? PublishedAt { get; set; }
        public string? Body { get; set; }
        public List<RelayAsset> Assets { get; set; } = new();
    }

    public sealed record RelayAsset(string Name, string Url, long Size, string? Sha256);

    // ------------------------------------------------------------------ lecture

    /// <summary>
    /// État du produit, rafraîchi auprès de GitHub s'il date de plus de <see cref="UpdateRelayOptions.Refresh"/> (hors
    /// limitation). Toutes les demandes simultanées attendent la même requête (au plus 15 s, sinon le dernier état connu).
    /// </summary>
    public async Task<Entry> GetAsync(string product, CancellationToken ct)
    {
        Task? refresh = null;
        lock (_lock)
        {
            var entry = _entries.TryGetValue(product, out var e) ? e : _entries[product] = new Entry();
            if (NeedsRefresh(entry))
            {
                if (!_inflight.TryGetValue(product, out refresh))
                {
                    refresh = Task.Run(() => RefreshAsync(product, CancellationToken.None), CancellationToken.None);
                    _inflight[product] = refresh;
                }
            }
        }
        if (refresh is not null)
        {
            try { await refresh.WaitAsync(WaitForRefresh, ct).ConfigureAwait(false); }
            catch (TimeoutException) { /* dernier état connu */ }
        }
        lock (_lock) return _entries[product].Copy();
    }

    private bool NeedsRefresh(Entry entry) =>
        !(entry.BackoffUntil is { } until && Now < until) &&
        (entry.CheckedAt is not { } checkedAt || Now - checkedAt >= _options.Refresh) &&
        (entry.AttemptedAt is not { } attempted || Now - attempted >= TimeSpan.FromMinutes(1));

    /// <summary>Information ancienne : GitHub n'a rien confirmé depuis deux intervalles (console sans accès, limitation).</summary>
    public bool IsStale(Entry entry) => entry.CheckedAt is not { } at || Now - at > _options.Refresh * 2 + TimeSpan.FromMinutes(30);

    // ------------------------------------------------------------------ GitHub

    internal async Task RefreshAsync(string product, CancellationToken ct)
    {
        var repository = Products[product];
        Entry snapshot;
        lock (_lock)
        {
            snapshot = (_entries.TryGetValue(product, out var e) ? e : new Entry()).Copy();
            snapshot.AttemptedAt = Now;
        }
        try
        {
            var url = new Uri($"https://{GitHubReleases.ApiHost}/repos/{repository}/releases/latest");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var response = await _origin.SendAsync(url, u => Request(u, snapshot), IsApi, timeout.Token).ConfigureAwait(false);
            if (GitHubReleases.RateLimitedUntil(response, Now) is { } until)
            {
                // Une seule ligne par limitation (pas une par poste ni par minute).
                if (snapshot.BackoffUntil is not { } previous || previous <= Now)
                    _log.LogWarning("Relais des mises à jour : limite de l'API GitHub atteinte ({Product}), reprise à {Until:HH:mm} UTC{Hint}. Dernière Release connue conservée.",
                        product, until, _options.GitHubToken is null ? $" (un jeton {UpdateRelayOptions.TokenVariable} relève la limite)" : "");
                snapshot.BackoffUntil = until;
                snapshot.LastError = "limite de l'API GitHub atteinte";
            }
            else if (response.StatusCode == HttpStatusCode.NotModified && snapshot.Release is not null)
            {
                Confirmed(snapshot);
            }
            else if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Confirmed(snapshot);
                snapshot.Release = null;
                snapshot.ETag = null;
                snapshot.NoRelease = true;
            }
            else if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                if (snapshot.LastError is null) _log.LogWarning("Relais des mises à jour : jeton {Variable} refusé par GitHub (401).", UpdateRelayOptions.TokenVariable);
                snapshot.BackoffUntil = Now + TimeSpan.FromHours(1);
                snapshot.LastError = $"jeton {UpdateRelayOptions.TokenVariable} refusé par GitHub";
            }
            else if (response.StatusCode == HttpStatusCode.OK)
            {
                if (response.Content.Headers.ContentLength > 2 * 1024 * 1024) throw new IOException("réponse de GitHub trop volumineuse");
                var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (json.Length > 2 * 1024 * 1024) throw new IOException("réponse de GitHub trop volumineuse");
                using var doc = JsonDocument.Parse(json);
                var release = Normalize(doc.RootElement, repository);
                if (release is null) throw new IOException("Release illisible (brouillon, préversion ou tag manquant)");
                if (snapshot.Release?.Tag != release.Tag)
                    _log.LogInformation("Relais des mises à jour : {Product} {Tag} ({Count} fichier(s)).", product, release.Tag, release.Assets.Count);
                snapshot.Release = release;
                snapshot.ETag = response.Headers.ETag?.ToString();
                snapshot.FetchedAt = Now;
                snapshot.NoRelease = false;
                Confirmed(snapshot);
            }
            else
            {
                throw new HttpRequestException($"GitHub a répondu {(int)response.StatusCode}");
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or CacheRefusedException or InvalidOperationException ||
                                   (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            var reason = ex is OperationCanceledException ? "GitHub ne répond pas (délai dépassé)" : ex.Message;
            if (snapshot.LastError != reason)
                _log.LogWarning("Relais des mises à jour : {Product} non rafraîchi ({Reason}) ; dernière Release connue conservée.", product, reason);
            snapshot.LastError = reason;
            snapshot.BackoffUntil = Now + ErrorBackoff;
        }
        finally
        {
            lock (_lock)
            {
                _entries[product] = snapshot;
                _inflight.Remove(product);
            }
            Save(product, snapshot);
        }
    }

    private void Confirmed(Entry entry)
    {
        entry.CheckedAt = Now;
        entry.BackoffUntil = null;
        entry.LastError = null;
    }

    private HttpRequestMessage Request(Uri url, Entry entry)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        if (entry.Release is not null && entry.ETag is { } etag && EntityTagHeaderValue.TryParse(etag, out var parsed))
            request.Headers.IfNoneMatch.Add(parsed);
        // Le jeton ne part que vers api.github.com (chaque redirection est revérifiée par IsApi).
        if (_options.GitHubToken is { } token) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    private static bool IsApi(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.Host.Equals(GitHubReleases.ApiHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Release de l'API → description relayée : seuls les fichiers « https://github.com/&lt;ce dépôt&gt;/releases/download/
    /// &lt;ce tag&gt;/&lt;nom&gt; » sont gardés, avec l'empreinte publiée par GitHub (champ « digest »).
    /// </summary>
    internal static RelayRelease? Normalize(JsonElement release, string repository)
    {
        if (release.ValueKind != JsonValueKind.Object) return null;
        if (release.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) return null;
        if (release.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True) return null;
        var tag = Str(release, "tag_name");
        if (string.IsNullOrEmpty(tag) || tag.Length > 100 || !Version.TryParse(tag.TrimStart('v', 'V'), out _)) return null;
        var result = new RelayRelease
        {
            Tag = tag,
            Name = Str(release, "name"),
            HtmlUrl = Str(release, "html_url") is { } html && Uri.TryCreate(html, UriKind.Absolute, out var h) &&
                      h.Scheme == Uri.UriSchemeHttps && h.Host.Equals(GitHubReleases.WebHost, StringComparison.OrdinalIgnoreCase) ? html : null,
            PublishedAt = Str(release, "published_at") is { } published &&
                          DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null,
            Body = Str(release, "body") is { } body ? body.Length > 64 * 1024 ? body[..(64 * 1024)] : body : null,
        };
        if (release.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                var name = Str(asset, "name") ?? "";
                if (Str(asset, "browser_download_url") is not { } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    !GitHubReleases.IsReleaseAsset(uri, repository) || GitHubReleases.AssetName(uri) != name ||
                    uri.AbsolutePath.Split('/')[5] != Uri.EscapeDataString(tag))
                    continue;
                var size = asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                result.Assets.Add(new RelayAsset(name, uri.AbsoluteUri, size, GitHubReleases.ParseDigest(Str(asset, "digest"))));
            }
        }
        return result;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private void Save(string product, Entry entry)
    {
        try
        {
            Directory.CreateDirectory(_directory);
            var path = PathOf(product);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry, Storage.ServerStore.Json));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Relais des mises à jour : état non enregistré ({Message}).", ex.Message);
        }
    }

    // ------------------------------------------------------------------ rafraîchissement périodique

    /// <summary>
    /// Toutes les 5 minutes, rafraîchit les produits déjà demandés par un poste (ou connus d'une exécution précédente)
    /// dont l'état date de plus de <see cref="UpdateRelayOptions.Refresh"/> : les postes reçoivent une réponse immédiate.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled) return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30 + Random.Shared.Next(30)), stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                List<string> due;
                lock (_lock) due = _entries.Where(kv => NeedsRefresh(kv.Value) && !_inflight.ContainsKey(kv.Key)).Select(kv => kv.Key).ToList();
                foreach (var product in due) await RefreshAsync(product, stoppingToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // arrêt du serveur
        }
    }
}

public static class UpdateRelayEndpoints
{
    public static IServiceCollection AddSpokaPiloteUpdateRelay(this IServiceCollection services)
    {
        services.AddSingleton(sp => UpdateRelayOptions.FromConfiguration(sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<ILoggerFactory>().CreateLogger("SpokaPilote.Mises-a-jour")));
        services.AddSingleton<UpdateRelay>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateRelay>());
        return services;
    }

    public static void MapUpdateRelayApi(this WebApplication app)
    {
        // Postes (jeton d'enrôlement) et console (consultation) : simple annonce, l'empreinte est confirmée par le poste.
        app.MapGet("/api/updates/{product}", async (HttpContext http, string product, UpdateRelay relay, TimeProvider clock, CancellationToken ct) =>
        {
            if (!relay.Options.Enabled)
                return Results.Json(new ApiError("Relais des mises à jour désactivé sur la console."), statusCode: StatusCodes.Status404NotFound);
            if (!UpdateRelay.Products.TryGetValue(product, out var repository))
                return Results.Json(new ApiError($"Produit inconnu : {product} (spokapilote ou spokaprint)."), statusCode: StatusCodes.Status404NotFound);
            var key = product.ToLowerInvariant();
            var entry = await relay.GetAsync(key, ct);
            if (entry.Release is null)
            {
                if (entry.NoRelease)
                    return Results.Json(new ApiError($"Aucune Release publiée sur GitHub pour {repository}."), statusCode: StatusCodes.Status404NotFound);
                var retry = entry.BackoffUntil is { } until ? Math.Clamp((int)(until - clock.GetUtcNow()).TotalSeconds, 30, 3600) : 60;
                http.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
                return Results.Json(new ApiError($"Release pas encore obtenue de GitHub ({entry.LastError ?? "première demande en cours"})."),
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            var release = entry.Release;
            return Results.Ok(new
            {
                product = key,
                repository,
                release = new
                {
                    tag = release.Tag,
                    name = release.Name,
                    htmlUrl = release.HtmlUrl,
                    publishedAt = release.PublishedAt,
                    body = release.Body,
                    assets = release.Assets.Select(a => new { name = a.Name, url = a.Url, size = a.Size, sha256 = a.Sha256 }),
                },
                fetchedAt = entry.FetchedAt,
                checkedAt = entry.CheckedAt,
                stale = relay.IsStale(entry),
                rateLimitedUntil = entry.BackoffUntil,
                error = entry.LastError,
                authenticated = relay.Options.GitHubToken is not null,
            });
        }).RequireAccess(Access.Agent | Access.View);
    }
}
