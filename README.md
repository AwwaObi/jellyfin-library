# Jellyfin Library

Drop episodes, movies and subtitles on a Windows app, and they land in the right place in your
[Jellyfin](https://jellyfin.org) library on a Debian server — named, sorted, with subtitles in the right
language and timed to the video.

**[Download the latest release](https://github.com/AwwaObi/jellyfin-library/releases/latest)** ·
[Project page](https://awwaobi.github.io/jellyfin-library/)

## What it does

- **Sorts automatically.** Episodes, movies and subtitles dropped on the app (or put in its Inbox folder) are
  matched to the right show and season and uploaded to the server over Samba.
- **Never overwrites by accident.** An episode replaces the server's copy only when it is clearly better
  (higher resolution, or the same with a quarter more bit rate) — or when you put it in **REPLACE**. The old
  file is kept for a day in `.jellyfin-upload/replaced/` first; that is the only place anything is ever deleted.
- **Subtitles done right.** Subtitles with no language in their name get one from their text (Arabic, English,
  Japanese …), so Jellyfin and Bazarr show the right language, and the app re-times them to the episode: an
  embedded text track first, then the audio. Uncertain matches are left for review, never saved.
- **Keeps Jellyfin up to date.** The app signs in to Jellyfin and refreshes the library after an upload.
- **One-command server setup.** The setup script finds Jellyfin (Docker, Podman or a native service), its Shows and
  Movies libraries and the server's address by itself.

## Setup

### 1. On the Debian server (once)

1. Download the release ZIP, extract it and open a terminal in the extracted folder.
2. Run `bash setup-jellyfin-share.sh` and type a Samba password when asked (the only question).

It shares the libraries read-only, prepares the **JellyfinUpload** share and a service that publishes uploads
without replacing existing files, and leaves the app's settings on the server.
To choose folders or answers yourself: `bash setup-jellyfin-share.sh --manual`.

### 2. On Windows

1. Run **Jellyfin-Setup.exe**. It installs the app, or updates an installed copy in place (settings and
   shortcuts kept). It can also extract the full source.
2. In **Connect to Server**, enter the server's address and the Samba password. The app signs Windows in to the
   shares and reads its settings from the server.
3. Sign in to Jellyfin with an administrator account when asked (for library updates).

**Settings › Start with Windows** keeps it running in the background.

### Inbox folders

| Folder | Meaning |
|---|---|
| Inbox | Sorted automatically; replaces the server's copy only when clearly better. |
| **REPLACE** | Always replaces the server's episode, whatever its quality. |
| **ALREADY THERE** | Files that were already on the server; delete them when done. |
| **UNFOUND** | Subtitles whose episode is not on the server yet; retried after new videos and every 6 hours. |

### When something goes wrong

The newest file in the **Logs** folder beside the app (**Activity log › Log files › Open Logs Folder**) lists
the problems of each sort.
On the server: `journalctl -u jellyfin-library-upload.service -n 50 --no-pager`.

## Building from source

The Windows app is plain C# for .NET Framework 4 — no SDK needed, only the compiler that ships with Windows:

```powershell
powershell -NoProfile -ExecutionPolicy RemoteSigned -File windows-app\Source\build.ps1
```

This builds `windows-app\Source\out\Jellyfin-Setup.exe` (the installer, with the source inside) and
`Jellyfin-Library.exe`. The tests and how to run them are in `windows-app/README-AR.md`.

| Path | What it is |
|---|---|
| `windows-app/Source/` | The Windows app (C#), its installer, the timing engine, and the PowerShell sorter, uploader and subtitle report it embeds |
| `windows-app/Tests/` | Tests for the sorter, uploads, timing engine, installer and drag and drop |
| `server/setup-jellyfin-share.sh` | One-time server setup (Samba shares, upload service) |
| `server/publish-media.py` | Server side: publishes uploads into the libraries |

## License

[GPL-3.0](LICENSE). Bundles [alass](https://github.com/kaegi/alass) for the server (GPL-3.0, `server/alass-LICENSE.txt`).
Not affiliated with the Jellyfin project; the Jellyfin logo belongs to its owners.
