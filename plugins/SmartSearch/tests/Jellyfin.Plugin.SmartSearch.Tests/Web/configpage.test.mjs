// Smart Search's settings page in the kit's fake page, built from the real markup of Configuration/configPage.html, with
// its inline script: Export (GET /SmartSearch/Admin/Export, saved under the server's file name), Import (a file, a dry run
// with its report: the counts, the owners, the notes and the dynamic collections it would break; then Import with the same
// options, forced only when the admin says so; a refusal's reason) and the snapshots (listed, a restore checked first,
// then restored). Every value the server sends is text. SettingsTests runs it:
//   node --test plugins/SmartSearch/tests/Jellyfin.Plugin.SmartSearch.Tests/Web/configpage.test.mjs
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { buildFromHtml, createPage } from '../../../../../kit/web/tests/fake-dom.mjs';

const html = fs.readFileSync(new URL('../../../Jellyfin.Plugin.SmartSearch/Configuration/configPage.html', import.meta.url), 'utf8');
const script = /<script type="text\/javascript">([\s\S]*?)<\/script>/.exec(html)[1];
// The page element (#SmartSearchConfigPage) from the real markup, as fake DOM (the kit's buildFromHtml).
function build(page) {
    return buildFromHtml(page, html, 'SmartSearchConfigPage');
}

const EVIL = '<img src=x onerror="window.__pwned=1">‮owner';

function snapshots(list) {
    return { Store: { Status: 'Ok', ReadOnly: false }, Snapshots: list };
}

// A response as ApiClient.ajax rejects with: status and a JSON body.
function refusal(status, body) {
    return { status, json: () => Promise.resolve(body) };
}

async function open(answer, options = {}) {
    const page = createPage();
    const root = build(page);
    page.document.body.append(root);
    page.context.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() {} };
    const requests = [];
    let snapshotList = options.snapshots || snapshots([]);
    page.context.ApiClient = {
        getUrl: (path) => 'http://127.0.0.1:8112/' + path,
        // Without options.settings the settings form isn't under test: its read never ends. With it ({ config, failures:
        // { load, save }, saved: [] }) the read answers the configuration, or rejects as jellyfin-web's ApiClient does.
        getPluginConfiguration: () => (!options.settings ? new Promise(() => {})
            : options.settings.failures.load ? Promise.reject(options.settings.failures.load) : Promise.resolve(JSON.parse(JSON.stringify(options.settings.config)))),
        updatePluginConfiguration: (id, updated) => {
            if (options.settings.failures.save) {
                return Promise.reject(options.settings.failures.save);
            }

            options.settings.saved.push(JSON.parse(JSON.stringify(updated)));
            options.settings.config = JSON.parse(JSON.stringify(updated));
            return Promise.resolve({});
        },
        getJSON: (url) => {
            requests.push({ type: 'GET', url });
            if (String(url).endsWith('/SmartSearch/Admin/Snapshots')) {
                return Promise.resolve(JSON.parse(JSON.stringify(snapshotList)));
            }

            if (options.diagnostics && String(url).endsWith('/SmartSearch/Admin/Diagnostics')) {
                return Promise.resolve(JSON.parse(JSON.stringify(options.diagnostics)));
            }

            return Promise.resolve({});
        },
        ajax: (request) => {
            requests.push(request);
            return answer(request);
        }
    };
    const urls = [];
    page.context.URL = { createObjectURL: (blob) => {
        urls.push(blob);
        return 'blob:1';
    }, revokeObjectURL() {} };
    // The fake page's <select multiple> gets the options list the form reads and writes.
    const kinds = root.querySelector('#AllowedItemKinds');
    kinds.options = kinds.querySelectorAll('option');
    page.run(script, 'configPage.html');
    page.dispatch(root, 'pageshow');
    await page.flush();
    await page.flush();
    const q = (selector) => root.querySelector(selector);
    return {
        page,
        root,
        q,
        show: async () => {
            page.dispatch(root, 'pageshow');
            await page.flush();
            await page.flush();
        },
        submit: async () => {
            page.dispatch(q('#SmartSearchConfigForm'), 'submit', { cancelable: true });
            for (let i = 0; i < 4; i++) {
                await page.flush();
            }
        },
        requests,
        urls,
        posts: () => requests.filter((r) => r.type === 'POST'),
        setSnapshots: (next) => {
            snapshotList = next;
        },
        settle: async () => {
            for (let i = 0; i < 6; i++) {
                await page.flush();
            }
        }
    };
}

function chooseFile(view, text) {
    const input = view.q('#SmartSearchImportFile');
    input.files = [{ name: 'export.json', text: () => Promise.resolve(text) }];
    view.page.dispatch(input, 'change');
}

const REPORT = {
    DryRun: true, Mode: 'Merge', MapUsersBy: 'Id', SourcePluginVersion: '0.6.12.0', ExportedUtc: '2026-11-10T11:43:27Z', SchemaVersion: 1,
    Users: { Mapped: [{ Id: 'a1', NewId: 'a1', Name: EVIL, Records: 2 }], Unknown: [{ Id: 'b2', Name: 'gone', Records: 1, Reason: 'NotOnThisServer' }] },
    Records: { Incoming: 3, Added: 1, Updated: 1, Unchanged: 0, KeptNewer: 0, Removed: 0, SkippedUnknownUser: 1, Skipped: 0 },
    Notes: ['A query of <b>gone</b> was skipped.'],
    SafetySnapshot: null,
    BrokenAutoCollections: [{ Id: 'c1', Name: '<i>Horror</i> 80s', Messages: ['Its query would be removed.'] }]
};

test('Diagnostics: an entry the server couldn\'t describe ({ FailedEntry, Error }) is one line in words, as text; the others as they came', async () => {
    const view = await open(() => Promise.resolve({}), {
        diagnostics: { KitVersion: '1.0', Store: { FailedEntry: true, Error: EVIL }, Users: { FailedEntry: true }, Pages: { Count: 2 } }
    });
    await view.settle();
    const shown = JSON.parse(view.q('#smartSearchDiagnostics').textContent);
    assert.equal(shown.Store, 'Couldn\'t be read (' + EVIL + '). The server log has the details.');
    assert.equal(shown.Users, 'Couldn\'t be read. The server log has the details.');
    assert.equal(shown.KitVersion, '1.0');
    assert.deepEqual(shown.Pages, { Count: 2 });
    assert.equal(view.page.context.__pwned, undefined);
});

test('Export saves the server\'s file under its name, with the session\'s authorization; a refusal says why', async () => {
    let fail = false;
    const view = await open((request) => {
        if (fail) {
            return Promise.reject(refusal(503, { title: 'Unavailable', detail: 'The saved queries <can\'t> be read.' }));
        }

        return Promise.resolve({
            headers: { get: (name) => name === 'Content-Disposition' ? 'attachment; filename=smartsearch-saved-queries-export-20261110.json; filename*=UTF-8\'\'smartsearch-saved-queries-export-20261110.json' : null },
            blob: () => Promise.resolve({ size: 10 })
        });
    });
    view.q('#SmartSearchExport').click();
    await view.settle();
    const get = view.requests.find((r) => r.type === 'GET' && String(r.url).endsWith('/SmartSearch/Admin/Export'));
    assert.ok(get, 'the export read through ApiClient');
    assert.equal(view.urls.length, 1);
    assert.match(view.q('#SmartSearchExportStatus').textContent, /^Exported as smartsearch-saved-queries-export-20261110\.json\./);
    fail = true;
    view.q('#SmartSearchExport').click();
    await view.settle();
    assert.equal(view.q('#SmartSearchExportStatus').textContent, 'The saved queries <can\'t> be read.');
    assert.equal(view.q('#SmartSearchExportStatus [role="alert"]').children.length, 0, 'text, no elements');
});

test('Import: a dry run of the chosen file shows what would change, the owners, the notes and the dynamic collections it would break, as text; Import then runs it, forced only when asked', async () => {
    const view = await open((request) => {
        const dry = /dryRun=true/.test(request.url);
        return Promise.resolve(Object.assign({}, REPORT, { DryRun: dry, SafetySnapshot: dry ? null : 'saved-queries-import-1.json' }));
    });
    assert.equal(view.q('#SmartSearchImportDryRun').disabled, true, 'no file yet');
    chooseFile(view, '{"Format":"jellyfin-plugin-export/1"}');
    assert.equal(view.q('#SmartSearchImportDryRun').disabled, false);
    assert.equal(view.q('#SmartSearchImportApply').disabled, true, 'a dry run first');
    view.q('#SmartSearchImportMode').value = 'Replace';
    view.q('#SmartSearchImportUsers').value = 'Name';
    view.q('#SmartSearchImportDryRun').click();
    await view.settle();
    const dry = view.posts()[0];
    assert.equal(dry.url, 'http://127.0.0.1:8112/SmartSearch/Admin/Import?mode=Replace&mapUsersBy=Name&dryRun=true');
    assert.equal(dry.data, '{"Format":"jellyfin-plugin-export/1"}');
    const report = view.q('#SmartSearchImportReport');
    assert.equal(report.querySelector('p').textContent, 'Dry run, nothing was changed. The file is an export of Smart Search 0.6.12.0 from '
        + new Date('2026-11-10T11:43:27Z').toLocaleString() + ', with 3 queries. The import would add 1, update 1, leave 0 unchanged, keep 0 newer here, remove 0, and skip 1 (1 of users not found here).');
    assert.deepEqual(report.querySelectorAll('td').map((td) => td.textContent), [EVIL, 'Found', '2', 'gone', 'Not found: no user here has this id', '1']);
    assert.equal(report.querySelectorAll('img, b, i').length, 0, 'markup stays text');
    assert.match(report.textContent, /A query of <b>gone<\/b> was skipped\./);
    assert.match(report.textContent, /1 dynamic collection would lose the saved query it uses:/);
    assert.equal(report.querySelector('li bdi').textContent, '<i>Horror</i> 80s');
    assert.equal(report.querySelector('li .fieldDescription').textContent, 'Its query would be removed.');
    assert.equal(view.q('#SmartSearchImportApply').disabled, false);

    // Not forced: the server decides (it refuses while references would break).
    view.q('#SmartSearchImportApply').click();
    await view.settle();
    assert.equal(view.posts()[1].url, 'http://127.0.0.1:8112/SmartSearch/Admin/Import?mode=Replace&mapUsersBy=Name&dryRun=false');
    assert.match(view.q('#SmartSearchImportReport').textContent, /^Imported\./);
    assert.match(view.q('#SmartSearchImportReport').textContent, /saved-queries-import-1\.json/);
    assert.equal(view.q('#SmartSearchImportApply').disabled, true, 'done: a new dry run before another import');
    // Forced, once the admin ticks the box under the list.
    view.q('#SmartSearchImportDryRun').click();
    await view.settle();
    view.q('#SmartSearchImportReport .smartSearchForce').checked = true;
    view.q('#SmartSearchImportApply').click();
    await view.settle();
    assert.equal(view.posts()[3].url, 'http://127.0.0.1:8112/SmartSearch/Admin/Import?mode=Replace&mapUsersBy=Name&dryRun=false&force=true');
    // The forced run's report lists what lost its query, as the dry run listed it, without the box.
    const done = view.q('#SmartSearchImportReport');
    assert.match(done.textContent, /^Imported\./);
    assert.match(done.textContent, /1 dynamic collection lost the saved query it uses:/);
    assert.equal(done.querySelector('li bdi').textContent, '<i>Horror</i> 80s');
    assert.equal(done.querySelector('.smartSearchForce'), null);
    // Another option needs another dry run.
    view.q('#SmartSearchImportDryRun').click();
    await view.settle();
    view.page.dispatch(view.q('#SmartSearchImportMode'), 'change');
    assert.equal(view.q('#SmartSearchImportApply').disabled, true);
    assert.equal(view.page.context.__pwned, undefined);
});

test('Import: an export with dynamic collections reports them apart, with their notes and snapshot, as text', async () => {
    const view = await open((request) => Promise.resolve(Object.assign({}, REPORT, {
        DryRun: /dryRun=true/.test(request.url),
        AutoCollections: {
            Records: { Incoming: 2, Added: 1, Updated: 0, Unchanged: 1, KeptNewer: 0, Skipped: 0, SkippedUnknownUser: 0 },
            NotCreated: 1,
            Notes: ['1 dynamic collections are new here and have no collection yet: <b>Create</b>.'],
            SafetySnapshot: /dryRun=true/.test(request.url) ? null : 'auto-collections-import-1.json'
        }
    })));
    chooseFile(view, '{"Format":"jellyfin-plugin-export/1"}');
    view.q('#SmartSearchImportDryRun').click();
    await view.settle();
    const report = view.q('#SmartSearchImportReport');
    assert.match(report.textContent, /Dynamic collections in the file: 2. The import would add 1 \(without collections\), update 0, leave 1 unchanged, keep 0 newer here, and skip 0\./);
    assert.match(report.textContent, /no collection yet: <b>Create<\/b>\./);
    assert.equal(report.querySelectorAll('b').length, 0, 'markup stays text');
    view.q('#SmartSearchImportApply').click();
    await view.settle();
    assert.match(view.q('#SmartSearchImportReport').textContent, /Added 1 \(without collections\)/);
    assert.match(view.q('#SmartSearchImportReport').textContent, /auto-collections-import-1\.json/);
});

test('an import the server refuses: its reason, and the dynamic collections it names, as text', async () => {
    const view = await open(() => Promise.reject(refusal(409, { title: 'Conflict', detail: 'The import would break dynamic collections.', code: 'BreaksAutoCollections', autoCollections: [{ id: 'c1', name: '<b>Kids</b>', messages: ['It would lose its query.'] }] })));
    chooseFile(view, '{}');
    view.q('#SmartSearchImportDryRun').click();
    await view.settle();
    const report = view.q('#SmartSearchImportReport');
    assert.equal(report.querySelector('[role="alert"]').textContent, 'The import would break dynamic collections.');
    assert.equal(report.querySelector('li bdi').textContent, '<b>Kids</b>');
    assert.equal(report.querySelectorAll('b').length, 0);
});

test('the snapshots: listed newest first, a restore checked first (nothing changed), then restored from its report; the list read again', async () => {
    const list = snapshots([
        { Name: 'saved-queries-import-20261110-114327.json', Kind: 'PreOp', Operation: 'import', Utc: '2026-11-10T11:43:27Z', Size: 1584 },
        { Name: 'saved-queries-20261109.json', Kind: 'Daily', Operation: null, Utc: '2026-11-09T03:00:00Z', Size: 900 }
    ]);
    const view = await open((request) => Promise.resolve(/dryRun=true/.test(request.url)
        ? { DryRun: true, RestoredFrom: 'saved-queries-20261109.json', Queries: 4, BrokenAutoCollections: [] }
        : { DryRun: false, RestoredFrom: 'saved-queries-20261109.json', Queries: 4, BrokenAutoCollections: [] }), { snapshots: list });
    const rows = view.q('#SmartSearchSnapshots').querySelectorAll('tr');
    assert.equal(rows.length, 3);
    assert.deepEqual(rows[1].querySelectorAll('td').map((td) => td.textContent).slice(1), ['Before an import', '2 KB', 'Check restore']);
    assert.deepEqual(rows[2].querySelectorAll('td').map((td) => td.textContent).slice(1, 2), ['Daily']);
    rows[2].querySelector('.smartSearchRestoreCheck').click();
    await view.settle();
    assert.equal(view.posts()[0].url, 'http://127.0.0.1:8112/SmartSearch/Admin/Snapshots/Restore?name=saved-queries-20261109.json&dryRun=true');
    const report = view.q('#SmartSearchRestoreReport');
    assert.equal(report.querySelector('p').textContent, 'Checked, nothing was changed. Restoring saved-queries-20261109.json would make the saved queries its 4 queries, after a snapshot of them as they are now.');
    const reads = view.requests.filter((r) => r.type === 'GET').length;
    report.querySelector('.smartSearchRestoreApply').click();
    await view.settle();
    assert.equal(view.posts()[1].url, 'http://127.0.0.1:8112/SmartSearch/Admin/Snapshots/Restore?name=saved-queries-20261109.json&dryRun=false');
    assert.equal(view.q('#SmartSearchRestoreReport').textContent, 'Restored saved-queries-20261109.json: 4 queries.');
    assert.equal(view.requests.filter((r) => r.type === 'GET').length, reads + 1, 'the list read again');

    const empty = await open(() => Promise.resolve({}));
    assert.equal(empty.q('#SmartSearchSnapshots').textContent, 'No snapshots yet.');
});

test("the dynamic collection definitions' snapshots: listed under their own heading, checked and restored with their own report", async () => {
    const list = snapshots([{ Name: 'saved-queries-20261109.json', Kind: 'Daily', Operation: null, Utc: '2026-11-09T03:00:00Z', Size: 900 }]);
    list.AutoCollections = snapshots([{ Name: 'auto-collections-20261109.json', Kind: 'Daily', Operation: null, Utc: '2026-11-09T03:00:00Z', Size: 2048 }]);
    const view = await open((request) => Promise.resolve(/dryRun=true/.test(request.url)
        ? { DryRun: true, RestoredFrom: 'auto-collections-20261109.json', AutoCollections: 3 }
        : { DryRun: false, RestoredFrom: 'auto-collections-20261109.json', AutoCollections: 3, SafetySnapshot: 'auto-collections-restore-1.json' }), { snapshots: list });
    const node = view.q('#SmartSearchSnapshots');
    assert.deepEqual(node.querySelectorAll('h4').map((h) => h.textContent), ['Saved queries', 'Dynamic collection definitions']);
    const tables = node.querySelectorAll('table');
    assert.equal(tables.length, 2);
    tables[1].querySelector('.smartSearchRestoreCheck').click();
    await view.settle();
    assert.equal(view.posts()[0].url, 'http://127.0.0.1:8112/SmartSearch/Admin/Snapshots/Restore?name=auto-collections-20261109.json&dryRun=true');
    const report = view.q('#SmartSearchRestoreReport');
    assert.equal(report.querySelector('p').textContent, 'Checked, nothing was changed. Restoring auto-collections-20261109.json would make the dynamic collection definitions its 3 definitions, after a snapshot of them as they are now.');
    report.querySelector('.smartSearchRestoreApply').click();
    await view.settle();
    assert.equal(view.posts()[1].url, 'http://127.0.0.1:8112/SmartSearch/Admin/Snapshots/Restore?name=auto-collections-20261109.json&dryRun=false');
    assert.equal(view.q('#SmartSearchRestoreReport').textContent, 'Restored auto-collections-20261109.json: 3 dynamic collection definitions.');

    // Only definitions' snapshots: the saved queries say they have none.
    const only = snapshots([]);
    only.AutoCollections = list.AutoCollections;
    const second = await open(() => Promise.resolve({}), { snapshots: only });
    assert.deepEqual(second.q('#SmartSearchSnapshots').querySelectorAll('p').map((p) => p.textContent), ['No snapshots yet.']);
    assert.equal(second.q('#SmartSearchSnapshots').querySelectorAll('table').length, 1);
});

test('a restore refused for the dynamic collections it breaks offers Restore beside the box; forced, its report lists them', async () => {
    const list = snapshots([{ Name: 'saved-queries-20261109.json', Kind: 'Daily', Operation: null, Utc: '2026-11-09T03:00:00Z', Size: 900 }]);
    const broken = [{ Id: 'c1', Name: '<b>Kids</b>', Messages: ['Its query would be removed.'] }];
    const view = await open((request) => {
        if (/dryRun=true/.test(request.url)) {
            return Promise.resolve({ DryRun: true, RestoredFrom: 'saved-queries-20261109.json', Queries: 2, BrokenAutoCollections: [] });
        }

        return /force=true/.test(request.url)
            ? Promise.resolve({ DryRun: false, RestoredFrom: 'saved-queries-20261109.json', Queries: 2, BrokenAutoCollections: broken })
            : Promise.reject(refusal(409, { title: 'Conflict', detail: 'This would remove saved queries that dynamic collections use.', code: 'BreaksAutoCollections', autoCollections: [{ id: 'c1', name: '<b>Kids</b>', messages: ['Its query would be removed.'] }] }));
    }, { snapshots: list });
    view.q('#SmartSearchSnapshots .smartSearchRestoreCheck').click();
    await view.settle();
    // A reference came between the check and the restore: refused, with the box and Restore.
    view.q('#SmartSearchRestoreReport .smartSearchRestoreApply').click();
    await view.settle();
    const report = view.q('#SmartSearchRestoreReport');
    assert.equal(report.querySelector('[role="alert"]').textContent, 'This would remove saved queries that dynamic collections use.');
    assert.equal(report.querySelector('li bdi').textContent, '<b>Kids</b>');
    assert.ok(report.querySelector('.smartSearchForce'), 'the box to go on anyway');
    report.querySelector('.smartSearchForce').checked = true;
    report.querySelector('.smartSearchRestoreApply').click();
    await view.settle();
    assert.equal(view.posts()[2].url, 'http://127.0.0.1:8112/SmartSearch/Admin/Snapshots/Restore?name=saved-queries-20261109.json&dryRun=false&force=true');
    const done = view.q('#SmartSearchRestoreReport');
    assert.match(done.textContent, /^Restored saved-queries-20261109\.json: 2 queries\./);
    assert.match(done.textContent, /1 dynamic collection lost the saved query it uses:/);
    assert.equal(done.querySelector('.smartSearchForce'), null);
    assert.equal(done.querySelector('.smartSearchRestoreApply'), null);
    assert.equal(done.querySelectorAll('b').length, 0);
});

// ------------------------------------------------------------------ loading and saving the settings

// A configuration as the server holds it, every switch on.
function settings() {
    const config = {
        EnableWebUi: true, EnableSearchPage: true, ShowFallbackNav: true, ShowHeaderButton: true, RegisterPluginPages: true, ReportWebAnchorProblems: true,
        AllowQuerySharing: true, EnableAutoCollections: true, ShowCollectionNote: true, AutoCollectionDefaultImage: true, UseUserDataTriggers: true, GuardEnabled: true,
        GuardBlockEmpty: true, PageHostMode: 'Auto', DeletedUserPolicy: 'Detach', CollectionWriter: 'Auto',
        MaxCandidates: 200000, SearchTimeoutSeconds: 30, MaxConcurrentSearches: 4, ResultCacheSeconds: 60, MaxCachedResultIds: 100000, MaxSavedQueriesPerUser: 100, SnapshotsToKeep: 7,
        MaxAutoCollections: 50, MaxMembersPerCollection: 2000, EventDebounceSeconds: 30, EventMaxWaitMinutes: 10, DefinitionCooldownSeconds: 60, StartupPassDelayMinutes: 5,
        DailyPassScanWaitHours: 6, PassCacheMaxItems: 100000, GuardMaxRemovalPercent: 50, GuardMinRemovals: 20,
        AllowedItemKinds: ['Movie', 'Series'], NotOnThePage: 'kept'
    };
    return { config, failures: { load: null, save: null }, saved: [] };
}

test('settings that could not be loaded: the form says why, Save is off and writes nothing; Try again reads them, and Save works', async () => {
    const server = settings();
    const before = JSON.parse(JSON.stringify(server.config));
    server.failures.load = { status: 503, json: () => Promise.resolve({ title: 'Service Unavailable', detail: 'The server is <starting> up.' }) };
    const view = await open(() => Promise.resolve({}), { settings: server });
    const form = view.q('#SmartSearchConfigForm');
    const save = form.querySelector('button[type="submit"]');
    const problem = () => view.q('#smartSearchSettingsProblem');

    assert.equal(problem().getAttribute('role'), 'alert');
    assert.match(problem().textContent, /^The settings couldn't be loaded, so they can't be saved yet\. The server is <starting> up\. /);
    assert.equal(problem().querySelectorAll('starting').length, 0, 'the server\'s sentence is text');
    assert.equal(form.firstElementChild, problem(), 'at the top of the form');
    assert.equal(save.disabled, true);
    assert.equal(save.hasAttribute('disabled'), true);
    assert.ok(!view.q('#EnableWebUi').checked, 'the form was never filled');

    // A submit all the same (Enter in a field): nothing is written, so the blank form never switches the settings off.
    await view.submit();
    assert.deepEqual(server.saved, []);
    assert.deepEqual(server.config, before);

    server.failures.load = new TypeError('Failed to fetch');
    problem().querySelector('button').click();
    await view.settle();
    assert.match(problem().textContent, /can't be saved yet\. The server could not be reached\. /);
    assert.equal(save.disabled, true);

    server.failures.load = null;
    assert.equal(problem().querySelector('button').textContent, 'Try again');
    problem().querySelector('button').click();
    await view.settle();
    assert.equal(problem(), null);
    assert.equal(save.disabled, false);
    assert.equal(save.hasAttribute('disabled'), false);
    assert.equal(view.q('#EnableWebUi').checked, true);
    await view.submit();
    assert.deepEqual(server.saved, [before], 'once loaded, Save writes the settings as they are');
    assert.deepEqual(view.page.errors, []);
});

test('settings shown again that can no longer be loaded: Save goes off until they are read', async () => {
    const server = settings();
    const view = await open(() => Promise.resolve({}), { settings: server });
    const save = view.q('#SmartSearchConfigForm').querySelector('button[type="submit"]');
    assert.equal(save.disabled, false);

    server.failures.load = { status: 500 };
    await view.show();
    assert.equal(save.disabled, true);
    assert.match(view.q('#smartSearchSettingsProblem').textContent, /can't be saved yet\. The server returned an error \(500\)\. /);
    await view.submit();
    assert.deepEqual(server.saved, []);
});

test('settings the page can\'t show: it says the page failed, not the server; Save stays off', async () => {
    const server = settings();
    server.config.AllowedItemKinds = 5;
    const view = await open(() => Promise.resolve({}), { settings: server });
    const problem = view.q('#smartSearchSettingsProblem');
    assert.match(problem.textContent, /^The settings were read, but this page couldn't show them \(.+\), so they can't be saved yet\. Try again$/);
    assert.doesNotMatch(problem.textContent, /could not be reached/);
    assert.equal(view.q('#SmartSearchConfigForm').querySelector('button[type="submit"]').disabled, true);
    await view.submit();
    assert.deepEqual(server.saved, []);
});

test('a save whose request went through but whose page step failed says what is true', async () => {
    const server = settings();
    const view = await open(() => Promise.resolve({}), { settings: server });
    view.page.context.Dashboard.processPluginConfigurationUpdateResult = () => {
        throw new Error('boom');
    };
    await view.submit();
    assert.equal(server.saved.length, 1);
    assert.equal(view.q('#smartSearchSettingsProblem').textContent, 'The settings were saved, but this page couldn\'t show it (boom).');

    // A form the page can't read: nothing is sent.
    view.page.context.Dashboard.processPluginConfigurationUpdateResult = () => {};
    view.q('#AllowedItemKinds').options = null;
    await view.submit();
    assert.equal(server.saved.length, 1);
    assert.match(view.q('#smartSearchSettingsProblem').textContent, /^Nothing was saved: this page couldn't read the form \(.+\)\.$/);
});

test('an earlier load that fails after a later one succeeded changes nothing: no problem line, Save stays on', async () => {
    const server = settings();
    const view = await open(() => Promise.resolve({}), { settings: server });
    const save = view.q('#SmartSearchConfigForm').querySelector('button[type="submit"]');
    const pending = [];
    view.page.context.ApiClient.getPluginConfiguration = () => new Promise((resolve, reject) => pending.push({ resolve, reject }));
    await view.show();
    await view.show();
    assert.equal(pending.length, 2);
    pending[1].resolve(JSON.parse(JSON.stringify(server.config)));
    await view.settle();
    assert.equal(save.disabled, false);
    pending[0].reject({ status: 500 });
    await view.settle();
    assert.equal(view.q('#smartSearchSettingsProblem'), null);
    assert.equal(save.disabled, false);
    assert.deepEqual(view.page.errors, []);
});

test('a save that fails says why above Save; the next save takes the line away', async () => {
    const server = settings();
    const view = await open(() => Promise.resolve({}), { settings: server });
    const save = view.q('#SmartSearchConfigForm').querySelector('button[type="submit"]');
    view.q('#GuardEnabled').checked = false;

    server.failures.save = { status: 400, json: () => Promise.resolve({ title: 'Bad Request', detail: 'The settings were refused.' }) };
    await view.submit();
    const problem = view.q('#smartSearchSettingsProblem');
    assert.equal(problem.getAttribute('role'), 'alert');
    assert.equal(problem.textContent, 'Nothing was saved. The settings were refused.');
    assert.equal(problem.nextElementSibling, save, 'right above Save');
    assert.deepEqual(server.saved, []);
    assert.equal(view.q('#GuardEnabled').checked, false, 'what was changed stays in the form');

    server.failures.save = null;
    await view.submit();
    assert.equal(server.saved.length, 1);
    assert.equal(server.saved[0].GuardEnabled, false);
    assert.equal(server.saved[0].NotOnThePage, 'kept');
    assert.equal(view.q('#smartSearchSettingsProblem'), null);
    assert.deepEqual(view.page.errors, []);
});
