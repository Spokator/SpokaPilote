using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Online;

namespace SpokaPilote.Core.Tests;

/// <summary>
/// Mises à jour sur un grand parc (4.2) : choix de la source (GitHub, console, dossier interne), SHA256SUMS, limitation
/// de l'API GitHub (reprise à l'heure annoncée, dernier résultat conservé), étalement des vérifications automatiques, et
/// surtout les règles de confiance : une console (compromise ou non) n'est jamais crue sur parole pour l'empreinte.
/// Aucun vrai réseau : GitHub, la console et le partage sont simulés.
/// </summary>
public sealed class UpdateSourceTests : IDisposable
{
    private const string Repo = "Spokator/SpokaPilote";
    private static readonly Version Current = new(4, 1, 0);
    private static readonly string ShaA = new('a', 64);
    private static readonly string ShaB = new('b', 64);
    private static readonly string ShaC = new('c', 64);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SpokaPilote.Tests", "updates-" + Guid.NewGuid().ToString("N"));

    public UpdateSourceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* au mieux */ }
    }

    // ------------------------------------------------------------------ GitHub simulé

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);
        public List<HttpRequestMessage> Requests { get; } = new();
        public bool Offline { get; set; }
        public int Count(string part) => Requests.Count(r => r.RequestUri!.AbsoluteUri.Contains(part, StringComparison.Ordinal));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request);
            if (Offline) throw new HttpRequestException("Aucun accès à Internet (simulé).");
            return Task.FromResult(Routes.TryGetValue(request.RequestUri!.AbsoluteUri, out var respond)
                ? respond(request)
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Not Found") });
        }
    }

    private static HttpResponseMessage Redirect(string location)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Found);
        r.Headers.Location = new Uri(location);
        return r;
    }

    private static HttpResponseMessage Text(string body, string type = "text/html") =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) };

    private static HttpResponseMessage RateLimited(DateTimeOffset reset)
    {
        var r = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"message\":\"API rate limit exceeded\"}") };
        r.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        r.Headers.TryAddWithoutValidation("x-ratelimit-reset", reset.ToUnixTimeSeconds().ToString());
        return r;
    }

    private static string Latest(string repo = Repo) => $"https://github.com/{repo}/releases/latest";
    private static string PageUrl(string tag, string repo = Repo) => $"https://github.com/{repo}/releases/expanded_assets/{tag}";
    private static string ApiTag(string tag, string repo = Repo) => $"https://api.github.com/repos/{repo}/releases/tags/{tag}";
    private static string ApiLatest(string repo = Repo) => $"https://api.github.com/repos/{repo}/releases/latest";
    private static string Asset(string tag, string name, string repo = Repo) => $"https://github.com/{repo}/releases/download/{tag}/{name}";

    /// <summary>Fragment HTML de la Release, structure de github.com (un &lt;li&gt; par fichier, empreinte répétée).</summary>
    private static string Page(string tag, string repo = Repo, params (string Name, string? Sha)[] assets)
    {
        var sb = new StringBuilder("<div data-view-component=\"true\"><ul data-view-component=\"true\">");
        foreach (var (name, sha) in assets)
        {
            sb.Append("<li data-view-component=\"true\" class=\"Box-row d-flex flex-column flex-md-row\"><div><span>")
              .Append($"<a href=\"/{repo}/releases/download/{tag}/{name}\" rel=\"nofollow\" data-turbo=\"false\" class=\"wb-break-all\">")
              .Append($"<span class=\"text-bold\">{name}</span></a></span></div>");
            if (sha is not null)
                sb.Append($"<span class=\"Truncate-text\">sha256:{sha}</span><clipboard-copy id=\"clipboard-button-sha256:{sha}\" ")
                  .Append($"aria-label=\"Copy to clipboard digest for {name}\" value=\"sha256:{sha}\"></clipboard-copy>");
            sb.Append("<span>46.7 MB</span><relative-time datetime=\"2026-11-28T15:41:49Z\"></relative-time></li>");
        }
        sb.Append($"<li data-view-component=\"true\" class=\"Box-row\"><a href=\"/{repo}/archive/refs/tags/{tag}.zip\">Source code (zip)</a></li></ul></div>");
        return sb.ToString();
    }

    private static string ApiJson(string tag, params (string Name, string? Sha)[] assets) => JsonSerializer.Serialize(new
    {
        tag_name = tag, html_url = $"https://github.com/{Repo}/releases/tag/{tag}", body = "notes", draft = false, prerelease = false,
        assets = assets.Select(a => new { name = a.Name, browser_download_url = Asset(tag, a.Name), size = 1000, digest = a.Sha is null ? null : "sha256:" + a.Sha }),
    });

    private static string RelayJson(string tag, string repo = Repo, params (string Name, string? Sha)[] assets) => JsonSerializer.Serialize(new
    {
        product = "spokapilote", repository = repo,
        release = new
        {
            tag, htmlUrl = $"https://github.com/{repo}/releases/tag/{tag}",
            assets = assets.Select(a => new { name = a.Name, url = Asset(tag, a.Name, repo), size = 1000, sha256 = a.Sha }),
        },
        checkedAt = DateTimeOffset.UtcNow,
    });

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Hasard fixé : étalement prévisible.</summary>
    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }

    private readonly Clock _clock = new(new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero));

    private UpdateService Service(FakeGitHub github, UpdateSourceConfig? config = null, Func<string, CancellationToken, Task<RelayAnswer>>? relay = null,
        string? publisher = null, string architecture = "x64", Func<string, CancellationToken, Task<string>>? share = null, string state = "state.json") =>
        new(config ?? UpdateSourceConfig.Default, AppIdentity.SpokaPilote, new UpdateEnvironment
        {
            GitHub = new HttpClient(github),
            Relay = relay,
            ReadShareFile = share,
            Clock = _clock,
            Random = new FixedRandom(0.5),
            StatePath = Path.Combine(_dir, state),
            RunningPublisher = () => publisher,
            Architecture = architecture,
        });

    private static Func<string, CancellationToken, Task<RelayAnswer>> Relay(string json) => (_, _) => Task.FromResult(new RelayAnswer(RelayStatus.Ok, json));

    private static UpdateSourceConfig ConsoleOnly(UpdateSourceTrust trust = UpdateSourceTrust.Strict) =>
        new(UpdateSourceKind.Console, null, trust, TimeSpan.FromHours(24));

    // ------------------------------------------------------------------ réglages

    [Theory]
    [InlineData(null, UpdateSourceKind.GitHub, null)]
    [InlineData("", UpdateSourceKind.GitHub, null)]
    [InlineData(" GitHub ", UpdateSourceKind.GitHub, null)]
    [InlineData("console", UpdateSourceKind.Console, null)]
    [InlineData(@"\\srv-fichiers\maj$\SpokaPilote\", UpdateSourceKind.Share, @"\\srv-fichiers\maj$\SpokaPilote")]
    [InlineData(@"D:\Mises-a-jour", UpdateSourceKind.Share, @"D:\Mises-a-jour")]
    [InlineData("https://intranet.exemple.fr/maj/spokapilote", UpdateSourceKind.Share, "https://intranet.exemple.fr/maj/spokapilote/")]
    [InlineData("http://localhost:8099/maj/", UpdateSourceKind.Share, "http://localhost:8099/maj/")]
    public void Update_source_values(string? value, UpdateSourceKind kind, string? location)
    {
        var parsed = UpdateSourceConfig.ParseSource(value);
        Assert.NotNull(parsed);
        Assert.Equal(kind, parsed.Value.Kind);
        Assert.Equal(location, parsed.Value.Location);
    }

    [Theory]
    [InlineData("githb")]                                  // faute de frappe : jamais « GitHub » en silence
    [InlineData("http://intranet.exemple.fr/maj/")]       // HTTP hors localhost
    [InlineData("https://user:pass@intranet.exemple.fr/maj/")]
    [InlineData("https://intranet.exemple.fr/maj/?x=1")]
    [InlineData("ftp://srv/maj")]
    [InlineData(@"maj\SpokaPilote")]                       // relatif
    [InlineData(@"\\?\C:\maj")]                            // chemin de périphérique
    [InlineData(@"\\.\pipe\maj")]
    public void Invalid_update_sources_are_refused(string value)
    {
        Assert.Null(UpdateSourceConfig.ParseSource(value));
        Assert.Null(UpdateSourceConfig.NormalizeSource(value, out var error));
        Assert.NotNull(error);
        Assert.Throws<UpdateSourceException>(() => UpdateSourceConfig.From(new Settings { UpdateSource = value }));
    }

    [Fact]
    public void Defaults_are_not_written_and_trust_is_explicit()
    {
        Assert.Null(UpdateSourceConfig.NormalizeSource("GITHUB", out var e1));
        Assert.Null(e1);
        Assert.Equal("console", UpdateSourceConfig.NormalizeSource("Console", out _));
        Assert.Null(UpdateSourceConfig.NormalizeTrust("strict", out var e2));
        Assert.Null(e2);
        Assert.Equal("console", UpdateSourceConfig.NormalizeTrust("CONSOLE", out _));
        Assert.Null(UpdateSourceConfig.NormalizeTrust("oui", out var e3));
        Assert.NotNull(e3);

        var config = UpdateSourceConfig.From(new Settings());
        Assert.Equal(UpdateSourceConfig.Default, config);
        Assert.Equal(UpdateSourceTrust.Strict, config.Trust);
        Assert.Equal(TimeSpan.FromHours(720), UpdateSourceConfig.From(new Settings { UpdateCheckIntervalHours = 100_000 }).CheckInterval);
        Assert.Equal(TimeSpan.FromHours(1), UpdateSourceConfig.From(new Settings { UpdateCheckIntervalHours = 0 }).CheckInterval);
        Assert.Throws<UpdateSourceException>(() => UpdateSourceConfig.From(new Settings { UpdateSourceTrust = "tout" }));
    }

    [Fact]
    public void Update_source_settings_extend_trust_of_system_tasks()
    {
        // Une configuration restaurée de la quarantaine qui change la source des installeurs SYSTEM est signalée.
        var found = ConfigQuarantine.TrustExtending("{\"updateSource\":\"\\\\\\\\srv\\\\maj\",\"UpdateSourceTrust\":\"console\"}").ToList();
        Assert.Contains(nameof(Settings.UpdateSource), found);
        Assert.Contains(nameof(Settings.UpdateSourceTrust), found);
        Assert.Empty(ConfigQuarantine.TrustExtending("{\"updateCheckIntervalHours\":24}"));
    }

    // ------------------------------------------------------------------ SHA256SUMS

    [Fact]
    public void Sha256sums_format_of_the_deployment_kit()
    {
        var text = "\uFEFF# Installeurs 4.2.0\r\n" +
                   $"{ShaA.ToUpperInvariant()}  SpokaPilote-Setup-4.2.0.exe\r\n" +
                   $"{ShaB} *SpokaPilote-Installer-4.2.0-arm64.exe\n" +
                   $"{ShaC}  ./token.txt\n" +
                   "ligne quelconque\n\n" +
                   $"{ShaA}  SpokaPilote-Setup-4.2.0.exe\n";   // doublon identique : toléré
        var sums = Sha256Sums.Parse(text);
        Assert.Equal(3, sums.Count);
        Assert.Equal(ShaA, sums["spokapilote-setup-4.2.0.exe"]);
        Assert.Equal(ShaB, sums["SpokaPilote-Installer-4.2.0-arm64.exe"]);
        Assert.Equal(ShaC, sums["token.txt"]);
    }

    [Theory]
    [InlineData("..\\SpokaPilote-Setup-9.0.0.exe")]
    [InlineData("sous-dossier/SpokaPilote-Setup-9.0.0.exe")]
    [InlineData("\\\\evil\\x\\SpokaPilote-Setup-9.0.0.exe")]
    public void Sha256sums_never_points_outside_the_folder(string name) =>
        Assert.Throws<FormatException>(() => Sha256Sums.Parse($"{ShaA}  {name}\n"));

    [Fact]
    public void Ambiguous_sha256sums_is_refused_entirely() =>
        Assert.Throws<FormatException>(() => Sha256Sums.Parse($"{ShaA}  SpokaPilote-Setup-9.0.0.exe\n{ShaB}  spokapilote-setup-9.0.0.exe\n"));

    // ------------------------------------------------------------------ adresses de Release (partagées avec la console)

    [Theory]
    [InlineData("https://github.com/Spokator/SpokaPilote/releases/download/v4.2.0/SpokaPilote-Setup-4.2.0.exe", null, true)]
    [InlineData("https://github.com/Spokator/SpokaPrint/releases/download/v1.2.0/SpokaPrint-Setup-1.2.0.exe", null, true)]
    [InlineData("https://github.com/spokator/spokapilote/releases/download/v4.2.0/x.exe", "Spokator/SpokaPilote", true)]
    [InlineData("https://github.com/Spokator/SpokaPrint/releases/download/v1.2.0/x.exe", "Spokator/SpokaPilote", false)]
    [InlineData("https://github.com/Evil/SpokaPilote/releases/download/v4.2.0/x.exe", null, false)]
    [InlineData("https://github.com/Spokator/SpokaPilote/releases/download/v4.2.0/sub/x.exe", null, false)]
    [InlineData("https://github.com/Spokator/SpokaPilote/releases/download/v4.2.0/x.exe?raw=1", null, false)]
    [InlineData("https://github.com/Spokator/SpokaPilote/releases/download/v4.2.0/..%2F..%2Fx.exe", null, false)]
    [InlineData("https://github.com/Spokator/SpokaPilote/archive/refs/tags/v4.2.0.zip", null, false)]
    [InlineData("https://raw.githubusercontent.com/Spokator/SpokaPilote/releases/download/v4.2.0/x.exe", null, false)]
    [InlineData("http://github.com/Spokator/SpokaPilote/releases/download/v4.2.0/x.exe", null, false)]
    public void Release_asset_urls(string url, string? repository, bool expected) =>
        Assert.Equal(expected, GitHubReleases.IsReleaseAsset(new Uri(url), repository));

    [Fact]
    public void Download_hops_stay_on_github_file_servers()
    {
        Assert.True(GitHubReleases.IsDownloadHop(new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/1/2?sp=r&sig=x")));
        Assert.True(GitHubReleases.IsDownloadHop(new Uri("https://objects.githubusercontent.com/x")));
        Assert.False(GitHubReleases.IsDownloadHop(new Uri("https://github.com/Spokator/Autre/releases/download/v1/x.exe"), Repo));
        Assert.False(GitHubReleases.IsDownloadHop(new Uri("https://github.com/login")));
        Assert.False(GitHubReleases.IsDownloadHop(new Uri("https://evil.githubusercontent.com/x")));
        // Jamais un domaine de pilotes par cette voie (et l'inverse) : listes séparées.
        Assert.DoesNotContain("github.com", OfficialHosts.Download);
        Assert.False(OfficialHosts.IsOfficialDownload(new Uri(Asset("v4.2.0", "SpokaPilote-Setup-4.2.0.exe"))));
    }

    [Fact]
    public void Rate_limit_headers_give_the_resume_time()
    {
        var now = new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(now.AddMinutes(37), GitHubReleases.RateLimitedUntil(RateLimited(now.AddMinutes(37)), now));
        var retry = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        retry.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
        Assert.Equal(now.AddSeconds(120), GitHubReleases.RateLimitedUntil(retry, now));
        // Limitation secondaire sans en-tête : au moins une minute ; reprise bornée (horloge de GitHub aberrante).
        Assert.Equal(now.AddMinutes(1), GitHubReleases.RateLimitedUntil(new HttpResponseMessage(HttpStatusCode.TooManyRequests), now));
        Assert.Equal(now.AddHours(6), GitHubReleases.RateLimitedUntil(RateLimited(now.AddDays(3)), now));
        Assert.Equal(now.AddMinutes(1), GitHubReleases.RateLimitedUntil(RateLimited(now.AddDays(-1)), now));
        // 403 sans en-tête de limitation : un refus, pas une limitation.
        Assert.Null(GitHubReleases.RateLimitedUntil(new HttpResponseMessage(HttpStatusCode.Forbidden), now));
        Assert.Null(GitHubReleases.RateLimitedUntil(new HttpResponseMessage(HttpStatusCode.OK), now));
    }

    // ------------------------------------------------------------------ descriptions de Release

    [Fact]
    public void Release_page_gives_assets_and_github_digests_block_by_block()
    {
        var html = Page("v4.2.0", Repo, ("SpokaPilote-Installer-4.2.0-arm64.exe", ShaB), ("SpokaPilote-Setup-4.2.0.exe", ShaA),
            ("SpokaPilote-Portable-4.2.0-x64.zip", ShaC), ("SANS-EMPREINTE.txt", null));
        var manifest = ReleaseManifest.FromGitHubReleasePage(html, Repo, "v4.2.0")!;
        Assert.Equal(4, manifest.Assets.Count);
        Assert.Equal(ShaA, manifest.Assets.Single(a => a.Name == "SpokaPilote-Setup-4.2.0.exe").Sha256);
        Assert.Equal(ShaB, manifest.Assets.Single(a => a.Name.Contains("arm64")).Sha256);
        Assert.Null(manifest.Assets.Single(a => a.Name == "SANS-EMPREINTE.txt").Sha256);
        var update = UpdateChecker.Select(manifest, Current, "x64")!;
        Assert.Equal(ShaA, update.Sha256);
        Assert.Equal(ShaC, update.PortableSha256);

        // Un bloc ambigu (deux fichiers, ou deux empreintes) ne donne jamais d'empreinte à un fichier.
        var twoLinks = $"<ul><li><a href=\"/{Repo}/releases/download/v4.2.0/SpokaPilote-Setup-4.2.0.exe\"></a>" +
                       $"<a href=\"/{Repo}/releases/download/v4.2.0/Autre.exe\"></a>sha256:{ShaA}</li></ul>";
        Assert.Null(ReleaseManifest.FromGitHubReleasePage(twoLinks, Repo, "v4.2.0"));
        var twoDigests = $"<ul><li><a href=\"/{Repo}/releases/download/v4.2.0/SpokaPilote-Setup-4.2.0.exe\"></a>sha256:{ShaA} sha256:{ShaB}</li></ul>";
        Assert.Null(ReleaseManifest.FromGitHubReleasePage(twoDigests, Repo, "v4.2.0")!.Assets.Single().Sha256);
        // Autre tag, autre dépôt : ignorés.
        Assert.Null(ReleaseManifest.FromGitHubReleasePage(Page("v4.1.0", Repo, ("SpokaPilote-Setup-4.1.0.exe", ShaA)), Repo, "v4.2.0"));
        Assert.Null(ReleaseManifest.FromGitHubReleasePage(Page("v4.2.0", "Evil/SpokaPilote", ("SpokaPilote-Setup-4.2.0.exe", ShaA)), Repo, "v4.2.0"));
    }

    [Theory]
    [InlineData("Spokator/SpokaPrint", "Spokator/SpokaPilote", "dépôt")]                // dépôt d'un autre produit
    [InlineData("Spokator/SpokaPilote", "Evil/SpokaPilote", "hors de la Release")]      // fichier ailleurs
    public void Relay_answer_must_describe_this_product_release(string declared, string assetRepo, string expected)
    {
        var json = JsonSerializer.Serialize(new
        {
            repository = declared,
            release = new { tag = "v4.2.0", assets = new[] { new { name = "SpokaPilote-Setup-4.2.0.exe", url = Asset("v4.2.0", "SpokaPilote-Setup-4.2.0.exe", assetRepo), sha256 = ShaA } } },
        });
        using var doc = JsonDocument.Parse(json);
        Assert.Null(ReleaseManifest.FromRelayJson(doc.RootElement, Repo, out var problem));
        Assert.Contains(expected, problem);
    }

    [Fact]
    public void Relay_answer_name_tag_and_digest_must_match_the_url()
    {
        string Json(string name, string url, string? sha) => JsonSerializer.Serialize(new
        {
            repository = Repo, release = new { tag = "v4.2.0", assets = new[] { new { name, url, sha256 = sha } } },
        });
        ReleaseManifest? Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return ReleaseManifest.FromRelayJson(doc.RootElement, Repo, out _);
        }
        Assert.NotNull(Parse(Json("SpokaPilote-Setup-4.2.0.exe", Asset("v4.2.0", "SpokaPilote-Setup-4.2.0.exe"), ShaA)));
        Assert.Null(Parse(Json("SpokaPilote-Setup-4.2.0.exe", Asset("v4.2.0", "Autre.exe"), ShaA)));             // nom ≠ adresse
        Assert.Null(Parse(Json("SpokaPilote-Setup-3.0.0.exe", Asset("v3.0.0", "SpokaPilote-Setup-3.0.0.exe"), ShaA))); // autre tag
        Assert.Null(Parse(Json("SpokaPilote-Setup-4.2.0.exe", Asset("v4.2.0", "SpokaPilote-Setup-4.2.0.exe"), "zz")));  // empreinte
    }

    [Fact]
    public void Share_listing_takes_the_newest_installer_of_this_architecture()
    {
        var sums = Sha256Sums.Parse($"{ShaA}  SpokaPilote-Setup-4.2.0.exe\n{ShaB}  SpokaPilote-Installer-4.3.0-arm64.exe\n" +
                                    $"{ShaC}  SpokaPilote-Portable-4.2.0-x64.zip\n{ShaC}  SpokaPrint-Setup-9.0.0.exe\n{ShaC}  Autre-Setup-9.9.9.exe\n");
        var x64 = ReleaseManifest.FromShare(sums, "SpokaPilote", "x64", n => @"\\srv\maj\" + n, @"\\srv\maj")!;
        Assert.Equal("v4.2.0", x64.Tag);
        Assert.Equal(2, x64.Assets.Count); // installeur x64 + archive portable de la même version
        var update = UpdateChecker.Select(x64, Current, "x64")!;
        Assert.Equal(@"\\srv\maj\SpokaPilote-Setup-4.2.0.exe", update.DownloadUrl);
        Assert.Equal(ShaA, update.Sha256);
        var arm = ReleaseManifest.FromShare(sums, "SpokaPilote", "arm64", n => n, "")!;
        Assert.Equal("v4.3.0", arm.Tag);
        // SpokaPrint ne prend que ses propres installeurs.
        Assert.Equal("v9.0.0", ReleaseManifest.FromShare(sums, "SpokaPrint", "x64", n => n, "")!.Tag);
        Assert.Null(ReleaseManifest.FromShare(sums, "SpokaPrint", "arm64", n => n, ""));
    }

    // ------------------------------------------------------------------ GitHub directement (sans console)

    [Fact]
    public async Task Up_to_date_costs_one_web_request_and_no_api_call()
    {
        var github = new FakeGitHub();
        github.Routes[Latest()] = _ => Redirect($"https://github.com/{Repo}/releases/tag/v4.1.0");
        var result = await Service(github).CheckAsync(Current, automatic: false, default);
        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Single(github.Requests);
        Assert.Equal(0, github.Count("api.github.com"));
    }

    [Fact]
    public async Task New_version_digest_comes_from_the_release_page_without_api_quota()
    {
        var github = new FakeGitHub();
        github.Routes[Latest()] = _ => Redirect($"https://github.com/{Repo}/releases/tag/v4.2.0");
        github.Routes[PageUrl("v4.2.0")] = _ => Text(Page("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA)));
        var result = await Service(github).CheckAsync(Current, automatic: false, default);
        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.Equal(new Version(4, 2, 0), result.Update!.Version);
        Assert.Equal(ShaA, result.Update.Sha256);
        Assert.Equal(UpdateDigestSource.GitHub, result.Update.DigestSource);
        Assert.Equal(0, github.Count("api.github.com"));

        // Vérification suivante : Release déjà lue, seule la redirection est redemandée.
        github.Requests.Clear();
        Assert.Equal(ShaA, (await Service(github).CheckAsync(Current, automatic: false, default)).Update!.Sha256);
        Assert.Single(github.Requests);
    }

    [Fact]
    public async Task Api_fallback_uses_etag_and_keeps_the_cached_release_on_304()
    {
        var github = new FakeGitHub();
        github.Routes[Latest()] = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("page sans redirection") };
        var etag = "W/\"b827d26d\"";
        github.Routes[ApiLatest()] = req =>
        {
            if (req.Headers.IfNoneMatch.Any(t => t.ToString() == etag)) return new HttpResponseMessage(HttpStatusCode.NotModified);
            var r = Text(ApiJson("v4.2.0", ("SpokaPilote-Setup-4.2.0.exe", ShaA)), "application/json");
            r.Headers.ETag = EntityTagHeaderValue.Parse(etag);
            return r;
        };
        Assert.Equal(ShaA, (await Service(github).CheckAsync(Current, false, default)).Update!.Sha256);
        var second = await Service(github).CheckAsync(Current, false, default);
        Assert.Equal(ShaA, second.Update!.Sha256);
        var apiCalls = github.Requests.Where(r => r.RequestUri!.Host == "api.github.com").ToList();
        Assert.Equal(2, apiCalls.Count);
        Assert.Empty(apiCalls[0].Headers.IfNoneMatch);
        Assert.Equal(etag, apiCalls[1].Headers.IfNoneMatch.Single().ToString());
        Assert.Equal("application/vnd.github+json", apiCalls[1].Headers.Accept.Single().MediaType);
    }

    [Fact]
    public async Task Rate_limit_backs_off_until_reset_without_any_request()
    {
        var github = new FakeGitHub();
        var reset = _clock.Now.AddMinutes(40);
        github.Routes[Latest()] = _ => Redirect($"https://github.com/{Repo}/releases/tag/v4.2.0");
        github.Routes[PageUrl("v4.2.0")] = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable); // page indisponible : API
        github.Routes[ApiTag("v4.2.0")] = _ => RateLimited(reset);

        var first = await Service(github).CheckAsync(Current, false, default);
        Assert.Equal(UpdateCheckStatus.Deferred, first.Status);
        // Reprise annoncée par GitHub, plus 0 à 5 minutes au hasard (ici 0,5 × 300 s) : les postes ne reviennent pas ensemble.
        Assert.Equal(reset.AddSeconds(150), first.RetryAt);
        Assert.Equal(new Version(4, 2, 0), first.LatestVersion);
        Assert.Contains("limite", first.Message);
        Assert.Null(first.Update);

        // Pendant la limitation : aucune requête vers l'API (même pour une vérification demandée).
        github.Requests.Clear();
        _clock.Now = _clock.Now.AddMinutes(10);
        Assert.Equal(UpdateCheckStatus.Deferred, (await Service(github).CheckAsync(Current, false, default)).Status);
        Assert.Equal(0, github.Count("api.github.com"));

        // Juste après l'heure de GitHub, mais avant l'étalement : toujours rien.
        _clock.Now = reset.AddSeconds(60);
        await Service(github).CheckAsync(Current, false, default);
        Assert.Equal(0, github.Count("api.github.com"));

        // Après la reprise : l'API est de nouveau interrogée.
        _clock.Now = reset.AddSeconds(151);
        github.Routes[ApiTag("v4.2.0")] = _ => Text(ApiJson("v4.2.0", ("SpokaPilote-Setup-4.2.0.exe", ShaA)), "application/json");
        var after = await Service(github).CheckAsync(Current, false, default);
        Assert.Equal(ShaA, after.Update!.Sha256);
    }

    [Fact]
    public async Task Automatic_checks_are_spread_and_reuse_the_last_result()
    {
        var github = new FakeGitHub();
        github.Routes[Latest()] = _ => Redirect($"https://github.com/{Repo}/releases/tag/v4.2.0");
        github.Routes[PageUrl("v4.2.0")] = _ => Text(Page("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA)));
        var start = _clock.Now;
        Assert.Equal(UpdateCheckStatus.Available, (await Service(github).CheckAsync(Current, automatic: true, default)).Status);
        var state = JsonDocument.Parse(File.ReadAllText(Path.Combine(_dir, "state.json"))).RootElement;
        // 24 h + étalement (hasard 0,5 × min(24 h / 4, 4 h) = 2 h).
        Assert.Equal(start.AddHours(26), state.GetProperty("nextCheckAt").GetDateTimeOffset());

        github.Requests.Clear();
        _clock.Now = start.AddHours(25);
        var cached = await Service(github).CheckAsync(Current, automatic: true, default);
        Assert.True(cached.FromCache);
        Assert.Equal(ShaA, cached.Update!.Sha256);
        Assert.Empty(github.Requests);
        // Une fois installée, la version gardée ne s'affiche plus.
        Assert.Equal(UpdateCheckStatus.UpToDate, (await Service(github).CheckAsync(new Version(4, 2, 0), automatic: true, default)).Status);
        // Vérification demandée (bouton, commande) : interrogée tout de suite.
        await Service(github).CheckAsync(Current, automatic: false, default);
        Assert.NotEmpty(github.Requests);

        // Échéance passée : nouvelle vérification.
        github.Requests.Clear();
        _clock.Now = start.AddHours(60);
        Assert.False((await Service(github).CheckAsync(Current, automatic: true, default)).FromCache);
        Assert.NotEmpty(github.Requests);
    }

    [Fact]
    public async Task Changing_the_source_discards_the_cached_result()
    {
        var github = new FakeGitHub();
        github.Routes[Latest()] = _ => Redirect($"https://github.com/{Repo}/releases/tag/v4.2.0");
        github.Routes[PageUrl("v4.2.0")] = _ => Text(Page("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA)));
        await Service(github).CheckAsync(Current, automatic: true, default);
        var share = new UpdateSourceConfig(UpdateSourceKind.Share, @"\\srv\maj", UpdateSourceTrust.Strict, TimeSpan.FromHours(24));
        var result = await Service(github, share, share: (_, _) => Task.FromResult($"{ShaB}  SpokaPilote-Setup-4.3.0.exe\n")).CheckAsync(Current, automatic: true, default);
        Assert.False(result.FromCache);
        Assert.Equal(ShaB, result.Update!.Sha256);
        Assert.Equal(UpdateOrigin.Share, result.Update.Origin);
    }

    // ------------------------------------------------------------------ console : relais et règles de confiance

    [Fact]
    public async Task Console_announcement_is_confirmed_by_github_page()
    {
        var github = new FakeGitHub();
        github.Routes[PageUrl("v4.2.0")] = _ => Text(Page("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA)));
        var result = await Service(github, relay: Relay(RelayJson("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA))))
            .CheckAsync(Current, false, default);
        Assert.Equal(UpdateDigestSource.GitHub, result.Update!.DigestSource);
        Assert.Equal(ShaA, result.Update.Sha256);
        Assert.Null(result.Update.TrustProblem);
        // La console remplace la découverte (aucune redirection « latest » ni API) ; seule la page de la Release est lue.
        Assert.Equal(0, github.Count("/releases/latest"));
        Assert.Equal(0, github.Count("api.github.com"));
        Assert.Equal("GitHub (par la console)", result.Source);
    }

    [Fact]
    public async Task Compromised_console_digest_is_replaced_by_github_digest()
    {
        var github = new FakeGitHub();
        github.Routes[PageUrl("v4.2.0")] = _ => Text(Page("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA)));
        // La console annonce une autre empreinte (celle de SON fichier) : seule celle de GitHub fait foi.
        var result = await Service(github, relay: Relay(RelayJson("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaB))))
            .CheckAsync(Current, false, default);
        Assert.Equal(ShaA, result.Update!.Sha256);
        Assert.Null(result.Update.TransportSha256);
    }

    [Fact]
    public async Task Compromised_console_cannot_invent_a_version_or_a_file()
    {
        // Version inexistante sur GitHub (page et API : 404).
        var github = new FakeGitHub();
        var invented = await Service(github, relay: Relay(RelayJson("v9.9.9", Repo, ("SpokaPilote-Setup-9.9.9.exe", ShaB))))
            .CheckAsync(Current, false, default);
        Assert.True(invented.Blocked);
        Assert.Null(invented.Update!.Sha256);
        Assert.Contains("n'existe pas sur GitHub", invented.Update.TrustProblem);
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => UpdateChecker.DownloadAsync(invented.Update, null, new HttpClient(github), default));

        // Fichier absent de la vraie Release.
        github.Routes[PageUrl("v4.2.0")] = _ => Text(Page("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA)));
        var extra = await Service(github, relay: Relay(RelayJson("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0-hotfix.exe", ShaB))), state: "s2.json")
            .CheckAsync(Current, false, default);
        Assert.True(extra.Blocked);
        Assert.Contains("absent de la Release", extra.Update!.TrustProblem);
    }

    [Fact]
    public async Task Console_only_without_github_is_refused_by_default()
    {
        var github = new FakeGitHub { Offline = true };
        var result = await Service(github, ConsoleOnly(), Relay(RelayJson("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaB))))
            .CheckAsync(Current, false, default);
        Assert.Equal(UpdateCheckStatus.Available, result.Status);
        Assert.True(result.Blocked);
        Assert.Null(result.Update!.Sha256);
        Assert.Equal(ShaB, result.Update.TransportSha256);                // transmis au cache de la console, jamais cru
        Assert.Equal(UpdateDigestSource.None, result.Update.DigestSource);
        Assert.Contains("UpdateSourceTrust = console", result.Update.TrustProblem);
        // GitHub injoignable : une seule tentative (pas d'API après l'échec de la page).
        Assert.Single(github.Requests);
        Assert.Throws<UpdateIntegrityException>(() => UpdateChecker.LaunchInstaller(result.Update, Path.Combine(_dir, "x.exe"), false));
    }

    [Fact]
    public async Task Console_digest_is_accepted_only_by_explicit_admin_choice()
    {
        var github = new FakeGitHub { Offline = true };
        var result = await Service(github, ConsoleOnly(UpdateSourceTrust.Console), Relay(RelayJson("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaB))))
            .CheckAsync(Current, false, default);
        Assert.False(result.Blocked);
        Assert.Equal(UpdateDigestSource.Console, result.Update!.DigestSource);
        Assert.Equal(ShaB, result.Update.Sha256);
        // Même avec ce choix, GitHub joignable fait foi.
        github.Offline = false;
        github.Routes[PageUrl("v4.2.0")] = _ => Text(Page("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaA)));
        var online = await Service(github, ConsoleOnly(UpdateSourceTrust.Console), Relay(RelayJson("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaB))), state: "s2.json")
            .CheckAsync(Current, false, default);
        Assert.Equal(UpdateDigestSource.GitHub, online.Update!.DigestSource);
        Assert.Equal(ShaA, online.Update.Sha256);
    }

    [Fact]
    public async Task Signed_running_version_allows_signature_only_path()
    {
        var github = new FakeGitHub { Offline = true };
        var result = await Service(github, ConsoleOnly(), Relay(RelayJson("v4.2.0", Repo, ("SpokaPilote-Setup-4.2.0.exe", ShaB))), publisher: "CN=Spoka, O=Spoka, C=FR")
            .CheckAsync(Current, false, default);
        Assert.False(result.Blocked);
        Assert.Equal(UpdateDigestSource.Signature, result.Update!.DigestSource);
        Assert.Null(result.Update.Sha256);                       // l'empreinte de la console ne fait pas foi
        Assert.Equal(ShaB, result.Update.TransportSha256);
        Assert.Null(result.Update.PortableSha256);               // une archive n'est pas signée : jamais par cette voie
    }

    [Fact]
    public void Signature_only_rules_block_replay_and_other_products()
    {
        const string spoka = "CN=Spoka, O=Spoka, C=FR";
        var valid = new SignatureResult(true, spoka, "OK");
        var identity = new UpdateChecker.InstallerIdentity(new Version(4, 2, 0), "SpokaPilote");
        var v420 = new Version(4, 2, 0);
        Assert.Null(UpdateChecker.CheckSignatureOnly(valid, spoka, identity, v420, Current, "SpokaPilote"));
        // Version en cours non signée : aucune ancre, refus.
        Assert.NotNull(UpdateChecker.CheckSignatureOnly(valid, null, identity, v420, Current, "SpokaPilote"));
        // Installeur non signé, signature invalide, autre éditeur.
        Assert.NotNull(UpdateChecker.CheckSignatureOnly(null, spoka, identity, v420, Current, "SpokaPilote"));
        Assert.NotNull(UpdateChecker.CheckSignatureOnly(new SignatureResult(false, spoka, "altéré"), spoka, identity, v420, Current, "SpokaPilote"));
        Assert.NotNull(UpdateChecker.CheckSignatureOnly(new SignatureResult(true, "CN=Evil", "OK"), spoka, identity, v420, Current, "SpokaPilote"));
        // Rejeu d'un ANCIEN installeur signé présenté comme 4.2.0, ou annoncé comme une version non plus récente.
        Assert.Contains("4.0.1", UpdateChecker.CheckSignatureOnly(valid, spoka, identity with { FileVersion = new Version(4, 0, 1) }, v420, Current, "SpokaPilote"));
        Assert.NotNull(UpdateChecker.CheckSignatureOnly(valid, spoka, identity with { FileVersion = new Version(4, 0, 1) }, new Version(4, 0, 1), Current, "SpokaPilote"));
        // Installeur d'un autre produit du même éditeur (SpokaPrint), ou sans déclaration.
        Assert.Contains("SpokaPrint", UpdateChecker.CheckSignatureOnly(valid, spoka, identity with { ProductName = "SpokaPrint" }, v420, Current, "SpokaPilote"));
        Assert.NotNull(UpdateChecker.CheckSignatureOnly(valid, spoka, new UpdateChecker.InstallerIdentity(null, null), v420, Current, "SpokaPilote"));
    }

    [Fact]
    public void Share_installer_identity_is_checked_when_declared()
    {
        var v = new Version(4, 2, 0);
        Assert.Null(UpdateChecker.CheckInstallerIdentity(new UpdateChecker.InstallerIdentity(null, null), v, "SpokaPilote", required: false));
        Assert.Null(UpdateChecker.CheckInstallerIdentity(new UpdateChecker.InstallerIdentity(new Version(4, 2, 0), "spokapilote"), v, "SpokaPilote", required: false));
        Assert.NotNull(UpdateChecker.CheckInstallerIdentity(new UpdateChecker.InstallerIdentity(new Version(4, 1, 0), null), v, "SpokaPilote", required: false));
        Assert.NotNull(UpdateChecker.CheckInstallerIdentity(new UpdateChecker.InstallerIdentity(null, "Autre"), v, "SpokaPilote", required: false));
    }

    [Fact]
    public async Task Relay_for_another_product_is_ignored()
    {
        var github = new FakeGitHub();
        github.Routes[Latest()] = _ => Redirect($"https://github.com/{Repo}/releases/tag/v4.1.0");
        // Console qui renvoie la Release de SpokaPrint à SpokaPilote : refusée ; en mode github, vérification directe.
        var result = await Service(github, relay: Relay(RelayJson("v9.0.0", "Spokator/SpokaPrint", ("SpokaPrint-Setup-9.0.0.exe", ShaB))))
            .CheckAsync(Current, false, default);
        Assert.Equal(UpdateCheckStatus.UpToDate, result.Status);
        Assert.Equal(1, github.Count("/releases/latest"));
        // En mode console : échec explicite.
        var console = await Service(github, ConsoleOnly(), Relay(RelayJson("v9.0.0", "Spokator/SpokaPrint", ("SpokaPrint-Setup-9.0.0.exe", ShaB))), state: "s2.json")
            .CheckAsync(Current, false, default);
        Assert.Equal(UpdateCheckStatus.Failed, console.Status);
        Assert.Contains("refusée", console.Message);
    }

    [Fact]
    public async Task Old_console_without_relay_falls_back_to_github()
    {
        var github = new FakeGitHub();
        github.Routes[Latest()] = _ => Redirect($"https://github.com/{Repo}/releases/tag/v4.1.0");
        var unavailable = (string _, CancellationToken _) => Task.FromResult(new RelayAnswer(RelayStatus.Unavailable, Message: "Route d'API inconnue."));
        Assert.Equal(UpdateCheckStatus.UpToDate, (await Service(github, relay: unavailable).CheckAsync(Current, false, default)).Status);
        var failing = (string _, CancellationToken _) => Task.FromException<RelayAnswer>(new ServerException("Console injoignable"));
        Assert.Equal(UpdateCheckStatus.UpToDate, (await Service(github, relay: failing).CheckAsync(Current, false, default)).Status);
        // Mode console sans console utilisable : échec explicite, rien vers GitHub.
        github.Requests.Clear();
        var none = await Service(github, ConsoleOnly(), relay: null, state: "s2.json").CheckAsync(Current, false, default);
        Assert.Equal(UpdateCheckStatus.Failed, none.Status);
        Assert.Empty(github.Requests);
    }

    // ------------------------------------------------------------------ dossier interne

    [Fact]
    public async Task Share_source_reads_sha256sums_and_never_github()
    {
        var github = new FakeGitHub();
        var share = new UpdateSourceConfig(UpdateSourceKind.Share, @"\\srv\maj\SpokaPilote", UpdateSourceTrust.Strict, TimeSpan.FromHours(24));
        string? asked = null;
        var result = await Service(github, share, share: (name, _) =>
        {
            asked = name;
            return Task.FromResult($"{ShaA}  SpokaPilote-Setup-4.2.0.exe\n{ShaB}  SpokaPilote-Installer-4.2.0-arm64.exe\n");
        }).CheckAsync(Current, false, default);
        Assert.Equal("SHA256SUMS", asked);
        Assert.Equal(UpdateOrigin.Share, result.Update!.Origin);
        Assert.Equal(UpdateDigestSource.Share, result.Update.DigestSource);
        Assert.Equal(@"\\srv\maj\SpokaPilote\SpokaPilote-Setup-4.2.0.exe", result.Update.DownloadUrl);
        Assert.Equal(ShaA, result.Update.Sha256);
        Assert.Empty(github.Requests);

        var empty = await Service(github, share, share: (_, _) => Task.FromResult($"{ShaA}  autre.exe\n"), state: "s2.json").CheckAsync(Current, false, default);
        Assert.Equal(UpdateCheckStatus.Failed, empty.Status);
        Assert.Contains("SpokaPilote-Setup-X.Y.Z.exe", empty.Message);
        var missing = await Service(github, share, share: (_, _) => Task.FromException<string>(new FileNotFoundException("introuvable")), state: "s3.json")
            .CheckAsync(Current, false, default);
        Assert.Equal(UpdateCheckStatus.Failed, missing.Status);
    }

    [Fact]
    public async Task Share_file_must_match_sha256sums()
    {
        var folder = Path.Combine(_dir, "partage");
        Directory.CreateDirectory(folder);
        var data = RandomNumberGenerator.GetBytes(4096);
        var name = UpdateChecker.PortableAssetName("4.2.0", UpdateChecker.HostArchitecture);
        await File.WriteAllBytesAsync(Path.Combine(folder, name), data);
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        await File.WriteAllTextAsync(Path.Combine(folder, Sha256Sums.FileName), $"{sha}  {name}\n");
        var listing = Sha256Sums.Parse(await UpdateChecker.ReadShareFileAsync(folder, Sha256Sums.FileName, new HttpClient(new FakeGitHub()), default));
        Assert.Equal(sha, listing[name]);
        await Assert.ThrowsAsync<FileNotFoundException>(() => UpdateChecker.ReadShareFileAsync(Path.Combine(_dir, "absent"), Sha256Sums.FileName,
            new HttpClient(new FakeGitHub()), default));

        var update = new UpdateInfo(new Version(4, 2, 0), "v4.2.0", Path.Combine(folder, "SpokaPilote-Setup-4.2.0.exe"), folder, "")
        {
            Origin = UpdateOrigin.Share, DigestSource = UpdateDigestSource.Share, PortableUrl = Path.Combine(folder, name), PortableSha256 = sha,
        };
        var output = Path.Combine(_dir, "sortie");
        var file = await UpdateChecker.DownloadPortableAsync(update, output, null);
        Assert.Equal(data, await File.ReadAllBytesAsync(file));

        // Fichier modifié sur le partage : refusé, rien ne reste.
        File.Delete(file);
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => UpdateChecker.DownloadPortableAsync(update with { PortableSha256 = ShaA }, output, null));
        Assert.Empty(Directory.GetFiles(output));
    }

    // ------------------------------------------------------------------ octets par le cache de la console

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task Console_bytes_are_verified_and_a_forged_copy_falls_back_to_github()
    {
        var genuine = RandomNumberGenerator.GetBytes(8192);
        var forged = RandomNumberGenerator.GetBytes(8192);
        var sha = Convert.ToHexString(SHA256.HashData(genuine)).ToLowerInvariant();
        const string url = "https://github.com/Spokator/SpokaPilote/releases/download/v4.2.0/SpokaPilote-Portable-4.2.0-x64.zip";
        HttpResponseMessage Bytes(byte[] data)
        {
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            r.Content.Headers.ContentLength = data.Length;
            return r;
        }
        Stub ConsoleServing(byte[] data) => new(req => req.RequestUri!.AbsolutePath.EndsWith("/api/cache/status", StringComparison.Ordinal)
            ? Text("{\"enabled\":true,\"catalogs\":true}", "application/json")
            : Bytes(data));

        // Copie fidèle : servie par la console, GitHub jamais contacté.
        var honest = ConsoleServing(genuine);
        var direct = new Stub(_ => throw new InvalidOperationException("GitHub ne doit pas être contacté"));
        var target = Path.Combine(_dir, "a.zip");
        await UpdateChecker.DownloadVerifiedAsync(url, genuine.Length, sha, target, null, new HttpClient(direct), default, "https://github.com/r",
            console: new ConsoleCache(new Uri("https://console.exemple.fr/"), "jeton", ConsoleCacheMode.Auto, true, honest));
        Assert.Equal(genuine, await File.ReadAllBytesAsync(target));
        Assert.Contains(honest.Requests, u => u.Query.Contains("sha256=" + sha, StringComparison.Ordinal));

        // Copie falsifiée : refusée, téléchargement direct depuis GitHub.
        var evil = ConsoleServing(forged);
        var github = new Stub(_ => Bytes(genuine));
        var target2 = Path.Combine(_dir, "b.zip");
        await UpdateChecker.DownloadVerifiedAsync(url, genuine.Length, sha, target2, null, new HttpClient(github), default, "https://github.com/r",
            console: new ConsoleCache(new Uri("https://console.exemple.fr/"), "jeton", ConsoleCacheMode.Auto, true, evil));
        Assert.Equal(genuine, await File.ReadAllBytesAsync(target2));
        Assert.Single(github.Requests);
    }

    [Fact]
    public async Task Blocked_update_is_never_downloaded_or_launched()
    {
        var stub = new Stub(_ => throw new InvalidOperationException("aucune requête attendue"));
        var update = new UpdateInfo(new Version(4, 2, 0), "v4.2.0", Asset("v4.2.0", "SpokaPilote-Setup-4.2.0.exe"), "https://github.com/r", "")
        {
            DigestSource = UpdateDigestSource.None, TransportSha256 = ShaB, TrustProblem = "aucune empreinte de confiance",
        };
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => UpdateChecker.DownloadAsync(update, null, new HttpClient(stub), default));
        await Assert.ThrowsAsync<UpdateIntegrityException>(() => UpdateChecker.DownloadPortableAsync(update with { PortableUrl = "x", PortableSha256 = ShaA }, _dir, null));
        Assert.Empty(stub.Requests);
    }
}
