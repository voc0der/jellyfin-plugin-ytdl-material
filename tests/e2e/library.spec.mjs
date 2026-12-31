import { expect, test } from '@playwright/test';
import { api, clearYtdlLog, mutate, playlists, raw, session, settings, signInToWeb, stack, sync, video, videos, ytdlLog } from './harness/session.mjs';

// alice's own videos, and bob's, which bob shares with everyone. The audio-only file is not
// imported by default.
const ALICE = ['Alice HEVC', 'Alice channel one', 'Alice channel two', 'Alice short', 'Alice standalone'];
const BOB = ['Bob playlist one', 'Bob standalone'];

// A client that plays H.264 and AAC in MP4 and nothing else.
const H264_ONLY = {
    MaxStreamingBitrate: 120000000,
    DirectPlayProfiles: [{ Container: 'mp4', Type: 'Video', VideoCodec: 'h264', AudioCodec: 'aac' }],
    TranscodingProfiles: [{ Container: 'ts', Type: 'Video', VideoCodec: 'h264', AudioCodec: 'aac', Protocol: 'hls', Context: 'Streaming' }],
    CodecProfiles: [],
    SubtitleProfiles: []
};

test('the library is a tile under My Media', async ({ page }) => {
    await signInToWeb(page, 'alice');

    const myMedia = page.locator('.verticalSection').filter({ has: page.locator('.sectionTitle', { hasText: 'My Media' }) });
    await expect(myMedia.locator('.card').filter({ hasText: 'YouTube' })).toBeVisible();

    if (process.env.DOCS_SCREENSHOTS) {
        await page.waitForTimeout(1500);
        await page.screenshot({ path: `${process.env.DOCS_SCREENSHOTS}/my-media.jpg`, quality: 85 });
        await myMedia.locator('.card').filter({ hasText: 'YouTube' }).click();
        await expect(page.locator('.card').filter({ hasText: 'Alice standalone' }).first()).toBeVisible();
        await page.waitForTimeout(1500);
        await page.screenshot({ path: `${process.env.DOCS_SCREENSHOTS}/library.jpg`, quality: 85 });
    }
});

test('each user sees only what their ytdl-material account can', async () => {
    const names = async user => (await videos(await session(user))).map(item => item.Name).sort();

    expect(await names('alice')).toEqual([...ALICE, ...BOB].sort());
    expect(await names('bob')).toEqual(BOB);
    expect(await names('carol')).toEqual([]);
    expect(await names('admin')).toEqual([]);
});

test('items carry ytdl-material\'s metadata, and keep their thumbnail\'s shape', async () => {
    const alice = await session('alice');
    const item = await video(alice, 'Alice standalone');

    expect(item.Tags).toEqual(['ytdl-material:alice']);
    expect(item.Genres).toEqual(['Science']);
    expect(item.Studios.map(studio => studio.Name)).toEqual(['Harness Channel']);
    expect(item.Chapters.map(chapter => chapter.Name)).toEqual(['Intro', 'Main part']);
    expect(item.PrimaryImageAspectRatio).toBeCloseTo(16 / 9, 2);
    expect(item.ExternalUrls).toContainEqual({ Name: 'Source', Url: expect.stringContaining('youtube.com/watch') });
    expect(item.ProviderIds.YtdlMaterial).toBe('alice-standalone');
});

test('a user who may not see an item cannot reach it by id', async () => {
    const alice = await session('alice');
    const id = (await video(alice, 'Alice standalone')).Id;
    const bob = await session('bob');

    for (const path of [`/Items/${id}?userId=${bob.id}`, `/Items/${id}/PlaybackInfo?userId=${bob.id}`, `/Videos/${id}/stream?static=true`]) {
        expect((await raw(bob, 'GET', path)).status, path).toBe(404);
    }
});

test('playlists keep ytdl-material\'s order, and shared ones are named for their owner', async () => {
    expect(await playlists(await session('alice'))).toEqual({
        'Alice Channel': ['Alice channel two', 'Alice channel one'],
        'Alice Mix': ['Alice channel two', 'Alice HEVC', 'Alice standalone'],
        'Bob Playlist (bob)': ['Bob playlist one']
    });
    expect(Object.keys(await playlists(await session('bob')))).toEqual(['Bob Playlist (bob)']);
});

// jellyfin-web gives a Music Videos library Folders, Suggestions, Videos and Playlists views, and
// no photo ones. Its Videos view asks for the library's music videos, and its Playlists view for
// playlists with the library as their parent, which Jellyfin answers with those holding its items.
test('the library has Videos and Playlists views, and no photo ones', async () => {
    const expected = { alice: { videos: [...ALICE, ...BOB].sort(), playlists: ['Alice Channel', 'Alice Mix', 'Bob Playlist (bob)'] }, bob: { videos: BOB, playlists: ['Bob Playlist (bob)'] } };
    for (const [name, want] of Object.entries(expected)) {
        const who = await session(name);
        const library = (await api(who, 'GET', `/UserViews?userId=${who.id}`)).Items.find(view => view.Name === 'YouTube');
        expect(library.CollectionType).toBe('musicvideos');

        const view = async types => (await api(who, 'GET', `/Items?userId=${who.id}&Recursive=true&parentId=${library.Id}&includeItemTypes=${types}`)).Items.map(item => item.Name).sort();
        expect(await view('MusicVideo')).toEqual(want.videos);
        expect(await view('Playlist')).toEqual(want.playlists);
    }
});

// What a user sees, once synchronizations queued by the step before have run.
const settlesTo = (read, expected) => expect.poll(read, { timeout: 60_000 }).toEqual(expected);

// Waits until no synchronization is running or waiting, so nothing a test queued reaches the next.
async function synchronizationsSettle() {
    const admin = await session('admin');
    await expect.poll(async () => (await api(admin, 'GET', '/ScheduledTasks')).find(task => task.Key === 'YtdlMaterialSynchronize').State, { timeout: 60_000 }).toBe('Idle');
}

async function chooseToSeeEverything(user, showAllLibraries) {
    return raw(await session(user), 'POST', '/Plugins/YtdlMaterial/UserSettings', {
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ showAllLibraries })
    });
}

// Leaves things as they were: users may not unfilter, and nobody chose to.
test('a user may choose to see every library, while the administrator allows it', async () => {
    const names = async user => (await videos(await session(user))).map(item => item.Name).sort();
    const playlistNames = async user => Object.keys(await playlists(await session(user))).sort();
    const offered = async user => (await api(await session(user), 'GET', '/Plugins/YtdlMaterial/UserSettings')).available;
    const webPage = async (headers = {}) => (await fetch(`${stack().base}/web/index.html`, { headers })).text();
    const untouched = await webPage();
    const aliceId = (await video(await session('alice'), 'Alice standalone')).Id;
    const reachable = async () => {
        const bob = await session('bob');
        return (await raw(bob, 'GET', `/Items/${aliceId}?userId=${bob.id}`)).status;
    };

    expect((await chooseToSeeEverything('bob', true)).status).toBe(403);
    expect(await offered('bob')).toBe(false);
    expect(untouched).not.toContain('text/javascript');

    await settings({ AllowUserUnfilter: true });
    await sync();
    expect(await offered('bob')).toBe(true);

    // Everyone gets the page with the loader, which names nothing; only a login gets the script.
    const page = await webPage();
    expect(page).toContain('text/javascript');
    const end = untouched.indexOf('</head>');
    expect(page.slice(0, end) + page.slice(end + page.length - untouched.length)).toBe(untouched);
    expect(page).not.toMatch(/ytdl/i);
    const accept = { Accept: 'text/javascript' };
    expect(await webPage(accept)).toBe(page);
    expect(await webPage({ ...accept, Authorization: `MediaBrowser Token="${'0'.repeat(32)}"` })).toBe(page);
    expect(await webPage({ ...accept, Authorization: `MediaBrowser Token="${(await session('bob')).token}"` })).toContain('Plugins/YtdlMaterial/UserSettings');
    await settlesTo(() => names('bob'), BOB);

    // Videos follow at once; playlists with the synchronization the choice queues.
    const chosen = await chooseToSeeEverything('bob', true);
    expect(chosen.status).toBe(200);
    expect((await chosen.json()).showAllLibraries).toBe(true);
    expect(await names('bob')).toEqual([...ALICE, ...BOB].sort());
    expect(await reachable()).toBe(200);
    await sync();
    await settlesTo(() => playlistNames('bob'), ['Alice Channel (alice)', 'Alice Mix (alice)', 'Bob Playlist (bob)']);

    // Nobody else's view changes.
    expect(await names('carol')).toEqual([]);

    // Switched off, the choice counts for nothing, and is kept for when it is switched on again.
    await settings({ AllowUserUnfilter: false });
    await sync();
    await settlesTo(() => names('bob'), BOB);
    await settlesTo(() => playlistNames('bob'), ['Bob Playlist (bob)']);
    expect(await reachable()).toBe(404);
    expect(await offered('bob')).toBe(false);
    await settings({ AllowUserUnfilter: true });
    await sync();
    await settlesTo(() => names('bob'), [...ALICE, ...BOB].sort());

    expect((await chooseToSeeEverything('bob', false)).status).toBe(200);
    expect(await names('bob')).toEqual(BOB);
    await settings({ AllowUserUnfilter: false });
    await sync();
    await settlesTo(() => playlistNames('alice'), ['Alice Channel', 'Alice Mix', 'Bob Playlist (bob)']);
    await synchronizationsSettle();
});

// Leaves things as they were: users may not unfilter, and nobody chose to.
test('Show all libraries is offered under User Settings, Home, in the library\'s section', async ({ page }) => {
    const names = async user => (await videos(await session(user))).map(item => item.Name).sort();
    const librarySection = () => page.locator('#homeScreenPreferencesPage .perLibrarySettings .verticalSection')
        .filter({ has: page.locator('.sectionTitle', { hasText: /^YouTube$/ }) });
    const openHomeSettings = async () => {
        // As jellyfin-web's own menu links it, with the signed-in user's id.
        const carol = stack().users.carol.jellyfinId;
        await page.goto(`${stack().base}/web/#/mypreferenceshome?userId=${carol}`);
        await page.reload();
        await expect(librarySection().locator('.selectLanding')).toBeAttached();
    };

    await settings({ AllowUserUnfilter: true });
    await sync();
    await signInToWeb(page, 'carol');
    await openHomeSettings();

    const field = librarySection().locator('.ytdlMaterialShowAllLibraries');
    await expect(field.locator('label')).toHaveText('Show all libraries');
    await expect(field.locator('input[type=checkbox]')).not.toBeChecked();

    const saved = page.waitForResponse(response => response.url().includes('/Plugins/YtdlMaterial/UserSettings') && response.request().method() === 'POST');
    await field.locator('label').click();
    expect((await saved).status()).toBe(200);
    await expect(field.locator('input[type=checkbox]')).toBeChecked();
    expect(await names('carol')).toEqual([...ALICE, ...BOB].sort());

    // Shown checked when the page opens again.
    await openHomeSettings();
    await expect(librarySection().locator('.ytdlMaterialShowAllLibraries input[type=checkbox]')).toBeChecked();

    // Gone while users may not unfilter.
    expect((await chooseToSeeEverything('carol', false)).status).toBe(200);
    await settings({ AllowUserUnfilter: false });
    await sync();
    await settlesTo(() => names('carol'), []);
    await openHomeSettings();
    await expect(librarySection().locator('.ytdlMaterialShowAllLibraries')).toHaveCount(0);
    await synchronizationsSettle();
});

test('native search finds the library\'s videos, for those who may see them', async () => {
    const search = async (user, term) => {
        const who = await session(user);
        const result = await api(who, 'GET', `/Items?userId=${who.id}&Recursive=true&searchTerm=${term}&mediaTypes=Video&excludeItemTypes=Movie,Episode,TvChannel`);
        return result.Items.map(item => item.Name).sort();
    };

    expect(await search('alice', 'standalone')).toEqual(['Alice standalone', 'Bob standalone']);
    expect(await search('bob', 'Alice')).toEqual([]);
});

test('videos stream through Jellyfin, and clients never see ytdl-material', async () => {
    const alice = await session('alice');
    const item = await video(alice, 'Alice standalone');
    await clearYtdlLog();

    const info = await api(alice, 'POST', `/Items/${item.Id}/PlaybackInfo?userId=${alice.id}`, {});
    const source = info.MediaSources[0];
    expect(source.Path).toMatch(/^http:\/\/127\.0\.0\.1:\d+\/Plugins\/YtdlMaterial\/Stream\//);
    expect(JSON.stringify(info)).not.toContain('ytdl:17442');
    expect(JSON.stringify(info)).not.toContain('ytdl_admin');
    expect(source.MediaStreams.map(stream => stream.Codec)).toEqual(['h264', 'aac']);

    const whole = await raw(alice, 'GET', `/Videos/${item.Id}/stream.mp4?static=true&mediaSourceId=${source.Id}`);
    expect(whole.status).toBe(200);
    expect(Buffer.from(await whole.arrayBuffer()).subarray(4, 8).toString()).toBe('ftyp');

    const part = await raw(alice, 'GET', `/Videos/${item.Id}/stream.mp4?static=true&mediaSourceId=${source.Id}`, { headers: { Range: 'bytes=100-199' } });
    expect(part.status).toBe(206);
    expect((await part.arrayBuffer()).byteLength).toBe(100);

    const log = await ytdlLog();
    const streams = log.filter(entry => entry.path === '/api/stream');
    expect(streams.length).toBeGreaterThan(0);
    expect(streams.every(entry => entry.auth && entry.query.includes('library=alice'))).toBe(true);
    expect(log.some(entry => entry.forwardedFor)).toBe(false);
});

test('a client that cannot play a video gets ytdl-material\'s copy, once it is ready', async () => {
    const alice = await session('alice');
    const item = await video(alice, 'Alice HEVC');

    const info = await api(alice, 'POST', `/Items/${item.Id}/PlaybackInfo?userId=${alice.id}`, { DeviceProfile: H264_ONLY });

    expect(info.ErrorCode ?? null).toBeNull();
    const [first, original] = info.MediaSources;
    expect(first.Name).toBe('H.264 (ytdl-material)');
    expect(first.SupportsDirectPlay).toBe(true);
    expect(original.Id).toBe(item.Id);
    expect(original.SupportsDirectPlay || original.SupportsDirectStream || original.SupportsTranscoding).toBe(false);

    const log = await ytdlLog();
    const checks = log.filter(entry => entry.method === 'HEAD' && entry.query.includes('playback_token'));
    expect(checks.length).toBeGreaterThanOrEqual(3);

    const copy = await raw(alice, 'GET', `/Videos/${item.Id}/stream.mp4?static=true&mediaSourceId=${first.Id}`);
    expect(copy.status).toBe(200);
    expect(Buffer.from(await copy.arrayBuffer()).subarray(4, 8).toString()).toBe('ftyp');
});

test('Jellyfin transcoding is refused while it is off', async () => {
    const alice = await session('alice');
    const item = await video(alice, 'Alice HEVC');

    expect((await raw(alice, 'GET', `/Videos/${item.Id}/master.m3u8?mediaSourceId=${item.Id}`)).status).toBe(403);
    expect((await raw(alice, 'GET', `/Videos/${item.Id}/stream.mp4?mediaSourceId=${item.Id}`)).status).toBe(403);
    expect((await raw(alice, 'GET', `/Videos/${item.Id}/stream.mkv?static=true&mediaSourceId=${item.Id}`)).status).toBe(200);
});

test('an unchanged library costs one request', async () => {
    await clearYtdlLog();

    const { result } = await sync();

    expect(result.Status).toBe('Completed');
    expect((await ytdlLog()).map(entry => entry.path)).toEqual(['/api/getLibraryHash']);
});

// Songs are kept out of the library by default once audio-only media is imported, so every view
// of it, in any client, lists videos alone. Leaves audio imported and the songs playlist in place,
// for the rename and the scan after it.
test('audio-only media is only in its playlists, and plays there', async () => {
    await mutate({ addPlaylist: { id: 'alice-songs', user_uid: 'alice', name: 'Alice Songs', uids: ['alice-audio'] } });
    await settings({ ImportAudio: true });
    await sync();

    // Signing in again ends the session before it, so each step signs in for itself.
    const names = result => (result.Items ?? result).map(item => item.Name);
    const outOfSight = async () => {
        const who = await session('alice');
        const library = (await api(who, 'GET', `/UserViews?userId=${who.id}`)).Items.find(view => view.CollectionType === 'musicvideos');
        return [
            ...names(await api(who, 'GET', `/Items?userId=${who.id}&parentId=${library.Id}&Recursive=true`)),
            ...names(await api(who, 'GET', `/Items?userId=${who.id}&parentId=${library.Id}`)),
            ...names(await api(who, 'GET', `/Items/Latest?userId=${who.id}&parentId=${library.Id}&limit=100`)),
            ...names(await api(who, 'GET', `/Items/Latest?userId=${who.id}&limit=100`)),
            ...names(await api(who, 'GET', `/Items?userId=${who.id}&Recursive=true&searchTerm=audio`)),
            ...(await videos(who)).map(item => item.Name)
        ];
    };

    expect(await outOfSight()).not.toContain('Alice audio');
    expect((await playlists(await session('alice')))['Alice Songs']).toEqual(['Alice audio']);

    // Played as a client plays a playlist: its items, then the song's stream.
    const alice = await session('alice');
    const songs = (await api(alice, 'GET', `/Items?userId=${alice.id}&Recursive=true&IncludeItemTypes=Playlist`)).Items.find(item => item.Name === 'Alice Songs');
    const queue = await api(alice, 'GET', `/Items?userId=${alice.id}&parentId=${songs.Id}`);
    expect(names(queue)).toEqual(['Alice audio']);
    const song = queue.Items[0];
    expect(song.Type).toBe('Audio');
    const info = await api(alice, 'POST', `/Items/${song.Id}/PlaybackInfo?userId=${alice.id}`, {});
    expect(info.MediaSources[0].MediaStreams.map(stream => stream.Type)).toContain('Audio');
    expect((await raw(alice, 'GET', `/Audio/${song.Id}/stream?static=true&mediaSourceId=${info.MediaSources[0].Id}`)).status).toBe(200);

    // Still alice's alone.
    const bob = await session('bob');
    expect((await raw(bob, 'GET', `/Items/${song.Id}?userId=${bob.id}`)).status).toBe(404);

    // Switched off, the song joins the library under the same id, and leaves it again when on.
    await settings({ AudioOnlyInPlaylists: false });
    await sync();
    expect((await video(await session('alice'), 'Alice audio'))?.Id).toBe(song.Id);
    expect(await outOfSight()).toContain('Alice audio');

    await settings({ AudioOnlyInPlaylists: true });
    await sync();
    expect(await outOfSight()).not.toContain('Alice audio');
    expect((await playlists(await session('alice')))['Alice Songs']).toEqual(['Alice audio']);
});

test('renaming the library keeps every item, its id and its watch state', async () => {
    const alice = await session('alice');
    const before = await video(alice, 'Alice standalone');
    await api(alice, 'POST', `/UserPlayedItems/${before.Id}?userId=${alice.id}`);
    await api(alice, 'POST', `/UserFavoriteItems/${before.Id}?userId=${alice.id}`);

    await settings({ LibraryName: 'Clips' });
    const { result } = await sync();
    expect(result.Status).toBe('Completed');

    const after = await video(await session('alice'), 'Alice standalone');
    expect(after.Id).toBe(before.Id);
    expect(after.UserData.Played).toBe(true);
    expect(after.UserData.IsFavorite).toBe(true);

    const admin = await session('admin');
    expect((await api(admin, 'GET', '/Library/VirtualFolders')).map(library => library.Name)).toEqual(['Clips']);

    // The old library must be gone from what users see, not only from the dashboard.
    const viewer = await session('alice');
    const views = await api(viewer, 'GET', `/UserViews?userId=${viewer.id}`);
    expect(views.Items.filter(view => view.CollectionType === 'musicvideos').map(view => view.Name)).toEqual(['Clips']);
});

test('a library scan leaves the items where they are', async () => {
    const admin = await session('admin');
    await api(admin, 'POST', '/Library/Refresh');
    await expect.poll(async () => (await api(admin, 'GET', '/ScheduledTasks?isHidden=false')).find(task => task.Key === 'RefreshLibrary')?.State, { timeout: 60_000 }).toBe('Idle');

    expect((await videos(await session('alice'))).length).toBe(ALICE.length + BOB.length);
});

test('songs kept to playlists outlast the rename and the scan', async () => {
    await synchronizationsSettle();
    expect((await playlists(await session('alice')))['Alice Songs']).toEqual(['Alice audio']);

    // Every item, the song included, is where it was: nothing to read, nothing to put back.
    await clearYtdlLog();
    const { result } = await sync();
    expect(result.Status).toBe('Completed');
    expect((await ytdlLog()).map(entry => entry.path)).toEqual(['/api/getLibraryHash']);
});

test('what ytdl-material removes leaves the library and its playlists', async () => {
    await mutate({ removeFile: 'alice-channel-1' });
    await sync();

    expect(await video(await session('alice'), 'Alice channel one')).toBeUndefined();
    expect((await playlists(await session('alice')))['Alice Channel']).toEqual(['Alice channel two']);
    expect((await ytdlLog()).some(entry => /delete/i.test(entry.path))).toBe(false);
});

test('a playlist removed upstream goes, and its videos stay', async () => {
    await mutate({ removePlaylist: 'alice-mix' });
    await sync();

    const alice = await session('alice');
    expect(Object.keys(await playlists(alice))).not.toContain('Alice Mix');
    expect(await video(alice, 'Alice HEVC')).toBeDefined();
});

test('sharing changes who sees what', async () => {
    await mutate({ share: { uid: 'bob', shared: false } });
    await mutate({ share: { uid: 'alice', shared: true } });
    await sync();

    const names = async user => (await videos(await session(user))).map(item => item.Name).sort();
    const alice = ['Alice HEVC', 'Alice channel two', 'Alice short', 'Alice standalone'];
    expect(await names('alice')).toEqual(alice);
    expect(await names('bob')).toEqual([...alice, ...BOB].sort());
});

test('a new Jellyfin user sees nothing until they have an account', async () => {
    const admin = await session('admin');
    await api(admin, 'POST', '/Users/New', { Name: 'dave', Password: 'dave-harness-pw' });
    const { base } = stack();
    const dave = await (await import('./harness/stack.mjs')).signInAs(base, { name: 'dave', password: 'dave-harness-pw' });

    expect(await videos(dave)).toEqual([]);
});

test('switching Shorts off removes them', async () => {
    await settings({ ImportShorts: false });
    await sync();

    expect(await video(await session('alice'), 'Alice short')).toBeUndefined();
});

// No files while playlists and subscriptions are still listed, then nothing at all: neither
// empties a playlist or removes one.
test('an empty catalog removes nothing, from the library or its playlists', async () => {
    const before = await playlists(await session('alice'));
    expect(Object.values(before).flat().length).toBeGreaterThan(0);

    for (const change of [{ emptyFiles: true }, { emptyEverything: true }]) {
        await mutate(change);
        const { status } = await sync();

        expect(status.warnings.join(' ')).toContain('reported no files at all');
        expect((await videos(await session('bob'))).length).toBeGreaterThan(0);
        expect(await playlists(await session('alice'))).toEqual(before);
    }
});
