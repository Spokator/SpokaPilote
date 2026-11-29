using System.Text.RegularExpressions;
using SpokaPilote.Core.Infrastructure;

namespace SpokaPilote.Core.Online;

/// <summary>Où le poste cherche ses mises à jour (réglage <see cref="Settings.UpdateSource"/>).</summary>
public enum UpdateSourceKind
{
    /// <summary>Releases GitHub (défaut) ; par la console (relais + cache de fichiers) quand elle est configurée.</summary>
    GitHub,
    /// <summary>Console centrale seulement (postes sans accès à Internet) : relais des Releases et cache de fichiers.</summary>
    Console,
    /// <summary>Dossier interne (partage UNC, dossier local ou adresse HTTPS) : installeurs + SHA256SUMS.</summary>
    Share,
}

/// <summary>
/// Empreintes acceptées quand GitHub n'est pas joignable directement (réglage <see cref="Settings.UpdateSourceTrust"/>).
/// </summary>
public enum UpdateSourceTrust
{
    /// <summary>
    /// Défaut : l'empreinte vient de GitHub directement (API ou page de la Release), d'un partage interne configuré, ou
    /// l'installeur est signé par l'éditeur de la version en cours ; jamais de la seule console.
    /// </summary>
    Strict,
    /// <summary>
    /// Choix explicite d'un administrateur : l'empreinte relayée par la console est acceptée quand GitHub n'est pas
    /// joignable. Une console compromise peut alors faire exécuter n'importe quel programme en SYSTEM sur les postes.
    /// </summary>
    Console,
}

/// <summary>Réglage de source de mise à jour invalide (settings.json écrit à la main, GPO).</summary>
public sealed class UpdateSourceException(string message) : Exception(message);

/// <summary>Source de mise à jour en vigueur, lue dans <see cref="Settings"/>.</summary>
/// <param name="Location">Partage : dossier (UNC, local) ou adresse HTTPS terminée par « / ».</param>
public sealed record UpdateSourceConfig(UpdateSourceKind Kind, string? Location, UpdateSourceTrust Trust, TimeSpan CheckInterval)
{
    public const string GitHubValue = "github";
    public const string ConsoleValue = "console";
    public const string StrictTrustValue = "strict";
    public const string ConsoleTrustValue = "console";
    public const int DefaultIntervalHours = 24;
    public const int MinIntervalHours = 1;
    public const int MaxIntervalHours = 720;

    public static UpdateSourceConfig Default { get; } = new(UpdateSourceKind.GitHub, null, UpdateSourceTrust.Strict, TimeSpan.FromHours(DefaultIntervalHours));

    /// <summary>Configuration lue dans les réglages ; UpdateSourceException si UpdateSource ou UpdateSourceTrust est invalide.</summary>
    public static UpdateSourceConfig From(Settings settings)
    {
        var (kind, location) = ParseSource(settings.UpdateSource) ?? throw new UpdateSourceException(SourceError(settings.UpdateSource));
        var trust = ParseTrust(settings.UpdateSourceTrust) ?? throw new UpdateSourceException(TrustError);
        var hours = Math.Clamp(settings.UpdateCheckIntervalHours, MinIntervalHours, MaxIntervalHours);
        return new UpdateSourceConfig(kind, location, trust, TimeSpan.FromHours(hours));
    }

    /// <summary>
    /// « github » (ou vide), « console », un dossier (\\serveur\partage\SpokaPilote, D:\maj) ou une adresse
    /// https://serveur/maj/ ; null si la valeur est invalide.
    /// </summary>
    public static (UpdateSourceKind Kind, string? Location)? ParseSource(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v) || v.Equals(GitHubValue, StringComparison.OrdinalIgnoreCase)) return (UpdateSourceKind.GitHub, null);
        if (v.Equals(ConsoleValue, StringComparison.OrdinalIgnoreCase)) return (UpdateSourceKind.Console, null);
        if (v.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(v, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                return null;
            // HTTPS uniquement (HTTP vers localhost seulement, pour les essais) : comme pour la console.
            var local = uri.IsLoopback;
            if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && local)) return null;
            var path = uri.AbsolutePath.EndsWith('/') ? uri.AbsolutePath : uri.AbsolutePath + "/";
            return (UpdateSourceKind.Share, new UriBuilder(uri.Scheme, uri.Host, uri.Port, path).Uri.AbsoluteUri);
        }
        // Dossier : chemin complet (UNC ou lecteur), jamais un chemin de périphérique (\\?\, \\.\) ni relatif.
        if (v.StartsWith(@"\\?\", StringComparison.Ordinal) || v.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            v.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(v))
            return null;
        return (UpdateSourceKind.Share, Path.TrimEndingDirectorySeparator(v));
    }

    public static UpdateSourceTrust? ParseTrust(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or StrictTrustValue => UpdateSourceTrust.Strict,
        ConsoleTrustValue => UpdateSourceTrust.Console,
        _ => null,
    };

    /// <summary>Valeur à enregistrer : la valeur par défaut est omise (null), le reste est normalisé ; null + erreur si invalide.</summary>
    public static string? NormalizeSource(string? value, out string? error)
    {
        error = null;
        if (ParseSource(value) is not { } parsed)
        {
            error = SourceError(value);
            return null;
        }
        return parsed.Kind switch
        {
            UpdateSourceKind.GitHub => null,
            UpdateSourceKind.Console => ConsoleValue,
            _ => parsed.Location,
        };
    }

    public static string? NormalizeTrust(string? value, out string? error)
    {
        error = null;
        switch (ParseTrust(value))
        {
            case null:
                error = TrustError;
                return null;
            case UpdateSourceTrust.Console:
                return ConsoleTrustValue;
            default:
                return null;
        }
    }

    internal static string SourceError(string? value) =>
        $"UpdateSource invalide (« {value} ») : github (défaut), console, un dossier (\\\\serveur\\partage\\SpokaPilote) ou une adresse https://serveur/maj/.";

    internal const string TrustError = "UpdateSourceTrust invalide : strict (défaut) ou console.";

    /// <summary>Description d'une ligne (« spokapilote config », « server status »).</summary>
    public string Describe() => Kind switch
    {
        UpdateSourceKind.Console => "console centrale (relais des Releases GitHub et cache de fichiers)" +
                                    (Trust == UpdateSourceTrust.Console ? " — empreinte de la console acceptée sans GitHub (UpdateSourceTrust = console)" : ""),
        UpdateSourceKind.Share => $"dossier interne {Location} (installeurs + {Sha256Sums.FileName})",
        _ => "Releases GitHub (par la console, relais et cache, quand elle est configurée)" +
             (Trust == UpdateSourceTrust.Console ? " — empreinte de la console acceptée sans GitHub (UpdateSourceTrust = console)" : ""),
    };

    /// <summary>Clé du cache de vérification : un changement de source invalide le dernier résultat gardé.</summary>
    internal string Key => $"{Kind}|{Location}|{Trust}".ToLowerInvariant();
}

/// <summary>
/// Fichier SHA256SUMS (format de <c>sha256sum</c>, celui du kit de déploiement) : « &lt;empreinte&gt;  &lt;fichier&gt; » ou
/// « &lt;empreinte&gt; *&lt;fichier&gt; », une ligne par fichier, lignes vides et commentaires « # » ignorés.
/// </summary>
public static partial class Sha256Sums
{
    public const string FileName = "SHA256SUMS";
    /// <summary>Taille maximale lue (un fichier plus gros n'est pas un SHA256SUMS de quelques installeurs).</summary>
    public const int MaxBytes = 256 * 1024;

    [GeneratedRegex(@"^\s*([0-9a-fA-F]{64})\s+\*?(.+?)\s*$")]
    private static partial Regex Line();

    /// <summary>
    /// Nom de fichier → empreinte (minuscules), noms comparés sans tenir compte de la casse. FormatException si un nom
    /// n'est pas un simple nom de fichier ou s'il apparaît deux fois avec des empreintes différentes (fichier ambigu :
    /// rien n'est accepté).
    /// </summary>
    public static IReadOnlyDictionary<string, string> Parse(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.TrimStart().StartsWith('#')) continue;
            var m = Line().Match(line);
            if (!m.Success) continue;
            var name = m.Groups[2].Value;
            if (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
            if (name.IndexOfAny(['/', '\\']) >= 0 || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new FormatException($"{FileName} : nom de fichier refusé (« {name} »), seuls les fichiers du dossier sont acceptés.");
            var hash = m.Groups[1].Value.ToLowerInvariant();
            if (result.TryGetValue(name, out var existing) && existing != hash)
                throw new FormatException($"{FileName} : deux empreintes différentes pour {name}.");
            result[name] = hash;
        }
        return result;
    }
}
