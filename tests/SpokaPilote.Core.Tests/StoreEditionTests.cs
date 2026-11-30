using SpokaPilote.Core.Infrastructure;
using SpokaPilote.Core.Install;
using SpokaPilote.Core.Online;

namespace SpokaPilote.Core.Tests;

/// <summary>
/// Édition Microsoft Store (paquet MSIX) : détection, emplacements des données, mises à jour par le Store uniquement,
/// aucune tâche planifiée SYSTEM.
/// </summary>
public class StoreEditionTests
{
    private const string FullName = "Spokator.SpokaPilote_4.2.1.0_x64__yys3fqva6g0jc";
    private const string Family = "Spokator.SpokaPilote_yys3fqva6g0jc";
    private const string ProgramData = @"C:\ProgramData";
    private const string LocalAppData = @"C:\Users\tech\AppData\Local";
    private const string PackageExeDir = @"C:\Program Files\WindowsApps\" + FullName;
    private static readonly Func<string, bool> NoFile = _ => false;

    [Fact]
    public void Test_host_is_not_packaged()
    {
        Assert.False(AppDistribution.IsStorePackage);
        Assert.Null(AppDistribution.PackageFullName);
        Assert.NotEqual(DistributionChannel.Store, AppDistribution.Channel);
        Assert.NotEqual("store", AppDistribution.ChannelName);
    }

    [Fact]
    public void Override_simulates_the_package_and_derives_the_family_name()
    {
        using (AppDistribution.OverrideForTest(FullName))
        {
            Assert.True(AppDistribution.IsStorePackage);
            Assert.Equal(Family, AppDistribution.PackageFamilyName);
            Assert.Equal(DistributionChannel.Store, AppDistribution.Channel);
            Assert.Equal("store", AppDistribution.ChannelName);
            Assert.Contains(FullName, AppDistribution.Describe());
        }
        Assert.False(AppDistribution.IsStorePackage);
    }

    [Theory]
    [InlineData(FullName, Family)]
    [InlineData("Spokator.SpokaPilote_4.2.1.0_neutral_~_yys3fqva6g0jc", Family)]
    [InlineData("pas-un-paquet", null)]
    [InlineData(null, null)]
    public void Family_name_from_full_name(string? fullName, string? expected) =>
        Assert.Equal(expected, AppDistribution.FamilyFromFullName(fullName));

    [Fact]
    public void Store_links_point_to_the_reserved_product()
    {
        Assert.Equal("ms-windows-store://pdp/?productid=9NMM4NTB8H29", AppDistribution.StoreProductUri);
        Assert.EndsWith("docs/DEPLOIEMENT-ENTREPRISE.md", AppDistribution.FleetDeploymentGuide);
    }

    // ------------------------------------------------------------------ emplacements

    [Fact]
    public void Packaged_user_data_goes_to_the_package_folder_without_elevation()
    {
        var layout = AppPaths.Resolve(null, PackageExeDir, ProgramData, LocalAppData, "PC-01", null, NoFile, elevated: false, packageFamilyName: Family);
        var packageData = $@"C:\Users\tech\AppData\Local\Packages\{Family}\LocalCache\Local\SpokaPilote";
        Assert.Equal(DataLocationMode.Installed, layout.Mode);
        Assert.Equal(@"C:\ProgramData\SpokaPilote", layout.Root); // lu seulement (configuration, historique du poste)
        Assert.Equal(packageData, layout.UserRoot);
        Assert.Equal(Path.Combine(packageData, "ui.json"), layout.UiPreferencesFile);
    }

    [Fact]
    public void Packaged_and_elevated_shares_ProgramData_with_the_classic_edition()
    {
        var layout = AppPaths.Resolve(null, PackageExeDir, ProgramData, LocalAppData, "PC-01", null, NoFile, elevated: true, packageFamilyName: Family);
        Assert.Equal(@"C:\ProgramData\SpokaPilote", layout.Root);
        Assert.Equal(layout.Root, layout.MachineRoot);
        Assert.Null(layout.UserRoot); // écritures élevées : %ProgramData%\SpokaPilote, protégé par DataProtection
        Assert.StartsWith($@"C:\Users\tech\AppData\Local\Packages\{Family}\", layout.UiPreferencesFile);
    }

    [Fact]
    public void Unpackaged_layout_is_unchanged()
    {
        var layout = AppPaths.Resolve(null, @"C:\Program Files\SpokaPilote", ProgramData, LocalAppData, "PC-01", null, NoFile, elevated: false);
        Assert.Equal(@"C:\Users\tech\AppData\Local\SpokaPilote", layout.UserRoot);
        Assert.Equal(@"C:\Users\tech\AppData\Local\SpokaPilote\ui.json", layout.UiPreferencesFile);
    }

    [Fact]
    public void SPOKAPILOTE_HOME_still_wins_in_the_package()
    {
        var layout = AppPaths.Resolve(@"D:\home", PackageExeDir, ProgramData, LocalAppData, "PC-01", null, NoFile, elevated: false, packageFamilyName: Family);
        Assert.Equal(DataLocationMode.Override, layout.Mode);
        Assert.Equal(@"D:\home", layout.Root);
        Assert.Null(layout.UserRoot);
    }

    // ------------------------------------------------------------------ mises à jour : Microsoft Store uniquement

    [Fact]
    public async Task Update_check_never_queries_a_source_in_the_store_edition()
    {
        using var _ = AppDistribution.OverrideForTest(FullName);
        var result = await UpdateChecker.CheckForUpdatesAsync(new Version(4, 2, 1));
        Assert.Equal(UpdateCheckStatus.ManagedByStore, result.Status);
        Assert.Null(result.Update);
        Assert.Contains("Microsoft Store", result.Message);
        Assert.Equal("Microsoft Store", result.Source);
        Assert.Null(await UpdateChecker.CheckAsync(new Version(4, 2, 1)));
        Assert.StartsWith("Microsoft Store", UpdateChecker.DescribeSource(new Settings()));
    }

    [Fact]
    public async Task Installer_download_and_launch_are_refused_in_the_store_edition()
    {
        using var _ = AppDistribution.OverrideForTest(FullName);
        var update = new UpdateInfo(new Version(9, 0, 0), "v9.0.0",
            "https://github.com/Spokator/SpokaPilote/releases/download/v9.0.0/SpokaPilote-Setup-9.0.0.exe",
            "https://github.com/Spokator/SpokaPilote/releases/tag/v9.0.0", "", 10, new string('a', 64));
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateChecker.DownloadAsync(update, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => UpdateChecker.DownloadPortableAsync(update, Path.GetTempPath(), null));
        var ex = Assert.Throws<InvalidOperationException>(() => UpdateChecker.LaunchInstaller(update, @"C:\nulle-part\setup.exe", relaunch: false));
        Assert.Equal(AppDistribution.StoreUpdateMessage, ex.Message);
    }

    // ------------------------------------------------------------------ tâches planifiées SYSTEM : refusées

    [Fact]
    public async Task Scheduled_tasks_are_refused_in_the_store_edition()
    {
        using var _ = AppDistribution.OverrideForTest(FullName);
        var exe = Path.Combine(PackageExeDir, "spokapilote.exe");
        var (ok, message) = await MaintenanceScheduler.EnableAsync(new MaintenanceOptions(), exe);
        Assert.False(ok);
        Assert.Equal(AppDistribution.StoreScheduleRefusal, message);
        (ok, message) = await AgentScheduler.EnableAsync(AgentScheduler.DefaultIntervalMinutes, exe);
        Assert.False(ok);
        Assert.Equal(AppDistribution.StoreScheduleRefusal, message);
        Assert.Equal(AppDistribution.StoreScheduleRefusal, MaintenanceScheduler.ValidateExecutable(@"C:\Program Files\SpokaPilote\spokapilote.exe"));
    }

    [Fact]
    public void A_package_executable_is_refused_even_launched_by_path()
    {
        // Lancé par son chemin (sans identité de paquet), l'exe du paquet passerait le contrôle « Program Files » : le
        // dossier versionné de WindowsApps disparaît à la mise à jour suivante du paquet.
        var exe = Path.Combine(PackageExeDir, "spokapilote.exe");
        Assert.True(AppDistribution.IsUnderPackageInstallFolder(exe));
        Assert.Equal(AppDistribution.StoreScheduleRefusal, MaintenanceScheduler.ValidateExecutable(exe));
        Assert.Contains("MSIX", MaintenanceScheduler.ValidateExecutable(Path.Combine(PackageExeDir, "spokaprint.exe"), "spokaprint.exe", "SpokaPrint"));
        Assert.False(AppDistribution.IsUnderPackageInstallFolder(@"C:\Program Files\SpokaPilote\spokapilote.exe"));
    }

    [Fact]
    public void Store_refusal_explains_why_and_points_to_the_classic_installer()
    {
        Assert.Contains("SYSTEM", AppDistribution.StoreScheduleRefusal);
        Assert.Contains("mise à jour", AppDistribution.StoreScheduleRefusal);
        Assert.Contains(AppDistribution.FleetDeploymentGuide, AppDistribution.StoreScheduleRefusal);
        Assert.Contains("Microsoft Store", AppDistribution.StoreRemoteUpdateMessage);
    }
}
