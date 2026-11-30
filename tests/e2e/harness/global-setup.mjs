import { join } from 'node:path';
import { ADMIN_KEY, HARNESS_ROOT, JELLYFIN_IMAGE, configurePlugin, startStack, stopStack, synchronize } from './stack.mjs';

// Builds the plugin, boots Jellyfin next to the stand-in ytdl-material, points the plugin at it
// and runs the first synchronization, then hands the addresses and users to the tests.
export default async function globalSetup() {
    const started = Date.now();
    const stack = await startStack();
    await configurePlugin(stack.base, stack.adminToken, { YtdlUrl: 'http://ytdl:17442', AdminApiKey: ADMIN_KEY });
    const result = await synchronize(stack.base, stack.adminToken);
    if (result.Status !== 'Completed') {
        throw new Error(`The first synchronization ended ${result.Status}: ${result.ErrorMessage ?? 'no message'}`);
    }

    process.env.YTDL_MATERIAL_E2E = JSON.stringify(stack);

    const seconds = ((Date.now() - started) / 1000).toFixed(1);
    console.log(`Jellyfin ${stack.jellyfinVersion} (${JELLYFIN_IMAGE}) at ${stack.base}`);
    console.log(`Stand-in ytdl-material at ${stack.ytdlBase}`);
    console.log(`Ready in ${seconds}s`);

    return async () => {
        if (process.env.HARNESS_KEEP) {
            console.log(`HARNESS_KEEP set: left running. Jellyfin ${stack.base} (admin / harness-admin-pw).`);
            console.log('Remove with: docker rm -f -v ytdl-material-e2e-jellyfin ytdl-material-e2e-ytdl && docker network rm ytdl-material-e2e');
            return;
        }

        await stopStack({ logDir: join(HARNESS_ROOT, 'test-results') });
    };
}
