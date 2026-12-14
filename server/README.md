# Jellyfin Library for Debian

## 1. On the Debian server (once)

1. Extract this ZIP and open a terminal in the extracted folder.
2. Run `bash setup-jellyfin-share.sh`
3. Type a Samba password when asked (only the first time). That is the only question.

Setup finds Jellyfin (Docker, Podman or a native service), its Shows and Movies libraries, and the server's
address by itself. It shares the libraries read-only, prepares the **JellyfinUpload** share and a Debian service
that publishes uploads without replacing existing files, and leaves the app's settings on the server.

To choose folders or answers yourself: `bash setup-jellyfin-share.sh --manual`

To update the server after a new release, run `bash setup-jellyfin-share.sh` again from the new files: it
installs the new upload service in place (the Samba password is only asked the first time).

The setup log is saved as `jellyfin-setup-log.txt` in your home folder (and Desktop, if there is one).

## 2. On Windows

1. Open **Jellyfin Library** (`Jellyfin-Library.exe`).
2. In **Connect to Server**, enter the server's address and the Samba password. The app signs Windows in to the
   shares, remembers the sign-in, and reads its settings from the server.
3. Sign in to Jellyfin with an administrator account when asked (for library updates).

Drop episodes, subtitles or movies on the app, or put them in the Inbox folder: they are sorted automatically.
**Settings > Start with Windows** keeps it running in the background.

Inbox folders:
- **REPLACE**: an episode put here takes the place of the one on the server, whatever its quality. The old
  video is moved to `.jellyfin-upload/replaced/` on the server and deleted from there after 1 day; its
  subtitles are renamed to follow the new video. That folder is the only place anything is ever deleted.
- An episode put in the Inbox itself replaces the server's copy only when it is clearly better (higher
  resolution, or the same with a quarter more bit rate), the same way as REPLACE.
- Subtitles whose name has no language get one from their text (Arabic, English, Japanese ...), so Jellyfin
  and Bazarr show the right language.
- **ALREADY THERE**: files that were already on the server. They are not sorted again; delete them when done.
- **UNFOUND**: subtitles whose episode is not on the server yet. They are tried again after a new video is added, and every 6 hours.

## When something goes wrong

Send the newest file in the **Logs** folder beside the Windows app (Activity log › Log files › Open Logs Folder). Each sort has its own file (the newest 20 are kept), listing only problems.
After setup, the server's log is also copied into that folder as **Jellyfin Library - Server Setup Log.txt**.

If an upload stays queued, the server administrator can check
`journalctl -u jellyfin-library-upload.service -n 50 --no-pager`.
