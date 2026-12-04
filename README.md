# Jellyshare (Early Testing)

A Jellyfin plugin that brings movies and TV shows from friends' Jellyfin servers into your own library. When you and a friend both have something, your copy is the one that plays.

Targets Jellyfin 10.11 (.NET 9).

## How it works

1. **Your friend** creates a normal (not administrator) user on their server for you, with access to only the libraries they want to share. Jellyfin enforces those limits.
2. **You** add the friend in Jellyshare's settings page with their server address (for example a Cloudflare Tunnel hostname), the username and the password. Jellyshare logs in once and keeps only the access token.
3. **Sync** lists the friend's movies, shows and episodes and writes one `.strm` file per movie or episode into the Jellyshare folders. It runs daily at 3am, right after you add a friend or save settings, and whenever you click **Sync now**.
   - Layout: `Movies\<friend id>\Title (Year) [tmdbid-1]\Title (Year) [tmdbid-1].strm` and `Shows\Show (Year) [tvdbid-1]\Season 01\Show S01E01.strm`. Show folders sit directly in the Shows folder, because Jellyfin treats every top-level folder of a Shows library as a show. They are shared by friends: each `.strm` address names the friend it comes from.
   - All friends are fetched at the same time, and each friend's movies, shows and episodes in parallel. Priority is applied afterwards, in list order.
   - Only files whose content changed are rewritten, and Jellyfin is asked to rescan only the folders that changed, the same way it reacts to files changing on disk. A sync that changes more than 300 folders (such as the first import) triggers one full library scan instead.
4. **Duplicates**: the priority order is your own copy, then friends in the order listed.
   - **Movies** are matched by TMDB or IMDb ID (title and year as a fallback). Each movie appears once.
   - **Shows** are matched per episode: the show's TVDB, TMDB or IMDb ID plus season and episode number, and the episode's own TVDB or IMDb ID where known. A friend's episodes fill only the gaps in what you have. A double episode (S01E01-E02) covers both numbers.
5. **Playback**: each `.strm` points to `http://127.0.0.1:<port>/Jellyshare/Stream/...?sig=...`, your server's own local address. Apps stream from your server as usual, and your server fetches the file from the friend server-side, without looping out through Cloudflare and back. The friend's login never reaches your apps. The stream endpoint only answers requests made on the server itself (not ones that come in through Cloudflare or a reverse proxy), and the signature limits a link to that one file.
   - Apps built on Jellyfin's web code (web, Android phone, desktop, LG/Samsung TV) would normally try to play a `.strm` address directly. A filter on the playback-info response makes them stream through your server instead.

6. **Direct to friend**: when the friend also runs Jellyshare, apps stream straight from the friend's server and the video never passes through yours.
   - When you add the friend, your Jellyshare registers with theirs, logged in as the user they made for you, and receives a secret. Each sync checks that registration and redoes it if it was revoked, or if the friend installed Jellyshare since.
   - When an app asks your server how to play a friend's movie or episode, the answer contains a fresh link: `https://<friend>/Jellyshare/Direct/<peer>/<item>?t=<time>&sig=<signature>`. Apps that use your server's stream address instead (most native TV and phone apps) are redirected to such a link.
   - The friend's server serves the file only if the signature is valid, the link is under 24 hours old, it was played within the last 2 hours, and the user they made for you can still see the item. The friend can change both times, and can revoke your server on their Jellyshare page, which stops its links at once.
   - When video does relay, the plugin streams the friend's file to the app itself (in 1 MB chunks) instead of Jellyfin fetching it from the plugin over a local connection first.
   - Falls back to relaying through your server when the friend doesn't run Jellyshare, their tunnel uses Cloudflare Access (apps can't send its headers), the video has to be converted for the app, or the app is listed under "Apps that always relay".

7. **Recently Added**: each friend has a "Keep out of Recently Added" checkbox. Jellyfin fills "Recently Added" by date added, so Jellyshare sets that friend's movies, shows, seasons and episodes to a date added of 1 January 2000. They still appear everywhere else, but sort last when a library is sorted by date added. Unticking restores the date Jellyshare created each file. New items are handled as Jellyfin adds them, and every sync rechecks existing ones.

**Friends of friends**

A watches B, and B watches C. C's library can reach A through B, but only when all three agree:

| Who | Setting | Default |
|---|---|---|
| C (the owner) | "Let them pass your library on to their friends", on B's row under *Friends' servers watching your library* | Off |
| B (in the middle) | "Also share your friends' libraries with them", on A's row under *Friends' servers watching your library* | Off |
| A (watching) | "Include their friends' libraries", on B's row under *Friends* | On (no effect until B and C allow it) |

- **Video always comes straight from C.** B only answers with redirects. When A's app can play the file, it streams from C. When A has to convert it, or the app is set to always relay, A's server fetches it from C. B never downloads and re-uploads friends-of-friends video.
- **Only C's libraries that can stream directly are passed on.** If C doesn't run Jellyshare or uses Cloudflare Access, B doesn't offer C's library to friends of friends.
- **One step only.** A never passes C's media on further. Items that came through a friend are marked in their `.strm` address and left out of A's own list for its friends.
- **Direct friends come first.** If one of A's direct friends has a title, A gets it from them, whatever the list order. Friends-of-friends items fill only what's left.
- **C keeps control.** C's server refuses passed-on links unless C allows it for B. Removing B's address marker from a link breaks its signature. Revoking B or disabling B's user stops everything at once. A's login for B is never sent to C.
- **Limits:** these switches are an agreement between plugins, not a lock. A friend with full access to your files could always copy them. Each friend's server should log in with its own user, not one a person also uses.
- **Where it shows:** friends-of-friends titles appear under B in A's library and follow B's "Keep out of Recently Added" setting.

**Managing friends**
- **Reconnect**: if a friend signs out the "Jellyshare plugin" device, or changes the password of the user they made for you, sync stops with "Login expired". Click **Reconnect** and enter the password. The friend keeps the same id, so their movies and episodes (and your watched status on them) stay put.
- **Remove**: signs out of the friend's server, drops your direct-link registration there, and syncs straight away so their items leave your library.
- **Settings are safe to save at any time**: the settings page only changes its own fields. Friends, logins, registrations and secrets are kept even if a sync or a friend's server changed them since the page loaded.

If a friend's server is offline during a sync, their files are left in place rather than deleted. A friend's movie or episode is removed when the friend no longer has it, when you get your own copy, or when you remove the friend.

Episodes the friend's server lists as missing (no file), and files that are themselves someone's `.strm`, are skipped.

## Install from the plugin catalog (recommended for friends)

1. In Jellyfin, open **Dashboard → Plugins → Repositories** (in 10.11: **Dashboard → Plugins → Manage repositories**) and add:
   - Name: `Jellyshare`
   - URL: `https://raw.githubusercontent.com/tastycorn-coding/jellyshare/main/manifest.json`
2. Open **Catalog**, find **Jellyshare** under General, and install it.
3. Restart Jellyfin.

Updates then appear in the catalog like any other plugin's.

## Releasing a new version

```powershell
.\release.ps1 -Version 0.2.0 -Changelog "What changed"
```

The script sets the version, builds, zips the plugin into `dist\`, and adds the version to `manifest.json`. It then prints the two commands that publish the release (`git push` for the manifest, and `gh release create` for the zip).

## Install (local server, for development)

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

- **Direct links and apps**: not yet tested with each Jellyfin app. An app that doesn't follow redirects can be listed under "Apps that always relay".

## Tests

```powershell
dotnet test
```

Covers direct-link signing, expiry and idle limits, stream-address parsing, what sync imports (ownership, friend priority, gap-filling, double episodes, specials, shows tagged differently by different friends) and the files it writes and removes (offline friends kept, unmarked folders never touched, old layout cleaned up). Runs on .NET 10; the plugin itself targets .NET 9 to match Jellyfin.

## Not done yet

- Showing a friend's copy as an alternate version of a movie you already own (higher quality, or a fallback when your file is missing)
- A "Share" page so friends can invite you without making a user by hand
- Hiding a friend's movies while their server is offline
- Separate subtitle files on the friend's server (subtitles inside the video file work)
