using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using SpokaPilote.Core.Firmware;
using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Models;
using SpokaPilote.Core.Online;
using SpokaPilote.Core.Sources;
using SpokaPilote.Core.Sources.Oem;

namespace SpokaPilote.Core.Tests;

/// <summary>
/// Catalogues Dell par modèle (CatalogIndexPC.cab → catalogue du systemID), à partir d'extraits RÉELS réduits
/// (Fixtures\dell : index du 26/11/2026 et catalogue du Latitude 7440, systemID 0C0C) : choix de l'entrée de l'index,
/// empreinte et signature exigées, repli sur CatalogPC.cab, état du BIOS, relais par la console.
/// </summary>
public sealed class DellModelCatalogTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
    private static string IndexXml => File.ReadAllText(Fixture(@"dell\catalogindexpc-trimmed.xml"));
    private static string ModelXml => File.ReadAllText(Fixture(@"dell\Latitude_0C0C-trimmed.xml"));
    private const string RealSha256 = "9c31e94c79002c5708d1a41bc0885b81ebf56aba96e9410176043b05a13f16c5";
    private const string ModelUrl = "https://downloads.dell.com/FOLDER15282271M/1/Latitude_0C0C.cab";

    private static List<DellModelCatalog> ReadIndex(string xml) => DellCatalogIndex.Read(new MemoryStream(Encoding.UTF8.GetBytes(xml))).ToList();

    // ------------------------------------------------------------------ index

    [Fact]
    public void Index_gives_each_model_its_catalog_path_version_and_SHA256()
    {
        var entries = ReadIndex(IndexXml);
        Assert.Equal(4, entries.Count); // InventoryComponent ignoré
        var e = DellCatalogIndex.Find(entries, " 0c0c ");
        Assert.NotNull(e);
        Assert.Equal("0C0C", e.SystemId);
        Assert.Equal("2026.11.25", e.Version);
        Assert.Equal("FOLDER15282271M/1/Latitude_0C0C.cab", e.Path);
        Assert.Equal(new Uri(ModelUrl), e.Url);
        Assert.Equal(RealSha256.ToUpperInvariant(), e.Sha256);
        Assert.Equal(399187, e.Size);
        Assert.True(e.IsLatest);
        Assert.Contains("Latitude 7440", e.Name);
        Assert.Equal("Latitude_0C85.cab", Path.GetFileName(DellCatalogIndex.Find(entries, "0C85")!.Path)); // ARM64 (Snapdragon)
        Assert.Null(DellCatalogIndex.Find(entries, "0A6B"));
    }

    [Fact]
    public void Model_listed_in_several_groups_takes_the_newest_catalog_version()
    {
        var xml = IndexXml.Replace("</ManifestIndex>",
            Group("0c0c", "FOLDER1/1/Latitude_0C0C_old.cab", "2025.12.01", latest: true) +
            Group("0C0C", "FOLDER2/1/Latitude_0C0C_new.cab", "2026.12.02", latest: false, brand: "Latitude Rugged") +
            Group("0C0C", "FOLDER3/1/Latitude_0C0C_same.cab", "2026.12.02", latest: true) +
            "</ManifestIndex>");
        var entries = ReadIndex(xml);
        // Même version : celle que son groupe désigne comme « latest » l'emporte.
        Assert.Equal("FOLDER3/1/Latitude_0C0C_same.cab", DellCatalogIndex.Find(entries, "0C0C")!.Path);
        Assert.Equal("FOLDER3/1/Latitude_0C0C_same.cab", DellCatalogIndex.LatestByModel(entries)["0c0c"].Path);
        Assert.Equal("FOLDER15282271M/1/Latitude_0C0C.cab", DellCatalogIndex.Find(ReadIndex(IndexXml), "0C0C")!.Path);
    }

    [Theory]
    [InlineData("../catalog/Latitude_0C0C.cab")]
    [InlineData("/FOLDER1/../../x.cab")]
    [InlineData("https://evil.example/Latitude_0C0C.cab")]
    [InlineData("//evil.example/Latitude_0C0C.cab")]
    [InlineData("FOLDER1/1/Latitude_0C0C.exe")]
    [InlineData("FOLDER1/1/Latitude 0C0C.cab")]
    [InlineData("FOLDER1\\1\\Latitude_0C0C.cab")]
    [InlineData("FOLDER1/1/x.cab?y=.cab")]
    public void Index_entry_pointing_elsewhere_than_a_relative_cab_is_ignored(string path)
    {
        var xml = IndexXml.Replace("</ManifestIndex>", Group("0D0D", path, "2026.11.25", latest: true) + "</ManifestIndex>");
        Assert.Null(DellCatalogIndex.Find(ReadIndex(xml), "0D0D"));
    }

    [Fact]
    public void Index_entry_without_SHA256_is_ignored()
    {
        var xml = IndexXml.Replace("</ManifestIndex>", Group("0D0D", "FOLDER1/1/Latitude_0D0D.cab", "2026.11.25", latest: true, sha256: "") + "</ManifestIndex>");
        Assert.Null(DellCatalogIndex.Find(ReadIndex(xml), "0D0D"));
        Assert.Throws<InvalidDataException>(() => ReadIndex("<Manifest/>"));
    }

    private static string Group(string systemId, string path, string version, bool latest, string brand = "Latitude", string? sha256 = null)
    {
        var id = Guid.NewGuid().ToString();
        sha256 ??= Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return $"""
            <GroupManifest type="MTPDK" id="{Guid.NewGuid()}" latest="{(latest ? id : Guid.NewGuid().ToString())}" eol="false">
              <SupportedSystems><Brand key="28" prefix="LAT"><Display lang="en"><![CDATA[{brand}]]></Display>
                <Model systemID="{systemId}" systemIDType="BIOS"><Display lang="en"><![CDATA[7440]]></Display></Model></Brand></SupportedSystems>
              <ManifestInformation id="{id}" version="{version}" path="{System.Security.SecurityElement.Escape(path)}" size="1000" creationDateTime="2026-11-25T04:50:00-06:00">
                <Cryptography><Hash algorithm="SHA256">{sha256}</Hash></Cryptography>
              </ManifestInformation>
            </GroupManifest>
            """;
    }

    // ------------------------------------------------------------------ catalogue du modèle

    private static ScanContext Context(string sku = "0C0C", string? bios = "1.30.0", bool firmware = false, params DeviceInfo[] devices) => new()
    {
        System = new SystemInfo
        {
            Manufacturer = "Dell Inc.",
            Model = "Latitude 7440",
            SystemSku = sku,
            BiosVersion = bios,
            OsVersion = new Version(10, 0, 26100),
            OsDisplayVersion = "24H2",
            Architecture = "amd64",
        },
        Devices = devices,
        Settings = new Settings { IncludeBiosAndFirmware = firmware },
        Options = new ScanOptions(),
    };

    private static DeviceInfo RealtekAudio(string version) => new()
    {
        InstanceId = @"USB\VID_0BDA&PID_4014&MI_00\6&1234&0&0000",
        Name = "Realtek USB Audio",
        HardwareIds = [@"USB\VID_0BDA&PID_4014&REV_0001&MI_00", @"USB\VID_0BDA&PID_4014&MI_00"],
        DriverVersion = version,
    };

    private static DeviceInfo Wwan(string version) => new()
    {
        InstanceId = @"PCI\VEN_14C3&DEV_4D75&SUBSYS_59311028&REV_01\4&1&0&00E8",
        Name = "DW5931e",
        HardwareIds = [@"PCI\VEN_14C3&DEV_4D75&SUBSYS_59311028&REV_01", @"PCI\VEN_14C3&DEV_4D75&SUBSYS_59311028", @"PCI\VEN_14C3&DEV_4D75"],
        DriverVersion = version,
    };

    private static string ModelFile(string xml)
    {
        var path = Path.Combine(AppPaths.Cache, $"test-dell-{Guid.NewGuid():N}.xml");
        File.WriteAllText(path, xml.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\""), Encoding.Unicode); // comme chez Dell (UTF-16)
        return path;
    }

    [Fact]
    public void Model_catalog_gives_the_BIOS_status_and_SHA256_of_its_packages()
    {
        var context = Context(bios: "1.30.0", firmware: true);
        var results = DellSource.Parse(ModelFile(ModelXml), context);
        Assert.Equal(2, context.BiosEntries.Count);
        Assert.NotNull(context.Bios);
        Assert.Equal(BiosState.Outdated, context.Bios.State);
        Assert.Equal("1.36.0", context.Bios.LatestVersion);
        Assert.Equal(VendorImportance.Critical, context.Bios.Importance); // « Urgent »
        var bios = Assert.Single(results, c => c.Kind == CandidateKind.Firmware && c.Title.Contains("BIOS"));
        Assert.Equal("https://downloads.dell.com/FOLDER15125653M/1/Latitude_7X40_1.36.0.exe", bios.DownloadUrl);
        Assert.Equal("68edea6d79d2ae84b17867385ee5d8b27af8aa4d498f928447446da788729045", bios.Sha256);
        Assert.Equal("51ccb1baf97180c87b52f46f174bafd0", bios.Md5);
        Assert.DoesNotContain(results, c => c.Title.Contains("Command | Update")); // application (APAC) ignorée
        Assert.DoesNotContain(results, c => c.Title.Contains("Dock")); // firmware sans identifiant matériel : non proposé

        // BIOS à jour : état publié, candidat retiré ; sans --include-firmware, l'état est publié quand même.
        var upToDate = Context(bios: "1.36.0", firmware: true);
        Assert.DoesNotContain(DellSource.Parse(ModelFile(ModelXml), upToDate), c => c.Title.Contains("BIOS"));
        Assert.Equal(BiosState.UpToDate, upToDate.Bios!.State);
        var noFirmware = Context(bios: "1.30.0");
        Assert.DoesNotContain(DellSource.Parse(ModelFile(ModelXml), noFirmware), c => c.Kind == CandidateKind.Firmware);
        Assert.Equal(BiosState.Outdated, noFirmware.Bios!.State);
    }

    [Fact]
    public void Model_catalog_matches_DCH_devices_with_the_INF_version_of_each_device()
    {
        // Realtek USB Audio : identifiant <Generic> USB, version d'INF 6.3.9600.2330 annoncée pour le périphérique.
        var older = DellSource.Parse(ModelFile(ModelXml), Context(devices: RealtekAudio("6.3.9600.2100")));
        var audio = Assert.Single(older, c => c.Title.Contains("Realtek"));
        Assert.Equal(CandidateKind.Update, audio.Kind);
        Assert.Contains(@"USB\VID_0BDA&PID_4014&MI_00\6&1234&0&0000", audio.TargetDeviceIds);
        Assert.Matches("^[0-9a-fA-F]{64}$", audio.Sha256!);
        Assert.DoesNotContain(DellSource.Parse(ModelFile(ModelXml), Context(devices: RealtekAudio("6.3.9600.2330"))), c => c.Title.Contains("Realtek"));

        // Modem DW5931e : PCIInfo de <SupportedDCHDevices>, version d'INF 0.6.200.193 (et non la version du paquet 6.0.3.30).
        Assert.Contains(DellSource.Parse(ModelFile(ModelXml), Context(devices: Wwan("0.6.100.1"))), c => c.Title.Contains("5931e"));
        Assert.DoesNotContain(DellSource.Parse(ModelFile(ModelXml), Context(devices: Wwan("0.6.200.193"))), c => c.Title.Contains("5931e"));

        // Matériel absent : rien.
        Assert.DoesNotContain(DellSource.Parse(ModelFile(ModelXml), Context()), c => c.Kind != CandidateKind.Firmware);
    }

    // ------------------------------------------------------------------ téléchargement, vérifications, repli

    /// <summary>.cab MSZIP construit par makecab.exe (outil Windows, comme les catalogues Dell).</summary>
    internal static string MakeCab(string content, string innerName, Encoding? encoding = null)
    {
        var dir = Path.Combine(AppPaths.Cache, "test-cab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var source = Path.Combine(dir, innerName);
        File.WriteAllText(source, content, encoding ?? Encoding.Unicode);
        var cab = Path.Combine(dir, Path.ChangeExtension(innerName, ".cab"));
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "makecab.exe"), $"\"{source}\" \"{cab}\"")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
        return cab;
    }

    /// <summary>Environnement d'un test : identifiant système propre au test (caches distincts), cabs, source simulée.</summary>
    private sealed class Setup
    {
        public string Sku { get; } = "E" + Guid.NewGuid().ToString("N")[..7].ToUpperInvariant();
        public string IndexCab { get; }
        public string ModelCab { get; }
        public string LegacyCab { get; }
        public byte[] ModelBytes { get; }
        public HashSet<string> Unsigned { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Cached { get; } = new();
        public Stub Origin { get; }
        public Func<HttpRequestMessage, HttpResponseMessage>? Serve { get; set; }

        public Setup(string? legacyXml = null, bool modelInIndex = true, string? indexSha = null)
        {
            var model = ModelXml.Replace("0C0C", Sku).Replace("encoding=\"utf-8\"", "encoding=\"utf-16\"");
            ModelCab = MakeCab(model, $"Latitude_{Sku}.xml");
            ModelBytes = File.ReadAllBytes(ModelCab);
            var index = IndexXml.Replace(RealSha256, indexSha ?? Convert.ToHexString(SHA256.HashData(ModelBytes)));
            if (modelInIndex) index = index.Replace("\"0C0C\"", $"\"{Sku}\"");
            IndexCab = MakeCab(index.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\""), "CatalogIndexPC.xml");
            LegacyCab = MakeCab((legacyXml ?? File.ReadAllText(Fixture("dell-catalog-bios.xml"))).Replace("0A6B", Sku), "CatalogPC.xml", Encoding.UTF8);
            Origin = new Stub(req => Serve?.Invoke(req) ?? (req.RequestUri!.AbsoluteUri == ModelUrl
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(ModelBytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound)));
        }

        public DellModelCatalogs Catalogs(ConsoleCache? console = null)
        {
            var unique = Guid.NewGuid().ToString("N")[..8];
            return new DellModelCatalogs
            {
                GetCachedFile = (url, name, _, _) =>
                {
                    Cached.Add(url);
                    return Task.FromResult(url switch
                    {
                        DellCatalogIndex.Url => IndexCab,
                        DellCatalogIndex.LegacyCatalogUrl => LegacyCab,
                        _ => throw new HttpRequestException("404", null, HttpStatusCode.NotFound),
                    });
                },
                CheckSignature = (path, _) => Unsigned.Contains(Path.GetFileName(path)) ? "non signé ou altéré (test)" : null,
                CreateDownloader = s => new Downloader(new TrustPolicy(s), console, new HttpClient(Origin)),
                Extract = (cab, name, ct) => Archive.ExtractSingleFileCabAsync(cab, $"{name}-{unique}", ct),
            };
        }

        public ScanContext Context(string? bios = "1.30.0", bool firmware = true) => DellModelCatalogTests.Context(Sku, bios, firmware, RealtekAudio("6.3.9600.2100"));
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Requests) Requests.Add(request);
            return Task.FromResult(respond(request));
        }
    }

    [Fact]
    public async Task Dell_source_reads_the_model_catalog_designated_by_the_signed_index_and_caches_it()
    {
        var setup = new Setup();
        var source = new DellSource(setup.Catalogs());
        var context = setup.Context();
        var results = await source.FindAsync(context, default);

        Assert.Equal(BiosState.Outdated, context.Bios!.State);
        Assert.Equal("1.36.0", context.Bios.LatestVersion);
        Assert.Contains(results, c => c.Title.Contains("Realtek"));
        Assert.Contains(results, c => c.Title.Contains("System BIOS"));
        Assert.DoesNotContain(DellCatalogIndex.LegacyCatalogUrl, setup.Cached); // pas de repli
        Assert.Empty(context.Warnings);
        Assert.Equal(ModelUrl, Assert.Single(setup.Origin.Requests).RequestUri!.AbsoluteUri);

        // Catalogue du modèle gardé par systemID et version (immuable) : pas de nouveau téléchargement.
        var cached = DellModelCatalogs.CachePath(new DellModelCatalog(setup.Sku, "2026.11.25", "x.cab", null, "", null, null, null, null, true));
        Assert.Equal(setup.ModelBytes, await File.ReadAllBytesAsync(cached));
        var again = setup.Context();
        await new DellSource(setup.Catalogs()).FindAsync(again, default);
        Assert.Single(setup.Origin.Requests);
        Assert.Equal(BiosState.Outdated, again.Bios!.State);

        // Copie en cache altérée : écartée (empreinte de l'index), catalogue retéléchargé.
        await File.WriteAllBytesAsync(cached, Encoding.UTF8.GetBytes("altéré"));
        await new DellSource(setup.Catalogs()).FindAsync(setup.Context(), default);
        Assert.Equal(2, setup.Origin.Requests.Count);
        Assert.Equal(setup.ModelBytes, await File.ReadAllBytesAsync(cached));
    }

    [Fact]
    public async Task Model_catalog_with_another_SHA256_than_the_index_is_rejected_and_CatalogPC_is_used()
    {
        var setup = new Setup(indexSha: new string('A', 64));
        var context = setup.Context();
        var results = await new DellSource(setup.Catalogs()).FindAsync(context, default);
        Assert.Contains(DellCatalogIndex.LegacyCatalogUrl, setup.Cached);
        Assert.Contains("Empreinte invalide", context.Warnings["Dell"]);
        Assert.Contains("CatalogPC.cab", context.Warnings["Dell"]);
        // Repli : BIOS du catalogue général (fixture CatalogPC, 1.18.0).
        Assert.Equal("1.18.0", context.Bios!.LatestVersion);
        Assert.DoesNotContain(results, c => c.Title.Contains("Realtek"));
        Assert.False(File.Exists(DellModelCatalogs.CachePath(new DellModelCatalog(setup.Sku, "2026.11.25", "x.cab", null, "", null, null, null, null, true))));
    }

    [Fact]
    public async Task Unsigned_model_catalog_or_index_is_rejected_and_CatalogPC_is_used()
    {
        var setup = new Setup();
        setup.Unsigned.Add($"Latitude_0C0C.cab");
        var context = setup.Context();
        await new DellSource(setup.Catalogs()).FindAsync(context, default);
        Assert.Contains("non signé", context.Warnings["Dell"]);
        Assert.Contains(DellCatalogIndex.LegacyCatalogUrl, setup.Cached);
        Assert.Equal("1.18.0", context.Bios!.LatestVersion);

        var index = new Setup();
        index.Unsigned.Add("CatalogIndexPC.cab");
        var second = index.Context();
        await new DellSource(index.Catalogs()).FindAsync(second, default);
        Assert.Contains("Index des catalogues Dell refusé", second.Warnings["Dell"]);
        Assert.Empty(index.Origin.Requests); // catalogue du modèle jamais demandé
        Assert.False(File.Exists(index.IndexCab)); // index refusé : supprimé du cache, retéléchargé ensuite
    }

    [Fact]
    public async Task Model_absent_from_the_index_falls_back_to_CatalogPC_without_warning()
    {
        var setup = new Setup(modelInIndex: false);
        var context = setup.Context();
        await new DellSource(setup.Catalogs()).FindAsync(context, default);
        Assert.Contains(DellCatalogIndex.LegacyCatalogUrl, setup.Cached);
        Assert.Empty(context.Warnings);
        Assert.Empty(setup.Origin.Requests);
        Assert.Equal("1.18.0", context.Bios!.LatestVersion);
    }

    [Fact]
    public async Task Unreachable_index_falls_back_to_CatalogPC_and_nothing_when_both_fail()
    {
        var setup = new Setup();
        var catalogs = setup.Catalogs();
        var failing = new DellModelCatalogs
        {
            GetCachedFile = (url, name, age, ct) => url == DellCatalogIndex.Url
                ? throw new HttpRequestException("Dell injoignable")
                : catalogs.GetCachedFile(url, name, age, ct),
            CheckSignature = catalogs.CheckSignature,
            CreateDownloader = catalogs.CreateDownloader,
            Extract = catalogs.Extract,
        };
        var context = setup.Context();
        await new DellSource(failing).FindAsync(context, default);
        Assert.Contains("Dell injoignable", context.Warnings["Dell"]);
        Assert.Equal("1.18.0", context.Bios!.LatestVersion);

        var none = new DellModelCatalogs { GetCachedFile = (_, _, _, _) => throw new HttpRequestException("hors ligne") };
        await Assert.ThrowsAsync<HttpRequestException>(() => new DellSource(none).FindAsync(setup.Context(), default)); // source en échec, signalée
    }

    // ------------------------------------------------------------------ console

    [Fact]
    public async Task Console_relays_the_model_catalog_as_a_file_pinned_by_the_index_SHA256_whatever_its_age()
    {
        var setup = new Setup();
        var console = new Stub(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/cache/status", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"enabled\":true,\"catalogs\":true}", Encoding.UTF8, "application/json") };
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(setup.ModelBytes) };
            r.Headers.TryAddWithoutValidation("X-SpokaPilote-Cache", "hit");
            return r;
        });
        var freshness = Path.Combine(AppPaths.Cache, $"test-freshness-{Guid.NewGuid():N}.json");
        var cache = new ConsoleCache(new Uri("https://console.exemple.fr/"), "jeton-agent", ConsoleCacheMode.Auto, catalogs: true, console)
        {
            Freshness = new CatalogFreshness(freshness),
        };
        var context = setup.Context();
        await new DellSource(setup.Catalogs(cache)).FindAsync(context, default);

        Assert.Equal("1.36.0", context.Bios!.LatestVersion);
        Assert.Empty(setup.Origin.Requests); // servi par la console
        var asked = Assert.Single(console.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/api/cache/file", StringComparison.Ordinal));
        Assert.Contains(Uri.EscapeDataString(ModelUrl), asked.RequestUri!.Query);
        Assert.Contains("sha256=" + Convert.ToHexString(SHA256.HashData(setup.ModelBytes)), asked.RequestUri!.Query);
        Assert.DoesNotContain(console.Requests, r => r.RequestUri!.AbsolutePath.EndsWith("/api/cache/catalog", StringComparison.Ordinal));
        // Pas de règle de fraîcheur pour ce fichier (épinglé par l'index) : un modèle ancien garde un catalogue ancien.
        Assert.False(File.Exists(freshness));
    }

    [Fact]
    public async Task Console_copy_of_the_model_catalog_with_another_content_is_replaced_by_the_official_file()
    {
        var setup = new Setup();
        var console = new Stub(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/cache/status", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"enabled\":true,\"catalogs\":true}", Encoding.UTF8, "application/json") };
            // Console compromise : un autre catalogue validement signé par Dell (ancien) à la place de celui de l'index.
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(File.ReadAllBytes(setup.LegacyCab)) };
            r.Headers.TryAddWithoutValidation("X-SpokaPilote-Cache", "hit");
            return r;
        });
        var cache = new ConsoleCache(new Uri("https://console.exemple.fr/"), "jeton-agent", ConsoleCacheMode.Auto, catalogs: true, console);
        var context = setup.Context();
        await new DellSource(setup.Catalogs(cache)).FindAsync(context, default);
        Assert.Equal("1.36.0", context.Bios!.LatestVersion); // catalogue officiel du modèle
        Assert.Equal(ModelUrl, Assert.Single(setup.Origin.Requests).RequestUri!.AbsoluteUri);
        Assert.Empty(context.Warnings);
    }

    [Fact]
    public void Index_and_model_catalogs_are_relayable_signed_cabs_of_Dell()
    {
        Assert.True(ConsoleCache.CanRelayCatalog(new Uri(DellCatalogIndex.Url)));
        Assert.Equal(new[] { "Dell Inc", "Dell Technologies Inc." }, TrustPolicy.ExpectedPublishers(new Uri(ModelUrl)));
        Assert.Null(DellModelCatalogs.DefaultCheckSignature(typeof(object).Assembly.Location, new Uri("https://download.microsoft.com/x.cab")));
        Assert.Contains("éditeur attendu", DellModelCatalogs.DefaultCheckSignature(typeof(object).Assembly.Location, new Uri(ModelUrl)));
        var unsigned = Path.Combine(AppPaths.Cache, $"test-{Guid.NewGuid():N}.cab");
        File.WriteAllBytes(unsigned, [1, 2, 3]);
        Assert.Contains("non signé", DellModelCatalogs.DefaultCheckSignature(unsigned, new Uri(ModelUrl)));
    }

    // ------------------------------------------------------------------ lecture des .cab sans expand.exe (console Linux)

    [Fact]
    public void Cabinet_reader_extracts_multi_block_MSZIP_like_expand()
    {
        // Plusieurs blocs MSZIP de 32 Ko qui se réfèrent aux blocs précédents (texte répétitif), comme l'index Dell.
        var text = new StringBuilder();
        var random = new Random(7);
        for (var i = 0; i < 6000; i++) text.Append($"<Model systemID=\"{random.Next(0, 4096):X4}\" n=\"{i}\"><Display>Latitude {random.Next(3000, 9999)}</Display></Model>\n");
        var expected = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(text.ToString())).ToArray();
        var cab = MakeCab(text.ToString(), "big.xml");
        var bytes = File.ReadAllBytes(cab);
        Assert.True(expected.Length > 300_000);
        Assert.Equal(expected, CabinetReader.ExtractSingleFile(bytes, 10_000_000));

        Assert.Throws<InvalidDataException>(() => CabinetReader.ExtractSingleFile(bytes, 100_000));          // limite de taille
        Assert.Throws<InvalidDataException>(() => CabinetReader.ExtractSingleFile(bytes[..(bytes.Length / 2)], 10_000_000)); // tronqué
        Assert.Throws<InvalidDataException>(() => CabinetReader.ExtractSingleFile(Encoding.UTF8.GetBytes("<xml/>"), 10_000_000));
        var corrupt = (byte[])bytes.Clone();
        for (var i = bytes.Length / 2; i < bytes.Length / 2 + 64; i++) corrupt[i] ^= 0x5A;
        Assert.ThrowsAny<Exception>(() => CabinetReader.ExtractSingleFile(corrupt, 10_000_000));
    }

    [Fact]
    public void Cabinet_reader_reads_the_index_like_the_client()
    {
        var cab = MakeCab(IndexXml.Replace("encoding=\"utf-8\"", "encoding=\"utf-16\""), "CatalogIndexPC.xml");
        var xml = CabinetReader.ExtractSingleFile(File.ReadAllBytes(cab), DellCatalogIndex.MaxIndexBytes);
        var models = DellCatalogIndex.LatestByModel(DellCatalogIndex.Read(new MemoryStream(xml)));
        Assert.Equal(4, models.Count);
        Assert.Equal(RealSha256.ToUpperInvariant(), models["0c0c"].Sha256);
    }
}
