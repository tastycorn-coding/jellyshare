![Jellyshare](images/logo.jpg)

# Jellyshare (Early Testing)

A Jellyfin plugin that brings movies and TV shows from friends' Jellyfin servers into your own library. When you and a friend both have something, your copy is the one that plays.

Targets Jellyfin 12.4 (.NET 10). Friends' servers can run older Jellyfin versions; only this plugin has to match yours.

## How it works

1. **Your friend** makes a key for you on their Jellyshare page: a name, and the libraries it opens. They send you the key and their server address (for example a Cloudflare Tunnel hostname).
2. **You** enter both under **Add Friend** on your own Jellyshare page.
   - If a friend doesn't run Jellyshare, use a username instead: they create a normal (not administrator) user on their server for you, with access to only the libraries they want to share. Jellyshare logs in once and keeps only the access token, never the password.
3. **Sync** lists the friend's movies, shows and episodes and writes one `.strm` file per movie or episode into the Jellyshare folders. It runs daily at 3am, right after you add a friend or save settings, and whenever you click **Sync now**.
   - Layout: a folder per friend, named after them, with one `.strm` per movie or episode and nothing else: `Movies\Alice\Title (Year) [tmdbid-1]\Title (Year) [tmdbid-1].strm` and `Shows\Alice\Show (Year) [tvdbid-1]\Season 01\Show S01E01.strm`.
   - Each friend folder has one hidden file, `.jellyshare-friend`, holding the friend's id. Renaming a friend renames their folder; two friends with the same name get `Alice` and `Alice (2)`. A folder of your own with a friend's name is never used.
   - Jellyfin treats every folder directly inside a Shows library folder as a show, so each friend's Shows folder is added to your Shows library as a folder of its own (and the Jellyshare Shows folder itself is taken out). Jellyshare does this on every sync as friends come, go and are renamed.
   - A folder is only deleted if it holds no video file of its own, so media put in a friend's folder by mistake is never lost.
   - All friends are fetched at the same time, and each friend's movies, shows and episodes in parallel, compressed, a few pages at once. Priority is applied afterwards, in list order.
   - Only files whose content changed are rewritten, and Jellyfin is asked to rescan only the folders that changed, the same way it reacts to files changing on disk. A sync that changes more than 300 folders (such as the first import) triggers one full library scan instead.
4. **Duplicates**: the priority order is your own copy, then friends in the order listed.
   - **Movies** are matched by TMDB or IMDb ID (title and year as a fallback). Each movie appears once.
   - **Shows** are matched per episode: the show's TVDB, TMDB or IMDb ID plus season and episode number, and the episode's own TVDB or IMDb ID where known. A friend's episodes fill only the gaps in what you have. A double episode (S01E01-E02) covers both numbers.
5. **Playback**: each `.strm` points to `http://127.0.0.1:<port>/Jellyshare/Stream/...?sig=...`, your server's own local address. Apps stream from your server as usual, and your server fetches the file from the friend server-side, without looping out through Cloudflare and back. The friend's login never reaches your apps. The stream endpoint only answers requests made on the server itself: it refuses anything carrying a forwarding header (Cloudflare, reverse proxies) or addressed to a name other than `127.0.0.1`/`localhost`, which is what a reverse proxy passes on. The signature limits a link to that one file.
   - **Who may stream**: Jellyfin's own stream addresses work without a login for anyone who knows an item's id. For friends' media Jellyshare is stricter: a request without a login is only answered if one of your users just asked to play that item (same play session, or same place), or if it comes from a device on your own network using a local address (which then always relays through your server). Anyone else is refused.
   - Apps built on Jellyfin's web code (web, Android phone, desktop, LG/Samsung TV) would normally try to play a `.strm` address directly. A filter on the playback-info response makes them stream through your server instead.

6. **Direct to friend**: when the friend also runs Jellyshare, apps stream straight from the friend's server and the video never passes through yours.
   - Links are signed with the key your friend made for you; the key itself is never in a link. If you log in with a username instead, your Jellyshare registers with theirs and receives a secret for this. Each sync checks that registration and redoes it if it was revoked, or if the friend installed Jellyshare since.
   - When an app asks your server how to play a friend's movie or episode, the answer contains a fresh link: `https://<friend>/Jellyshare/Direct/<peer>/<item>?t=<time>&sig=<signature>`. Apps that use your server's stream address instead (most native TV and phone apps) are redirected to such a link.
   - The friend's server serves the file only if the signature is valid, the link is under 24 hours old, it was played within the last 2 hours, and the item is in a library your key opens. (With a username: that user can still see the item and is allowed to play it, so not disabled, and with playback and remote access on.) The friend can change both times, and can revoke you on their Jellyshare page, which stops your links at once.
   - When video does relay, the plugin streams the friend's file to the app itself (in 1 MB chunks) instead of Jellyfin fetching it from the plugin over a local connection first.
   - Falls back to relaying through your server when the friend doesn't run Jellyshare, their tunnel uses Cloudflare Access (apps can't send its headers), the video has to be converted for the app, or the app is listed under "Apps that always relay".

7. **Subtitles** are left to Jellyfin; Jellyshare has no part in them.
   - Subtitles inside a friend's video appear and work as for any other video. When an app can't read them out of the video itself, Jellyfin does, and has to read the friend's whole file across the internet to get them, so the first time can take minutes.
   - A friend's separate subtitle files (`.srt` next to the video) don't come across. Download subtitles in Jellyfin as you would for your own media; they are saved next to the `.strm` and stay there as long as the title does.

8. **Recently Added**: each friend has a "Keep out of Recently Added" checkbox. Jellyfin fills "Recently Added" by date added, so Jellyshare sets that friend's movies, shows, seasons and episodes to a date added of 1 January 2000. They still appear everywhere else, but sort last when a library is sorted by date added. Unticking restores the date Jellyshare created each file. New items are handled as Jellyfin adds them, and every sync rechecks existing ones.

**Read-only keys**

Each friend gets a key of their own, made under *Make a key for a friend*. It starts with `jsk_` and is shown once; if it gets lost, revoke it and make another.

- **What a key can do:** list the movies and shows in the libraries you ticked, and play them. Nothing else: Jellyfin itself doesn't accept it anywhere, so it can't sign in, see your users, or change or delete anything.
- **What you can change later:** tick or untick libraries on the friend's row at any time, or revoke the key. Both work at once, also for links already handed out. The friend's list catches up at their next sync.
- **Never hand out Jellyfin's own API keys** (Dashboard → API Keys). Those are full administrator keys, and Jellyfin has no read-only kind. Jellyshare refuses them under Add Friend.
- **Treat a key like a password.** Anyone who has it can watch what it opens. It travels in a request header, never in an address, so it doesn't end up in logs, and Jellyshare never sends it to the browser again.
- **Moving a friend from a username to a key:** click **Reconnect** on their row and paste the key. Their movies, episodes and watched status stay. Jellyshare signs the old login out, and your friend can then delete the user they made for you.

**Friends of friends**

A watches B, and B watches C. C's library can reach A through B, but only when all three agree:

| Who | Setting | Default |
|---|---|---|
| C (the owner) | "Let them pass your library on to their friends", on B's row under *Friends watching your library* | Off |
| B (in the middle) | "Also share your friends' libraries with them", on A's row under *Friends watching your library* | Off |
| A (watching) | "Include their friends' libraries", on B's row under *Friends* | On (no effect until B and C allow it) |

- **Video always comes straight from C.** B only answers with redirects. When A's app can play the file, it streams from C. When A has to convert it, or the app is set to always relay, A's server fetches it from C. B never downloads and re-uploads friends-of-friends video.
- **Only C's libraries that can stream directly are passed on.** If C doesn't run Jellyshare or uses Cloudflare Access, B doesn't offer C's library to friends of friends.
- **One step only.** A never passes C's media on further. Items that came through a friend are marked in their `.strm` address and left out of A's own list for its friends.
- **Direct friends come first.** If one of A's direct friends has a title, A gets it from them, whatever the list order. Friends-of-friends items fill only what's left.
- **C keeps control.** C's server refuses passed-on links unless C allows it for B. Removing B's address marker from a link breaks its signature. Revoking B stops everything at once. A's key or login for B is never sent to C.
- **Sharing a library doesn't pass friends' media on.** The users of friends who run Jellyshare are refused everything about friends' media on your server (playback info, converting, details) except through these rules, even if you gave them access to the library holding Jellyshare's folders. That stays so after you revoke them.
- **Friends with a username instead of a key:** if they don't run Jellyshare, it can't tell the user you made for them apart from your own household's. Don't give that user access to the libraries holding Jellyshare's folders, or they get your friends' media without the owners agreeing.
- **Limits:** these switches are an agreement between plugins, not a lock. A friend with full access to your files could always copy them. Give each friend a key of their own; a friend who uses a username should have one no person also uses.
- **Where it shows:** friends-of-friends titles appear under B in A's library and follow B's "Keep out of Recently Added" setting.

**Managing friends**
- **Reconnect**: if a friend revokes your key, sync stops with "Their server refused the key"; get a new one, click **Reconnect** and paste it. With a username: if a friend signs out the "Jellyshare plugin" device, or changes the password of the user they made for you, sync stops with "Login expired". Click **Reconnect** and enter the password. The friend keeps the same id, so their movies and episodes (and your watched status on them) stay put.
- **Remove**: forgets the friend's key (or signs out of their server and drops your registration there), and syncs straight away so their items leave your library.
- **Settings are safe to save at any time**: the settings page only changes its own fields. Friends, keys, logins and secrets are kept even if a sync or a friend's server changed them since the page loaded. Login tokens and secrets are never sent to the browser at all, except a new key, once, when you make it.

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

1. Set **Movies folder** to an empty folder, e.g. `C:\Media\Jellyshare\Movies`, and add it to your Movies library.
2. Set **Shows folder** to a separate empty folder, e.g. `C:\Media\Jellyshare\Shows`, and add it to the **same Shows library as your own TV folder**, so a show you partly own appears as one show. On the first sync Jellyshare swaps it for one folder per friend inside it. If you skip this step and have exactly one Shows library, Jellyshare uses that one.
3. Add a friend under **Add Friend**. The first sync starts straight away.

Either folder can be left blank to skip movies or shows.

## Connections

Any HTTPS address works. Plain `http://` is only accepted for addresses on your own network (`192.168.x.x`, `10.x.x.x` and so on), because the key or login would otherwise cross the internet unencrypted.

When relaying video, your server follows a friend's redirects only to their own server or to other public `https` servers (friends of friends), never into your home network, also not through a name that leads there. Other requests to friends don't follow redirects at all. What a friend's server may send is limited (64 MB per page of a list once unpacked, 500,000 items of a kind), and one odd title in their library is skipped rather than stopping the sync. Cloudflare Tunnel is the current plan. If the friend protects their tunnel with Cloudflare Access, enter a service token under "Cloudflare Access (optional)".

## Known limits

- **Episode numbering**: if you and a friend number a show differently (aired vs DVD order, or absolute numbering for anime), episodes may not line up, giving gaps or doubles. The episode's own IDs catch some of these.
- **One show, not two**: Jellyfin merges a show across folders by its TVDB id (or IMDb id if it has no TVDB id). If your copy of a show and the friend's end up with different ids, it can still appear twice; fixing the show's metadata in Jellyfin (Identify) joins them.
- **Large libraries**: every sync fetches the friend's full list. Fine for thousands of episodes; a changes-only sync would help for very large libraries.
- **Direct links and apps**: not yet tested with each Jellyfin app. An app that doesn't follow redirects can be listed under "Apps that always relay".

## Tests

```powershell
dotnet test
```

Covers direct-link signing, expiry and idle limits, stream-address parsing, what sync imports (ownership, friend priority, gap-filling, double episodes, specials, shows tagged differently by different friends) and the files it writes and removes (friend folders named and renamed, real video never deleted, old layouts cleaned up), which seasons and shows hide with an offline friend, who may stream without a login, read-only keys, what is accepted from a friend's server (paging, limits, odd names, redirects, errors), and that secrets stay out of the settings page. Runs on .NET 10, like the plugin.
