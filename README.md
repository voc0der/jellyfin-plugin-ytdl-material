<p align="center">
  <img src="icon.png" alt="jellyfin-plugin-ytdl-material icon" width="180" />
</p>

# jellyfin-plugin-ytdl-material

<p align="center">
  <a href="https://github.com/voc0der/jellyfin-plugin-ytdl-material">
    <img src="https://img.shields.io/badge/since-11%2F30%2F2026-2563EB?style=flat-square&logo=github&logoColor=white" alt="Since" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-ytdl-material/releases/latest">
    <img src="https://img.shields.io/github/v/release/voc0der/jellyfin-plugin-ytdl-material?label=&style=flat-square&logo=github" alt="Release" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-ytdl-material/blob/main/manifest.json">
    <img src="https://img.shields.io/badge/dynamic/regex?url=https%3A%2F%2Fraw.githubusercontent.com%2Fvoc0der%2Fjellyfin-plugin-ytdl-material%2Fmain%2Fmanifest.json&search=%22targetAbi%22%3A%5Cs*%22(%5Cd%2B%5C.%5Cd%2B)&replace=%241%2B&label=jellyfin&color=AA5CC3&style=flat-square&logo=jellyfin" alt="Jellyfin Version" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-ytdl-material/tree/main/tests">
    <img src="https://img.shields.io/badge/coverage-100%25-brightgreen?style=flat-square&logo=dotnet" alt="Coverage" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-ytdl-material/actions/workflows/codeql.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/voc0der/jellyfin-plugin-ytdl-material/codeql.yml?branch=main&label=codeql&style=flat-square&logo=githubactions" alt="CodeQL" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-ytdl-material/issues">
    <img src="https://img.shields.io/github/issues/voc0der/jellyfin-plugin-ytdl-material?color=DAA520&style=flat-square&logo=github" alt="Issues" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/github/license/voc0der/jellyfin-plugin-ytdl-material?label=&color=97CA00&style=flat-square&logo=opensourceinitiative" alt="License" />
  </a>
</p>

A Jellyfin plugin that brings a [ytdl-material](https://github.com/voc0der/ytdl-material) library into Jellyfin as a library of its own, under **My Media**, next to TV Shows and Movies. Its playlists, channels and subscriptions become ordinary Jellyfin playlists, and every video plays in every Jellyfin client, streamed from ytdl-material through Jellyfin. Nothing is copied, no folder is shared, and no client ever talks to ytdl-material.

<p align="center">
  <img src="docs/images/my-media.jpg" alt="The YouTube library under My Media in Jellyfin Web, with its recently added videos" width="880" />
</p>
<p align="center">
  <img src="docs/images/library.jpg" alt="The YouTube library in Jellyfin Web, each video shown with its thumbnail" width="880" />
</p>

## Features

- One library, **YouTube** by default and renamed from the settings or the dashboard, with every item, its watch state and every playlist kept through a rename
- Metadata from ytdl-material only: title, description, upload date, download date, channel, duration, chapters, category, thumbnail at its own shape, and a link to the original page
- ytdl-material playlists, channel subscriptions and playlist subscriptions as Jellyfin playlists, in ytdl-material's order; a video in several playlists is one item in all of them. In jellyfin-web they are also the library's own Playlists view, next to Videos
- Audio-only media, when imported, only in its playlists by default, so the library and every client's view of it list videos alone
- Jellyfin's own search, recommendations, latest and resume rows, watched state, resume positions and favorites
- Each Jellyfin user sees what the ytdl-material account with the same user name sees: their own library, and libraries shared with everyone. Users without an account see nothing, enforced on every request, not only in lists
- Videos stream as they are. A client that cannot play one gets ytdl-material's H.264 and AAC copy instead, which the plugin waits for before playback starts. Jellyfin itself transcodes nothing unless allowed
- Synchronization in one scheduled task: incremental, never removing anything because of a failure, and a single small request when nothing changed
- Nothing in ytdl-material is ever changed or deleted from Jellyfin

## Requirements

- Jellyfin 12
- ytdl-material with its server **admin API key**, generated under Settings, Main, Server, Admin API key
- For lighter synchronizations, a ytdl-material that reports when its library changes (`/api/getLibraryHash`). Without it, each synchronization reads the whole catalog, and still only writes what changed

## Installation

### Plugin Catalog

1. Open **Dashboard -> Plugins -> Repositories**
2. Add `https://raw.githubusercontent.com/voc0der/jellyfin-plugin-ytdl-material/main/manifest.json`
3. Install **ytdl-material** from **Catalog**
4. Restart Jellyfin

> [!NOTE]
> Full repository of this author's plugins: [voc0der/jellyfin-plugins](https://github.com/voc0der/jellyfin-plugins).

### Manual Install

1. Download the latest ZIP from the releases page
2. Extract it into your Jellyfin plugins directory
3. Restart Jellyfin

## Setup

1. In ytdl-material, generate the admin API key under Settings, Main, Server
2. Open **Dashboard -> Plugins -> ytdl-material**
3. Enter ytdl-material's address as the Jellyfin server reaches it, such as `http://ytdl-material:17442`, and the key
4. Press **Test connection**: it checks the connection, the key, the API and playback
5. Save. The library appears under My Media once the first synchronization finishes

| Setting | Default |
| --- | --- |
| Enable integration | Enabled |
| ytdl-material internal URL | Required |
| Admin API key | Required |
| Library display name | YouTube |
| Synchronization interval | 60 minutes |
| Import channels | Enabled |
| Import playlists | Enabled |
| Import standalone videos | Enabled |
| Import subscriptions | Enabled |
| Import audio-only media | Disabled |
| Audio-only only available in playlists | Enabled |
| Import Shorts | Enabled |
| Synchronize deletions | Enabled |
| Allow ytdl-material transcoding | Enabled |
| Allow Jellyfin transcoding | Disabled |
| Playback preparation timeout | 120 seconds |
| Filter content by user | Enabled |
| Debug logging | Disabled |

To keep the key out of Jellyfin's configuration, set `YTDL_MATERIAL_ADMIN_API_KEY_FILE` (a path to a file holding the key) or `YTDL_MATERIAL_ADMIN_API_KEY` in Jellyfin's environment instead. HTTPS certificates are verified, except on private and loopback addresses, where self-signed certificates are accepted.

## How it works

The plugin creates the library's items itself, from ytdl-material's records, with ids derived from ytdl-material's file ids. Each item plays from a signed link to the plugin's own endpoint on Jellyfin's loopback address, which streams the file from ytdl-material with the admin key. Clients only ever see Jellyfin. When ytdl-material is down or a synchronization fails, the library stays as it was. Details are in [docs/DESIGN.md](docs/DESIGN.md).

## Build Manually

See [CONTRIBUTING.md](CONTRIBUTING.md) for development information.
