# Vérifie la signature de code SANS construire SpokaPilote :
#   .\scripts\signing-check.ps1
#       -> lit la configuration (variables SPOKAPILOTE_SIGN_*, voir docs\SIGNATURE.md), signe une copie d'un petit
#          programme Windows dans un dossier temporaire, vérifie la signature et l'horodatage, puis supprime la copie.
#          Sans configuration : l'indique et s'arrête (code 0).
#   .\scripts\signing-check.ps1 -Path dist\SpokaPilote-Setup-4.2.0.exe, D:\Telechargements\SpokaPilote-*.exe
#       -> vérifie des fichiers déjà signés (version publiée téléchargée) : signataire, organisation, horodatage, chaîne.
#          -ExpectedOrganization « Ma Société SAS » : échoue si l'organisation (O=) du certificat est différente.
param(
    [string[]]$Path,
    [string]$ExpectedOrganization
)

$ErrorActionPreference = "Stop"
. "$PSScriptRoot\signing.ps1"

if ($Path) {
    $files = @($Path | ForEach-Object { Get-ChildItem $_ -File -ErrorAction Stop } | ForEach-Object FullName)
    if ($files.Count -eq 0) { throw "Aucun fichier à vérifier." }
    $failed = 0
    foreach ($file in $files) {
        $r = Get-FileSignatureReport $file
        $problems = @()
        if ($r.Status -ne "Valid") { $problems += "signature $($r.Status)" }
        elseif (-not $r.Embedded) { $problems += "aucune signature intégrée (fichier reconnu par un catalogue de Windows)" }
        if (-not $r.Timestamped) { $problems += "pas d'horodatage (la signature expirera avec le certificat)" }
        if ($r.SelfSigned) { $problems += "certificat auto-signé" }
        if ($ExpectedOrganization -and $r.Organization -ne $ExpectedOrganization) { $problems += "organisation « $($r.Organization) » au lieu de « $ExpectedOrganization »" }
        $color = if ($problems.Count) { "Red" } else { "Green" }
        Write-Host "$($r.File) : $(if ($problems.Count) { $problems -join ' ; ' } else { 'signature valide et horodatée' })" -ForegroundColor $color
        if ($r.Signer) {
            Write-Host "    Signataire  : $($r.Signer)"
            Write-Host "    Émetteur    : $($r.Issuer)"
            Write-Host "    Empreinte   : $($r.Thumbprint)"
        }
        if ($r.Timestamper) { Write-Host "    Horodatage  : $($r.Timestamper)" }
        if ($problems.Count) { $failed++ }
    }
    if ($failed) { exit 1 }
    return
}

$config = Get-SigningConfig
if (-not $config) {
    Write-Host "Aucune signature configurée : les constructions restent non signées (voir docs\SIGNATURE.md)." -ForegroundColor DarkGray
    return
}
Write-Host "Configuration : $($config.Description)" -ForegroundColor Cyan
Write-Host "signtool      : $($config.SignTool)"
Write-Host "Horodatage    : $($config.Timestamp)"
if ($config.Subject) { Write-Host "Sujet         : $($config.Subject)" }

# Petite DLL .NET générée pour l'occasion : un fichier de Windows ne convient pas (Windows le reconnaît par son
# catalogue système et Get-AuthenticodeSignature afficherait la signature de Microsoft au lieu de la vôtre).
$work = Join-Path $env:TEMP ("spokapilote-signing-check-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
New-Item -ItemType Directory $work | Out-Null
try {
    $sample = Join-Path $work "spokapilote-signing-check.dll"
    Add-Type -TypeDefinition "public static class SpokaPiloteSigningCheck { public const string Created = ""$(Get-Date -Format o)""; }" `
        -OutputAssembly $sample -OutputType Library
    Invoke-CodeSign $config @($sample) "SpokaPilote (essai de signature)"
    Test-CodeSignature $config $sample
    $r = Get-FileSignatureReport $sample
    Write-Host "Signataire : $($r.Signer)"
    Write-Host "Horodatage : $($r.Timestamper)"
    Write-Host "La configuration de signature fonctionne." -ForegroundColor Green
}
finally {
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    if ($config.Mode -eq "Azure") { Remove-Item (Join-Path $env:TEMP "spokapilote-artifact-metadata-$PID.json") -ErrorAction SilentlyContinue }
}
