# Veille des catalogues constructeurs : télécharge un petit échantillon réel chez chaque éditeur (Dell, HP, Lenovo,
# Microsoft Update Catalog, NVIDIA, Microsoft Surface) et le fait lire par les analyseurs du moteur
# (tests\SpokaPilote.Core.Tests\CatalogCanaryTests.cs). Si un éditeur change son format, SpokaPilote ne trouverait
# plus rien sans erreur visible : ce script le signale.
#   .\scripts\catalog-canary.ps1                       -> échantillons dans %TEMP%\spokapilote-catalogues-<date>, résumé
#   .\scripts\catalog-canary.ps1 -Folder D:\veille     -> dossier choisi (fichiers déjà présents réutilisés)
#   .\scripts\catalog-canary.ps1 -OpenIssues           -> (workflow catalogues.yml) un ticket GitHub par éditeur en échec
# Les fichiers téléchargés ne doivent jamais être commités : gardez le dossier hors du dépôt.
param(
    [string]$Folder = (Join-Path $env:TEMP ("spokapilote-catalogues-" + (Get-Date -Format "yyyyMMdd-HHmmss"))),
    [string]$Configuration = "Release",
    [switch]$NoBuild,
    [switch]$OpenIssues
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$Folder = [IO.Path]::GetFullPath($Folder)
if ($Folder.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Le dossier des échantillons ($Folder) ne doit pas être dans le dépôt : les fichiers des constructeurs ne sont jamais commités."
}
New-Item -ItemType Directory -Force $Folder | Out-Null
$results = Join-Path $Folder "resultats"
Remove-Item $results -Recurse -Force -ErrorAction SilentlyContinue

# Éditeur concerné = préfixe du nom du test.
$vendors = [ordered]@{
    "Dell"             = "Dell"
    "HP"               = "HP"
    "Lenovo"           = "Lenovo"
    "MicrosoftCatalog" = "Microsoft Update Catalog"
    "Nvidia"           = "NVIDIA"
    "Surface"          = "Microsoft Surface"
}

$env:SPOKAPILOTE_CANARY = $Folder
if (-not $env:SPOKAPILOTE_HOME) { $env:SPOKAPILOTE_HOME = Join-Path $Folder "home" } # jamais %ProgramData%\SpokaPilote
$testArgs = @("test", "$root\tests\SpokaPilote.Core.Tests", "-c", $Configuration, "--nologo",
    "--filter", "FullyQualifiedName~SpokaPilote.Core.Tests.CatalogCanaryTests",
    "--logger", "trx;LogFileName=catalogues.trx", "--results-directory", $results)
if ($NoBuild) { $testArgs += "--no-build" }
Write-Host "Veille des catalogues -> $Folder" -ForegroundColor Cyan
$ErrorActionPreference = "Continue" # dotnet écrit sur stderr : on lit le fichier de résultats
& dotnet @testArgs 2>&1 | ForEach-Object { "$_" }
$ErrorActionPreference = "Stop"

$trx = Get-ChildItem $results -Filter *.trx -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
if (-not $trx) { throw "Aucun résultat de test (échec de compilation ?) : voir la sortie de dotnet test ci-dessus." }
[xml]$doc = [IO.File]::ReadAllText($trx.FullName)
$ns = New-Object Xml.XmlNamespaceManager $doc.NameTable
$ns.AddNamespace("t", "http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
$tests = foreach ($r in $doc.SelectNodes("//t:UnitTestResult", $ns)) {
    $name = ($r.testName -split '\.')[-1]
    $prefix = ($name -split '_')[0]
    [pscustomobject]@{
        Name    = $name
        Vendor  = if ($vendors.Contains($prefix)) { $vendors[$prefix] } else { "Autre" }
        Outcome = $r.outcome
        Message = "$($r.SelectSingleNode('t:Output/t:ErrorInfo/t:Message', $ns).InnerText)".Trim()
        StdOut  = "$($r.SelectSingleNode('t:Output/t:StdOut', $ns).InnerText)".Trim()
    }
}
if (-not $tests) { throw "Aucun test de veille exécuté." }
if (@($tests | Where-Object Outcome -eq "NotExecuted").Count -eq @($tests).Count) {
    throw "Tests de veille ignorés : SPOKAPILOTE_CANARY n'a pas été transmis."
}

# Résumé lisible (console, fichier, et page du workflow).
$lines = @("# Veille des catalogues constructeurs — $(Get-Date -Format 'yyyy-MM-dd HH:mm')", "")
foreach ($vendor in @($vendors.Values) + "Autre") {
    $group = @($tests | Where-Object Vendor -eq $vendor)
    if ($group.Count -eq 0) { continue }
    $failed = @($group | Where-Object Outcome -ne "Passed")
    $lines += "## $vendor : $(if ($failed.Count) { "ÉCHEC ($($failed.Count))" } else { 'conforme' })"
    foreach ($t in $group) {
        $lines += "- $(if ($t.Outcome -eq 'Passed') { 'OK' } else { $t.Outcome.ToUpperInvariant() }) ``$($t.Name)``"
        if ($t.Outcome -ne "Passed" -and $t.Message) { $lines += "  - $($t.Message -replace "`r?`n", ' ')" }
        # Remarques non bloquantes (ex. ancien catalogue Dell CatalogPC.cab, gardé en repli, que Dell ne régénère plus).
        foreach ($w in @($t.StdOut -split "`r?`n" | Where-Object { $_ -like "AVERTISSEMENT :*" })) { $lines += "  - $w" }
    }
    $lines += ""
}
$summary = $lines -join "`n"
$utf8 = New-Object Text.UTF8Encoding($false)
[IO.File]::WriteAllText((Join-Path $Folder "resume.md"), $summary, $utf8)
if ($env:GITHUB_STEP_SUMMARY) { [IO.File]::AppendAllText($env:GITHUB_STEP_SUMMARY, $summary + "`n", $utf8) }
Write-Host ""
Write-Host $summary

$failedVendors = @($tests | Where-Object Outcome -eq "Failed" | Select-Object -ExpandProperty Vendor -Unique)

if ($OpenIssues) {
    # Un ticket ouvert par éditeur : mis à jour (commentaire) s'il existe, créé sinon ; fermé quand tout redevient conforme.
    $run = if ($env:GITHUB_RUN_ID) { "$env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY/actions/runs/$env:GITHUB_RUN_ID" } else { "(exécution locale)" }
    $ErrorActionPreference = "Continue"
    [Console]::OutputEncoding = New-Object Text.UTF8Encoding($false) # gh écrit en UTF-8 (titres accentués)
    $open = gh issue list --state open --limit 100 --search "Catalogues in:title" --json number,title 2>$null | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { $ErrorActionPreference = "Stop"; throw "gh issue list a échoué (GH_TOKEN et permission issues: write ?)." }
    foreach ($vendor in @($tests | Select-Object -ExpandProperty Vendor -Unique)) {
        $title = "Catalogues : changement détecté chez $vendor"
        $existing = @($open | Where-Object { $_.title -eq $title -or $_.title -like "Catalogues : changement d*tect* chez $vendor" }) | Select-Object -First 1
        $body = Join-Path $Folder "ticket-$($vendor -replace '\W', '-').md"
        if ($vendor -in $failedVendors) {
            $text = @("La veille hebdomadaire des catalogues a détecté un changement chez **$vendor** : SpokaPilote risque de ne plus rien trouver chez cet éditeur, sans erreur visible.", "",
                "Exécution : $run (artefact ``catalogues-*`` : fichiers téléchargés, journal des requêtes, résultats ; conservé 30 jours).", "")
            foreach ($t in $tests | Where-Object { $_.Vendor -eq $vendor -and $_.Outcome -eq "Failed" }) {
                $text += "### ``$($t.Name)``", "", '```', $t.Message, '```', ""
                if ($t.StdOut) { $text += "<details><summary>Sortie</summary>", "", '```', $t.StdOut, '```', "", "</details>", "" }
            }
            $text += "À vérifier : format du catalogue, adresse, certificat de signature (O=), lignes de commande (VendorCommand). " +
                "Une fois corrigé (analyseur ou seuils de tests\SpokaPilote.Core.Tests\CatalogCanaryTests.cs), relancez le workflow « Veille des catalogues »."
            [IO.File]::WriteAllText($body, ($text -join "`n"), $utf8)
            if ($existing) { gh issue comment $existing.number --body-file $body 2>&1 | ForEach-Object { "$_" } }
            else { gh issue create --title $title --body-file $body 2>&1 | ForEach-Object { "$_" } }
            if ($LASTEXITCODE -ne 0) { Write-Host "Ticket « $title » non créé ou non mis à jour." -ForegroundColor Yellow }
        }
        elseif ($existing) {
            [IO.File]::WriteAllText($body, "Contrôles de nouveau conformes chez **$vendor** ($run) : ticket fermé automatiquement.", $utf8)
            gh issue close $existing.number --comment (Get-Content $body -Raw -Encoding UTF8) 2>&1 | ForEach-Object { "$_" }
        }
    }
    $ErrorActionPreference = "Stop"
}

if ($failedVendors.Count -gt 0) {
    Write-Host "Changement détecté chez : $($failedVendors -join ', ')" -ForegroundColor Red
    exit 1
}
Write-Host "Tous les catalogues sont conformes." -ForegroundColor Green
