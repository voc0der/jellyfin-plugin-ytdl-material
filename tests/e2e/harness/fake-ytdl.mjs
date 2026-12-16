// A stand-in ytdl-material for the end-to-end harness, with no dependencies.
//
// It answers the routes the plugin uses, the way ytdl-material answers them in multi-user mode:
// the server admin key as a bearer token, `?library=<uid>` to act as an account, file lists in
// pages of at most 250, playback links that are a credential for one file, and a playback copy
// that answers 503 with a Retry-After until it is "made". Media is real, made by Jellyfin's own
// ffmpeg when the harness starts, so Jellyfin can probe and play it.
//
// A control route changes the catalog mid-run (/__mutate) and another reports what was asked
// (/__log), so the tests can check that the plugin never deletes anything upstream and never
// shows a client where this server is.

import { createHash, randomBytes } from 'node:crypto';
import { createReadStream, existsSync, readFileSync, statSync } from 'node:fs';
import { createServer } from 'node:http';
import { deflateSync } from 'node:zlib';

const ADMIN_KEY = process.env.ADMIN_KEY ?? 'ytdl_admin_harness';
const MEDIA = process.env.MEDIA_DIR ?? '/media';
const COPY_READY_AFTER = Number(process.env.COPY_READY_AFTER ?? 2);
const PAGE_LIMIT = 250;

const log = [];
const links = new Map();
const copyChecks = new Map();

const day = n => `2026-0${1 + (n % 9)}-${String(10 + n).padStart(2, '0')}`;
const registered = n => Date.UTC(2026, 9, n, 12, 0, 0);

function file(uid, owner, extra) {
    return Object.assign({
        uid,
        id: uid,
        user_uid: owner,
        title: `${uid} title`,
        description: `The ${uid} description.`,
        uploader: 'Harness Channel',
        url: `https://www.youtube.com/watch?v=${uid.padEnd(11, 'x').slice(0, 11)}`,
        source_id: uid.padEnd(11, 'x').slice(0, 11),
        source_extractor: 'youtube',
        isAudio: false,
        duration: 600,
        upload_date: day(uid.length),
        registered: registered(uid.charCodeAt(uid.length - 1) % 28 + 1),
        path: `/app/video/${owner}/${uid}.mp4`,
        media: 'h264.mp4',
        thumbnailURL: `https://i.ytimg.com/vi/${uid}/hqdefault.jpg`,
        height: 360,
        vcodec: 'avc1',
        acodec: 'mp4a',
        favorite: false
    }, extra);
}

const state = {
    users: [
        { uid: 'alice', name: 'alice', role: 'user', library_shared: false },
        { uid: 'bob', name: 'bob', role: 'user', library_shared: true }
    ],
    files: [
        file('alice-standalone', 'alice', {
            title: 'Alice standalone',
            category: { name: 'Science', uid: 'cat-1' },
            chapters: [
                { start_time: 0, end_time: 2, title: 'Intro' },
                { start_time: 2, end_time: 6, title: 'Main part' }
            ]
        }),
        file('alice-channel-1', 'alice', { title: 'Alice channel one', sub_id: 'alice-channel', upload_date: '2026-03-01' }),
        file('alice-channel-2', 'alice', { title: 'Alice channel two', sub_id: 'alice-channel', upload_date: '2026-04-01' }),
        file('alice-short', 'alice', { title: 'Alice short', url: 'https://www.youtube.com/shorts/aliceshort1', duration: 30 }),
        file('alice-audio', 'alice', { title: 'Alice audio', isAudio: true, path: '/app/audio/alice/alice-audio.mp3', media: 'audio.m4a' }),
        file('alice-hevc', 'alice', { title: 'Alice HEVC', path: '/app/video/alice/alice-hevc.mkv', media: 'hevc.mkv' }),
        file('bob-standalone', 'bob', { title: 'Bob standalone' }),
        file('bob-playlist-1', 'bob', { title: 'Bob playlist one', sub_id: 'bob-playlist-sub' })
    ],
    playlists: [
        { id: 'alice-mix', user_uid: 'alice', name: 'Alice Mix', uids: ['alice-channel-2', 'alice-hevc', 'alice-standalone'], thumbnailURL: '' }
    ],
    subscriptions: [
        { id: 'alice-channel', user_uid: 'alice', name: 'Alice Channel', isPlaylist: false, url: 'https://www.youtube.com/@alice' },
        { id: 'bob-playlist-sub', user_uid: 'bob', name: 'Bob Playlist', isPlaylist: true, url: 'https://www.youtube.com/playlist?list=PLbob' }
    ]
};

function libraryHash() {
    const relevant = JSON.stringify({
        users: state.users.map(user => [user.uid, user.name, user.library_shared]),
        files: state.files.map(f => [f.uid, f.user_uid, f.title, f.description, f.sub_id, f.registered]),
        playlists: state.playlists.map(p => [p.id, p.user_uid, p.name, p.uids]),
        subscriptions: state.subscriptions.map(s => [s.id, s.user_uid, s.name, s.isPlaylist])
    });
    return createHash('sha256').update(relevant).digest('hex');
}

// A solid PNG of the given size, enough for Jellyfin to read its dimensions.
function png(width, height, rgb) {
    const crcTable = Array.from({ length: 256 }, (_, n) => {
        let c = n;
        for (let k = 0; k < 8; k++) {
            c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
        }
        return c >>> 0;
    });
    const crc = bytes => {
        let c = 0xffffffff;
        for (const b of bytes) {
            c = crcTable[(c ^ b) & 0xff] ^ (c >>> 8);
        }
        return (c ^ 0xffffffff) >>> 0;
    };
    const chunk = (type, data) => {
        const length = Buffer.alloc(4);
        length.writeUInt32BE(data.length);
        const body = Buffer.concat([Buffer.from(type), data]);
        const sum = Buffer.alloc(4);
        sum.writeUInt32BE(crc(body));
        return Buffer.concat([length, body, sum]);
    };
    const header = Buffer.alloc(13);
    header.writeUInt32BE(width, 0);
    header.writeUInt32BE(height, 4);
    header[8] = 8;
    header[9] = 2;
    const row = Buffer.alloc(1 + width * 3);
    for (let x = 0; x < width; x++) {
        row[1 + x * 3] = rgb[0];
        row[2 + x * 3] = rgb[1];
        row[3 + x * 3] = rgb[2];
    }
    const raw = Buffer.concat(Array.from({ length: height }, () => row));
    return Buffer.concat([
        Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
        chunk('IHDR', header),
        chunk('IDAT', deflateSync(raw)),
        chunk('IEND', Buffer.alloc(0))
    ]);
}

// Frames made by the harness when there are any, a plain picture otherwise.
const FRAMES = ['thumb-1.jpg', 'thumb-2.jpg', 'thumb-3.jpg'].map(name => `${MEDIA}/${name}`).filter(path => existsSync(path)).map(path => readFileSync(path));
const THUMBNAIL = png(320, 180, [200, 30, 30]);
const thumbnailFor = uid => FRAMES.length === 0
    ? { body: THUMBNAIL, type: 'image/png' }
    : { body: FRAMES[createHash('sha256').update(uid).digest()[0] % FRAMES.length], type: 'image/jpeg' };
const ARTWORK = png(200, 200, [30, 30, 200]);

function send(res, status, body, headers = {}) {
    const payload = typeof body === 'string' || Buffer.isBuffer(body) ? body : JSON.stringify(body);
    res.writeHead(status, Object.assign({ 'Content-Type': typeof body === 'object' && !Buffer.isBuffer(body) ? 'application/json' : 'text/plain' }, headers));
    res.end(payload);
}

async function readBody(req) {
    const chunks = [];
    for await (const chunk of req) {
        chunks.push(chunk);
    }
    const text = Buffer.concat(chunks).toString('utf8');
    return text ? JSON.parse(text) : {};
}

// The account a request acts as: the admin key logs in as `library`, or as admin without it.
function identity(req, url) {
    const header = req.headers.authorization ?? '';
    const match = /^Bearer +(\S+)$/i.exec(header);
    if (!match || match[1] !== ADMIN_KEY) {
        return { error: 401 };
    }

    const library = url.searchParams.get('library');
    if (library !== null && !state.users.some(user => user.uid === library)) {
        return { error: 400 };
    }

    return { owner: library ?? 'admin' };
}

function serveMedia(req, res, path) {
    const size = statSync(path).size;
    const type = path.endsWith('.mkv') ? 'video/x-matroska' : path.endsWith('.m4a') ? 'audio/mp4' : 'video/mp4';
    const range = /^bytes=(\d*)-(\d*)$/.exec(req.headers.range ?? '');
    if (range) {
        const start = range[1] === '' ? Math.max(0, size - Number(range[2])) : Number(range[1]);
        const end = range[1] !== '' && range[2] !== '' ? Math.min(Number(range[2]), size - 1) : size - 1;
        if (start >= size || start > end) {
            res.writeHead(416, { 'Content-Range': `bytes */${size}`, 'Accept-Ranges': 'bytes' });
            res.end();
            return;
        }
        res.writeHead(206, { 'Content-Range': `bytes ${start}-${end}/${size}`, 'Accept-Ranges': 'bytes', 'Content-Length': end - start + 1, 'Content-Type': type });
        if (req.method === 'HEAD') {
            res.end();
            return;
        }
        createReadStream(path, { start, end }).pipe(res);
        return;
    }

    res.writeHead(200, { 'Content-Length': size, 'Accept-Ranges': 'bytes', 'Content-Type': type });
    if (req.method === 'HEAD') {
        res.end();
        return;
    }
    createReadStream(path).pipe(res);
}

const routes = {
    'GET /api/config': () => ({ success: true, config_file: { YtdlMaterial: { Advanced: { multi_user_mode: true } } } }),
    'GET /api/versionInfo': () => ({ version_info: { version: '9.9.9-harness' } }),
    'GET /api/getLibraryHash': () => ({ hash: libraryHash() }),
    'POST /api/getUsers': () => ({ users: state.users }),
    'POST /api/getAllFiles': (who, body) => {
        let files = state.files.filter(f => f.user_uid === who.owner);
        if (body.file_type_filter === 'video_only') {
            files = files.filter(f => !f.isAudio);
        }
        if (body.sort?.by) {
            const by = body.sort.by;
            const order = body.sort.order === -1 ? -1 : 1;
            files = [...files].sort((a, b) => (a[by] < b[by] ? -order : a[by] > b[by] ? order : 0));
        }
        const count = files.length;
        if (Array.isArray(body.range)) {
            const start = Math.max(0, Number(body.range[0]) || 0);
            const end = Math.min(Math.max(start, Number(body.range[1]) || 0), start + PAGE_LIMIT);
            files = files.slice(start, end);
        }
        return {
            files: files.map(f => {
                const copy = { ...f };
                delete copy.media;
                if (!body.include_chapters) {
                    delete copy.chapters;
                }
                return copy;
            }),
            file_count: count
        };
    },
    'POST /api/getPlaylists': who => ({ playlists: state.playlists.filter(p => p.user_uid === who.owner) }),
    'POST /api/getSubscriptions': who => ({ subscriptions: state.subscriptions.filter(s => s.user_uid === who.owner) }),
    'POST /api/createPlaybackLink': (who, body) => {
        const target = state.files.find(f => f.uid === body.uid && f.user_uid === who.owner);
        if (!target || target.isAudio) {
            return 404;
        }
        const token = randomBytes(32).toString('base64url');
        const expires = Date.now() + 6 * 60 * 60 * 1000;
        links.set(token, { uid: target.uid, transcode: body.transcode === true, expires });
        return {
            uid: target.uid,
            expires_at: expires,
            stream_path: '/api/stream?' + new URLSearchParams({ uid: target.uid, playback_token: token }),
            ...(body.transcode === true && { transcode: true, ready: (copyChecks.get(target.uid) ?? 0) >= COPY_READY_AFTER })
        };
    }
};

const server = createServer(async (req, res) => {
    const url = new URL(req.url, 'http://fake');
    if (!url.pathname.startsWith('/__')) log.push({ method: req.method, path: url.pathname, query: url.search, auth: !!req.headers.authorization, forwardedFor: req.headers['x-forwarded-for'] ?? null });

    try {
        if (url.pathname === '/__log') {
            if (req.method === 'DELETE') {
                log.length = 0;
                return send(res, 204, '');
            }
            return send(res, 200, log);
        }

        if (url.pathname === '/__mutate' && req.method === 'POST') {
            const change = await readBody(req);
            if (change.removeFile) {
                state.files = state.files.filter(f => f.uid !== change.removeFile);
                state.playlists.forEach(p => { p.uids = p.uids.filter(uid => uid !== change.removeFile); });
            }
            if (change.retitle) {
                const target = state.files.find(f => f.uid === change.retitle.uid);
                target.title = change.retitle.title;
            }
            if (change.addPlaylist) {
                state.playlists.push({ thumbnailURL: '', ...change.addPlaylist });
            }
            if (change.removePlaylist) {
                state.playlists = state.playlists.filter(p => p.id !== change.removePlaylist);
            }
            if (change.share) {
                state.users.find(u => u.uid === change.share.uid).library_shared = change.share.shared;
            }
            if (change.emptyFiles) {
                state.files = [];
            }
            if (change.emptyEverything) {
                state.files = [];
                state.playlists = [];
                state.subscriptions = [];
            }
            return send(res, 200, { hash: libraryHash() });
        }

        if (url.pathname === '/api/stream' && (req.method === 'GET' || req.method === 'HEAD')) {
            const uid = url.searchParams.get('uid');
            const token = url.searchParams.get('playback_token');
            if (token !== null) {
                const grant = links.get(token);
                if (!grant || grant.expires < Date.now()) {
                    return send(res, 401, 'Unauthorized');
                }
                if (grant.uid !== uid || url.searchParams.has('library')) {
                    return send(res, 403, 'Forbidden');
                }
                if (grant.transcode) {
                    const checks = (copyChecks.get(uid) ?? 0) + 1;
                    copyChecks.set(uid, checks);
                    if (checks <= COPY_READY_AFTER) {
                        return send(res, 503, 'Transcoding in progress', { 'Retry-After': '1' });
                    }
                    return serveMedia(req, res, `${MEDIA}/h264.mp4`);
                }
                const target = state.files.find(f => f.uid === uid);
                return target ? serveMedia(req, res, `${MEDIA}/${target.media}`) : send(res, 404, 'Media file not found');
            }

            const who = identity(req, url);
            if (who.error) {
                return send(res, who.error, 'Unauthorized');
            }
            const target = state.files.find(f => f.uid === uid && f.user_uid === who.owner);
            return target ? serveMedia(req, res, `${MEDIA}/${target.media}`) : send(res, 404, 'Media file not found');
        }

        const thumbnail = /^\/api\/thumbnail\/([^/]+)$/.exec(url.pathname);
        if (thumbnail && req.method === 'GET') {
            const who = identity(req, url);
            if (who.error) {
                return send(res, who.error, 'Unauthorized');
            }
            const target = state.files.find(f => f.uid === decodeURIComponent(thumbnail[1]) && f.user_uid === who.owner);
            if (!target) {
                return send(res, 404, 'Not Found');
            }
            const picture = thumbnailFor(target.uid);
            return send(res, 200, picture.body, { 'Content-Type': picture.type });
        }

        const artwork = /^\/api\/subscriptionArtwork\/([^/]+)$/.exec(url.pathname);
        if (artwork && req.method === 'GET') {
            const who = identity(req, url);
            if (who.error) {
                return send(res, who.error, 'Unauthorized');
            }
            const target = state.subscriptions.find(s => s.id === decodeURIComponent(artwork[1]) && s.user_uid === who.owner);
            return target ? send(res, 200, ARTWORK, { 'Content-Type': 'image/png' }) : send(res, 404, 'Not Found');
        }

        const route = routes[`${req.method} ${url.pathname}`];
        if (!route) {
            return send(res, 404, 'Not Found');
        }

        const who = identity(req, url);
        if (who.error) {
            return send(res, who.error, who.error === 400 ? { success: false, error: 'Select an existing account for the library.' } : 'Unauthorized');
        }

        const body = req.method === 'POST' ? await readBody(req) : {};
        const answer = route(who, body);
        return typeof answer === 'number' ? send(res, answer, 'Not Found') : send(res, 200, answer);
    } catch (error) {
        console.error(error);
        return send(res, 500, 'Internal Server Error');
    }
});

server.listen(17442, () => console.log('fake ytdl-material listening on 17442'));
