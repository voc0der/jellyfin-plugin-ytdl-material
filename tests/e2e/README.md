# End-to-end harness

Drives the plugin in a real Jellyfin, with this repository's build, against a stand-in
ytdl-material, both in throwaway containers.

It checks that the library appears under My Media, that each user sees only what their
ytdl-material account can, including by item id, that videos stream through Jellyfin with ranges
and without a client ever seeing ytdl-material, that a client that cannot play a video gets
ytdl-material's copy once it is ready, that Jellyfin transcoding is refused while it is off, and
that renames, scans, upstream removals, sharing changes and an empty catalog behave as
[docs/DESIGN.md](../../docs/DESIGN.md) says.

## Running

Needs Docker, the .NET 10 SDK and Node.

```bash
cd tests/e2e
npm ci
npx playwright install chromium
npx playwright test
```

A run builds the plugin, makes six seconds of test media and three thumbnails with Jellyfin's own
ffmpeg (cached in `.cache/media`), starts Jellyfin and the stand-in, creates the users, points the
plugin at the stand-in and synchronizes, then runs the tests and removes the containers. About a
minute once the images are cached. The tests run in order: later ones change the catalog.

| Variable | Effect |
| --- | --- |
| `HARNESS_KEEP=1` | leave the containers running and print their addresses |
| `HARNESS_BIND` | the address published ports listen on and tests connect to (default `127.0.0.1`); set it to the Docker host's address on your container's network when running the harness from inside a container |
| `JELLYFIN_IMAGE` | another Jellyfin image (default `jellyfin/jellyfin:12.4`) |
| `NODE_IMAGE` | another image for the stand-in (default `node:26-alpine`) |
| `DOCS_SCREENSHOTS` | a folder to save the README's screenshots into |

## The stand-in

`harness/fake-ytdl.mjs` answers the routes the plugin uses the way ytdl-material does in multi-user
mode: the server admin key as a bearer token, `?library=<uid>` to act as an account, file lists in
pages of at most 250, playback links that are a credential for one file, and a copy that answers
503 with a `Retry-After` until it is ready. Its media is real, so Jellyfin probes and streams it.

| Account | Shares its library | Files |
| --- | --- | --- |
| alice | no | one standalone video with chapters, a channel of two, a Short, an audio-only file, an HEVC video, and a playlist of three |
| bob | yes | one standalone video and a playlist subscription of one |

Jellyfin's users are `alice` and `bob`, matched by name, `carol`, who has no account, and `admin`,
who has none either and so sees nothing. Passwords are `<name>-harness-pw`; the admin's is
`harness-admin-pw`.

`POST /__mutate` changes the catalog (remove a file or playlist, change sharing, empty it) and
`GET /__log` lists what the plugin asked, which the tests use to check that nothing is ever deleted
upstream and that no request arrives through a proxy.

Downloads and media are cached in `.cache/` and the build goes to `.build/`, inside this folder
rather than the system temp folder: rootless Docker cannot see this process's `/tmp`.
