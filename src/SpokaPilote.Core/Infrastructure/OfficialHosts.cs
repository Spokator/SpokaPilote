namespace SpokaPilote.Core.Infrastructure;

/// <summary>
/// Liste des domaines officiels, partagée par le client (<see cref="TrustPolicy"/>) et par la console centrale (cache de
/// pilotes, qui n'accepte de télécharger que ce que le client accepterait lui-même). Ce fichier est compilé tel quel dans
/// SpokaPilote.Server (lien de fichier dans le .csproj) : il ne doit dépendre que de la bibliothèque de base, sans rien de
/// propre à Windows.
/// </summary>
internal static class OfficialHosts
{
    /// <summary>Domaines de téléchargement des paquets (HTTPS uniquement ; « *. » = tout sous-domaine).</summary>
    public static readonly string[] Download =
    [
        // Microsoft (Windows Update / Microsoft Update Catalog)
        "catalog.update.microsoft.com",
        "www.catalog.update.microsoft.com",
        "catalog.s.download.windowsupdate.com",
        "download.windowsupdate.com",
        "*.download.windowsupdate.com",
        "download.microsoft.com",
        "*.download.microsoft.com",
        // Constructeurs PC
        "downloads.dell.com",
        "dl.dell.com",
        "ftp.hp.com",
        "ftp.ext.hp.com",
        "hpia.hpcloud.hp.com",
        "download.lenovo.com",
        // Fondeurs
        "downloadmirror.intel.com",
        "drivers.amd.com",
        // NVIDIA : miroir principal servi par son service de pilotes (DownloadURLAdmin) et miroir international
        // hébergeant les mêmes paquets signés « NVIDIA Corporation ».
        "us.download.nvidia.com",
        "international.download.nvidia.com",
    ];

    /// <summary>
    /// Services de métadonnées interrogés en plus des domaines de téléchargement (jamais pour un paquet) : service de
    /// recherche des pilotes NVIDIA.
    /// </summary>
    public static readonly string[] MetadataOnly =
    [
        "gfwsl.geforce.com",
    ];

    /// <summary>Hôte du Microsoft Update Catalog (pages de recherche et de téléchargement, limitées par adresse IP publique).</summary>
    public const string MicrosoftCatalogHost = "www.catalog.update.microsoft.com";

    /// <summary>Le nom d'hôte correspond-il à l'un des motifs (« *.exemple.com » = tout sous-domaine) ?</summary>
    public static bool Matches(string host, IEnumerable<string> patterns)
    {
        host = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0) return false;
        foreach (var raw in patterns)
        {
            var pattern = raw.Trim().ToLowerInvariant();
            if (pattern.StartsWith("*.", StringComparison.Ordinal))
            {
                if (host.EndsWith(pattern[1..], StringComparison.Ordinal)) return true;
            }
            else if (host == pattern)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Adresse acceptable pour un téléchargement officiel : absolue, HTTPS, port par défaut, sans identifiants, vers un
    /// domaine de la liste (plus <paramref name="extraHosts"/>).
    /// </summary>
    public static bool IsOfficialDownload(Uri uri, IEnumerable<string>? extraHosts = null) =>
        IsWellFormed(uri) && Matches(uri.Host, extraHosts is null ? Download : Download.Concat(extraHosts));

    /// <summary>Adresse acceptable pour une métadonnée (catalogue, référence, recherche) : domaines de téléchargement + services de métadonnées.</summary>
    public static bool IsOfficialMetadata(Uri uri, IEnumerable<string>? extraHosts = null) =>
        IsWellFormed(uri) && Matches(uri.Host, (extraHosts is null ? Download : Download.Concat(extraHosts)).Concat(MetadataOnly));

    private static bool IsWellFormed(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.HostNameType == UriHostNameType.Dns;
}

/// <summary>
/// Releases GitHub des produits construits sur ce moteur (mises à jour de SpokaPilote et de SpokaPrint) : seules adresses
/// github.com acceptées, par le client comme par la console (relais des mises à jour, cache de fichiers). Partagé avec
/// SpokaPilote.Server comme <see cref="OfficialHosts"/> : bibliothèque de base uniquement. Ces adresses ne font PAS partie
/// des domaines de téléchargement des pilotes (<see cref="OfficialHosts.Download"/>) : un pilote n'est jamais pris sur GitHub.
/// </summary>
internal static class GitHubReleases
{
    public const string WebHost = "github.com";
    public const string ApiHost = "api.github.com";

    /// <summary>Dépôts dont la console relaie les Releases et met en cache les fichiers (et seulement ceux-là).</summary>
    public static readonly string[] Repositories = ["Spokator/SpokaPilote", "Spokator/SpokaPrint"];

    /// <summary>
    /// Hôtes EXACTS d'un téléchargement de Release : github.com (adresse publiée dans la Release), puis les serveurs de
    /// fichiers vers lesquels GitHub redirige. Chaque redirection est vérifiée.
    /// </summary>
    public static readonly string[] DownloadHosts = [WebHost, "objects.githubusercontent.com", "release-assets.githubusercontent.com"];

    /// <summary>« propriétaire/nom » GitHub valide (ni « .. », ni barre oblique supplémentaire).</summary>
    public static bool IsValidRepository(string? repository)
    {
        if (string.IsNullOrEmpty(repository)) return false;
        var parts = repository.Split('/');
        return parts.Length == 2 && parts.All(p => p.Length is > 0 and <= 100 && p is not ("." or "..") &&
                                                   p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'));
    }

    /// <summary>HTTPS, port par défaut, sans identifiants, vers un hôte exact de <see cref="DownloadHosts"/>.</summary>
    public static bool IsDownloadHost(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.HostNameType == UriHostNameType.Dns && DownloadHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Fichier de Release : exactement https://github.com/&lt;dépôt&gt;/releases/download/&lt;tag&gt;/&lt;fichier&gt;, sans requête
    /// ni caractère encodé, pour <paramref name="repository"/> (ou, à défaut, l'un des <see cref="Repositories"/>).
    /// </summary>
    public static bool IsReleaseAsset(Uri uri, string? repository = null)
    {
        if (!IsDownloadHost(uri) || !uri.Host.Equals(WebHost, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || uri.AbsolutePath.Contains('%')) return false;
        var s = uri.AbsolutePath.Split('/');
        if (s.Length != 7 || s[0].Length != 0 || !s[3].Equals("releases", StringComparison.OrdinalIgnoreCase) ||
            !s[4].Equals("download", StringComparison.OrdinalIgnoreCase) || s[5].Length == 0 || s[6].Length == 0 ||
            s[5] is "." or ".." || s[6] is "." or "..")
            return false;
        var repo = s[1] + "/" + s[2];
        return repository is null
            ? Repositories.Contains(repo, StringComparer.OrdinalIgnoreCase)
            : repo.Equals(repository, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Nom du fichier d'une adresse acceptée par <see cref="IsReleaseAsset"/>.</summary>
    public static string AssetName(Uri uri) => uri.AbsolutePath[(uri.AbsolutePath.LastIndexOf('/') + 1)..];

    /// <summary>
    /// Saut acceptable pendant le téléchargement d'un fichier de Release : un fichier de Release (de
    /// <paramref name="repository"/> ou d'un dépôt de la liste), ou l'un des serveurs de fichiers de GitHub.
    /// </summary>
    public static bool IsDownloadHop(Uri uri, string? repository = null) =>
        IsReleaseAsset(uri, repository) || (IsDownloadHost(uri) && !uri.Host.Equals(WebHost, StringComparison.OrdinalIgnoreCase));

    /// <summary>« sha256:ABCD… » (champ « digest » de l'API GitHub) → « abcd… » ; tout autre format → null.</summary>
    public static string? ParseDigest(string? digest)
    {
        const string prefix = "sha256:";
        if (digest == null || !digest.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var hex = digest[prefix.Length..].Trim().ToLowerInvariant();
        return IsSha256(hex) ? hex : null;
    }

    public static bool IsSha256(string? hex) => hex is { Length: 64 } && hex.All(Uri.IsHexDigit);

    /// <summary>
    /// Limitation de l'API GitHub (60 requêtes par heure et par adresse IP publique sans jeton ; une réponse 304 compte
    /// aussi, mesuré) : 403 ou 429 avec <c>Retry-After</c>, ou <c>X-RateLimit-Remaining: 0</c> et l'heure de reprise
    /// <c>X-RateLimit-Reset</c>. Renvoie l'heure à partir de laquelle réessayer (bornée entre 1 minute et 6 heures), ou
    /// null si la réponse n'est pas une limitation.
    /// </summary>
    public static DateTimeOffset? RateLimitedUntil(System.Net.Http.HttpResponseMessage response, DateTimeOffset now)
    {
        var code = (int)response.StatusCode;
        if (code is not (403 or 429)) return null;
        var headers = response.Headers;
        string? Header(string name) => headers.TryGetValues(name, out var v) ? v.FirstOrDefault()?.Trim() : null;
        DateTimeOffset Clamp(DateTimeOffset at) =>
            at < now + TimeSpan.FromMinutes(1) ? now + TimeSpan.FromMinutes(1) : at > now + TimeSpan.FromHours(6) ? now + TimeSpan.FromHours(6) : at;

        if (headers.RetryAfter is { } retry)
        {
            if (retry.Delta is { } delta) return Clamp(now + delta);
            if (retry.Date is { } date) return Clamp(date);
        }
        if (Header("x-ratelimit-remaining") == "0")
            return long.TryParse(Header("x-ratelimit-reset"), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var epoch)
                ? Clamp(DateTimeOffset.FromUnixTimeSeconds(epoch))
                : Clamp(now + TimeSpan.FromHours(1));
        // Limitation secondaire sans en-tête : GitHub demande d'attendre au moins une minute.
        return code == 429 ? Clamp(now + TimeSpan.FromMinutes(1)) : null;
    }
}
