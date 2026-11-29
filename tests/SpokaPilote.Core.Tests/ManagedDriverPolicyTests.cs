using SpokaPilote.Core.Engine;
using SpokaPilote.Core.Health;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Inventory;
using SpokaPilote.Core.Models;
using SpokaPilote.Core.Policy;

namespace SpokaPilote.Core.Tests;

/// <summary>
/// Cohabitation avec Intune, WSUS et les stratégies de groupe : détection (registre simulé, chemins documentés par
/// Microsoft), comportement pour chaque combinaison (docs/POLITIQUE.md), propositions jamais installées, santé, rapports.
/// </summary>
public class ManagedDriverPolicyTests
{
    // ------------------------------------------------------------------ registre simulé

    private sealed class FakeRegistry : IPolicyRegistry
    {
        private readonly Dictionary<string, Dictionary<string, object>> _keys = new(StringComparer.OrdinalIgnoreCase);

        public FakeRegistry Set(string path, string name, object value)
        {
            if (!_keys.TryGetValue(path, out var values)) _keys[path] = values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            values[name] = value;
            return this;
        }

        public FakeRegistry Key(string path)
        {
            _keys.TryAdd(path, new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase));
            return this;
        }

        /// <summary>Liste d'une stratégie de restriction (valeur DWORD 1 + sous-clé « 1 », « 2 »... comme l'éditeur de stratégies).</summary>
        public FakeRegistry List(string name, params string[] items)
        {
            Set(ManagedDriverPolicyReader.Restrictions, name, 1);
            var path = $@"{ManagedDriverPolicyReader.Restrictions}\{name}";
            Key(path);
            for (var i = 0; i < items.Length; i++) Set(path, (i + 1).ToString(), items[i]);
            return this;
        }

        public object? GetValue(string path, string name) => _keys.TryGetValue(path, out var v) && v.TryGetValue(name, out var o) ? o : null;
        public IReadOnlyList<string> GetValueNames(string path) => _keys.TryGetValue(path, out var v) ? v.Keys.ToList() : new List<string>();
        public IReadOnlyList<string> GetSubKeyNames(string path) => _keys.Keys
            .Where(k => k.StartsWith(path + "\\", StringComparison.OrdinalIgnoreCase))
            .Select(k => k[(path.Length + 1)..].Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        public bool KeyExists(string path) => _keys.ContainsKey(path) || GetSubKeyNames(path).Count > 0;

        public FakeRegistry Wsus(string server = "https://wsus.exemple.local:8531") =>
            Set(ManagedDriverPolicyReader.WindowsUpdate, "WUServer", server).Set(ManagedDriverPolicyReader.WindowsUpdateAu, "UseWUServer", 1);

        public FakeRegistry Intune(bool updatePolicies = true)
        {
            var enrollment = $@"{ManagedDriverPolicyReader.Enrollments}\{Guid.NewGuid():D}";
            Set(enrollment, "ProviderID", "MS DM Server").Set(enrollment, "EnrollmentState", 1);
            Set($@"{ManagedDriverPolicyReader.Enrollments}\Context", "LastLoggedOnUser", "x"); // sous-clé non GUID : ignorée
            if (updatePolicies)
                Set(ManagedDriverPolicyReader.MdmUpdate, "DeferQualityUpdatesPeriodInDays", 7)
                    .Set(ManagedDriverPolicyReader.MdmUpdate, "DeferQualityUpdatesPeriodInDays_ProviderSet", 1);
            return this;
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sp-managed-{Guid.NewGuid():N}");
        public TempDir() => Directory.CreateDirectory(Path);
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose() { try { Directory.Delete(Path, true); } catch { } }
    }

    private static ManagedDriverPolicy Read(FakeRegistry reg, bool respect = true, bool? policy = null, bool bypass = true) =>
        ManagedDriverPolicyReader.Read(reg).Resolve(respect, policy, bypass);

    // ------------------------------------------------------------------ jeux d'essai

    private static readonly DeviceInfo Gpu = new()
    {
        InstanceId = @"PCI\VEN_8086&DEV_46A6&SUBSYS_0B0F1028&REV_0C\3&11583659&0&10",
        Name = "Intel(R) Iris(R) Xe Graphics",
        ClassName = "Display",
        ClassGuid = "{4d36e968-e325-11ce-bfc1-08002be10318}",
        HardwareIds = new[] { @"PCI\VEN_8086&DEV_46A6&SUBSYS_0B0F1028&REV_0C", @"PCI\VEN_8086&DEV_46A6&SUBSYS_0B0F1028" },
        CompatibleIds = new[] { @"PCI\VEN_8086&DEV_46A6&REV_0C", @"PCI\VEN_8086&DEV_46A6", @"PCI\VEN_8086&CC_030000" },
        DriverVersion = "31.0.101.4000",
    };

    /// <summary>Lecteur d'empreintes sans pilote (code 28) : pas encore de classe connue.</summary>
    private static readonly DeviceInfo Fingerprint = new()
    {
        InstanceId = @"USB\VID_27C6&PID_63AC\5&2E3B6A6&0&9",
        Name = "Périphérique inconnu",
        HardwareIds = new[] { @"USB\VID_27C6&PID_63AC&REV_0100", @"USB\VID_27C6&PID_63AC" },
        CompatibleIds = new[] { @"USB\Class_FF&SubClass_00&Prot_00", @"USB\Class_FF" },
        ErrorCode = 28,
    };

    private static readonly IReadOnlyList<DeviceInfo> Devices = new[] { Gpu, Fingerprint };

    private static DriverCandidate Candidate(DriverSourceKind source, DeviceInfo device, string? category = null, CandidateKind kind = CandidateKind.Update,
        string? version = "31.0.101.5590", bool informational = false)
    {
        var c = new DriverCandidate
        {
            Id = $"{source}:{device.Name}:{version}",
            Source = source,
            Title = $"{source} - {device.Name}",
            Version = version,
            Category = category,
            Kind = kind,
            MatchedHardwareId = device.HardwareIds[0],
            MatchRank = 0,
            IsInformational = informational,
        };
        c.TargetDeviceIds.Add(device.InstanceId);
        c.TargetDeviceNames.Add(device.Name);
        return c;
    }

    private static readonly DriverSourceKind[] AllSources = Enum.GetValues<DriverSourceKind>();

    private static HashSet<DriverSourceKind> Installable(ManagedDriverPolicy m) =>
        AllSources.Where(s => m.Evaluate(Candidate(s, Gpu, "Display"), Devices) is null).ToHashSet();

    // ------------------------------------------------------------------ détection

    [Fact]
    public void Unmanaged_pc_changes_nothing()
    {
        var m = Read(new FakeRegistry());
        Assert.Equal(ManagedDriverMode.None, m.Mode);
        Assert.False(m.IsManaged);
        Assert.Empty(m.Managers);
        Assert.True(m.AllowsWsusBypass);
        Assert.Equal(AllSources.ToHashSet(), Installable(m));
        Assert.Contains("Aucune gestion", m.Summary);
    }

    [Fact]
    public void Group_policy_exclusion_blocks_windows_update_and_catalog_only()
    {
        var m = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.WindowsUpdate, "ExcludeWUDriversInQualityUpdate", 1));
        Assert.Equal(ManagedDriverMode.WindowsUpdateExcluded, m.Mode);
        Assert.True(m.WindowsUpdateDriversExcluded);
        Assert.Equal("GPO", m.ExclusionSource);
        Assert.Contains("GPO", m.Managers);
        var allowed = Installable(m);
        Assert.DoesNotContain(DriverSourceKind.WindowsUpdate, allowed);
        Assert.DoesNotContain(DriverSourceKind.MicrosoftCatalog, allowed);
        Assert.Contains(DriverSourceKind.Dell, allowed);
        Assert.Contains(DriverSourceKind.Nvidia, allowed);
        Assert.Contains(DriverSourceKind.LocalRepository, allowed);
        Assert.Contains("Ne pas inclure les pilotes", m.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Gpu), Devices));
    }

    [Fact]
    public void Mdm_exclusion_is_read_from_policy_manager()
    {
        var m = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.MdmUpdate, "ExcludeWUDriversInQualityUpdate", 1)
            .Set(ManagedDriverPolicyReader.WindowsUpdate, "ExcludeWUDriversInQualityUpdate", 0));
        Assert.Equal(ManagedDriverMode.WindowsUpdateExcluded, m.Mode);
        Assert.Equal("MDM", m.ExclusionSource);
    }

    [Fact]
    public void Wsus_without_source_policy_keeps_drivers_on_wsus()
    {
        var m = Read(new FakeRegistry().Wsus());
        Assert.True(m.WsusConfigured);
        Assert.True(m.DriversRoutedToWsus);
        Assert.Equal("Wsus", m.DriverUpdateSource);
        Assert.Equal(ManagedDriverMode.Wsus, m.Mode);
        // WindowsUpdateBypassWsus = true par défaut, mais la gestion de l'entreprise est respectée : pas de contournement.
        Assert.False(m.AllowsWsusBypass);
        Assert.False(m.BypassWsus);
        var allowed = Installable(m);
        Assert.Contains(DriverSourceKind.WindowsUpdate, allowed); // recherche par WSUS : pilotes approuvés
        Assert.DoesNotContain(DriverSourceKind.MicrosoftCatalog, allowed);
        Assert.Contains(DriverSourceKind.HP, allowed);
        Assert.Contains("WSUS", m.Summary);
    }

    [Fact]
    public void Wsus_requires_server_and_use_switch()
    {
        Assert.False(Read(new FakeRegistry().Set(ManagedDriverPolicyReader.WindowsUpdate, "WUServer", "https://wsus")).WsusConfigured);
        Assert.False(Read(new FakeRegistry().Set(ManagedDriverPolicyReader.WindowsUpdateAu, "UseWUServer", 1)).WsusConfigured);
        var mdm = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.MdmUpdate, "UpdateServiceUrl", "https://wsus.exemple.local:8531"));
        Assert.True(mdm.WsusConfigured);
        Assert.Equal(ManagedDriverMode.Wsus, mdm.Mode);
    }

    [Fact]
    public void Source_policy_pointing_drivers_to_windows_update_allows_bypass()
    {
        var m = Read(new FakeRegistry().Wsus()
            .Set(ManagedDriverPolicyReader.WindowsUpdateAu, "UseUpdateClassPolicySource", 1)
            .Set(ManagedDriverPolicyReader.WindowsUpdate, "SetPolicyDrivenUpdateSourceForDriverUpdates", 0));
        Assert.False(m.DriversRoutedToWsus);
        Assert.Equal("WindowsUpdate", m.DriverUpdateSource);
        Assert.Equal(ManagedDriverMode.None, m.Mode);
        Assert.True(m.AllowsWsusBypass);
        Assert.True(m.BypassWsus);
        Assert.Contains("GPO", m.DriverUpdateSourceOrigin);
        Assert.Equal(AllSources.ToHashSet(), Installable(m));
    }

    [Fact]
    public void Group_policy_source_without_gate_is_ignored_like_windows_does()
    {
        // UseUpdateClassPolicySource absent (ou écrit hors de \AU) : l'agent Windows Update ignore la valeur.
        var m = Read(new FakeRegistry().Wsus()
            .Set(ManagedDriverPolicyReader.WindowsUpdate, "UseUpdateClassPolicySource", 1)
            .Set(ManagedDriverPolicyReader.WindowsUpdate, "SetPolicyDrivenUpdateSourceForDriverUpdates", 0));
        Assert.True(m.DriversRoutedToWsus);
        Assert.Equal(ManagedDriverMode.Wsus, m.Mode);
    }

    [Fact]
    public void Mdm_source_policy_needs_no_gate_and_resolved_state_is_a_fallback()
    {
        var mdm = Read(new FakeRegistry().Wsus().Set(ManagedDriverPolicyReader.MdmUpdate, "SetPolicyDrivenUpdateSourceForDriverUpdates", 0));
        Assert.False(mdm.DriversRoutedToWsus);
        Assert.Contains("MDM", mdm.DriverUpdateSourceOrigin);

        var resolved = Read(new FakeRegistry().Wsus()
            .Set(ManagedDriverPolicyReader.PolicyState, "UseUpdateClassPolicySource", 1)
            .Set(ManagedDriverPolicyReader.PolicyState, "SetPolicyDrivenUpdateSourceForDriverUpdates", 0));
        Assert.False(resolved.DriversRoutedToWsus);
        Assert.Contains("PolicyState", resolved.DriverUpdateSourceOrigin);

        var toWsus = Read(new FakeRegistry().Wsus().Set(ManagedDriverPolicyReader.MdmUpdate, "SetPolicyDrivenUpdateSourceForDriverUpdates", 1));
        Assert.True(toWsus.DriversRoutedToWsus);
    }

    [Fact]
    public void No_direct_connection_policy_forbids_bypass_even_when_drivers_come_from_windows_update()
    {
        var m = Read(new FakeRegistry().Wsus()
            .Set(ManagedDriverPolicyReader.WindowsUpdate, "DoNotConnectToWindowsUpdateInternetLocations", 1)
            .Set(ManagedDriverPolicyReader.MdmUpdate, "SetPolicyDrivenUpdateSourceForDriverUpdates", 0));
        Assert.True(m.DoNotConnectToWindowsUpdate);
        Assert.False(m.AllowsWsusBypass);
        Assert.True(Read(new FakeRegistry().Wsus().Set(ManagedDriverPolicyReader.WindowsUpdate, "DoNotConnectToWindowsUpdateInternetLocations", 1), respect: false)
            .AllowsWsusBypass);
    }

    [Fact]
    public void Intune_managing_windows_update_means_analysis_and_repository_only()
    {
        var m = Read(new FakeRegistry().Intune());
        Assert.True(m.MdmEnrolled);
        Assert.Equal("Intune", m.MdmProvider);
        Assert.True(m.MdmUpdatePolicies);
        Assert.Equal(ManagedDriverMode.Mdm, m.Mode);
        Assert.Contains("Intune", m.Managers);
        Assert.Equal(new HashSet<DriverSourceKind> { DriverSourceKind.LocalRepository }, Installable(m));
        var reason = m.Evaluate(Candidate(DriverSourceKind.Dell, Gpu), Devices)!;
        Assert.Contains("gérés par Intune", reason);
        Assert.Contains("sans les installer", reason);
        Assert.Contains("RespectManagedDriverPolicy", reason); // comment changer
        // Lien vers la page officielle d'Intel / AMD : jamais installé de toute façon, jamais marqué bloqué.
        Assert.Null(m.Evaluate(Candidate(DriverSourceKind.Intel, Gpu, informational: true), Devices));
    }

    [Fact]
    public void Enrolment_alone_or_unenrolled_state_does_not_manage_drivers()
    {
        var enrolledOnly = Read(new FakeRegistry().Intune(updatePolicies: false));
        Assert.Equal(ManagedDriverMode.None, enrolledOnly.Mode);
        Assert.Contains("Intune", enrolledOnly.Managers);
        Assert.Equal(AllSources.ToHashSet(), Installable(enrolledOnly));

        var reg = new FakeRegistry().Set(ManagedDriverPolicyReader.MdmUpdate, "DeferQualityUpdatesPeriodInDays", 7);
        var stale = $@"{ManagedDriverPolicyReader.Enrollments}\{Guid.NewGuid():D}";
        reg.Set(stale, "ProviderID", "MS DM Server").Set(stale, "EnrollmentState", 6); // désinscrit
        Assert.False(Read(reg).MdmEnrolled);
        Assert.Equal(ManagedDriverMode.None, Read(reg).Mode);
    }

    [Fact]
    public void Windows_local_authorities_are_not_an_mdm_but_a_third_party_mdm_is()
    {
        // Relevé sur un poste personnel Windows 11 25H2 (aucune MDM) : ces inscriptions locales existent partout.
        var reg = new FakeRegistry().Set(ManagedDriverPolicyReader.MdmUpdate, "DeferQualityUpdatesPeriodInDays", 7);
        foreach (var (provider, type) in new[] { ("Deploy Authority", 30), ("Cloud Authority", 31), ("Local Authority", 28) })
        {
            var key = $@"{ManagedDriverPolicyReader.Enrollments}\{Guid.NewGuid():D}";
            reg.Set(key, "ProviderID", provider).Set(key, "EnrollmentState", 1).Set(key, "EnrollmentType", type);
        }
        var local = Read(reg);
        Assert.False(local.MdmEnrolled);
        Assert.Empty(local.Managers);

        var other = $@"{ManagedDriverPolicyReader.Enrollments}\{Guid.NewGuid():D}";
        reg.Set(other, "ProviderID", "AirWatchMDM").Set(other, "EnrollmentState", 1).Set(other, "EnrollmentType", 6);
        var thirdParty = Read(reg);
        Assert.Equal("AirWatchMDM", thirdParty.MdmProvider);
        Assert.Equal(ManagedDriverMode.Mdm, thirdParty.Mode);
        Assert.Contains("gérés par AirWatchMDM", thirdParty.Evaluate(Candidate(DriverSourceKind.Dell, Gpu), Devices));
    }

    [Fact]
    public void Exclusion_and_wsus_take_precedence_over_mdm()
    {
        var excluded = Read(new FakeRegistry().Intune().Set(ManagedDriverPolicyReader.MdmUpdate, "ExcludeWUDriversInQualityUpdate", 1));
        Assert.Equal(ManagedDriverMode.WindowsUpdateExcluded, excluded.Mode);
        Assert.Contains(DriverSourceKind.Lenovo, Installable(excluded));

        var coManaged = Read(new FakeRegistry().Intune().Wsus());
        Assert.Equal(ManagedDriverMode.Wsus, coManaged.Mode);
    }

    [Fact]
    public void Configuration_manager_client_is_reported_without_blocking()
    {
        var m = Read(new FakeRegistry().Key(ManagedDriverPolicyReader.CcmExecService));
        Assert.True(m.ConfigMgrClient);
        Assert.Contains("ConfigMgr", m.Managers);
        Assert.Equal(ManagedDriverMode.None, m.Mode);
        Assert.Equal(AllSources.ToHashSet(), Installable(m));
        // ConfigMgr avec point de mise à jour logiciel : WSUS configuré par le client → règle WSUS.
        Assert.Equal(ManagedDriverMode.Wsus, Read(new FakeRegistry().Key(ManagedDriverPolicyReader.CcmExecService).Wsus()).Mode);
    }

    [Fact]
    public void Driver_search_order_and_metadata_are_information_only()
    {
        var never = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.DriverSearchingPolicy, "SearchOrderConfig", 2)
            .Set(ManagedDriverPolicyReader.DeviceMetadataPolicy, "PreventDeviceMetadataFromNetwork", 1));
        Assert.Equal("never", never.DriverSearchOrder);
        Assert.True(never.PreventDeviceMetadataFromNetwork);
        Assert.Contains(never.Messages, msg => msg.Contains("ne cherche pas"));
        Assert.Equal(AllSources.ToHashSet(), Installable(never));

        var setting = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.DriverSearchingSetting, "SearchOrderConfig", 1)
            .Set(ManagedDriverPolicyReader.DeviceMetadataSetting, "PreventDeviceMetadataFromNetwork", 0));
        Assert.Equal("always", setting.DriverSearchOrder);
        Assert.False(setting.PreventDeviceMetadataFromNetwork);
    }

    // ------------------------------------------------------------------ respecter ou non (réglage, politique)

    [Theory]
    [InlineData(true, null, true, "défaut")]
    [InlineData(false, null, false, "settings.json")]
    [InlineData(true, false, false, "politique de pilotes")]
    [InlineData(false, true, true, "politique de pilotes")]
    public void Driver_policy_overrides_the_local_setting(bool setting, bool? policy, bool expected, string origin)
    {
        var m = Read(new FakeRegistry().Intune(), respect: setting, policy: policy);
        Assert.Equal(expected, m.Respect);
        Assert.Equal(origin, m.RespectOrigin);
    }

    [Fact]
    public void Not_respecting_only_reports_management()
    {
        foreach (var reg in new[]
                 {
                     new FakeRegistry().Intune(),
                     new FakeRegistry().Set(ManagedDriverPolicyReader.WindowsUpdate, "ExcludeWUDriversInQualityUpdate", 1),
                     new FakeRegistry().Wsus(),
                 })
        {
            var m = Read(reg, respect: false);
            Assert.True(m.IsManaged);
            Assert.Equal(AllSources.ToHashSet(), Installable(m));
            Assert.Contains("installe quand même", m.Summary);
        }
        var wsus = Read(new FakeRegistry().Wsus(), respect: false);
        Assert.True(wsus.AllowsWsusBypass);
        Assert.True(wsus.BypassWsus);
        Assert.False(Read(new FakeRegistry().Wsus(), respect: false, bypass: false).BypassWsus); // WindowsUpdateBypassWsus = false
    }

    [Fact]
    public void Settings_default_respects_management_and_policy_file_accepts_the_override()
    {
        Assert.True(new Settings().RespectManagedDriverPolicy);
        var parsed = DriverPolicy.Parse("""{ "schema": 1, "name": "Siège", "settings": { "respectManagedDriverPolicy": false } }""");
        Assert.Empty(parsed.Errors);
        Assert.False(parsed.Policy!.Settings.RespectManagedDriverPolicy);
        Assert.False(parsed.Policy.Settings.IsDefault);
        Assert.Null(DriverPolicy.Parse("""{ "schema": 1, "name": "Siège" }""").Policy!.Settings.RespectManagedDriverPolicy);
    }

    // ------------------------------------------------------------------ restrictions d'installation de périphériques

    [Fact]
    public void Denied_device_id_is_never_attempted_whatever_the_source_or_setting()
    {
        var reg = new FakeRegistry().List("DenyDeviceIDs", @"USB\Class_FF").Set(ManagedDriverPolicyReader.Restrictions, "DenyDeviceIDsRetroactive", 1);
        foreach (var respect in new[] { true, false })
        {
            var m = Read(reg, respect);
            Assert.True(m.IsManaged);
            Assert.True(m.DeviceInstallRestrictions!.DenyDeviceIdsRetroactive);
            var reason = m.Evaluate(Candidate(DriverSourceKind.LocalRepository, Fingerprint, kind: CandidateKind.MissingDriver), Devices);
            Assert.Contains(@"ID matériel refusé (USB\Class_FF)", reason);
            Assert.Contains("Windows refuserait", reason);
            Assert.Null(m.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Gpu, "Display"), Devices));
            Assert.NotNull(m.DeviceDenyReason(Fingerprint));
        }
    }

    [Fact]
    public void Administrator_override_lifts_restrictions_only_when_management_is_not_respected()
    {
        var reg = new FakeRegistry().List("DenyDeviceIDs", @"USB\VID_27C6&PID_63AC").Set(ManagedDriverPolicyReader.Restrictions, "AllowAdminInstall", 1);
        var respected = Read(reg);
        Assert.Contains("Dérogation des administrateurs", respected.Evaluate(Candidate(DriverSourceKind.Dell, Fingerprint), Devices));
        var notRespected = Read(reg, respect: false);
        Assert.Null(notRespected.Evaluate(Candidate(DriverSourceKind.Dell, Fingerprint), Devices));
        Assert.Null(notRespected.DeviceDenyReason(Fingerprint));
    }

    [Fact]
    public void Denied_class_matches_the_device_class_or_the_driver_class()
    {
        var display = Read(new FakeRegistry().List("DenyDeviceClasses", "{4D36E968-E325-11CE-BFC1-08002BE10318}"));
        Assert.Contains("classe de périphérique refusée", display.Evaluate(Candidate(DriverSourceKind.Nvidia, Gpu), Devices));
        // Périphérique sans classe (pas de pilote) : classe du pilote proposé (« Biometric »).
        var biometric = Read(new FakeRegistry().List("DenyDeviceClasses", "{53d29ef7-377c-4d14-864b-eb3a85769359}"));
        Assert.NotNull(biometric.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Fingerprint, "Biometric", CandidateKind.MissingDriver), Devices));
        Assert.Null(biometric.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Fingerprint, "USB", CandidateKind.MissingDriver), Devices));
        Assert.Null(biometric.DeviceDenyReason(Fingerprint)); // classe du périphérique inconnue : rien à signaler en santé
        // Proposition sans périphérique visé (firmware) : classe du pilote seule.
        var firmware = new DriverCandidate { Id = "fw", Source = DriverSourceKind.Dell, Title = "BIOS", Category = "Firmware", Kind = CandidateKind.Firmware };
        Assert.NotNull(Read(new FakeRegistry().List("DenyDeviceClasses", "{f2e7dd72-6468-4e36-b6f1-6488f42c1b52}")).Evaluate(firmware, Devices));
    }

    [Fact]
    public void Deny_unspecified_allows_only_explicitly_allowed_devices()
    {
        var m = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.Restrictions, "DenyUnspecified", 1)
            .List("AllowDeviceIDs", @"PCI\VEN_8086&CC_030000"));
        Assert.Null(m.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Gpu), Devices));
        Assert.Contains("explicitement autorisés", m.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Fingerprint), Devices));
        var byClass = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.Restrictions, "DenyUnspecified", 1)
            .List("AllowDeviceClasses", "{4d36e968-e325-11ce-bfc1-08002be10318}"));
        Assert.Null(byClass.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Gpu), Devices));
    }

    [Fact]
    public void Default_evaluation_lets_deny_win_while_layered_evaluation_lets_the_most_specific_rule_win()
    {
        FakeRegistry Reg() => new FakeRegistry().List("DenyDeviceClasses", "{4d36e968-e325-11ce-bfc1-08002be10318}")
            .List("AllowDeviceIDs", @"PCI\VEN_8086&DEV_46A6");
        Assert.NotNull(Read(Reg()).Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Gpu), Devices));
        var layered = Read(Reg().Set(ManagedDriverPolicyReader.Restrictions, "AllowDenyLayered", 1));
        Assert.True(layered.DeviceInstallRestrictions!.Layered);
        Assert.Null(layered.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Gpu), Devices));

        // Par couches : un ID d'instance refusé l'emporte sur un ID matériel autorisé.
        var instance = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.Restrictions, "AllowDenyLayered", 1)
            .List("DenyInstanceIDs", Gpu.InstanceId.ToLowerInvariant()).List("AllowDeviceIDs", @"PCI\VEN_8086&DEV_46A6"));
        Assert.Contains("ID d'instance refusé", instance.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Gpu), Devices));
    }

    [Fact]
    public void Layered_evaluation_ignores_deny_unspecified_and_disabled_lists_are_ignored()
    {
        var m = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.Restrictions, "AllowDenyLayered", 1)
            .Set(ManagedDriverPolicyReader.Restrictions, "DenyUnspecified", 1));
        Assert.False(m.DeviceInstallRestrictions?.IsActive ?? false);
        Assert.Contains(m.Messages, msg => msg.Contains("évaluation par couches"));
        Assert.Null(m.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Fingerprint), Devices));

        var disabled = new FakeRegistry().List("DenyDeviceIDs", @"USB\Class_FF").Set(ManagedDriverPolicyReader.Restrictions, "DenyDeviceIDs", 0);
        Assert.Null(Read(disabled).DeviceInstallRestrictions);
    }

    [Fact]
    public void Removable_device_policy_is_reported_but_not_guessed()
    {
        var m = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.Restrictions, "DenyRemovableDevices", 1));
        Assert.True(m.IsManaged);
        Assert.Contains(m.Messages, msg => msg.Contains("amovibles"));
        Assert.Null(m.Evaluate(Candidate(DriverSourceKind.WindowsUpdate, Fingerprint), Devices));
    }

    // ------------------------------------------------------------------ moteur : jamais installé, fusion, revérification

    [Fact]
    public void Engine_marks_suppressed_candidates_and_prefers_an_installable_source()
    {
        var excluded = Read(new FakeRegistry().Set(ManagedDriverPolicyReader.WindowsUpdate, "ExcludeWUDriversInQualityUpdate", 1));
        var wu = Candidate(DriverSourceKind.WindowsUpdate, Gpu, "Display");
        var dell = Candidate(DriverSourceKind.Dell, Gpu, "Display", version: "31.0.101.5300");
        var catalogOnly = Candidate(DriverSourceKind.MicrosoftCatalog, Fingerprint, "Biometric", CandidateKind.MissingDriver);

        var (merged, decisions) = DriverScanEngine.ApplyPolicy(new[] { wu, catalogOnly, dell }, Devices, DriverPolicy.Combine(null, null), managed: excluded);

        Assert.Contains(dell, merged);
        Assert.Null(dell.BlockedReason);
        Assert.DoesNotContain(wu, merged); // le Dell, installable, sert le même périphérique
        Assert.True(catalogOnly.BlockedByManagement);
        Assert.Contains(catalogOnly, merged); // affiché « bloqué par la gestion de l'entreprise »
        Assert.True(decisions.Single(d => d.Candidate == catalogOnly).Decision.IsManagedBlock);
        Assert.Equal(1, excluded.SuppressedCandidates);
        Assert.Equal(0, excluded.RestrictedDevices);
    }

    [Fact]
    public void Organization_policy_reason_wins_over_management_and_alternatives_are_dropped()
    {
        var wsus = Read(new FakeRegistry().Wsus());
        var policy = DriverPolicy.Parse("""{ "schema": 1, "name": "T", "rules": [ { "id": "gpu", "action": "block", "category": "Display", "reason": "Validé à part" } ] }""").Policy!;
        var blockedByPolicy = Candidate(DriverSourceKind.MicrosoftCatalog, Gpu, "Display");
        var wu = Candidate(DriverSourceKind.WindowsUpdate, Fingerprint, "Biometric", CandidateKind.MissingDriver);
        wu.Alternatives.Add(Candidate(DriverSourceKind.MicrosoftCatalog, Fingerprint, "Biometric", CandidateKind.MissingDriver, "1.0"));

        var (merged, _) = DriverScanEngine.ApplyPolicy(new[] { blockedByPolicy, wu }, Devices, DriverPolicy.Combine(policy, null), managed: wsus);

        Assert.StartsWith("Validé à part", blockedByPolicy.BlockedReason);
        Assert.False(blockedByPolicy.BlockedByManagement);
        Assert.Null(wu.BlockedReason); // Windows Update par WSUS : approuvé par l'organisation
        Assert.Empty(wu.Alternatives); // l'alternative du catalogue Microsoft ne sera jamais tentée
        Assert.Equal(2, merged.Count);
    }

    [Fact]
    public async Task Suppressed_candidates_are_never_installed_even_when_selected()
    {
        var mdm = Read(new FakeRegistry().Intune());
        var candidates = new List<DriverCandidate> { Candidate(DriverSourceKind.WindowsUpdate, Gpu, "Display"), Candidate(DriverSourceKind.Dell, Fingerprint, "Biometric", CandidateKind.MissingDriver) };
        DriverScanEngine.ApplyPolicy(candidates, Devices, DriverPolicy.Combine(null, null), managed: mdm);
        Assert.All(candidates, c => Assert.True(c.BlockedByManagement));

        var outcomes = await new DriverInstaller(new Settings(), new SystemInfo()).InstallAsync(candidates, Devices, new InstallOptions { DryRun = false });
        Assert.All(outcomes, o => Assert.Equal(InstallStatus.Blocked, o.Status));
        Assert.All(outcomes, o => Assert.Contains("gérés par Intune", o.Message));
    }

    [Fact]
    public async Task Recheck_before_install_withdraws_candidates_management_now_blocks()
    {
        using var dir = new TempDir();
        var loader = new PolicyLoader(new Settings())
        {
            UseCache = false, RefreshReferenceList = false,
            CacheFile = dir.File("policy-cache.json"), ReferenceCacheFile = dir.File("ref.json"),
        };
        var catalog = Candidate(DriverSourceKind.MicrosoftCatalog, Gpu, "Display");
        var repo = Candidate(DriverSourceKind.LocalRepository, Fingerprint, kind: CandidateKind.MissingDriver);
        var recheck = await DriverScanEngine.RecheckPolicyAsync(loader, new[] { catalog, repo }, Devices, CancellationToken.None,
            managed: Read(new FakeRegistry().Intune()));

        var withdrawn = Assert.Single(recheck.NewlyBlocked);
        Assert.Same(catalog, withdrawn.Candidate);
        Assert.True(withdrawn.Decision.IsManagedBlock);
        Assert.True(catalog.BlockedByManagement);
        Assert.Null(repo.BlockedReason); // dépôt de l'entreprise : reste installable
    }

    // ------------------------------------------------------------------ santé

    [Fact]
    public void Health_does_not_penalise_updates_left_to_management_but_keeps_broken_devices()
    {
        var mdm = Read(new FakeRegistry().Intune());
        var update = Candidate(DriverSourceKind.WindowsUpdate, Gpu, "Display");
        var missing = Candidate(DriverSourceKind.Dell, Fingerprint, "Biometric", CandidateKind.MissingDriver);
        var (merged, _) = DriverScanEngine.ApplyPolicy(new[] { update, missing }, Devices, DriverPolicy.Combine(null, null), managed: mdm);

        var health = DriverHealth.Compute(Devices, merged, null, new HealthOptions { ManagedPolicy = mdm });

        Assert.DoesNotContain(health.Findings, f => f.Code == HealthCodes.UpdateAvailable);
        var info = Assert.Single(health.Findings, f => f.Code == HealthCodes.ManagedByOrganization);
        Assert.Equal(HealthSeverity.Info, info.Severity);
        Assert.Equal(0, info.Penalty);
        Assert.StartsWith("2 pilotes laissés", info.Title);
        // Le lecteur d'empreintes ne fonctionne pas : toujours compté, avec l'explication.
        var broken = Assert.Single(health.Findings, f => f.Code == HealthCodes.MissingDriver);
        Assert.Equal(DriverHealth.PenaltyMissingOrError, broken.Penalty);
        Assert.Contains("laissé à la gestion de l'entreprise", broken.Detail);
        Assert.Equal(100 - DriverHealth.PenaltyMissingOrError, health.Score);
    }

    [Fact]
    public void Health_treats_a_device_denied_by_restrictions_as_intended()
    {
        var m = Read(new FakeRegistry().List("DenyDeviceIDs", @"USB\Class_FF"));
        var health = DriverHealth.Compute(Devices, Array.Empty<DriverCandidate>(), null, new HealthOptions { ManagedPolicy = m });
        var finding = Assert.Single(health.Findings, f => f.DeviceId == Fingerprint.InstanceId);
        Assert.Equal(HealthCodes.DeviceInstallBlocked, finding.Code);
        Assert.Equal(0, finding.Penalty);
        Assert.Equal(100, health.Score);
        Assert.Equal("A", health.Grade);

        // Sans restriction : le même périphérique coûte 15 points.
        Assert.Equal(85, DriverHealth.Compute(Devices, Array.Empty<DriverCandidate>(), null).Score);
    }

    // ------------------------------------------------------------------ rapports

    private static ScanResult Scan(ManagedDriverPolicy? managed, params DriverCandidate[] candidates) => new()
    {
        System = new SystemInfo { ComputerName = "PC-GERE-01", Manufacturer = "Dell Inc.", Model = "Latitude 7440" },
        Devices = Devices.ToList(),
        Candidates = candidates.ToList(),
        ManagedPolicy = managed,
    };

    [Fact]
    public void Report_json_carries_the_managed_policy_and_older_reports_still_load()
    {
        var mdm = Read(new FakeRegistry().Intune().Key(ManagedDriverPolicyReader.CcmExecService));
        var c = Candidate(DriverSourceKind.WindowsUpdate, Gpu, "Display");
        DriverScanEngine.ApplyPolicy(new[] { c }, Devices, DriverPolicy.Combine(null, null), managed: mdm);
        var json = ReportWriter.ToJson(Scan(mdm, c));

        Assert.Contains("\"managedDriverPolicy\"", json);
        Assert.Contains("\"mode\": \"Mdm\"", json);
        Assert.Contains("\"blockedByManagement\": true", json);
        Assert.Contains("\"suppressedCandidates\": 1", json);
        Assert.DoesNotContain("allowsWsusBypass", json); // propriétés de calcul non publiées

        using var dir = new TempDir();
        File.WriteAllText(dir.File("r.json"), json);
        var back = ScanReport.Load(dir.File("r.json"));
        Assert.Equal(ManagedDriverMode.Mdm, back.ManagedDriverPolicy!.Mode);
        Assert.Contains("ConfigMgr", back.ManagedDriverPolicy.Managers);
        Assert.True(back.Candidates.Single().BlockedByManagement);

        // Rapport antérieur (sans « managedDriverPolicy ») : relu sans erreur, champ absent ; et un rapport sans gestion
        // n'écrit pas « blockedByManagement ».
        var old = ReportWriter.ToJson(Scan(null, Candidate(DriverSourceKind.Dell, Gpu)));
        Assert.DoesNotContain("managedDriverPolicy", old);
        Assert.DoesNotContain("blockedByManagement", old);
        File.WriteAllText(dir.File("old.json"), old);
        Assert.Null(ScanReport.Load(dir.File("old.json")).ManagedDriverPolicy);
    }

    [Fact]
    public void Html_report_explains_the_management()
    {
        var wsus = Read(new FakeRegistry().Wsus("https://wsus.exemple.local:8531"));
        var c = Candidate(DriverSourceKind.MicrosoftCatalog, Gpu, "Display");
        DriverScanEngine.ApplyPolicy(new[] { c }, Devices, DriverPolicy.Combine(null, null), managed: wsus);
        var html = ReportWriter.ToHtml(Scan(wsus, c));
        Assert.Contains("<h2>Gestion des pilotes par l'entreprise</h2>", html);
        Assert.Contains("Bloqué par la gestion de l'entreprise", html);
        Assert.Contains("wsus.exemple.local", html);
    }
}
