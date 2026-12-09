import { configurePlugin, jellyfin, signInAs, synchronize } from './stack.mjs';

export function stack() {
    return JSON.parse(process.env.YTDL_MATERIAL_E2E);
}

// Each test signs in afresh: Jellyfin replaces a device's session when the same user signs in
// again from it, so a token kept across tests could already be gone.
export async function session(name) {
    const { base, users } = stack();
    return signInAs(base, users[name]);
}

export async function api(who, method, path, body) {
    return jellyfin(stack().base, method, path, { token: who.token, body });
}

export async function raw(who, method, path, init = {}) {
    return fetch(stack().base + path, {
        method,
        ...init,
        headers: {
            ...(init.headers ?? {}),
            Authorization: `MediaBrowser Client="ytdl-material harness", Device="harness", DeviceId="ytdl-material-e2e", Version="1.0.0", Token="${who.token}"`
        }
    });
}

export async function videos(who) {
    const result = await api(who, 'GET', `/Items?userId=${who.id}&Recursive=true&IncludeItemTypes=MusicVideo,Audio&Fields=Path,ProviderIds,Tags,Genres,Studios,PrimaryImageAspectRatio,Chapters,ExternalUrls,UserData`);
    return result.Items;
}

export async function video(who, name) {
    return (await videos(who)).find(item => item.Name === name);
}

export async function playlists(who) {
    const result = await api(who, 'GET', `/Items?userId=${who.id}&Recursive=true&IncludeItemTypes=Playlist`);
    const lists = {};
    for (const playlist of result.Items) {
        const entries = await api(who, 'GET', `/Playlists/${playlist.Id}/Items?userId=${who.id}`);
        lists[playlist.Name] = entries.Items.map(item => item.Name);
    }
    return lists;
}

export async function sync() {
    const { base } = stack();
    const admin = await session('admin');
    const result = await synchronize(base, admin.token);
    const status = await jellyfin(base, 'GET', '/Plugins/YtdlMaterial/Status', { token: admin.token });
    return { result, status };
}

export async function settings(values) {
    const admin = await session('admin');
    await configurePlugin(stack().base, admin.token, values);
}

// What the stand-in ytdl-material was asked, and a way to change its catalog.
export async function ytdlLog() {
    return (await fetch(`${stack().ytdlBase}/__log`)).json();
}

export async function clearYtdlLog() {
    await fetch(`${stack().ytdlBase}/__log`, { method: 'DELETE' });
}

export async function mutate(change) {
    return (await fetch(`${stack().ytdlBase}/__mutate`, { method: 'POST', body: JSON.stringify(change) })).json();
}

// Signs a user in through Jellyfin Web's own login form.
export async function signInToWeb(page, name) {
    const { base, users } = stack();
    await page.goto(`${base}/web/`);
    await page.locator('#txtManualName').fill(users[name].name);
    await page.locator('#txtManualPassword').fill(users[name].password);
    await page.locator('#txtManualPassword').press('Enter');
    await page.waitForURL(/#\/home/, { timeout: 30_000 });
}
