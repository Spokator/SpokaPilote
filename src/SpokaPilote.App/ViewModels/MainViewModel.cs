using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using SpokaPilote.Core.Engine;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Models;
using SpokaPilote.Core.Sources;
using SpokaPilote.App.Localization;

namespace SpokaPilote.App.ViewModels;

/// <summary>Nature de l'opération en cours (libellés de l'Accueil).</summary>
public enum BusyKind { None, Scan, Install, Other }

/// <summary>
/// Modèle de la fenêtre principale : état commun à toutes les pages (analyse, opération en cours, droits, mise à jour,
/// mode portable, navigation) et une vue-modèle par page (<see cref="Home"/>, <see cref="Drivers"/>...).
/// </summary>
public sealed class MainViewModel : ObservableObject
{
    /// <summary>Noms stables des pages, dans l'ordre de la navigation (préférences, captures d'écran).</summary>
    public static readonly string[] PageKeys = { "accueil", "pilotes", "peripheriques", "historique", "outils", "parametres" };

    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private CancellationTokenSource? _cts;

    /// <param name="displayAlias">Nom affiché à la place du nom de l'ordinateur (captures destinées à être publiées).</param>
    /// <param name="deepScan">Type d'analyse au démarrage (préférence de l'utilisateur, ou --deep en mode capture).</param>
    /// <param name="persistPreferences">false en mode capture : les choix ne sont pas enregistrés dans les préférences.</param>
    public MainViewModel(string? displayAlias = null, bool deepScan = false, bool persistPreferences = true)
    {
        DisplayAlias = string.IsNullOrWhiteSpace(displayAlias) ? null : displayAlias.Trim();
        _deepScan = deepScan;
        _persistPreferences = persistPreferences;
        Settings = Settings.Load();
        IsAdmin = Elevation.IsAdministrator();
        foreach (var p in Settings.RepositoryPaths) RepositoryPaths.Add(p);
        _createRestorePoint = Settings.CreateRestorePoint;
        _backupDrivers = Settings.BackupDriversBeforeInstall;

        Log.Subscribe(entry => _dispatcher.BeginInvoke(() =>
        {
            LogLines.Add($"{entry.Timestamp:HH:mm:ss}  {Prefix(entry.Level)}{entry.Message}");
            while (LogLines.Count > 2000) LogLines.RemoveAt(0);
        }));

        ScanCommand = new RelayCommand(ScanAsync, () => !IsBusy);
        QuickScanCommand = new RelayCommand(() => { DeepScan = false; return ScanAsync(); }, () => !IsBusy);
        FullScanCommand = new RelayCommand(() => { DeepScan = true; return ScanAsync(); }, () => !IsBusy);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        RelaunchAsAdminCommand = new RelayCommand(RelaunchAsAdmin, () => !IsAdmin);
        RestoreQuarantineCommand = new RelayCommand(RestoreQuarantine, () => !IsBusy);
        OpenUrlCommand = new RelayCommand(p => { if (p is string url) OpenPath(url); return Task.CompletedTask; });
        NavigateCommand = new RelayCommand(p => { if (p is string key) Navigate(key); return Task.CompletedTask; });
        InstallUpdateCommand = new RelayCommand(InstallUpdateAsync, () => !IsBusy && AvailableUpdate is not null && !IsPortable && !IsStoreEdition);
        DownloadPortableUpdateCommand = new RelayCommand(DownloadPortableUpdateAsync, () => !IsBusy && AvailableUpdate is not null && IsPortable && !IsStoreEdition);
        OpenStoreCommand = new RelayCommand(() => { OpenPath(AppDistribution.StoreProductUri); return Task.CompletedTask; });
        OpenReleasePageCommand = new RelayCommand(() => { OpenPath(AvailableUpdate?.ReleaseUrl ?? Core.Online.UpdateChecker.ReleasesPage); return Task.CompletedTask; });
        RestartCommand = new RelayCommand(RestartComputer, () => !IsBusy);

        Home = new HomeViewModel(this);
        Drivers = new DriversViewModel(this);
        Devices = new DevicesViewModel(this);
        History = new HistoryViewModel(this);
        Tools = new ToolsViewModel(this);
        SettingsPage = new SettingsViewModel(this);

        History.Refresh();
        _ = LoadMachineAsync();
    }

    // ------------------------------------------------------------------ pages

    public HomeViewModel Home { get; }
    public DriversViewModel Drivers { get; }
    public DevicesViewModel Devices { get; }
    public HistoryViewModel History { get; }
    public ToolsViewModel Tools { get; }
    public SettingsViewModel SettingsPage { get; }

    private int _pageIndex;
    /// <summary>Page affichée (index dans <see cref="PageKeys"/>).</summary>
    public int PageIndex { get => _pageIndex; set => Set(ref _pageIndex, Math.Clamp(value, 0, PageKeys.Length - 1)); }
    public RelayCommand NavigateCommand { get; }

    public void Navigate(string key)
    {
        var index = Array.IndexOf(PageKeys, key);
        if (index >= 0) PageIndex = index;
    }

    // ------------------------------------------------------------------ aide (F1)

    /// <summary>Guide de l'interface : une section par page.</summary>
    public const string HelpPage = "https://github.com/Spokator/SpokaPilote/blob/main/docs/INTERFACE.md";
    /// <summary>Ancres GitHub des sections du guide, dans l'ordre de <see cref="PageKeys"/>.</summary>
    private static readonly string[] HelpAnchors = { "accueil", "pilotes", "périphériques", "historique", "outils", "paramètres" };
    /// <summary>F1 : section du guide qui décrit la page affichée.</summary>
    public string HelpUrl => $"{HelpPage}#{Uri.EscapeDataString(HelpAnchors[PageIndex])}";
    public void OpenHelp() => OpenPath(HelpUrl);

    // ------------------------------------------------------------------ poste et analyse

    public Settings Settings { get; }
    public bool IsAdmin { get; }
    public bool IsNotAdmin => !IsAdmin;
    public ObservableCollection<string> RepositoryPaths { get; } = new();

    /// <summary>Nom affiché à la place du nom de l'ordinateur (mode capture « --alias »).</summary>
    public string? DisplayAlias { get; }
    public string DisplayComputerName => DisplayAlias ?? Machine?.ComputerName ?? Environment.MachineName;

    private SystemInfo? _machine;
    /// <summary>Identité du poste : lue au démarrage (WMI, sans rien modifier), puis remplacée par celle de l'analyse.</summary>
    public SystemInfo? Machine { get => _machine; private set { if (Set(ref _machine, value)) Home.Refresh(); } }

    private ScanResult? _lastScan;
    public ScanResult? LastScan
    {
        get => _lastScan;
        private set
        {
            Set(ref _lastScan, value);
            OnPropertyChanged(nameof(HasScan));
            if (value is not null) Machine = value.System;
            Home.Refresh();
        }
    }
    public bool HasScan => LastScan is not null;

    private bool _rebootPending;
    public bool RebootPending { get => _rebootPending; set { if (Set(ref _rebootPending, value)) Home.Refresh(); } }

    // Options de sécurité par défaut (Paramètres), reprises par chaque installation (Accueil et Pilotes).
    private bool _createRestorePoint;
    public bool CreateRestorePoint { get => _createRestorePoint; set => Set(ref _createRestorePoint, value); }
    private bool _backupDrivers;
    public bool BackupDrivers { get => _backupDrivers; set => Set(ref _backupDrivers, value); }

    public RelayCommand ScanCommand { get; }
    public RelayCommand RestartCommand { get; }

    // ------------------------------------------------------------------ type d'analyse (choisi avant d'analyser)

    private readonly bool _persistPreferences;
    private bool _deepScan;
    /// <summary>
    /// Analyse complète : le Microsoft Update Catalog est aussi interrogé pour chaque composant qui fonctionne avec un pilote
    /// de fabricant (jamais pour un pilote intégré à Windows), et seule une version plus récente du même fabricant est
    /// proposée. Choisie à l'Accueil avant l'analyse, mémorisée pour F5 et « Analyser à nouveau ».
    /// </summary>
    public bool DeepScan
    {
        get => _deepScan;
        set
        {
            if (!Set(ref _deepScan, value)) return;
            OnPropertyChanged(nameof(QuickScan));
            OnPropertyChanged(nameof(ScanKindLabel));
            if (_persistPreferences)
            {
                var prefs = UiPreferences.Load();
                prefs.DeepScan = value;
                prefs.Save();
            }
            Home.Refresh();
        }
    }
    /// <summary>Pendant de <see cref="DeepScan"/> pour le bouton radio « Analyse rapide ».</summary>
    public bool QuickScan { get => !DeepScan; set { if (value) DeepScan = false; } }
    /// <summary>« analyse rapide » / « analyse complète » (infobulles de F5 et « Analyser à nouveau »).</summary>
    public string ScanKindLabel => DeepScan ? Loc.T("analyse complète") : Loc.T("analyse rapide");

    /// <summary>Le catalogue Microsoft est-il activé (sinon l'analyse complète n'apporte rien) ?</summary>
    public bool CatalogEnabled => Settings.UseMicrosoftCatalog;

    /// <summary>Lance une analyse rapide (et la retient comme type d'analyse).</summary>
    public RelayCommand QuickScanCommand { get; }
    /// <summary>Lance une analyse complète (et la retient comme type d'analyse).</summary>
    public RelayCommand FullScanCommand { get; }

    private bool _lastScanWasDeep;
    /// <summary>Type de la dernière analyse terminée (affiché avec ses résultats).</summary>
    public bool LastScanWasDeep { get => _lastScanWasDeep; private set => Set(ref _lastScanWasDeep, value); }

    /// <summary>La dernière analyse a-t-elle réellement interrogé le catalogue Microsoft pour les pilotes déjà installés ?</summary>
    private bool LastScanCoveredInstalled => LastScan is { } s && LastScanWasDeep &&
        s.SourcesUsed.Contains("Microsoft Update Catalog", StringComparer.OrdinalIgnoreCase);

    /// <summary>Après une analyse rapide : proposer l'analyse complète (si le catalogue Microsoft est activé).</summary>
    public bool OfferFullScan => LastScan is not null && !LastScanCoveredInstalled && CatalogEnabled;
    /// <summary>Après une analyse complète : proposer de revenir à l'analyse rapide.</summary>
    public bool OfferQuickScan => LastScan is not null && LastScanCoveredInstalled;

    /// <summary>Ce que la dernière analyse a couvert, en une phrase (Accueil et Pilotes).</summary>
    public string ScanCoverageText
    {
        get
        {
            if (LastScan is not { } scan) return "";
            string text;
            if (LastScanCoveredInstalled)
                text = Loc.T("Analyse complète : pilotes manquants, mises à jour recommandées, et chaque pilote de fabricant déjà installé comparé au Microsoft Update Catalog.");
            else if (LastScanWasDeep)
                text = Loc.T("Analyse complète demandée, mais le Microsoft Update Catalog n'a pas été interrogé (désactivé dans les Paramètres ou par la politique de pilotes) : seuls les pilotes manquants et les mises à jour recommandées ont été cherchés.");
            else
                text = Loc.T("Analyse rapide : pilotes manquants et mises à jour recommandées (dépôt, constructeur du PC, NVIDIA, Windows Update). Les autres pilotes déjà installés n'ont pas été comparés au Microsoft Update Catalog.");
            var disabled = new List<string>();
            if (!Settings.UseWindowsUpdate) disabled.Add("Windows Update");
            if (!Settings.UseMicrosoftCatalog) disabled.Add("Microsoft Update Catalog");
            if (!Settings.UseOemCatalogs) disabled.Add(Loc.T("catalogues des constructeurs"));
            if (!Settings.UseGpuVendorSources) disabled.Add(Loc.T("pilotes graphiques des fabricants"));
            if (disabled.Count > 0) text += " " + Loc.F("Sources désactivées dans les Paramètres : {0}.", string.Join(", ", disabled));
            return text + " " + Loc.F("Durée : {0:0} s.", scan.Duration.TotalSeconds);
        }
    }

    /// <summary>Rafraîchit ce qui dépend du type d'analyse et des sources (après une analyse ou un enregistrement des paramètres).</summary>
    internal void RaiseScanCoverage()
    {
        OnPropertyChanged(nameof(CatalogEnabled));
        OnPropertyChanged(nameof(OfferFullScan));
        OnPropertyChanged(nameof(OfferQuickScan));
        OnPropertyChanged(nameof(ScanCoverageText));
    }

    private async Task LoadMachineAsync()
    {
        try
        {
            var info = await Task.Run(Core.Inventory.SystemInfoProvider.Collect);
            Machine ??= info;
        }
        catch (Exception ex)
        {
            Log.Debug($"Identité du poste non lue au démarrage : {ex.Message}");
        }
    }

    private async Task ScanAsync()
    {
        Home.ClearMessage();
        var deep = DeepScan;
        var ok = await RunBusyAsync(deep ? Loc.T("Analyse complète en cours...") : Loc.T("Analyse rapide en cours..."), async ct =>
        {
            var engine = new DriverScanEngine(Settings);
            var scan = await engine.ScanAsync(new ScanOptions { DeepScan = deep },
                new Progress<ScanProgress>(p =>
                {
                    Status = p.Message;
                    if (p.Percent is { } pct) { ProgressIndeterminate = false; Progress = pct; }
                    else ProgressIndeterminate = true;
                }), ct);

            // Analyse d'abord connue de toutes les pages (états vides, couverture), puis listes chargées.
            LastScanWasDeep = deep;
            LastScan = scan;
            Drivers.Load(scan);
            Devices.Load(scan);
            RaiseScanCoverage();
            Home.Refresh();
            Status = Loc.F("Analyse terminée en {0:0} s — {1}", scan.Duration.TotalSeconds, Home.Headline);
            await UploadToServerAsync(scan, null, ct);
        }, BusyKind.Scan);
        if (!ok)
        {
            Home.ShowMessage(LastFailure is null ? "info" : "error", LastFailure is null
                ? Loc.T("Analyse annulée. Rien n'a été modifié.")
                : Loc.F("L'analyse n'a pas abouti : {0}\nVérifiez la connexion Internet, puis relancez l'analyse (F5). Le détail est dans Outils › Journal technique.", LastFailure));
        }
    }

    /// <summary>Envoie le rapport à la console centrale si elle est configurée (jamais bloquant).</summary>
    internal async Task UploadToServerAsync(ScanResult scan, IReadOnlyList<InstallOutcome>? outcomes, CancellationToken ct)
    {
        if (!Core.Online.ServerClient.IsConfigured(Settings)) return;
        try
        {
            var client = new Core.Online.ServerClient(Settings);
            await client.UploadReportAsync(ScanReport.From(scan, outcomes), ct);
            Log.Info($"Rapport envoyé à la console centrale ({client.BaseUri.Authority}).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn($"Rapport non envoyé à la console centrale : {ex.Message}");
        }
    }

    private Task RestartComputer()
    {
        if (MessageBox.Show(Loc.T("Redémarrer le poste maintenant ?\n\nEnregistrez d'abord les documents ouverts."), "SpokaPilote",
                MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            return Task.CompletedTask;
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 5") { UseShellExecute = false, CreateNoWindow = true });
        }
        catch (Exception ex)
        {
            Status = Loc.F("Redémarrage impossible : {0}", ex.Message);
        }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ mise à jour de SpokaPilote

    public string AppVersionLabel => $"SpokaPilote {Core.Online.UpdateChecker.CurrentVersion.ToString(3)}";

    private Core.Online.UpdateInfo? _availableUpdate;
    public Core.Online.UpdateInfo? AvailableUpdate
    {
        get => _availableUpdate;
        private set
        {
            Set(ref _availableUpdate, value);
            OnPropertyChanged(nameof(HasUpdate));
            OnPropertyChanged(nameof(HasInstallerUpdate));
            OnPropertyChanged(nameof(HasPortableUpdate));
            OnPropertyChanged(nameof(UpdateLabel));
        }
    }
    public bool HasUpdate => AvailableUpdate is not null;
    /// <summary>Version installée : mise à jour par l'installeur (bandeau « Mettre à jour »).</summary>
    public bool HasInstallerUpdate => HasUpdate && !IsPortable && !IsStoreEdition;
    /// <summary>Mode portable : jamais d'installeur, téléchargement vérifié de l'archive portable sur la clé.</summary>
    public bool HasPortableUpdate => HasUpdate && IsPortable && !IsStoreEdition;

    /// <summary>
    /// Édition Microsoft Store (paquet MSIX) : mises à jour par le Store (jamais d'installeur GitHub), pas de tâche
    /// planifiée SYSTEM (maintenance, agent). Voir <see cref="AppDistribution"/>.
    /// </summary>
    public bool IsStoreEdition { get; } = AppDistribution.IsStorePackage;
    public bool IsNotStoreEdition => !IsStoreEdition;
    /// <summary>Ouvre la fiche de SpokaPilote dans l'application Microsoft Store.</summary>
    public RelayCommand OpenStoreCommand { get; }
    /// <summary>Guide de déploiement sur un parc (édition classique), proposé par l'édition Microsoft Store.</summary>
    public string FleetDeploymentGuide => AppDistribution.FleetDeploymentGuide;
    /// <summary>Édition, en une phrase (Paramètres › À propos).</summary>
    public string EditionText => AppDistribution.Channel switch
    {
        DistributionChannel.Store => Loc.T("Édition Microsoft Store : les mises à jour sont installées par le Microsoft Store."),
        DistributionChannel.Portable => Loc.T("Copie portable."),
        _ => Loc.T("Édition classique (installeur)."),
    };
    public string UpdateLabel => AvailableUpdate is null ? "" : Loc.F("SpokaPilote {0} est disponible.", AvailableUpdate.Version.ToString(3));
    public RelayCommand InstallUpdateCommand { get; }
    public RelayCommand DownloadPortableUpdateCommand { get; }
    public RelayCommand OpenReleasePageCommand { get; }

    /// <summary>Message de la dernière vérification (source configurée, limitation GitHub, version non installable...).</summary>
    public string LastUpdateCheckMessage { get; private set; } = "";
    /// <summary>Version plus récente annoncée, mais pas installable (aucune empreinte de confiance).</summary>
    public bool UpdateBlocked { get; private set; }

    /// <summary>
    /// Recherche une nouvelle version depuis la source configurée (UpdateSource) ; renvoie false si la vérification a
    /// échoué (hors ligne, limite GitHub...). <paramref name="automatic"/> (démarrage) : au plus une vérification par
    /// UpdateCheckIntervalHours, étalée au hasard, sinon le dernier résultat connu. Une version annoncée mais sans
    /// empreinte de confiance n'affiche pas le bandeau (rien ne serait installé) : son message reste disponible.
    /// </summary>
    public async Task<bool> CheckForUpdateAsync(bool automatic = false)
    {
        if (IsStoreEdition)
        {
            // Règles du Microsoft Store : aucune source interrogée, aucun bandeau ; le Store met l'application à jour.
            LastUpdateCheckMessage = Loc.T(AppDistribution.StoreUpdateMessage);
            UpdateBlocked = false;
            AvailableUpdate = null;
            return true;
        }
        try
        {
            var result = await Core.Online.UpdateChecker.CheckForUpdatesAsync(Core.Online.UpdateChecker.CurrentVersion, automatic);
            LastUpdateCheckMessage = result.Message;
            UpdateBlocked = result.Blocked;
            AvailableUpdate = result.Update is { TrustProblem: null } update ? update : null;
            if (result.Blocked) Log.Warn(result.Message);
            return result.Status is Core.Online.UpdateCheckStatus.UpToDate or Core.Online.UpdateCheckStatus.Available;
        }
        catch (Exception ex)
        {
            Log.Debug($"Vérification de mise à jour impossible : {ex.Message}");
            LastUpdateCheckMessage = ex.Message;
            return false;
        }
    }

    private async Task InstallUpdateAsync()
    {
        if (AvailableUpdate is null) return;
        await RunBusyAsync(Loc.F("Téléchargement de SpokaPilote {0}...", AvailableUpdate.Version.ToString(3)), async ct =>
        {
            var file = await Core.Online.UpdateChecker.DownloadAsync(AvailableUpdate,
                new Progress<double>(p => { ProgressIndeterminate = false; Progress = p; }), ct);
            Status = Loc.T("Installation de la mise à jour...");
            Core.Online.UpdateChecker.LaunchInstaller(AvailableUpdate, file, relaunch: true);
            Application.Current.Shutdown();
        });
    }

    private async Task DownloadPortableUpdateAsync()
    {
        if (AvailableUpdate is not { } update) return;
        await RunBusyAsync(Loc.F("Téléchargement de SpokaPilote {0} (archive portable)...", update.Version.ToString(3)), async ct =>
        {
            try
            {
                var file = await Core.Online.UpdateChecker.DownloadPortableAsync(update, AppPaths.Updates,
                    new Progress<double>(p => { ProgressIndeterminate = false; Progress = p; }), ct);
                Status = Loc.F("Archive vérifiée (SHA-256) : {0}. Fermez SpokaPilote puis extrayez-la à la racine de la clé, par-dessus l'ancienne version (Data et Depot sont conservés).", file);
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true });
            }
            catch (Core.Online.UpdateIntegrityException ex)
            {
                Status = ex.Message;
                OpenPath(update.ReleaseUrl);
            }
        });
    }

    // ------------------------------------------------------------------ mode portable

    /// <summary>Copie portable (clé USB) : fichier témoin SpokaPilote.portable à côté de l'exécutable.</summary>
    public bool IsPortable { get; } = AppPaths.IsPortable;
    public bool IsNotPortable => !IsPortable;
    public string PortableLabel => IsPortable ? Loc.F("Mode portable — données sur {0}", AppPaths.Root) : "";
    public string PortableDetails => !IsPortable ? "" :
        Loc.F("Données de ce poste : {0}", AppPaths.MachineRoot) + "\n" +
        (AppPaths.DefaultRepository is { } depot
            ? Loc.F("Dépôt de la clé (utilisé automatiquement) : {0}", depot)
            : Loc.T("Dépôt de la clé : absent"));

    // ------------------------------------------------------------------ paramètres partagés

    /// <summary>Configuration « parc » saisie dans l'assistant de premier lancement.</summary>
    public void ApplyFleetSetup(string repository, string serverUrl, string serverToken)
    {
        if (repository.Length > 0 && !RepositoryPaths.Contains(repository, StringComparer.OrdinalIgnoreCase))
            RepositoryPaths.Add(repository);
        if (serverUrl.Length > 0) Settings.ServerUrl = serverUrl;
        if (serverToken.Length > 0) Settings.ServerToken = serverToken;
        OnPropertyChanged(nameof(Settings));
        SaveSettings();
    }

    internal bool SaveSettings()
    {
        Settings.RepositoryPaths = RepositoryPaths.ToList();
        Settings.CreateRestorePoint = CreateRestorePoint;
        Settings.BackupDriversBeforeInstall = BackupDrivers;
        var ok = Settings.Save();
        RaiseScanCoverage();
        Status = ok
            ? Loc.F("Paramètres enregistrés ({0}).", AppPaths.SettingsFile)
            : IsAdmin
                ? Loc.F("Paramètres non enregistrés ({0}) : voir le journal.", AppPaths.SettingsFile)
                : Loc.F("Paramètres non enregistrés : {0} ne se modifie qu'en administrateur (il pilote les tâches planifiées du poste).", AppPaths.SettingsFile);
        return ok;
    }

    internal static string CliPath => Path.Combine(AppContext.BaseDirectory, "spokapilote.exe");

    // ------------------------------------------------------------------ droits administrateur

    public RelayCommand RelaunchAsAdminCommand { get; }

    /// <summary>Propose de relancer en administrateur ; « action » complète la phrase « … nécessite les droits administrateur ».</summary>
    internal void AskRelaunch(string action)
    {
        if (MessageBox.Show(Loc.F("{0} nécessite les droits administrateur.\n\nRelancer SpokaPilote en administrateur ?", action),
                "SpokaPilote", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
            RelaunchAsAdmin();
    }

    private void RelaunchAsAdmin()
    {
        try
        {
            Process.Start(ElevatedRelaunchStartInfo());
            Application.Current.Shutdown();
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // L'utilisateur a refusé l'élévation UAC.
        }
    }

    /// <summary>
    /// Relance élevée. Édition Microsoft Store : activation de l'application du paquet (shell:AppsFolder\famille!SpokaPilote,
    /// capacité allowElevation), ce qui garde l'identité du paquet ; sinon l'exécutable lui-même.
    /// </summary>
    internal static ProcessStartInfo ElevatedRelaunchStartInfo() =>
        AppDistribution.PackageFamilyName is { } family
            ? new ProcessStartInfo($@"shell:AppsFolder\{family}!SpokaPilote") { UseShellExecute = true, Verb = "runas" }
            : new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };

    // ------------------------------------------------------------------ configuration mise en quarantaine

    private IReadOnlyList<QuarantineEntry> _quarantine = ConfigQuarantine.Pending();
    /// <summary>settings.json ou jeton mis en quarantaine (fichier créé par un compte non administrateur) : bandeau de l'accueil et des paramètres.</summary>
    public string QuarantineNotice => string.Join(Environment.NewLine, _quarantine.Select(QuarantineText));
    public bool HasQuarantineNotice => _quarantine.Count > 0;

    /// <summary>
    /// Message du bandeau, traduit : mêmes informations que <see cref="QuarantineEntry.Notice"/> (texte de la ligne de
    /// commande, en français), mais renvoie au bouton « Vérifier et restaurer » au lieu de « spokapilote config restore ».
    /// </summary>
    internal static string QuarantineText(QuarantineEntry e)
    {
        var date = e.QuarantinedAt.ToString(Loc.IsEnglish ? "yyyy-MM-dd HH:mm" : "dd/MM/yyyy 'à' HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var why = e.Legacy
            ? e.TrustExtendingSettings.Count > 0
                ? Loc.F("par la version 4.0.1 (propriétaire d'origine inconnu ; réglages qui étendent la confiance : {0})", string.Join(", ", e.TrustExtendingSettings))
                : Loc.T("par la version 4.0.1 (propriétaire d'origine inconnu)")
            : Loc.F("(fichier créé par un compte non administrateur : {0})", e.Owner ?? e.OwnerSid ?? Loc.T("propriétaire illisible"));
        return e.Name.Equals(ConfigQuarantine.SettingsFileName, StringComparison.OrdinalIgnoreCase)
            ? Loc.F("Configuration ({0}) mise en quarantaine le {1} {2} : vérifiez-la avec « Vérifier et restaurer ».", e.Name, date, why)
            : Loc.F("Jeton de la console ({0}) mis en quarantaine le {1} {2} : vérifiez-le avec « Vérifier et restaurer ».", e.Name, date, why);
    }
    public RelayCommand RestoreQuarantineCommand { get; }

    /// <summary>Affiche la configuration mise en quarantaine (jeton masqué) et la restaure après confirmation (administrateur).</summary>
    private void RestoreQuarantine()
    {
        if (!IsAdmin)
        {
            AskRelaunch(Loc.T("La restauration de la configuration"));
            return;
        }
        QuarantineCandidate candidate;
        try
        {
            candidate = ConfigQuarantine.Prepare();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(Loc.F("Configuration non restaurable : {0}", ex.Message), "SpokaPilote", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var content = candidate.Display?.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) ?? Loc.T("Jeton de la console (masqué) : il remplacera le jeton enregistré.");
        var warning = candidate.TrustExtendingSettings.Count > 0
            ? "\n\n" + Loc.F("Attention : réglages qui étendent la confiance des tâches SYSTEM ({0}) : vérifiez qu'ils viennent bien de votre organisation.",
                string.Join(", ", candidate.TrustExtendingSettings))
            : "";
        if (MessageBox.Show(Loc.F("Restaurer ce fichier mis en quarantaine ?\n\n{0}\n\n{1}", candidate.FullPath, content) + warning, "SpokaPilote",
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        try
        {
            ConfigQuarantine.Restore(candidate);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            MessageBox.Show(Loc.F("Restauration impossible : {0}", ex.Message), "SpokaPilote", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        _quarantine = ConfigQuarantine.Pending();
        OnPropertyChanged(nameof(QuarantineNotice));
        OnPropertyChanged(nameof(HasQuarantineNotice));
        MessageBox.Show(Loc.T("Configuration restaurée. Redémarrez SpokaPilote pour l'appliquer."), "SpokaPilote", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    // ------------------------------------------------------------------ opération en cours

    private bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!Set(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            Home.Refresh();
        }
    }
    public bool IsIdle => !IsBusy;

    private BusyKind _busyKind;
    public BusyKind BusyKind { get => _busyKind; private set => Set(ref _busyKind, value); }

    private string _status = Loc.T("Prêt. Lancez une analyse pour inventorier ce poste.");
    public string Status { get => _status; internal set => Set(ref _status, value); }

    private double _progress;
    public double Progress { get => _progress; internal set => Set(ref _progress, value); }

    private bool _progressIndeterminate;
    public bool ProgressIndeterminate { get => _progressIndeterminate; internal set => Set(ref _progressIndeterminate, value); }

    /// <summary>Message d'erreur de la dernière opération (null : réussie ou annulée).</summary>
    public string? LastFailure { get; private set; }

    public ObservableCollection<string> LogLines { get; } = new();
    public RelayCommand CancelCommand { get; }
    public RelayCommand OpenUrlCommand { get; }

    /// <summary>Exécute une opération longue (une seule à la fois) ; renvoie false si elle a échoué ou a été annulée.</summary>
    internal async Task<bool> RunBusyAsync(string message, Func<CancellationToken, Task> work, BusyKind kind = BusyKind.Other)
    {
        _cts = new CancellationTokenSource();
        LastFailure = null;
        BusyKind = kind;
        IsBusy = true;
        Status = message;
        ProgressIndeterminate = true;
        try
        {
            await work(_cts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            Status = Loc.T("Opération annulée.");
            return false;
        }
        catch (Exception ex)
        {
            Log.Error("Erreur", ex);
            LastFailure = ex.Message;
            Status = Loc.F("Erreur : {0}", ex.Message);
            return false;
        }
        finally
        {
            BusyKind = BusyKind.None;
            IsBusy = false;
            ProgressIndeterminate = false;
            Progress = 0;
            _cts.Dispose();
            _cts = null;
        }
    }

    internal static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Log.Warn($"Ouverture impossible : {ex.Message}"); }
    }

    private static string Prefix(LogLevel level) => level switch
    {
        LogLevel.Error => "✗ ",
        LogLevel.Warning => "⚠ ",
        _ => "",
    };
}
