using System.Globalization;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Inventory;
using SpokaPilote.Core.Online;

namespace SpokaPilote.Core.Diagnostics;

/// <summary>Sondes du poste pour le diagnostic : lecture seule (WMI, registre, schtasks, pnputil, console).</summary>
public static class DiagnosticProbes
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    /// <summary>Environnement de diagnostic de ce poste, selon les emplacements en vigueur (installé, portable, SPOKAPILOTE_HOME).</summary>
    public static DiagnosticEnvironment ForThisPc(Settings settings, string productVersion)
    {
        var layout = AppPaths.Layout;
        var identity = AppIdentity.Current;
        var localAppDataRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Édition Microsoft Store : dossier réel du paquet (ce que le paquet écrit sous %LocalAppData% y est rangé).
        var localAppData = AppDistribution.PackageFamilyName is { } family
            ? AppDistribution.PackageUserDataRoot(localAppDataRoot, family, identity.DataFolderName)
            : Path.Combine(localAppDataRoot, identity.DataFolderName);
        var writableRoot = layout.UserRoot ?? layout.Root;
        var writableMachineRoot = layout.UserRoot ?? layout.MachineRoot;

        var logFolders = new List<(string, string)> { ("poste", Path.Combine(layout.MachineRoot, "Logs")) };
        if (layout.UserRoot is not null) logFolders.Add(("utilisateur", Path.Combine(layout.UserRoot, "Logs")));
        logFolders.Add(("utilisateur", Path.Combine(localAppData, "Logs")));

        var policyCaches = new List<(string, string)> { ("poste", Path.Combine(layout.MachineRoot, AppPaths.PolicyCacheFileName)) };
        var rolloutCaches = new List<(string, string)> { ("poste", Path.Combine(layout.MachineRoot, AppPaths.RolloutDecisionsCacheFileName)) };
        if (layout.UserRoot is not null)
        {
            policyCaches.Add(("utilisateur", Path.Combine(layout.UserRoot, AppPaths.PolicyCacheFileName)));
            rolloutCaches.Add(("utilisateur", Path.Combine(layout.UserRoot, AppPaths.RolloutDecisionsCacheFileName)));
        }

        var secrets = new List<string>();
        if (!string.IsNullOrWhiteSpace(settings.ServerToken)) secrets.Add(settings.ServerToken);

        return new DiagnosticEnvironment
        {
            Product = identity.ProductName,
            ProductVersion = productVersion,
            Layout = layout,
            IsElevated = DataProtection.IsElevated,
            ComputerName = Environment.MachineName,
            Settings = settings,
            LogFolders = logFolders,
            ReportFolders = [Path.Combine(layout.Root, "Reports"), Path.Combine(writableRoot, "Reports"), Path.Combine(localAppData, "Reports")],
            HistoryFolder = Path.Combine(layout.MachineRoot, "History"),
            PolicyCaches = policyCaches,
            RolloutCaches = rolloutCaches,
            ReferenceListCache = Path.Combine(writableRoot, "Cache", "known-bad-drivers.json"),
            SettingsFile = Path.Combine(layout.Root, "settings.json"),
            TokenFile = SecretStore.UsesTokenFile ? Path.Combine(layout.Root, SecretStore.TokenFileName) : null,
            QuarantineMarker = layout.Mode == DataLocationMode.Portable ? null : Path.Combine(layout.Root, ConfigQuarantine.MarkerFileName),
            QuarantineFolder = layout.Mode == DataLocationMode.Portable ? null : Path.Combine(layout.Root, DataRootProtector.QuarantineFolderName),
            SetupApiLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF", "setupapi.dev.log"),
            Seeds = CollectSeeds(settings),
            Secrets = secrets,
            SystemSummary = ct => Task.Run(SystemSummary, ct),
            ScheduledTasks = ScheduledTasksAsync,
            ConsoleCheck = ct => ConsoleCheckAsync(settings, ct),
            DriverPolicies = ct => Task.Run(DriverPolicies, ct),
            PnpUtil = RunPnpUtilAsync,
        };
    }

    // ------------------------------------------------------------------ système

    private static string SystemSummary()
    {
        var sb = new StringBuilder();
        var s = SystemInfoProvider.Collect();
        string? build = null, ubr = null, edition = null, installType = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            build = key?.GetValue("CurrentBuild")?.ToString();
            ubr = key?.GetValue("UBR")?.ToString();
            edition = key?.GetValue("EditionID")?.ToString();
            installType = key?.GetValue("InstallationType")?.ToString();
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { /* facultatif */ }

        sb.AppendLine("SYSTÈME");
        sb.AppendLine($"Windows               : {s.OsCaption} {s.OsDisplayVersion} — build {build ?? s.OsBuild.ToString()}{(ubr is null ? "" : "." + ubr)} ({edition}{(installType is null ? "" : ", " + installType)})");
        sb.AppendLine($"Version               : {s.OsVersion}");
        sb.AppendLine($"Architecture          : système {RuntimeInformation.OSArchitecture}, processus {RuntimeInformation.ProcessArchitecture} ({s.Architecture})");
        sb.AppendLine($"Nom de l'ordinateur   : {s.ComputerName}");
        sb.AppendLine($"Fabricant             : {s.Manufacturer}");
        sb.AppendLine($"Modèle                : {s.DisplayModel}{(s.SystemSku is null ? "" : $" — SKU {s.SystemSku}")}");
        if (s.BaseBoardProduct is not null) sb.AppendLine($"Carte mère            : {s.BaseBoardManufacturer} {s.BaseBoardProduct}");
        sb.AppendLine($"BIOS                  : {s.BiosVersion ?? "?"}{(s.BiosReleaseDate is { } d ? $" du {d.ToString("dd/MM/yyyy", Fr)}" : "")}");
        sb.AppendLine($"N° de série           : {s.SerialNumber ?? "?"}");
        sb.AppendLine($"Identifiant (GUID)    : {s.MachineId ?? "?"}");
        var cs = Wmi("SELECT PartOfDomain, Domain, Workgroup FROM Win32_ComputerSystem").FirstOrDefault();
        if (cs is not null)
            sb.AppendLine($"Domaine               : {(cs["PartOfDomain"] is true ? $"{cs["Domain"]} (membre d'un domaine)" : $"aucun (groupe de travail {cs["Workgroup"]})")}");
        sb.AppendLine($"Session               : {Environment.UserDomainName}\\{Environment.UserName}");
        sb.AppendLine($"Langue                : interface {CultureInfo.CurrentUICulture.Name}, système {CultureInfo.InstalledUICulture.Name}");
        sb.AppendLine($"Fuseau horaire        : {TimeZoneInfo.Local.Id}");
        sb.AppendLine($"Démarré depuis        : {TimeSpan.FromMilliseconds(Environment.TickCount64):d\\ \\j\\ hh\\ \\h\\ mm\\ \\m\\i\\n}");
        sb.AppendLine($".NET                  : {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Exécutable            : {Environment.ProcessPath}");
        sb.AppendLine($"Édition               : {AppDistribution.Describe()} [{AppDistribution.ChannelName}]");
        sb.AppendLine($"Protection des données: {(DataProtection.Enforced ? "appliquée (exécution élevée)" : "non appliquée par ce processus")}{(DataProtection.UnprotectedLocation ? " — emplacement sans ACL" : "")}");
        foreach (var drive in new[] { Path.GetPathRoot(Environment.SystemDirectory), Path.GetPathRoot(AppPaths.Layout.Root) }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(drive)) continue;
            try
            {
                var info = new DriveInfo(drive);
                sb.AppendLine($"Disque {drive,-15}: {info.AvailableFreeSpace / 1073741824.0:0.0} Go libres sur {info.TotalSize / 1073741824.0:0} Go ({info.DriveFormat})");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { /* lecteur réseau ou absent */ }
        }
        try
        {
            using var sb2 = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            if (sb2?.GetValue("UEFISecureBootEnabled") is int secure) sb.AppendLine($"Secure Boot           : {(secure == 1 ? "activé" : "désactivé")}");
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { /* facultatif */ }
        return sb.ToString();
    }

    private static List<ManagementBaseObject> Wmi(string query)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(query);
            return searcher.Get().Cast<ManagementBaseObject>().ToList();
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            Log.Debug($"WMI ({query}) : {ex.Message}");
            return [];
        }
    }

    private static string? WmiString(ManagementBaseObject o, string property)
    {
        try { return o[property]?.ToString()?.Trim(); }
        catch (ManagementException) { return null; }
    }

    // ------------------------------------------------------------------ valeurs à anonymiser

    /// <summary>Valeurs identifiantes du poste (anonymisation) : nom, comptes, domaine, numéros de série, réseau, serveurs.</summary>
    public static AnonymizationSeeds CollectSeeds(Settings settings)
    {
        var seeds = new AnonymizationSeeds();
        void Try(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Log.Debug($"Anonymisation : valeur non relevée ({ex.Message})"); }
        }

        seeds.ComputerNames.Add(Environment.MachineName);
        Try(() => seeds.ComputerNames.Add(Dns.GetHostName()));
        Try(() =>
        {
            var props = IPGlobalProperties.GetIPGlobalProperties();
            seeds.ComputerNames.Add(props.HostName);
            if (!string.IsNullOrWhiteSpace(props.DomainName)) seeds.Domains.Add(props.DomainName);
        });
        if (!string.Equals(Environment.UserDomainName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)) seeds.Domains.Add(Environment.UserDomainName);
        seeds.UserNames.Add(Environment.UserName);

        Try(() =>
        {
            foreach (var cs in Wmi("SELECT PartOfDomain, Domain, UserName FROM Win32_ComputerSystem"))
            {
                if (cs["PartOfDomain"] is true && WmiString(cs, "Domain") is { } domain)
                {
                    seeds.Domains.Add(domain);
                    if (domain.Contains('.')) seeds.Domains.Add(domain.Split('.')[0]);
                }
                if (WmiString(cs, "UserName") is { } user) seeds.UserNames.Add(user);
            }
        });
        // Une personne = un pseudonyme : compte (« Pierre »), nom complet et dossier de profil (« pierr », nom tronqué d'un
        // compte Microsoft) sont regroupés par SID.
        var bySid = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void Alias(string? sid, string? name)
        {
            if (string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(name)) return;
            if (!bySid.TryGetValue(sid, out var names)) bySid[sid] = names = new List<string>();
            names.Add(name.Trim());
        }
        Try(() =>
        {
            using var me = System.Security.Principal.WindowsIdentity.GetCurrent();
            Alias(me.User?.Value, Environment.UserName);
            Alias(me.User?.Value, me.Name);
        });
        Try(() =>
        {
            foreach (var u in Wmi("SELECT Name, FullName, SID FROM Win32_UserAccount WHERE LocalAccount = TRUE"))
            {
                var sid = WmiString(u, "SID");
                Alias(sid, WmiString(u, "Name"));
                Alias(sid, WmiString(u, "FullName"));
            }
        });
        Try(() =>
        {
            using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            foreach (var sid in list?.GetSubKeyNames() ?? [])
            {
                if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !sid.StartsWith("S-1-12-", StringComparison.Ordinal)) continue;
                using var profile = list!.OpenSubKey(sid);
                if (profile?.GetValue("ProfileImagePath") is string path && Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } leaf)
                    Alias(sid, leaf);
            }
        });
        seeds.UserAliasGroups.AddRange(bySid.Values);

        Try(() =>
        {
            foreach (var (query, props) in new[]
                     {
                         ("SELECT SerialNumber FROM Win32_BIOS", new[] { "SerialNumber" }),
                         ("SELECT IdentifyingNumber, UUID FROM Win32_ComputerSystemProduct", new[] { "IdentifyingNumber", "UUID" }),
                         ("SELECT SerialNumber FROM Win32_BaseBoard", new[] { "SerialNumber" }),
                         ("SELECT SerialNumber FROM Win32_SystemEnclosure", new[] { "SerialNumber" }),
                         ("SELECT SerialNumber FROM Win32_DiskDrive", new[] { "SerialNumber" }),
                     })
                foreach (var o in Wmi(query))
                    foreach (var p in props)
                        if (WmiString(o, p) is { Length: >= 4 } value && !IsJunkSerial(value))
                            (p == "UUID" ? seeds.Guids : seeds.SerialNumbers).Add(value);
        });
        Try(() => { if (SystemInfoProvider.ReadMachineId() is { } id) seeds.Guids.Add(id); });

        Try(() =>
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                var mac = nic.GetPhysicalAddress().ToString();
                if (mac.Length == 12) seeds.MacAddresses.Add(mac);
                var ip = nic.GetIPProperties();
                if (!string.IsNullOrWhiteSpace(ip.DnsSuffix)) seeds.Domains.Add(ip.DnsSuffix);
                seeds.IpAddresses.AddRange(ip.UnicastAddresses.Select(a => a.Address.ToString()));
                seeds.IpAddresses.AddRange(ip.GatewayAddresses.Select(a => a.Address.ToString()));
                seeds.IpAddresses.AddRange(ip.DnsAddresses.Select(a => a.ToString()));
                Try(() => seeds.IpAddresses.AddRange(ip.DhcpServerAddresses.Select(a => a.ToString())));
                Try(() => seeds.IpAddresses.AddRange(ip.WinsServersAddresses.Select(a => a.ToString())));
            }
        });

        foreach (var url in new[] { settings.ServerUrl, settings.PolicySource, settings.PrinterCatalogUrl }.Concat(settings.RepositoryPaths).Concat(settings.ExtraTrustedHosts))
            if (ServerOf(url) is { } server) seeds.Servers.Add(server);
        Try(() =>
        {
            using var wu = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate");
            foreach (var name in new[] { "WUServer", "WUStatusServer", "UpdateServiceUrlAlternate" })
                if (ServerOf(wu?.GetValue(name) as string) is { } server) seeds.Servers.Add(server);
        });
        return seeds;
    }

    private static bool IsJunkSerial(string value) =>
        value.Contains("O.E.M", StringComparison.OrdinalIgnoreCase) || value.Contains("Default string", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("System Serial", StringComparison.OrdinalIgnoreCase) || value.Contains("None", StringComparison.OrdinalIgnoreCase) ||
        value.All(c => c is '0' or ' ' or '-' or 'F' or 'f');

    /// <summary>Serveur d'une URL (« https://srv:8443/... ») ou d'un chemin UNC (« \\srv\partage »), sinon la valeur si c'est un nom d'hôte.</summary>
    internal static string? ServerOf(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        if (v.StartsWith(@"\\", StringComparison.Ordinal)) return v[2..].Split('\\', '/')[0] is { Length: > 0 } unc ? unc : null;
        if (Uri.TryCreate(v, UriKind.Absolute, out var uri) && !uri.IsFile && !string.IsNullOrEmpty(uri.Host)) return uri.Host;
        if (Path.IsPathRooted(v)) return null;
        return v.Contains('.') && !v.Contains(' ') && !v.Contains('\\') ? v.TrimStart('*', '.') : null;
    }

    // ------------------------------------------------------------------ tâches, console, registre, pnputil

    private static async Task<string> ScheduledTasksAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        foreach (var (label, name, status) in new[]
                 {
                     ("Maintenance planifiée", MaintenanceScheduler.TaskName, (Func<CancellationToken, Task<MaintenanceStatus>>)MaintenanceScheduler.StatusAsync),
                     ("Agent (actions de la console)", AgentScheduler.TaskName, AgentScheduler.StatusAsync),
                 })
        {
            sb.AppendLine($"{label} — {name}");
            var s = await status(ct).ConfigureAwait(false);
            if (!s.Exists)
            {
                sb.AppendLine(DataProtection.IsElevated ? "  absente" : "  absente ou illisible sans droits administrateur");
                sb.AppendLine();
                continue;
            }
            sb.AppendLine($"  état            : {s.State ?? "?"}");
            sb.AppendLine($"  déclencheur     : {s.TriggerSummary ?? "?"}");
            sb.AppendLine($"  commande        : {s.Command} {s.Arguments}");
            sb.AppendLine($"  dernière        : {(s.LastRun is { } last ? last.ToString("dd/MM/yyyy HH:mm", Fr) : "jamais")} — {MaintenanceScheduler.ResultLabel(s.LastResult)}");
            sb.AppendLine($"  prochaine       : {(s.NextRun is { } next ? next.ToString("dd/MM/yyyy HH:mm", Fr) : "—")}");
            if (s.MissedRuns > 0) sb.AppendLine($"  manquées        : {s.MissedRuns}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static async Task<string> ConsoleCheckAsync(Settings settings, CancellationToken ct)
    {
        if (!ServerClient.IsConfigured(settings)) return "Aucune console centrale configurée sur ce poste (ServerUrl vide).\n";
        var sb = new StringBuilder();
        sb.AppendLine($"Console               : {settings.ServerUrl}");
        sb.AppendLine($"Cache de pilotes      : UseConsoleCache = {settings.UseConsoleCache}, catalogues {(settings.ConsoleCacheCatalogs ? "relayés" : "en direct")}");
        sb.AppendLine($"Jeton                 : {(string.IsNullOrWhiteSpace(settings.ServerToken) ? DataProtection.IsElevated || !SecretStore.UsesTokenFile ? "aucun" : "non lisible sans droits administrateur (test du jeton impossible)" : "présent (jamais exporté)")}");
        try
        {
            var client = new ServerClient(settings);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var started = DateTime.UtcNow;
            var status = await client.TestAsync(timeout.Token).ConfigureAwait(false);
            sb.AppendLine($"Joignable             : {(status.Reachable ? "oui" : "non")}{(status.ServerVersion is null ? "" : $" (SpokaPilote Server {status.ServerVersion})")}, {(DateTime.UtcNow - started).TotalMilliseconds:0} ms");
            if (status.Reachable) sb.AppendLine($"Jeton accepté         : {(status.Authorized ? $"oui (accès {status.Access})" : "non")}");
            sb.AppendLine($"Message               : {status.Message}");
        }
        catch (ServerException ex)
        {
            sb.AppendLine($"Adresse invalide      : {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sb.AppendLine("Pas de réponse en 30 secondes.");
        }
        return sb.ToString();
    }

    /// <summary>Clés du registre (lecture seule) qui changent la façon dont Windows trouve ou accepte les pilotes.</summary>
    internal static readonly string[] PolicyKeys =
    [
        @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate",
        @"SOFTWARE\Policies\Microsoft\Windows\DriverSearching",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\DriverSearching",
        @"SOFTWARE\Policies\Microsoft\Windows\DeviceInstall",
        @"SOFTWARE\Policies\Microsoft\Windows\Device Metadata",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Device Metadata",
        @"SOFTWARE\Microsoft\PolicyManager\current\device\Update",
        @"SOFTWARE\Microsoft\PolicyManager\current\device\DeviceInstallation",
        @"SOFTWARE\Microsoft\WindowsUpdate\UpdatePolicy\PolicyState",
        @"SOFTWARE\Policies\Microsoft\Windows\DeviceGuard",
        @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity",
        @"SYSTEM\CurrentControlSet\Control\CI\Policy",
    ];

    private static string DriverPolicies()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Stratégies et réglages Windows qui concernent les pilotes (HKLM, lecture seule). Absent = réglage par défaut de Windows.");
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, Environment.Is64BitOperatingSystem ? RegistryView.Registry64 : RegistryView.Default);
        foreach (var path in PolicyKeys)
        {
            sb.AppendLine();
            sb.AppendLine($"[HKLM\\{path}]");
            try
            {
                using var key = hklm.OpenSubKey(path);
                if (key is null) { sb.AppendLine("  (absente)"); continue; }
                var count = 0;
                DumpKey(key, sb, "  ", 0, ref count);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                sb.AppendLine($"  illisible : {ex.Message}");
            }
        }
        return sb.ToString();
    }

    private static void DumpKey(RegistryKey key, StringBuilder sb, string indent, int depth, ref int count)
    {
        foreach (var name in key.GetValueNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (++count > 400) { sb.AppendLine($"{indent}… (liste limitée)"); return; }
            var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var text = value switch
            {
                string[] multi => string.Join(" | ", multi),
                byte[] bytes => bytes.Length > 64 ? $"({bytes.Length} octets)" : Convert.ToHexString(bytes),
                null => "",
                _ => value.ToString(),
            };
            sb.AppendLine($"{indent}{(name.Length == 0 ? "(par défaut)" : name)} = {text}");
        }
        if (depth >= 3) return;
        foreach (var sub in key.GetSubKeyNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using var child = key.OpenSubKey(sub);
                if (child is null) continue;
                sb.AppendLine($"{indent}[{sub}]");
                DumpKey(child, sb, indent + "  ", depth + 1, ref count);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                sb.AppendLine($"{indent}[{sub}] illisible : {ex.Message}");
            }
        }
    }

    private static async Task<(int ExitCode, string Output)> RunPnpUtilAsync(string arguments, CancellationToken ct)
    {
        // Latin-1 : octet pour octet ; le texte est ensuite décodé (UTF-8 ou page de codes ANSI selon la version de Windows).
        var r = await ProcessRunner.RunAsync(ProcessRunner.SystemTool("pnputil.exe"), arguments, timeout: TimeSpan.FromMinutes(3), ct: ct, outputEncoding: Encoding.Latin1)
            .ConfigureAwait(false);
        var output = TextDecoding.Decode(Encoding.Latin1.GetBytes(r.Combined));
        return (r.TimedOut ? -1 : r.ExitCode, r.TimedOut ? output + "\n(interrompu : plus de 3 minutes)" : output);
    }
}

/// <summary>Nom et emplacement par défaut de l'archive, et export complet.</summary>
public static class DiagnosticExport
{
    /// <summary>
    /// « SpokaPilote-diagnostic-PC-COMPTA-20261129-1430.zip » ; anonymisé : « SpokaPilote-diagnostic-anonyme-… » (le nom
    /// du fichier ne révèle pas celui du poste).
    /// </summary>
    public static string DefaultFileName(string computerName, bool anonymize, DateTime now) =>
        $"{AppIdentity.Current.ProductName}-diagnostic-{(anonymize ? "anonyme" : AppPaths.SafeName(computerName.Trim().ToUpperInvariant(), 40))}-{now:yyyyMMdd-HHmm}.zip";

    /// <summary>Copie portable : dossier « Diagnostics » de la clé ; sinon le Bureau (ou, à défaut, le dossier des données écrites par ce processus).</summary>
    public static string DefaultFolder(AppLayout layout)
    {
        if (layout.PortableHome is { } portable) return Path.Combine(portable, "Diagnostics");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        return !string.IsNullOrEmpty(desktop) && Directory.Exists(desktop) ? desktop : Path.Combine(layout.UserRoot ?? layout.Root, "Diagnostics");
    }

    public static async Task<DiagnosticResult> CreateAsync(DiagnosticEnvironment env, DiagnosticOptions options, string outputPath,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var (files, notes) = await DiagnosticCollector.CollectAsync(env, options, progress, ct).ConfigureAwait(false);
        progress?.Report(options.Anonymize ? "Anonymisation et écriture de l'archive..." : "Écriture de l'archive...");
        var anonymizer = options.Anonymize ? new DiagnosticAnonymizer(env.Seeds) : null;
        var redactor = new SecretRedactor(env.Secrets.Append(env.Settings.ServerToken));
        var header = new DiagnosticHeader(env.Product, env.ProductVersion, env.IsElevated, env.Layout.IsPortable);
        var result = await Task.Run(() => DiagnosticArchive.Write(files, notes, outputPath, options, anonymizer, redactor, header), ct).ConfigureAwait(false);
        Log.Info($"Diagnostic exporté : {result.ArchivePath} ({result.Entries.Count} fichiers, {result.ArchiveBytes:N0} octets, {(result.Anonymized ? "anonymisé" : "non anonymisé")}).");
        return result;
    }
}
