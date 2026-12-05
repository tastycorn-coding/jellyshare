![Jellyshare](images/logo.jpg)

# Jellyshare (Early Testing)

A Jellyfin plugin that brings movies and TV shows from friends' Jellyfin servers into your own library. When you and a friend both have something, your copy is the one that plays.

Targets Jellyfin 12.4 (.NET 10). Friends' servers can run older Jellyfin versions; only this plugin has to match yours.

## How it works

1. **Your friend** creates a normal (not administrator) user on their server for you, with access to only the libraries they want to share. Jellyfin enforces those limits.
2. **You** add the friend under **Add Friend** on Jellyshare's settings page, with their server address (for example a Cloudflare Tunnel hostname), the username and the password. Jellyshare logs in once and keeps only the access token, never the password.
3. **Sync** lists the friend's movies, shows and episodes and writes one `.strm` file per movie or episode into the Jellyshare folders. It runs daily at 3am, right after you add a friend or save settings, and whenever you click **Sync now**.
   - Layout: a folder per friend, named after them, with one `.strm` per movie or episode and nothing else: `Movies\Alice\Title (Year) [tmdbid-1]\Title (Year) [tmdbid-1].strm` and `Shows\Alice\Show (Year) [tvdbid-1]\Season 01\Show S01E01.strm`.
   - Each friend folder has one hidden file, `.jellyshare-friend`, holding the friend's id. Renaming a friend renames their folder; two friends with the same name get `Alice` and `Alice (2)`. A folder of your own with a friend's name is never used.
   - Jellyfin treats every folder directly inside a Shows library folder as a show, so each friend's Shows folder is added to your Shows library as a folder of its own (and the Jellyshare Shows folder itself is taken out). Jellyshare does this on every sync as friends come, go and are renamed.
   - A folder is only deleted if it holds no video file of its own, so media put in a friend's folder by mistake is never lost.
   - All friends are fetched at the same time, and each friend's movies, shows and episodes in parallel. Priority is applied afterwards, in list order.
   - Only files whose content changed are rewritten, and Jellyfin is asked to rescan only the folders that changed, the same way it reacts to files changing on disk. A sync that changes more than 300 folders (such as the first import) triggers one full library scan instead.
4. **Duplicates**: the priority order is your own copy, then friends in the order listed.
   - **Movies** are matched by TMDB or IMDb ID (title and year as a fallback). Each movie appears once.
   - **Shows** are matched per episode: the show's TVDB, TMDB or IMDb ID plus season and episode number, and the episode's own TVDB or IMDb ID where known. A friend's episodes fill only the gaps in what you have. A double episode (S01E01-E02) covers both numbers.
5. **Playback**: each `.strm` points to `http://127.0.0.1:<port>/Jellyshare/Stream/...?sig=...`, your server's own local address. Apps stream from your server as usual, and your server fetches the file from the friend server-side, without looping out through Cloudflare and back. The friend's login never reaches your apps. The stream endpoint only answers requests made on the server itself: it refuses anything carrying a forwarding header (Cloudflare, reverse proxies) or addressed to a name other than `127.0.0.1`/`localhost`, which is what a reverse proxy passes on. The signature limits a link to that one file.
   - Apps built on Jellyfin's web code (web, Android phone, desktop, LG/Samsung TV) would normally try to play a `.strm` address directly. A filter on the playback-info response makes them stream through your server instead.

6. **Direct to friend**: when the friend also runs Jellyshare, apps stream straight from the friend's server and the video never passes through yours.
   - When you add the friend, your Jellyshare registers with theirs, logged in as the user they made for you, and receives a secret. Each sync checks that registration and redoes it if it was revoked, or if the friend installed Jellyshare since.
   - When an app asks your server how to play a friend's movie or episode, the answer contains a fresh link: `https://<friend>/Jellyshare/Direct/<peer>/<item>?t=<time>&sig=<signature>`. Apps that use your server's stream address instead (most native TV and phone apps) are redirected to such a link.
   - The friend's server serves the file only if the signature is valid, the link is under 24 hours old, it was played within the last 2 hours, and the user they made for you can still see the item. The friend can change both times, and can revoke your server on their Jellyshare page, which stops its links at once.
   - When video does relay, the plugin streams the friend's file to the app itself (in 1 MB chunks) instead of Jellyfin fetching it from the plugin over a local connection first.
   - Falls back to relaying through your server when the friend doesn't run Jellyshare, their tunnel uses Cloudflare Access (apps can't send its headers), the video has to be converted for the app, or the app is listed under "Apps that always relay".

7. **Subtitles**: the friend's text subtitles, both separate files (`.srt`, `.ass`, `.ssa`, `.vtt`) and ones inside the video, are listed inside each movie's or episode's `.strm`, so one file holds both the video link and its subtitles. Nothing is downloaded ahead. Ones inside the video come from the friend's server too, so your server never reads the whole movie across the internet to get them out (which took minutes). Image subtitles inside the video (PGS) are left to Jellyfin.
   - When you start playing, they appear in the app's subtitle menu with their language, title and forced/SDH flags. Picking one makes your server fetch it from the friend right then, converted by the friend's Jellyfin to a format the app takes (WebVTT for most). It's kept in memory for 30 minutes, never saved to disk.
   - This works whether the video comes directly from the friend or relays through your server.
   - **Burning in** (when an app can't show subtitles itself and asks Jellyfin to draw them onto the video) doesn't work for these subtitles. Subtitles inside the video file can still be burned in.
   - For friends of friends, the friend in the middle fetches the subtitle from the owner when asked. Subtitles are small, so this is the one thing that passes through them.
   - Subtitle files that Jellyshare 0.2.x downloaded next to `.strm` files are removed on the first sync after updating. Subtitles you or a subtitle plugin saved there are never touched.

8. **Recently Added**: each friend has a "Keep out of Recently Added" checkbox. Jellyfin fills "Recently Added" by date added, so Jellyshare sets that friend's movies, shows, seasons and episodes to a date added of 1 January 2000. They still appear everywhere else, but sort last when a library is sorted by date added. Unticking restores the date Jellyshare created each file. New items are handled as Jellyfin adds them, and every sync rechecks existing ones.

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
- **Sharing a library doesn't pass friends' media on.** The users of friends who run Jellyshare are refused everything about friends' media on your server (playback info, converting, details) except through these rules, even if you gave them access to the library holding Jellyshare's folders.
- **Friends without Jellyshare:** Jellyshare can't tell the user you made for them apart from your own household's. Don't give that user access to the libraries holding Jellyshare's folders, or they get your friends' media without the owners agreeing.
- **Limits:** these switches are an agreement between plugins, not a lock. A friend with full access to your files could always copy them. Each friend's server should log in with its own user, not one a person also uses.
- **Where it shows:** friends-of-friends titles appear under B in A's library and follow B's "Keep out of Recently Added" setting.

**Managing friends**
- **Reconnect**: if a friend signs out the "Jellyshare plugin" device, or changes the password of the user they made for you, sync stops with "Login expired". Click **Reconnect** and enter the password. The friend keeps the same id, so their movies and episodes (and your watched status on them) stay put.
- **Remove**: signs out of the friend's server, drops your direct-link registration there, and syncs straight away so their items leave your library.
- **Settings are safe to save at any time**: the settings page only changes its own fields. Friends, logins, registrations and secrets are kept even if a sync or a friend's server changed them since the page loaded.

**One copy of everything**
- Each movie and show appears once, and Jellyshare picks which copy plays: yours first, then friends in list order. There is no version list to choose from.
- When you add a movie or episode of your own, a sync runs about 3 minutes after the library goes quiet, so a friend's copy of it disappears straight away instead of at 3am. Removing one of yours brings a friend's copy back the same way.
- A show you partly own and friends' episodes of it are merged into one show. Jellyfin only does this with the library option "Automatically merge series that are spread across multiple folders", so Jellyshare turns it on for the library holding the friends' Shows folders (and rescans that once).

**Offline friends**
- Each friend's server is checked every 5 minutes. After two failed checks in a row, their movies and episodes are hidden from every user, in every app, including search, Latest and Next Up. A season or show is hidden too once all of its episodes are. A show you partly own, or that another friend fills in, stays with the episodes that still play.
- How: the items get the tag "Jellyshare offline", and Jellyshare adds that tag to every user's blocked tags (Dashboard → Users → Parental control), so Jellyfin itself leaves them out. The tag stays in users' blocked tags afterwards; it does nothing while no item has it.
- The first check (or sync) that reaches the friend shows everything again, watched status included. The settings page shows "Offline since …" on the friend.
- Switch it off with "Hide a friend's movies and episodes while their server is offline".
- Friends of friends are hidden when the friend in the middle is offline, not when only the owner is.

If a friend's server is offline during a sync, their files are left in place rather than deleted. A friend's movie or episode is removed when the friend no longer has it, when you get your own copy, or when you remove the friend.

Episodes the friend's server lists as missing (no file), and files that are themselves someone's `.strm`, are skipped.

## Install from the plugin catalog (recommended for friends)

1. In Jellyfin, open **Dashboard → Plugins → Repositories** and add:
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

1. Click **Set up folders**. It makes a `Jellyshare` folder in Jellyfin's data folder (on Windows `C:\ProgramData\Jellyfin\Server\Jellyshare`) with `Movies` and `Shows` inside, fills in the two folder settings, and adds them to your movies and shows libraries, whatever they're called. If you have several of a kind, it uses the one that held Jellyshare's folders before, else the first by name; if you have none, it makes one. Each friend's Shows folder is added to the shows library as they sync. Folders Jellyshare used before are taken out of your libraries and its files in them removed.
2. Or set **Movies folder** and **Shows folder** by hand to two separate empty folders, add the movies one to your Movies library, and let Jellyshare add each friend's Shows folder to your Shows library (it picks your only Shows library, or tells you to add them yourself).
3. Add a friend under **Add Friend**. The first sync starts straight away.

Either folder can be left blank to skip movies or shows.

## Connections

Any HTTPS address works. Plain `http://` is only accepted for addresses on your own network (`192.168.x.x`, `10.x.x.x` and so on), because the login and tokens would otherwise cross the internet unencrypted.

When relaying video, your server follows a friend's redirects only to their own server or to other public `https` servers (friends of friends), never into your home network. Other requests to friends don't follow redirects at all, and an answer is limited to 256 MB. Cloudflare Tunnel is the current plan. If the friend protects their tunnel with Cloudflare Access, enter a service token under "Cloudflare Access (optional)".

## Known limits

- **Episode numbering**: if you and a friend number a show differently (aired vs DVD order, or absolute numbering for anime), episodes may not line up, giving gaps or doubles. The episode's own IDs catch some of these.
- **One show, not two**: Jellyfin merges a show across folders by its TVDB id (or IMDb id if it has no TVDB id). If your copy of a show and the friend's end up with different ids, it can still appear twice; fixing the show's metadata in Jellyfin (Identify) joins them.
- **Large libraries**: every sync fetches the friend's full list, including each movie's and episode's streams (to list subtitle files). Fine for thousands of episodes; a changes-only sync would help for very large libraries.

- **Image subtitles**: separate `.sup` and `.sub`/`.idx` files are not offered. Image subtitles inside the video file work.
- **Direct links and apps**: not yet tested with each Jellyfin app. An app that doesn't follow redirects can be listed under "Apps that always relay".

## Tests

```powershell
dotnet test
```

Covers direct-link signing, expiry and idle limits, stream-address parsing, what sync imports (ownership, friend priority, gap-filling, double episodes, specials, shows tagged differently by different friends) and the files it writes and removes (friend folders named and renamed, real video never deleted, old layouts cleaned up), which seasons and shows hide with an offline friend, and subtitles (listed in the `.strm`, format chosen for the app, signed addresses, old downloaded copies removed). Runs on .NET 10, like the plugin.
