using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Server.Cache;
using SpokaPilote.Server.Updates;
using static SpokaPilote.Server.Tests.TestServerHost;

namespace SpokaPilote.Server.Tests;

/// <summary>
/// Relais des mises à jour (4.2) : la console interroge GitHub une fois pour tout le parc (requête conditionnelle, reprise
/// après limitation, dernier état conservé), sert la Release aux postes enrôlés, et son cache ne télécharge que les
/// Releases de SpokaPilote et SpokaPrint (empreinte obligatoire, redirections contrôlées). GitHub est simulé.
/// </summary>
public sealed class UpdateRelayTests : IDisposable
{
    private const string Repo = "Spokator/SpokaPilote";
    private const string ApiLatest = "https://api.github.com/repos/Spokator/SpokaPilote/releases/latest";
    private static readonly string Sha = new('a', 64);

    /// <summary>API GitHub simulée : réponse calculée par requête, requêtes gardées (en-têtes compris).</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request);
            return Task.FromResult(Respond(request));
        }
    }

    private readonly FakeGitHub _github = new();
    private readonly TestServerHost _host;

    public UpdateRelayTests() => _host = CreateHost(new Dictionary<string, string>());

    private TestServerHost CreateHost(Dictionary<string, string> settings, HttpMessageHandler? origin = null) => new(b =>
    {
        foreach (var (k, v) in settings) b.UseSetting(k, v);
        b.ConfigureTestServices(s => s.AddSingleton(new DriverCacheOrigin(origin ?? _github)));
    });

    public void Dispose()
    {
        _host.Dispose();
        _github.Dispose();
    }

    private static string ReleaseJson(string tag, string repo = Repo) => JsonSerializer.Serialize(new
    {
        tag_name = tag,
        name = $"SpokaPilote {tag.TrimStart('v')}",
        html_url = $"https://github.com/{repo}/releases/tag/{tag}",
        published_at = "2026-11-28T15:41:55Z",
        draft = false,
        prerelease = false,
        body = "Notes",
        assets = new object[]
        {
            new { name = $"SpokaPilote-Setup-{tag.TrimStart('v')}.exe", browser_download_url = $"https://github.com/{repo}/releases/download/{tag}/SpokaPilote-Setup-{tag.TrimStart('v')}.exe", size = 48952113, digest = "sha256:" + Sha },
            new { name = "evil.exe", browser_download_url = "https://evil.example/evil.exe", size = 1, digest = "sha256:" + new string('b', 64) },
            new { name = "autre.exe", browser_download_url = $"https://github.com/Spokator/Autre/releases/download/{tag}/autre.exe", size = 1, digest = (string?)null },
            new { name = "ancien.exe", browser_download_url = $"https://github.com/{repo}/releases/download/v1.0.0/ancien.exe", size = 1, digest = (string?)null },
        },
    });

    private static HttpResponseMessage Ok(string json, string etag = "W/\"etag-1\"")
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        r.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return r;
    }

    private static HttpResponseMessage RateLimited(DateTimeOffset reset)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}") };
        r.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        r.Headers.TryAddWithoutValidation("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString());
        return r;
    }

    // ------------------------------------------------------------------ relais

    [Fact]
    public async Task Serves_the_latest_release_with_github_digests_to_enrolled_machines()
    {
        _github.Respond = _ => Ok(ReleaseJson("v4.2.0"));
        var r = await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var json = await ReadJson(r);
        Assert.Equal(Repo, json.GetProperty("repository").GetString());
        var release = json.GetProperty("release");
        Assert.Equal("v4.2.0", release.GetProperty("tag").GetString());
        // Seuls les fichiers de CETTE Release de CE dépôt sont relayés, avec l'empreinte publiée par GitHub.
        var asset = Assert.Single(release.GetProperty("assets").EnumerateArray());
        Assert.Equal("SpokaPilote-Setup-4.2.0.exe", asset.GetProperty("name").GetString());
        Assert.Equal(Sha, asset.GetProperty("sha256").GetString());
        Assert.Equal(48952113, asset.GetProperty("size").GetInt64());
        Assert.False(json.GetProperty("stale").GetBoolean());
        Assert.False(json.GetProperty("authenticated").GetBoolean());

        // Requête vers GitHub : API officielle, sans jeton (aucun configuré).
        var request = Assert.Single(_github.Requests);
        Assert.Equal(ApiLatest, request.RequestUri!.AbsoluteUri);
        Assert.Null(request.Headers.Authorization);
        Assert.Equal("application/vnd.github+json", request.Headers.Accept.Single().MediaType);
    }

    [Fact]
    public async Task One_github_request_for_the_whole_fleet_then_conditional_requests()
    {
        _github.Respond = req => req.Headers.IfNoneMatch.Any(t => t.ToString() == "W/\"etag-1\"")
            ? new HttpResponseMessage(HttpStatusCode.NotModified)
            : Ok(ReleaseJson("v4.2.0"));
        var tasks = Enumerable.Range(0, 50).Select(i => _host.Agent($"m{i}", $"PC-{i}").GetAsync("/api/updates/spokapilote"));
        var responses = await Task.WhenAll(tasks);
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Single(_github.Requests); // 50 postes, une seule requête vers GitHub

        // Dans l'intervalle : rien de plus.
        _host.Clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(HttpStatusCode.OK, (await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote")).StatusCode);
        Assert.Single(_github.Requests);

        // Après l'intervalle (60 min) : requête conditionnelle, 304, la Release reste servie.
        _host.Clock.Advance(TimeSpan.FromMinutes(31));
        var after = await ReadJson(await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote"));
        Assert.Equal("v4.2.0", after.GetProperty("release").GetProperty("tag").GetString());
        Assert.Equal(2, _github.Requests.Count);
        Assert.Equal("W/\"etag-1\"", _github.Requests.Last().Headers.IfNoneMatch.Single().ToString());
        Assert.Equal(_host.Clock.Now, after.GetProperty("checkedAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task Rate_limit_keeps_the_last_release_and_waits_for_the_reset()
    {
        _github.Respond = _ => Ok(ReleaseJson("v4.2.0"));
        await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote");
        var reset = _host.Clock.Now.AddMinutes(90);
        _github.Respond = _ => RateLimited(reset);
        _host.Clock.Advance(TimeSpan.FromMinutes(61));
        var limited = await ReadJson(await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote"));
        Assert.Equal("v4.2.0", limited.GetProperty("release").GetProperty("tag").GetString());
        Assert.Equal(reset, limited.GetProperty("rateLimitedUntil").GetDateTimeOffset());
        Assert.Contains("limite", limited.GetProperty("error").GetString());
        Assert.Equal(2, _github.Requests.Count);

        // Pendant la limitation : aucune requête vers GitHub, quel que soit le nombre de postes.
        for (var i = 0; i < 20; i++) await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote");
        _host.Clock.Advance(TimeSpan.FromMinutes(20)); // reprise annoncée dans 9 minutes encore
        await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote");
        Assert.Equal(2, _github.Requests.Count);

        // Longtemps sans confirmation de GitHub (plus de deux intervalles) : information signalée comme ancienne.
        _host.Clock.Advance(TimeSpan.FromMinutes(100));
        _github.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        var stale = await ReadJson(await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote"));
        Assert.True(stale.GetProperty("stale").GetBoolean());
        Assert.Equal("v4.2.0", stale.GetProperty("release").GetProperty("tag").GetString());
    }

    [Fact]
    public async Task Without_any_release_yet_agents_are_asked_to_retry_later()
    {
        _github.Respond = _ => RateLimited(_host.Clock.Now.AddMinutes(10));
        var r = await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.NotNull(r.Headers.RetryAfter);
        // Aucune Release publiée sur GitHub : 404 explicite.
        _github.Respond = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        var print = await _host.Client(AgentToken).GetAsync("/api/updates/spokaprint");
        Assert.Equal(HttpStatusCode.NotFound, print.StatusCode);
        Assert.Contains("Spokator/SpokaPrint", (await ReadJson(print)).GetProperty("error").GetString());
        Assert.Contains(_github.Requests, q => q.RequestUri!.AbsoluteUri == "https://api.github.com/repos/Spokator/SpokaPrint/releases/latest");
    }

    [Fact]
    public async Task Only_known_products_and_authenticated_callers()
    {
        _github.Respond = _ => Ok(ReleaseJson("v4.2.0"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.Client(null).GetAsync("/api/updates/spokapilote")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.Client("mauvais-jeton").GetAsync("/api/updates/spokapilote")).StatusCode);
        var unknown = await _host.Client(AgentToken).GetAsync("/api/updates/Evil%2FRepo");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _host.Client(AgentToken).GetAsync("/api/updates/autre")).StatusCode);
        Assert.Empty(_github.Requests); // aucun autre dépôt n'est jamais interrogé
        Assert.Equal(HttpStatusCode.OK, (await _host.Client(AdminToken).GetAsync("/api/updates/SpokaPilote")).StatusCode);
        await _host.CreateUserAsync("lecteur", "readonly");
        Assert.Equal(HttpStatusCode.OK, (await (await _host.LoginAsync("lecteur")).GetAsync("/api/updates/spokapilote")).StatusCode);
        var health = await ReadJson(await _host.Client(null).GetAsync("/api/health"));
        Assert.Contains(health.GetProperty("capabilities").EnumerateArray(), c => c.GetString() == UpdateRelay.Capability);
    }

    [Fact]
    public async Task Github_token_is_sent_only_to_the_api()
    {
        var github = new FakeGitHub { Respond = _ => Ok(ReleaseJson("v4.2.0")) };
        using var host = CreateHost(new Dictionary<string, string> { [UpdateRelayOptions.TokenVariable] = "ghp_jeton_de_test" }, github);
        var json = await ReadJson(await host.Client(AgentToken).GetAsync("/api/updates/spokapilote"));
        Assert.True(json.GetProperty("authenticated").GetBoolean());
        var request = Assert.Single(github.Requests);
        Assert.Equal("Bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal("ghp_jeton_de_test", request.Headers.Authorization.Parameter);
        Assert.Equal("api.github.com", request.RequestUri!.Host);
        Assert.DoesNotContain("ghp_jeton_de_test", json.ToString());
    }

    [Fact]
    public async Task Relay_can_be_disabled()
    {
        using var host = CreateHost(new Dictionary<string, string> { [UpdateRelayOptions.EnabledVariable] = "false" });
        var r = await host.Client(AgentToken).GetAsync("/api/updates/spokapilote");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Contains("désactivé", (await ReadJson(r)).GetProperty("error").GetString());
        Assert.Empty(_github.Requests);
    }

    [Fact]
    public async Task State_survives_a_restart_without_asking_github_again()
    {
        _github.Respond = _ => Ok(ReleaseJson("v4.2.0"));
        await _host.Client(AgentToken).GetAsync("/api/updates/spokapilote");
        Assert.True(File.Exists(Path.Combine(_host.DataDir, "updates", "spokapilote.json")));
        var options = _host.Factory.Services.GetRequiredService<ServerOptions>();
        var relay = new UpdateRelay(new UpdateRelayOptions(), options, new DriverCacheOrigin(_github), _host.Clock,
            _host.Factory.Services.GetRequiredService<ILogger<UpdateRelay>>());
        var entry = await relay.GetAsync("spokapilote", default);
        Assert.Equal("v4.2.0", entry.Release!.Tag);
        Assert.Single(_github.Requests);
    }

    [Fact]
    public void Drafts_prereleases_and_foreign_assets_are_never_relayed()
    {
        static UpdateRelay.RelayRelease? Normalize(object release) =>
            UpdateRelay.Normalize(JsonDocument.Parse(JsonSerializer.Serialize(release)).RootElement, Repo);
        Assert.Null(Normalize(new { tag_name = "v9.0.0", draft = true }));
        Assert.Null(Normalize(new { tag_name = "v9.0.0", prerelease = true }));
        Assert.Null(Normalize(new { tag_name = "nightly" }));
        var release = UpdateRelay.Normalize(JsonDocument.Parse(ReleaseJson("v4.2.0")).RootElement, Repo)!;
        Assert.Equal(["SpokaPilote-Setup-4.2.0.exe"], release.Assets.Select(a => a.Name));
        // Description d'un dépôt pour un autre : rien.
        Assert.Empty(UpdateRelay.Normalize(JsonDocument.Parse(ReleaseJson("v4.2.0")).RootElement, "Spokator/SpokaPrint")!.Assets);
    }

    // ------------------------------------------------------------------ cache : installeurs des Releases seulement

    private const string Installer = "https://github.com/Spokator/SpokaPilote/releases/download/v4.2.0/SpokaPilote-Setup-4.2.0.exe";
    private const string Blob = "https://release-assets.githubusercontent.com/github-production-release-asset/1472353503/ae0b39b5?sp=r&sv=2018-11-09&sig=x";

    private static string FileRoute(string url, string? sha256) =>
        $"/api/cache/file?url={Uri.EscapeDataString(url)}" + (sha256 is null ? "" : $"&sha256={sha256}");

    [Fact]
    public async Task Cache_serves_release_installers_through_github_redirects()
    {
        var data = RandomNumberGenerator.GetBytes(20_000);
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var origin = new FakeOrigin();
        origin.Resources[Installer] = new FakeOrigin.Resource { Status = 302, Location = Blob };
        origin.Add(Blob, data);
        using var host = CreateHost(new Dictionary<string, string>(), origin);

        var r = await host.Client(AgentToken).GetAsync(FileRoute(Installer, sha));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(data, await r.Content.ReadAsByteArrayAsync());
        // Deuxième poste : depuis le disque de la console, GitHub n'est plus sollicité.
        var again = await host.Client(AgentToken).GetAsync(FileRoute(Installer, sha));
        Assert.Equal("hit", again.Headers.GetValues(DriverCacheEndpoints.CacheHeader).Single());
        Assert.Equal(1, origin.Count(Installer));

        // SpokaPrint aussi.
        const string print = "https://github.com/Spokator/SpokaPrint/releases/download/v1.2.0/SpokaPrint-Setup-1.2.0.exe";
        origin.Add(print, data);
        Assert.Equal(HttpStatusCode.OK, (await host.Client(AgentToken).GetAsync(FileRoute(print, sha))).StatusCode);
    }

    [Fact]
    public async Task Cache_requires_a_digest_and_refuses_other_repositories_and_paths()
    {
        var origin = new FakeOrigin();
        using var host = CreateHost(new Dictionary<string, string>(), origin);
        var agent = host.Client(AgentToken);
        // Sans empreinte : jamais (la console ne garderait pas un installeur invérifiable).
        Assert.Equal(HttpStatusCode.BadRequest, (await agent.GetAsync(FileRoute(Installer, null))).StatusCode);
        foreach (var url in new[]
                 {
                     "https://github.com/Spokator/Autre/releases/download/v1.0.0/x.exe",          // autre dépôt
                     "https://github.com/Evil/SpokaPilote/releases/download/v1.0.0/x.exe",
                     "https://github.com/Spokator/SpokaPilote/archive/refs/tags/v4.2.0.zip",       // pas un fichier de Release
                     "https://github.com/Spokator/SpokaPilote/raw/main/x.exe",
                     "https://raw.githubusercontent.com/Spokator/SpokaPilote/main/x.exe",
                     Blob,                                                                          // serveur de fichiers : seulement par redirection
                 })
        {
            var r = await agent.GetAsync(FileRoute(url, Sha));
            Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        }
        // Les catalogues ne passent jamais par GitHub.
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"/api/cache/catalog?url={Uri.EscapeDataString(Installer)}")).StatusCode);
        Assert.Empty(origin.Requests);
    }

    [Fact]
    public async Task Cache_follows_release_redirects_only_to_github_file_servers()
    {
        var origin = new FakeOrigin();
        origin.Resources[Installer] = new FakeOrigin.Resource { Status = 302, Location = "https://downloads.dell.com/evil.exe" };
        using var host = CreateHost(new Dictionary<string, string>(), origin);
        var r = await host.Client(AgentToken).GetAsync(FileRoute(Installer, Sha));
        Assert.NotEqual(HttpStatusCode.OK, r.StatusCode);
        Assert.DoesNotContain(origin.Requests, q => q.Url.Contains("dell.com", StringComparison.Ordinal));

        // Copie de GitHub différente de l'empreinte attendue : rien en cache.
        var data = RandomNumberGenerator.GetBytes(5000);
        origin.Resources[Installer] = new FakeOrigin.Resource { Status = 302, Location = Blob };
        origin.Add(Blob, data);
        // Les derniers octets ne partent qu'après la vérification : la connexion est coupée.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            var mismatch = await host.Client(AgentToken).GetAsync(FileRoute(Installer, Sha));
            if (mismatch.StatusCode != HttpStatusCode.OK) throw new HttpRequestException("refusé");
            await mismatch.Content.ReadAsByteArrayAsync();
        });
        Assert.Equal(0, host.Factory.Services.GetRequiredService<DriverCacheStore>().Stats().Files);
    }
}
