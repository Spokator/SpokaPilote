using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Models;

namespace SpokaPilote.Core.Sources.Oem;

/// <summary>Catalogue du modèle prêt à lire : XML extrait et entrée de l'index qui l'a désigné.</summary>
internal sealed record DellModelCatalogFile(string XmlPath, DellModelCatalog Entry);

/// <summary>
/// Catalogue Dell du modèle du poste, par l'index signé (<see cref="DellCatalogIndex"/>) :
/// <list type="number">
/// <item>index CatalogIndexPC.cab en cache 24 h comme les autres catalogues (<see cref="Http.GetCachedFileAsync"/> : par la
///   console, une copie n'est gardée que signée Dell et pas plus ancienne que la dernière acceptée, voir
///   <see cref="Online.CatalogFreshness"/>), puis signature Authenticode Dell vérifiée ici quelle que soit sa provenance ;</item>
/// <item>catalogue du modèle (version la plus récente de son systemID) téléchargé comme un paquet dont l'empreinte est
///   connue (<see cref="Downloader"/> : par la console seulement si elle sert exactement le SHA-256 de l'index), puis
///   signature Authenticode Dell vérifiée ; il n'est soumis à aucune limite d'âge : l'index signé et frais l'épingle par
///   son empreinte, et un modèle ancien garde légitimement un catalogue ancien ;</item>
/// <item>gardé en cache par systemID et version (immuable : revérifié par son empreinte à chaque usage).</item>
/// </list>
/// </summary>
internal sealed class DellModelCatalogs
{
    internal static readonly TimeSpan IndexMaxAge = TimeSpan.FromHours(24);
    private const string IndexCacheName = "dell-CatalogIndexPC.cab";

    /// <summary>Catalogue en cache disque (défaut : <see cref="Http.GetCachedFileAsync"/>).</summary>
    internal Func<string, string, TimeSpan, CancellationToken, Task<string>> GetCachedFile { get; init; } = Http.GetCachedFileAsync;
    /// <summary>Motif du refus de la signature d'un fichier venu de <paramref name="official"/>, null si elle est acceptée.</summary>
    internal Func<string, Uri, string?> CheckSignature { get; init; } = DefaultCheckSignature;
    internal Func<Settings, Downloader> CreateDownloader { get; init; } = settings => new Downloader(new TrustPolicy(settings));
    internal Func<string, string, CancellationToken, Task<string>> Extract { get; init; } = Archive.ExtractSingleFileCabAsync;

    /// <summary>Signature Authenticode valide de l'éditeur attendu pour downloads.dell.com (« Dell Inc », « Dell Technologies Inc. »).</summary>
    internal static string? DefaultCheckSignature(string path, Uri official)
    {
        var sig = SignatureVerifier.Verify(path);
        if (!sig.IsValid) return $"non signé ou altéré ({sig.Detail})";
        return TrustPolicy.IsExpectedPublisher(official, sig.Signer)
            ? null
            : $"signé par {sig.Signer}, éditeur attendu : {string.Join(" / ", TrustPolicy.ExpectedPublishers(official) ?? [])}";
    }

    /// <summary>
    /// Catalogue du modèle <paramref name="systemId"/> ; null si l'index ne connaît pas ce modèle. Lève une exception si
    /// l'index ou le catalogue du modèle est indisponible ou refusé (l'appelant se replie sur CatalogPC.cab).
    /// </summary>
    public async Task<DellModelCatalogFile?> GetAsync(string systemId, Settings settings, CancellationToken ct)
    {
        var id = systemId.Trim().ToUpperInvariant();
        if (!DellCatalogIndex.IsSystemId(id)) return null;

        var index = await GetCachedFile(DellCatalogIndex.Url, IndexCacheName, IndexMaxAge, ct).ConfigureAwait(false);
        if (CheckSignature(index, new Uri(DellCatalogIndex.Url)) is { } refused)
        {
            TryDelete(index); // jamais réutilisé : retéléchargé à la prochaine analyse
            throw new SecurityException($"Index des catalogues Dell refusé : {refused}.");
        }
        var indexXml = await Extract(index, "dell-CatalogIndexPC", ct).ConfigureAwait(false);
        var entry = await Task.Run(() => DellCatalogIndex.Find(DellCatalogIndex.Read(indexXml), id), ct).ConfigureAwait(false);
        if (entry is null)
        {
            Log.Info($"Index des catalogues Dell : aucun catalogue pour le système {id}.");
            return null;
        }

        var cab = await GetModelCabAsync(entry, settings, ct).ConfigureAwait(false);
        var xml = await Extract(cab, $"dell-model-{entry.SystemId}", ct).ConfigureAwait(false);
        Log.Info($"Catalogue Dell du système {entry.SystemId} : {entry.Name ?? entry.Path}, version {entry.Version} ({entry.Url}).");
        return new DellModelCatalogFile(xml, entry);
    }

    internal static string CachePath(DellModelCatalog entry) =>
        Path.Combine(AppPaths.Cache, $"dell-model-{entry.SystemId}-{AppPaths.SafeName(entry.Version, 40)}.cab");

    private async Task<string> GetModelCabAsync(DellModelCatalog entry, Settings settings, CancellationToken ct)
    {
        var path = CachePath(entry);
        if (File.Exists(path) && DataProtection.IsTrustedForElevatedUse(path) &&
            await Downloader.VerifyHashesAsync(path, entry.Sha256, null, null, ct).ConfigureAwait(false) is true &&
            CheckSignature(path, entry.Url) is null)
            return path;

        using var downloader = CreateDownloader(settings);
        // Empreinte de l'index signé : la console ne peut servir que ce fichier-là ; tout écart est refusé (SecurityException).
        var downloaded = await downloader.DownloadAsync(entry.Url.ToString(), Path.GetFileName(entry.Path), sha256: entry.Sha256, ct: ct).ConfigureAwait(false);
        if (CheckSignature(downloaded, entry.Url) is { } refused)
            throw new SecurityException($"Catalogue Dell du système {entry.SystemId} refusé : {refused}.");

        var tmp = $"{path}.{DataProtection.RandomName(6)}.part";
        try
        {
            File.Copy(downloaded, tmp);
            DataProtection.ClaimOwnership(tmp);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            TryDelete(tmp);
        }
        RemoveOtherVersions(entry, path);
        return path;
    }

    /// <summary>Versions précédentes du catalogue de ce modèle : supprimées (une seule version utile à la fois).</summary>
    private static void RemoveOtherVersions(DellModelCatalog entry, string keep)
    {
        try
        {
            foreach (var old in Directory.EnumerateFiles(AppPaths.Cache, $"dell-model-{entry.SystemId}-*.cab"))
                if (!string.Equals(old, keep, StringComparison.OrdinalIgnoreCase)) TryDelete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Debug($"Anciens catalogues Dell non supprimés : {ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* nettoyé avec le cache */ }
    }
}
