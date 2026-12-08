// node --test scripts/tests/docker-smoke.test.mjs (run by tests/Repo.Tests ScriptsTests): docker-smoke.mjs's work-folder
// guard, its wait for the server and the script route it asks each plugin for, without Docker.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { checkWorkFolder, findPlugins, parseArgs, scriptRoute, waitFor, WORK_MARKER } from '../docker-smoke.mjs';

function tempRoot(t) {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'jfp-docker-smoke-'));
    t.after(() => fs.rmSync(root, { recursive: true, force: true }));
    return root;
}

test('the work folder: inside the checkout, and new, empty, the default or marked as its own', (t) => {
    const root = tempRoot(t);
    const defaultWork = path.join(root, 'artifacts', 'docker-smoke');
    const opts = { root, defaultWork };
    const folder = (name, files = []) => {
        const dir = path.join(root, name);
        fs.mkdirSync(dir, { recursive: true });
        for (const file of files) fs.writeFileSync(path.join(dir, file), 'x');
        return dir;
    };

    // Allowed: a folder that isn't there yet, an empty one, one with the marker, and the default even with files in it.
    checkWorkFolder(path.join(root, 'artifacts', 'new'), opts);
    checkWorkFolder(folder('artifacts/empty'), opts);
    checkWorkFolder(folder('artifacts/used', [WORK_MARKER, 'jellyfin.log']), opts);
    checkWorkFolder(folder('artifacts/docker-smoke', ['jellyfin.log']), opts);

    // Refused: a folder of the checkout with other files in it (.git, a plugin's), a file, the checkout itself, outside it.
    assert.throws(() => checkWorkFolder(folder('.git', ['config', 'HEAD']), opts), /isn't a work folder of this script \(it has no \.docker-smoke-work\)/);
    assert.throws(() => checkWorkFolder(folder('plugins/Bookmarks', ['build.yaml']), opts), /isn't a work folder of this script/);
    fs.writeFileSync(path.join(root, 'notes.txt'), 'x');
    assert.throws(() => checkWorkFolder(path.join(root, 'notes.txt'), opts), /is a file, not a folder/);
    assert.throws(() => checkWorkFolder(root, opts), /must be a folder inside/);
    assert.throws(() => checkWorkFolder(path.join(root, '..', 'elsewhere'), opts), /must be a folder inside/);
});

test('--work goes through the guard, and port 8096 is refused', () => {
    const plugins = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', '..', 'plugins');
    assert.throws(() => parseArgs(['--work', plugins]), /isn't a work folder of this script/);
    assert.throws(() => parseArgs(['--port', '8096']), /port of an installed Jellyfin/);
});

test('waitFor asks again until the answer is ready, and stops at the deadline or when the container stopped', async () => {
    let clock = 0;
    const timing = { now: () => clock, pause: async (ms) => { clock += ms; }, pauseMs: 2000 };

    // 503 from the start-up server for a while, then 200: well past a fixed 30 tries of 2 s, within the deadline.
    const answers = [...Array(40).fill({ status: 503 }), { status: 200 }];
    let asked = 0;
    const ready = await waitFor(async () => answers[asked++], (r) => r.status === 200, { ...timing, deadline: 300000 });
    assert.equal(ready.status, 200);
    assert.equal(asked, 41);

    // Never ready: asked until the deadline, then the last answer.
    clock = 0;
    asked = 0;
    const late = await waitFor(async () => { asked++; return { status: 503 }; }, (r) => r.status === 200, { ...timing, deadline: 10000 });
    assert.equal(late.status, 503);
    assert.equal(asked, 6);

    // The container stopped: no more asking.
    clock = 0;
    asked = 0;
    const gone = await waitFor(async () => { asked++; return { status: 0 }; }, (r) => r.status === 200, { ...timing, deadline: 300000, stopped: () => asked >= 2 });
    assert.equal(gone.status, 0);
    assert.equal(asked, 2);

    // Past the deadline already: asked once all the same.
    asked = 0;
    await waitFor(async () => { asked++; return { status: 503 }; }, () => false, { ...timing, deadline: -1 });
    assert.equal(asked, 1);
});

test('the script route is the one the controllers declare: ClientScript, else AdminScript, else none', () => {
    assert.equal(scriptRoute(['[HttpGet("ClientScript")]', '[HttpGet("AdminScript")]']), 'ClientScript');
    assert.equal(scriptRoute(['    [AllowAnonymous]\n    [HttpGet("AdminScript")]']), 'AdminScript');
    assert.equal(scriptRoute(['// GET ClientScript comes later', '[HttpGet("Diagnostics")]']), null);
    assert.equal(scriptRoute([]), null);
});

test("every plugin built for Jellyfin 12 has a route prefix and a script route: its ClientScript (Track Names' since 0.12.8)", () => {
    const plugins = findPlugins();
    assert.ok(plugins.length >= 7, plugins.map((p) => p.folder).join(','));
    for (const plugin of plugins) {
        assert.ok(plugin.prefix, plugin.folder);
        assert.ok(plugin.script, plugin.folder);
    }

    const routes = Object.fromEntries(plugins.map((p) => [p.folder, p.script]));
    for (const folder of ['AccessRoles', 'Bookmarks', 'LibraryMaintenance', 'SmartSearch', 'TagCloud', 'TrackNames', 'UserRatings']) {
        assert.equal(routes[folder], 'ClientScript', folder);
    }
});
