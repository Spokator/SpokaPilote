using System.IO.Compression;
using System.Text;
using SpokaPilote.Core.Diagnostics;
using SpokaPilote.Core.Infrastructure;

namespace SpokaPilote.Core.Tests;

/// <summary>Archive de diagnostic : contenu, secrets jamais exportés, limite de taille, sources absentes tolérées.</summary>
public sealed class DiagnosticArchiveTests : IDisposable
{
    private const string Token = "PLANTE-Zk3ePq9fQ2xY7wLmN4vB8cR1tU6sH0aJ5dG2kE9o";
    private const string QuarantinedToken = "QUARANTAINE-a1b2c3d4e5f6g7h8i9j0k1l2m3n4o5p6";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "SpokaPilote.Tests", "diag-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Write(string relative, string content, DateTime? modified = null)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        if (modified is { } m) File.SetLastWriteTime(path, m);
        return path;
    }

    /// <summary>Poste simulé : le jeton est planté dans CHAQUE source, ainsi que le nom du poste et l'utilisateur.</summary>
    private DiagnosticEnvironment PlantedEnvironment()
    {
        var root = Path.Combine(_dir, "Data");
        var machine = Path.Combine(root, "Postes", "PC-COMPTA_3f2a9c1b");
        Write(@"Data\settings.json", $$"""{ "serverUrl": "https://console.contoso.com", "serverToken": "{{Token}}", "repositoryPaths": [ "\\\\filer01\\pilotes" ] }""");
        Write(@"Data\Postes\PC-COMPTA_3f2a9c1b\Logs\spokapilote-20261129.log",
            $"2026-11-29 10:00:00 [INFO] Analyse de PC-COMPTA par bob — Authorization: Bearer {Token}\n2026-11-29 10:01:00 [WARN] jeton {Token} refusé\n");
        Write(@"Data\Postes\PC-COMPTA_3f2a9c1b\Logs\maintenance-20261128-120000.log", $"config set ServerToken {Token}\n");
        Write(@"Data\Postes\PC-COMPTA_3f2a9c1b\Logs\spokapilote-20250101.log", "très ancien", DateTime.Now.AddDays(-400));
        Write(@"User\Logs\spokapilote-20261129.log", $"utilisateur bob, jeton {Token}, quarantaine {QuarantinedToken}\n");
        Write(@"Data\Reports\PC-COMPTA-20261129-100000.json", $$"""{ "system": { "computerName": "PC-COMPTA", "serialNumber": "5CG1234XYZ" }, "note": "{{Token}}" }""");
        Write(@"Data\Postes\PC-COMPTA_3f2a9c1b\History\20261129-100500.json",
            $$"""{ "Id": "20261129-100500", "Timestamp": "2026-11-29T10:05:00", "ComputerName": "PC-COMPTA", "BackupFolder": "C:\\Users\\bob\\x", "Items": [ { "Title": "{{Token}}" } ] }""");
        Write(@"Data\Postes\PC-COMPTA_3f2a9c1b\policy-cache.json",
            $$"""{ "origin": "https://console.contoso.com/api/policy?token={{Token}}", "savedAt": "2026-11-29T09:00:00", "content": "{ \"name\": \"Parc {{Token}}\", \"rules\": [] }" }""");
        Write(@"Data\Postes\PC-COMPTA_3f2a9c1b\rollout-decisions.json",
            $$"""{ "origin": "https://console.contoso.com", "decisions": { "WindowsUpdate|INTEL|1.2.3.4": { "status": "held", "reason": "{{Token}}", "decidedAt": "2026-11-29T09:00:00" } } }""");
        Write(@"Data\quarantine.json", $$"""{ "version": 1, "entries": [ { "name": "settings.json", "owner": "PC-COMPTA\\bob {{Token}}" } ] }""");
        Write(@"Data\Quarantaine\20261128-100000\settings.json", $$"""{ "serverToken": "{{QuarantinedToken}}" }""");
        var setupApi = Write(@"Windows\setupapi.dev.log", $">>>  [Device Install (Hardware initiated) - USB\\VID_0781&PID_5581\\4C530001234567891234]\n     ndv: {Token}\n");

        var settings = new Settings { ServerUrl = "https://console.contoso.com", ServerToken = Token };
        var seeds = new AnonymizationSeeds();
        seeds.ComputerNames.Add("PC-COMPTA");
        seeds.UserNames.Add("bob");
        seeds.SerialNumbers.Add("5CG1234XYZ");
        seeds.Guids.Add("3f2a9c1b-1111-2222-3333-444455556666");
        seeds.Servers.Add("https://console.contoso.com");
        return new DiagnosticEnvironment
        {
            Product = "SpokaPilote",
            ProductVersion = "4.1.0",
            Layout = new AppLayout(DataLocationMode.Installed, root, machine, null, Path.Combine(root, "ui.json")),
            IsElevated = true,
            ComputerName = "PC-COMPTA",
            Settings = settings,
            LogFolders = [("poste", Path.Combine(machine, "Logs")), ("utilisateur", Path.Combine(_dir, "User", "Logs"))],
            ReportFolders = [Path.Combine(root, "Reports")],
            HistoryFolder = Path.Combine(machine, "History"),
            PolicyCaches = [("poste", Path.Combine(machine, "policy-cache.json"))],
            RolloutCaches = [("poste", Path.Combine(machine, "rollout-decisions.json"))],
            SettingsFile = Path.Combine(root, "settings.json"),
            TokenFile = Path.Combine(root, "server-token.dat"),
            QuarantineMarker = Path.Combine(root, "quarantine.json"),
            QuarantineFolder = Path.Combine(root, "Quarantaine"),
            SetupApiLog = setupApi,
            Seeds = seeds,
            Secrets = [Token],
            SystemSummary = _ => Task.FromResult($"Nom de l'ordinateur : PC-COMPTA\nN° de série : 5CG1234XYZ\nJeton : {Token}\n"),
            ScheduledTasks = _ => Task.FromResult($"Maintenance : spokapilote maintenance --output-dir \\\\filer01\\rapports {Token}\n"),
            ConsoleCheck = _ => Task.FromResult($"Console https://console.contoso.com : Bearer {Token}\n"),
            DriverPolicies = _ => Task.FromResult($"WUServer = http://wsus01.corp.local:8530 ; {Token}\n"),
            PnpUtil = (args, _) => Task.FromResult((0, $"pnputil {args}\nID d'instance : USB\\VID_0781&PID_5581\\4C530001234567891234\n{Token}\n")),
        };
    }

    private static Dictionary<string, string> ReadZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        return zip.Entries.ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open(), Encoding.UTF8);
            return reader.ReadToEnd();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Planted_token_never_reaches_the_archive_anonymized_or_not(bool anonymize)
    {
        var env = PlantedEnvironment();
        var output = Path.Combine(_dir, "out", "diag.zip");
        var result = await DiagnosticExport.CreateAsync(env, new DiagnosticOptions
        {
            Anonymize = anonymize, ScanJson = $$"""{ "fresh": "{{Token}}" }""", ScanLabel = $"analyse {Token}",
        }, output);

        var entries = ReadZip(output);
        Assert.Equal(result.Entries.Count + 2, entries.Count);
        foreach (var (name, content) in entries)
        {
            Assert.DoesNotContain(Token, content);
            Assert.DoesNotContain(Token[..20], content); // pas même un morceau
            Assert.DoesNotContain(QuarantinedToken, content);
            Assert.DoesNotContain(Token, name);
        }
        Assert.True(result.SecretsRemoved > 10);

        // Contenu attendu.
        foreach (var expected in new[]
                 {
                     "README.txt", "contenu.txt", "systeme.txt", "configuration/settings.json", "configuration/politique.txt",
                     "configuration/diffusion.txt", "configuration/quarantaine.txt", "configuration/taches-planifiees.txt",
                     "configuration/console.txt", "windows/strategies-pilotes.txt", "historique/interventions.json",
                     "rapports/dernier-rapport.json", "rapports/analyse-du-diagnostic.json", "windows/pnputil-pilotes.txt",
                     "windows/pnputil-peripheriques-en-erreur.txt", "journaux/poste/spokapilote-20261129.log",
                     "journaux/poste/maintenance-20261128-120000.log", "journaux/utilisateur/spokapilote-20261129.log",
                     "windows/setupapi.dev.log",
                 })
            Assert.True(entries.ContainsKey(expected), $"{expected} absent ({string.Join(", ", entries.Keys)})");
        Assert.DoesNotContain("journaux/poste/spokapilote-20250101.log", entries.Keys); // plus ancien que --days
        // Quarantaine : le nom du fichier, jamais son contenu.
        Assert.Contains(@"20261128-100000\settings.json", entries["configuration/quarantaine.txt"]);
        Assert.Contains("\"serverToken\": \"[SECRET-RETIRÉ]\"", entries["configuration/settings.json"]);
        Assert.Contains(anonymize ? "ANONYMISÉ" : "NON ANONYMISÉ", entries["README.txt"]);
        Assert.Contains("« config set ServerToken <jeton> »", entries["README.txt"]); // le README n'est pas abîmé par le retrait des secrets

        var all = string.Join("\n", entries.Values);
        if (anonymize)
        {
            foreach (var identifying in new[] { "PC-COMPTA", "bob", "5CG1234XYZ", "3f2a9c1b", "console.contoso", "filer01", "wsus01", "4C530001234567891234" })
                Assert.False(all.Contains(identifying, StringComparison.OrdinalIgnoreCase), $"« {identifying} » présent dans l'archive anonymisée");
            Assert.Contains("POSTE-1", entries["systeme.txt"]);
            Assert.Contains("POSTE-1", entries["rapports/dernier-rapport.json"]);
            Assert.True(result.Pseudonyms[PseudonymKind.Computer] >= 1);
        }
        else
        {
            Assert.Contains("PC-COMPTA", entries["systeme.txt"]);
            Assert.Contains("https://console.contoso.com", entries["configuration/settings.json"]); // ServerUrl gardé
        }
    }

    [Fact]
    public async Task Archive_stays_under_the_size_limit_and_keeps_the_newest_lines()
    {
        var logs = Path.Combine(_dir, "Logs");
        Directory.CreateDirectory(logs);
        var line = "2026-11-29 10:00:00 [INFO] " + new string('x', 90) + "\n";
        for (var i = 0; i < 3; i++)
        {
            var sb = new StringBuilder();
            for (var n = 0; n < 30_000; n++) sb.Append(line); // ~3,6 Mo par journal
            sb.Append($"DERNIERE-LIGNE-{i}\n");
            File.WriteAllText(Path.Combine(logs, $"spokapilote-2026112{i}.log"), sb.ToString());
            File.SetLastWriteTime(Path.Combine(logs, $"spokapilote-2026112{i}.log"), DateTime.Now.AddHours(-i));
        }
        var env = new DiagnosticEnvironment
        {
            Product = "SpokaPilote", ProductVersion = "4.1.0", ComputerName = "PC",
            Layout = new AppLayout(DataLocationMode.Override, _dir, _dir, null, Path.Combine(_dir, "ui.json")),
            SettingsFile = Path.Combine(_dir, "settings.json"),
            LogFolders = [("poste", logs)],
            PnpUtil = (_, _) => Task.FromResult((0, new string('p', 3_000_000))),
        };
        var options = new DiagnosticOptions { MaxArchiveBytes = 1024 * 1024, MaxFileBytes = 300 * 1024, MaxLogBytes = 500 * 1024 };
        var output = Path.Combine(_dir, "taille.zip");
        var result = await DiagnosticExport.CreateAsync(env, options, output);

        Assert.True(new FileInfo(output).Length <= options.MaxArchiveBytes);
        Assert.True(result.ContentBytes <= options.MaxArchiveBytes - DiagnosticArchive.Reserve);
        Assert.All(result.Entries, e => Assert.True(e.Bytes <= options.MaxFileBytes, $"{e.Path} : {e.Bytes}"));
        var entries = ReadZip(output);
        var newest = entries["journaux/poste/spokapilote-20261120.log"];
        Assert.StartsWith("[… début tronqué", newest);
        Assert.EndsWith("DERNIERE-LIGNE-0\n", newest); // les lignes les plus récentes sont gardées
        Assert.Contains("début tronqué", entries["windows/pnputil-pilotes.txt"]);
        // Au-delà du budget des journaux : signalé, pas d'erreur.
        Assert.Contains("limite de taille", entries["README.txt"]);
    }

    [Fact]
    public async Task Missing_or_failing_sources_never_prevent_the_export()
    {
        var env = new DiagnosticEnvironment
        {
            Product = "SpokaPilote", ProductVersion = "4.1.0", ComputerName = "PC",
            Layout = new AppLayout(DataLocationMode.Installed, Path.Combine(_dir, "absent"), Path.Combine(_dir, "absent"), null, "ui.json", Path.Combine(_dir, "absent-user")),
            IsElevated = false,
            SettingsFile = Path.Combine(_dir, "absent", "settings.json"),
            LogFolders = [("poste", Path.Combine(_dir, "absent", "Logs"))],
            ReportFolders = [Path.Combine(_dir, "absent", "Reports")],
            HistoryFolder = Path.Combine(_dir, "absent", "History"),
            QuarantineFolder = Path.Combine(_dir, "absent", "Quarantaine"),
            SetupApiLog = Path.Combine(_dir, "absent", "setupapi.dev.log"),
            SystemSummary = _ => throw new InvalidOperationException("WMI indisponible"),
            ConsoleCheck = _ => throw new TimeoutException("console muette"),
            PnpUtil = (_, _) => Task.FromResult((5, "Accès refusé.")),
        };
        var output = Path.Combine(_dir, "absent.zip");
        var result = await DiagnosticExport.CreateAsync(env, new DiagnosticOptions(), output);

        Assert.True(File.Exists(output));
        var readme = ReadZip(output)["README.txt"];
        Assert.Contains("WMI indisponible", readme);
        Assert.Contains("console muette", readme);
        Assert.Contains("Aucun rapport d'analyse", readme);
        Assert.Contains("pnputil /enum-drivers : code de sortie 5", readme);
        Assert.Contains("non élevée", readme);
        Assert.Contains("relancez depuis une console administrateur", readme);
        Assert.NotEmpty(result.Notes);
        Assert.False(Directory.Exists(Path.Combine(_dir, "absent"))); // lecture seule : rien n'est créé
    }

    [Fact]
    public void Truncation_cuts_at_a_line_start_and_respects_the_limit()
    {
        var text = string.Concat(Enumerable.Range(0, 5000).Select(i => $"ligne {i} é\n"));
        var cut = DiagnosticArchive.TruncateStart(text, 10_000);
        Assert.True(Encoding.UTF8.GetByteCount(cut) <= 10_000);
        Assert.StartsWith("[… début tronqué", cut);
        Assert.StartsWith("ligne ", cut.Split('\n')[1]);
        Assert.EndsWith("ligne 4999 é\n", cut);
        Assert.Same(text, DiagnosticArchive.TruncateStart(text, 1_000_000));
    }

    [Fact]
    public void Default_file_name_hides_the_computer_name_when_anonymized()
    {
        var now = new DateTime(2026, 11, 29, 14, 30, 0);
        Assert.Equal("SpokaPilote-diagnostic-PC-COMPTA-20261129-1430.zip", DiagnosticExport.DefaultFileName("pc-compta", false, now));
        Assert.Equal("SpokaPilote-diagnostic-anonyme-20261129-1430.zip", DiagnosticExport.DefaultFileName("pc-compta", true, now));
        var portable = new AppLayout(DataLocationMode.Portable, @"E:\SpokaPilote\Data", @"E:\SpokaPilote\Data\Postes\PC", @"E:\SpokaPilote", @"E:\SpokaPilote\Data\ui.json");
        Assert.Equal(@"E:\SpokaPilote\Diagnostics", DiagnosticExport.DefaultFolder(portable)); // sur la clé
    }

    [Fact]
    public void Text_decoding_handles_utf8_utf16_and_the_ansi_code_page()
    {
        Assert.Equal("Périphérique", TextDecoding.Decode(Encoding.UTF8.GetBytes("Périphérique")));
        Assert.Equal("Périphérique", TextDecoding.Decode([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes("Périphérique")]));
        Assert.Equal("Périphérique", TextDecoding.Decode(Encoding.Latin1.GetBytes("Périphérique"))); // pnputil redirigé (ANSI)
    }
}
