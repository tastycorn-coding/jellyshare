# Jellyshare

A Jellyfin plugin that brings movies and TV shows from friends' Jellyfin servers into your own library. When you and a friend both have something, your copy is the one that plays.

Targets Jellyfin 10.11 (.NET 9).

## How it works

1. **Your friend** creates a normal (not administrator) user on their server for you, with access to only the libraries they want to share. Jellyfin enforces those limits.
2. **You** add the friend in Jellyshare's settings page with their server address (for example a Cloudflare Tunnel hostname), the username and the password. Jellyshare logs in once and keeps only the access token.
3. **Sync** lists the friend's movies, shows and episodes and writes one `.strm` file per movie or episode into the Jellyshare folders. It runs daily at 3am, right after you add a friend or save settings, and whenever you click **Sync now**.
4. **Duplicates**: the priority order is your own copy, then friends in the order listed.
   - **Movies** are matched by TMDB or IMDb ID (title and year as a fallback). Each movie appears once.
   - **Shows** are matched per episode: the show's TVDB, TMDB or IMDb ID plus season and episode number, and the episode's own TVDB or IMDb ID where known. A friend's episodes fill only the gaps in what you have. A double episode (S01E01-E02) covers both numbers.
5. **Playback**: each `.strm` points to `http://127.0.0.1:<port>/Jellyshare/Stream/...?sig=...`, your server's own local address. Apps stream from your server as usual, and your server fetches the file from the friend server-side, without looping out through Cloudflare and back. The friend's login never reaches your apps. The stream endpoint only answers requests made on the server itself (not ones that come in through Cloudflare or a reverse proxy), and the signature limits a link to that one file.
   - Apps built on Jellyfin's web code (web, Android phone, desktop, LG/Samsung TV) would normally try to play a `.strm` address directly. A filter on the playback-info response makes them stream through your server instead.

If a friend's server is offline during a sync, their files are left in place rather than deleted. A friend's movie or episode is removed when the friend no longer has it, when you get your own copy, or when you remove the friend.

Episodes the friend's server lists as missing (no file), and files that are themselves someone's `.strm`, are skipped.

## Install (local server)

```powershell
.\install.ps1
```

Then restart Jellyfin, open **Dashboard → Plugins → Jellyshare** and:

1. Set **Movies folder** to an empty folder, e.g. `C:\Media\Jellyshare\Movies`, and add it to your Movies library.
2. Set **Shows folder** to a separate empty folder, e.g. `C:\Media\Jellyshare\Shows`, and add it to the **same Shows library as your own TV folder**, so a show you partly own appears as one show.
3. Add a friend. The first sync starts straight away.

Either folder can be left blank to skip movies or shows.

## Connections

Any HTTPS address works. Cloudflare Tunnel is the current plan. If the friend protects their tunnel with Cloudflare Access, enter a service token under "Cloudflare Access (optional)".

## Known limits

- **Episode numbering**: if you and a friend number a show differently (aired vs DVD order, or absolute numbering for anime), episodes may not line up, giving gaps or doubles. The episode's own IDs catch some of these.
- **One show, not two**: merging your episodes and a friend's into one show depends on Jellyfin combining same-named shows within a library. Still to be confirmed on a live server.
- **Large libraries**: every sync fetches the friend's full list. Fine for thousands of episodes; a changes-only sync would help for very large libraries.

## Not done yet

- **Direct to friend (planned next):** when the friend also runs Jellyshare, apps get a short-lived link straight to the friend's server, so the video skips your server entirely. Links expire after 2 hours without playback or 24 hours in total (both configurable by the friend), and die immediately when the friendship's secret is changed. Apps that don't follow redirects fall back to relaying through your server.
- Showing a friend's copy as an alternate version of a movie you already own (higher quality, or a fallback when your file is missing)
- A "Share" page so friends can invite you without making a user by hand
- Hiding a friend's movies while their server is offline
- Separate subtitle files on the friend's server (subtitles inside the video file work)
