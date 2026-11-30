using System.Runtime.InteropServices;

namespace SpokaPilote.Core.Infrastructure;

/// <summary>Comment cette copie de SpokaPilote a été installée (<see cref="AppDistribution.Channel"/>).</summary>
public enum DistributionChannel
{
    /// <summary>Installeur classique (Inno Setup, Program Files) : mises à jour par SpokaPilote, tâches planifiées SYSTEM.</summary>
    Installer,
    /// <summary>Copie portable (fichier témoin SpokaPilote.portable) : ni installeur, ni tâche planifiée.</summary>
    Portable,
    /// <summary>
    /// Paquet MSIX (Microsoft Store, ou paquet signé déployé par Intune / Add-AppxPackage) : identité de paquet, mises à
    /// jour par le Store (ou le système de déploiement), aucune tâche planifiée SYSTEM.
    /// </summary>
    Store,
}

/// <summary>
/// Canal de distribution : installeur classique, copie portable ou édition Microsoft Store (paquet MSIX, détecté par
/// l'identité de paquet du processus : <c>GetCurrentPackageFullName</c>).
/// <para>
/// Édition Microsoft Store : les mises à jour viennent du Store (règles du Store ; un installeur classique serait de plus
/// installé à côté du paquet), et les tâches planifiées SYSTEM ne sont pas proposées (le paquet est installé pour chaque
/// utilisateur dans C:\Program Files\WindowsApps\&lt;nom_version_…&gt;, dossier qui change à chaque mise à jour ; un
/// compte SYSTEM n'a pas accès aux alias d'exécution d'un utilisateur). Le déploiement sur un parc passe par
/// l'installeur classique (<see cref="FleetDeploymentGuide"/>).
/// </para>
/// </summary>
public static class AppDistribution
{
    /// <summary>Identifiant du produit dans le Microsoft Store (Partner Center).</summary>
    public const string StoreProductId = "9NMM4NTB8H29";
    /// <summary>Fiche du produit dans l'application Microsoft Store.</summary>
    public const string StoreProductUri = "ms-windows-store://pdp/?productid=" + StoreProductId;
    /// <summary>Fiche du produit sur le web (même produit, sans l'application Store).</summary>
    public const string StoreWebPage = "https://apps.microsoft.com/detail/" + StoreProductId;
    /// <summary>Guide de déploiement sur un parc (installeur classique, tâches planifiées, agent).</summary>
    public const string FleetDeploymentGuide = "https://github.com/Spokator/SpokaPilote/blob/main/docs/DEPLOIEMENT-ENTREPRISE.md";

    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    private static readonly Lazy<(string? FullName, string? FamilyName)> Detected = new(Detect);
    /// <summary>Simulation par les tests, limitée au flux d'exécution du test (les tests parallèles n'en voient rien).</summary>
    private static readonly AsyncLocal<(string? FullName, string? FamilyName)?> Override = new();

    /// <summary>Nom complet du paquet MSIX de ce processus (« Spokator.SpokaPilote_4.2.1.0_x64__yys3fqva6g0jc »), ou null.</summary>
    public static string? PackageFullName => (Override.Value ?? Detected.Value).FullName;
    /// <summary>Nom de famille du paquet (« Spokator.SpokaPilote_yys3fqva6g0jc »), ou null hors paquet.</summary>
    public static string? PackageFamilyName => (Override.Value ?? Detected.Value).FamilyName;

    /// <summary>Processus lancé depuis un paquet MSIX (identité de paquet) : édition Microsoft Store.</summary>
    public static bool IsStorePackage => PackageFullName is not null;

    public static DistributionChannel Channel =>
        IsStorePackage ? DistributionChannel.Store : AppPaths.IsPortable ? DistributionChannel.Portable : DistributionChannel.Installer;

    /// <summary>« store », « installer » ou « portable » (diagnostic, scripts).</summary>
    public static string ChannelName => ChannelNameOf(Channel);

    public static string ChannelNameOf(DistributionChannel channel) => channel switch
    {
        DistributionChannel.Store => "store",
        DistributionChannel.Portable => "portable",
        _ => "installer",
    };

    /// <summary>Une ligne : « Microsoft Store (paquet Spokator.SpokaPilote_4.2.1.0_x64__…) », « installeur classique », « portable ».</summary>
    public static string Describe() => Channel switch
    {
        DistributionChannel.Store => $"édition Microsoft Store (paquet {PackageFullName})",
        DistributionChannel.Portable => "copie portable",
        _ => "installeur classique",
    };

    /// <summary>Message des mises à jour de l'édition Microsoft Store (interface, « self-update », tâche distante).</summary>
    public const string StoreUpdateMessage =
        "Édition Microsoft Store : les mises à jour de SpokaPilote sont installées par le Microsoft Store " +
        "(automatiquement, ou depuis Microsoft Store > Bibliothèque).";

    /// <summary>Résultat de la tâche distante « self-update » dans l'édition Microsoft Store (succès, rien à faire).</summary>
    public const string StoreRemoteUpdateMessage =
        "Mise à jour gérée par le Microsoft Store (édition Microsoft Store) : rien à installer par SpokaPilote sur ce poste.";

    /// <summary>Refus des tâches planifiées SYSTEM (maintenance, agent) dans l'édition Microsoft Store.</summary>
    public const string StoreScheduleRefusal =
        "Édition Microsoft Store : les tâches planifiées (maintenance automatique, agent de la console) ne sont pas disponibles. " +
        "Le Store installe SpokaPilote pour chaque utilisateur, dans un dossier qui change à chaque mise à jour : une tâche " +
        "exécutée en SYSTEM ne pourrait pas le lancer de façon fiable. Pour un parc, installez l'édition classique " +
        "(installeur SpokaPilote-Setup, Intune, GPO ou winget) : " + FleetDeploymentGuide;

    /// <summary>
    /// Fichier sous le dossier d'installation d'un paquet MSIX (C:\Program Files\WindowsApps\…) ? Une tâche planifiée
    /// qui le lancerait se casserait à la mise à jour suivante du paquet (nouveau dossier versionné).
    /// </summary>
    public static bool IsUnderPackageInstallFolder(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return full.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
                .Any(s => s.Equals("WindowsApps", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// Dossier réel des données d'un utilisateur dans l'édition Microsoft Store :
    /// %LocalAppData%\Packages\&lt;famille&gt;\LocalCache\Local\&lt;produit&gt;. C'est là que Windows range ce que le paquet
    /// crée sous %LocalAppData%\&lt;produit&gt; (virtualisation d'AppData des applications empaquetées) ; l'utiliser
    /// directement donne le même contenu au paquet ET à l'Explorateur (« Ouvrir le dossier »), et Windows le supprime à la
    /// désinstallation du paquet.
    /// </summary>
    public static string PackageUserDataRoot(string localAppData, string packageFamilyName, string dataFolderName) =>
        Path.Combine(localAppData, "Packages", packageFamilyName, "LocalCache", "Local", dataFolderName);

    /// <summary>
    /// Tests : simule un processus empaqueté (ou non, avec null) pour le flux d'exécution en cours. Les emplacements
    /// (<see cref="AppPaths.Layout"/>), calculés une fois par processus, ne sont pas recalculés : les tester avec
    /// <see cref="AppPaths.Resolve(string?, string, string, string, string, string?, Func{string, bool}?, bool, string?)"/>.
    /// </summary>
    internal static IDisposable OverrideForTest(string? packageFullName, string? packageFamilyName = null)
    {
        var previous = Override.Value;
        Override.Value = (packageFullName, packageFamilyName ?? FamilyFromFullName(packageFullName));
        return new Restore(() => Override.Value = previous);
    }

    /// <summary>« Nom_Version_Arch_Ressource_Hash » → « Nom_Hash ».</summary>
    internal static string? FamilyFromFullName(string? fullName)
    {
        if (fullName is null) return null;
        var parts = fullName.Split('_');
        return parts.Length == 5 ? $"{parts[0]}_{parts[4]}" : null;
    }

    private sealed class Restore(Action action) : IDisposable
    {
        public void Dispose() => action();
    }

    // ------------------------------------------------------------------ détection (identité de paquet du processus)

    private static (string?, string?) Detect()
    {
        try
        {
            var full = Query(GetCurrentPackageFullName);
            if (full is null) return (null, null);
            return (full, Query(GetCurrentPackageFamilyName) ?? FamilyFromFullName(full));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return (null, null); // Windows sans modèle d'application (non pris en charge de toute façon)
        }
    }

    private delegate int PackageNameQuery(ref int length, char[]? buffer);

    private static string? Query(PackageNameQuery query)
    {
        var length = 0;
        var rc = query(ref length, null);
        if (rc == AppModelErrorNoPackage) return null;
        if (rc != ErrorInsufficientBuffer || length <= 0) return null;
        var buffer = new char[length];
        rc = query(ref length, buffer);
        if (rc != 0) return null;
        var name = new string(buffer, 0, Math.Max(0, length - 1)).TrimEnd('\0');
        return name.Length == 0 ? null : name;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, [Out] char[]? packageFullName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref int packageFamilyNameLength, [Out] char[]? packageFamilyName);
}
