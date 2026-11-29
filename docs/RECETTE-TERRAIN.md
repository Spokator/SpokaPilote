# Recette terrain : valider SpokaPilote et SpokaPrint sur de vrais postes

Tout ce qui pouvait être vérifié sans matériel l'a été (plus de 1 300 tests automatiques, machine virtuelle Windows 11
vierge, catalogues officiels réels, 20 000 postes simulés pour la console). Ce qui reste ne se vérifie **que sur de vrais
postes**. Cette fiche décrit une phase pilote courte, sans risque pour le parc.

> **Règle d'or** : pendant la recette, travaillez sur des postes **de test ou non critiques**, et gardez la sauvegarde et
> le point de restauration activés (réglage par défaut). Toute installation s'annule depuis **Historique**.

## Ce qu'il faut réunir

| Matériel | Pourquoi | Priorité |
|---|---|---|
| 1 PC **Dell** récent (Latitude, OptiPlex…) | catalogue Dell, état du BIOS, pack constructeur | haute |
| 1 PC **HP** récent (EliteBook, ProBook, EliteDesk…) | catalogue HP (HPIA), état du BIOS, pack constructeur | haute |
| 1 PC **Lenovo** récent (ThinkPad, ThinkCentre…) | catalogue Lenovo, état du BIOS, pack constructeur | haute |
| 1 PC d'une **autre marque** (assembleur, Asus, Acer…) | Windows Update + catalogue Microsoft seuls | moyenne |
| 1 PC avec carte **NVIDIA** | pilote graphique NVIDIA réel | moyenne |
| 1 **imprimante réseau** d'entreprise (copieur, laser) | SpokaPrint : découverte, pilote exact, toner | haute |
| 1 **clé USB** (8 Go ou plus) | mode portable | moyenne |
| 1 PC **ARM64** (Snapdragon, Surface Pro 11…) si disponible | version ARM64 | basse |

## Avant de commencer
1. Installez la dernière version de SpokaPilote (et SpokaPrint pour l'imprimante) sur le poste de test.
2. Notez le modèle exact du poste et la version de Windows (affichés sur l'Accueil de SpokaPilote).

## Sur chaque PC (Dell, HP, Lenovo, autre marque)

| # | Action | Ce qui doit se passer | OK ? |
|---|---|---|---|
| 1 | Accueil → **Analyse rapide** → Analyser | Analyse en 1 à 2 min ; modèle et Windows corrects ; note de santé | |
| 2 | Lire la ligne **BIOS** de l'Accueil | Dell/HP/Lenovo : version installée **comparée** au catalogue (« à jour » ou « X disponible ») — pas « non vérifié » | |
| 3 | Page **Pilotes** : regarder les sources | Pilotes du **constructeur** proposés (source « Dell », « HP » ou « Lenovo »), en plus de Windows Update | |
| 4 | **Vérifier sans installer** | Téléchargement + vérifications sans erreur | |
| 5 | **Installer la sélection** (en administrateur) | Installation réussie ; redémarrage proposé si nécessaire | |
| 6 | Redémarrer si demandé, puis **Analyser à nouveau** | Les pilotes installés ne sont plus proposés ; périphériques OK | |
| 7 | **Historique** → annuler la dernière intervention | Retour aux pilotes précédents sans erreur | |
| 8 | Accueil → **Analyse complète** | Éventuellement des mises à jour supplémentaires du catalogue Microsoft | |
| 9 | Outils → **Packs constructeur** → Rechercher (modèle du poste) | Le pack officiel du modèle est trouvé (Dell/HP/Lenovo/Surface) | |

## Imprimante réseau (SpokaPrint)

| # | Action | Ce qui doit se passer | OK ? |
|---|---|---|---|
| 1 | **Ajouter une imprimante** | L'imprimante apparaît dans la liste, avec son modèle exact et son emplacement | |
| 2 | Cliquer dessus → Installer | Pilote vérifié choisi automatiquement ; installation réussie ; page de test imprimée | |
| 3 | Accueil → **Mes imprimantes** | État « Prête » ; niveaux de toner affichés (si l'imprimante les donne) | |
| 4 | **Par défaut**, puis **Retirer…** | L'imprimante devient celle par défaut ; puis elle est retirée proprement | |
| 5 | Imprimantes du réseau | Compteur de pages, n° de série, consommables cohérents avec l'écran de l'imprimante | |

## Clé USB (mode portable)
1. Extrayez `SpokaPilote-Portable-<version>-x64.zip` à la racine de la clé.
2. Outils → Packs constructeur : téléchargez le pack d'un de vos modèles **sur la clé**.
3. Sur un autre PC de ce modèle, sans Internet si possible : lancez SpokaPilote depuis la clé → Analyser → les pilotes
   de la clé sont proposés (source « Dépôt »).

## ARM64 (si disponible)
Installez `SpokaPilote-Installer-<version>-arm64.exe`, puis refaites les étapes 1, 3, 5 et 7 de la section PC.

## Après chaque poste : m'envoyer le diagnostic
SpokaPilote → **Outils** → **Exporter un diagnostic** (case « anonymiser » cochée) → envoyez le fichier `.zip`.
En ligne de commande : `spokapilote diagnostic --anonymize`.
Le diagnostic ne contient jamais le jeton de la console ; avec l'anonymisation, les noms de poste, d'utilisateur, les
adresses et les numéros de série sont remplacés.

Indiquez aussi, en une phrase par point : ce qui vous a surpris, ce qui était lent, ce que vous n'avez pas compris.
