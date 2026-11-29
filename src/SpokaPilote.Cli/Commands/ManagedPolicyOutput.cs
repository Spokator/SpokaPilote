using SpokaPilote.Core.Engine;
using SpokaPilote.Core.Inventory;

namespace SpokaPilote.Cli;

/// <summary>
/// Affichage de la gestion des pilotes par l'entreprise (Intune, WSUS, stratégies de groupe, restrictions d'installation),
/// commun à « scan », « install » et « health ». Voir docs/POLITIQUE.md, « Cohabitation avec Intune, WSUS et les stratégies de groupe ».
/// </summary>
internal static partial class Program
{
    private static void PrintManagedPolicy(ManagedDriverPolicy? managed, bool detailed = false)
    {
        if (managed is null) return;
        if (!managed.IsManaged)
        {
            if (detailed || managed.Managers.Count > 0)
                WriteLine($"Gestion   : {managed.Summary}", ConsoleColor.Gray);
            return;
        }
        WriteLine($"Gestion   : {ReportWriter.ManagedLabel(managed)}", ConsoleColor.Cyan);
        WriteLine($"  {managed.Summary}", managed.Respect ? ConsoleColor.Cyan : ConsoleColor.Yellow);
        if (detailed)
        {
            if (managed.Managers.Count > 0) WriteLine($"  Outils détectés : {string.Join(", ", managed.Managers)}", ConsoleColor.Gray);
            if (managed.WsusConfigured)
                WriteLine($"  WSUS : {managed.WsusServer} — pilotes {(managed.DriversRoutedToWsus ? "par WSUS" : "par Windows Update")} ({managed.DriverUpdateSourceOrigin})", ConsoleColor.Gray);
            if (managed.DeviceInstallRestrictions is { IsActive: true } r)
                WriteLine($"  Restrictions d'installation : {r.Describe()}", ConsoleColor.Gray);
        }
        if (managed.RestrictedDevices > 0)
            WriteLine($"  {managed.RestrictedDevices} périphérique(s) en erreur refusé(s) par les restrictions d'installation (état voulu par l'entreprise).", ConsoleColor.Gray);
        foreach (var m in managed.Messages) WriteLine($"  ℹ {m}", ConsoleColor.DarkGray);
    }
}
