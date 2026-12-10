# Signature de code des installeurs

Aujourd'hui, les installeurs de SpokaPilote ne sont pas signés : au premier lancement, Windows SmartScreen peut afficher
« Windows a protégé votre ordinateur » et la fenêtre d'administration (UAC) indique « Éditeur : inconnu ».

Tout est prêt pour signer **automatiquement** dès qu'un fournisseur est choisi : il suffit de définir des **variables
d'environnement** sur le PC (ou dans l'intégration continue) qui construit les versions. Sans ces variables, rien ne
change : les constructions restent non signées, sans erreur ni téléchargement supplémentaire.

## Ce qui est signé

| Fichier | Quand |
|---|---|
| `SpokaPilote.App.exe`, `spokapilote.exe` et leurs DLL (`SpokaPilote.*.dll`, `spokapilote.dll`) | à chaque publication (`scripts\publish.ps1`) |
| Installeurs `SpokaPilote-Setup-<version>.exe` et `SpokaPilote-Installer-<version>-arm64.exe` | `scripts\build-installer.ps1` (Inno Setup) |
| Désinstalleur (`unins000.exe` installé sur les postes) | idem : Inno Setup le signe aussi (sauf avec SignPath, voir plus bas) |
| Paquets MSIX hors Store | `scripts\build-store.ps1 -Sign` |

Les fichiers du runtime .NET et des bibliothèques Microsoft ne sont pas re-signés : ils portent déjà la signature de
Microsoft. Chaque signature utilise **SHA-256** et un **horodatage RFC 3161** : elle reste valable après l'expiration du
certificat. Après signature, chaque fichier est vérifié ; la construction s'arrête au moindre problème.

`signtool.exe` est téléchargé automatiquement (paquet NuGet officiel `Microsoft.Windows.SDK.BuildTools`) : aucun SDK
Windows à installer. Les noms des installeurs ne changent pas : la mise à jour automatique des postes continue de
fonctionner (elle vérifie le SHA-256 publié par GitHub, calculé sur le fichier signé).

---

## 1. Quelle option choisir ?

Montants et délais indicatifs (fin 2026) : **vérifiez-les auprès du fournisseur** avant de vous engager.

| Option | Coût | Identité exigée | Mise en place | Éditeur affiché | SmartScreen | Où a lieu la signature |
|---|---|---|---|---|---|---|
| **Microsoft Store** ([PUBLICATION-STORE.md](PUBLICATION-STORE.md)) — **refusé** pour SpokaPilote et SpokaPrint (décembre 2026 : le Store n'accepte pas d'application qui exige l'élévation) | compte développeur gratuit (particulier) | compte Microsoft, vérification légère | quelques jours (certification de l'application) | votre nom de développeur | **aucun avertissement** : le Store signe le paquet | Microsoft (Store) |
| **Azure Artifact Signing** (ex-« Trusted Signing ») | ≈ 10 $ / mois (offre *Basic*, 5 000 signatures) | entreprise de l'UE, du Royaume-Uni, des États-Unis ou du Canada (ancienneté vérifiable exigée) ; particuliers : États-Unis et Canada seulement | identité validée par Microsoft : de quelques heures à quelques jours ; configuration : 1 h | **votre** raison sociale | réputation attachée à l'identité validée (elle survit au renouvellement des certificats) ; se construit avec les téléchargements | sur votre PC de construction ou en CI (`signtool` + bibliothèque Azure) |
| **SignPath Foundation** (logiciels libres) | **gratuit** | aucune pour vous : **la fondation est l'éditeur** ; projet libre (licence OSI, MIT ici), maintenu, déjà publié, règles d'équipe et MFA | candidature examinée par la fondation (jours à semaines), puis 1 h de configuration | **« SignPath Foundation »** (pas votre nom) | réputation du certificat de la fondation, partagée par de nombreux projets (à constater, non garanti) | dans le service SignPath, appelé par GitHub Actions ; **chaque version est approuvée à la main** |
| **Certificat OV** (Sectigo, DigiCert, SSL.com, Certum…) | ≈ 200 à 500 € / an ; Certum « Open Source » : quelques dizaines d'euros | particulier ou entreprise (pièces d'identité, registre du commerce) | 1 à 10 jours, plus l'envoi de la clé USB | votre nom ou raison sociale | réputation attachée au certificat : à reconstruire à chaque nouveau certificat | sur votre PC (clé USB) ou un HSM cloud du fournisseur |
| **Certificat EV** | ≈ 300 à 700 € / an | entreprise uniquement, vérification approfondie | 1 à 3 semaines | raison sociale | **depuis 2024, plus de réputation immédiate** : même effet qu'un OV | sur votre PC (clé USB) ou HSM cloud |
| **PKI interne** (Active Directory Certificate Services) | gratuit | — | selon votre PKI | votre autorité interne | aucun effet hors de l'entreprise ; éditeur approuvé sur le parc si le certificat est déployé par GPO | sur votre PC (PFX ou magasin) |

**OV ou EV ?** Pour SmartScreen, la différence a disparu en 2024 : un EV ne supprime plus l'avertissement d'emblée. Un EV
reste exigé pour signer des **pilotes en mode noyau** (non concerné ici). Azure Artifact Signing délivre des
certificats de type OV émis par Microsoft, valables 3 jours et renouvelés automatiquement.

Ce qu'il faut savoir sur SmartScreen :

- **Une signature ne supprime pas tout de suite l'avertissement.** Elle prouve qui a publié le fichier et qu'il n'a pas
  été modifié ; SmartScreen accorde ensuite sa confiance au fil des installations sans incident (quelques semaines,
  quelques centaines de téléchargements).
- **Le Microsoft Store** est le seul moyen d'éviter totalement l'avertissement, et il est gratuit.
- Depuis 2023, les autorités de certification ne livrent plus de fichier `.pfx` pour un certificat public : la clé
  privée est sur une **clé USB sécurisée** ou dans un **HSM cloud**.

**En pratique** : pour une entreprise de l'UE, **Azure Artifact Signing** est le plus simple et le moins cher, et le nom
affiché est le vôtre. Pour un projet personnel hors États-Unis / Canada, **SignPath Foundation** (gratuit, mais
l'éditeur affiché est la fondation et chaque version passe par une approbation) ou un **certificat OV** Certum « Open
Source ». Le Store n'est pas une option ici (élévation refusée), sauf peut-être en soumettant l'installeur classique **signé** (produit « MSI or EXE app »).

---

## 2. Les variables à définir

Une seule option à la fois (sinon la construction s'arrête avec un message clair).

| Option | Variable | Valeur |
|---|---|---|
| (a) certificat du magasin Windows (clé USB, carte à puce, HSM cloud exposé dans le magasin, certificat importé) | `SPOKAPILOTE_SIGN_THUMBPRINT` | empreinte (SHA-1) du certificat |
| (b) fichier PFX | `SPOKAPILOTE_SIGN_PFX` | chemin du `.pfx` |
| | `SPOKAPILOTE_SIGN_PFX_PASSWORD` | mot de passe du `.pfx` |
| (c) Azure Artifact Signing, avec un fichier | `SPOKAPILOTE_SIGN_AZURE_METADATA` | chemin du `metadata.json` |
| (c) Azure Artifact Signing, sans fichier (CI) | `SPOKAPILOTE_SIGN_AZURE_ENDPOINT` | URI du compte (ex. `https://weu.codesigning.azure.net`) |
| | `SPOKAPILOTE_SIGN_AZURE_ACCOUNT` | nom du compte Artifact Signing |
| | `SPOKAPILOTE_SIGN_AZURE_PROFILE` | nom du profil de certificat |
| | `SPOKAPILOTE_SIGN_AZURE_CORRELATION_ID` | *(facultatif)* identifiant de suivi des demandes (numéro de build) |
| (c) Azure, les deux formes | `SPOKAPILOTE_SIGN_AZURE_DLIB` | *(facultatif)* chemin de `Azure.CodeSigning.Dlib.dll` |
| | `SPOKAPILOTE_SIGN_AZURE_PUBLISHER` | *(facultatif)* sujet exact du certificat, pour l'éditeur des paquets MSIX |
| (d) SignPath | — | rien à définir sur un PC : voir § 6 |
| Réglages communs *(facultatifs)* | `SPOKAPILOTE_SIGN_TIMESTAMP` | serveur d'horodatage (défaut : DigiCert ; Microsoft pour Azure) |
| | `SPOKAPILOTE_SIGN_REQUIRED` | `1` : la construction échoue si aucune signature n'est configurée (comme l'option `-RequireSignature`) |
| | `SPOKAPILOTE_SIGN_DISABLE` | `1` : construction non signée malgré la configuration |

Options des scripts :

| Script | Option | Effet |
|---|---|---|
| `release.ps1`, `build-installer.ps1`, `publish.ps1` | `-RequireSignature` | refuse de construire (ou de publier) sans signature ; `release.ps1` refuse aussi un installeur auto-signé ou non horodaté **avant** toute publication |
| `build-installer.ps1` | `-SkipPublish` | reprend `dist\app-<arch>` tel quel (programmes déjà signés, par SignPath) au lieu de republier |
| `publish.ps1` | `-UseExistingOutput` | idem, utilisé par `build-installer.ps1 -SkipPublish` |
| `release.ps1` | `-SkipBuild` | publie les installeurs et archives déjà présents dans `dist\` (signés par SignPath) |
| `signing-check.ps1` | *(aucune)* / `-Path` | vérifie la configuration en signant un petit fichier d'essai, ou vérifie des fichiers signés (§ 7) |

Quand une version est signée, `release.ps1` l'indique dans les notes de la Release (signataire et façon de vérifier).

Pour définir une variable **une fois pour toutes** (PowerShell, puis fermez et rouvrez le terminal) :

```powershell
[Environment]::SetEnvironmentVariable("SPOKAPILOTE_SIGN_THUMBPRINT", "0123456789ABCDEF0123456789ABCDEF01234567", "User")
```

Pour la retirer : même commande avec `$null` à la place de la valeur. **Avant la première vraie construction**, lancez
`.\scripts\signing-check.ps1` : il signe un petit fichier d'essai et affiche le résultat, sans rien construire.

---

## 3. Certificat OV ou EV (clé USB ou HSM cloud) : étape par étape

1. **Installez le logiciel de la clé** fourni par l'autorité de certification (souvent *SafeNet Authentication
   Client*), branchez la clé. Le certificat apparaît dans `certmgr.msc` → **Personnel → Certificats**. Avec un HSM
   cloud (DigiCert KeyLocker, Certum SimplySign, SSL.com eSigner…), installez l'outil du fournisseur qui expose le
   certificat dans ce même magasin.
2. **Relevez l'empreinte** du certificat :
   ```powershell
   Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Format-List Subject, Thumbprint, NotAfter
   ```
3. **Enregistrez-la** (remplacez par votre empreinte), puis fermez et rouvrez le terminal :
   ```powershell
   [Environment]::SetEnvironmentVariable("SPOKAPILOTE_SIGN_THUMBPRINT", "VOTRE_EMPREINTE", "User")
   [Environment]::SetEnvironmentVariable("SPOKAPILOTE_SIGN_REQUIRED", "1", "User")   # jamais de version non signée par oubli
   ```
4. **Vérifiez** : `.\scripts\signing-check.ps1` → `La configuration de signature fonctionne.` La clé USB peut demander
   son code PIN (dans SafeNet, l'option *Single Logon* évite de le saisir pour chaque fichier).
5. **Construisez** : `.\scripts\build-installer.ps1`. Le script affiche
   `Signature : certificat du magasin Windows « CN=… »`, puis `Signature vérifiée` pour chaque fichier.
6. **Publiez** comme d'habitude : `.\scripts\release.ps1 -RequireSignature`.

Si vous avez reçu un fichier `.pfx` (ancien certificat, PKI interne) : option (b), en définissant
`SPOKAPILOTE_SIGN_PFX` et `SPOKAPILOTE_SIGN_PFX_PASSWORD`. Gardez le `.pfx` **hors du dépôt Git**.

## 4. Azure Artifact Signing : étape par étape

1. Dans le [portail Azure](https://portal.azure.com), créez une ressource **Artifact Signing account** (région
   *West Europe* par exemple, offre *Basic*).
2. Dans ce compte : **Identity validation → New identity → Public**, au nom de votre entreprise. Attendez la validation
   (des justificatifs peuvent être demandés).
3. **Certificate profiles → Create → Public Trust**, en choisissant l'identité validée. Notez le **nom du compte**,
   le **nom du profil**, l'**URI du compte** (ex. `https://weu.codesigning.azure.net`) et le **sujet** du certificat.
4. **Access control (IAM)** du compte : donnez-vous le rôle **Artifact Signing Certificate Profile Signer**.
5. Sur le PC de construction, installez les outils clients et Azure CLI, puis connectez-vous :
   ```powershell
   winget install -e --id Microsoft.Azure.ArtifactSigningClientTools
   winget install -e --id Microsoft.AzureCLI
   az login
   ```
6. Indiquez le compte, au choix :
   - **par variables** (le plus simple, et la forme à utiliser en intégration continue) :
     ```powershell
     [Environment]::SetEnvironmentVariable("SPOKAPILOTE_SIGN_AZURE_ENDPOINT", "https://weu.codesigning.azure.net", "User")
     [Environment]::SetEnvironmentVariable("SPOKAPILOTE_SIGN_AZURE_ACCOUNT", "nom-du-compte", "User")
     [Environment]::SetEnvironmentVariable("SPOKAPILOTE_SIGN_AZURE_PROFILE", "nom-du-profil", "User")
     [Environment]::SetEnvironmentVariable("SPOKAPILOTE_SIGN_AZURE_PUBLISHER", "CN=Ma Société, O=Ma Société, L=Paris, C=FR", "User")
     ```
     Le script écrit lui-même un `metadata.json` temporaire (sans BOM) avec la liste d'exclusion ci-dessous.
   - **par fichier** : créez `metadata.json` **hors du dépôt** (ex. `%USERPROFILE%\SpokaPilote-signature\metadata.json`)
     et indiquez son chemin dans `SPOKAPILOTE_SIGN_AZURE_METADATA` :
     ```json
     {
       "Endpoint": "https://weu.codesigning.azure.net",
       "CodeSigningAccountName": "nom-du-compte",
       "CertificateProfileName": "nom-du-profil",
       "ExcludeCredentials": [
         "ManagedIdentityCredential", "WorkloadIdentityCredential", "SharedTokenCacheCredential",
         "VisualStudioCredential", "VisualStudioCodeCredential", "AzurePowerShellCredential",
         "AzureDeveloperCliCredential", "InteractiveBrowserCredential"
       ]
     }
     ```
   L'URI doit correspondre à la région du compte (sinon : erreur 403 ; le script prévient si elle n'a pas la forme
   `https://<région>.codesigning.azure.net`). La liste d'exclusion ne laisse que deux façons de se connecter :
   `az login` (Azure CLI) et les variables `AZURE_TENANT_ID` / `AZURE_CLIENT_ID` / `AZURE_CLIENT_SECRET`.
7. **Vérifiez** : `.\scripts\signing-check.ps1`, puis construisez : `.\scripts\build-installer.ps1` (le script affiche
   `Signature : Azure Artifact Signing (compte …)`).

La commande exécutée est celle de la documentation Microsoft
([Signing integrations](https://learn.microsoft.com/azure/artifact-signing/how-to-signing-integrations)) :

```text
signtool sign /fd SHA256 /tr http://timestamp.acs.microsoft.com /td SHA256 /dlib "<…>\Azure.CodeSigning.Dlib.dll" /dmdf "<…>\metadata.json" <fichiers>
```

Si les outils clients ne sont pas installés, le script télécharge la bibliothèque officielle (paquet NuGet
`Microsoft.ArtifactSigning.Client`) dans `packaging\deps` ; elle exige alors le runtime .NET 8 et Visual C++
Redistributable. Les certificats Azure ne sont valables que 3 jours : l'horodatage (automatique) garde les signatures
valides ensuite.

**Serveur de construction ou GitHub Actions** : créez une *App Registration* (ou une identité fédérée pour GitHub OIDC),
donnez-lui le rôle *Artifact Signing Certificate Profile Signer*, puis soit définissez `AZURE_TENANT_ID`,
`AZURE_CLIENT_ID`, `AZURE_CLIENT_SECRET` (secrets du dépôt), soit connectez-vous avec l'action `azure/login` (Azure
CLI) ; ajoutez les trois variables `SPOKAPILOTE_SIGN_AZURE_*` et lancez les scripts habituels. Microsoft propose aussi
l'action `azure/trusted-signing-action`, qui signe des fichiers déjà construits ; les scripts de SpokaPilote n'en ont
pas besoin (ils signent pendant la construction, désinstalleur compris).

## 5. Paquet MSIX hors Store

```powershell
.\scripts\build-store.ps1 -Arch all -Sign
```

L'éditeur déclaré dans le paquet doit être **exactement** le sujet du certificat : avec les options (a) et (b), le
script le reprend automatiquement ; avec Azure, définissez `SPOKAPILOTE_SIGN_AZURE_PUBLISHER` (ou passez
`-Publisher "CN=…, O=…, L=…, C=FR"`), visible dans le profil de certificat. Pour le Store, ne signez pas :
`.\scripts\build-store.ps1 -Arch all` (le Store signe lui-même).

## 6. SignPath (SignPath Foundation, gratuit pour les logiciels libres)

Avec SignPath, **la clé ne quitte jamais leur service** : la signature n'a pas lieu sur votre PC mais dans SignPath,
à la demande d'un workflow GitHub Actions dont SignPath vérifie l'origine (agents hébergés par GitHub, dépôt public,
contenu de l'artefact). Chaque demande est **approuvée à la main** par un « Approver » dans SignPath.

**Conditions de la SignPath Foundation** (à relire sur [signpath.org](https://signpath.org/terms)) : licence libre OSI
sans double licence commerciale (SpokaPilote : MIT), aucun composant propriétaire hors bibliothèques système, projet
maintenu et déjà publié, binaires issus d'une construction automatisée du dépôt, rôles d'équipe (auteurs, relecteurs,
approbateurs) avec authentification à deux facteurs, et une page **« Code signing policy »** sur le site du projet,
liée depuis l'accueil et la page de téléchargement, qui contient :

- la mention *« Free code signing provided by SignPath.io, certificate by SignPath Foundation »* ;
- les rôles et leurs membres ;
- un lien vers une politique de confidentialité, ou la déclaration que le programme ne transmet rien sans demande de
  l'utilisateur. SpokaPilote contacte d'office GitHub et les sites des constructeurs : liez donc
  [DONNEES-ET-RGPD.md](DONNEES-ET-RGPD.md), qui décrit précisément ces échanges.

L'éditeur affiché par Windows et par SmartScreen sera **« SignPath Foundation »**, pas votre nom. Pour un paquet MSIX
hors Store, l'éditeur du manifeste doit être le sujet de ce certificat.

**Choix du projet (décembre 2026)** : SignPath Foundation, seule option gratuite pour un particulier en France (Azure
Artifact Signing n'accepte que les entreprises de l'UE ayant trois ans d'existence, et les particuliers des États-Unis
et du Canada). Page publique exigée par la fondation : <https://spokator.github.io/SpokaPilote/signature.html>
(*Code signing policy*), liée depuis l'accueil, la page de téléchargement, les README et les notes de chaque Release.

**Ce qui est en place dans le dépôt** :

| Fichier | Rôle |
|---|---|
| `.github\workflows\release.yml` | **Release construite par GitHub Actions** (Actions → *Release* → *Run workflow*). Sans SignPath : installeurs et archives non signés, gardés en artefact du run (option *publier* pour créer la Release). Avec SignPath configuré : signature des programmes puis des installeurs, approuvée à la main, et publication refusée sans signature valide |
| `packaging\signpath\programmes.xml` | configuration d'artefact « programmes » : `SpokaPilote*.exe` et `SpokaPilote*.dll` de `app-x64\` et `app-arm64\` |
| `packaging\signpath\installeurs.xml` | configuration d'artefact « installeurs » : `SpokaPilote-Setup-*.exe`, `SpokaPilote-Installer-*-arm64.exe` |
| `build-installer.ps1 -SkipPublish`, `release.ps1 -SkipBuild` | reprennent les fichiers déjà construits (et signés par SignPath) au lieu de reconstruire |

Déroulé avec SignPath (deux passes, car Inno Setup compresse les fichiers et SignPath ne peut pas signer à l'intérieur) :

```text
tests → publish.ps1 (x64, arm64) → artefact → SignPath « programmes » (approbation) → dist\app-* signés
      → build-installer.ps1 -SkipPublish -RequireSignature → artefact → SignPath « installeurs » (approbation)
      → signing-check.ps1 -Path → release.ps1 -SkipBuild -RequireSignature
```

**Activer, une fois la candidature acceptée** :

1. Candidature sur [signpath.org/apply](https://signpath.org/apply), textes prêts : [CANDIDATURE-SIGNPATH.md](CANDIDATURE-SIGNPATH.md)
   (nom, prénom et adresse électronique du mainteneur :
   compte SignPath créé à son nom). Authentification à deux facteurs active sur GitHub et sur SignPath.
2. Dans SignPath : projet relié au *Trusted Build System GitHub.com*, application GitHub SignPath installée sur le dépôt ;
   configurations d'artefact `programmes.xml` et `installeurs.xml` importées avec ces slugs ; politique de signature
   « release-signing ».
3. Dans le dépôt GitHub : secret `SIGNPATH_API_TOKEN` ; variables `SIGNPATH_ORGANIZATION_ID`, `SIGNPATH_PROJECT_SLUG`,
   `SIGNPATH_POLICY_SLUG`. Le workflow *Release* signe dès lors automatiquement.
4. Lancer *Release* (brouillon la première fois), approuver les deux demandes dans SignPath, vérifier la Release (§ 7)
   avant de la rendre publique.

**Limites** : le désinstalleur `unins000.exe` n'est pas signé (Inno Setup le produit pendant la compilation et ne peut
le faire signer qu'en appelant `signtool` localement) ; chaque publication dépend de deux approbations manuelles.

## 7. Vérifier une version signée

Sur le PC de construction, avant publication, et par toute personne qui télécharge une version :

```powershell
# Signature intégrée valide, horodatée, organisation attendue (code de sortie 1 sinon) :
.\scripts\signing-check.ps1 -Path .\SpokaPilote-Setup-4.2.0.exe -ExpectedOrganization "Ma Société"
# Sans le dépôt :
Get-AuthenticodeSignature .\SpokaPilote-Setup-4.2.0.exe | Format-List Status, SignatureType, SignerCertificate, TimeStamperCertificate
```

Ce qu'il faut constater :

- `Status` **Valid** et `SignatureType` **Authenticode** (signature intégrée au fichier) ;
- le **signataire** : `O=` votre raison sociale (OV, EV, Azure) ou `SignPath Foundation` ;
- un **horodatage** (`TimeStamperCertificate` renseigné) : sans lui, la signature deviendrait invalide à l'expiration du
  certificat (3 jours avec Azure) ;
- l'**empreinte** du fichier égale à celle publiée par GitHub sur la page de la Release :
  `Get-FileHash .\SpokaPilote-Setup-4.2.0.exe -Algorithm SHA256`.

Dans l'Explorateur : clic droit → **Propriétés → Signatures numériques → Détails** (« Cette signature numérique est
valide », contre-signature présente). Avec les outils du SDK : `signtool verify /pa /tw /v <fichier>` (`/tw` signale une
signature non horodatée). Après installation, l'invite d'administration (UAC) affiche **Éditeur vérifié : …** au lieu
d'« Éditeur : inconnu ».

## 8. Essayer sans fournisseur

Un certificat auto-signé permet de vérifier que la chaîne fonctionne (il ne sert à rien pour SmartScreen). Le script
signe et vérifie ; il signale « certificat auto-signé non approuvé sur ce poste (test) », ce qui est normal :

```powershell
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=SpokaPilote Test" -CertStoreLocation Cert:\CurrentUser\My
$env:SPOKAPILOTE_SIGN_THUMBPRINT = $cert.Thumbprint     # pour ce terminal seulement
.\scripts\signing-check.ps1                             # signature d'un fichier d'essai
.\scripts\build-installer.ps1 -Arch x64 -SkipTests      # construction complète signée
Remove-Item Env:\SPOKAPILOTE_SIGN_THUMBPRINT
# suppression du certificat de test (Windows en place parfois une copie dans « Autorités intermédiaires »)
Get-ChildItem Cert:\CurrentUser -Recurse | Where-Object Thumbprint -eq $cert.Thumbprint | Remove-Item
```

N'importez jamais ce certificat dans les « Autorités de certification racines de confiance ».

## 9. En cas de problème

| Message | Cause probable |
|---|---|
| `Certificat … introuvable dans le magasin « Personnel »` | clé USB débranchée, ou empreinte mal recopiée |
| `n'a pas de clé privée sur ce poste` | certificat importé sans sa clé : réimportez le `.pfx`, ou branchez la clé USB |
| `Impossible d'ouvrir … .pfx` | mot de passe incorrect |
| `Plusieurs signatures configurées` | deux options définies (ex. une empreinte et un PFX) : n'en gardez qu'une |
| `Signature exigée … mais aucune signature n'est configurée` | `-RequireSignature` ou `SPOKAPILOTE_SIGN_REQUIRED=1` sans variable de signature (ou terminal pas rouvert) |
| `La signature a échoué` après deux tentatives | serveur d'horodatage indisponible : réessayez, ou changez `SPOKAPILOTE_SIGN_TIMESTAMP` (ex. `http://timestamp.sectigo.com`) |
| Azure : `définissez aussi SPOKAPILOTE_SIGN_AZURE_…` | une des trois variables Azure manque |
| Azure : `CredentialUnavailableException`, `401` | ni `az login` ni `AZURE_TENANT_ID` / `AZURE_CLIENT_ID` / `AZURE_CLIENT_SECRET` |
| Azure : `403` | URI de région, nom du compte / du profil, ou rôle *Certificate Profile Signer* manquant |
| Azure : signtool échoue sans message | runtime .NET 8 absent : installez les outils clients (§ 4, étape 5) |
| `release.ps1` : `… certificat auto-signé : publication annulée` | `-RequireSignature` refuse un certificat de test |
| `-UseExistingOutput` : `Fichiers non signés ou non horodatés` | les programmes de `dist\app-<arch>` n'ont pas été remplacés par ceux signés par SignPath |
