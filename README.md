<p align="center">
  <img src="logo.png" alt="OpEdSync" width="480">
</p>

<p align="center">
  <img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fraw.githubusercontent.com%2FElieMFR%2FOpEdSync%2Fmain%2Fmanifest.json&query=%24%5B0%5D.versions%5B0%5D.version&label=version&color=blue&cacheSeconds=3600" alt="Version">
  <img src="https://img.shields.io/badge/.NET-10.0-purple" alt=".NET">
  <img src="https://img.shields.io/badge/Jellyfin-12.x-blueviolet" alt="Jellyfin">
  <img src="https://img.shields.io/badge/license-GPL--3.0-green" alt="License">
  <img src="https://img.shields.io/github/stars/ElieMFR/OpEdSync?style=flat&color=yellow&cacheSeconds=3600" alt="GitHub stars">
  <img src="https://img.shields.io/github/downloads/ElieMFR/OpEdSync/total?color=brightgreen&cacheSeconds=3600" alt="Downloads">
  <img src="https://img.shields.io/github/release-date/ElieMFR/OpEdSync?color=orange&cacheSeconds=3600" alt="Last release">
</p>

<p align="center">
  <b>The opening of your favourite anime, as soon as you open its page.</b><br>
  <i>Le générique de vos animés préférés, dès que vous ouvrez leur page.</i>
</p>

---

<p align="center">
  <b>🌐 Language / Langue</b><br>
  <a href="#english">English</a> | <a href="#français">Français</a>
</p>

---

<a name="english"></a>
# English

> 📖 **Changelog and version history:** see [GitHub Releases](https://github.com/ElieMFR/OpEdSync/releases) for what's new in each version.

## 📑 Table of Contents

- [Quick Start](#-quick-start)
- [Key Features](#-key-features)
- [Installation](#-installation)
- [Configuration](#%EF%B8%8F-configuration)
- [Troubleshooting](#-troubleshooting)
- [My Other Jellyfin Projects](#-my-other-jellyfin-projects)
- [Authors and Credits](#-authors-and-credits)

## 🚀 Quick Start

1. Add the repository, install **OpEdSync** from the **Available** plugins, then restart Jellyfin: see [Installation](#-installation).
2. In **Dashboard → Plugins → OpEdSync**, open **Libraries**, tick your **anime libraries** and **Save**.
3. Click **Run now**.
4. On each device, TV included: **Display → Theme songs**, turn it on.

Open an anime: its opening plays in the background. The top of the settings shows your coverage; **Advanced and status** says why some have no theme.

To find the themes, the plugin sends your anime IDs to AnimeThemes. The site also sees your server's address.

## ✨ Key Features

*   **Openings and endings from [AnimeThemes](https://animethemes.moe)**, the community database, as theme music and, if you want it, as theme video.
*   **The right season**: the latest season known to AnimeThemes, or the previous one if it has nothing yet.
*   **Clean versions first**: no on-screen credits or episode overlap when possible, simple transitions only as a fallback.
*   **AniDB, MyAnimeList or AniList IDs**, whichever your metadata plugins provide.
*   **Wrong matches ruled out**: an anime released more than a year apart from the media is ignored.
*   **A dashboard that explains itself**: coverage, and why each item has no theme (no ID, not on AnimeThemes, no video yet, ruled out).
*   **Your files are safe**: only files the plugin wrote are touched, your own `theme.mp3` stays.
*   **Android app fix**: in the built-in player of the Jellyfin Android app, a video started over the theme music no longer blocks the next one (needs File Transformation).
*   **Bilingual**: French when Jellyfin is in French, English otherwise.

## 📦 Installation

> [!IMPORTANT]
> **Prerequisites:**
> * Jellyfin **12.x**
> * Jellyfin must be able to write into your media folders, and each movie needs its own folder.
> * A metadata plugin that gives your anime an **AniDB**, **MyAnimeList** or **AniList** ID (for instance the AniDB plugin). Without an ID, no theme can be found.
> * Optional: the **File Transformation** plugin, for the Android app fix.

### Steps

1. In Jellyfin, go to **Dashboard → Plugins → Manage Repositories** and add:

   ```
   https://raw.githubusercontent.com/ElieMFR/OpEdSync/main/manifest.json
   ```

2. Back in **Plugins**, pick the **Available** filter, install **OpEdSync**, then restart Jellyfin.
3. Follow the [Quick Start](#-quick-start).

If the former **AnimeThemes** plugin is installed, uninstall it: both would download the same files.

## ⚙️ Configuration

The settings are in folded sections: **Libraries**, **Music and video**, **Music**, **Video**, **Advanced and status**.

| Setting | Default | What it does |
|---|---|---|
| **Libraries** | Libraries whose name contains "anim" | Where the plugin looks for series and movies. Only tick anime libraries. |
| **Themes to download** | One (the best) | One, all, or none. |
| **For a series, use** | Its latest season | Or the series itself, usually season 1. |
| **Openings and endings** | Both | Or openings only, or endings only. |
| **When an anime has several themes, choose** | The most recent | The highest number: OP12 before OP3. Dubbed versions and themes with a transition come after, so an ending without one can beat an opening. For video, themes with a spoiler also come after. Or the first in AnimeThemes order, at equal quality. This choice applies to both music and video. |
| **Episode sound in the theme** | A short transition at most | Or no mixing, or everything (the episode may play over the theme). |
| **Volume** | 50 % | Baked into the file. A change applies on the next run. |
| **Video** | Off | Animated background on the series or movie page. Takes a lot of disk space. Silent by default (0 % video volume): if **Theme videos** is ticked, it replaces the music. |
| **Check the release year** | On | Skips results whose release year differs from the media’s by more than a year. With “Its latest season”, a season with its own ID is not checked. |
| **Simultaneous downloads** | 1 | Up to 4. 1 spares the AnimeThemes server. |
| **Follow new themes** | Off | Downloads new themes and removes the plugin's themes that no longer match the settings. |

An item that already has a theme keeps it, unless **Follow new themes** is on. A volume change still applies: the theme the plugin added is then replaced, following the current settings.

The scheduled task **Search for anime themes** runs every 12 hours.

## ❓ Troubleshooting

| Issue | Solution |
|-------|----------|
| **No theme plays** | Turn on **Theme songs** in the display settings of that device: the setting is per device, TV included. |
| **A series has no theme** | Open **Advanced and status** in the OpEdSync settings, then **Show the list**. "No ID" means your metadata plugins did not identify it. |
| **A western film or series plays an anime opening** | A metadata plugin gave it a wrong ID. Untick that library in OpEdSync, keep **Check the release year** on, and delete the wrong file in its `theme-music` folder. |
| **Every item says "Waiting for the next run"** | Click **Run now**: the reasons are filled by the first run. |
| **The volume did not change** | It applies on the next run: click **Run now**. |
| **Android app: videos stop starting** | Install **File Transformation**, then restart Jellyfin. |

## 🔔 My Other Jellyfin Projects

| Project | What it brings |
|---|---|
| [**ElegantFin Cinema Edition**](https://github.com/ElieMFR/ElegantFin) | A streaming-inspired theme for PC, phone and TV (Jellyfin 12) |
| [**NotifySync**](https://github.com/ElieMFR/NotifySync) | A notification bell with the latest movies, series and music added |
| [**Media Carousel**](https://github.com/peterdu1109/MediaCarousel) | Ranked rows on the home page, such as a Top 10 of what your users watch |
| [**Méduse TV**](https://github.com/ElieMFR/MeduseTV) | Your Jellyfin on Android TV, with your theme and plugins, driven with the remote |

## 👥 Authors and Credits

OpEdSync is maintained by **[ElieMFR](https://github.com/ElieMFR)**.

It is based on [jellyfin-plugin-animethemes](https://github.com/EusthEnoptEron/jellyfin-plugin-animethemes) by **[EusthEnoptEron](https://github.com/EusthEnoptEron)**. Themes come from [AnimeThemes](https://animethemes.moe), maintained by its community.

Bug reports and feature requests are welcome on [GitHub](https://github.com/ElieMFR/OpEdSync/issues).

Released under the [GPL-3.0 License](./LICENSE).

---

<a name="français"></a>
# Français

> 📖 **Changelog et historique des versions :** voir les [Releases GitHub](https://github.com/ElieMFR/OpEdSync/releases) pour les nouveautés de chaque version.

## 📑 Sommaire

- [Démarrage rapide](#-démarrage-rapide)
- [Fonctionnalités](#-fonctionnalités)
- [Installation](#-installation-1)
- [Configuration](#%EF%B8%8F-configuration-1)
- [Dépannage](#-dépannage)
- [Mes autres projets Jellyfin](#-mes-autres-projets-jellyfin)
- [Auteurs et crédits](#-auteurs-et-crédits)

## 🚀 Démarrage rapide

1. Ajoutez le dépôt, installez **OpEdSync** depuis les extensions du filtre **Disponible**, puis redémarrez Jellyfin : voir [Installation](#-installation-1).
2. Dans **Tableau de bord → Extensions → OpEdSync**, ouvrez **Bibliothèques**, cochez vos **bibliothèques d'anime** et **Sauvegardez**.
3. Cliquez sur **Lancer maintenant**.
4. Sur chaque appareil, TV comprise : **Affichage → Thèmes musicaux**, activez-les.

Ouvrez un animé : son générique se joue en fond. Le haut des réglages montre la couverture ; **Avancé et suivi** dit pourquoi certains n'ont pas de thème.

Pour trouver les génériques, le plugin envoie à AnimeThemes les identifiants de vos animés. Le site voit aussi l'adresse de votre serveur.

## ✨ Fonctionnalités

*   **Openings et endings depuis [AnimeThemes](https://animethemes.moe)**, la base communautaire, en musique de thème et, si vous le voulez, en vidéo de thème.
*   **La bonne saison** : la dernière connue d'AnimeThemes, ou la précédente si elle n'a encore rien.
*   **Versions propres d'abord** : sans crédits à l'écran ni débordement sur l'épisode quand c'est possible, simples transitions en dernier recours.
*   **Identifiants AniDB, MyAnimeList ou AniList**, selon ce que fournissent vos plugins de métadonnées.
*   **Mauvaises correspondances écartées** : un animé sorti plus d'un an avant ou après le média est ignoré.
*   **Un tableau de bord qui s'explique** : couverture, et pourquoi chaque média n'a pas de thème (pas d'identifiant, absent d'AnimeThemes, pas encore de vidéo, écarté).
*   **Vos fichiers sont protégés** : seuls les fichiers écrits par le plugin sont touchés, votre propre `theme.mp3` reste en place.
*   **Correctif pour l'appli Android** : dans le lecteur intégré de l'appli Jellyfin Android, une vidéo lancée pendant la musique de thème ne bloque plus la suivante (nécessite File Transformation).
*   **Bilingue** : en français si Jellyfin est en français, en anglais sinon.

## 📦 Installation

> [!IMPORTANT]
> **Pré-requis :**
> * Jellyfin **12.x**
> * Jellyfin doit pouvoir écrire dans les dossiers de vos médias, et chaque film doit avoir son dossier.
> * Un plugin de métadonnées qui donne à vos animés un identifiant **AniDB**, **MyAnimeList** ou **AniList** (par exemple le plugin AniDB). Sans identifiant, aucun thème ne peut être trouvé.
> * Facultatif : le plugin **File Transformation**, pour le correctif de l'appli Android.

### Étapes

1. Dans Jellyfin, allez dans **Tableau de bord → Extensions → Gérer les dépôts** et ajoutez :

   ```
   https://raw.githubusercontent.com/ElieMFR/OpEdSync/main/manifest.json
   ```

2. De retour dans **Extensions**, choisissez le filtre **Disponible**, installez **OpEdSync**, puis redémarrez Jellyfin.
3. Suivez le [Démarrage rapide](#-démarrage-rapide).

Si l'ancien plugin **AnimeThemes** est installé, désinstallez-le : les deux téléchargeraient les mêmes fichiers.

## ⚙️ Configuration

Les réglages sont rangés en sections repliées : **Bibliothèques**, **Musique et vidéo**, **Musique**, **Vidéo**, **Avancé et suivi**.

| Réglage | Par défaut | Rôle |
|---|---|---|
| **Bibliothèques** | Celles dont le nom contient « anim » | Où le plugin cherche séries et films. Ne cochez que les bibliothèques d'anime. |
| **Génériques à télécharger** | Un seul (le meilleur) | Un, tous, ou aucun. |
| **Pour une série, utiliser** | Sa dernière saison | Ou la série elle-même, en général la saison 1. |
| **Openings et endings** | Les deux | Ou openings seulement, ou endings seulement. |
| **Quand un animé a plusieurs thèmes, choisir** | Le plus récent | Le plus haut numéro : OP12 avant OP3. Les doublages et les génériques avec transition passent après : un ending sans transition peut donc l'emporter sur un opening. Pour la vidéo, les thèmes avec spoiler passent après aussi. Ou le premier dans l'ordre d'AnimeThemes, à qualité égale. Ce choix vaut pour la musique et pour la vidéo. |
| **Son de l'épisode dans le générique** | Une courte transition au plus | Ou aucun mélange, ou tout (l'épisode peut passer par-dessus). |
| **Volume** | 50 % | Appliqué dans le fichier. Un changement est pris en compte au passage suivant. |
| **Vidéo** | Désactivée | Fond animé sur la page de la série ou du film. Prend beaucoup de place sur le disque. Muette par défaut (volume vidéo à 0 %) : si **Génériques** est cochée, elle remplace la musique. |
| **Vérifier l'année de sortie** | Activé | Écarte les résultats dont l'année de sortie est éloignée de celle du média de plus d'un an. Avec « Sa dernière saison », une saison qui a son propre identifiant n'est pas vérifiée. |
| **Téléchargements simultanés** | 1 | Jusqu'à 4. 1 ménage le serveur d'AnimeThemes. |
| **Suivre les nouveaux génériques** | Désactivé | Télécharge les nouveaux thèmes et supprime ceux du plugin qui ne correspondent plus aux réglages. |

Un média qui a déjà un générique le garde, sauf si **Suivre les nouveaux génériques** est activé. Un changement de volume s'applique quand même : le générique ajouté par le plugin est alors remplacé selon les réglages actuels.

La tâche planifiée **Rechercher les thèmes d'anime** tourne toutes les 12 heures.

## ❓ Dépannage

| Problème | Solution |
|-------|----------|
| **Aucun thème ne se joue** | Activez les **Thèmes musicaux** dans les réglages d'affichage de l'appareil : le réglage est propre à chaque appareil, TV comprise. |
| **Une série n'a pas de thème** | Ouvrez **Avancé et suivi** dans les réglages d'OpEdSync, puis **Voir la liste**. « Aucun identifiant » veut dire que vos plugins de métadonnées ne l'ont pas identifiée. |
| **Un film ou une série occidentale joue un générique d'animé** | Un plugin de métadonnées lui a donné un mauvais identifiant. Décochez cette bibliothèque dans OpEdSync, gardez **Vérifier l'année de sortie** activé, et supprimez le mauvais fichier dans son dossier `theme-music`. |
| **Tout est « En attente du prochain passage »** | Cliquez sur **Lancer maintenant** : les raisons sont remplies par le premier passage. |
| **Le volume n'a pas changé** | Il s'applique au passage suivant : cliquez sur **Lancer maintenant**. |
| **Appli Android : les vidéos ne se lancent plus** | Installez **File Transformation**, puis redémarrez Jellyfin. |

## 🔔 Mes autres projets Jellyfin

| Projet | Ce qu'il apporte |
|---|---|
| [**ElegantFin Cinema Edition**](https://github.com/ElieMFR/ElegantFin) | Un thème inspiré du streaming, sur PC, téléphone et TV (Jellyfin 12) |
| [**NotifySync**](https://github.com/ElieMFR/NotifySync) | Une cloche de notifications avec les derniers films, séries et musiques ajoutés |
| [**Media Carousel**](https://github.com/peterdu1109/MediaCarousel) | Des rangées classées sur l'accueil, comme un Top 10 de ce que regardent vos utilisateurs |
| [**Méduse TV**](https://github.com/ElieMFR/MeduseTV) | Votre Jellyfin sur Android TV, avec votre thème et vos plugins, à la télécommande |

## 👥 Auteurs et crédits

OpEdSync est maintenu par **[ElieMFR](https://github.com/ElieMFR)**.

Il est basé sur [jellyfin-plugin-animethemes](https://github.com/EusthEnoptEron/jellyfin-plugin-animethemes) de **[EusthEnoptEron](https://github.com/EusthEnoptEron)**. Les génériques viennent d'[AnimeThemes](https://animethemes.moe), maintenu par sa communauté.

Rapports de bugs et demandes de fonctionnalités sont les bienvenus sur [GitHub](https://github.com/ElieMFR/OpEdSync/issues).

Publié sous [licence GPL-3.0](./LICENSE).

<!-- jf:texte version=1.6.4.0 cible=12 -->
