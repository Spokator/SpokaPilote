# Construit le paquet MSIX de SpokaPilote (Microsoft Store ou installation hors Store) dans dist-store\ :
#   .\scripts\build-store.ps1                  -> SpokaPilote-<version>-x64.msix, NON signé : c'est le Store qui le signe
#   .\scripts\build-store.ps1 -Arch arm64      -> SpokaPilote-<version>-arm64.msix
#   .\scripts\build-store.ps1 -Arch all        -> les deux + SpokaPilote-<version>.msixbundle (un seul fichier à soumettre)
#   .\scripts\build-store.ps1 -TestSign        -> signé avec un certificat auto-signé local (test en chargement latéral)
#   .\scripts\build-store.ps1 -Sign            -> signé avec VOTRE certificat (configuration : docs\SIGNATURE.md),
#                                                 pour une distribution hors Store ; l'éditeur du paquet = sujet du certificat
#   .\scripts\build-store.ps1 -Screenshots     -> génère aussi les captures de la fiche Store (dist-store\captures)
# Identité par défaut : celle réservée dans Partner Center (Spokator.SpokaPilote, Store ID 9NMM4NTB8H29).
# Aucun SDK Windows requis : makeappx / makepri / signtool viennent du paquet NuGet Microsoft.Windows.SDK.BuildTools.
param(
    [ValidateSet("x64", "arm64", "all")] [string]$Arch = "x64",
    [string]$IdentityName = "Spokator.SpokaPilote",
    [string]$Publisher = "CN=1FBF4454-E4DA-41D2-BBA3-8C9433B84CE4",
    [string]$PublisherDisplayName = "Spokator",
    [switch]$TestSign,
    [switch]$Sign,
    [switch]$Screenshots,
    [switch]$SkipTests
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
. "$PSScriptRoot\signing.ps1"

if ($TestSign -and $Sign) { throw "Choisissez -TestSign (certificat de test) OU -Sign (votre certificat)." }

[xml]$props = Get-Content "$root\Directory.Build.props"
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Version « $version » : trois nombres attendus dans Directory.Build.props (le Store exige x.y.z.0)." }
$msixVersion = "$version.0" # le 4ᵉ nombre doit rester 0 pour le Store
Write-Host "Version $msixVersion" -ForegroundColor Cyan

# Signature du paquet : l'éditeur déclaré dans le manifeste doit être exactement le sujet du certificat.
$packageSigning = $null
if ($Sign) {
    $packageSigning = Get-SigningConfig
    if (-not $packageSigning) { throw "-Sign : aucune signature configurée (voir docs\SIGNATURE.md)." }
    if ($packageSigning.Subject) {
        if ($PSBoundParameters.ContainsKey("Publisher") -and $Publisher -ne $packageSigning.Subject) {
            throw "-Publisher « $Publisher » différent du sujet du certificat « $($packageSigning.Subject) » : Windows refuserait le paquet."
        }
        $Publisher = $packageSigning.Subject
    }
    elseif (-not $PSBoundParameters.ContainsKey("Publisher")) {
        throw "Avec Azure Artifact Signing, indiquez -Publisher avec le sujet exact du certificat (portail Azure > profil de certificat)."
    }
    Write-Host "Signature : $($packageSigning.Description) ; éditeur du paquet : $Publisher" -ForegroundColor Cyan
}
elseif ($TestSign) {
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $Publisher -and $_.HasPrivateKey } | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $Publisher -KeyUsage DigitalSignature -FriendlyName "SpokaPilote (test)" `
            -CertStoreLocation "Cert:\CurrentUser\My" -TextExtension @("2.5.29.37={text}1.3.6.1.5.5.7.3.3", "2.5.29.19={text}")
        Write-Host "Certificat de test créé : $($cert.Thumbprint) (Cert:\CurrentUser\My, à supprimer après vos essais)" -ForegroundColor Yellow
    }
    $packageSigning = [pscustomobject]@{
        Mode = "Test"; Description = "certificat de test « $Publisher »"; SignTool = (Get-SdkBuildTools).SignTool
        Timestamp = $null; SignArgs = @("/fd", "SHA256", "/sha1", $cert.Thumbprint); Subject = $Publisher; Secret = $null
    }
}

$tools = Get-SdkBuildTools
if (-not (Test-Path $tools.MakePri)) { throw "makepri.exe introuvable à côté de makeappx.exe ($($tools.MakePri))." }
$distStore = Join-Path $root "dist-store"
New-Item -ItemType Directory -Force $distStore | Out-Null

function New-PackageManifest([string]$a) {
    $m = [System.IO.File]::ReadAllText((Join-Path $root "packaging\AppxManifest.xml"))
    $m.Replace("__IDENTITY_NAME__", $IdentityName).Replace("__PUBLISHER__", [System.Security.SecurityElement]::Escape($Publisher)).
        Replace("__PUBLISHER_DISPLAY_NAME__", [System.Security.SecurityElement]::Escape($PublisherDisplayName)).Replace("__VERSION__", $msixVersion).Replace("__ARCH__", $a)
}

# Index des ressources (resources.pri) : visuels à toutes les échelles et textes du manifeste en français et en anglais.
# Construit sur un dossier réduit (manifeste, Assets, Strings) : les centaines de fichiers de l'application n'y entrent pas.
$priStage = Join-Path $distStore "pri"
if (Test-Path $priStage) { Remove-Item $priStage -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $priStage "Assets") | Out-Null
Get-ChildItem (Join-Path $root "packaging\Assets") -Filter *.png | Where-Object Name -notlike "StoreListing*" | Copy-Item -Destination (Join-Path $priStage "Assets")
Copy-Item (Join-Path $root "packaging\Strings") (Join-Path $priStage "Strings") -Recurse
[System.IO.File]::WriteAllText((Join-Path $priStage "AppxManifest.xml"), (New-PackageManifest "x64"), (New-Object System.Text.UTF8Encoding($false)))
$priFile = Join-Path $distStore "resources.pri"
& $tools.MakePri new /pr $priStage /cf (Join-Path $root "packaging\priconfig.xml") /mn (Join-Path $priStage "AppxManifest.xml") /of $priFile /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makepri a échoué (resources.pri)." }
# Contrôle : chaque visuel et chaque texte « ms-resource: » du manifeste est bien dans l'index, dans les deux langues.
$dump = Join-Path $priStage "resources.xml"
& $tools.MakePri dump /if $priFile /of $dump /o | Out-Null
if ($LASTEXITCODE -ne 0) { throw "makepri dump a échoué." }
$index = [System.IO.File]::ReadAllText($dump)
foreach ($name in "Square44x44Logo.png", "Square150x150Logo.png", "Wide310x150Logo.png", "StoreLogo.png", "SplashScreen.png",
                  "PackageDescription", "AppDescription", "CliDisplayName", "CliDescription") {
    if ($index -notmatch [regex]::Escape($name)) { throw "resources.pri : « $name » absent de l'index." }
}
foreach ($lang in "FR-FR", "EN-US") {
    if ($index -notmatch "(?i)$lang") { throw "resources.pri : langue $lang absente." }
}
$archs = if ($Arch -eq "all") { @("x64", "arm64") } else { @($Arch) }
$packages = @()
$first = $true
foreach ($a in $archs) {
    # 1. Application autonome (interface + CLI) ; ses exe/dll sont signés si une signature est configurée.
    & "$PSScriptRoot\publish.ps1" -Arch $a -SkipTests:($SkipTests -or -not $first)
    if ($LASTEXITCODE -and $LASTEXITCODE -ne 0) { throw "La publication $a a échoué." }
    $first = $false

    $layout = Join-Path $distStore "layout-$a"
    if (Test-Path $layout) { Remove-Item $layout -Recurse -Force }
    New-Item -ItemType Directory -Force $layout | Out-Null
    Copy-Item "$root\dist\app-$a\*" $layout -Recurse
    foreach ($exe in "SpokaPilote.App.exe", "spokapilote.exe") {
        if (-not (Test-Path (Join-Path $layout $exe))) { throw "$exe absent du paquet $a (déclaré dans AppxManifest.xml)." }
    }
    # Jamais de fichier témoin du mode portable dans le paquet (l'édition Store se croirait portable).
    if (Test-Path (Join-Path $layout "SpokaPilote.portable")) { throw "SpokaPilote.portable présent dans dist\app-$a : publiez sans -Portable." }

    # 2. Manifeste, visuels et index des ressources (le logo de la fiche Store n'entre pas dans le paquet).
    Copy-Item (Join-Path $priStage "Assets") (Join-Path $layout "Assets") -Recurse -Force
    Copy-Item $priFile (Join-Path $layout "resources.pri")
    [System.IO.File]::WriteAllText((Join-Path $layout "AppxManifest.xml"), (New-PackageManifest $a), (New-Object System.Text.UTF8Encoding($false)))

    # 3. Paquet.
    $msix = Join-Path $distStore "SpokaPilote-$version-$a.msix"
    & $tools.MakeAppx pack /d $layout /p $msix /o /nv | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "makeappx a échoué ($a)." }
    Remove-Item $layout -Recurse -Force
    $packages += $msix
}

# 4. Lot multi-architecture (.msixbundle) : un seul fichier pour le Store, Windows choisit la bonne architecture.
if ($Arch -eq "all") {
    $bundleDir = Join-Path $distStore "bundle"
    if (Test-Path $bundleDir) { Remove-Item $bundleDir -Recurse -Force }
    New-Item -ItemType Directory -Force $bundleDir | Out-Null
    $packages | ForEach-Object { Copy-Item $_ $bundleDir }
    $bundle = Join-Path $distStore "SpokaPilote-$version.msixbundle"
    & $tools.MakeAppx bundle /d $bundleDir /p $bundle /bv $msixVersion /o | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "makeappx bundle a échoué." }
    Remove-Item $bundleDir -Recurse -Force
    $packages += $bundle
}
Remove-Item $priStage, $priFile -Recurse -Force

# 5. Signature facultative des paquets (jamais pour une soumission au Store : il signe lui-même).
if ($packageSigning) {
    Invoke-CodeSign $packageSigning $packages
    foreach ($p in $packages) { Test-CodeSignature $packageSigning $p }
    if ($TestSign) {
        $cer = Join-Path $distStore "SpokaPilote-test.cer"
        Export-Certificate -Cert $cert -FilePath $cer | Out-Null
        Write-Host "Test : importez $cer dans « Ordinateur local > Personnes autorisées », puis double-cliquez sur le .msix." -ForegroundColor Yellow
    }
}

if ($Screenshots) { & "$PSScriptRoot\screenshots.ps1" -Output (Join-Path $distStore "captures") }

$state = if ($packageSigning) { "signé : $($packageSigning.Description)" } else { "non signé, pour le Store" }
foreach ($p in $packages) { Write-Host "OK -> $p ($state)" -ForegroundColor Green }
