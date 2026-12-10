# Publier SpokaPilote sur le Microsoft Store

Le Store signe gratuitement le paquet MSIX : plus d'avertissement SmartScreen, mises à jour automatiques, installation
en un clic (ou `winget install 9NMM4NTB8H29 --source msstore`).

| | |
|---|---|
| Produit réservé | **SpokaPilote**, Store ID `9NMM4NTB8H29` |
| `Package/Identity/Name` | `Spokator.SpokaPilote` |
| `Package/Identity/Publisher` | `CN=1FBF4454-E4DA-41D2-BBA3-8C9433B84CE4` |
| `Package/Properties/PublisherDisplayName` | `Spokator` |
| Nom de famille du paquet (PFN) | `Spokator.SpokaPilote_yys3fqva6g0jc` |
| Fiche | <https://apps.microsoft.com/detail/9NMM4NTB8H29> · `ms-windows-store://pdp/?productid=9NMM4NTB8H29` |

## 1. L'édition Microsoft Store en bref

SpokaPilote détecte qu'il tourne depuis un paquet MSIX (identité de paquet du processus, `GetCurrentPackageFullName`) ;
`spokapilote config show`, le diagnostic et *Paramètres › À propos* affichent l'édition (`store`, `installer` ou
`portable`). Dans l'édition Store :

| | Édition Store | Édition classique (installeur) |
|---|---|---|
| Mises à jour | **par le Store uniquement** (règle du Store) : aucune vérification sur GitHub, aucun installeur lancé ; *À propos* propose « Ouvrir dans le Store » ; `self-update` l'explique (code 0) ; tâche distante « mise à jour » : succès « mise à jour gérée par le Microsoft Store » | par SpokaPilote (GitHub, console ou dossier interne, empreinte vérifiée) |
| Maintenance planifiée, agent de la console | **non disponibles** (explication + lien vers l'édition classique) | tâches SYSTEM `\SpokaPilote\…` |
| Données sans élévation | `%LocalAppData%\Packages\Spokator.SpokaPilote_yys3fqva6g0jc\LocalCache\Local\SpokaPilote` (supprimé avec l'application) | `%LocalAppData%\SpokaPilote` |
| Données en administrateur | `%ProgramData%\SpokaPilote`, protégé (DataProtection) | idem |
| Relance en administrateur | activation de l'application du paquet (`shell:AppsFolder\…!SpokaPilote`, capacité `allowElevation`) | exécutable |

**Pourquoi pas de tâche planifiée ?** Le Store installe le paquet pour chaque utilisateur dans
`C:\Program Files\WindowsApps\Spokator.SpokaPilote_<version>_<arch>__yys3fqva6g0jc`, dossier remplacé à chaque mise à
jour : une tâche SYSTEM qui lancerait cet exécutable se casserait à la mise à jour suivante, et SYSTEM n'a pas accès aux
alias d'exécution (`spokapilote.exe`) d'un utilisateur. Il n'existe pas de mécanisme robuste pour un paquet du Store
(un service Windows empaqueté est un « NT service » que la politique 10.1.5 du Store exclut). Les parcs utilisent donc
l'installeur classique ([DEPLOIEMENT-ENTREPRISE.md](DEPLOIEMENT-ENTREPRISE.md)) ; les deux éditions peuvent cohabiter et
partagent `%ProgramData%\SpokaPilote`. Le contrôle porte aussi sur le chemin : un exécutable de `WindowsApps` lancé
directement (sans identité de paquet) ne peut pas non plus créer de tâche.

**Fichiers et registre d'une application empaquetée** (vérifié sur Microsoft Learn :
[Understanding how packaged desktop apps run on Windows](https://learn.microsoft.com/windows/msix/desktop/desktop-to-uwp-behind-the-scenes),
[Flexible virtualization](https://learn.microsoft.com/windows/msix/desktop/flexible-virtualization)) :
- ce qu'une application empaquetée crée sous `%LocalAppData%` est rangé par Windows dans le dossier privé du paquet,
  invisible des autres programmes (l'Explorateur compris) et supprimé avec le paquet. SpokaPilote écrit donc directement
  dans ce dossier réel (`…\LocalCache\Local\SpokaPilote`) : « Ouvrir le dossier » montre bien les rapports et journaux ;
- les écritures hors d'AppData et du paquet ne sont **pas** virtualisées (« allowed if the user has permissions ») :
  `%ProgramData%\SpokaPilote` des exécutions élevées est le vrai dossier, protégé comme dans l'édition classique
  (propriétaire Administrateurs, DACL protégée, utilisateurs en lecture seule) ; historique, sauvegardes et annulation
  fonctionnent de la même façon ;
- HKCU serait virtualisé, HKLM ne l'est pas (écriture possible en administrateur) : SpokaPilote n'écrit dans aucun des
  deux ;
- les outils système lancés par SpokaPilote (pnputil, DISM, schtasks, msiexec) héritent du contexte du paquet et voient
  les mêmes fichiers ; pnputil installe dans le magasin de pilotes de Windows, hors de toute virtualisation.

Aucune option de virtualisation n'est nécessaire : ni `desktop6:FileSystemWriteVirtualization`, ni la capacité
restreinte `unvirtualizedResources` (qui laisserait des fichiers après la désinstallation).

**Désinstallation** : Windows retire l'application, l'alias `spokapilote` et le dossier de l'utilisateur
(`%LocalAppData%\Packages\Spokator.SpokaPilote_yys3fqva6g0jc`). Restent, comme pour toute application qui a travaillé
en administrateur : `%ProgramData%\SpokaPilote` (configuration, historique, sauvegardes de pilotes, journaux du poste —
partagés avec l'édition classique si elle est installée) et, bien sûr, les pilotes installés. Pour tout effacer :
supprimer `%ProgramData%\SpokaPilote` dans une console administrateur.

## 2. Construire le paquet à soumettre

```powershell
.\scripts\build-store.ps1 -Arch all
# identique à :
.\scripts\build-store.ps1 -Arch all -IdentityName Spokator.SpokaPilote -Publisher "CN=1FBF4454-E4DA-41D2-BBA3-8C9433B84CE4" -PublisherDisplayName Spokator
```

Résultat dans `dist-store\` :

| Fichier | Usage |
|---|---|
| `SpokaPilote-<version>.msixbundle` | **le fichier à soumettre** : x64 et ARM64 réunis, Windows installe la bonne architecture |
| `SpokaPilote-<version>-x64.msix`, `SpokaPilote-<version>-arm64.msix` | paquets séparés (essais) |

- **Non signé** : c'est voulu, le Store signe le paquet.
- **Version** : celle de `Directory.Build.props` suivie de `.0` (le Store réserve le 4ᵉ nombre) ; elle doit augmenter à
  chaque soumission. Le script refuse une version qui n'a pas trois nombres.
- **Visuels** : `packaging\Assets` (générés par `tools\make-assets.ps1`) à toutes les échelles (100, 125, 150, 200,
  400 %) et icône aux tailles 16 à 256 px avec et sans plaque, indexés dans `resources.pri` par makepri.
- **Langues** : `fr-FR` (par défaut) et `en-US` ; descriptions du manifeste dans `packaging\Strings\<langue>\Resources.resw`.
- **Windows** : `MinVersion` 10.0.17763.0 (Windows 10 1809), `MaxVersionTested` 10.0.26200.0 (Windows 11 25H2).
- Le script vérifie la présence de `SpokaPilote.App.exe` et `spokapilote.exe` (alias `spokapilote`), l'absence du
  fichier témoin du mode portable, et que l'index des ressources contient chaque visuel et chaque texte dans les deux
  langues. Outils : paquet NuGet `Microsoft.Windows.SDK.BuildTools` (makeappx, makepri, signtool), aucun SDK à installer.

## 3. Tester avant de soumettre (jamais sur le poste de travail)

```powershell
.\scripts\build-store.ps1 -Arch all -TestSign
```
Le script crée un certificat de test dont le sujet est l'éditeur (`CN=1FBF4454-…`) dans `Cert:\CurrentUser\My`, signe
les paquets et exporte `dist-store\SpokaPilote-test.cer`. **Sur une machine de test** (VM) : importez le `.cer` dans
`Ordinateur local → Personnes autorisées` (`Import-Certificate … -CertStoreLocation Cert:\LocalMachine\TrustedPeople`),
puis `Add-AppxPackage SpokaPilote-<version>.msixbundle`. Le paquet de test a la même famille que celui du Store : retirez
-le (`Remove-AppxPackage`) avant d'installer la version du Store.

À vérifier : l'application démarre ; `spokapilote --version` et `spokapilote scan` par l'alias ; `config show` indique
« édition Microsoft Store » ; `self-update` renvoie vers le Store ; `schedule enable` / `agent enable` refusent ;
`health` en administrateur protège `%ProgramData%\SpokaPilote` ; la relance en administrateur garde l'édition Store.
La recette faite pour la 4.2.1 est résumée en fin de document.

Après les essais, sur le poste de construction : supprimez le certificat de test (magasin personnel et sa copie
éventuelle dans « Autorités intermédiaires ») :
`Get-ChildItem Cert:\CurrentUser -Recurse | Where-Object Subject -eq "CN=1FBF4454-E4DA-41D2-BBA3-8C9433B84CE4" | Remove-Item`.

## 4. Soumission dans Partner Center

1. **Applications et jeux → SpokaPilote → Démarrer la soumission.**
2. **Tarification et disponibilité** : gratuit ; tous marchés (ou France / francophonie d'abord) ; visibilité publique.
3. **Propriétés** : catégorie **Utilitaires et outils** (sous-catégorie *Outils de PC* / *Utilitaires*) ;
   **URL de politique de confidentialité obligatoire** (application Win32, politique 10.5.1) :
   <https://spokator.github.io/SpokaPilote/confidentialite.html> (détail :
   [DONNEES-ET-RGPD.md](DONNEES-ET-RGPD.md)) ; site web et contact du support : la page du projet et ses tickets GitHub.
4. **Classification par âge** : questionnaire IARC (utilitaire, aucun contenu, aucun échange entre utilisateurs) → 3+.
5. **Packages** : téléversez `dist-store\SpokaPilote-<version>.msixbundle`. Partner Center vérifie l'identité
   (nom, éditeur, nom d'éditeur affiché) : elle correspond aux valeurs réservées.
6. **Fiche Store, en français ET en anglais** (les deux langues déclarées par le paquet, politique 10.7) : description,
   fonctionnalités, captures (`.\scripts\build-store.ps1 -Screenshots` ou `.\scripts\screenshots.ps1 -Lang en`,
   fichiers `store-*.png` 1600 × 900, nom du PC remplacé par « PC-DEMO »), logo `packaging\Assets\StoreListing300.png`.
   Première phrase de la description (politique 10.1.1 et 10.2.4) : *« Utilitaire de pilotes : analyse le PC et installe,
   à votre demande, les pilotes de Windows Update, du Microsoft Update Catalog et des constructeurs (Dell, HP, Lenovo,
   Surface, NVIDIA). Sans lien avec ces sociétés. »* En anglais : *“Driver utility: scans your PC and, when you
   ask, installs drivers from Windows Update, the Microsoft Update Catalog and PC/chip manufacturers (Dell, HP, Lenovo,
   Surface, NVIDIA). Not affiliated with these companies.”* Pas de logo de constructeur dans les captures (politique 11.2).
7. **Options de soumission → Capacités restreintes** : textes ci-dessous (§ 5).
8. **Options de soumission → Notes pour la certification** : texte ci-dessous (§ 6).
9. Soumettre. La certification prend généralement de quelques heures à quelques jours ; les capacités restreintes
   peuvent l'allonger.

## 5. Justification des capacités restreintes (à coller)

> **runFullTrust** — SpokaPilote is a desktop driver-management utility (WPF app + command line). It needs full trust
> to inventory hardware through WMI, query Windows Update through the Windows Update Agent API, and call the Windows
> in-box tool pnputil.exe to add signed driver packages to the Windows driver store.
>
> **allowElevation** — Installing a device driver is a system operation that requires administrator rights. The app
> always starts without elevation (asInvoker): scanning, searching and reports work for a standard user. Elevation is
> requested through the standard UAC prompt only when the user explicitly clicks "Restart as administrator" / "Install"
> (or runs the command-line tool from an administrator console). Only digitally signed drivers from Microsoft (Windows
> Update, Microsoft Update Catalog) and from PC manufacturers' official catalogs are installed, after their signature and
> hash are verified; a system restore point and a backup of replaced drivers are made first, and every installation can
> be rolled back from the History page.

Version française (pour mémoire) : *runFullTrust* — application de bureau de gestion de pilotes : inventaire WMI, API
Windows Update Agent, outil Windows pnputil. *allowElevation* — l'installation d'un pilote exige les droits
administrateur ; l'application démarre toujours sans élévation et ne demande l'élévation UAC qu'à l'action explicite de
l'utilisateur ; seuls des pilotes signés de Microsoft et des constructeurs sont installés, après vérification, avec
point de restauration, sauvegarde et annulation possible.

## 6. Notes pour la certification (à coller, anglais puis français)

> **How to test (no account, no admin needed).** No sign-in or test account is required: SpokaPilote has no account and
> no server dependency. Launch SpokaPilote from Start: the Home page shows "Analyser ce poste" / "Scan this PC" (the UI
> follows the Windows language, French or English; Settings › Language switches it). The scan runs WITHOUT administrator
> rights and installs nothing: it inventories the devices, then lists missing and outdated drivers from Windows Update and
> from the PC manufacturer's official catalog. Pages: Home, Drivers, Devices, History, Tools, Settings. The command line
> is available as `spokapilote` in any terminal (`spokapilote --version`, `spokapilote scan`). On a virtual machine the
> list of proposed drivers may be short or empty: that is expected (virtual hardware).
>
> **What elevation is for.** Only installing drivers (or rolling back an installation) requires administrator rights. The
> app never elevates by itself: the "Restart as administrator" button — also offered when a non-elevated user clicks
> "Install" — shows the standard UAC prompt. No driver is ever installed without an explicit user action (select drivers,
> click Install, confirm UAC); before installing, the app creates a restore point and backs up the drivers it replaces,
> and the History page can undo an installation.
>
> **What gets installed.** Device drivers only — the declared core function of the product — downloaded from official
> sources (Windows Update / Microsoft Update Catalog, and the official catalogs of Dell, HP, Lenovo, Microsoft Surface,
> NVIDIA), each verified (digital signature, published hash) before installation. SpokaPilote does not install
> any driver or NT service for itself, does not depend on one, and installs no other software. BIOS/firmware updates are
> only reported by default; they are offered only if the user turns on "Also offer BIOS and firmware updates" in Settings,
> and then require an extra confirmation.
>
> **Updates.** The Store edition is updated by the Microsoft Store only: it never downloads or runs its own installer
> (Settings › About shows "updates are installed by the Microsoft Store" and an "Open in the Store" button).
>
> **Optional enterprise features.** The central console (self-hosted by companies, optional) and the driver repository
> share are not needed for testing; scheduled maintenance and the remote agent are not available in the Store edition
> (they require the classic enterprise installer) and the app explains it.

> **Comment tester (ni compte, ni droits administrateur).** Aucun compte ni compte de test n'est nécessaire : SpokaPilote
> n'a pas de compte et ne dépend d'aucun serveur. Lancez SpokaPilote depuis Démarrer : l'Accueil propose « Analyser ce
> poste ». L'analyse fonctionne SANS droits administrateur et n'installe rien : inventaire des périphériques, puis pilotes
> manquants et mises à jour depuis Windows Update et le catalogue officiel du constructeur. La ligne de commande est
> disponible dans tout terminal (`spokapilote --version`, `spokapilote scan`). Sur une machine virtuelle, la liste peut
> être courte ou vide : c'est normal (matériel virtuel).
>
> **À quoi sert l'élévation.** Seule l'installation de pilotes (ou l'annulation d'une installation) exige les droits
> administrateur. L'application ne s'élève jamais d'elle-même : le bouton « Relancer en administrateur » — proposé aussi
> quand un utilisateur non élevé clique sur « Installer » — affiche l'invite UAC standard. Aucun pilote n'est installé sans
> action explicite de l'utilisateur (choix des pilotes, « Installer », invite UAC) ; avant l'installation, un point de
> restauration et une sauvegarde des pilotes remplacés sont faits, et la page Historique permet d'annuler.
>
> **Ce qui est installé.** Uniquement des pilotes de périphériques — la fonction déclarée du produit — téléchargés depuis
> les sources officielles (Windows Update / Microsoft Update Catalog et catalogues officiels de Dell, HP, Lenovo,
> Microsoft Surface et NVIDIA) et vérifiés (signature numérique, empreinte publiée) avant installation.
> SpokaPilote n'installe aucun pilote ni service NT pour lui-même, n'en dépend pas, et n'installe aucun autre logiciel. Le
> BIOS et les firmwares sont seulement signalés par défaut ; ils ne sont proposés que si l'utilisateur coche « Proposer
> aussi les mises à jour de BIOS et de firmware » dans les Paramètres, avec une confirmation supplémentaire.
>
> **Mises à jour.** L'édition Store est mise à jour uniquement par le Microsoft Store : elle ne télécharge ni ne lance
> jamais son propre installeur (*Paramètres › À propos* l'indique, bouton « Ouvrir dans le Store »).
>
> **Fonctions d'entreprise facultatives.** La console centrale (hébergée par l'entreprise, facultative) et le partage de
> pilotes ne sont pas nécessaires au test ; la maintenance planifiée et l'agent ne sont pas disponibles dans l'édition
> Store (ils demandent l'installeur classique d'entreprise) et l'application l'explique.

## 7. Risques au regard des Microsoft Store Policies (version 7.20 du 15/09/2026)

| Politique | Risque pour SpokaPilote | Réponse (fiche, notes, produit) |
|---|---|---|
| **10.6** Capacités ; *allowElevation* « soumise à approbation selon des critères stricts » | **Principal risque** : refus de la capacité | Justification § 5 ; démarrage toujours sans élévation, élévation uniquement à l'action de l'utilisateur, testable sans droits (§ 6). Si la capacité est refusée, l'édition Store ne pourrait plus qu'analyser : il faudrait alors la présenter comme telle ou renoncer au Store. |
| **10.1.5** acquisition d'extensions « excluant les pilotes non Microsoft et les services NT » ; **10.2.3** pas d'installation de « logiciel secondaire » non développé par l'éditeur | Un examinateur peut assimiler les pilotes des constructeurs (Dell, HP, Lenovo, NVIDIA) à ces logiciels | Les pilotes sont la **fonction déclarée** du produit, pas des extensions de l'application : le dire dès la première phrase de la description et dans les notes ; installation seulement à la demande, sources officielles, signatures vérifiées ; aucun autre logiciel proposé. |
| **10.2.4** dépendance à un pilote ou service NT non Microsoft | Aucune : SpokaPilote n'installe ni pilote ni service pour lui-même | Le dire dans les notes (fait). |
| **10.2.2** code dynamique | Catalogues téléchargés (données) ; installeurs des constructeurs lancés (paquets Dell/HP/Lenovo/NVIDIA signés) | Conforme à la fonction décrite ; commandes des constructeurs validées, signature vérifiée ; aucun script distant exécuté. |
| **10.2.5 / mises à jour** | Une auto-mise à jour hors Store serait refusée | Désactivée dans l'édition Store (vérifié en VM). |
| **11.3.2** risque de dommage (matériel) | Un mauvais pilote ou un BIOS peut rendre un PC instable | Point de restauration, sauvegarde, annulation ; liste de pilotes connus pour provoquer des écrans bleus bloquée ; BIOS jamais installé par défaut. |
| **10.1.1 / 11.2** représentation, marques | Noms Dell, HP, Lenovo, NVIDIA, Microsoft cités | Citer comme sources, mention « sans lien avec ces sociétés », aucun logo de tiers. |
| **10.5.1** politique de confidentialité | Obligatoire (application Win32) | URL § 4 ; aucune donnée personnelle envoyée à l'éditeur ; la console facultative est hébergée par l'entreprise elle-même. |
| **10.7** localisation | Paquet déclaré en `fr-FR` et `en-US` | Fiche dans les deux langues ; l'interface suit la langue de Windows. |
| **10.3** testable | Matériel virtuel des testeurs : peu de pilotes proposés | Expliqué dans les notes ; aucun compte, aucun serveur requis. |
| **10.2.7** désinstallation propre | `%ProgramData%\SpokaPilote` (exécutions élevées) reste après la désinstallation | Documenté (§ 1) ; à mentionner sur la page de support. |
| **10.14** type de compte | Éditeur « Spokator » | Compte adapté si le nom évoque une entreprise (déjà 3 applications publiées). |

## Distribution hors Store (MSIX signé par vous)

Avec votre propre certificat de signature de code ([SIGNATURE.md](SIGNATURE.md)) :

```powershell
.\scripts\build-store.ps1 -Arch all -Sign
```

L'éditeur du paquet est alors le sujet de votre certificat (Windows l'exige). Ce paquet est aussi une « édition Store »
pour SpokaPilote (identité de paquet) : mises à jour par votre outil de déploiement, pas de tâche planifiée.

## Installeur classique (hors Store)

`.\scripts\build-installer.ps1` produit `dist\SpokaPilote-Setup-<version>.exe` (x64) et
`dist\SpokaPilote-Installer-<version>-arm64.exe`, signés dès qu'une signature est configurée ([SIGNATURE.md](SIGNATURE.md)).
C'est l'édition des parcs ([DEPLOIEMENT-ENTREPRISE.md](DEPLOIEMENT-ENTREPRISE.md)).

## Recette de l'édition Store (4.2.1, VM Hyper-V Windows 11)

30/11/2026, VM « SpokaPilote-Test » (Windows 11 Entreprise 10.0.26300, instantané « Windows propre », restauré et
arrêtée à la fin) ; lot `SpokaPilote-4.2.1.msixbundle` signé par `-TestSign`, certificat dans
`LocalMachine\TrustedPeople`, `Add-AppxPackage` par le compte `spoka` (administrateur ; essais non élevés par une tâche
interactive de niveau limité).

| Vérification | Résultat |
|---|---|
| Installation du lot | OK : `Spokator.SpokaPilote_4.2.1.0_x64__yys3fqva6g0jc` (architecture x64 choisie dans le lot), famille `Spokator.SpokaPilote_yys3fqva6g0jc` ; une seule entrée dans le menu Démarrer (la CLI n'y figure pas) ; alias `spokapilote.exe` créé |
| `spokapilote --version` (alias, sans élévation) | `4.2.1`, code 0 |
| `config show` | `Édition : édition Microsoft Store (paquet …) [store]` ; données utilisateur `…\Packages\Spokator.SpokaPilote_yys3fqva6g0jc\LocalCache\Local\SpokaPilote` ; source des mises à jour « Microsoft Store » |
| `spokapilote scan` (sans élévation) | analyse complète en 36 s (Windows Update, Microsoft Update Catalog), 60 périphériques, rien installé ; écritures dans `…\LocalCache\Local\SpokaPilote` (Cache, Logs, Reports), visibles hors du paquet ; rien dans `%LocalAppData%\SpokaPilote` ni dans `%ProgramData%` ; pas de double redirection |
| Interface, sans élévation (`--screenshot --scan` dans le contexte du paquet) | 12 captures, fermeture normale ; journal : « Interface démarrée : édition Microsoft Store …, sans élévation » ; *Outils* : maintenance et agent remplacés par l'explication et « Déploiement sur un parc » ; *À propos* : « Édition Microsoft Store : les mises à jour sont installées par le Microsoft Store » + « Ouvrir dans le Store » |
| Activation réelle (`shell:AppsFolder\…!SpokaPilote`) | démarre depuis `C:\Program Files\WindowsApps\…`, édition Store reconnue |
| Relance en administrateur (runas sur `shell:AppsFolder\…!SpokaPilote`, depuis le contexte du paquet) | interface élevée, **édition Store conservée** (« …, élevée ») ; l'alias lancé en runas aussi (`config show` élevé : édition Store, `C:\ProgramData\SpokaPilote`) |
| `self-update`, `self-update --check` | message « mises à jour installées par le Microsoft Store » + lien `ms-windows-store://pdp/?productid=9NMM4NTB8H29`, **code 0**, aucune requête GitHub |
| `schedule enable`, `agent enable` (sans élévation, en administrateur, et par le chemin de l'exe dans WindowsApps) | refusés avec l'explication et le lien, code 1 ; aucune tâche `\SpokaPilote\` créée |
| `health` en administrateur | `%ProgramData%\SpokaPilote` réel (non virtualisé) : propriétaire Administrateurs, DACL protégée, SYSTEM/Administrateurs contrôle total, Utilisateurs lecture ; `Cache` et `Work` privés (SYSTEM et Administrateurs seulement) ; Backups, History, Logs, Reports créés |
| Diagnostic (non élevé et élevé) | archive créée ; `systeme.txt` : « Édition : édition Microsoft Store (paquet …) [store] » |
| pnputil dans le contexte du paquet (élevé, `/enum-drivers` seulement) | fonctionne (paquets oemNN.inf listés) ; aucun pilote installé pendant la recette |
| Désinstallation (`Remove-AppxPackage`) | paquet, alias, dossier d'installation et `%LocalAppData%\Packages\Spokator.SpokaPilote_yys3fqva6g0jc` supprimés ; **reste** `C:\ProgramData\SpokaPilote` (Backups, Cache, History, Logs, Reports, Work, .protection) — voir § 1 |

Constat utile : sur Windows 11, un exécutable du paquet lancé directement par son chemin (`C:\Program Files\WindowsApps\…\spokapilote.exe`)
reçoit lui aussi l'identité du paquet (édition Store reconnue). Le refus des tâches planifiées par le chemin reste une
seconde barrière. Non testé en VM : la tâche distante `self-update` (aucune console dans la VM ; couverte par le code et
le message commun), l'ARM64 (aucune machine ARM64), WACK (non installé ; à passer par Partner Center).

## Historique de certification

- **30/11/2026** : première soumission. Paquet refusé à l'envoi (« headless app » : la ligne de commande était une seconde
  application invisible) ; corrigé en alias d'exécution de l'application principale.
- **01/12/2026** : SpokaPrint ayant vu `allowElevation` refusée (politique 10.6.3), certification de SpokaPilote annulée et
  resoumise le jour même avec la justification détaillée ci-dessous, avant tout verdict.
- Si le refus est confirmé : retirer `allowElevation` et faire réaliser les opérations administrateur par un outil
  système lancé avec l'invite UAC (pnputil, PowerShell), ou présenter l'édition Store comme analyse seule.

Champ « Why do you need allowElevation » (500 caractères max) :

> Windows reserves driver installation to administrators (pnputil /add-driver, Windows Update Agent install, restore points): no less-privileged API exists. The app runs asInvoker; scan, download and hash/signature checks run unelevated. UAC is requested only when the user clicks Install or undoes an installation. Restore point, backup and rollback for every install. Full details and our assurance statement in the certification notes. Support: https://github.com/Spokator/SpokaPilote/issues

Ajout aux notes de certification (page « Additional Testing Information ») :

```text
ALLOWELEVATION - EXPANDED JUSTIFICATION
1. Why it is required. Installing a device driver is the product's core function, and Windows reserves it to administrators: adding a package to the driver store (pnputil /add-driver /install), installing a driver update through the Windows Update Agent API, running a manufacturer's signed driver package, creating the System Restore point and exporting the drivers that will be replaced (pnputil /export-driver). There is no less-privileged Windows API for any of these.
2. Alternatives explored. (a) Unelevated: Windows denies all of the above. (b) Relying on Windows Update alone: it cannot target a missing driver from the PC manufacturer's catalog, which is why users turn to unsafe "driver updater" sites. (c) A background NT service or SYSTEM scheduled task: rejected for the Store edition (none is installed), as it would be a permanent elevated component. (d) On-demand elevation of the app through the standard UAC prompt is the least privileged working option, and the user approves every elevation.
3. Least privilege. The app runs asInvoker. Scan, search, download and verification all run unelevated. Elevation is requested only when the user selects drivers and clicks "Install" (or undoes an installation from History) and accepts "Restart as administrator"; never at startup, never in the background.
4. Safeguards. HTTPS only, official hosts only (Windows Update, Microsoft Update Catalog, Dell, HP, Lenovo, Microsoft Surface, NVIDIA). Each file must match its published hash and carry a valid digital signature from an approved publisher; the driver must declare the device's exact hardware ID, architecture and Windows version. Manufacturer command lines are validated: only the downloaded installer or files from its own package can run. Drivers known to cause blue screens are blocked; BIOS updates are never offered by default. A restore point and a backup come before every installation, and every installation can be undone. When elevated, %ProgramData%\SpokaPilote is restricted to administrators so a standard user cannot plant files for the elevated process.
5. What is written while elevated: the Windows driver store and device configuration (pnputil, Windows Update Agent, signed manufacturer driver packages), a System Restore point, and %ProgramData%\SpokaPilote (logs, cache, driver backups, history). Nothing else.
6. Assurance. We, Spokator, confirm that allowElevation is and will be used only to install, back up and roll back device drivers at the user's explicit request, writing only to the locations in point 5. No telemetry, no ads, no other software installed. Support: https://github.com/Spokator/SpokaPilote/issues - website: https://spokator.github.io/SpokaPilote/
```
- **07/12/2026** : deuxième refus, politique 10.6.3 : `allowElevation` de nouveau refusée malgré la justification détaillée.
  Microsoft Learn (« Prepare to package a desktop application ») l'écrit sans ambiguïté : *« apps that require elevation
  for any part of their functionality won't be accepted into the Store »*. Installer un pilote ou une imprimante exige
  toujours les droits administrateur : l'édition Store complète n'est donc pas publiable. Lancer `pnputil` ou PowerShell
  avec l'invite UAC depuis le paquet resterait une fonctionnalité qui exige l'élévation (même règle). Soumissions
  laissées en brouillon dans Partner Center ; décision à prendre : édition Store « analyse seule », ou abandon du Store
  au profit de l'installeur classique signé + winget.
