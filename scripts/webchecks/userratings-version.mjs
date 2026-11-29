// The User Ratings And Reviews versions that gen-data.mjs, gen-details.mjs, gen-moderation.mjs, gen-settings.mjs and
// gen-stars.mjs check in their webchecks (each checks that the served script is the checkout's build). They are read
// from plugins/UserRatings/build.12.yaml (Jellyfin 12, the released line) and build.yaml (Jellyfin 10.11), so a version
// bump changes them in one place. The step names and titles don't name a version, so one set of webchecks fits both
// lines. After a bump, run the five generators again: Repo.Tests compares their files with what they write, so a stale
// file fails there.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const folder = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', '..', 'plugins', 'UserRatings');

function versionOf(file) {
    const buildFile = path.join(folder, file);
    const match = /^version:\s*"(\d+\.\d+\.\d+\.\d+)"\s*$/m.exec(fs.readFileSync(buildFile, 'utf8'));
    if (!match) {
        throw new Error(`${buildFile} has no line version: "a.b.c.d"`);
    }
    return match[1];
}

/** The four-part version of the released line (build.12.yaml), as the server and the web script report it (2.0.1.0). */
export const VERSION = versionOf('build.12.yaml');

/** The four-part version of the Jellyfin 10.11 line (build.yaml). */
export const VERSION_10_11 = versionOf('build.yaml');

/**
 * A JavaScript expression, run in the page, for the version the page's server should serve: the web client's own
 * version (ApiClient.appVersion(), "12.4.0" or "10.11.5" in a browser) says which line the sandbox runs.
 */
export const EXPECTED_VERSION_JS = `(parseInt(ApiClient.appVersion(), 10) >= 12 ? '${VERSION}' : '${VERSION_10_11}')`;
