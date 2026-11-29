using Microsoft.Win32;
using SpokaPilote.Core.Infrastructure;

namespace SpokaPilote.Core.Inventory;

/// <summary>Lecture seule de HKEY_LOCAL_MACHINE (chemins relatifs à HKLM) : remplaçable dans les tests.</summary>
public interface IPolicyRegistry
{
    object? GetValue(string path, string name);
    IReadOnlyList<string> GetValueNames(string path);
    IReadOnlyList<string> GetSubKeyNames(string path);
    bool KeyExists(string path);
}

/// <summary>Registre du poste, vue 64 bits (les stratégies sont écrites dans la vue native), en lecture seule.</summary>
internal sealed class MachinePolicyRegistry : IPolicyRegistry
{
    private static RegistryKey? Open(string path)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default);
            return hklm.OpenSubKey(path, writable: false);
        }
        catch
        {
            return null;
        }
    }

    public object? GetValue(string path, string name)
    {
        using var key = Open(path);
        try { return key?.GetValue(name); } catch { return null; }
    }

    public IReadOnlyList<string> GetValueNames(string path)
    {
        using var key = Open(path);
        try { return key?.GetValueNames() ?? Array.Empty<string>(); } catch { return Array.Empty<string>(); }
    }

    public IReadOnlyList<string> GetSubKeyNames(string path)
    {
        using var key = Open(path);
        try { return key?.GetSubKeyNames() ?? Array.Empty<string>(); } catch { return Array.Empty<string>(); }
    }

    public bool KeyExists(string path)
    {
        using var key = Open(path);
        return key is not null;
    }
}

/// <summary>
/// Détection, en lecture seule, de la gestion des pilotes déjà en place dans l'organisation. Sources documentées
/// (Microsoft Learn, références dans docs/POLITIQUE.md) :
/// <list type="bullet">
/// <item>GPO « Ne pas inclure les pilotes avec les mises à jour Windows » : Policies\Microsoft\Windows\WindowsUpdate\ExcludeWUDriversInQualityUpdate ;
///   MDM Update/ExcludeWUDriversInQualityUpdate : Microsoft\PolicyManager\current\device\Update.</item>
/// <item>WSUS : WindowsUpdate\WUServer et WindowsUpdate\AU\UseWUServer (MDM : Update/UpdateServiceUrl) ;
///   DoNotConnectToWindowsUpdateInternetLocations.</item>
/// <item>« Spécifier le service source pour des classes spécifiques de mises à jour Windows » :
///   WindowsUpdate\SetPolicyDrivenUpdateSourceForDriverUpdates (0 = Windows Update, 1 = WSUS), effective en GPO seulement avec
///   WindowsUpdate\AU\UseUpdateClassPolicySource = 1 ; MDM sans ce verrou ; état résolu par l'agent :
///   Microsoft\WindowsUpdate\UpdatePolicy\PolicyState. Sans cette stratégie, les pilotes restent sur WSUS quand WSUS est configuré.</item>
/// <item>Inscription MDM : Microsoft\Enrollments\{GUID} (ProviderID « MS DM Server » = Intune) ; stratégies Windows Update reçues
///   de la MDM : PolicyManager\current\device\Update.</item>
/// <item>Client Configuration Manager : service CcmExec.</item>
/// <item>Restrictions d'installation de périphériques : Policies\Microsoft\Windows\DeviceInstall\Restrictions (DenyDeviceIDs,
///   DenyDeviceClasses, DenyInstanceIDs, Allow*, *Retroactive, DenyUnspecified, DenyRemovableDevices, AllowAdminInstall,
///   AllowDenyLayered ; listes dans les sous-clés du même nom). Les stratégies MDM DeviceInstallation (ADMX) écrivent au même endroit.</item>
/// <item>Ordre de recherche des pilotes : Policies\Microsoft\Windows\DriverSearching\SearchOrderConfig (stratégie) ou
///   Microsoft\Windows\CurrentVersion\DriverSearching\SearchOrderConfig (« Paramètres d'installation de périphériques ») ;
///   PreventDeviceMetadataFromNetwork (stratégie « Device Metadata » ou réglage du poste).</item>
/// </list>
/// Ne lève jamais d'exception : une valeur illisible est ignorée.
/// </summary>
public static class ManagedDriverPolicyReader
{
    internal const string WindowsUpdate = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    internal const string WindowsUpdateAu = WindowsUpdate + @"\AU";
    internal const string MdmUpdate = @"SOFTWARE\Microsoft\PolicyManager\current\device\Update";
    internal const string PolicyState = @"SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\PolicyState";
    internal const string Restrictions = @"SOFTWARE\Policies\Microsoft\Windows\DeviceInstall\Restrictions";
    internal const string DriverSearchingPolicy = @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching";
    internal const string DriverSearchingSetting = @"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching";
    internal const string DeviceMetadataPolicy = @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata";
    internal const string DeviceMetadataSetting = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Device Metadata";
    internal const string Enrollments = @"SOFTWARE\Microsoft\Enrollments";
    internal const string CcmExecService = @"SYSTEM\CurrentControlSet\Services\CcmExec";
    internal const string IntuneProviderId = "MS DM Server";
    private const string DriverSourceValue = "SetPolicyDrivenUpdateSourceForDriverUpdates";
    private static readonly HashSet<string> LocalAuthorities = new(StringComparer.OrdinalIgnoreCase)
    {
        "Deploy Authority", "Local Authority", "Cloud Authority", "Device Authority", "WMI_Bridge_Server",
    };

    /// <summary>Gestion lue sur ce poste (registre réel, lecture seule). Jamais d'exception.</summary>
    public static ManagedDriverPolicy ReadMachine()
    {
        try
        {
            return Read(new MachinePolicyRegistry());
        }
        catch (Exception ex)
        {
            Log.Warn($"Lecture de la gestion des pilotes de l'entreprise impossible : {ex.Message}");
            return new ManagedDriverPolicy { Messages = { $"Lecture des stratégies impossible : {ex.Message}" } };
        }
    }

    /// <summary>Gestion lue dans ce registre. La synthèse et le choix « respecter » se fixent ensuite (<see cref="ManagedDriverPolicy.Resolve"/>).</summary>
    public static ManagedDriverPolicy Read(IPolicyRegistry reg)
    {
        var p = new ManagedDriverPolicy();

        // 1. Exclusion des pilotes de Windows Update (GPO, MDM).
        var gpExclude = Dword(reg, WindowsUpdate, "ExcludeWUDriversInQualityUpdate");
        var mdmExclude = Dword(reg, MdmUpdate, "ExcludeWUDriversInQualityUpdate");
        var sources = new List<string>();
        if (gpExclude == 1) sources.Add("GPO");
        if (mdmExclude == 1) sources.Add("MDM");
        p.WindowsUpdateDriversExcluded = sources.Count > 0;
        p.ExclusionSource = sources.Count == 0 ? null : string.Join(" + ", sources);

        // 2. WSUS (GPO, MDM UpdateServiceUrl) et source des pilotes.
        var wuServer = Str(reg, WindowsUpdate, "WUServer");
        var useWuServer = Dword(reg, WindowsUpdateAu, "UseWUServer") == 1;
        var mdmServer = Str(reg, MdmUpdate, "UpdateServiceUrl");
        if (useWuServer && wuServer is not null) { p.WsusConfigured = true; p.WsusServer = wuServer; }
        else if (mdmServer is not null && Uri.TryCreate(mdmServer, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
        { p.WsusConfigured = true; p.WsusServer = mdmServer; }
        p.DoNotConnectToWindowsUpdate = Dword(reg, WindowsUpdate, "DoNotConnectToWindowsUpdateInternetLocations") == 1;

        int? source = null;
        if (Dword(reg, WindowsUpdateAu, "UseUpdateClassPolicySource") == 1 && Dword(reg, WindowsUpdate, DriverSourceValue) is { } gp)
        { source = gp; p.DriverUpdateSourceOrigin = "GPO « Spécifier le service source pour des classes spécifiques de mises à jour Windows »"; }
        else if (Dword(reg, MdmUpdate, DriverSourceValue) is { } mdm)
        { source = mdm; p.DriverUpdateSourceOrigin = "MDM Update/SetPolicyDrivenUpdateSourceForDriverUpdates"; }
        else if (Dword(reg, PolicyState, "UseUpdateClassPolicySource") == 1 && Dword(reg, PolicyState, DriverSourceValue) is { } resolved)
        { source = resolved; p.DriverUpdateSourceOrigin = "état résolu de Windows Update (PolicyState)"; }

        if (p.WsusConfigured)
        {
            p.DriversRoutedToWsus = source != 0; // sans stratégie de source, les pilotes restent sur WSUS
            p.DriverUpdateSource = p.DriversRoutedToWsus ? "Wsus" : "WindowsUpdate";
            p.DriverUpdateSourceOrigin ??= "WSUS configuré, aucune stratégie de source pour les pilotes (ils restent sur WSUS)";
        }
        else if (source is not null)
        {
            p.DriverUpdateSource = "WindowsUpdate";
            if (source == 1) p.Messages.Add("Pilotes dirigés vers WSUS par stratégie, mais aucun serveur WSUS configuré : Windows Update direct.");
        }

        // 3. MDM (Intune) et Configuration Manager.
        foreach (var guid in reg.GetSubKeyNames(Enrollments).Where(n => Guid.TryParse(n, out _)))
        {
            var provider = Str(reg, $@"{Enrollments}\{guid}", "ProviderID");
            if (provider is null) continue;
            var state = Dword(reg, $@"{Enrollments}\{guid}", "EnrollmentState");
            if (state is not null and not 1) continue; // 1 = inscrit
            var intune = string.Equals(provider, IntuneProviderId, StringComparison.OrdinalIgnoreCase);
            // Autorités locales de Windows (« Deploy Authority », « Local Authority », « Cloud Authority »...) présentes sur tout
            // poste : pas une MDM. Autre fournisseur : seulement une inscription MDM complète (6) ou par jonction Entra (13).
            if (!intune && (LocalAuthorities.Contains(provider) || Dword(reg, $@"{Enrollments}\{guid}", "EnrollmentType") is not (6 or 13))) continue;
            p.MdmEnrolled = true;
            var label = intune ? "Intune" : provider;
            if (p.MdmProvider is null || label == "Intune") p.MdmProvider = label;
        }
        p.MdmUpdatePolicies = reg.GetValueNames(MdmUpdate).Any(n => !n.EndsWith("_ProviderSet", StringComparison.OrdinalIgnoreCase) &&
                                                                   !n.EndsWith("_WinningProvider", StringComparison.OrdinalIgnoreCase) &&
                                                                   !n.EndsWith("_LastWrite", StringComparison.OrdinalIgnoreCase));
        p.ConfigMgrClient = reg.KeyExists(CcmExecService);

        // 4. Restrictions d'installation de périphériques.
        var r = new DeviceInstallRestrictions
        {
            DenyDeviceIds = List(reg, "DenyDeviceIDs"),
            DenyDeviceIdsRetroactive = Dword(reg, Restrictions, "DenyDeviceIDsRetroactive") == 1,
            DenyDeviceClasses = List(reg, "DenyDeviceClasses"),
            DenyDeviceClassesRetroactive = Dword(reg, Restrictions, "DenyDeviceClassesRetroactive") == 1,
            DenyInstanceIds = List(reg, "DenyInstanceIDs"),
            DenyInstanceIdsRetroactive = Dword(reg, Restrictions, "DenyInstanceIDsRetroactive") == 1,
            AllowDeviceIds = List(reg, "AllowDeviceIDs"),
            AllowDeviceClasses = List(reg, "AllowDeviceClasses"),
            AllowInstanceIds = List(reg, "AllowInstanceIDs"),
            DenyUnspecified = Dword(reg, Restrictions, "DenyUnspecified") == 1,
            DenyRemovableDevices = Dword(reg, Restrictions, "DenyRemovableDevices") == 1,
            AllowAdminInstall = Dword(reg, Restrictions, "AllowAdminInstall") == 1,
            Layered = Dword(reg, Restrictions, "AllowDenyLayered") == 1,
        };
        if (r.Layered && r.DenyUnspecified)
        {
            r.DenyUnspecified = false; // ignorée par Windows quand l'évaluation par couches est active
            p.Messages.Add("« Empêcher l'installation des périphériques non décrits » ignorée par Windows : l'évaluation par couches est active.");
        }
        if (r.DenyRemovableDevices)
            p.Messages.Add("« Empêcher l'installation de périphériques amovibles » est active : SpokaPilote ne sait pas dire quels périphériques sont amovibles ; Windows refusera leur pilote.");
        if (r.IsActive || r.AllowDeviceIds.Count + r.AllowDeviceClasses.Count + r.AllowInstanceIds.Count > 0) p.DeviceInstallRestrictions = r;

        // 5. Ordre de recherche des pilotes et applications des constructeurs (information).
        p.DriverSearchOrder = Dword(reg, DriverSearchingPolicy, "SearchOrderConfig") switch
        {
            0 => "always",
            1 => "ifNeeded",
            2 => "never",
            _ => Dword(reg, DriverSearchingPolicy, "DontSearchWindowsUpdate") == 1 ? "never"
                : Dword(reg, DriverSearchingSetting, "SearchOrderConfig") switch { 0 => "never", 1 => "always", 2 => "ifNeeded", _ => null },
        };
        if (Dword(reg, DeviceMetadataPolicy, "PreventDeviceMetadataFromNetwork") is { } meta) p.PreventDeviceMetadataFromNetwork = meta == 1;
        else if (Dword(reg, DeviceMetadataSetting, "PreventDeviceMetadataFromNetwork") is { } metaSetting) p.PreventDeviceMetadataFromNetwork = metaSetting == 1;
        if (p.DriverSearchOrder == "never")
            p.Messages.Add("Windows ne cherche pas lui-même les pilotes sur Windows Update (ordre de recherche des pilotes) : information, SpokaPilote reste utilisable.");

        // 6. Mode : le plus contraignant l'emporte.
        p.Mode = p.WindowsUpdateDriversExcluded ? ManagedDriverMode.WindowsUpdateExcluded
            : p.DriversRoutedToWsus ? ManagedDriverMode.Wsus
            : p.MdmEnrolled && p.MdmUpdatePolicies ? ManagedDriverMode.Mdm
            : ManagedDriverMode.None;

        if (p.MdmEnrolled) p.Managers.Add(p.MdmLabel);
        if (p.WsusConfigured) p.Managers.Add("WSUS");
        if (p.ConfigMgrClient) p.Managers.Add("ConfigMgr");
        if (gpExclude == 1 || r.IsActive || reg.GetValueNames(WindowsUpdate).Count > 0) p.Managers.Add("GPO");
        return p;
    }

    private static List<string> List(IPolicyRegistry reg, string name)
    {
        // Liste activée : valeur DWORD du même nom à 1 (GPO et MDM ADMX) ; sans cette valeur, une liste présente est prise en compte (prudence).
        var enabled = Dword(reg, Restrictions, name);
        if (enabled == 0) return new List<string>();
        var path = $@"{Restrictions}\{name}";
        return reg.GetValueNames(path)
            .Select(n => reg.GetValue(path, n) as string)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(v => v!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int? Dword(IPolicyRegistry reg, string path, string name) => reg.GetValue(path, name) switch
    {
        int i => i,
        long l => (int)l,
        string s when int.TryParse(s.Trim(), out var v) => v,
        _ => null,
    };

    private static string? Str(IPolicyRegistry reg, string path, string name) =>
        reg.GetValue(path, name) is string s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}
