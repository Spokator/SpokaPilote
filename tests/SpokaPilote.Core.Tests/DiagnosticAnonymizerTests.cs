using System.Text.Json.Nodes;
using SpokaPilote.Core.Diagnostics;

namespace SpokaPilote.Core.Tests;

/// <summary>Anonymisation et retrait des secrets d'un diagnostic (« spokapilote diagnostic --anonymize »).</summary>
public sealed class DiagnosticAnonymizerTests
{
    private static AnonymizationSeeds Seeds()
    {
        var s = new AnonymizationSeeds();
        s.ComputerNames.Add("PC-COMPTA");
        s.UserNames.Add("bob");
        s.UserNames.Add("Robert Martin");
        s.UserNames.Add(@"CORP\alice");
        s.Domains.Add("corp.contoso.com");
        s.Domains.Add("CORP");
        s.SerialNumbers.Add("5CG1234XYZ");
        s.Guids.Add("3f2a9c1b-1111-2222-3333-444455556666");
        s.MacAddresses.Add("001A2B3C4D5E");
        s.IpAddresses.Add("10.20.30.40");
        s.IpAddresses.Add("fe80::1c2b:3a4d:5e6f:7a8b%12");
        s.Servers.Add("https://console.contoso.com:8443");
        return s;
    }

    private static readonly string[] Originals =
    [
        "PC-COMPTA", "bob", "Robert", "Martin", "alice", "contoso", "5CG1234XYZ", "3f2a9c1b", "001A2B3C4D5E", "00-1A-2B-3C-4D-5E",
        "10.20.30.40", "1c2b:3a4d", "console.contoso",
    ];

    private static void AssertNoOriginal(string text, params string[] extra)
    {
        foreach (var o in Originals.Concat(extra))
            Assert.False(text.Contains(o, StringComparison.OrdinalIgnoreCase), $"« {o} » encore présent dans :\n{text}");
    }

    [Fact]
    public void Known_values_get_stable_pseudonyms_across_files()
    {
        var a = new DiagnosticAnonymizer(Seeds());
        var log = "2026-11-29 10:00:00 [INFO] Analyse de PC-COMPTA par bob (Robert Martin), domaine corp.contoso.com\n" +
                  "N° de série 5CG1234XYZ, MachineGuid 3f2a9c1b-1111-2222-3333-444455556666, carte 00-1A-2B-3C-4D-5E\n" +
                  "Adresse 10.20.30.40, lien local fe80::1c2b:3a4d:5e6f:7a8b%12, console https://console.contoso.com:8443/api/report\n" +
                  @"Clé portable : E:\SpokaPilote\Data\Postes\PC-COMPTA_3f2a9c1b\Logs" + "\nSession CORP\\alice, Robert seul, MARTIN en capitales";
        var report = """{ "system": { "computerName": "pc-compta", "serialNumber": "5CG1234XYZ", "machineId": "3F2A9C1B-1111-2222-3333-444455556666" }, "user": "BOB" }""";

        a.Discover(log);
        a.DiscoverJson(report);
        var outLog = a.Apply(log);
        var outReport = a.ApplyJson(report);

        AssertNoOriginal(outLog);
        AssertNoOriginal(outReport);
        Assert.Contains("POSTE-1", outLog);
        Assert.Contains("POSTE-1", outReport); // même pseudonyme dans les deux fichiers, quelle que soit la casse
        Assert.Contains("NUMERO-SERIE-1", outReport);
        Assert.Contains("GUID-POSTE-1", outReport);
        Assert.Contains(@"POSTE-1_GUID-POSTE-1", outLog); // dossier du poste sur la clé
        Assert.Contains("https://SERVEUR-1:8443/api/report", outLog);
        Assert.Contains("DOMAINE-", outLog);
        Assert.Contains("MAC-1", outLog);
        Assert.Contains("IPV6-1%12", outLog);
        // Les mots du nom complet ont le même pseudonyme que le compte.
        var robert = System.Text.RegularExpressions.Regex.Matches(outLog, @"UTILISATEUR-\d+").Select(m => m.Value).Distinct().ToList();
        Assert.Equal(3, robert.Count); // bob, Robert Martin (et ses mots), alice
        Assert.Contains("Analyse de", outLog); // le texte ordinaire est intact
    }

    [Fact]
    public void Recognises_formats_that_are_not_known_in_advance()
    {
        var a = new DiagnosticAnonymizer(new AnonymizationSeeds());
        var text = string.Join("\n",
            "Contact : jean.dupont@exemple-client.fr",
            "Politique : https://srv-pilotes.corp.local:8443/api/policy et http://10.1.2.3:8530/ClientWebService",
            @"Dépôt : \\filer01\pilotes\Dell et \\192.168.5.20\depot",
            @"Fichier C:\Users\carole\AppData\Local\Temp\x.inf et C:\Users\Jean Dupont\Desktop\a.txt",
            "Propriétaire S-1-5-21-1111111111-2222222222-3333333333-1001",
            "Carte aa:bb:cc:dd:ee:ff, IPv6 2a01:cb00:1234:5600:abcd:ef01:2345:6789",
            "Passerelle 192.168.1.254, DNS 8.8.4.4, adresse publique 203.0.113.7",
            @"Clé USB USB\VID_0781&PID_5581\4C530001234567891234 ; disque USBSTOR\Disk&Ven_SanDisk&Prod_Ultra&Rev_1.00\4C530001234567891234&0",
            @"Bluetooth BTHENUM\{0000110b-0000-1000-8000-00805f9b34fb}_LOCALMFG&000f\7&2d3c8a1&0&A4C3F0123456_C00000000",
            "Hôte interne nas01.lan");
        var result = a.Apply(text);

        foreach (var original in new[]
                 {
                     "jean.dupont", "exemple-client", "srv-pilotes", "10.1.2.3", "filer01", "192.168.5.20", "carole", "Jean Dupont",
                     "1111111111", "aa:bb:cc", "2a01:cb00", "192.168.1.254", "8.8.4.4", "203.0.113.7", "4C530001234567891234",
                     "A4C3F0123456", "nas01",
                 })
            Assert.False(result.Contains(original, StringComparison.OrdinalIgnoreCase), $"« {original} » encore présent :\n{result}");

        Assert.Contains("COURRIEL-1", result);
        Assert.Contains("https://SERVEUR-", result);
        Assert.Contains(@"\\SERVEUR-", result);
        Assert.Contains(@"C:\Users\UTILISATEUR-", result);
        Assert.Contains(@"\AppData\Local\Temp\x.inf", result);
        Assert.Contains("S-1-5-21-ANONYME-1-1001", result); // le numéro du compte reste
        Assert.Contains(@"USB\VID_0781&PID_5581\SERIE-USB-1", result);
        Assert.Contains(@"\SERIE-USB-1&0", result); // même numéro de série, même pseudonyme
        Assert.Contains("&0&MAC-", result);
    }

    [Fact]
    public void Keeps_what_the_diagnosis_needs()
    {
        var a = new DiagnosticAnonymizer(Seeds());
        var text = string.Join("\n",
            "Téléchargement https://download.windowsupdate.com/c/msdownload/update/driver/drvs/2024/x.cab",
            "Catalogue https://downloads.dell.com/catalog/CatalogPC.cab et https://www.catalog.update.microsoft.com/Search.aspx?q=PCI",
            @"PCI\VEN_8086&DEV_51F0&SUBSYS_00748086&REV_01 — USB\VID_046D&PID_C52B\5&2e786fd2&0&4",
            "Intel(R) Wi-Fi 6 AX201 22.200.0.6 ; Realtek version 10.1.1.38 ; DriverVer=06/21/2006,10.0.1.5",
            "Version du pilote :            06/21/2006 10.0.26100.1 ; 0.0.0.0 ; 127.0.0.1 ; 255.255.255.0",
            @"C:\Windows\INF\oem42.inf ; C:\Users\Public\Documents ; C:\Users\Default",
            "Dell Inc. Latitude 7420 — BIOS 1.31.0 — Windows 11 Pro 24H2 build 26100.2605",
            "Heure 12:30:45, classe {4d36e972-e325-11ce-bfc1-08002be10318}");
        var result = a.Apply(text);
        Assert.Equal(text, result);
    }

    [Fact]
    public void Json_version_values_are_not_taken_for_addresses()
    {
        var a = new DiagnosticAnonymizer(Seeds());
        var json = """{ "candidates": [ { "title": "Realtek PCIe GbE", "version": "10.1.1.38", "currentVersion": "10.1.1.30", "address": "10.9.8.7" } ], "instanceId": "USB\\VID_0781\u0026PID_5581\\SERIAL12345" }""";
        var result = JsonNode.Parse(a.ApplyJson(json))!;
        Assert.Equal("10.1.1.38", result["candidates"]![0]!["version"]!.GetValue<string>());
        Assert.Equal("10.1.1.30", result["candidates"]![0]!["currentVersion"]!.GetValue<string>());
        Assert.Equal("IP-2", result["candidates"]![0]!["address"]!.GetValue<string>()); // IP-1 = adresse connue du poste
        Assert.Equal(@"USB\VID_0781&PID_5581\SERIE-USB-1", result["instanceId"]!.GetValue<string>());
    }

    [Fact]
    public void A_value_found_once_is_replaced_everywhere_even_out_of_context()
    {
        var a = new DiagnosticAnonymizer(new AnonymizationSeeds());
        var first = "Console injoignable à l'adresse 203.0.113.7";
        var second = "203.0.113.7 a répondu"; // adresse publique sans contexte : seule, elle serait gardée
        a.Discover(first);
        a.Discover(second);
        Assert.Equal("IP-1 a répondu", a.Apply(second));
        Assert.Equal("Console injoignable à l'adresse IP-1", a.Apply(first));
    }

    [Fact]
    public void Applying_twice_changes_nothing_more()
    {
        var a = new DiagnosticAnonymizer(Seeds());
        var once = a.Apply(@"PC-COMPTA \\filer01\x https://srv.corp.local jean@exemple.fr 10.0.0.5 C:\Users\zoe\x");
        Assert.Equal(once, a.Apply(once));
    }

    [Fact]
    public void Account_full_name_and_profile_folder_of_one_person_share_a_pseudonym()
    {
        // Compte Microsoft : compte « Pierre », dossier de profil tronqué « pierr », nom complet.
        var seeds = new AnonymizationSeeds();
        seeds.UserAliasGroups.Add(["Pierre", @"PC-PIERRE\Pierre", "pierr", "Pierre Durand"]);
        seeds.UserAliasGroups.Add(["compta", "compta"]);
        seeds.ComputerNames.Add("PC-PIERRE");
        var a = new DiagnosticAnonymizer(seeds);
        var result = a.Apply(@"Session PC-PIERRE\Pierre, profil C:\Users\pierr\AppData, Durand ; C:\Users\compta\Desktop");
        Assert.Equal(@"Session POSTE-1\UTILISATEUR-1, profil C:\Users\UTILISATEUR-1\AppData, UTILISATEUR-1 ; C:\Users\UTILISATEUR-2\Desktop", result);
    }

    [Fact]
    public void Short_or_generic_names_are_never_replaced_everywhere()
    {
        var seeds = new AnonymizationSeeds();
        seeds.UserNames.Add("Administrateur");
        seeds.UserNames.Add("jo");
        seeds.Domains.Add("WORKGROUP");
        var a = new DiagnosticAnonymizer(seeds);
        var text = "Administrateur du groupe WORKGROUP : jo est un mot ; C:\\Users\\jo\\Desktop";
        var result = a.Apply(text);
        Assert.StartsWith("Administrateur du groupe WORKGROUP : jo est un mot ; ", result);
        Assert.EndsWith(@"C:\Users\UTILISATEUR-1\Desktop", result); // dans un chemin de profil, même un nom court
    }

    // ------------------------------------------------------------------ secrets

    [Fact]
    public void Secrets_are_removed_in_every_known_form()
    {
        const string token = "Zk3-ePq_9fQ2xY7wLmN4vB8cR1tU6sH0aJ5dG2kE9oI";
        var r = new SecretRedactor([token]);
        var text = string.Join("\n",
            $"jeton {token} en clair",
            $"""{"{"} "serverToken": "{token}", "ServerToken": "autre-jeton-inconnu", "password": "p@ss", "tokenFile": "C:\\x" {"}"}""",
            "Authorization: Bearer abcdefghijklmnopqrstuvwxyz0123",
            "SPOKAPILOTE_AGENT_TOKEN=inconnu-1234567890 SPOKAPILOTE_ADMIN_TOKEN: inconnu-0987654321",
            "spokapilote config set ServerToken inconnu-abcdefgh ; spokapilote config set ServerToken -",
            "https://console.local/api?token=inconnu-tok&x=1 https://admin:motdepasse@srv.local/depot",
            $"échappé {Uri.EscapeDataString(token)}",
            "password=hunter22 ; jeton refusé ou absent",
            "Aucun jeton configuré : spokapilote config set ServerToken <jeton>.");
        var result = r.Apply(text);

        foreach (var secret in new[] { token, "autre-jeton-inconnu", "p@ss", "abcdefghijklmnopqrstuvwxyz0123", "inconnu-1234567890", "inconnu-0987654321",
                                       "inconnu-abcdefgh", "inconnu-tok", "motdepasse", "hunter22" })
            Assert.DoesNotContain(secret, result);
        Assert.Contains("config set ServerToken -", result); // « - » : lecture sur l'entrée standard, rien à retirer
        Assert.Contains(@"""tokenFile"": ""C:\\x""", result); // un chemin n'est pas un secret
        Assert.Contains("jeton refusé ou absent", result);
        Assert.Contains("config set ServerToken <jeton>.", result); // message d'aide : rien à retirer
        Assert.True(r.Redactions >= 10);
    }
}
