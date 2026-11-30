// Boots a throwaway Jellyfin with this repository's build of the plugin, next to a stand-in
// ytdl-material, and connects them the way an admin would.
//
// Jellyfin is real because what this harness exists to catch lives in its seams: whether items
// the plugin makes survive a library scan, whether Jellyfin streams them through the plugin
// rather than handing clients ytdl-material's address, whether its blocked tags really keep one
// user from another's videos, and whether the library shows up under My Media at all.

import { execFile } from 'node:child_process';
import { mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';

const exec = promisify(execFile);
const sleep = ms => new Promise(done => setTimeout(done, ms));

const HERE = dirname(fileURLToPath(import.meta.url));
export const HARNESS_ROOT = resolve(HERE, '..');
export const REPO_ROOT = resolve(HARNESS_ROOT, '../..');

// The newest Jellyfin release: the plugin has to work on what people run.
export const JELLYFIN_IMAGE = process.env.JELLYFIN_IMAGE ?? 'jellyfin/jellyfin:12.4';
export const NODE_IMAGE = process.env.NODE_IMAGE ?? 'node:26-alpine';

// Where published ports listen, and where the tests reach them. Loopback suits a CI runner; a
// harness run from inside a container sets the Docker host's address on that container's network.
const BIND = process.env.HARNESS_BIND ?? '127.0.0.1';

export const PLUGIN_ID = 'cc042ae4-6079-43ed-ba0c-5a6a4ac3306d';
export const ADMIN = { name: 'admin', password: 'harness-admin-pw' };
export const ADMIN_KEY = 'ytdl_admin_harness';

// alice and bob have ytdl-material accounts, and bob shares his library; carol has none.
export const USERS = ['alice', 'bob', 'carol'];

const NETWORK = 'ytdl-material-e2e';
const JELLYFIN = 'ytdl-material-e2e-jellyfin';
const YTDL = 'ytdl-material-e2e-ytdl';
const CLIENT_AUTH = 'MediaBrowser Client="ytdl-material harness", Device="harness", '
    + 'DeviceId="ytdl-material-e2e", Version="1.0.0"';

async function docker(...args) {
    const { stdout } = await exec('docker', args, { maxBuffer: 64 * 1024 * 1024 });
    return stdout.trim();
}

// Docker can briefly report a new container's filesystem busy, notably right after a container
// of the same name was removed, so copies into one are retried.
async function dockerCopy(source, target) {
    for (let attempt = 1; ; attempt++) {
        try {
            return await docker('cp', source, target);
        } catch (error) {
            if (attempt >= 5 || !/busy|failed to mount/i.test(String(error.stderr ?? error.message))) {
                throw error;
            }

            await sleep(1000 * attempt);
        }
    }
}

// The plugin folder Jellyfin loads, staged inside the harness folder: rootless Docker cannot see
// this process's /tmp, so a staging folder there would arrive empty.
export async function stagePlugins() {
    const build = join(HARNESS_ROOT, '.build');
    const plugins = join(build, 'plugins');
    await rm(plugins, { recursive: true, force: true });

    const own = join(plugins, 'ytdl-material_1.0.0.0');
    await exec('dotnet', [
        'build', join(REPO_ROOT, 'Jellyfin.Plugin.YtdlMaterial.csproj'),
        '--configuration', 'Release', '--nologo', '--verbosity', 'quiet', '--output', join(build, 'plugin')
    ], { maxBuffer: 64 * 1024 * 1024 });
    await mkdir(own, { recursive: true });
    await exec('cp', [join(build, 'plugin', 'Jellyfin.Plugin.YtdlMaterial.dll'), own]);
    return plugins;
}

// Six seconds of test pattern and tone, made by Jellyfin's own ffmpeg: H.264 and AAC that every
// client plays, HEVC that the harness's device profile does not, and an audio-only file.
export async function makeMedia() {
    const media = join(HARNESS_ROOT, '.cache', 'media');
    await mkdir(media, { recursive: true });
    const outputs = {
        'h264.mp4': '-c:v libx264 -preset ultrafast -pix_fmt yuv420p -c:a aac -movflags +faststart -f mp4',
        'hevc.mkv': '-c:v libx265 -preset ultrafast -pix_fmt yuv420p -c:a libopus -f matroska',
        'audio.m4a': '-vn -c:a aac -f mp4'
    };

    for (const [name, codecs] of Object.entries(outputs)) {
        const target = join(media, name);
        if ((await stat(target).catch(() => null))?.size > 0) {
            continue;
        }

        const command = '/usr/lib/jellyfin-ffmpeg/ffmpeg -loglevel error -f lavfi -i testsrc2=size=640x360:rate=25 '
            + `-f lavfi -i sine=frequency=440:sample_rate=48000 -t 6 ${codecs} /tmp/out && cat /tmp/out`;
        const { stdout } = await exec('docker', ['run', '--rm', '--entrypoint', '/bin/sh', JELLYFIN_IMAGE, '-c', command], {
            encoding: 'buffer',
            maxBuffer: 64 * 1024 * 1024
        });
        await writeFile(target, stdout);
    }

    // Thumbnails: one frame each of three test patterns, at YouTube's 16:9.
    const frames = { 'thumb-1.jpg': 'testsrc2', 'thumb-2.jpg': 'smptehdbars', 'thumb-3.jpg': 'mandelbrot' };
    for (const [name, source] of Object.entries(frames)) {
        const target = join(media, name);
        if ((await stat(target).catch(() => null))?.size > 0) {
            continue;
        }

        const command = `/usr/lib/jellyfin-ffmpeg/ffmpeg -loglevel error -f lavfi -i ${source}=size=640x360 -frames:v 1 -f image2 -c:v mjpeg /tmp/out.jpg && cat /tmp/out.jpg`;
        const { stdout } = await exec('docker', ['run', '--rm', '--entrypoint', '/bin/sh', JELLYFIN_IMAGE, '-c', command], {
            encoding: 'buffer',
            maxBuffer: 16 * 1024 * 1024
        });
        await writeFile(target, stdout);
    }

    return media;
}

async function waitFor(url, accept, timeoutMs, what) {
    const deadline = Date.now() + timeoutMs;
    let last = 'never responded';
    while (Date.now() < deadline) {
        try {
            const response = await fetch(url);
            const type = response.headers.get('content-type') ?? '';
            if (response.ok && type.includes('json')) {
                const body = await response.json();
                if (accept(body)) {
                    return body;
                }

                last = 'not ready yet';
            } else {
                last = `${response.status} ${type}`;
            }
        } catch (error) {
            last = error.message;
        }

        await sleep(1000);
    }

    throw new Error(`${what} did not come up within ${timeoutMs}ms (last: ${last})`);
}

// Jellyfin rewrites its configuration between wizard steps and briefly answers 404 or 503.
async function retry(fn, attempts = 30) {
    let last;
    for (let i = 0; i < attempts; i++) {
        try {
            return await fn();
        } catch (error) {
            last = error;
            await sleep(1000);
        }
    }

    throw last;
}

export async function jellyfin(base, method, path, { token, body, raw } = {}) {
    const response = await fetch(base + path, {
        method,
        headers: {
            'Content-Type': 'application/json',
            Authorization: token ? `${CLIENT_AUTH}, Token="${token}"` : CLIENT_AUTH
        },
        body: body === undefined ? undefined : JSON.stringify(body)
    });
    if (raw) {
        return response;
    }

    const text = await response.text();
    if (!response.ok) {
        throw new Error(`${method} ${path} -> ${response.status} ${text.slice(0, 300)}`);
    }

    return text ? JSON.parse(text) : null;
}

export async function signInAs(base, user) {
    const session = await jellyfin(base, 'POST', '/Users/AuthenticateByName', { body: { Username: user.name, Pw: user.password } });
    return { token: session.AccessToken, id: session.User.Id };
}

export async function startStack() {
    const [plugins, media] = await Promise.all([stagePlugins(), makeMedia()]);
    await stopStack();

    await docker('network', 'create', NETWORK);
    await docker('create', '--name', YTDL, '--network', NETWORK, '--network-alias', 'ytdl',
        '--publish', `${BIND}::17442`, '-e', `ADMIN_KEY=${ADMIN_KEY}`, '-e', 'MEDIA_DIR=/media',
        NODE_IMAGE, 'node', '--input-type=module', '-e', await readFile(join(HERE, 'fake-ytdl.mjs'), 'utf8'));
    // The folder's contents, so they land in /media whether or not the image already has one.
    await dockerCopy(`${media}/.`, `${YTDL}:/media`);
    await docker('start', YTDL);

    // A published server URL, as most servers behind a reverse proxy have. Jellyfin hands it
    // out as its own address, so a stream link built from it would send Jellyfin's requests to
    // itself through a proxy that is not there.
    await docker('create', '--name', JELLYFIN, '--network', NETWORK, '--network-alias', 'jellyfin',
        '--publish', `${BIND}::8096`, '-e', 'TZ=UTC', '-e', 'JELLYFIN_PublishedServerUrl=https://jellyfin.example.invalid',
        JELLYFIN_IMAGE);
    await dockerCopy(plugins, `${JELLYFIN}:/config/`);
    await docker('start', JELLYFIN);

    const port = async (name, inner) => (await docker('port', name, inner)).split('\n')[0].split(':').pop();
    const base = `http://${BIND}:${await port(JELLYFIN, '8096/tcp')}`;
    const ytdlBase = `http://${BIND}:${await port(YTDL, '17442/tcp')}`;

    // A booting Jellyfin first answers with a placeholder, then 503, then the real thing.
    let info = await waitFor(`${base}/System/Info/Public`, body => 'Version' in body, 180_000, 'Jellyfin');
    if (!info.StartupWizardCompleted) {
        await waitFor(`${base}/Startup/Configuration`, () => true, 120_000, 'the Jellyfin wizard');
        await retry(() => jellyfin(base, 'POST', '/Startup/Configuration', {
            body: { UICulture: 'en-US', MetadataCountryCode: 'US', PreferredMetadataLanguage: 'en' }
        }));
        await retry(() => jellyfin(base, 'GET', '/Startup/User'));
        await retry(() => jellyfin(base, 'POST', '/Startup/User', { body: { Name: ADMIN.name, Password: ADMIN.password } }));
        await retry(() => jellyfin(base, 'POST', '/Startup/RemoteAccess', {
            body: { EnableRemoteAccess: true, EnableAutomaticPortMapping: false }
        }));
        await retry(() => jellyfin(base, 'POST', '/Startup/Complete'));
    }

    info = await waitFor(`${base}/System/Info/Public`, body => 'Version' in body, 60_000, 'Jellyfin');
    const admin = await retry(() => signInAs(base, ADMIN));

    const loaded = await jellyfin(base, 'GET', '/Plugins', { token: admin.token });
    const plugin = loaded.find(entry => entry.Id.replaceAll('-', '') === PLUGIN_ID.replaceAll('-', ''));
    if (!plugin || plugin.Status !== 'Active') {
        const tail = (await exec('docker', ['logs', '--tail', '80', JELLYFIN]).catch(() => ({ stdout: '' }))).stdout;
        throw new Error(`ytdl-material did not load on Jellyfin ${info.Version} (status: ${plugin?.Status ?? 'not listed'}).\n${tail}`);
    }

    const users = { admin: { ...ADMIN, jellyfinId: admin.id } };
    for (const name of USERS) {
        const created = await jellyfin(base, 'POST', '/Users/New', {
            token: admin.token,
            body: { Name: name, Password: `${name}-harness-pw` }
        });
        users[name] = { name, password: `${name}-harness-pw`, jellyfinId: created.Id };
    }

    return { base, ytdlBase, jellyfinVersion: info.Version, adminToken: admin.token, users };
}

export async function configurePlugin(base, token, values) {
    const config = await jellyfin(base, 'GET', `/Plugins/${PLUGIN_ID}/Configuration`, { token });
    await jellyfin(base, 'POST', `/Plugins/${PLUGIN_ID}/Configuration`, { token, body: Object.assign(config, values) });
}

// Runs the synchronization task and waits for it to finish.
export async function synchronize(base, token) {
    const tasks = await jellyfin(base, 'GET', '/ScheduledTasks', { token });
    const task = tasks.find(entry => entry.Key === 'YtdlMaterialSynchronize');
    if (!task) {
        throw new Error('The synchronization task is not registered.');
    }

    const before = task.LastExecutionResult?.EndTimeUtc ?? null;
    for (let attempt = 0; attempt < 20; attempt++) {
        const current = await jellyfin(base, 'GET', `/ScheduledTasks/${task.Id}`, { token });
        if (current.State === 'Idle') {
            break;
        }

        await sleep(500);
    }

    await jellyfin(base, 'POST', `/ScheduledTasks/Running/${task.Id}`, { token });
    const deadline = Date.now() + 120_000;
    while (Date.now() < deadline) {
        await sleep(500);
        const current = await jellyfin(base, 'GET', `/ScheduledTasks/${task.Id}`, { token });
        const end = current.LastExecutionResult?.EndTimeUtc ?? null;
        if (current.State === 'Idle' && end && end !== before) {
            return current.LastExecutionResult;
        }
    }

    throw new Error('Synchronization did not finish within two minutes.');
}

export async function stopStack({ logDir } = {}) {
    if (logDir) {
        await mkdir(logDir, { recursive: true });
        for (const name of [JELLYFIN, YTDL]) {
            const logs = await exec('docker', ['logs', name], { maxBuffer: 64 * 1024 * 1024 })
                .then(({ stdout, stderr }) => stdout + stderr)
                .catch(() => '');
            if (logs) {
                await writeFile(join(logDir, `${name}.log`), logs);
            }
        }
    }

    await docker('rm', '-f', '-v', JELLYFIN, YTDL).catch(() => {});
    await docker('network', 'rm', NETWORK).catch(() => {});
}
