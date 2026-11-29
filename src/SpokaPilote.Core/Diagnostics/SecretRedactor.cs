using System.Text.Encodings.Web;
using System.Text.RegularExpressions;

namespace SpokaPilote.Core.Diagnostics;

/// <summary>
/// Retire les secrets de chaque fichier d'un diagnostic, anonymisé ou non : valeurs exactes connues (jeton
/// d'enrôlement de la console, jetons trouvés dans la quarantaine), en-têtes « Authorization », propriétés JSON de nom
/// « token / password / secret... », variables SPOKAPILOTE_ADMIN_TOKEN / SPOKAPILOTE_AGENT_TOKEN, « config set ServerToken
/// &lt;jeton&gt; », paramètres d'URL sensibles et identifiants d'URL (« https://user:mdp@hôte »).
/// </summary>
public sealed partial class SecretRedactor
{
    public const string Marker = "[SECRET-RETIRÉ]";

    private readonly List<string> _secrets;

    /// <param name="secrets">Valeurs exactes à retirer (les valeurs de moins de 6 caractères sont ignorées : trop de faux positifs).</param>
    public SecretRedactor(IEnumerable<string?> secrets)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in secrets)
        {
            var v = s?.Trim();
            if (string.IsNullOrEmpty(v) || v.Length < 6) continue;
            set.Add(v);
            set.Add(JavaScriptEncoder.Default.Encode(v)); // forme échappée en JSON
            set.Add(Uri.EscapeDataString(v)); // forme encodée dans une URL
        }
        _secrets = set.OrderByDescending(s => s.Length).ToList();
    }

    /// <summary>Nombre de secrets retirés (README).</summary>
    public int Redactions { get; private set; }

    public string Apply(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var secret in _secrets)
        {
            if (!text.Contains(secret, StringComparison.Ordinal)) continue;
            var count = (text.Length - text.Replace(secret, "", StringComparison.Ordinal).Length) / secret.Length;
            Redactions += count;
            text = text.Replace(secret, Marker, StringComparison.Ordinal);
        }
        text = CountReplace(AuthorizationPattern(), text, m => $"{m.Groups["scheme"].Value} {Marker}");
        text = CountReplace(JsonSecretPattern(), text, m => $"{m.Groups["key"].Value}\"{Marker}\"");
        text = CountReplace(EnvTokenPattern(), text, m => m.Groups["key"].Value + Marker);
        text = CountReplace(ConfigSetTokenPattern(), text, m => m.Groups["key"].Value + Marker);
        text = CountReplace(QuerySecretPattern(), text, m => m.Groups["key"].Value + Marker);
        text = CountReplace(UrlCredentialsPattern(), text, m => m.Groups["scheme"].Value + Marker + "@");
        text = CountReplace(KeyValueSecretPattern(), text, m => m.Groups["key"].Value + Marker);
        return text;
    }

    private string CountReplace(Regex regex, string text, MatchEvaluator evaluator) =>
        regex.Replace(text, m =>
        {
            var value = m.Groups["value"];
            // Rien à retirer : vide, déjà retiré, « - » (lecture sur l'entrée standard), exemple d'aide (« <jeton> »).
            if (value.Success && (value.Value.Length == 0 || value.Value.Contains(Marker, StringComparison.Ordinal) || value.Value is "-" or "null" ||
                                  value.Value.StartsWith('<') || value.Value.StartsWith('('))) return m.Value;
            Redactions++;
            return evaluator(m);
        });

    /// <summary>Nom de propriété (JSON) ou de paramètre qui désigne un secret.</summary>
    internal static bool IsSecretName(string name) => SecretNamePattern().IsMatch(name);

    [GeneratedRegex(@"^(?:.*(?:token|password|passwd|secret|apikey|api_key|credential|motdepasse|mot_de_passe|jeton)s?|pwd|bearer|authorization)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretNamePattern();

    [GeneratedRegex(@"(?<scheme>\b(?:Bearer|Basic))\s+(?!\[SECRET)[A-Za-z0-9._~+/=-]{8,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthorizationPattern();

    [GeneratedRegex(@"(?<key>""[A-Za-z_]*(?:token|password|passwd|secret|apikey|api_key|credential|motdepasse|mot_de_passe|jeton)s?""\s*:\s*)""(?<value>(?:[^""\\]|\\.)*)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretPattern();

    [GeneratedRegex(@"(?<key>\b[A-Z0-9_]*(?:_TOKEN|_PASSWORD|_SECRET)\s*[=:]\s*)(?<value>[^\s""';]+)", RegexOptions.CultureInvariant)]
    private static partial Regex EnvTokenPattern();

    [GeneratedRegex(@"(?<key>\bconfig\s+set\s+ServerToken\s+)(?<value>[^\s""]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConfigSetTokenPattern();

    [GeneratedRegex(@"(?<key>[?&](?:token|access_token|apikey|api_key|key|password|pwd|sig|signature|code|secret)=)(?<value>[^&\s""'#<>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretPattern();

    [GeneratedRegex(@"(?<scheme>\b[a-zA-Z][a-zA-Z0-9+.-]{1,15}://)(?<value>[^/\s@""'<>]+)@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentialsPattern();

    [GeneratedRegex(@"(?<key>\b(?:password|passwd|pwd|mot de passe|motdepasse)\s*[:=]\s*|\b(?:token|jeton|secret|apikey|api_key)\s*=\s*)(?<value>[^\s""',;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex KeyValueSecretPattern();
}
