using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;

namespace SpokaPilote.Core.Online;

/// <summary>D'où viennent les octets de l'installeur.</summary>
public enum UpdateOrigin
{
    /// <summary>Release GitHub (directement, ou par le cache de la console qui la télécharge sur GitHub).</summary>
    GitHub,
    /// <summary>Dossier interne configuré par l'administrateur (<see cref="Settings.UpdateSource"/>).</summary>
    Share,
}

/// <summary>Ce qui authentifie l'installeur avant son lancement (voir <see cref="UpdateService"/>).</summary>
public enum UpdateDigestSource
{
    /// <summary>Empreinte SHA-256 obtenue de GitHub par le poste lui-même (API ou page de la Release).</summary>
    GitHub,
    /// <summary>Empreinte du SHA256SUMS du dossier interne configuré par l'administrateur.</summary>
    Share,
    /// <summary>Empreinte relayée par la console, acceptée par choix explicite (UpdateSourceTrust = console).</summary>
    Console,
    /// <summary>
    /// Aucune empreinte indépendante : signature Authenticode valide de l'éditeur de la version en cours, produit et
    /// version déclarés par l'installeur identiques à ceux annoncés, version plus récente que l'installée.
    /// </summary>
    Signature,
    /// <summary>Rien n'authentifie l'installeur : il n'est jamais téléchargé (<see cref="UpdateInfo.TrustProblem"/>).</summary>
    None,
}

/// <param name="Size">Taille de l'installeur annoncée par GitHub (0 = inconnue).</param>
/// <param name="Sha256">
/// SHA-256 de l'installeur auquel le poste fait confiance (<see cref="DigestSource"/>), en minuscules, ou null. Jamais une
/// empreinte relayée par la console sans choix explicite de l'administrateur (<see cref="TransportSha256"/>).
/// </param>
public sealed record UpdateInfo(Version Version, string Tag, string DownloadUrl, string ReleaseUrl, string Notes, long Size = 0, string? Sha256 = null)
{
    /// <summary>Archive portable de cette architecture (SpokaPilote-Portable-X.Y.Z-arch.zip), ou null si la Release n'en a pas.</summary>
    public string? PortableUrl { get; init; }
    public long PortableSize { get; init; }
    public string? PortableSha256 { get; init; }

    /// <summary>Provenance des octets (défaut : Release GitHub).</summary>
    public UpdateOrigin Origin { get; init; } = UpdateOrigin.GitHub;
    /// <summary>Ce qui authentifie l'installeur (défaut : empreinte publiée par GitHub, lue par le poste).</summary>
    public UpdateDigestSource DigestSource { get; init; } = UpdateDigestSource.GitHub;
    /// <summary>
    /// Empreinte annoncée par la console, transmise à son cache (qui la vérifie de son côté) quand le poste n'en a pas
    /// d'autre ; elle n'authentifie JAMAIS l'installeur aux yeux du poste.
    /// </summary>
    public string? TransportSha256 { get; init; }
    /// <summary>Non null : aucune empreinte de confiance, rien n'est téléchargé ni lancé (la raison, prête à afficher).</summary>
    public string? TrustProblem { get; init; }
}

/// <summary>L'installeur téléchargé ne correspond pas à ce que GitHub annonce : il est supprimé et jamais exécuté.</summary>
public sealed class UpdateIntegrityException(string message) : Exception(message);

/// <summary>
/// Vérifie la dernière version publiée et télécharge son installeur, depuis la source configurée
/// (<see cref="Settings.UpdateSource"/> : GitHub, par la console quand elle est configurée ; console seule ; dossier
/// interne). Le dépôt interrogé est celui du produit en vigueur (<see cref="AppIdentity.UpdateRepository"/>) : un produit
/// construit sur ce moteur ne reçoit jamais les Releases de SpokaPilote.
/// </summary>
public static class UpdateChecker
{
    /// <summary>Dépôt des Releases de SpokaPilote (identité par défaut).</summary>
    public const string Repository = "Spokator/SpokaPilote";
    /// <summary>Dépôt interrogé : celui du produit en vigueur.</summary>
    public static string CurrentRepository => AppIdentity.Current.UpdateRepository;
    /// <summary>Préfixe des archives portables. Ne contient jamais « Setup » ni « Installer » (voir <see cref="PortableAssetName"/>).</summary>
    public const string PortablePrefix = "SpokaPilote-Portable-";

    /// <summary>
    /// Nom de l'archive portable publiée (scripts\build-installer.ps1) : « SpokaPilote-Portable-3.1.0-x64.zip ».
    /// Contrat : ni « Setup » ni « Installer » dans le nom (les versions 1.0.x prennent le premier « Setup* » venu
    /// comme installeur) et extension .zip (jamais retenue comme installeur par <see cref="Parse(JsonElement, Version, string)"/>).
    /// </summary>
    public static string PortableAssetName(string version, string architecture) => $"{PortablePrefix}{version}-{architecture}.zip";
    public static string ReleasesPage => $"https://github.com/{CurrentRepository}/releases/latest";

    public static Version CurrentVersion
    {
        get
        {
            var info = Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                       ?? typeof(UpdateChecker).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var clean = info?.Split('+', '-')[0];
            return Version.TryParse(clean, out var v) ? v : new Version(0, 0, 0);
        }
    }

    // ------------------------------------------------------------------ vérification

    /// <summary>
    /// Vérification complète depuis la source configurée (<see cref="Settings.UpdateSource"/>), pour le produit en
    /// vigueur. <paramref name="automatic"/> (bandeau au démarrage de l'interface) : au plus une vérification par
    /// <see cref="Settings.UpdateCheckIntervalHours"/>, étalée au hasard, sinon le dernier résultat connu. Une
    /// vérification demandée (commande, tâche distante, bouton) interroge la source, sauf pendant une limitation GitHub
    /// (reprise à l'heure annoncée par GitHub). Ne lève pas d'exception pour un échec attendu : le résultat l'explique.
    /// </summary>
    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(Version current, bool automatic = false, CancellationToken ct = default)
    {
        // Édition Microsoft Store : aucune source n'est interrogée, le Store met l'application à jour (règles du Store).
        if (AppDistribution.IsStorePackage) return StoreManaged;
        var settings = Settings.Load();
        UpdateSourceConfig config;
        try
        {
            config = UpdateSourceConfig.From(settings);
        }
        catch (UpdateSourceException ex)
        {
            return new UpdateCheckResult(UpdateCheckStatus.Failed, null, ex.Message);
        }
        return await CreateService(config, settings).CheckAsync(current, automatic, ct).ConfigureAwait(false);
    }

    /// <summary>Résultat de toute vérification dans l'édition Microsoft Store (<see cref="UpdateCheckStatus.ManagedByStore"/>).</summary>
    public static UpdateCheckResult StoreManaged => new(UpdateCheckStatus.ManagedByStore, null, AppDistribution.StoreUpdateMessage) { Source = "Microsoft Store" };

    /// <summary>Refus de tout téléchargement ou lancement d'installeur dans l'édition Microsoft Store.</summary>
    private static void RefuseInStoreEdition()
    {
        if (AppDistribution.IsStorePackage) throw new InvalidOperationException(AppDistribution.StoreUpdateMessage);
    }

    /// <summary>Source configurée, en une ligne (« spokapilote config », « server status ») ; le message d'erreur si elle est invalide.</summary>
    public static string DescribeSource(Settings settings)
    {
        if (AppDistribution.IsStorePackage) return "Microsoft Store (édition Microsoft Store : UpdateSource est ignoré)";
        try
        {
            return UpdateSourceConfig.From(settings).Describe();
        }
        catch (UpdateSourceException ex)
        {
            return ex.Message;
        }
    }

    internal static UpdateService CreateService(UpdateSourceConfig config, Settings settings)
    {
        var identity = AppIdentity.Current;
        string? statePath = null;
        try
        {
            statePath = Path.Combine(AppPaths.CacheSubdirectory("updates"), AppPaths.SafeName(identity.UpdateRepository) + ".json");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"Cache des mises à jour indisponible : {ex.Message}");
        }
        return new UpdateService(config, identity, new UpdateEnvironment
        {
            GitHub = DownloadClient.Value,
            Relay = RelayFor(settings),
            ReadShareFile = config.Location is { } location ? (name, ct) => ReadShareFileAsync(location, name, DownloadClient.Value, ct) : null,
            StatePath = statePath,
            RunningPublisher = () => RunningPublisher.Value,
            GitHubTimeout = config.Kind == UpdateSourceKind.Console ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(20),
        });
    }

    /// <summary>Relais de la console : seulement avec une console et un jeton (processus administrateur ou SYSTEM).</summary>
    private static Func<string, CancellationToken, Task<RelayAnswer>>? RelayFor(Settings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.ServerUrl) || string.IsNullOrWhiteSpace(settings.ServerToken)) return null;
        try
        {
            return new ServerClient(settings).GetUpdateReleaseAsync;
        }
        catch (ServerException)
        {
            return null;
        }
    }

    /// <summary>
    /// Dernière Release publiée du produit en vigueur, si plus récente, depuis la source configurée. Compatibilité
    /// (SpokaPrint et versions antérieures) : null si à jour ou si la vérification a échoué ; une version annoncée sans
    /// empreinte de confiance est renvoyée avec <see cref="UpdateInfo.TrustProblem"/> (son téléchargement est refusé).
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken ct = default) =>
        (await CheckForUpdatesAsync(current, automatic: false, ct).ConfigureAwait(false)).Update;

    /// <summary>
    /// Dernière Release publiée de <paramref name="repository"/> (« propriétaire/nom »), si plus récente, lue
    /// directement dans l'API GitHub (sans la source configurée, sans cache). Null si à jour ou en cas d'échec (dont la
    /// limitation de l'API : 60 requêtes par heure et par adresse IP publique).
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(Version current, string repository, CancellationToken ct = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(repository, @"^[A-Za-z0-9_.\-]+/[A-Za-z0-9_.\-]+$") || !GitHubReleases.IsValidRepository(repository))
            throw new ArgumentException($"Dépôt GitHub invalide : {repository}", nameof(repository));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await Http.Client.SendAsync(request, cts.Token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cts.Token).ConfigureAwait(false);
        return Parse(doc.RootElement, current);
    }

    /// <summary>« arm64 » ou « x64 » : l'installeur publié pour cette architecture.</summary>
    public static string HostArchitecture =>
        System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";

    internal static UpdateInfo? Parse(JsonElement release, Version current) => Parse(release, current, HostArchitecture);

    /// <summary>Release GitHub (JSON de l'API) → installeur de cette architecture, si la version est plus récente.</summary>
    public static UpdateInfo? Parse(JsonElement release, Version current, string architecture) =>
        ReleaseManifest.FromGitHubJson(release) is { } manifest ? Select(manifest, current, architecture) : null;

    /// <summary>Version publiée (toutes sources) → installeur de cette architecture, si la version est plus récente.</summary>
    public static UpdateInfo? Select(ReleaseManifest release, Version current, string architecture)
    {
        if (release.Version is not { } version || Normalize(version) <= Normalize(current)) return null;

        ReleaseAsset? installer = null, portable = null;
        foreach (var asset in release.Assets)
        {
            var name = asset.Name;
            var isArm = name.Contains("arm64", StringComparison.OrdinalIgnoreCase);
            var isPortable = name.StartsWith(PortablePrefix, StringComparison.OrdinalIgnoreCase);
            // x64 : « SpokaPilote-Setup-X.exe » ; ARM64 : « SpokaPilote-Installer-X-arm64.exe ». L'installeur ARM64 ne
            // contient volontairement pas « Setup » : les versions 1.0.x prennent le premier « Setup*.exe » venu.
            // Une archive portable (.zip) n'est jamais un installeur.
            var isInstaller = !isPortable && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                              (name.Contains("Setup", StringComparison.OrdinalIgnoreCase) || name.Contains("Installer", StringComparison.OrdinalIgnoreCase));
            if (isInstaller && installer == null && isArm == (architecture == "arm64")) installer = asset;
            else if (isPortable && portable == null && name.EndsWith($"-{architecture}.zip", StringComparison.OrdinalIgnoreCase)) portable = asset;
        }
        if (installer == null) return null;

        var page = string.IsNullOrEmpty(release.HtmlUrl) ? ReleasesPage : release.HtmlUrl;
        return new UpdateInfo(version, release.Tag, installer.Url, page, release.Notes, installer.Size, installer.Sha256)
        {
            PortableUrl = portable?.Url,
            PortableSize = portable?.Size ?? 0,
            PortableSha256 = portable?.Sha256,
        };
    }

    /// <summary>« sha256:ABCD… » → « abcd… » ; tout autre format → null.</summary>
    internal static string? ParseDigest(string? digest) => GitHubReleases.ParseDigest(digest);

    /// <summary>null si l'installeur correspond à ce que GitHub annonce, sinon la raison.</summary>
    internal static string? CheckIntegrity(UpdateInfo update, long length, string sha256Hex) =>
        CheckIntegrity(update.Size, update.Sha256, length, sha256Hex);

    internal static string? CheckIntegrity(long expectedSize, string? expectedSha256, long length, string sha256Hex)
    {
        if (expectedSha256 is null)
            return "GitHub n'annonce pas l'empreinte SHA-256 du fichier";
        if (expectedSize > 0 && length != expectedSize)
            return $"fichier incomplet ({length:N0} octets reçus sur {expectedSize:N0})";
        if (!string.Equals(expectedSha256, sha256Hex, StringComparison.OrdinalIgnoreCase))
            return "l'empreinte du fichier ne correspond pas à celle publiée";
        return null;
    }

    /// <summary>
    /// Hôtes EXACTS d'un téléchargement de Release : github.com (adresse publiée dans la Release), puis les serveurs de
    /// fichiers vers lesquels GitHub redirige. Chaque redirection est vérifiée.
    /// </summary>
    internal static string[] ReleaseDownloadHosts => GitHubReleases.DownloadHosts;

    internal static bool IsReleaseDownloadHost(Uri uri) => GitHubReleases.IsDownloadHost(uri);

    /// <summary>Adresse d'un fichier de Release du produit en vigueur : https://github.com/&lt;dépôt&gt;/releases/download/&lt;tag&gt;/&lt;fichier&gt;</summary>
    internal static bool IsCurrentProductReleaseUrl(Uri uri) => GitHubReleases.IsReleaseAsset(uri, CurrentRepository);

    /// <summary>Client sans redirection automatique : chaque saut est contrôlé (<see cref="ReleaseDownloadHosts"/>).</summary>
    private static readonly Lazy<HttpClient> DownloadClient = new(() =>
    {
        var handler = new System.Net.Http.SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = true,
            DefaultProxyCredentials = System.Net.CredentialCache.DefaultCredentials,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.Add(new System.Net.Http.Headers.ProductInfoHeaderValue(AppIdentity.Current.ProductName, CurrentVersion.ToString(3)));
        return client;
    });

    // ------------------------------------------------------------------ téléchargement

    /// <summary>
    /// Télécharge l'installeur dans un « .part » (par le cache de la console quand elle est configurée, sinon depuis
    /// GitHub, ou depuis le dossier interne), contrôle taille et SHA-256 (empreinte de confiance OBLIGATOIRE, voir
    /// <see cref="UpdateDigestSource"/>), puis la signature Authenticode s'il est signé (<see cref="CheckInstallerSignature(string)"/>),
    /// et seulement ensuite lui donne son nom définitif. En cas d'échec, le fichier partiel est supprimé : un installeur
    /// abîmé, altéré ou sans empreinte de confiance n'est jamais lancé.
    /// </summary>
    public static Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, CancellationToken ct = default) =>
        DownloadAsync(update, progress, DownloadClient.Value, ct, ConsoleCache.Current);

    internal static Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress, HttpClient client, CancellationToken ct, ConsoleCache? console = null)
    {
        RefuseInStoreEdition();
        if (AppPaths.IsPortable)
            throw new InvalidOperationException("Mode portable : l'installeur n'est pas téléchargé (utilisez l'archive portable).");
        if (update.TrustProblem is { } problem) throw new UpdateIntegrityException(problem);
        var identity = AppIdentity.Current;
        var target = Path.Combine(Path.GetTempPath(), identity.DataFolderName, $"{identity.ProductName}-Setup-{update.Version}.exe");
        return update.Origin == UpdateOrigin.Share
            ? DownloadFromShareAsync(update, update.DownloadUrl, update.Size, update.Sha256, target, progress, client, ct)
            : DownloadVerifiedAsync(update.DownloadUrl, update.Size, update.Sha256, target, progress, client, ct, update.ReleaseUrl, update, console);
    }

    /// <summary>
    /// Mode portable : télécharge l'archive portable de la nouvelle version dans <paramref name="folder"/> (sur la clé),
    /// contrôle taille et SHA-256 (empreinte de confiance obligatoire) et renvoie son chemin. Rien n'est extrait ni
    /// exécuté : le technicien remplace lui-même la copie portable, SpokaPilote fermé.
    /// </summary>
    public static Task<string> DownloadPortableAsync(UpdateInfo update, string folder, IProgress<double>? progress, CancellationToken ct = default)
    {
        RefuseInStoreEdition();
        if (update.TrustProblem is { } problem) throw new UpdateIntegrityException(problem);
        if (update.PortableUrl is null)
            throw new UpdateIntegrityException($"La version {update.Version.ToString(3)} ne publie pas d'archive portable pour {HostArchitecture} : voir {update.ReleaseUrl}.");
        // Une archive n'est pas signée dans son ensemble : il lui faut toujours une empreinte de confiance.
        if (update.PortableSha256 is null || update.DigestSource is UpdateDigestSource.Signature or UpdateDigestSource.None)
            throw new UpdateIntegrityException($"Aucune empreinte SHA-256 de confiance pour l'archive portable : téléchargez-la depuis {update.ReleaseUrl}.");
        var target = Path.Combine(folder, PortableAssetName(update.Version.ToString(3), HostArchitecture));
        return update.Origin == UpdateOrigin.Share
            ? DownloadFromShareAsync(update, update.PortableUrl, update.PortableSize, update.PortableSha256, target, progress, DownloadClient.Value, ct)
            : DownloadVerifiedAsync(update.PortableUrl, update.PortableSize, update.PortableSha256, target, progress, DownloadClient.Value, ct, update.ReleaseUrl,
                update, ConsoleCache.Current);
    }

    internal static async Task<string> DownloadVerifiedAsync(string url, long expectedSize, string? expectedSha256, string target,
        IProgress<double>? progress, HttpClient client, CancellationToken ct, string releaseUrl, UpdateInfo? update = null, ConsoleCache? console = null)
    {
        var uri = new Uri(url);
        // Release GitHub du produit en vigueur uniquement (« https://github.com/<dépôt>/releases/download/... », hôte
        // exact) : un produit construit sur ce moteur ne télécharge jamais l'installeur d'un autre.
        if (!IsCurrentProductReleaseUrl(uri))
            throw new UpdateIntegrityException($"Adresse de mise à jour inattendue : seule une Release GitHub de {AppIdentity.Current.ProductName} est acceptée.");
        var isInstaller = !target.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var signatureOnly = isInstaller && update?.DigestSource == UpdateDigestSource.Signature;
        // Sans empreinte de confiance (ni signature de l'éditeur), rien ne permet de vérifier le fichier : il n'est même pas téléchargé.
        if (!signatureOnly && expectedSha256 is null)
            throw new UpdateIntegrityException($"GitHub n'annonce pas l'empreinte SHA-256 de ce fichier : mise à jour refusée. Téléchargez-la depuis {releaseUrl}.");
        if (signatureOnly && RunningPublisher.Value is null)
            throw new UpdateIntegrityException("Aucune empreinte de confiance et version en cours non signée : mise à jour refusée.");

        var part = target + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string? Verify(long length, string sha256Hex)
        {
            var problem = signatureOnly ? null : CheckIntegrity(expectedSize, expectedSha256, length, sha256Hex);
            if (problem is null && signatureOnly) problem = CheckSignatureOnly(part, update!.Version);
            else if (problem is null && isInstaller) problem = CheckInstallerSignature(part);
            return problem;
        }
        try
        {
            // 1. Cache de la console (transport seulement) : la copie reçue n'est gardée que si elle passe les mêmes contrôles.
            var hint = expectedSha256 ?? update?.TransportSha256;
            if (console is not null && hint is not null)
            {
                IProgress<double>? p = progress;
                if (await console.TryDownloadFileAsync(uri, part, hint, null, null,
                        (done, total) => { if (total is > 0) p?.Report(done * 100.0 / total.Value); }, ct).ConfigureAwait(false))
                {
                    var (length, sha) = HashFile(part);
                    if (Verify(length, sha) is not { } refused)
                    {
                        File.Move(part, target, true);
                        return target;
                    }
                    console.ReportRejected(uri, refused);
                    TryDelete(part);
                }
            }

            // 2. Directement depuis GitHub.
            using var response = await GetFollowingReleaseRedirectsAsync(client, uri, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? expectedSize;
            var (done, hash) = await CopyHashingAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), part, total, progress, ct).ConfigureAwait(false);
            var problem = Verify(done, hash);
            if (problem != null) throw new UpdateIntegrityException((isInstaller ? "Installeur refusé : " : "Archive portable refusée : ") + problem + ".");
            File.Move(part, target, true);
            return target;
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    /// <summary>
    /// Dossier interne (UNC, local ou HTTPS sans redirection) : copie dans un « .part » local, empreinte du SHA256SUMS
    /// obligatoire, signature (si l'installeur est signé, ou si la version en cours l'est) et version déclarée vérifiées.
    /// </summary>
    private static async Task<string> DownloadFromShareAsync(UpdateInfo update, string source, long expectedSize, string? expectedSha256, string target,
        IProgress<double>? progress, HttpClient client, CancellationToken ct)
    {
        if (expectedSha256 is null)
            throw new UpdateIntegrityException($"{Sha256Sums.FileName} ne donne pas l'empreinte de {Path.GetFileName(source)} : mise à jour refusée.");
        var isInstaller = !target.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        var part = target + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        try
        {
            long done;
            string hash;
            if (source.Contains("://", StringComparison.Ordinal))
            {
                using var response = await client.GetAsync(new Uri(source), HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new UpdateIntegrityException($"Mise à jour refusée : le dossier interne redirige vers {response.Headers.Location} (redirections refusées).");
                response.EnsureSuccessStatusCode();
                (done, hash) = await CopyHashingAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), part,
                    response.Content.Headers.ContentLength ?? expectedSize, progress, ct).ConfigureAwait(false);
            }
            else
            {
                var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
                (done, hash) = await CopyHashingAsync(input, part, input.Length, progress, ct).ConfigureAwait(false);
            }
            var problem = CheckIntegrity(expectedSize, expectedSha256, done, hash);
            if (problem is null && isInstaller) problem = CheckInstallerSignature(part) ?? CheckInstallerIdentity(part, update.Version, required: false);
            if (problem != null)
                throw new UpdateIntegrityException((isInstaller ? "Installeur refusé : " : "Archive portable refusée : ") +
                                                   problem.Replace("celle publiée", $"celle du {Sha256Sums.FileName}", StringComparison.Ordinal) + ".");
            File.Move(part, target, true);
            return target;
        }
        catch
        {
            TryDelete(part);
            throw;
        }
    }

    internal static async Task<string> ReadShareFileAsync(string location, string name, HttpClient client, CancellationToken ct)
    {
        var path = UpdateService.ShareFile(location, name);
        if (location.Contains("://", StringComparison.Ordinal))
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var response = await client.GetAsync(new Uri(path), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.OK)
                throw new IOException($"{path} : réponse {(int)response.StatusCode}{((int)response.StatusCode is >= 300 and < 400 ? " (redirections refusées)" : "")}");
            if (response.Content.Headers.ContentLength > Sha256Sums.MaxBytes) throw new IOException($"{path} trop volumineux");
            var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token).ConfigureAwait(false);
            if (bytes.Length > Sha256Sums.MaxBytes) throw new IOException($"{path} trop volumineux");
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException($"{path} introuvable (dossier interne des mises à jour)");
        if (info.Length > Sha256Sums.MaxBytes) throw new IOException($"{path} trop volumineux");
        return await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
    }

    private static async Task<(long Length, string Sha256)> CopyHashingAsync(Stream source, string part, long total, IProgress<double>? progress, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long done = 0;
        await using (source)
        await using (var file = File.Create(part))
        {
            var buffer = new byte[81920];
            int n;
            while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                hash.AppendData(buffer, 0, n);
                done += n;
                if (total > 0) progress?.Report(done * 100.0 / total);
            }
        }
        return (done, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static (long Length, string Sha256) HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return (stream.Length, Convert.ToHexString(SHA256.HashData(stream)));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* au mieux */ }
    }

    /// <summary>
    /// GET qui suit au plus 5 redirections, chacune vers un hôte exact de <see cref="ReleaseDownloadHosts"/> en HTTPS (et,
    /// sur github.com, une Release du produit en vigueur) ; toute autre destination est refusée.
    /// </summary>
    private static async Task<HttpResponseMessage> GetFollowingReleaseRedirectsAsync(HttpClient client, Uri uri, CancellationToken ct)
    {
        var current = uri;
        for (var hop = 0; ; hop++)
        {
            var response = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location is not { } location) return response;
            response.Dispose();
            var next = location.IsAbsoluteUri ? location : new Uri(current, location);
            if (hop >= 5) throw new UpdateIntegrityException("Mise à jour refusée : trop de redirections.");
            if (!GitHubReleases.IsDownloadHop(next, CurrentRepository))
                throw new UpdateIntegrityException($"Mise à jour refusée : redirection vers {next.Host}, hors des serveurs de fichiers de GitHub.");
            current = next;
        }
    }

    // ------------------------------------------------------------------ signature et identité

    /// <summary>Signataire de l'exécutable en cours s'il est signé (signature valide) : éditeur attendu des mises à jour.</summary>
    private static readonly Lazy<string?> RunningPublisher = new(() =>
    {
        try
        {
            if (Environment.ProcessPath is not { } exe) return null;
            var sig = SignatureVerifier.Verify(exe);
            return sig.IsValid ? sig.Signer : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    });

    /// <summary>Contrôle Authenticode de l'installeur téléchargé ; null = accepté, sinon la raison du refus.</summary>
    internal static string? CheckInstallerSignature(string path)
    {
        var signed = SignatureVerifier.GetSigner(path) is not null;
        return CheckInstallerSignature(signed ? SignatureVerifier.Verify(path) : null, RunningPublisher.Value);
    }

    /// <summary>
    /// Règle de signature de l'installeur (<paramref name="installer"/> null = non signé) :
    /// <list type="bullet">
    /// <item>signé : la signature doit être valide et, si la version en cours est elle-même signée
    ///   (<paramref name="expectedPublisher"/>), du MÊME éditeur ;</item>
    /// <item>non signé (Releases actuelles) : accepté sur la seule empreinte SHA-256 de confiance, sauf si la version en
    ///   cours est signée (une mise à jour ne fait jamais perdre la signature).</item>
    /// </list>
    /// </summary>
    internal static string? CheckInstallerSignature(SignatureResult? installer, string? expectedPublisher)
    {
        if (installer is null)
            return expectedPublisher is null ? null : $"installeur non signé, alors que la version en cours est signée par {expectedPublisher}";
        if (!installer.IsValid) return $"signature de l'installeur invalide ({installer.Detail})";
        if (expectedPublisher is not null && !TrustPolicy.SamePublisher(installer.Signer, expectedPublisher))
            return $"installeur signé par {installer.Signer}, éditeur attendu : {expectedPublisher}";
        return null;
    }

    /// <summary>Version et produit déclarés par l'installeur (ressource de version : VersionInfoVersion d'Inno Setup).</summary>
    internal sealed record InstallerIdentity(Version? FileVersion, string? ProductName);

    internal static InstallerIdentity ReadInstallerIdentity(string path)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        var hasVersion = info.FileMajorPart != 0 || info.FileMinorPart != 0 || info.FileBuildPart != 0;
        return new InstallerIdentity(hasVersion ? new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) : null,
            string.IsNullOrWhiteSpace(info.ProductName) ? null : info.ProductName.Trim());
    }

    private static string? CheckInstallerIdentity(string path, Version expected, bool required) =>
        CheckInstallerIdentity(ReadInstallerIdentity(path), expected, AppIdentity.Current.ProductName, required);

    /// <summary>
    /// L'installeur déclare-t-il la version annoncée (X.Y.Z) et le produit en vigueur ? <paramref name="required"/> :
    /// une déclaration absente est un refus (installeur accepté sur sa seule signature) ; sinon seule une déclaration
    /// présente et différente l'est (dossier interne).
    /// </summary>
    internal static string? CheckInstallerIdentity(InstallerIdentity identity, Version expected, string productName, bool required)
    {
        var want = new Version(expected.Major, expected.Minor, Math.Max(0, expected.Build));
        if (identity.FileVersion is null)
        {
            if (required) return "l'installeur ne déclare pas sa version";
        }
        else if (identity.FileVersion != want)
            return $"l'installeur déclare la version {identity.FileVersion}, attendue {want}";
        if (identity.ProductName is null)
        {
            if (required) return "l'installeur ne déclare pas de nom de produit";
        }
        else if (!identity.ProductName.Equals(productName, StringComparison.OrdinalIgnoreCase))
            return $"l'installeur est celui de « {identity.ProductName} », attendu {productName}";
        return null;
    }

    private static string? CheckSignatureOnly(string path, Version expected)
    {
        var signed = SignatureVerifier.GetSigner(path) is not null;
        return CheckSignatureOnly(signed ? SignatureVerifier.Verify(path) : null, RunningPublisher.Value, ReadInstallerIdentity(path), expected,
            CurrentVersion, AppIdentity.Current.ProductName);
    }

    /// <summary>
    /// Installeur sans empreinte indépendante (GitHub injoignable, console non crue) : accepté seulement si la version en
    /// cours est signée, s'il est signé par le MÊME éditeur (signature valide), s'il déclare le même produit et la version
    /// annoncée, et si celle-ci est plus récente que l'installée. Une console compromise ne peut donc servir qu'une vraie
    /// version plus récente de ce produit, signée par son éditeur — jamais un ancien installeur signé (rejeu), celui d'un
    /// autre produit du même éditeur, ni un programme quelconque.
    /// </summary>
    internal static string? CheckSignatureOnly(SignatureResult? installer, string? runningPublisher, InstallerIdentity identity, Version expected,
        Version current, string productName)
    {
        if (runningPublisher is null) return "aucune empreinte de confiance, et la version en cours n'est pas signée";
        if (installer is null) return $"installeur non signé (éditeur attendu : {runningPublisher})";
        if (CheckInstallerSignature(installer, runningPublisher) is { } problem) return problem;
        if (Normalize(expected) <= Normalize(current)) return $"la version {expected.ToString(3)} n'est pas plus récente que la version installée";
        return CheckInstallerIdentity(identity, expected, productName, required: true);
    }

    // ------------------------------------------------------------------ lancement

    /// <summary>
    /// Lance l'installeur en mode silencieux (il ferme SpokaPilote et met à jour). Avec <paramref name="relaunch"/>,
    /// l'installeur relance l'interface à la fin (paramètre /RELAUNCH=1 interprété par SpokaPilote.iss). Juste avant le
    /// lancement, le fichier est ouvert en lecture seule SANS partage en écriture ni suppression (il ne peut plus être
    /// remplacé), puis son SHA-256 et sa signature sont revérifiés : rien n'est lancé sans empreinte de confiance
    /// concordante (ou, à défaut, sans la signature de l'éditeur de la version en cours, produit et version vérifiés).
    /// </summary>
    public static void LaunchInstaller(UpdateInfo update, string installerPath, bool relaunch)
    {
        // Édition Microsoft Store : jamais d'installeur classique (il s'installerait à côté du paquet).
        RefuseInStoreEdition();
        if (AppPaths.IsPortable)
            throw new InvalidOperationException("Mode portable : l'installeur n'est jamais lancé depuis une copie portable.");
        if (update.TrustProblem is { } trust) throw new UpdateIntegrityException(trust);
        var signatureOnly = update.DigestSource == UpdateDigestSource.Signature;
        if (!signatureOnly && update.Sha256 is null)
            throw new UpdateIntegrityException($"GitHub n'annonce pas l'empreinte SHA-256 de l'installeur : il n'est pas lancé. Voir {update.ReleaseUrl}.");
        using var locked = new FileStream(installerPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        var problem = signatureOnly
            ? CheckSignatureOnly(installerPath, update.Version)
            : CheckIntegrity(update.Size, update.Sha256, locked.Length, Convert.ToHexString(SHA256.HashData(locked)))
              ?? CheckInstallerSignature(installerPath)
              ?? (update.Origin == UpdateOrigin.Share ? CheckInstallerIdentity(installerPath, update.Version, required: false) : null);
        if (problem is not null) throw new UpdateIntegrityException($"Installeur refusé au lancement : {problem}.");
        var args = relaunch
            ? "/SILENT /SUPPRESSMSGBOXES /NORESTART /RELAUNCH=1"
            : "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART";
        Process.Start(new ProcessStartInfo(installerPath, args) { UseShellExecute = true, Verb = "runas" });
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
}
