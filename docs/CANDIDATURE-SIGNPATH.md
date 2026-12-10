# Candidature SignPath Foundation (signature de code gratuite)

Textes prêts à coller dans le formulaire <https://signpath.org/apply>, une candidature par projet (SpokaPilote, puis
SpokaPrint). Les champs **First Name**, **Last Name** et **Email** sont ceux du mainteneur : ils créent son compte SignPath
et ne figurent pas ici. Contexte et étapes après acceptation : [SIGNATURE.md](SIGNATURE.md) (§ 6).

**Avant d'envoyer** : authentification à deux facteurs active sur GitHub (Settings → Password and authentication) ; elle
sera aussi exigée sur SignPath. Le formulaire étant en anglais, les réponses le sont aussi.

**Quand l'envoyer** : la fondation exige une réputation vérifiable pour un programme exécutable. Les deux projets sont
récents (novembre 2026) ; la candidature est plus solide une fois SpokaPilote et SpokaPrint acceptés dans winget
(demandes microsoft/winget-pkgs#502468 et #502469) et quelques centaines de téléchargements atteints.

## SpokaPilote

| Champ | Réponse |
|---|---|
| Project Name | SpokaPilote |
| Repository URL | https://github.com/Spokator/SpokaPilote |
| Homepage URL | https://spokator.github.io/SpokaPilote/ |
| Download URL | https://spokator.github.io/SpokaPilote/#telecharger |
| Privacy Policy URL | https://spokator.github.io/SpokaPilote/confidentialite.html |
| Wikipedia URL | *(vide)* |
| Tagline | Finds, verifies and installs the right drivers for a whole Windows PC, from official sources only. |
| Category | utilitaires système / outils d'administration (choisir l'entrée la plus proche de la liste) |
| Maintainer Type | Individual |
| Build System | GitHub Actions |
| Company Name | *(vide)* |

**Description**

> SpokaPilote is a free, MIT-licensed Windows application and command-line tool for IT technicians. It inventories a PC,
> identifies every device by its exact hardware ID and fetches the matching driver from official sources only (Windows
> Update, Microsoft Update Catalog, and the official catalogs of Dell, HP, Lenovo, Microsoft Surface and NVIDIA). Every
> file is verified (official HTTPS host, published hash, Authenticode signature, real hardware compatibility) before
> installation, with a restore point, a driver backup and one-click rollback. An optional self-hosted console lets IT
> teams follow a fleet of PCs. It replaces untrusted "driver updater" sites.

**Reputation**

> New project (first release November 2026), actively maintained with frequent releases (v2.0 to v4.2.1, changelog in the
> repository) and a public documentation website. Distributed through GitHub Releases (with automatic in-app updates
> verified by SHA-256), a Docker image for the optional console (ghcr.io/spokator/spokapilote-server) and the Windows
> Package Manager (winget, package Spoka.SpokaPilote, submission microsoft/winget-pkgs#502468). Builds are produced by
> GitHub Actions from the public repository (workflow "Release"). Code signing policy:
> https://spokator.github.io/SpokaPilote/signature.html

## SpokaPrint

| Champ | Réponse |
|---|---|
| Project Name | SpokaPrint |
| Repository URL | https://github.com/Spokator/SpokaPrint |
| Homepage URL | https://github.com/Spokator/SpokaPrint |
| Download URL | https://github.com/Spokator/SpokaPrint/releases/latest |
| Privacy Policy URL | https://spokator.github.io/SpokaPilote/confidentialite.html |
| Tagline | Adds and deploys enterprise network printers with verified drivers from official sources. |
| Category | utilitaires système / outils d'administration |
| Maintainer Type | Individual |
| Build System | GitHub Actions |

**Description**

> SpokaPrint is a free, MIT-licensed Windows application and command-line tool for IT teams. It finds the printers and
> copiers on the local network (read-only SNMP and IPP queries, to identify printer models), and installs them with a
> verified driver: Microsoft Update Catalog (WHQL), the organization's own driver repository or Windows' built-in IPP
> class driver. Per-site deployment profiles let an IT team give each PC the right printers. It shares its trusted
> engine with SpokaPilote (same maintainer, git submodule).

**Reputation**

> Companion project of SpokaPilote by the same maintainer (first release November 2026), actively maintained. Distributed
> through GitHub Releases with verified automatic updates and the Windows Package Manager (winget, package
> Spoka.SpokaPrint, submission microsoft/winget-pkgs#502469). Builds are produced by GitHub Actions from the public
> repository. Code signing policy: https://spokator.github.io/SpokaPilote/signature.html

## Après l'envoi

La fondation répond par courriel (de quelques jours à quelques semaines). Si elle accepte : suivre [SIGNATURE.md](SIGNATURE.md)
§ 6, « Activer » (projet SignPath, application GitHub SignPath, configurations `packaging/signpath/*.xml`, secret et
variables du dépôt). Le workflow *Release* signe alors automatiquement, chaque version étant approuvée à la main.
