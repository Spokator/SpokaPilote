using System.Windows;
using System.Windows.Threading;
using SpokaPilote.Core.Infrastructure;

namespace SpokaPilote.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // Langue : « --lang en|fr » (captures), sinon préférence de l'utilisateur, sinon langue de Windows.
        var args = Environment.GetCommandLineArgs();
        var langIndex = Array.IndexOf(args, "--lang");
        var language = langIndex >= 0 && langIndex + 1 < args.Length ? args[langIndex + 1] : UiPreferences.Load().Language;
        Localization.Loc.Initialize(language);
        // Thème : celui de Windows ; « --theme dark|light » force l'un ou l'autre (captures d'écran).
        var themeIndex = Array.IndexOf(args, "--theme");
        if (themeIndex >= 0 && themeIndex + 1 < args.Length)
            ThemeMode = args[themeIndex + 1].ToLowerInvariant() switch { "dark" => ThemeMode.Dark, "light" => ThemeMode.Light, _ => ThemeMode.System };
        DispatcherUnhandledException += OnUnhandled;
        // Lancée en administrateur : dossier de données protégé avant tout usage (contrôle rapide en temps normal).
        DataProtection.OnStartup();
        Log.Debug($"Interface démarrée : {AppDistribution.Describe()}, {(DataProtection.IsElevated ? "élevée" : "sans élévation")} ({Environment.ProcessPath}).");
        base.OnStartup(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("Erreur inattendue de l'interface", e.Exception);
        if (Environment.GetCommandLineArgs().Contains("--screenshot"))
        {
            // Mode capture / contrôle automatique : pas de fenêtre bloquante, code d'erreur pour le script.
            e.Handled = true;
            Current.Shutdown(3);
            return;
        }
        MessageBox.Show($"Une erreur inattendue est survenue :\n\n{e.Exception.Message}\n\nLe détail est dans le journal.",
            "SpokaPilote", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
