using SpokaPilote.Core.Diagnostics;
using SpokaPilote.Core.Engine;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Sources;

namespace SpokaPilote.Cli;

/// <summary>
/// « spokapilote diagnostic [--out fichier.zip] [--anonymize] [--days 7] [--include-scan] » : archive de diagnostic à
/// transmettre (lecture seule ; jeton de la console jamais inclus).
/// </summary>
internal static partial class Program
{
    private static async Task<int> DiagnosticAsync(Args a, CancellationToken ct)
    {
        var anonymize = a.Flag("anonymize") || a.Flag("anonymiser");
        var days = 7;
        if (a.Value("days") is { } d && (!int.TryParse(d, out days) || days is < 1 or > 90))
        {
            WriteLine("--days : nombre de jours de journaux, de 1 à 90.", ConsoleColor.Red);
            return Usage("diagnostic");
        }
        var settings = LoadSettings(a);
        Banner();

        var now = DateTime.Now;
        var defaultName = DiagnosticExport.DefaultFileName(Environment.MachineName, anonymize, now);
        var output = a.Value("out") ?? Path.Combine(DiagnosticExport.DefaultFolder(AppPaths.Layout), defaultName);
        if (Directory.Exists(output) || output.EndsWith('\\') || output.EndsWith('/')) output = Path.Combine(output, defaultName);
        if (!output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) output += ".zip";

        string? scanJson = null;
        if (a.Flag("include-scan"))
        {
            WriteLine("› Analyse du poste pour le diagnostic (lecture seule : rien n'est installé)...", ConsoleColor.Gray);
            try
            {
                var engine = new DriverScanEngine(settings, policyLoader: CreatePolicyLoader(a, settings));
                var lastStage = "";
                var scan = await engine.ScanAsync(new ScanOptions { DeepScan = a.Flag("deep"), IncludeOptional = true }, new Progress<ScanProgress>(p =>
                {
                    if (p.Stage != lastStage || p.Percent is null) WriteLine($"  › {p.Message}", ConsoleColor.DarkGray);
                    lastStage = p.Stage;
                }), ct);
                scanJson = ReportWriter.ToJson(scan);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                WriteLine($"⚠ Analyse impossible ({ex.Message}) : le diagnostic est créé sans elle.", ConsoleColor.Yellow);
            }
        }

        var version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";
        var env = DiagnosticProbes.ForThisPc(settings, version);
        var result = await DiagnosticExport.CreateAsync(env, new DiagnosticOptions
        {
            Anonymize = anonymize,
            Days = days,
            ScanJson = scanJson,
            ScanLabel = scanJson is null ? null : "analyse lancée pour ce diagnostic (--include-scan)",
        }, output, new Progress<string>(m => WriteLine($"› {m}", ConsoleColor.Gray)), ct);

        WriteLine($"\n✓ {result.Summary}", ConsoleColor.Green);
        WriteLine($"  {result.ArchivePath}", ConsoleColor.White);
        if (result.Anonymized)
            WriteLine($"  {result.Pseudonyms.Values.Sum()} valeur(s) identifiante(s) remplacée(s) par des pseudonymes ; secrets retirés : {result.SecretsRemoved}.", ConsoleColor.Gray);
        else
            WriteLine("  Non anonymisé : nom du poste, comptes et adresses y figurent. Avant un envoi hors de l'organisation : --anonymize", ConsoleColor.Yellow);
        foreach (var note in result.Notes.Take(12)) WriteLine($"  · {note}", ConsoleColor.DarkGray);
        if (result.Notes.Count > 12) WriteLine($"  · … ({result.Notes.Count - 12} de plus dans README.txt)", ConsoleColor.DarkGray);
        if (!Elevation.IsAdministrator())
            WriteLine("  Console non administrateur : certaines informations manquent (voir README.txt) ; relancez en administrateur pour un diagnostic complet.", ConsoleColor.DarkGray);
        return ExitOk;
    }
}
