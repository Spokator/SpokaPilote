using System.Text.Json.Serialization;
using SpokaPilote.Core.Models;

namespace SpokaPilote.Core.Inventory;

/// <summary>
/// Outil de l'organisation qui gère les pilotes du poste, du plus au moins contraignant pour SpokaPilote (voir
/// docs/POLITIQUE.md, « Cohabitation avec Intune, WSUS et les stratégies de groupe »).
/// </summary>
public enum ManagedDriverMode
{
    /// <summary>Aucune gestion des pilotes détectée : SpokaPilote fonctionne normalement.</summary>
    None,
    /// <summary>Pilotes Microsoft distribués par WSUS (ou Configuration Manager) : pas de contournement de WSUS, pas de catalogue Microsoft.</summary>
    Wsus,
    /// <summary>Pilotes exclus de Windows Update (GPO / MDM « ExcludeWUDriversInQualityUpdate ») : ni Windows Update, ni catalogue Microsoft.</summary>
    WindowsUpdateExcluded,
    /// <summary>Windows Update piloté par une MDM (Intune) qui laisse passer les pilotes : analyse seule (dépôt de l'entreprise excepté).</summary>
    Mdm,
}

/// <summary>
/// Restrictions d'installation de périphériques (GPO / MDM « Device Installation Restrictions »,
/// HKLM\SOFTWARE\Policies\Microsoft\Windows\DeviceInstall\Restrictions). Windows refuse lui-même d'installer un pilote
/// pour un périphérique refusé : SpokaPilote ne le tente donc jamais et dit pourquoi.
/// </summary>
public sealed class DeviceInstallRestrictions
{
    public List<string> DenyDeviceIds { get; set; } = new();
    public bool DenyDeviceIdsRetroactive { get; set; }
    public List<string> DenyDeviceClasses { get; set; } = new();
    public bool DenyDeviceClassesRetroactive { get; set; }
    public List<string> DenyInstanceIds { get; set; } = new();
    public bool DenyInstanceIdsRetroactive { get; set; }
    public List<string> AllowDeviceIds { get; set; } = new();
    public List<string> AllowDeviceClasses { get; set; } = new();
    public List<string> AllowInstanceIds { get; set; } = new();
    /// <summary>« Empêcher l'installation des périphériques non décrits par d'autres paramètres de stratégie ».</summary>
    public bool DenyUnspecified { get; set; }
    /// <summary>« Empêcher l'installation de périphériques amovibles » (non évaluable par SpokaPilote : signalé seulement).</summary>
    public bool DenyRemovableDevices { get; set; }
    /// <summary>« Autoriser les administrateurs à passer outre » (assistants Ajout de matériel / Mise à jour du pilote seulement).</summary>
    public bool AllowAdminInstall { get; set; }
    /// <summary>« Appliquer un ordre d'évaluation par couches » : ID d'instance &gt; ID matériels &gt; classe &gt; amovible.</summary>
    public bool Layered { get; set; }

    [JsonIgnore]
    public bool IsActive => DenyDeviceIds.Count > 0 || DenyDeviceClasses.Count > 0 || DenyInstanceIds.Count > 0 || DenyUnspecified || DenyRemovableDevices;

    /// <summary>
    /// Motif du refus de Windows pour ce périphérique, null s'il est autorisé. <paramref name="driverClassGuid"/> : classe
    /// du pilote proposé (si connue), comparée comme celle du périphérique (la stratégie « classes » vise la classe du pilote).
    /// </summary>
    public string? DenyReason(DeviceInfo device, string? driverClassGuid = null)
    {
        var ids = device.HardwareIds.Concat(device.CompatibleIds).Where(i => !string.IsNullOrWhiteSpace(i)).ToList();
        var classes = new[] { device.ClassGuid, driverClassGuid }.Select(NormalizeGuid).Where(g => g is not null).Distinct().ToList();

        string? Match(List<string> list, IEnumerable<string?> values) =>
            values.FirstOrDefault(v => v is not null && list.Any(x => string.Equals(x.Trim(), v.Trim(), StringComparison.OrdinalIgnoreCase)));
        string? MatchClass(List<string> list) => classes.FirstOrDefault(c => list.Any(x => NormalizeGuid(x) == c));

        var denyInstance = Match(DenyInstanceIds, new[] { device.InstanceId });
        var denyId = Match(DenyDeviceIds, ids);
        var denyClass = MatchClass(DenyDeviceClasses);
        var allowInstance = Match(AllowInstanceIds, new[] { device.InstanceId }) is not null;
        var allowId = Match(AllowDeviceIds, ids) is not null;
        var allowClass = MatchClass(AllowDeviceClasses) is not null;

        string Deny(string what) => $"« Restrictions d'installation de périphériques » : {what}";
        if (Layered)
        {
            // Ordre par couches (Windows 10 1809+ / 11) : la règle la plus précise l'emporte ; dans une couche, « empêcher » d'abord.
            // « Non décrits par d'autres paramètres » est alors ignoré par Windows.
            if (denyInstance is not null) return Deny($"ID d'instance refusé ({denyInstance})");
            if (allowInstance) return null;
            if (denyId is not null) return Deny($"ID matériel refusé ({denyId})");
            if (allowId) return null;
            if (denyClass is not null) return Deny($"classe de périphérique refusée ({denyClass})");
            return null;
        }
        // Évaluation par défaut : tout « empêcher » l'emporte sur tout « autoriser ».
        if (denyInstance is not null) return Deny($"ID d'instance refusé ({denyInstance})");
        if (denyId is not null) return Deny($"ID matériel refusé ({denyId})");
        if (denyClass is not null) return Deny($"classe de périphérique refusée ({denyClass})");
        if (DenyUnspecified && !allowInstance && !allowId && !allowClass)
            return Deny("seuls les périphériques explicitement autorisés peuvent être installés, et celui-ci ne l'est pas");
        return null;
    }

    /// <summary>Refus d'une classe de pilote sans périphérique visé (proposition sans cible).</summary>
    public string? DenyReasonForClass(string? driverClassGuid)
    {
        var g = NormalizeGuid(driverClassGuid);
        if (g is null || DenyDeviceClasses.All(x => NormalizeGuid(x) != g)) return null;
        if (Layered && AllowDeviceClasses.Any(x => NormalizeGuid(x) == g)) return null;
        return $"« Restrictions d'installation de périphériques » : classe de périphérique refusée ({g})";
    }

    internal static string? NormalizeGuid(string? value) =>
        Guid.TryParse(value?.Trim(), out var g) ? g.ToString("B").ToLowerInvariant() : null;

    public string Describe()
    {
        var parts = new List<string>();
        if (DenyInstanceIds.Count > 0) parts.Add($"{DenyInstanceIds.Count} ID d'instance refusé(s){(DenyInstanceIdsRetroactive ? " (aussi déjà installés)" : "")}");
        if (DenyDeviceIds.Count > 0) parts.Add($"{DenyDeviceIds.Count} ID matériel(s) refusé(s){(DenyDeviceIdsRetroactive ? " (aussi déjà installés)" : "")}");
        if (DenyDeviceClasses.Count > 0) parts.Add($"{DenyDeviceClasses.Count} classe(s) refusée(s){(DenyDeviceClassesRetroactive ? " (aussi déjà installées)" : "")}");
        if (DenyUnspecified) parts.Add("tout périphérique non autorisé explicitement refusé");
        if (DenyRemovableDevices) parts.Add("périphériques amovibles refusés");
        var allowed = AllowInstanceIds.Count + AllowDeviceIds.Count + AllowDeviceClasses.Count;
        if (allowed > 0) parts.Add($"{allowed} autorisation(s)");
        if (Layered) parts.Add("évaluation par couches");
        if (AllowAdminInstall) parts.Add("dérogation des administrateurs (assistants Windows)");
        return string.Join(", ", parts);
    }
}

/// <summary>
/// Gestion des pilotes déjà en place dans l'organisation (Intune / Windows Update for Business, WSUS / Configuration
/// Manager, stratégies de groupe), lue dans le registre du poste en lecture seule (voir <see cref="ManagedDriverPolicyReader"/>).
/// Publiée dans le rapport d'analyse (« managedDriverPolicy », facultatif) et appliquée aux propositions par défaut
/// (<see cref="Respect"/>) : SpokaPilote n'installe pas un pilote que les outils de l'organisation excluent ou bloquent.
/// </summary>
public sealed class ManagedDriverPolicy
{
    // ------------------------------------------------------------------ synthèse (rapport, console)

    public ManagedDriverMode Mode { get; set; } = ManagedDriverMode.None;
    /// <summary>Gestion respectée (RespectManagedDriverPolicy, vrai par défaut). Faux : seulement signalée (hors restrictions d'installation).</summary>
    public bool Respect { get; set; } = true;
    /// <summary>Origine du choix : « défaut », « settings.json » ou « politique de pilotes ».</summary>
    public string? RespectOrigin { get; set; }
    /// <summary>Phrase de synthèse (« Pilotes gérés par Intune : SpokaPilote les analyse sans les installer... »).</summary>
    public string Summary { get; set; } = "";
    /// <summary>Outils de gestion détectés : « Intune », « WSUS », « ConfigMgr », « GPO »...</summary>
    public List<string> Managers { get; set; } = new();

    // ------------------------------------------------------------------ Windows Update

    /// <summary>« Ne pas inclure les pilotes avec les mises à jour Windows » (ExcludeWUDriversInQualityUpdate = 1).</summary>
    public bool WindowsUpdateDriversExcluded { get; set; }
    /// <summary>Origine de l'exclusion : « GPO », « MDM » ou les deux.</summary>
    public string? ExclusionSource { get; set; }
    public bool WsusConfigured { get; set; }
    public string? WsusServer { get; set; }
    /// <summary>Source des pilotes de Windows Update : « WindowsUpdate » ou « Wsus ».</summary>
    public string? DriverUpdateSource { get; set; }
    /// <summary>D'où vient <see cref="DriverUpdateSource"/> : stratégie « source de service » (GPO / MDM), état résolu, ou défaut de WSUS.</summary>
    public string? DriverUpdateSourceOrigin { get; set; }
    /// <summary>WSUS configuré et pilotes non redirigés vers Windows Update : les pilotes Microsoft passent par WSUS.</summary>
    public bool DriversRoutedToWsus { get; set; }
    /// <summary>DoNotConnectToWindowsUpdateInternetLocations = 1 : aucune connexion directe aux services Windows Update.</summary>
    public bool DoNotConnectToWindowsUpdate { get; set; }
    /// <summary>La recherche Windows Update de SpokaPilote interroge directement Windows Update (WindowsUpdateBypassWsus effectif).</summary>
    public bool BypassWsus { get; set; }

    // ------------------------------------------------------------------ MDM, Configuration Manager

    public bool MdmEnrolled { get; set; }
    /// <summary>« Intune » (ProviderID « MS DM Server ») ou identifiant du fournisseur MDM.</summary>
    public string? MdmProvider { get; set; }
    /// <summary>Stratégies Windows Update reçues de la MDM (PolicyManager\current\device\Update).</summary>
    public bool MdmUpdatePolicies { get; set; }
    public bool ConfigMgrClient { get; set; }

    // ------------------------------------------------------------------ installation de périphériques

    public DeviceInstallRestrictions? DeviceInstallRestrictions { get; set; }
    /// <summary>
    /// « Ordre de recherche des pilotes » (stratégie DriverSearching\SearchOrderConfig, sinon réglage « Paramètres
    /// d'installation de périphériques ») : « always », « ifNeeded », « never » ; information seulement.
    /// </summary>
    public string? DriverSearchOrder { get; set; }
    /// <summary>Applications et icônes des constructeurs non téléchargées (PreventDeviceMetadataFromNetwork) ; information.</summary>
    public bool? PreventDeviceMetadataFromNetwork { get; set; }

    // ------------------------------------------------------------------ résultat sur l'analyse

    /// <summary>Propositions bloquées par la gestion de l'entreprise lors de cette analyse.</summary>
    public int SuppressedCandidates { get; set; }
    /// <summary>Périphériques en erreur dont Windows refuse l'installation (restrictions d'installation).</summary>
    public int RestrictedDevices { get; set; }
    public List<string> Messages { get; set; } = new();

    [JsonIgnore] public bool IsManaged => Mode != ManagedDriverMode.None || DeviceInstallRestrictions?.IsActive == true;

    /// <summary>Recherche Windows Update de SpokaPilote autorisée à contourner WSUS (sinon : via WSUS, pilotes approuvés seulement).</summary>
    [JsonIgnore] public bool AllowsWsusBypass => !(Respect && WsusConfigured && (DriversRoutedToWsus || DoNotConnectToWindowsUpdate));

    [JsonIgnore] private bool RestrictionsEnforced => DeviceInstallRestrictions is { IsActive: true } r && (Respect || !r.AllowAdminInstall);

    /// <summary>Nom affiché de la MDM (« Intune » par défaut).</summary>
    [JsonIgnore] public string MdmLabel => MdmProvider ?? "Intune";

    public const string OverrideHint =
        "pour changer : RespectManagedDriverPolicy = false dans settings.json (administrateur) ou « respectManagedDriverPolicy »: false dans les réglages de la politique de pilotes";

    // ------------------------------------------------------------------ choix « respecter » et synthèse

    /// <summary>
    /// Fixe <see cref="Respect"/> : la politique de pilotes de l'organisation (settings.respectManagedDriverPolicy) l'emporte
    /// sur settings.json (RespectManagedDriverPolicy, vrai par défaut). Puis calcule la synthèse et le contournement effectif de WSUS.
    /// </summary>
    public ManagedDriverPolicy Resolve(bool settingValue, bool? policyValue, bool bypassWsusSetting = true)
    {
        Respect = policyValue ?? settingValue;
        RespectOrigin = policyValue is not null ? "politique de pilotes" : settingValue ? "défaut" : "settings.json";
        BypassWsus = WsusConfigured && bypassWsusSetting && AllowsWsusBypass;
        Summary = BuildSummary();
        return this;
    }

    private string BuildSummary()
    {
        if (!IsManaged)
            return Managers.Count == 0
                ? "Aucune gestion des pilotes par l'entreprise détectée."
                : $"{string.Join(", ", Managers)} détecté(s), sans gestion des pilotes : SpokaPilote fonctionne normalement.";
        var parts = new List<string>();
        var what = Mode switch
        {
            ManagedDriverMode.Mdm => $"Les pilotes de ce poste sont gérés par {MdmLabel} (Windows Update piloté par {MdmLabel})",
            ManagedDriverMode.WindowsUpdateExcluded => $"L'entreprise exclut les pilotes de Windows Update sur ce poste ({ExclusionSource})",
            ManagedDriverMode.Wsus => $"Les pilotes Microsoft de ce poste sont distribués par WSUS{(WsusServer is null ? "" : $" ({WsusServer})")}",
            _ => null,
        };
        if (what is not null)
        {
            parts.Add(!Respect ? $"{what} ; RespectManagedDriverPolicy désactivé ({RespectOrigin}) : SpokaPilote installe quand même" : Mode switch
            {
                ManagedDriverMode.Mdm => $"{what} : SpokaPilote les analyse sans les installer (sauf dépôt de l'entreprise) ; {OverrideHint}",
                ManagedDriverMode.WindowsUpdateExcluded => $"{what} : SpokaPilote n'installe pas non plus de pilote Windows Update ni du catalogue Microsoft",
                _ => $"{what} : recherche Windows Update par WSUS (pilotes approuvés seulement), pas de pilote du catalogue Microsoft hors WSUS",
            });
        }
        if (DeviceInstallRestrictions is { IsActive: true } r)
            parts.Add($"Restrictions d'installation de périphériques actives ({r.Describe()}) : " +
                      (RestrictionsEnforced ? "aucun pilote n'est tenté pour un périphérique refusé" : "non appliquées par SpokaPilote (dérogation des administrateurs et RespectManagedDriverPolicy désactivé)"));
        return string.Join(". ", parts) + ".";
    }

    // ------------------------------------------------------------------ évaluation des propositions

    /// <summary>
    /// Motif du blocage d'une proposition par la gestion de l'entreprise, null si elle reste installable. Ordre :
    /// restrictions d'installation (Windows refuserait), puis, si la gestion est respectée : MDM (tout sauf le dépôt de
    /// l'entreprise), exclusion des pilotes Windows Update (Windows Update et catalogue Microsoft), WSUS (catalogue Microsoft).
    /// Les propositions informatives (lien vers le site du fabricant) ne sont jamais bloquées : elles ne s'installent pas.
    /// </summary>
    public string? Evaluate(DriverCandidate candidate, IReadOnlyList<DeviceInfo> devices)
    {
        if (candidate.IsInformational) return null;
        if (RestrictionsEnforced)
        {
            var r = DeviceInstallRestrictions!;
            var classGuid = DeviceClassGuids.For(candidate.Category);
            var targets = devices.Where(d => candidate.TargetDeviceIds.Contains(d.InstanceId, StringComparer.OrdinalIgnoreCase)).ToList();
            var denied = targets.Count == 0 ? r.DenyReasonForClass(classGuid) : targets.Select(d => r.DenyReason(d, classGuid)).FirstOrDefault(x => x is not null);
            if (denied is not null)
                return $"Installation interdite sur ce poste par la stratégie de l'entreprise {denied} : Windows refuserait ce pilote." +
                       (r.AllowAdminInstall ? " (Dérogation des administrateurs : réservée aux assistants de Windows.)" : "");
        }
        if (!Respect) return null;
        return Mode switch
        {
            ManagedDriverMode.Mdm when candidate.Source != DriverSourceKind.LocalRepository =>
                $"Les pilotes de ce poste sont gérés par {MdmLabel} : SpokaPilote les analyse sans les installer (le dépôt de l'entreprise reste utilisable) ; {OverrideHint}.",
            ManagedDriverMode.WindowsUpdateExcluded when candidate.Source is DriverSourceKind.WindowsUpdate or DriverSourceKind.MicrosoftCatalog =>
                $"L'entreprise exclut les pilotes de Windows Update sur ce poste (« Ne pas inclure les pilotes avec les mises à jour Windows », {ExclusionSource}) : " +
                $"SpokaPilote n'installe pas ce pilote Microsoft ; {OverrideHint}.",
            ManagedDriverMode.Wsus when candidate.Source == DriverSourceKind.MicrosoftCatalog =>
                $"Les pilotes Microsoft de ce poste sont distribués par WSUS{(WsusServer is null ? "" : $" ({WsusServer})")} : SpokaPilote n'installe pas de pilote " +
                $"du catalogue Microsoft hors de WSUS ; {OverrideHint}.",
            _ => null,
        };
    }

    /// <summary>Périphérique dont Windows refuse l'installation (restrictions d'installation), pour la note de santé ; null sinon.</summary>
    public string? DeviceDenyReason(DeviceInfo device) =>
        RestrictionsEnforced ? DeviceInstallRestrictions!.DenyReason(device) : null;

    /// <summary>
    /// Applique la gestion de l'entreprise : renseigne <see cref="DriverCandidate.BlockedReason"/> et
    /// <see cref="DriverCandidate.BlockedByManagement"/> des propositions concernées (une proposition déjà bloquée par la
    /// politique garde son motif) et retire les alternatives bloquées. Renvoie les propositions bloquées par cet appel.
    /// </summary>
    public List<DriverCandidate> Apply(IEnumerable<DriverCandidate> candidates, IReadOnlyList<DeviceInfo> devices)
    {
        var blocked = new List<DriverCandidate>();
        foreach (var c in candidates)
        {
            for (var i = c.Alternatives.Count - 1; i >= 0; i--)
            {
                var alt = c.Alternatives[i];
                if (alt.TargetDeviceIds.Count == 0) alt.TargetDeviceIds.AddRange(c.TargetDeviceIds);
                if (Evaluate(alt, devices) is not null) c.Alternatives.RemoveAt(i);
            }
            if (c.BlockedReason is not null || Evaluate(c, devices) is not { } reason) continue;
            c.BlockedReason = reason;
            c.BlockedByManagement = true;
            blocked.Add(c);
        }
        return blocked;
    }
}

/// <summary>GUID des classes d'installation Windows usuelles (nom de classe publié par Windows Update → GUID).</summary>
internal static class DeviceClassGuids
{
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Display"] = "{4d36e968-e325-11ce-bfc1-08002be10318}",
        ["Net"] = "{4d36e972-e325-11ce-bfc1-08002be10318}",
        ["MEDIA"] = "{4d36e96c-e325-11ce-bfc1-08002be10318}",
        ["System"] = "{4d36e97d-e325-11ce-bfc1-08002be10318}",
        ["USB"] = "{36fc9e60-c465-11cf-8056-444553540000}",
        ["HIDClass"] = "{745a17a0-74d3-11d0-b6fe-00a0c90f57da}",
        ["Bluetooth"] = "{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}",
        ["Printer"] = "{4d36e979-e325-11ce-bfc1-08002be10318}",
        ["DiskDrive"] = "{4d36e967-e325-11ce-bfc1-08002be10318}",
        ["CDROM"] = "{4d36e965-e325-11ce-bfc1-08002be10318}",
        ["Camera"] = "{ca3e7ab9-b4c3-4ae6-8251-579ef933890f}",
        ["Image"] = "{6bdd1fc6-810f-11d0-bec7-08002be2092f}",
        ["SCSIAdapter"] = "{4d36e97b-e325-11ce-bfc1-08002be10318}",
        ["HDC"] = "{4d36e96a-e325-11ce-bfc1-08002be10318}",
        ["Keyboard"] = "{4d36e96b-e325-11ce-bfc1-08002be10318}",
        ["Mouse"] = "{4d36e96f-e325-11ce-bfc1-08002be10318}",
        ["Monitor"] = "{4d36e96e-e325-11ce-bfc1-08002be10318}",
        ["Modem"] = "{4d36e96d-e325-11ce-bfc1-08002be10318}",
        ["Ports"] = "{4d36e978-e325-11ce-bfc1-08002be10318}",
        ["Biometric"] = "{53d29ef7-377c-4d14-864b-eb3a85769359}",
        ["SmartCardReader"] = "{50dd5230-ba8a-11d1-bf5d-0000f805f530}",
        ["Firmware"] = "{f2e7dd72-6468-4e36-b6f1-6488f42c1b52}",
        ["SoftwareComponent"] = "{5c4c3332-344d-483c-8739-259e934c9cc8}",
        ["Extension"] = "{e2f84ce7-8efa-411c-aa69-97454ca4cb57}",
        ["AudioEndpoint"] = "{c166523c-fe0c-4a94-a586-f1a80cfbbf3e}",
        ["Sensor"] = "{5175d334-c371-4806-b3ba-71fd53c9258d}",
    };

    public static string? For(string? className) =>
        className is null ? null : Known.TryGetValue(className.Trim(), out var g) ? g : DeviceInstallRestrictions.NormalizeGuid(className);
}
