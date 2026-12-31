# Design

## Responsibilities

```text
ytdl-material   owns the media, its metadata, its accounts, and who may see what
Jellyfin        owns the library views, playback, watch state, and its own users
this plugin     mirrors the first into the second, and streams between them
```

Nothing flows back. The plugin never writes to ytdl-material: it reads the catalog, thumbnails and
streams, and asks for playback links. Deleting, renaming or uninstalling anything in Jellyfin
leaves ytdl-material exactly as it was.

## The library

### Items are made by the plugin, not found by a scan

The obvious design, a folder of `.strm` files that Jellyfin scans, does not survive the
requirement that clients never reach ytdl-material. A `.strm` item's media source is remote, and
jellyfin-web's `supportsDirectPlay` plays a remote HTTP source straight from its URL
(`playbackmanager.js`, `isHostReachable` returns true for any `IsRemote` source). Whatever URL
the `.strm` holds is fetched by the browser itself.

So the plugin creates the items. Each is a `Video` (or an `Audio`, when audio-only import is on)
whose path is a signed link to the plugin's own endpoint on Jellyfin's loopback address (see
[Playback](#playback)). Jellyfin treats a non-file path as a remote location, and that is what
makes this work:

- A library scan never removes such an item. `Folder.ValidateChildrenInternal2` only deletes a
  missing child when `item.IsFileProtocol`.
- A scan never probes one. `ProbeProvider` skips non-file items unless remote probing is asked
  for, which only playback does.
- Jellyfin cannot delete one either: `BaseItem.CanDelete` is false for non-file items, so no user
  can delete a video from Jellyfin, and nothing anywhere is deleted with it.

An item's id derives from its ytdl-material file id (`GetNewItemId("ytdl-material:file:" + uid)`).
The same file is always the same item: a playlist entry, a resume position or a favorite keeps
pointing at it across synchronizations, restarts and renames, and after the item is removed and
made again. Jellyfin keeps a removed item's user data under a placeholder and reattaches it by
key when an item with the same key is saved, and an item's key is its id, so watch state comes
back with it.

Items made outside a scan must set what a scan would have set. `PresentationUniqueKey` is the
one that matters: Jellyfin's queries collapse items that share it, and an item saved without one
shares `NULL` with every other such item, so all but one vanish from every list.

### The folder

The library points at `<data>/ytdl-material/library`, and items are children of the folder item
Jellyfin makes for that path, not of the library itself. A library's id derives from its folder
under `root/default`, which a rename moves; the plugin's folder never moves, so nothing filed
under it changes when the library is renamed. The library is found by that folder too, never by
name, so a rename made in the dashboard is followed rather than undone.

Jellyfin skips a library whose folder is empty (`IsLibraryFolderAccessible`), taking it for an
unmounted drive. The folder holds one hidden file, `.ytdl-material`, which Jellyfin's ignore
rules never import. Thumbnails live in `<data>/ytdl-material/images`, outside the library's folder,
so a scan cannot import one as a photo.

### Its type and options

It is a Music Videos library, and its videos are `MusicVideo` items. jellyfin-web gives that type
Folders, Suggestions, Videos and Playlists views and no photo views; its Playlists view lists the
playlists that hold the library's videos. Its page lays videos out by their thumbnails' own shape,
its "Recently Added" row on the home screen has wide cards, Play and Shuffle on the library play
its videos, search lists its items under Videos (`mediaTypes=Video`), and nothing treats them as
movies with posters. Every metadata and image fetcher is off for `MusicVideo`, `Video` and
`Audio`, so ytdl-material is the only source of metadata; trickplay, chapter-image extraction,
real-time monitoring, local metadata saving and subtitle downloads are off, because each would
read every video in full or write next to files that do not exist.

Earlier versions made a Home Videos library of plain `Video` items, whose views offer photos and
photo albums and no playlists. Such a library is switched over in place: the library's item and
the marker file in its folder both get the new type, so it keeps its id, its name and who may see
it, and music videos get their fetchers turned off. A plain video is still there until the next
pass over the catalog (an unchanged hash does not skip it while one is), which makes it again as a
music video under the same id, its id being derived from `Video` either way. Removing it would
take every user's watch state along, so that is read first and saved onto the music video.

### Audio kept to playlists

With audio-only import on, songs would sit among the videos in every view of the library, and
clients such as Wholphin list a library's items whatever their type. **Audio-only only available
in playlists**, on by default, keeps them out: an audio-only file's item is a child of a folder of
the plugin's own, beside the libraries' folders under Jellyfin's root, which no library lists. A
file in no playlist is not imported at all, since nothing would lead to it.

- Jellyfin limits what a signed-in user lists, searches, and sees in latest and resume rows to the
  folders of libraries they may open (`AddUserToQuery` sets `TopParentIds`). The folder is in no
  library, so its items show in none of these.
- A playlist lists its entries by each one's own visibility, `IsVisible` and, for a non-file
  item, `IsVisibleStandalone`, which checks the libraries an item is in only when it is in one.
  So the playlist shows the songs and plays them, and blocked tags hide them from users who may
  not see their account, as everywhere else. `ItemAccessFilter` guards them like any other item.
- The folder's path, `ytdl-material://playlists-only`, is not a file path, so Jellyfin takes it
  for a remote one: the root's validation never removes it (`CanDelete` is false for non-file
  items), never looks inside it, and the realtime monitor never watches it.
- An item outside every library has default library options, so its metadata fetchers are not
  switched off as the library's are. Jellyfin has no remote metadata or image provider for
  `Audio`, so nothing replaces ytdl-material's metadata; its probe, on first playback, still runs.

Changing the setting moves each item between that folder and the library's on the next
synchronization (the settings are part of what it compares), under the same id, so its watch
state and its places in playlists stay. The folder is made the first time anything goes in it.

### Renaming

Jellyfin has no rename on its library manager. The dashboard's action moves the library's folder
and rewrites every user's library preferences (access, home order, exclusions) from the old id to
the new one. The plugin runs that same action (`LibraryRenamer`), reached by name because
Jellyfin's API assembly is not a package; if a future Jellyfin moves it, renaming reports itself
unavailable and the dashboard can still do it.

Jellyfin then replaces the old library with the new one, and deleting the old library's row takes
everything filed under it along: on 12.2 everything with it as an ancestor, on 12.4 its owned
items and children. File-based items come back with the next scan; the plugin's items are put back
by the synchronization that renamed the library, which validates the library folders itself,
twice (the first pass removes the old library from the database, the second from the list
Jellyfin keeps in memory, which home screens are built from), before writing any item. A rename
in the dashboard is noticed by the new library's arrival and heals the same way, shortly after.

## Synchronization

One scheduled task, **Synchronize ytdl-material**, at startup and every configured interval;
saving the settings rewrites its interval and runs it. It does everything: items, thumbnails,
chapters, playlists, access, and removals.

1. Ask for the library hash, before anything else, so a change made while the catalog is read
   leaves the hash stale and is picked up next time rather than lost.
2. Make sure the library exists, under the configured name.
3. If the hash and everything outside the catalog that decides the library (the server, the key,
   the settings) are what they were after the last complete synchronization, and every item and
   playlist is still in Jellyfin's database, stop: update access for users created since, and
   nothing else. That is one request to ytdl-material.
4. Otherwise read the whole catalog: every account's files (in pages of 250, ordered by uid, and
   only accepted when the pages add up to the count ytdl-material reported), playlists and
   subscriptions.
5. Write every imported file's item, skipping those whose metadata hash did not change.
6. Remove items for files that are gone (when deletions are synchronized) or no longer imported
   (always).
7. Write playlists, remove those whose source is gone.
8. Update every user's access.

The rules that keep it safe:

- A catalog is either read in full or not at all. Any failure, for any account, stops the
  synchronization before anything changes; the error is shown on the settings page and the
  library is left as it was.
- A catalog with no files at all, while the library has items, changes neither the library, its
  playlists nor who sees them: no item is removed, no playlist is emptied or removed, and access
  is written from the accounts last read, whatever playlists, subscriptions, accounts or mode the
  reply holds. That is far more often a wrong address or an empty test server than an emptied
  library.
- One bad record never takes the rest with it: its item is kept, a warning is shown, and the next
  synchronization reads the catalog again.
- Whether an item exists is asked of Jellyfin's database, never its in-memory cache, which keeps
  items it has deleted.
- An item removed by anything but a synchronization queues one, shortly after, which puts it back.

State lives in `<data>/ytdl-material/state.json`, written to a temporary file and renamed. Losing it
costs a full synchronization and nothing else: items are found again by their ids.

### What is imported

| Setting | Files | Playlist |
| --- | --- | --- |
| Import standalone videos | files with no subscription, or whose subscription was removed | none |
| Import channels | files of channel subscriptions | one per channel, newest first |
| Import subscriptions | files of playlist subscriptions | one per subscription, in download order |
| Import playlists | files in ytdl-material playlists | one per playlist, in its order, duplicates kept |

A file is imported when any enabled source includes it, and is one item however many playlists
hold it. Audio-only files and Shorts are left out everywhere unless their settings are on, and
audio-only files are kept to playlists while [their setting](#audio-kept-to-playlists) is on. A file
is a Short when its record says so (`is_short`, or yt-dlp's `media_type`), and otherwise when it is
a YouTube video from a Shorts address or a minute long or less.

| ytdl-material | Jellyfin |
| --- | --- |
| file uid | item id, and the `YtdlMaterial` provider id |
| title, description | name, overview |
| upload date | premiere date and year |
| download date (`registered`) | date added |
| uploader | studio, and artist for audio |
| duration | runtime |
| category, source categories | genres |
| source tags | tags, after the owner tag |
| chapters | chapters |
| thumbnail | primary image, at its own size |
| original URL | the **Source** external link |
| container | container |

Codecs and resolution come from Jellyfin's own probe, on first playback, through the stream
endpoint: more exact than anything recorded, and it decides direct play. That probe replaces an
item's chapters with the container's; a synchronization gives ytdl-material's back to any item
left with none.

## Access

With **Filter content by user** on and ytdl-material in multi-user mode:

- every item carries the tag `ytdl-material:<owner uid>`;
- a Jellyfin user is matched to the ytdl-material account with the same user name, ignoring case,
  falling back to the account id; a name two accounts could claim matches neither;
- a matched user sees their own account's files and those of every account that shares its
  library; an unmatched user, administrators included, sees nothing;
- each user's **blocked tags** hold the owner tags of every account they may not see.

Jellyfin enforces blocked tags itself, in browsing, search, recommendations, latest and resume
rows, playlists, and on every endpoint that takes an item id with a user
(`GetItemById(id, user)`). Its streaming endpoints do not ask who is streaming, so a global MVC
filter (`ItemAccessFilter`) asks for them: a signed-in user who may not see one of the plugin's
items gets the same 404 as for an item that does not exist, on any route with an `itemId`.
Jellyfin's image endpoints take no user, for any library, and are left as they are.

Only the plugin's own tags are ever added to or removed from a user's blocked tags; the
administrator's stay as they are. Users created between synchronizations are filtered the moment
they are created. Turning filtering off takes the plugin's tags out again.

Playlists follow the same rule. With filtering, a playlist belongs to its account's Jellyfin user,
is private, and is shared read-only with the users who may see that account; an account with no
Jellyfin user gets no playlist. Without filtering, playlists are public and owned by the first
administrator. A playlist other users see is named for its owner, `Mix (bob)`, so two accounts'
playlists of one name can be told apart.

In single-user mode ytdl-material has no accounts, so there is nothing to filter by, and every
Jellyfin user sees the whole library.

### A user who chooses to see everything

Filtering stays the rule. With **Allow user to unfilter content** on as well (off by default, and
offered only under **Filter content by user**), each Jellyfin user may choose **Show all
libraries**, which jellyfin-web shows under User Settings, Home, in the library's own section. A
user who chose it has none of the plugin's tags among their blocked tags, and every playlist that
has an owner is shared with them; anyone may choose it, a user with no ytdl-material account
included. It is the user's own choice, never a fallback: nobody sees more than their account can
without having chosen to, and while the administrator's setting is off the choice counts for
nothing, though it is kept for when the setting comes back.

Choices are kept in `<data>/ytdl-material/users.json`, apart from `state.json`, which a
synchronization loads when it starts and saves when it ends and would write a choice made in
between over. A user's blocked tags change the moment they choose; playlists are shared by a
synchronization, queued behind any that is running, so however often users switch, one runs and at
most one waits. Who sees everything is part of what a synchronization compares before skipping
the catalog, so that one reads it. Whether a user chose is read as that user's blocked tags are
written, one user at a time, so a synchronization that started earlier does not put back what they
had before.

jellyfin-web has no way for a server plugin to add to its pages, so the plugin adds its script
where jellyfin-web is served: while users may unfilter content, the page Jellyfin answers `/web/`
and `/web/index.html` with gets one inline script, added by a middleware in front of Jellyfin's
pipeline. Anyone can read that page, so the inline script (`Web/pageLoader.js`) does not say that the
plugin is installed. It waits until someone is signed in and asks for `index.html` again, with their
login and `Accept: text/javascript`. The middleware answers that with the plugin's script
(`Web/userSettings.js`) when the login is a valid user's, and with the page otherwise. The page is
asked of Jellyfin uncompressed and never as a 304, so there is something to add to and a browser's
older copy is not kept.
Otherwise jellyfin-web is served exactly as it is, and nothing on disk changes, so removing the
plugin removes the script. The script asks `/Plugins/YtdlMaterial/UserSettings` whether the
signed-in user may choose, and where; it offers the choice only on that user's own Home settings.
Clients that do not run the server's jellyfin-web, such as native apps, do not show it; the choice
holds for the user wherever they watch.

## Playback

### The stream endpoint

`GET|HEAD /Plugins/YtdlMaterial/Stream/{uid}?variant=original|compatible&sig=...`

Every item's path, and the copy source's, is a link to this endpoint on
`http://127.0.0.1:<port><base>` (`[::1]` when Jellyfin has IPv4 off), put together from
Jellyfin's HTTP port and base URL. It is not asked of Jellyfin's `GetApiUrlForLocalAccess`, which
answers with the published server URL when one is set and with a LAN address otherwise: Jellyfin
would then fetch its own streams through the reverse proxy, or from an address the endpoint does
not answer. The base is part of what a synchronization compares before skipping the catalog, so
a new port or base URL rewrites every item's link. The endpoint answers only when:

- the caller is on a loopback address, with none of `X-Forwarded-For`, `Forwarded`,
  `X-Real-IP` and the like, which a reverse proxy on the same machine would add;
- the link carries the plugin's HMAC-SHA256 signature for that file and variant, made with a key
  generated on first use and kept in `<data>/ytdl-material/stream.key`, outside the configuration
  Jellyfin serves;
- the file is one the plugin imported, and the integration is on.

Anything else gets 404. The original streams from `/api/stream?uid=..&library=<owner>` with the
admin key, which ytdl-material treats as that owner's account; the copy streams through a
playback link, a credential for that one file. Range and HEAD pass through, and an upstream error
page never does.

Jellyfin is the only caller. jellyfin-web never direct-plays a `127.0.0.1` source from another
machine (`isHostReachable`), so it plays through Jellyfin's `/Videos/{id}/stream?static=true`,
which proxies the link (`GetStaticRemoteStreamResult`); Jellyfin's probe and, when allowed, its
transcoder read the link the same way. A client sees a loopback address in the source's path and
nothing else: never ytdl-material's address, never the key.

### Choosing what plays

| Condition | What happens |
| --- | --- |
| The original plays on the client | it is offered alone, and streams as it is |
| It does not, and the copy would | the copy is made first, then offered first |
| ytdl-material answers 503 while making it | wait the `Retry-After` it gives, 1 to 10 seconds, up to the preparation timeout |
| A copy was made before | it is ready at once |
| The copy fails or times out | Jellyfin transcodes the original, if allowed |
| Nothing is left | Jellyfin's own "no compatible stream" error |

Jellyfin already weighs every media source against the client's description of what it plays.
`CompatibleSourceProvider` adds ytdl-material's copy as a second source, described rather than
probed: 8-bit H.264 and AAC in an MP4, at the original's size, which is always what ytdl-material
makes. `PlaybackInfoFilter` acts on the playback info answer after Jellyfin's evaluation, so it
knows whether the client can play each source directly. When the original cannot play and the
copy can, it asks ytdl-material for the copy and waits for it before answering, so the client is
handed a copy that plays rather than a stream that hangs. It then puts the copy first and marks
the original not transcodable: jellyfin-web prefers the played item's own source whenever that
source can be transcoded (`getOptimalMediaSource`), and would otherwise transcode the original
rather than play the copy.

With **Allow Jellyfin transcoding** off, no source of these items offers transcoding, so no client
asks for it, and `ItemAccessFilter` refuses Jellyfin's HLS and non-static stream endpoints for
these items anyway. Static streams are always allowed. Detecting a failed playback is up to the
client and rarely reaches the server, so the decision is made before playback, from what the
client says it plays.

## Lifecycle

| Event | Behavior |
| --- | --- |
| Integration switched off | no synchronization, no new playback; the library stays |
| ytdl-material offline, key invalid | the synchronization fails and says why; the library stays |
| Library renamed, here or in the dashboard | items keep their ids and watch state; the old library goes |
| Media removed in ytdl-material | its item is removed (with deletions synchronized) |
| Playlist removed in ytdl-material | the playlist is removed, its videos stay |
| An item removed in Jellyfin | put back shortly after, with its id and watch state |
| Settings changed | synchronized at once; files no longer imported are removed |
| Plugin uninstalled | the library and its items stay, and stop playing; jellyfin-web loses the plugin's script; nothing in ytdl-material changes |

## What ytdl-material could add

These are generic, not Jellyfin-specific, and the plugin already uses or tolerates each:

| Addition | Use |
| --- | --- |
| `GET /api/getLibraryHash` → `{hash}` | admin only; a hash of every account's files, playlists, subscriptions and sharing flags, excluding playback statistics. Used when present: a synchronization with nothing to do is one request |
| `tags`, `categories`, `is_short` on file records | read when present |
| subtitle tracks on file records | would become external subtitle streams |
| `GET /api/getLibraryChanges?since=<hash>` | incremental catalog reads for very large libraries |
| `POST /api/reportPlayback` | Jellyfin's watch state reported to the matching account |
