# Données personnelles et RGPD

Ce document est destiné au **délégué à la protection des données (DPO)** et au responsable de la sécurité d'une
organisation qui déploie SpokaPilote. Il décrit, composant par composant, **ce qui est collecté, où c'est stocké, ce qui
est transmis et à qui, combien de temps c'est conservé** et comment répondre à une demande d'accès ou d'effacement. Il
décrit la version **4.1.0** de SpokaPilote, de la console centrale (SpokaPilote Server) et de SpokaPrint ; les noms de
réglages et de variables sont ceux du code.

> Les indications juridiques (base légale, registre, information des personnes) sont des **pistes de réflexion**, pas un
> avis juridique : la qualification finale appartient à votre DPO.

**L'essentiel**

- SpokaPilote est un logiciel **installé et exploité par votre organisation**. L'éditeur n'opère aucun service en ligne :
  il ne reçoit **aucune donnée** de vos postes ni de votre console. **Aucune télémétrie**, aucune mesure d'audience.
- Les postes ne parlent qu'à trois catégories de destinataires : les **sites officiels des constructeurs** (téléchargement
  de catalogues et de pilotes, sans identifiant de poste ni d'utilisateur), **GitHub** (mises à jour de SpokaPilote et
  liste de référence des pilotes dangereux, sans identifiant) et **la console de votre organisation**, si vous en
  installez une.
- La console stocke l'**inventaire du parc** (nom, numéro de série, modèle, périphériques, dernière adresse IP de chaque
  poste), les **comptes des techniciens** et un **journal d'audit**. Aucun nom d'utilisateur Windows n'est collecté.
- La base de la console (SQLite) **n'est pas chiffrée** par SpokaPilote : chiffrez le disque ou le volume qui la porte.
- Plusieurs données n'ont **pas de durée de conservation automatique** (postes qui continuent d'envoyer leurs rapports,
  journaux locaux des postes, comptes) : voir § 7 et § 10.

---

## 1. Vue d'ensemble des flux

| Depuis | Vers | Quoi | Données personnelles ? |
|---|---|---|---|
| Poste | Sites officiels des constructeurs (Microsoft, Dell, HP, Lenovo, Intel, AMD, NVIDIA) | Requêtes de catalogue (identifiants matériels, modèle) et téléchargement de pilotes | Adresse IP publique du site (en général la passerelle de l'organisation), User-Agent `SpokaPilote/0.1 (Windows NT 10.0; Win64; x64)` ; aucun nom de poste, numéro de série ni utilisateur |
| Poste | GitHub (`api.github.com`, `github.com`, `raw.githubusercontent.com`) | Vérification de mise à jour, téléchargement de l'installeur, liste de référence des pilotes dangereux | Adresse IP publique, User-Agent avec la version ; aucun identifiant |
| Poste | Console de l'organisation (si configurée) | Rapport d'analyse complet, résultats des actions à distance, demande de politique | **Oui** : nom du poste, identifiant machine, numéro de série, périphériques… (§ 3.2) |
| Console | Sites officiels des constructeurs (cache de pilotes, § 12 de [CONSOLE-CENTRALE.md](CONSOLE-CENTRALE.md#12-cache-de-pilotes)) | Mêmes requêtes que les postes, faites une fois pour tout le parc | Adresse IP de la console ; aucun nom de poste ni adresse IP de poste |
| Console | Serveur SMTP et webhooks configurés par vous (Teams, Slack, Discord…) | Alertes | **Oui** : noms de postes, modèles, numéros de série (§ 3.3.5) |
| Console (profil `https`) | Let's Encrypt | Obtention du certificat TLS | Nom de domaine de la console |
| SpokaPrint | Imprimantes du réseau local, console (lecture du profil), GitHub (mises à jour), Microsoft Update Catalog | § 3.4 | Voir § 3.4 |

L'éditeur (projet open source Spokator/SpokaPilote) **n'est destinataire d'aucun flux**. GitHub n'est qu'un canal de
distribution public, interrogé comme un site de téléchargement (§ 5).

---

## 2. Rôles

- **Responsable de traitement** : l'organisation qui installe SpokaPilote et, le cas échéant, sa console. Elle choisit
  les postes équipés, l'hébergement de la console, les comptes et les durées de conservation.
- **Sous-traitant** : aucun du fait de SpokaPilote. Si la console est hébergée chez un prestataire (VPS, infogérance),
  ce prestataire est un sous-traitant de l'organisation au titre de l'hébergement : à traiter dans votre contrat avec lui.
- **Éditeur** : ne reçoit, n'héberge et ne traite aucune donnée de l'organisation ; il ne peut pas accéder à une console.

---

## 3. Données traitées, composant par composant

### 3.1 SpokaPilote sur les postes (stockage local)

Dossier de données : `%ProgramData%\SpokaPilote` (version installée ; modifiable par SYSTEM et les Administrateurs,
lisible par les utilisateurs du poste), `%LocalAppData%\SpokaPilote` pour une interface lancée sans élévation,
`<clé>\SpokaPilote\Data\Postes\<NOM>_<identifiant>` en mode portable, ou le dossier désigné par `SPOKAPILOTE_HOME`.

| Élément | Emplacement | Contenu pouvant être personnel | Conservation |
|---|---|---|---|
| Journal quotidien `spokapilote-AAAAMMJJ.log` | `Logs\` | nom du poste, périphériques, pilotes, erreurs | **aucune purge automatique** |
| Journaux `agent-*.log`, `maintenance-*.log` | `Logs\` | idem ; l'en-tête de `maintenance-*.log` indique le compte Windows qui l'exécute (SYSTEM en tâche planifiée, l'utilisateur s'il est lancé à la main) | 30 derniers fichiers de chaque type |
| Journaux d'outils `dism-*.log`, `msiexec-*.log`, `dell-*.log` | `Logs\` | chemins, noms de fichiers | aucune purge automatique |
| Rapports d'analyse `<NOM>-AAAAMMJJ-HHMMSS.json` (ligne de commande, agent) et `.html` (après une installation depuis l'interface) | `Reports\` (ou `--output-dir`, par ex. un partage) | nom du poste, identifiant machine, numéro de série, liste des périphériques | **aucune purge automatique** |
| Historique des interventions `<id>.json` | `History\` | nom du poste, identifiant machine, pilotes installés ou retirés | **aucune purge automatique** |
| Sauvegardes de pilotes | `Backups\` | fichiers de pilotes (pas de donnée personnelle attendue) | `BackupRetentionCount` (3) et `BackupMaxTotalSizeMB` (10 240) dans `settings.json` |
| Réglages, politique en cache, décisions de diffusion | `settings.json`, `policy-cache.json`, `rollout-decisions.json` | adresse de la console ; la politique peut citer des noms de postes | remplacés à chaque mise à jour |
| Jeton d'enrôlement de la console | `server-token.dat` | secret (pas une donnée personnelle) | jusqu'à la désinstallation (toujours supprimé par le désinstalleur) |
| Fichiers de configuration mis à l'écart | `Quarantaine\` | ancien `settings.json` (pouvant contenir un jeton) | 90 jours |
| Fichiers de travail | `Work\` | paquets en cours d'installation | 2 jours / 10 Go |
| Catalogues des constructeurs | `Cache\` | aucune | remplacés à chaque rafraîchissement |
| Préférences d'interface | `%LocalAppData%\SpokaPilote\ui.json` | aucune | — |

**Ce qui n'est pas collecté** : nom de l'utilisateur connecté, contenu des documents, historique de navigation,
logiciels installés hors pilotes, géolocalisation.

**Désinstallation** : `server-token.dat` est toujours supprimé. Les journaux, rapports, réglages et fichiers de travail
ne sont supprimés que si l'utilisateur répond « oui » à la question posée par une désinstallation interactive ; une
désinstallation silencieuse les garde. **`History\` et `Backups\` sont toujours conservés** (ils permettent d'annuler une
intervention après réinstallation) : supprimez `%ProgramData%\SpokaPilote` à la main pour tout effacer.

### 3.2 Ce que le poste envoie à la console

Uniquement si une console est configurée (`ServerUrl` et jeton d'enrôlement), en HTTPS (le poste refuse HTTP sauf vers
`localhost`, refuse les redirections et les identifiants dans l'URL) :

| Requête | Contenu |
|---|---|
| `POST /api/reports` (après chaque analyse, compressé) | **système** : nom du poste (`computerName`), identifiant machine Windows (`machineId`, MachineGuid), fabricant, modèle, SKU, carte mère, version et date du BIOS, **numéro de série** (`serialNumber`), version de Windows, architecture ; **périphériques** : tous les périphériques Plug-and-Play connus de Windows, y compris ceux qui ne sont plus branchés (nom, identifiant d'instance, identifiants matériels, pilote) ; pilotes proposés, état de santé, firmwares, résultats d'installation |
| `GET /api/agent/jobs`, `POST /api/agent/jobs/{id}/result` | en-têtes `X-SpokaPilote-Machine-Id` et `X-SpokaPilote-Machine` (identifiant et nom du poste) ; résultat : succès, code de sortie, message, fin de la sortie console (60 000 caractères au plus) |
| `GET /api/policy`, `GET /api/printer-profile` | mêmes en-têtes d'identité |
| Cache de pilotes (`/api/cache/...`) | adresses officielles et empreintes de fichiers seulement |

Aucun nom d'utilisateur n'est envoyé. L'**adresse IP** n'est pas dans le rapport : la console relève l'adresse source de
la connexion.

> **À savoir** : les **noms de périphériques** sont ceux que Windows connaît. Un téléphone ou un casque Bluetooth
> appairé peut s'appeler « iPhone de Marie » ; l'identifiant d'instance d'une clé USB peut contenir son numéro de série.
> Le nom du poste lui-même contient souvent le nom de son utilisateur (« PC-JDUPONT »). Ces données sont donc à traiter
> comme **indirectement identifiantes**.

### 3.3 La console centrale (SpokaPilote Server)

Toutes les données sont dans le dossier `SPOKAPILOTE_DATA_DIR` (`/data` dans l'image Docker, volume dédié, droits
`700`, utilisateur non root) :

| Fichier | Contenu |
|---|---|
| `spokapilote.db` (+ `-wal`, `-shm`) | base SQLite : tout ce qui est décrit ci-dessous |
| `backups/spokapilote-AAAAMMJJ-HHMMSS.db` | copies complètes de la base (sauvegardes à chaud) |
| `admin-token.txt`, `agent-token.txt` | jetons, en clair, lisibles du seul compte du service |
| `cache/` | fichiers des constructeurs (aucune donnée personnelle) |

#### 3.3.1 Inventaire du parc

| Table | Données | Conservation |
|---|---|---|
| `machines` | nom du poste (majuscules), identifiant machine, **numéro de série**, fabricant, modèle, Windows, **dernière adresse IP** (source du dernier rapport), dates de dernier rapport et de dernier contact de l'agent, version de SpokaPilote, indicateurs de santé | **tant que le poste existe** : aucune suppression automatique, même pour un poste qui n'envoie plus rien (`SPOKAPILOTE_STALE_DAYS` ne fait que le signaler « non vu ») |
| `machine_data` | dernier rapport **brut**, tel qu'envoyé par le poste (§ 3.2) | avec le poste |
| `reports` | historique des rapports (normalisés : nom, numéro de série, périphériques en défaut…) | les `SPOKAPILOTE_HISTORY` (20) derniers par poste ; et, si `SPOKAPILOTE_HISTORY_DAYS` > 0, rien de plus ancien que N jours (le dernier rapport de chaque poste est toujours gardé) |
| `machine_missing` | périphériques sans pilote du dernier rapport | recalculé à chaque rapport |
| `jobs` | actions à distance : demandeur (compte ou champ libre « demandé par », 60 caractères), message, fin de la sortie console du poste (64 Kio) | supprimées **90 jours** après leur fin (fixe) |
| `rollout_outcomes` | résultat d'installation par poste (déploiement par anneaux) | avec le poste |
| `rollout_versions` | versions de pilotes vues sur le parc, avec le **nom du premier poste** qui l'a signalée et les comptes qui l'ont suspendue, approuvée… | **aucune suppression** |
| `rollout_events` | historique des suspensions / approbations (compte, détail) | 5 000 derniers événements |
| `machine_groups`, `group_members`, `schedules`, `documents` | groupes (règles pouvant citer des noms de postes ou des sous-réseaux), planifications (auteur), politique et profil d'imprimantes | jusqu'à leur suppression par un administrateur |

#### 3.3.2 Comptes et sessions

| Table | Données | Conservation |
|---|---|---|
| `users` | identifiant de connexion, nom affiché, rôle, **empreinte du mot de passe** (PBKDF2-HMAC-SHA-256, 310 000 itérations, sel aléatoire de 128 bits), dates de création, de modification, de changement de mot de passe et de dernière connexion | jusqu'à la suppression du compte. Aucune adresse e-mail, aucun facteur d'authentification supplémentaire |
| `sessions` | empreinte SHA-256 du cookie de session, jeton anti-CSRF, dates, **adresse IP** | supprimées à expiration : `SPOKAPILOTE_SESSION_HOURS` (8 h) d'inactivité, 7 jours au plus |

Navigateur du technicien : cookie `SpokaPilote.Session` (`HttpOnly`, `SameSite=Strict`, `Secure` en HTTPS) ; jeton
administrateur éventuel dans `sessionStorage` (effacé à la fermeture de l'onglet) ; champ « demandé par » mémorisé dans
`localStorage`.

#### 3.3.3 Journal d'audit

Table `audit` : date, **compte** (« Nom (identifiant) » ; pour une connexion refusée, l'identifiant saisi), rôle, action,
cible (souvent un nom de poste), détail (2 000 caractères au plus), **adresse IP**, résultat. Les mots de passe, jetons et
adresses de webhook n'y figurent jamais. Conservation : `SPOKAPILOTE_AUDIT_DAYS` (**180 jours**) **et**
`SPOKAPILOTE_AUDIT_MAX_ENTRIES` (**5 000 entrées**), le premier atteint ; purge à chaque écriture et tous les quarts
d'heure. Aucune fonction ne supprime ou n'anonymise une entrée isolée.

#### 3.3.4 Journaux du service

La console écrit sur la sortie standard (`docker logs`), sans fichier : réception de chaque rapport (nom et modèle du
poste), connexions refusées (identifiant saisi, adresse IP), jetons refusés (adresse IP), actions créées (demandeur,
adresse IP), renommages de postes. **Au premier démarrage sans variable `SPOKAPILOTE_*_TOKEN`, les jetons générés y sont
écrits en clair.** La durée de conservation dépend du pilote de journalisation de Docker de votre hôte : le fichier
Compose n'en fixe pas (voir § 9).

#### 3.3.5 Alertes

- **Réglages** (table `documents`, clé `alert-settings`) : serveur SMTP, identifiant et **mot de passe SMTP (en clair dans
  la base)**, expéditeur, **adresses des destinataires**, adresses des webhooks. Les variables `SPOKAPILOTE_SMTP_HOST`,
  `_PORT`, `_SECURITY`, `_USERNAME`, `_PASSWORD`, `_FROM`, `_TO`, `SPOKAPILOTE_WEBHOOK_URL`, `SPOKAPILOTE_WEBHOOK_FORMAT`
  remplacent (et verrouillent) les valeurs saisies dans la console.
- **Contenu d'une alerte** : nom, modèle, **numéro de série** et version de Windows du poste, noms des périphériques en
  défaut, pilotes en échec, demandeur d'une action ; liste de postes non vus (nom, modèle, dernier contact) ; résumé
  quotidien (compteurs et jusqu'à 10 noms de postes).
- **Historique** : table `alert_events` (200 dernières alertes, avec le résultat par canal, **y compris les adresses des
  destinataires**) ; table anti-répétition `alert_log` (30 jours).
- **Transport** : `SPOKAPILOTE_SMTP_SECURITY` = `starttls` (défaut) ou `ssl` chiffrent la connexion ; **`none` envoie tout
  en clair**, identifiants compris. Un webhook en `http://` est accepté mais signalé comme non sûr dans la console.
- Un webhook Teams, Slack ou Discord envoie ces contenus **chez ce fournisseur** : c'est un destinataire à part entière.

### 3.4 SpokaPrint

SpokaPrint (outil de déploiement et d'inventaire d'imprimantes, construit sur le même moteur) :

| Donnée | Où | Contenu |
|---|---|---|
| Réglages | `%ProgramData%\SpokaPrint\spokaprint.json` | communauté SNMP (défaut `public`), 10 dernières plages d'adresses saisies, paramètres de découverte |
| Découverte réseau (lecture seule, SNMP v2c et IPP) | `%ProgramData%\SpokaPrint\Reports\last-discovery.json`, exports CSV / JSON à la demande | par imprimante : adresse IP, nom d'hôte, fabricant, modèle, **numéro de série, adresse MAC**, emplacement (sysLocation), description, compteur de pages, consommables |
| Inventaire local (export) | fichier choisi | nom du poste, files d'impression, ports, pilotes, imprimante par défaut, partage, emplacement, commentaire |
| Rapport de déploiement `<NOM>.json` (option `--report-dir`, souvent un partage) et synthèse CSV (`spokaprint report`) | partage choisi | nom du poste, **adresses IPv4 du poste, site Active Directory, nom distingué (OU) de l'ordinateur**, date, profil, résultats et erreurs |
| Journaux | `%ProgramData%\SpokaPrint\Logs\` | `spokaprint-AAAAMMJJ.log` (aucune purge automatique), `deploiement-*.log` (30 derniers) |
| Sauvegardes du nettoyage | `%ProgramData%\SpokaPrint\Backups\nettoyage-<date>` | configuration d'impression retirée |

Les données des imprimantes sont surtout des données d'équipement ; le champ « emplacement » ou le nom d'une imprimante
peut toutefois contenir un nom de personne (« Imprimante bureau M. Martin »). **SpokaPrint n'envoie rien à la console** :
il y lit seulement le profil d'imprimantes (`GET /api/printer-profile`). Destinataires externes : les imprimantes du
réseau local, GitHub (`api.github.com/repos/Spokator/SpokaPrint/releases/latest` à chaque ouverture de l'interface),
le Microsoft Update Catalog (pilotes d'imprimantes) et l'éventuel catalogue de votre organisation (`PrinterCatalogUrl`).
Aucune télémétrie. Aucun nom d'utilisateur Windows n'est collecté.

---

## 4. Catégories de données et personnes concernées

| Personnes concernées | Données | Composant |
|---|---|---|
| **Utilisateurs des postes** (indirectement : le poste leur est attribué) | nom du poste, identifiant machine, numéro de série, modèle, adresse IP, noms des périphériques appairés ou branchés, dates d'activité du poste | postes, console, rapports SpokaPrint |
| **Techniciens et administrateurs** de la console | identifiant, nom affiché, rôle, empreinte du mot de passe, dates de connexion, sessions (adresse IP), actions consignées au journal d'audit (adresse IP), champ « demandé par » | console |
| **Destinataires des alertes** | adresse e-mail | console |
| **Personnes citées** dans des champs libres | emplacement d'imprimante, nom de groupe, message d'une action | console, SpokaPrint |

**Aucune donnée sensible** au sens de l'article 9 du RGPD n'est collectée. Aucune décision automatisée produisant des
effets sur une personne n'est prise : les décisions automatiques portent sur des pilotes (installer, retenir, annuler).

---

## 5. Destinataires, transferts et sous-traitants

- **Sites des constructeurs** : la liste est fermée et intégrée au code (`OfficialHosts`) : `catalog.update.microsoft.com`,
  `www.catalog.update.microsoft.com`, `catalog.s.download.windowsupdate.com`, `download.windowsupdate.com` et
  `*.download.windowsupdate.com`, `download.microsoft.com` et `*.download.microsoft.com`, `downloads.dell.com`,
  `dl.dell.com`, `ftp.hp.com`, `ftp.ext.hp.com`, `hpia.hpcloud.hp.com`, `download.lenovo.com`,
  `downloadmirror.intel.com`, `drivers.amd.com`, `us.download.nvidia.com`, `international.download.nvidia.com` ; plus
  `gfwsl.geforce.com` (service de recherche de pilotes NVIDIA) et Windows Update via l'agent Windows Update du poste.
  Vous pouvez en ajouter (`ExtraTrustedHosts`). Ce qui leur parvient : des **identifiants matériels** (« PCI\VEN_8086&DEV_2725 »),
  le type-machine Lenovo, la plateforme HP, l'identifiant de carte NVIDIA, et l'adresse IP publique de la requête, comme
  pour toute visite de leur site. Ces éditeurs sont pour la plupart établis aux États-Unis et servent leurs fichiers par
  des réseaux de diffusion mondiaux : la seule donnée personnelle potentiellement transférée est cette **adresse IP**,
  généralement celle de la passerelle de l'organisation. Pour la réduire : passer par la **console** (cache de pilotes :
  seule l'adresse de la console est vue, sauf pour les catalogues Lenovo et le service NVIDIA, toujours lus directement
  par les postes) ou par un **proxy** ; désactiver une source (`UseWindowsUpdate`, `UseMicrosoftCatalog`,
  `UseOemCatalogs`, `UseGpuVendorSources` dans `settings.json` ou la politique).
- **GitHub** (Microsoft) : `api.github.com/repos/Spokator/SpokaPilote/releases/latest` à **chaque ouverture de
  l'interface**, avec la commande `spokapilote update` et l'action à distance « mise à jour » ; téléchargement de
  l'installeur depuis `github.com`, `objects.githubusercontent.com` ou `release-assets.githubusercontent.com` ; liste de
  référence des pilotes dangereux sur `raw.githubusercontent.com`, au plus une fois par 24 h (téléchargée même si la
  politique désactive son application par `useReferenceBlocklist: false`). Aucune donnée d'identification n'est envoyée ;
  GitHub voit l'adresse IP et le User-Agent. Ce n'est pas un sous-traitant : c'est un site de téléchargement public.
- **Console de l'organisation** : seul destinataire des données d'inventaire. Hébergée où vous le décidez.
- **SMTP, webhooks, Let's Encrypt** : uniquement si vous les configurez (§ 3.3.5).
- **Sous-traitants imposés par SpokaPilote** : **aucun**. **Télémétrie** : **aucune** (rien dans le code ; l'image Docker
  désactive aussi celle de l'outillage .NET avec `DOTNET_CLI_TELEMETRY_OPTOUT=1`).

---

## 6. Base légale et formalités (pistes)

- **Finalités** : maintien en condition opérationnelle et de sécurité du parc informatique (mise à jour des pilotes et
  firmwares, détection des pilotes dangereux ou défaillants, inventaire matériel) ; traçabilité des actions des
  techniciens ; alerte de l'équipe informatique.
- **Base légale envisageable** : l'**intérêt légitime** de l'organisation (article 6.1.f) à sécuriser et maintenir son
  parc, qui rejoint son **obligation de sécurité** (article 32). Les données sont limitées au matériel ; aucune activité
  de l'utilisateur n'est suivie, ce qui plaide pour un équilibre favorable. Pour les comptes des techniciens et le journal
  d'audit : intérêt légitime (sécurité, imputabilité des actions d'administration).
- **Registre des traitements** (article 30) : une fiche « Gestion du parc informatique — mise à jour des pilotes » (modèle
  au § 11).
- **Information des personnes** (article 13) : mentionner l'outil dans la charte informatique ou la notice d'information
  des salariés (inventaire matériel des postes, console interne, durées de conservation).
- **Analyse d'impact** (AIPD) : a priori non requise pour un inventaire matériel sans suivi de l'activité des personnes ;
  à confirmer par votre DPO au regard de la liste publiée par la CNIL et de vos autres outils de gestion de parc.
- **Instances représentatives du personnel** : selon votre droit du travail, la mise en place d'un outil permettant un
  contrôle de l'activité peut nécessiter une information-consultation. SpokaPilote n'enregistre ni l'utilisateur ni son
  activité ; seule la date d'activité du poste est connue.

---

## 7. Durées de conservation

### 7.1 Console

| Donnée | Réglage | Défaut | Recommandation |
|---|---|---|---|
| Rapports par poste | `SPOKAPILOTE_HISTORY` | 20 (1 à 1 000) | garder la valeur par défaut |
| Âge maximal des rapports | `SPOKAPILOTE_HISTORY_DAYS` | `0` = sans limite (0 à 3 650) | **fixer une durée**, par ex. `365` |
| Journal d'audit (âge) | `SPOKAPILOTE_AUDIT_DAYS` | 180 jours (1 à 3 650) | selon votre politique de journalisation (6 mois à 1 an est courant) |
| Journal d'audit (nombre) | `SPOKAPILOTE_AUDIT_MAX_ENTRIES` | 5 000 (100 à 1 000 000) | augmenter sur un grand parc pour que la durée ci-dessus soit réellement atteinte |
| Sessions | `SPOKAPILOTE_SESSION_HOURS` | 8 h d'inactivité, 7 jours au plus | — |
| Actions à distance terminées | (fixe) | 90 jours | — |
| Historique des alertes | (fixe) | 200 dernières ; anti-répétition 30 jours | — |
| Événements de déploiement | (fixe) | 5 000 derniers | — |
| Sauvegardes de la base | `SPOKAPILOTE_BACKUP_TIME`, `SPOKAPILOTE_BACKUP_KEEP` | pas de sauvegarde automatique ; 7 gardées | une donnée effacée reste dans les sauvegardes jusqu'à leur rotation : `KEEP` × fréquence = délai d'effacement réel |
| Postes | — | **aucune purge** | supprimer les postes réformés (§ 8.2) ; repérer les postes non vus (`SPOKAPILOTE_STALE_DAYS`, 7 jours, et l'alerte associée `SPOKAPILOTE_ALERT_STALE_DAYS`) |
| Comptes | — | **aucune purge** | revue périodique, suppression des comptes des départs |
| Versions de pilotes vues (`rollout_versions`) | — | **aucune purge** | — (nom du premier poste seulement) |
| Journaux du service | pilote de journalisation Docker | dépend de l'hôte | fixer une rotation (§ 9) |

Les purges tournent dans la console elle-même (toutes les minutes à tous les quarts d'heure) : aucune tâche externe à
prévoir.

### 7.2 Postes

| Donnée | Réglage | Défaut |
|---|---|---|
| Journaux quotidiens, journaux d'outils, `Reports\`, `History\` | — | **aucune purge** |
| Journaux d'agent et de maintenance | (fixe) | 30 derniers |
| Sauvegardes de pilotes | `BackupRetentionCount`, `BackupMaxTotalSizeMB` | 3 ; 10 240 Mo |
| Quarantaine, fichiers de travail | (fixe) | 90 jours ; 2 jours / 10 Go |

À défaut de purge intégrée, une **tâche planifiée** de l'organisation peut supprimer les journaux et rapports anciens,
par exemple :

```powershell
Get-ChildItem "$env:ProgramData\SpokaPilote\Logs", "$env:ProgramData\SpokaPilote\Reports" -File |
    Where-Object LastWriteTime -lt (Get-Date).AddDays(-365) | Remove-Item
```

(`History\` sert aux annulations : à purger avec plus de prudence, au-delà de `RollbackLastMaxAgeDays`, 30 jours.)

---

## 8. Droits des personnes

Les exemples utilisent l'API de la console avec le **jeton administrateur** (ou une session d'un compte Administrateur) ;
`$C` est l'adresse de la console, `$T` le jeton. Le nom du poste s'écrit tel qu'affiché dans la console.

```bash
C=https://spokapilote.mon-entreprise.fr
T=...   # jeton administrateur : jamais sur une ligne de commande partagée ni dans un historique
```

### 8.1 Droit d'accès : exporter les données d'un poste

La console n'a **pas de bouton « exporter tout ce qui concerne ce poste »** (voir § 10). Les appels suivants couvrent
l'ensemble de ses données :

| Donnée | Appel | Droits |
|---|---|---|
| Fiche, dernier rapport normalisé, historique des rapports, tâches récentes | `GET /api/machines/{nom}` | Lecture |
| Dernier rapport brut, tel qu'envoyé par le poste (bouton **Rapport complet (JSON)** de la fiche) | `GET /api/machines/{nom}/raw` | Lecture |
| Un rapport de l'historique | `GET /api/machines/{nom}/reports/{id}` (identifiants dans la fiche) | Lecture |
| Actions à distance, avec leur sortie | `GET /api/jobs?machine={nom}`, puis `GET /api/jobs/{id}` | Lecture |
| Ligne d'inventaire (numéro de série, adresse IP…) | `GET /api/export/machines` (CSV de tout le parc, à filtrer) | Lecture |
| Entrées du journal d'audit citant le poste | `GET /api/audit/export?q={nom}` (CSV) | Administrateur |
| Alertes citant le poste | `GET /api/alerts/events` (50 dernières, à filtrer) | Administrateur |
| Groupes dont il est membre | inclus dans `GET /api/machines/{nom}` | Lecture |

```bash
N=PC-JDUPONT
mkdir -p "acces-$N" && cd "acces-$N"
curl -fsS -H "Authorization: Bearer $T" "$C/api/machines/$N"            -o fiche.json
curl -fsS -H "Authorization: Bearer $T" "$C/api/machines/$N/raw"        -o rapport-brut.json
curl -fsS -H "Authorization: Bearer $T" "$C/api/jobs?machine=$N"        -o actions.json
curl -fsS -H "Authorization: Bearer $T" "$C/api/audit/export?q=$N"      -o audit.csv
curl -fsS -H "Authorization: Bearer $T" "$C/api/export/machines"        -o parc.csv   # ne garder que la ligne du poste
```

Sur le poste lui-même : `%ProgramData%\SpokaPilote\Reports\` (rapports JSON) et `History\` (interventions). Les fichiers
sont en JSON lisible : ils répondent aussi au droit à la **portabilité**, si celui-ci s'applique.

**Pour un technicien** : `GET /api/users` (son compte, sans l'empreinte du mot de passe) et
`GET /api/audit/export?actor={identifiant}` (ses actions), plus les actions qu'il a demandées
(`GET /api/jobs`, champ « demandé par »).

L'export du journal d'audit est lui-même consigné au journal d'audit.

### 8.2 Droit à l'effacement : supprimer un poste

- **Console** : fiche du poste › **Supprimer le poste** (rôle Administrateur), ou `DELETE /api/machines/{nom}`. Sont
  supprimés en une fois : la fiche, le rapport brut, l'historique des rapports, les périphériques sans pilote, les actions
  à distance, les appartenances aux groupes et les résultats de déploiement. La suppression est consignée au journal
  d'audit.
- **Le poste réapparaît à son prochain rapport** s'il est toujours équipé et enrôlé : désinstallez SpokaPilote (ou retirez
  `ServerUrl`) **avant** de le supprimer de la console.
- **Ce qui reste après la suppression**, et comment le faire disparaître :

| Reste | Disparaît |
|---|---|
| Entrées du journal d'audit citant le poste (cible) | à l'expiration de `SPOKAPILOTE_AUDIT_DAYS` (aucune suppression unitaire) |
| Historique des alertes (`alert_events`) | après 200 nouvelles alertes |
| Nom du poste comme « premier poste » d'une version de pilote (`rollout_versions`) | **jamais** (limitation, § 10) |
| Sauvegardes `backups/*.db` et copies hors serveur | à leur rotation (`SPOKAPILOTE_BACKUP_KEEP`) ; supprimer les copies externes selon votre politique |
| Pages libérées de la base SQLite (le contenu effacé peut y subsister physiquement) | `POST /api/admin/vacuum` (Administrateur ; consigné au journal d'audit), après la suppression |
| Journaux du service (`docker logs`) | selon la rotation de l'hôte |
| Données locales du poste | supprimer `%ProgramData%\SpokaPilote` (la désinstallation garde `History\` et `Backups\`) |
| Rapports écrits sur un partage (`--output-dir`), rapports SpokaPrint (`--report-dir`) | à supprimer sur le partage |

- **Un compte** : page **Comptes** › supprimer, ou `DELETE /api/users/{id}`. Ses sessions sont supprimées ; ses
  entrées du journal d'audit gardent son nom jusqu'à expiration (c'est leur finalité : l'imputabilité).
- **Un destinataire d'alertes** : le retirer de la liste dans **Paramètres › Alertes** (ou de `SPOKAPILOTE_SMTP_TO`) ;
  son adresse reste dans l'historique `alert_events` jusqu'à 200 nouvelles alertes.

### 8.3 Rectification, limitation, opposition

Les données d'inventaire sont relevées automatiquement sur le poste : une erreur se corrige à la source (nom du poste
dans Windows, numéro de série dans le BIOS), puis à l'analyse suivante. Un nom de compte ou un nom affiché se corrige
dans **Comptes**. L'opposition d'un utilisateur au traitement de son poste revient en pratique à retirer le poste de la
console (§ 8.2), en tenant compte de l'intérêt légitime de sécurité du parc.

---

## 9. Mesures de sécurité

| Mesure | État |
|---|---|
| **Chiffrement en transit** postes ↔ console | HTTPS obligatoire côté poste (HTTP refusé sauf `localhost`, redirections refusées). La console elle-même écoute en HTTP sur le port 8080 : le TLS est assuré par le profil Compose **`https`** (Caddy, certificat Let's Encrypt automatique, HSTS d'un an) ou par votre reverse proxy ([CONSOLE-CENTRALE.md, § 4](CONSOLE-CENTRALE.md#4-https-obligatoire-en-production)). Ne publiez jamais le port 8080 sur un réseau. |
| **Chiffrement au repos** de la console | **Absent** : la base SQLite, ses sauvegardes, les jetons (`*-token.txt`), le mot de passe SMTP et les adresses de webhooks sont en clair sur le disque. **Chiffrez le disque ou le volume** de l'hôte (LUKS, BitLocker, chiffrement du fournisseur d'hébergement) et les sauvegardes copiées ailleurs. |
| **Chiffrement au repos** des postes | Les rapports et journaux sont en clair (lisibles par les utilisateurs du poste) ; BitLocker protège contre le vol du disque. Le **jeton d'enrôlement** est chiffré par **DPAPI** (portée machine) dans `server-token.dat`, lisible des seuls administrateurs : c'est cette restriction d'accès qui le protège (le chiffrement DPAPI rend inexploitable une copie isolée du fichier, pas une image disque complète). En mode portable, le jeton reste en clair dans `Data\settings.json` de la clé. |
| **Authentification** | comptes nominatifs, mots de passe de 10 caractères au moins (sans l'identifiant), empreintes PBKDF2 (310 000 itérations) ; jetons de 256 bits comparés en temps constant ; limitation à `SPOKAPILOTE_AUTH_FAILURES_PER_MINUTE` (10) échecs par minute et par adresse IP. Pas d'authentification à deux facteurs intégrée : placez la console derrière votre VPN ou un proxy d'authentification si nécessaire. |
| **Habilitations** | rôles Lecture, Technicien, Administrateur. Attention : le rôle **Lecture** peut exporter l'inventaire complet (numéros de série, adresses IP) via `GET /api/export/machines`. |
| **Sessions** | cookie `HttpOnly`, `SameSite=Strict`, `Secure` en HTTPS, jeton anti-CSRF, expiration (§ 3.3.2). |
| **En-têtes de sécurité** | `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, politique CSP sans ressource externe, `Cache-Control: no-store` sur l'API. |
| **Conteneur** | utilisateur non root (UID 1654), système de fichiers racine en lecture seule, volume de données en `700`. |
| **Traçabilité** | journal d'audit (§ 3.3.3). |
| **Intégrité des pilotes** | domaines officiels uniquement, signatures des éditeurs vérifiées, empreintes publiées contrôlées ; la console n'est qu'un transport, le poste revérifie tout. |
| **Journaux Docker** | fixer une rotation, par exemple dans `/etc/docker/daemon.json` : `{"log-driver":"json-file","log-opts":{"max-size":"10m","max-file":"5"}}` ; ou fixer `SPOKAPILOTE_ADMIN_TOKEN` et `SPOKAPILOTE_AGENT_TOKEN` pour que les jetons ne soient jamais écrits dans les journaux. |
| **Alertes** | `SPOKAPILOTE_SMTP_SECURITY` en `starttls` ou `ssl`, jamais `none` ; webhooks en `https://` uniquement. |

---

## 10. Limites connues (version 4.1.0)

Ces points sont à connaître et, le cas échéant, à compenser par une mesure organisationnelle :

1. **Pas de chiffrement au repos** de la base de la console ni de ses sauvegardes (chiffrement du disque à prévoir).
2. **Pas de purge automatique des postes** inactifs ni des comptes : un poste réformé reste dans la console tant qu'il
   n'est pas supprimé.
3. **Pas de purge** des journaux quotidiens, des rapports et de l'historique sur les postes (tâche planifiée, § 7.2),
   ni des journaux de SpokaPrint.
4. **Pas d'export « droit d'accès » en un clic** : la réponse s'assemble à partir de plusieurs appels de l'API (§ 8.1).
5. **Pas d'effacement unitaire** dans le journal d'audit ni dans l'historique des alertes ; le nom du « premier poste »
   d'une version de pilote (`rollout_versions.first_machine`) n'est jamais effacé.
6. **Données effacées encore présentes** dans les sauvegardes jusqu'à leur rotation, et dans les pages libres de la base
   jusqu'au compactage (`POST /api/admin/vacuum`).
7. **Mot de passe SMTP en clair** dans la base (le fournir par `SPOKAPILOTE_SMTP_PASSWORD` le garde hors de la base,
   mais dans l'environnement du conteneur).
8. **Jetons générés écrits dans les journaux** au premier démarrage s'ils ne sont pas fixés par variable.
9. **Vérification des mises à jour** auprès de GitHub à chaque ouverture de l'interface, sans réglage pour la désactiver ;
   la liste de référence est téléchargée même si la politique ne l'applique pas.
10. **Le rôle Lecture** a accès à l'export complet de l'inventaire (numéros de série et adresses IP).
11. **Le rapport envoyé à la console contient tous les périphériques connus de Windows**, dont les noms peuvent être
    personnels (§ 3.2) ; aucun filtrage n'est proposé.
12. Ce document décrit la version 4.1.0 : toute nouvelle fonction qui collecte ou transmet des données (par exemple un
    export de diagnostic) doit y être reportée.

---

## 11. Modèle de fiche pour le registre des traitements

| Rubrique | Proposition (à adapter) |
|---|---|
| Nom du traitement | Gestion du parc informatique — mise à jour des pilotes et inventaire matériel (SpokaPilote) |
| Responsable | [organisation], direction des systèmes d'information |
| Finalités | maintien en condition opérationnelle et de sécurité des postes ; inventaire matériel ; traçabilité des interventions ; alertes de l'équipe informatique |
| Base légale | intérêt légitime (article 6.1.f), en lien avec l'obligation de sécurité (article 32) |
| Personnes concernées | utilisateurs des postes (indirectement), techniciens et administrateurs de la console, destinataires des alertes |
| Données | nom et identifiant du poste, numéro de série, modèle, configuration matérielle et pilotes, noms des périphériques, adresse IP, dates d'activité du poste ; comptes des techniciens (identifiant, nom, rôle, empreinte du mot de passe, connexions, adresse IP, actions) ; adresses e-mail des destinataires d'alertes |
| Destinataires | équipe informatique (selon les rôles de la console) ; [hébergeur de la console, le cas échéant] ; [fournisseur de messagerie / Teams / Slack pour les alertes, le cas échéant] |
| Transferts hors UE | aucun transfert de données d'inventaire ; adresse IP publique visible des sites de téléchargement des constructeurs et de GitHub (éditeurs établis notamment aux États-Unis) |
| Durées | rapports : 20 par poste [et 365 jours, `SPOKAPILOTE_HISTORY_DAYS`] ; journal d'audit : 180 jours / 5 000 entrées ; postes : jusqu'à leur réforme ; comptes : jusqu'au départ du technicien ; sauvegardes : [N] jours |
| Sécurité | HTTPS, comptes nominatifs et rôles, journal d'audit, chiffrement du disque de la console [à confirmer], DPAPI et droits restreints pour le jeton des postes |
