using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using SpokaPilote.Core.Infrastructure;

namespace SpokaPilote.Core.Online;

/// <summary>Fichier d'une Release (ou d'un dossier interne). <see cref="Sha256"/> : empreinte annoncée par la source lue.</summary>
public sealed record ReleaseAsset(string Name, string Url, long Size = 0, string? Sha256 = null);

/// <summary>
/// Description d'une version publiée, quelle que soit la façon dont elle a été lue (API GitHub, page de la Release,
/// relais de la console, SHA256SUMS d'un dossier interne). Ce n'est qu'une description : la confiance accordée à ses
/// empreintes dépend de sa provenance (<see cref="UpdateDigestSource"/>), jamais de son contenu.
/// </summary>
public sealed partial record ReleaseManifest(string Tag, string HtmlUrl, string Notes, IReadOnlyList<ReleaseAsset> Assets)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Version? Version => ParseTag(Tag);

    public static Version? ParseTag(string? tag) => Version.TryParse(tag?.TrimStart('v', 'V'), out var v) ? v : null;

    /// <summary>JSON de l'API GitHub (releases/latest ou releases/tags/X) ; null pour un brouillon, une préversion ou sans tag.</summary>
    public static ReleaseManifest? FromGitHubJson(JsonElement release)
    {
        if (release.ValueKind != JsonValueKind.Object) return null;
        if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        var assets = new List<ReleaseAsset>();
        if (release.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in list.EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                if (url is null) continue;
                var size = asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                var digest = GitHubReleases.ParseDigest(asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null);
                assets.Add(new ReleaseAsset(name, url, size, digest));
            }
        }
        return new ReleaseManifest(tag, Str(release, "html_url") ?? "", Str(release, "body") ?? "", assets);
    }

    /// <summary>
    /// Réponse du relais de la console (GET /api/updates/{produit}) pour <paramref name="repository"/>. Null si elle ne
    /// décrit pas une Release de CE dépôt : dépôt différent, fichier hors de « https://github.com/&lt;dépôt&gt;/releases/
    /// download/&lt;tag&gt;/ », nom ne correspondant pas à l'adresse, empreinte mal formée (<paramref name="problem"/> dit
    /// pourquoi : une console qui répond ainsi est suspecte).
    /// </summary>
    public static ReleaseManifest? FromRelayJson(JsonElement root, string repository, out string? problem)
    {
        problem = null;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("release", out var release) || release.ValueKind != JsonValueKind.Object)
        {
            problem = "aucune Release relayée";
            return null;
        }
        if (!string.Equals(Str(root, "repository"), repository, StringComparison.OrdinalIgnoreCase))
        {
            problem = $"la console décrit le dépôt « {Str(root, "repository")} » au lieu de {repository}";
            return null;
        }
        var tag = Str(release, "tag") ?? "";
        if (ParseTag(tag) is null)
        {
            problem = $"tag invalide (« {tag} »)";
            return null;
        }
        var assets = new List<ReleaseAsset>();
        if (release.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in list.EnumerateArray())
            {
                var name = Str(asset, "name") ?? "";
                var url = Str(asset, "url") ?? "";
                var sha = Str(asset, "sha256");
                if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !GitHubReleases.IsReleaseAsset(uri, repository) ||
                    !GitHubReleases.AssetName(uri).Equals(name, StringComparison.Ordinal) ||
                    !uri.AbsolutePath.Split('/')[5].Equals(Uri.EscapeDataString(tag), StringComparison.Ordinal))
                {
                    problem = $"fichier hors de la Release {tag} de {repository} (« {url} »)";
                    return null;
                }
                if (sha is not null && !GitHubReleases.IsSha256(sha))
                {
                    problem = $"empreinte mal formée pour {name}";
                    return null;
                }
                var size = asset.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt64() : 0;
                assets.Add(new ReleaseAsset(name, uri.AbsoluteUri, size, sha?.ToLowerInvariant()));
            }
        }
        return new ReleaseManifest(tag, Str(release, "htmlUrl") ?? $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}",
            Str(release, "body") ?? "", assets);
    }

    [GeneratedRegex(@"href=""(/[^""]+)""")]
    private static partial Regex Href();

    [GeneratedRegex(@"sha256:([0-9a-fA-F]{64})")]
    private static partial Regex Digest();

    /// <summary>
    /// Fragment HTML de la Release sur github.com (https://github.com/&lt;dépôt&gt;/releases/expanded_assets/&lt;tag&gt;) :
    /// chaque fichier y figure dans un bloc &lt;li&gt; avec son lien de téléchargement et l'empreinte SHA-256 calculée par
    /// GitHub. Cette page n'est pas comptée dans la limite de l'API (60 requêtes par heure et par adresse IP). Un bloc
    /// n'est retenu que s'il porte exactement UN lien de Release de ce dépôt et de ce tag ; son empreinte, seulement s'il
    /// en porte exactement une. Une mise en page différente ne donne donc jamais une mauvaise empreinte : au pire aucune
    /// (l'API prend alors le relais).
    /// </summary>
    public static ReleaseManifest? FromGitHubReleasePage(string html, string repository, string tag)
    {
        var prefix = $"/{repository}/releases/download/{Uri.EscapeDataString(tag)}/";
        var assets = new List<ReleaseAsset>();
        foreach (var block in html.Split("<li", StringSplitOptions.None).Skip(1))
        {
            var names = Href().Matches(block)
                .Select(m => WebUtility.HtmlDecode(m.Groups[1].Value))
                .Where(h => h.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && h.Length > prefix.Length && h.IndexOf('/', prefix.Length) < 0)
                .Select(h => h[prefix.Length..])
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (names.Count != 1) continue;
            var url = $"https://{GitHubReleases.WebHost}{prefix}{names[0]}";
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !GitHubReleases.IsReleaseAsset(uri, repository)) continue;
            var digests = Digest().Matches(block).Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToList();
            assets.Add(new ReleaseAsset(Uri.UnescapeDataString(names[0]), uri.AbsoluteUri, 0, digests.Count == 1 ? digests[0] : null));
        }
        return assets.Count == 0 ? null
            : new ReleaseManifest(tag, $"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}", "", assets);
    }

    /// <summary>
    /// Dossier interne : les fichiers listés dans SHA256SUMS dont le nom suit le contrat des installeurs du produit
    /// (« Produit-Setup-X.Y.Z.exe », « Produit-Installer-X.Y.Z-arm64.exe », archives portables). La version la plus
    /// récente dont l'installeur de <paramref name="architecture"/> est présent donne le « tag » ; <paramref name="locate"/>
    /// donne l'adresse de chaque fichier dans le dossier.
    /// </summary>
    public static ReleaseManifest? FromShare(IReadOnlyDictionary<string, string> sums, string productName, string architecture,
        Func<string, string> locate, string pageUrl)
    {
        var installer = new Regex($@"^{Regex.Escape(productName)}-(?:Setup|Installer)-(\d+\.\d+\.\d+(?:\.\d+)?)(-arm64)?\.exe$", RegexOptions.IgnoreCase);
        var portable = new Regex($@"^{Regex.Escape(UpdateChecker.PortablePrefix)}(\d+\.\d+\.\d+(?:\.\d+)?)-(?:x64|arm64)\.zip$", RegexOptions.IgnoreCase);
        Version? best = null;
        foreach (var name in sums.Keys)
            if (installer.Match(name) is { Success: true } m && m.Groups[2].Success == (architecture == "arm64") &&
                Version.TryParse(m.Groups[1].Value, out var v) && (best is null || v > best))
                best = v;
        if (best is null) return null;
        var assets = new List<ReleaseAsset>();
        foreach (var (name, sha) in sums)
        {
            var m = installer.Match(name);
            if (!m.Success) m = portable.Match(name);
            if (m.Success && Version.TryParse(m.Groups[1].Value, out var v) && v == best) assets.Add(new ReleaseAsset(name, locate(name), 0, sha));
        }
        return new ReleaseManifest("v" + best, pageUrl, "", assets.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
