# Jellyshare

A Jellyfin plugin that brings movies from friends' Jellyfin servers into your own library. When you and a friend both have a movie, your copy is the one that plays.

Targets Jellyfin 10.11 (.NET 9).

## How it works

1. **Your friend** creates a normal (not administrator) user on their server for you, with access to only the libraries they want to share. Jellyfin enforces those limits.
2. **You** add the friend in Jellyshare's settings page with their server address (for example a Cloudflare Tunnel hostname), the username and the password. Jellyshare logs in once and keeps only the access token.
3. **Sync** (every 6 hours, or on demand) lists the friend's movies and writes one `.strm` file per movie into the Jellyshare folder. Add that folder to a Movies library.
4. **Duplicates** are matched by TMDB or IMDb ID (title and year as a fallback). The priority order is your own copy, then friends in the order listed. Each movie appears once.
5. **Playback**: each `.strm` points to `https://<your server>/Jellyshare/Stream/...?sig=...` on your own server, which fetches the file from the friend server-side. The friend's login never reaches your players. The signature limits a link to that one movie.

If a friend's server is offline during a sync, their movies are left in place rather than deleted. A friend's movies are removed when the friend no longer has them, when you get your own copy, or when you remove the friend.

## Install (local server)

```powershell
.\install.ps1
```

Then restart Jellyfin, open **Dashboard → Plugins → Jellyshare** and:

1. Set **Jellyshare folder** to an empty folder, e.g. `C:\Media\Jellyshare`, and add it to a Movies library.
2. Set **Your server's address** to the URL your players use.
3. Add a friend, then click **Sync now**.

## Connections

Any HTTPS address works. Cloudflare Tunnel is the current plan. If the friend protects their tunnel with Cloudflare Access, enter a service token under "Cloudflare Access (optional)".

## Not done yet

- TV shows
- Showing a friend's copy as an alternate version of a movie you already own (higher quality, or a fallback when your file is missing)
- A "Share" page so friends can invite you without making a user by hand
- Hiding a friend's movies while their server is offline
