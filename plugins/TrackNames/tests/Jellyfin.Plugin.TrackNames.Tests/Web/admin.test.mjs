// Track Names' Dashboard page in the kit's fake page, with the built AdminScript module (WebTests writes it to a file
// and runs KIT_ADMIN_SCRIPT=<file> node --test admin.test.mjs). Each test imports its own copy of the module (a query
// string on the file URL) into a fresh page, so no kit state is shared. The module runs in Node's realm: the page's
// window, document, fetch and Event become globals for it.
import test from 'node:test';
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';
import { createPage } from '../../../../../kit/web/tests/fake-dom.mjs';

const file = process.env.KIT_ADMIN_SCRIPT;
const skip = !file ? 'KIT_ADMIN_SCRIPT is not set' : false;
let imports = 0;

const SETTINGS = '/TrackNames/Admin/Settings';
const CANDIDATES = '/TrackNames/Candidates';
const DISMISSED = '/TrackNames/Candidates/Dismissed';
const HISTORY = '/TrackNames/History';
const JOBS = '/TrackNames/Jobs';
const TASKS = '/ScheduledTasks';
const USERS = '/Users';
const TASK_ID = '6c0a1f2e9d8b4c7a8e5f3d2c1b0a9f8e';
const KEY = 'sk-ant-api03-typed-key';
const ADMIN = 'a0000000000000000000000000000001';
const OTHER_ADMIN = 'a0000000000000000000000000000002';

// GET …/Admin/Settings' answer: by default the defaults with no key set.
function settings(changes) {
    return Object.assign({
        EnableContextMenu: true, MkvToolNixFolder: '', SetCommentaryFlag: true, NamePattern: 'Commentary with {people}',
        GenericNameWords: ['ENG', 'DOLBY', 'Digital'], CandidateScanSchedule: 'Weekly',
        AnthropicApiKeySet: false, Model: 'claude-opus-5-5', MaxSearchesPerItem: 8, MonthlyCapUsd: 10, AutoApply: false,
        AutoApplyTarget: 'Jellyfin', AutoApplyMinConfidence: 0.85, EnableWebUi: true, ReportWebAnchorProblems: true
    }, changes || {});
}

// A candidate as GET …/Candidates answers it: by default a movie with one suspect track.
function candidate(n, changes) {
    return Object.assign({
        Id: 'c' + String(n).padStart(31, '0'), PrimaryItemId: null, Type: 'Movie', Name: 'Movie ' + n, Year: 2000 + n, SeriesName: null,
        SeasonNumber: null, EpisodeNumber: null, Path: 'C:\\media\\Movie ' + n + '.mkv', Container: 'mkv', Score: 3, AudioTracks: 3, FlagsRead: 'Ok',
        Tracks: [{
            AudioPosition: 2, StreamIndex: 2, Title: 'ENG - DOLBY', Codec: 'ac3', Channels: 2, Language: 'eng', BitRate: 192000, Score: 3, Kind: null,
            Reasons: [{ Code: 'GenericName', Text: 'Its name "ENG - DOLBY" has only language, codec or channel words.' }, { Code: 'FewerChannels', Text: '2 channels while the first track has 6 channels.' }, { Code: 'SameLanguage', Text: 'The same language as the first track (eng).' }]
        }]
    }, changes || {});
}

const LAST_SCAN = { StartedUtc: '2026-12-07T10:00:00Z', FinishedUtc: '2026-12-07T10:00:05Z', Outcome: 'Completed', Files: 120, Tracks: 300, Candidates: 2, CandidateTracks: 2 };

function candidates(items, changes) {
    return Object.assign({ Items: items, TotalRecordCount: items.length, StartIndex: 0, DismissedCount: 0, ScanRunning: false, LastScan: LAST_SCAN }, changes || {});
}

// A page of `total` candidates, as the server pages them.
function pagedCandidates(total) {
    return (entry) => {
        const start = Number(entry.query.startIndex || 0);
        const limit = Number(entry.query.limit || 100);
        const items = [];
        for (let i = start; i < Math.min(total, start + limit); i++) {
            items.push(candidate(i + 1));
        }

        return candidates(items, { TotalRecordCount: total, StartIndex: start });
    };
}

function task(changes) {
    return Object.assign({ Id: TASK_ID, Key: 'TrackNamesFindCandidates', Name: 'Track Names: Find unnamed commentary tracks', State: 'Idle', CurrentProgressPercentage: null }, changes || {});
}

// A history entry as GET …/History answers it.
function entry(n, changes) {
    return Object.assign({
        Id: 'e' + String(n).padStart(31, '0'), ChangedUtc: '2026-12-07T11:00:00Z', ChangedBy: ADMIN, Source: 'manual', Kind: 'rename', Where: 'jellyfin',
        ItemId: 'c' + String(n).padStart(31, '0'), ItemName: 'Gladiator', VersionName: 'Gladiator', Path: 'C:\\media\\Gladiator.mkv', AudioPosition: 2,
        OldName: 'ENG - DOLBY', NewName: 'Commentary with Ridley Scott', NameKind: 'commentary', Detail: null, UndoOf: null, UndoneBy: null, Undoable: true
    }, changes || {});
}

// A file job as GET …/Jobs answers it: by default one that needs attention, its backup kept.
function job(n, changes) {
    return Object.assign({
        Id: 'b' + String(n).padStart(31, '0'), Kind: 'write', ItemId: 'c' + String(n).padStart(31, '0'), ItemName: 'Gladiator ' + n, Path: 'C:\\media\\Gladiator ' + n + '.mkv',
        State: 'NeedsAttention', Finished: true, Written: false, Outcome: 'RestoreFailed', BackupKept: true,
        Message: 'The write didn\'t check out (mkvpropedit failed), and the file couldn\'t be put back (the file couldn\'t be written).'
    }, changes || {});
}

function history(items, changes) {
    return Object.assign({ Items: items, TotalRecordCount: items.length, StartIndex: 0 }, changes || {});
}

// A fresh page with the module mounted into the dashboard page's skeleton. With options.flush false, nothing has resolved
// yet when it returns: what mount did synchronously is what the first open shows. The server answers the Candidates,
// History, Dismissed, Users and ScheduledTasks routes with options.candidates, .history, .dismissed, .users and .tasks
// (bodies or functions of the request), and options.hook puts a web client script with openRenameDialog in the page.
async function start(options) {
    options = options || {};
    const page = createPage();
    globalThis.window = page.context;
    globalThis.document = page.document;
    globalThis.fetch = page.context.fetch;
    globalThis.Event = page.context.Event;
    if (options.tv) {
        page.document.documentElement.classList.add('layout-tv');
    }

    page.installApiClient({ userId: 'admin-1', admin: true });
    page.respond('GET', CANDIDATES, options.candidates || candidates([candidate(1), candidate(2)]), options.candidatesStatus);
    page.respond('GET', DISMISSED, options.dismissed || { Items: [], TotalRecordCount: 0, StartIndex: 0 }, options.dismissedStatus);
    page.respond('GET', HISTORY, options.history || history([entry(1)]), options.historyStatus);
    page.respond('GET', JOBS, options.jobs || [], options.jobsStatus);
    page.respond('GET', USERS, options.users || [{ Id: ADMIN, Name: 'Ryan' }, { Id: OTHER_ADMIN, Name: 'Sam' }], options.usersStatus);
    page.respond('GET', TASKS, options.tasks || [{ Id: 'other', Key: 'RefreshLibrary', State: 'Idle' }, task()], options.tasksStatus);
    if (options.hook) {
        page.context.__jfkit = { jftn: { openRenameDialog: options.hook } };
    }
    if (options.failure) {
        page.respond('GET', SETTINGS, options.failure.body, options.failure.status);
    } else {
        page.respond('GET', SETTINGS, options.settings || settings());
    }

    // A save answers with the settings as the server would save them: the body applied, the key only as whether one is set.
    page.saved = options.settings || settings();
    page.respond('POST', SETTINGS, options.post || ((entry) => {
        const next = Object.assign({}, page.saved, entry.body);
        next.AnthropicApiKeySet = entry.body.ClearAnthropicApiKey ? false : (entry.body.AnthropicApiKey ? true : page.saved.AnthropicApiKeySet);
        delete next.AnthropicApiKey;
        delete next.ClearAnthropicApiKey;
        page.saved = next;
        return next;
    }), options.postStatus);

    const module = await import(pathToFileURL(file).href + '?page=' + (++imports));
    const view = page.element('div', { id: 'TrackNamesConfigPage', 'data-role': 'page' });
    const note = page.element('p', { id: 'TrackNamesScriptNote' }, ['Loading the page…']);
    const root = page.element('div', { id: 'TrackNamesRoot' });
    view.append(note, root);
    page.document.body.append(view);
    module.mount(view, options.params || {});
    if (options.flush !== false) {
        await page.flush();
    }

    return { page, view, root, note, module };
}

const byId = (page, id) => page.document.getElementById(id);
const textOf = (page, id) => byId(page, id).textContent;
const tabs = (root) => root.querySelectorAll('[role="tab"]');
const selected = (root) => tabs(root).filter((t) => t.getAttribute('aria-selected') === 'true').map((t) => t.textContent);
const visiblePanels = (root) => root.querySelectorAll('[role="tabpanel"]').filter((p) => !p.hasAttribute('hidden')).map((p) => p.id);
const posts = (page) => page.fetchLog.filter((e) => e.method === 'POST');
const off = (button) => button.getAttribute('aria-disabled') === 'true';
const dialog = (page) => page.document.querySelector('[role="dialog"]');
const button = (scope, text) => scope.querySelectorAll('button').filter((b) => b.textContent === text)[0];

function type(page, id, value) {
    const field = byId(page, id);
    field.value = value;
    page.dispatch(field, 'input');
}

test('the first open renders the four tabs, Candidates first, and asks for the settings, the candidates and the task at once, with no viewshow', { skip }, async () => {
    const { page, root, note } = await start({ flush: false });

    assert.deepEqual(tabs(root).map((t) => t.textContent), ['Candidates', 'Review', 'History', 'Settings']);
    assert.deepEqual(selected(root), ['Candidates']);
    assert.deepEqual(visiblePanels(root), ['TrackNamesPanelCandidates']);
    assert.equal(note.parentNode, null);
    assert.deepEqual(page.fetchLog.map((e) => e.method + ' ' + e.path), ['GET ' + SETTINGS, 'GET ' + CANDIDATES, 'GET ' + TASKS]);
    assert.deepEqual(page.fetchLog[1].query, { startIndex: '0', limit: '50' });
    assert.equal(page.fetchLog[0].userId, 'admin-1');
    assert.match(page.fetchLog[0].headers.Authorization, /Token="test-token"/);

    await page.flush();
    assert.equal(byId(page, 'TrackNamesSettingsForm').hasAttribute('hidden'), false);
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('Review says what it will hold and that it comes later; it loads nothing, and History loads when first shown and again each time it is shown', { skip }, async () => {
    const { page, root } = await start();

    assert.ok(textOf(page, 'TrackNamesReviewText').length > 20);
    assert.equal(textOf(page, 'TrackNamesReviewLater'), 'Coming with the AI research, in a later version.');
    // A panel with no control takes the focus itself, so the D-pad's Down from the tabs lands in it.
    assert.equal(byId(page, 'TrackNamesPanelReview').getAttribute('tabindex'), '0');
    for (const name of ['Candidates', 'History', 'Settings']) {
        assert.equal(byId(page, 'TrackNamesPanel' + name).getAttribute('tabindex'), null, name);
    }

    assert.equal(root.querySelectorAll('.focuscontainer-down').length, 1);
    assert.equal(page.fetchLog.filter((e) => e.path === HISTORY).length, 0);
    tabs(root)[1].click();
    await page.flush();
    assert.equal(page.fetchLog.filter((e) => e.path === HISTORY).length, 0);
    tabs(root)[2].click();
    await page.flush();
    assert.equal(page.fetchLog.filter((e) => e.path === HISTORY).length, 1);
    tabs(root)[0].click();
    tabs(root)[2].click();
    await page.flush();
    assert.equal(page.fetchLog.filter((e) => e.path === HISTORY).length, 2, 'a second show reads the history again');
});

test('the tab a URL names opens first; an unknown one opens Candidates; the page never writes the URL', { skip }, async () => {
    const settingsTab = await start({ params: { name: 'TrackNames', tab: 'settings' } });
    assert.deepEqual(selected(settingsTab.root), ['Settings']);
    assert.deepEqual(visiblePanels(settingsTab.root), ['TrackNamesPanelSettings']);

    const history = await start({ params: { tab: 'History' } });
    assert.deepEqual(selected(history.root), ['History']);

    const unknown = await start({ params: { tab: 'renames' } });
    assert.deepEqual(selected(unknown.root), ['Candidates']);
    assert.equal(settingsTab.page.context.history.length, 1);
});

test('the tabs follow the WAI-ARIA keys on a keyboard, and stay reachable on the TV layout', { skip }, async () => {
    const { page, root } = await start();
    const [candidates, review, , settingsButton] = tabs(root);
    assert.deepEqual(tabs(root).map((t) => t.getAttribute('tabindex')), ['0', '-1', '-1', '-1']);

    page.key(candidates, 'ArrowRight');
    assert.deepEqual(selected(root), ['Review']);
    assert.equal(page.document.activeElement, review);
    page.key(review, 'End');
    assert.deepEqual(selected(root), ['Settings']);
    page.key(settingsButton, 'ArrowRight');
    assert.deepEqual(selected(root), ['Candidates']);
    page.key(candidates, 'ArrowLeft');
    assert.deepEqual(selected(root), ['Settings']);
    page.key(settingsButton, 'Home');
    assert.deepEqual(selected(root), ['Candidates']);
    page.dispatch(settingsButton, 'click');
    assert.deepEqual(visiblePanels(root), ['TrackNamesPanelSettings']);

    const tv = await start({ tv: true });
    const tvTabs = tabs(tv.root);
    assert.deepEqual(tvTabs.map((t) => t.getAttribute('tabindex')), ['0', '0', '0', '0']);
    tv.page.key(tvTabs[0], 'ArrowRight');
    assert.deepEqual(selected(tv.root), ['Candidates'], 'the D-pad moves the focus, not the tab');
});

test('the Settings tab shows the saved settings: switches, selects that keep a newer value, a word a line, and of the key only whether one is set', { skip }, async () => {
    const { page } = await start({
        params: { tab: 'settings' },
        settings: settings({ EnableContextMenu: false, CandidateScanSchedule: 'Hourly', GenericNameWords: ['ENG', 'DD+'], MkvToolNixFolder: 'C:\\Tools', AnthropicApiKeySet: true, AutoApplyTarget: 'File', ReportWebAnchorProblems: false })
    });

    const menu = byId(page, 'TrackNamesSettingsContextMenu');
    assert.equal(menu.getAttribute('role'), 'switch');
    assert.deepEqual([menu.getAttribute('aria-checked'), menu.textContent], ['false', 'Off']);
    assert.equal(page.document.querySelector('label[for="TrackNamesSettingsContextMenu"]').textContent, 'Rename audio tracks in the item menu');
    assert.equal(byId(page, 'TrackNamesSettingsCommentaryFlag').getAttribute('aria-checked'), 'true');
    assert.equal(byId(page, 'TrackNamesSettingsNamePattern').value, 'Commentary with {people}');
    assert.equal(byId(page, 'TrackNamesSettingsWords').value, 'ENG\nDD+');
    assert.equal(byId(page, 'TrackNamesSettingsWords').getAttribute('aria-describedby'), 'TrackNamesSettingsWordsHint');
    const schedule = byId(page, 'TrackNamesSettingsSchedule');
    assert.equal(schedule.value, 'Hourly');
    assert.deepEqual(schedule.querySelectorAll('option').map((o) => o.textContent), ['Weekly', 'Daily', 'Only when run by hand', 'Hourly (set by a newer version)']);
    assert.equal(byId(page, 'TrackNamesSettingsMkvToolNix').value, 'C:\\Tools');
    assert.equal(byId(page, 'TrackNamesSettingsModel').value, 'claude-opus-5-5');
    assert.equal(byId(page, 'TrackNamesSettingsSearches').value, '8');
    assert.equal(byId(page, 'TrackNamesSettingsCap').value, '10');
    assert.equal(byId(page, 'TrackNamesSettingsConfidence').value, '0.85');
    assert.equal(byId(page, 'TrackNamesSettingsAutoTarget').value, 'File');
    assert.deepEqual([byId(page, 'TrackNamesSettingsWebUi').getAttribute('aria-checked'), byId(page, 'TrackNamesSettingsAnchorReports').getAttribute('aria-checked')], ['true', 'false']);
    assert.equal(page.document.querySelector('label[for="TrackNamesSettingsWebUi"]').textContent, 'Add Track Names to the web client');
    assert.equal(textOf(page, 'TrackNamesSettingsAiLater'), 'The AI research comes in a later version: nothing in this version uses these settings yet.');

    // The key: a password field, always empty; the status says one is set; Remove the key is offered.
    const key = byId(page, 'TrackNamesSettingsKey');
    assert.equal(key.getAttribute('type'), 'password');
    assert.equal(key.getAttribute('autocomplete'), 'new-password');
    assert.equal(key.value, '');
    assert.equal(textOf(page, 'TrackNamesSettingsKeyStatus'), 'A key is set. Paste a new one above to replace it.');
    assert.equal(byId(page, 'TrackNamesSettingsKeyRemove').classList.contains('hide'), false);
    assert.equal(off(byId(page, 'TrackNamesSettingsDiscard')), true, 'nothing to discard');

    const none = await start({ params: { tab: 'settings' } });
    assert.equal(textOf(none.page, 'TrackNamesSettingsKeyStatus'), 'No key is set: the AI research is off until you add one.');
    assert.equal(byId(none.page, 'TrackNamesSettingsKeyRemove').classList.contains('hide'), true);
});

test('a save sends every field, the numbers as numbers and the key only when one was typed; the key field is emptied', { skip }, async () => {
    const { page } = await start({ params: { tab: 'settings' } });

    byId(page, 'TrackNamesSettingsAutoApply').click();
    type(page, 'TrackNamesSettingsWords', 'ENG\n\n  DOLBY \nDD+');
    type(page, 'TrackNamesSettingsSearches', '12');
    type(page, 'TrackNamesSettingsCap', '25.50');
    assert.equal(off(byId(page, 'TrackNamesSettingsDiscard')), false);
    byId(page, 'TrackNamesSettingsSave').click();
    await page.flush();

    const first = posts(page)[0];
    assert.deepEqual(first.body, {
        EnableContextMenu: true, NamePattern: 'Commentary with {people}', GenericNameWords: ['ENG', 'DOLBY', 'DD+'], CandidateScanSchedule: 'Weekly',
        SetCommentaryFlag: true, MkvToolNixFolder: '', Model: 'claude-opus-5-5', MaxSearchesPerItem: 12,
        MonthlyCapUsd: 25.5, AutoApply: true, AutoApplyTarget: 'Jellyfin', AutoApplyMinConfidence: 0.85, EnableWebUi: true, ReportWebAnchorProblems: true
    });
    assert.equal(textOf(page, 'TrackNamesSettingsMessage'), 'Saved.');
    assert.equal(off(byId(page, 'TrackNamesSettingsDiscard')), true);

    // A typed key goes once, with that save, and the field is empty again; the status says one is set.
    type(page, 'TrackNamesSettingsKey', '  ' + KEY + ' ');
    byId(page, 'TrackNamesSettingsSave').click();
    await page.flush();
    assert.equal(posts(page)[1].body.AnthropicApiKey, KEY);
    assert.equal(byId(page, 'TrackNamesSettingsKey').value, '');
    assert.equal(textOf(page, 'TrackNamesSettingsMessage'), 'Saved. The new API key is set.');
    assert.equal(textOf(page, 'TrackNamesSettingsKeyStatus'), 'A key is set. Paste a new one above to replace it.');
    assert.ok(!page.document.body.textContent.includes(KEY));

    byId(page, 'TrackNamesSettingsSave').click();
    await page.flush();
    assert.equal(Object.prototype.hasOwnProperty.call(posts(page)[2].body, 'AnthropicApiKey'), false);
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('a number out of range never leaves the page; a value the server refuses says the server\'s sentence and keeps the form', { skip }, async () => {
    const { page } = await start({ params: { tab: 'settings' } });
    for (const [id, value, words] of [
        ['TrackNamesSettingsSearches', '0', 'Web searches per movie must be a whole number from 1 to 20.'],
        ['TrackNamesSettingsSearches', '2.5', 'Web searches per movie must be a whole number from 1 to 20.'],
        ['TrackNamesSettingsCap', '1000.5', 'The monthly spending cap must be an amount from 0 to 1000, in dollars and cents.'],
        ['TrackNamesSettingsConfidence', '1.2', 'The lowest confidence must be a number from 0.5 to 1, such as 0.85.'],
        ['TrackNamesSettingsConfidence', '0.4', 'The lowest confidence must be a number from 0.5 to 1, such as 0.85.']
    ]) {
        const before = byId(page, id).value;
        type(page, id, value);
        byId(page, 'TrackNamesSettingsSave').click();
        await page.flush();
        assert.equal(textOf(page, 'TrackNamesSettingsMessage'), words);
        assert.equal(page.document.activeElement, byId(page, id));
        type(page, id, before);
    }

    assert.equal(posts(page).length, 0);

    const refused = await start({
        params: { tab: 'settings' },
        post: { type: 'about:blank', title: 'Bad Request', status: 400, detail: 'Model must be a model id such as claude-opus-5-5.' },
        postStatus: 400
    });
    type(refused.page, 'TrackNamesSettingsModel', 'claude opus');
    byId(refused.page, 'TrackNamesSettingsSave').click();
    await refused.page.flush();
    assert.equal(textOf(refused.page, 'TrackNamesSettingsMessage'), 'Model must be a model id such as claude-opus-5-5.');
    assert.equal(byId(refused.page, 'TrackNamesSettingsModel').value, 'claude opus');
    assert.equal(off(byId(refused.page, 'TrackNamesSettingsSave')), false);
});

test('Remove the key asks first: Cancel sends nothing; Remove sends only ClearAnthropicApiKey and keeps what was typed', { skip }, async () => {
    const { page } = await start({ params: { tab: 'settings' }, settings: settings({ AnthropicApiKeySet: true }) });
    type(page, 'TrackNamesSettingsModel', 'claude-typed');

    byId(page, 'TrackNamesSettingsKeyRemove').click();
    await page.flush();
    assert.equal(dialog(page).querySelector('h3').textContent, 'Remove the API key?');
    button(dialog(page), 'Cancel').click();
    await page.flush();
    assert.equal(posts(page).length, 0);

    byId(page, 'TrackNamesSettingsKeyRemove').click();
    await page.flush();
    button(dialog(page), 'Remove the key').click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.body), [{ ClearAnthropicApiKey: true }]);
    assert.equal(textOf(page, 'TrackNamesSettingsMessage'), 'The API key is removed.');
    assert.equal(textOf(page, 'TrackNamesSettingsKeyStatus'), 'No key is set: the AI research is off until you add one.');
    assert.equal(byId(page, 'TrackNamesSettingsKeyRemove').classList.contains('hide'), true);
    assert.equal(byId(page, 'TrackNamesSettingsModel').value, 'claude-typed', 'the typed model is kept, not saved');
    assert.equal(off(byId(page, 'TrackNamesSettingsDiscard')), false);
});

test('server values are written as text', { skip }, async () => {
    const hostile = '<img src=x onerror=alert(1)>';
    const { page } = await start({ params: { tab: 'settings' }, settings: settings({ NamePattern: hostile, CandidateScanSchedule: hostile, Model: hostile }) });

    assert.equal(byId(page, 'TrackNamesSettingsNamePattern').value, hostile);
    assert.ok(byId(page, 'TrackNamesSettingsSchedule').querySelectorAll('option').some((o) => o.textContent === hostile + ' (set by a newer version)'));
    assert.equal(page.document.querySelectorAll('img').length, 0);
});

test('a failed load says what the server said, with Retry, and shows no form', { skip }, async () => {
    const { page } = await start({
        params: { tab: 'settings' },
        failure: { body: { type: 'about:blank', title: 'Service Unavailable', status: 503, detail: 'Track Names isn\'t loaded.' }, status: 503 }
    });

    assert.match(textOf(page, 'TrackNamesSettingsMessage'), /^Track Names isn't loaded\./);
    assert.equal(byId(page, 'TrackNamesSettingsForm').hasAttribute('hidden'), true);
    page.respond('GET', SETTINGS, settings());
    button(byId(page, 'TrackNamesSettingsMessage'), 'Retry').click();
    await page.flush();
    assert.equal(byId(page, 'TrackNamesSettingsForm').hasAttribute('hidden'), false);
    assert.equal(textOf(page, 'TrackNamesSettingsMessage'), '');
});

test('a view jellyfin-web kept loads the settings again when shown, unless the form has changes, and the lists loaded; a second mount adds nothing', { skip }, async () => {
    const { page, view, module, root } = await start();
    const count = (path) => page.fetchLog.filter((e) => e.path === path).length;
    assert.deepEqual([count(SETTINGS), count(CANDIDATES), count(HISTORY)], [1, 1, 0]);

    page.dispatch(view, 'viewshow', { detail: { isRestored: false } });
    await page.flush();
    assert.deepEqual([count(SETTINGS), count(CANDIDATES), count(HISTORY)], [1, 1, 0], 'the first show is mount\'s own');

    page.dispatch(view, 'viewshow', { detail: { isRestored: true } });
    await page.flush();
    assert.deepEqual([count(SETTINGS), count(CANDIDATES), count(HISTORY)], [2, 2, 0], 'History was never shown');

    type(page, 'TrackNamesSettingsNamePattern', 'Commentary: {people}');
    page.dispatch(view, 'viewshow', { detail: { isRestored: true } });
    await page.flush();
    assert.equal(count(SETTINGS), 2, 'a changed form is kept');

    module.mount(view, {});
    assert.equal(tabs(root).length, 4);
});

// ------------------------------------------------------------------------------------------------------- Candidates

const candidateRows = (page) => byId(page, 'TrackNamesCandidatesTable').querySelectorAll('tbody tr');
const rowOf = (page, id) => byId(page, 'TrackNamesCandidatesTable').querySelector('tr[data-id="' + id + '"]');
const toasts = (page) => page.document.querySelectorAll('.jftn-toast').map((t) => t.querySelector('span').textContent);
const hidden = (node) => node.classList.contains('hide') || node.hasAttribute('hidden');
const notices = (page, id) => byId(page, id).querySelectorAll('.jftn-notice').map((n) => n.querySelector('.jftn-notice-text').textContent);
const fetched = (page, method, path) => page.fetchLog.filter((e) => e.method === method && (path instanceof RegExp ? path.test(e.path) : e.path === path));

test('a candidate row: the title and year, an episode\'s series and number, a version\'s file, each track with what it shows, its facts and why, in the page\'s words', { skip }, async () => {
    const episode = candidate(2, {
        Type: 'Episode', Name: 'Pilot', SeriesName: 'The Show', SeasonNumber: 1, EpisodeNumber: 2, Year: 2001, Score: 5,
        Tracks: [
            { AudioPosition: 2, StreamIndex: 3, Title: null, Codec: 'eac3', Channels: 2, Language: 'eng', BitRate: null, Score: 5, Kind: 'commentary', Reasons: [{ Code: 'EmptyName', Text: 'It has no name.' }, { Code: 'CommentFlag', Text: 'The file flags it a commentary.' }, { Code: 'NewerReason', Text: 'A reason from a newer server about "Title".' }] },
            { AudioPosition: 4, StreamIndex: 5, Title: 'Commentary', Codec: 'ac3', Channels: 1, Language: 'und', BitRate: 96000, Score: 2, Kind: null, Reasons: [{ Code: 'KindOnlyName', Text: 'x' }] }
        ]
    });
    const version = candidate(3, { PrimaryItemId: 'p0000000000000000000000000000003', Path: 'C:\\media\\Alien\\Alien - Director\'s Cut.mkv', Name: 'Alien', Year: 1979 });
    // A library without metadata keeps the folder's "Title (Year)" as the name: the year once.
    const folderName = candidate(4, { Name: 'Gladiator Test (2000)', Year: 2000 });
    const { page } = await start({ candidates: candidates([candidate(1), episode, version, folderName]) });

    assert.equal(candidateRows(page).length, 4);
    assert.equal(rowOf(page, folderName.Id).querySelector('.jftn-page-title').textContent, 'Gladiator Test (2000)');
    assert.equal(rowOf(page, folderName.Id).querySelector('.jftn-page-dismiss').getAttribute('aria-label'), '⁨Gladiator Test (2000)⁩ is not a commentary');
    const first = rowOf(page, candidate(1).Id);
    assert.equal(first.querySelector('.jftn-page-title').textContent, 'Movie 1 (2001)');
    assert.equal(first.querySelector('.jftn-page-title bdi').textContent, 'Movie 1');
    assert.equal(first.querySelector('.jftn-page-track-head').textContent, 'Track 2: ENG - DOLBY · English · AC3 · 2.0 · 192 kb/s · Score 3');
    assert.equal(first.querySelector('.jftn-page-track-name').tagName, 'BDI');
    assert.deepEqual(first.querySelectorAll('.jftn-page-reasons li').map((li) => li.textContent), [
        'Its name has only language, codec or channel words.', 'Fewer channels than the first track.', 'The same language as the first track.'
    ]);
    assert.equal(first.querySelector('.jftn-page-score').textContent, '3');
    // A movie that is one file: no file line.
    assert.equal(first.querySelectorAll('.jftn-page-title-cell .jftn-page-hint').length, 0);

    const second = rowOf(page, episode.Id);
    assert.equal(second.querySelector('.jftn-page-series').textContent, 'The Show S1:E2');
    assert.equal(second.querySelector('.jftn-page-title').textContent, 'Pilot');
    const [unnamed, kindOnly] = second.querySelectorAll('.jftn-page-track');
    assert.equal(unnamed.querySelector('.jftn-page-track-head').textContent, 'Track 2: no name · English · EAC3 · 2.0 · Score 5');
    assert.deepEqual(unnamed.querySelectorAll('.jftn-page-reasons li').map((li) => li.textContent), [
        'It has no name.', 'The file marks it as a commentary.', '\u2068A reason from a newer server about "Title".\u2069', 'Looks like a commentary.'
    ]);
    assert.equal(kindOnly.querySelector('.jftn-page-track-head').textContent, 'Track 4: Commentary · AC3 · 1.0 · 96 kb/s · Score 2');
    assert.equal(kindOnly.querySelector('.jftn-page-reasons li').textContent, 'Its name says what it is, but not who is on it.');

    // One version of several: its file.
    assert.equal(rowOf(page, version.Id).querySelector('.jftn-page-title-cell .jftn-page-hint').textContent, 'File: Alien - Director\'s Cut.mkv');
    assert.match(textOf(page, 'TrackNamesCandidatesScan'), /^Last check: .+\. 120 files read, 2 with tracks to name\.$/);
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('every value from the server is text; names are isolated in labels and questions', { skip }, async () => {
    const hostile = '<img src=x onerror=alert(1)>';
    const rtl = '\u05e9\u05dc\u05d5\u05dd';
    const { page } = await start({
        candidates: candidates([candidate(1, { Name: rtl, Year: null, Tracks: [Object.assign({}, candidate(1).Tracks[0], { Title: hostile, Reasons: [{ Code: hostile, Text: hostile }] })] })]),
        hook: () => Promise.resolve(true)
    });

    assert.equal(page.document.querySelectorAll('img').length, 0);
    const row = candidateRows(page)[0];
    assert.equal(row.querySelector('.jftn-page-track-name').textContent, hostile);
    assert.equal(row.querySelector('.jftn-page-reasons li').textContent, '\u2068' + hostile + '\u2069');
    assert.equal(row.querySelector('.jftn-page-rename').getAttribute('aria-label'), 'Rename the audio tracks of \u2068' + rtl + '\u2069…');
    assert.equal(row.querySelector('input[type="checkbox"]').getAttribute('aria-label'), 'Select \u2068' + rtl + '\u2069');
});

test('paging: 50 a page, Previous and Next, the count, and a selection that never crosses a page', { skip }, async () => {
    const { page } = await start({ candidates: pagedCandidates(120) });

    assert.equal(candidateRows(page).length, 50);
    assert.equal(textOf(page, 'TrackNamesCandidatesCount'), '1–50 of 120');
    assert.equal(off(byId(page, 'TrackNamesCandidatesPrevious')), true);
    assert.equal(off(byId(page, 'TrackNamesCandidatesNext')), false);

    byId(page, 'TrackNamesCandidatesSelectAll').checked = true;
    page.dispatch(byId(page, 'TrackNamesCandidatesSelectAll'), 'change');
    assert.equal(textOf(page, 'TrackNamesCandidatesDismissSelected'), 'Not a commentary (50)');

    byId(page, 'TrackNamesCandidatesNext').click();
    await page.flush();
    assert.deepEqual(fetched(page, 'GET', CANDIDATES).map((e) => e.query.startIndex), ['0', '50']);
    assert.equal(textOf(page, 'TrackNamesCandidatesCount'), '51–100 of 120');
    assert.equal(textOf(page, 'TrackNamesCandidatesDismissSelected'), 'Not a commentary');
    assert.equal(off(byId(page, 'TrackNamesCandidatesDismissSelected')), true);
    assert.equal(byId(page, 'TrackNamesCandidatesSelectAll').checked, false);

    byId(page, 'TrackNamesCandidatesNext').click();
    await page.flush();
    assert.equal(textOf(page, 'TrackNamesCandidatesCount'), '101–120 of 120');
    assert.equal(off(byId(page, 'TrackNamesCandidatesNext')), true);
    byId(page, 'TrackNamesCandidatesPrevious').click();
    await page.flush();
    assert.equal(fetched(page, 'GET', CANDIDATES).at(-1).query.startIndex, '50');

    // A short list has no pager.
    const short = await start();
    assert.equal(hidden(short.page.document.getElementById('TrackNamesCandidatesPrevious').parentNode), true);
});

test('select rows, or all on the page, then Not a commentary asks first: Cancel sends nothing, the answer sends the ids and reads the list again', { skip }, async () => {
    const { page } = await start({ candidates: candidates([candidate(1), candidate(2), candidate(3)], { DismissedCount: 4 }) });
    page.respond('POST', CANDIDATES + '/Dismiss', (e) => ({ Items: e.body.ItemIds.slice(0, 1).map((id) => ({ Id: id })), NotFound: e.body.ItemIds.slice(1) }));
    const boxes = () => candidateRows(page).map((r) => r.querySelector('input[type="checkbox"]'));
    const all = byId(page, 'TrackNamesCandidatesSelectAll');
    assert.equal(textOf(page, 'TrackNamesCandidatesShowDismissed'), 'Dismissed (4)');
    assert.equal(off(byId(page, 'TrackNamesCandidatesDismissSelected')), true);

    boxes()[0].checked = true;
    page.dispatch(boxes()[0], 'change');
    assert.equal(all.checked, false);
    assert.equal(all.indeterminate, true);
    // A TV remote's OK is Enter.
    page.key(boxes()[2], 'Enter');
    assert.equal(boxes()[2].checked, true);
    assert.equal(textOf(page, 'TrackNamesCandidatesDismissSelected'), 'Not a commentary (2)');

    byId(page, 'TrackNamesCandidatesDismissSelected').click();
    await page.flush();
    assert.equal(dialog(page).querySelector('h3').textContent, 'Mark 2 items "Not a commentary"?');
    button(dialog(page), 'Cancel').click();
    await page.flush();
    assert.equal(posts(page).length, 0);

    all.checked = true;
    page.dispatch(all, 'change');
    assert.equal(boxes().every((b) => b.checked), true);
    byId(page, 'TrackNamesCandidatesDismissSelected').click();
    await page.flush();
    assert.equal(dialog(page).querySelector('h3').textContent, 'Mark 3 items "Not a commentary"?');
    button(dialog(page), 'Not a commentary').click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => [e.path, e.body]), [[CANDIDATES + '/Dismiss', { ItemIds: [candidate(1).Id, candidate(2).Id, candidate(3).Id] }]]);
    assert.deepEqual(toasts(page), ['1 item marked "Not a commentary". 2 items no longer on the list.']);
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 2);
    assert.equal(textOf(page, 'TrackNamesCandidatesDismissSelected'), 'Not a commentary');
});

test('Not a commentary on a row dismisses it at once, with Undo in its toast; one no longer on the list says so', { skip }, async () => {
    const { page } = await start();
    page.respond('POST', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, (e) => ({ Id: e.path.split('/')[3], AlreadyDismissed: false }));
    page.respond('DELETE', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, null, 204);

    rowOf(page, candidate(1).Id).querySelector('.jftn-page-dismiss').click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.path), [CANDIDATES + '/' + candidate(1).Id + '/Dismiss']);
    assert.deepEqual(toasts(page), ['\u2068Movie 1 (2001)\u2069 is marked "Not a commentary".']);
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 2);

    button(page.document.querySelector('.jftn-toast'), 'Undo').click();
    await page.flush();
    assert.deepEqual(fetched(page, 'DELETE', /Dismiss$/).map((e) => e.path), [CANDIDATES + '/' + candidate(1).Id + '/Dismiss']);
    assert.ok(toasts(page).includes('\u2068Movie 1 (2001)\u2069 can be listed again.'));
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 3);

    page.respond('POST', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, { type: 'about:blank', title: 'Not Found', status: 404, detail: 'That item isn\'t on the list.' }, 404);
    rowOf(page, candidate(2).Id).querySelector('.jftn-page-dismiss').click();
    await page.flush();
    assert.ok(toasts(page).includes('That item is no longer on the list.'));
});

test('Rename… opens the web client\'s rename dialog for the row\'s item, and the list is read again when it closes', { skip }, async () => {
    const calls = [];
    const { page } = await start({ hook: (id, opts) => {
        calls.push({ id, opts });
        return Promise.resolve(true);
    } });

    const rename = rowOf(page, candidate(2).Id).querySelector('.jftn-page-rename');
    assert.equal(rename.textContent, 'Rename…');
    assert.equal(page.document.querySelectorAll('a.jftn-page-open').length, 0);
    assert.deepEqual(notices(page, 'TrackNamesCandidatesMessage'), []);
    rename.click();
    await page.flush();
    assert.equal(calls.length, 1);
    assert.equal(calls[0].id, candidate(2).Id);
    assert.equal(calls[0].opts.trigger, rename);
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 1);

    calls[0].opts.onClose();
    await page.flush();
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 2);
});

test('without the web client\'s script, each row opens the item instead and the page says why: the setting off, or a reload', { skip }, async () => {
    const { page, root } = await start({ settings: settings({ EnableWebUi: false }) });

    const open = rowOf(page, candidate(1).Id).querySelector('a.jftn-page-open');
    assert.equal(open.textContent, 'Open');
    assert.equal(open.getAttribute('href'), '#/details?id=' + candidate(1).Id + '&serverId=server-1');
    assert.equal(page.document.querySelectorAll('.jftn-page-rename').length, 0);
    assert.deepEqual(notices(page, 'TrackNamesCandidatesMessage'), ['Renaming from this page needs Track Names in the web client, which is turned off: turn on "Add Track Names to the web client" in Settings and reload the page. Until then, Open shows the item.']);
    button(byId(page, 'TrackNamesCandidatesMessage'), 'Open Settings').click();
    assert.deepEqual(selected(root), ['Settings']);

    // A version opens its primary item's page.
    const missing = await start({ candidates: candidates([candidate(1, { PrimaryItemId: 'p0000000000000000000000000000001' })]) });
    assert.equal(missing.page.document.querySelector('a.jftn-page-open').getAttribute('href'), '#/details?id=p0000000000000000000000000000001&serverId=server-1');
    assert.deepEqual(notices(missing.page, 'TrackNamesCandidatesMessage'), ['Renaming from this page needs Track Names\'s script in the web client, which this page doesn\'t have yet: reload the page. Until then, Open shows the item.']);
});

test('Run the check now starts Jellyfin\'s task, shows its progress every 2 s, and reads the list again when it ends', { skip }, async () => {
    const { page } = await start();
    const run = byId(page, 'TrackNamesCandidatesRun');
    assert.equal(off(run), false);
    page.respond('POST', TASKS + '/Running/' + TASK_ID, null, 204);
    page.respond('GET', TASKS + '/' + TASK_ID, task({ State: 'Running', CurrentProgressPercentage: 45.6 }));

    run.click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.path), [TASKS + '/Running/' + TASK_ID]);
    assert.equal(textOf(page, 'TrackNamesCandidatesScan'), 'Checking the library…');
    assert.equal(off(run), true);
    run.click();
    await page.flush();
    assert.equal(posts(page).length, 1, 'no second start while it runs');

    await page.advance(2000);
    assert.equal(textOf(page, 'TrackNamesCandidatesScan'), 'Checking the library… 45%');
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 1);

    page.respond('GET', TASKS + '/' + TASK_ID, task({ State: 'Idle' }));
    page.respond('GET', CANDIDATES, candidates([candidate(1), candidate(2), candidate(3)], { LastScan: Object.assign({}, LAST_SCAN, { Candidates: 3 }) }));
    await page.advance(2000);
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 2);
    assert.equal(candidateRows(page).length, 3);
    assert.match(textOf(page, 'TrackNamesCandidatesScan'), /120 files read, 3 with tracks to name\.$/);
    assert.equal(off(run), false);
    await page.advance(10000);
    assert.equal(fetched(page, 'GET', TASKS + '/' + TASK_ID).length, 2, 'no more polling');
});

test('a check already running when the page opens is followed; without its task the button is off and says why', { skip }, async () => {
    const { page } = await start({ candidates: candidates([], { ScanRunning: true }), tasks: [task({ State: 'Running', CurrentProgressPercentage: 10 })] });
    assert.equal(textOf(page, 'TrackNamesCandidatesScan'), 'Checking the library… 10%');
    assert.deepEqual(notices(page, 'TrackNamesCandidatesMessage'), ['The check is running; the list fills in when it ends.']);
    page.respond('GET', TASKS + '/' + TASK_ID, task({ State: 'Idle' }));
    await page.advance(2000);
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 2);

    const none = await start({ tasks: [{ Id: 'other', Key: 'RefreshLibrary', State: 'Idle' }] });
    assert.equal(off(byId(none.page, 'TrackNamesCandidatesRun')), true);
    assert.deepEqual(notices(none.page, 'TrackNamesCandidatesScanBanners'), ['Jellyfin\'s scheduled task "Track Names: Find unnamed commentary tracks" can\'t be found, so the check can\'t be run from here.']);

    const refused = await start();
    refused.page.respond('POST', TASKS + '/Running/' + TASK_ID, { type: 'about:blank', title: 'Forbidden', status: 403, detail: 'Not allowed.' }, 403);
    byId(refused.page, 'TrackNamesCandidatesRun').click();
    await refused.page.flush();
    assert.deepEqual(notices(refused.page, 'TrackNamesCandidatesScanBanners'), ['The check couldn\'t be started. \u2068Not allowed.\u2069']);
    assert.equal(off(byId(refused.page, 'TrackNamesCandidatesRun')), false);
});

test('empty and error states: never checked, nothing found (with the schedule\'s words), a failed or stopped check, and a store that can\'t be read', { skip }, async () => {
    const never = await start({ candidates: candidates([], { LastScan: null }) });
    assert.deepEqual(notices(never.page, 'TrackNamesCandidatesMessage'), ['The library hasn\'t been checked yet. The check runs weekly; you can run it now.']);
    assert.equal(textOf(never.page, 'TrackNamesCandidatesScan'), 'The library hasn\'t been checked yet.');
    assert.equal(hidden(byId(never.page, 'TrackNamesCandidatesTable')), true);

    const nothing = await start({ candidates: candidates([]), settings: settings({ CandidateScanSchedule: 'Daily' }) });
    assert.deepEqual(notices(nothing.page, 'TrackNamesCandidatesMessage'), ['No unnamed commentary tracks found. The check runs daily; you can run it now.']);
    const manual = await start({ candidates: candidates([]), settings: settings({ CandidateScanSchedule: 'Manual' }) });
    assert.deepEqual(notices(manual.page, 'TrackNamesCandidatesMessage'), ['No unnamed commentary tracks found. The check runs only when you run it.']);

    const failed = await start({ candidates: candidates([candidate(1)], { LastScan: Object.assign({}, LAST_SCAN, { Outcome: 'Failed', Error: 'The disk "M:" went away.' }) }) });
    assert.deepEqual(notices(failed.page, 'TrackNamesCandidatesScanBanners'), ['The last check failed: \u2068The disk "M:" went away.\u2069 The list is the one before it.']);
    const stopped = await start({ candidates: candidates([candidate(1)], { LastScan: Object.assign({}, LAST_SCAN, { Outcome: 'Cancelled' }) }) });
    assert.deepEqual(notices(stopped.page, 'TrackNamesCandidatesScanBanners'), ['The last check was stopped before it ended. The list is the one before it.']);

    const unreadable = await start({ candidates: { type: 'about:blank', title: 'Service Unavailable', status: 503, detail: 'Track Names can\'t read candidates.json; it is left as it is.' }, candidatesStatus: 503 });
    assert.deepEqual(notices(unreadable.page, 'TrackNamesCandidatesMessage'), ['The candidates couldn\'t be loaded. \u2068Track Names can\'t read candidates.json; it is left as it is.\u2069']);
    assert.equal(hidden(byId(unreadable.page, 'TrackNamesCandidatesTable')), true);
    unreadable.page.respond('GET', CANDIDATES, candidates([candidate(1)]));
    button(byId(unreadable.page, 'TrackNamesCandidatesMessage'), 'Try again').click();
    await unreadable.page.flush();
    assert.equal(candidateRows(unreadable.page).length, 1);
    assert.deepEqual(notices(unreadable.page, 'TrackNamesCandidatesMessage'), ['Renaming from this page needs Track Names\'s script in the web client, which this page doesn\'t have yet: reload the page. Until then, Open shows the item.']);
});

test('Dismissed lists the items marked "Not a commentary" with who and when, and Undo takes one back; Back shows the candidates again', { skip }, async () => {
    const dismissedItems = [
        { Id: 'd0000000000000000000000000000001', Name: 'Heat', Path: 'C:\\media\\Heat.mkv', DismissedUtc: '2026-12-07T09:00:00Z', DismissedBy: OTHER_ADMIN },
        { Id: 'd0000000000000000000000000000002', Name: 'Ronin', Path: null, DismissedUtc: '2026-12-06T09:00:00Z', DismissedBy: null },
        { Id: 'd0000000000000000000000000000003', Name: 'Thief', Path: null, DismissedUtc: '2026-12-05T09:00:00Z', DismissedBy: 'f0000000000000000000000000000009' }
    ];
    const { page } = await start({ candidates: candidates([candidate(1)], { DismissedCount: 3 }), dismissed: { Items: dismissedItems, TotalRecordCount: 3, StartIndex: 0 } });
    page.respond('DELETE', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, null, 204);

    byId(page, 'TrackNamesCandidatesShowDismissed').click();
    await page.flush();
    assert.equal(byId(page, 'TrackNamesDismissedView').hasAttribute('hidden'), false);
    assert.equal(byId(page, 'TrackNamesCandidatesList').hasAttribute('hidden'), true);
    assert.equal(page.document.activeElement, byId(page, 'TrackNamesDismissedBack'));
    assert.deepEqual(fetched(page, 'GET', DISMISSED).map((e) => e.query), [{ startIndex: '0', limit: '50' }]);
    const rowsShown = byId(page, 'TrackNamesDismissedTable').querySelectorAll('tbody tr');
    assert.equal(rowsShown.length, 3);
    assert.equal(rowsShown[0].querySelector('.jftn-page-title').textContent, 'Heat');
    assert.equal(rowsShown[0].querySelector('.jftn-page-hint').textContent, 'File: Heat.mkv');
    assert.match(rowsShown[0].querySelectorAll('td')[1].textContent, /, by Sam$/);
    assert.match(rowsShown[1].querySelectorAll('td')[1].textContent, /, by An API key$/);
    assert.match(rowsShown[2].querySelectorAll('td')[1].textContent, /, by A former user$/);

    rowsShown[0].querySelector('.jftn-page-undo').click();
    await page.flush();
    assert.deepEqual(fetched(page, 'DELETE', /Dismiss$/).map((e) => e.path), [CANDIDATES + '/d0000000000000000000000000000001/Dismiss']);
    assert.ok(toasts(page).includes('\u2068Heat\u2069 can be listed again.'));
    assert.equal(fetched(page, 'GET', DISMISSED).length, 2);

    page.respond('DELETE', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, { type: 'about:blank', title: 'Not Found', status: 404, detail: 'That item isn\'t dismissed.' }, 404);
    byId(page, 'TrackNamesDismissedTable').querySelectorAll('tbody tr')[1].querySelector('.jftn-page-undo').click();
    await page.flush();
    assert.deepEqual(notices(page, 'TrackNamesDismissedMessage'), ['That item isn\'t dismissed any more.']);

    byId(page, 'TrackNamesDismissedBack').click();
    await page.flush();
    assert.equal(byId(page, 'TrackNamesCandidatesList').hasAttribute('hidden'), false);
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 2);

    const empty = await start({ candidates: candidates([candidate(1)], { DismissedCount: 0 }) });
    assert.equal(hidden(byId(empty.page, 'TrackNamesCandidatesShowDismissed')), true);
});

// --------------------------------------------------------------------------------------------------------- History

const historyRows = (page) => byId(page, 'TrackNamesHistoryTable').querySelectorAll('tbody tr');
const cells = (tr) => tr.querySelectorAll('td').map((td) => td.textContent);

async function openHistory(options) {
    const opened = await start(Object.assign({ params: { tab: 'history' } }, options || {}));
    await opened.page.flush();
    return opened;
}

test('History lists each change: when, who, the item, the track, old and new, where and the source, and Undo where it can', { skip }, async () => {
    const entries = [
        entry(1),
        entry(2, { Kind: 'reset', OldName: 'Commentary with Ridley Scott', NewName: 'ENG - DOLBY', NameKind: null, ChangedBy: OTHER_ADMIN, ItemName: 'The Show S01E02', VersionName: 'The Show S01E02 - 1080p' }),
        entry(3, { Kind: 'stale', Source: 'system', ChangedBy: null, Detail: 'FileNamed: Director\'s Commentary', OldName: 'Commentary with Ridley Scott', NewName: 'Director\'s Commentary', Undoable: false }),
        entry(4, { Kind: 'dismiss', Where: null, AudioPosition: null, OldName: null, NewName: null, NameKind: null, ChangedBy: null }),
        entry(5, { UndoneBy: 'e0000000000000000000000000000009', Undoable: false, ChangedBy: 'f0000000000000000000000000000009', OldName: null }),
        entry(6, { Kind: 'rename', UndoOf: 'e0000000000000000000000000000005', Source: 'ai-reviewed' })
    ];
    const { page } = await openHistory({ history: history(entries) });

    assert.deepEqual(fetched(page, 'GET', HISTORY).map((e) => e.query), [{ startIndex: '0', limit: '50' }]);
    const rows = historyRows(page);
    assert.equal(rows.length, 6);
    const first = cells(rows[0]);
    assert.ok(first[0].length > 0);
    assert.deepEqual(first.slice(1), ['Ryan', 'GladiatorOnly this item', 'Track 2', 'RenamedENG - DOLBY → Commentary with Ridley Scott (commentary)', 'In Jellyfin', 'By hand', 'Undo']);
    assert.deepEqual(cells(rows[1]).slice(1, 7), ['Sam', 'The Show S01E02The Show S01E02 - 1080pOnly this item', 'Track 2', 'Reset to the file\'s own nameCommentary with Ridley Scott → ENG - DOLBY (the file\'s own name)', 'In Jellyfin', 'By hand']);
    assert.deepEqual(cells(rows[2]).slice(1, 8), ['Track Names', 'GladiatorOnly this item', 'Track 2', 'Set aside: the file changedCommentary with Ridley Scott → Director\'s Commentary\u2068FileNamed: Director\'s Commentary\u2069', 'In Jellyfin', 'Track Names', '']);
    assert.deepEqual(cells(rows[3]).slice(1, 7), ['An API key', 'GladiatorOnly this item', '—', 'Marked "Not a commentary"', '—', 'By hand']);
    assert.deepEqual(cells(rows[4]).slice(1, 8), ['A former user', 'GladiatorOnly this item', 'Track 2', 'Renamed(no name) → Commentary with Ridley Scott (commentary)', 'In Jellyfin', 'By hand', 'Undone']);
    assert.deepEqual(cells(rows[5]).slice(4, 7), ['RenamedENG - DOLBY → Commentary with Ridley Scott (commentary)An undo.', 'In Jellyfin', 'AI, reviewed']);
    assert.equal(rows[0].querySelector('.jftn-page-undo').getAttribute('aria-label'), 'Undo this change to \u2068Gladiator\u2069');
    assert.ok(rows[0].querySelectorAll('bdi').length >= 3, 'the item and both names are their own bdi');
    // An id the users don't have (row 5's) reads them once more, in case the user was added since; then it is a former user.
    assert.equal(fetched(page, 'GET', USERS).length, 2);
});

test('Undo puts the change back and reads the page again; a refusal (409) says why next to its row and changes nothing', { skip }, async () => {
    const { page } = await openHistory({ history: history([entry(1), entry(2)]) });
    page.respond('POST', /^\/TrackNames\/History\/[0-9a-z]+\/Undo$/, { type: 'about:blank', title: 'Conflict', status: 409, detail: 'Track 2 of "Gladiator" was renamed since.', code: 'RenamedSince' }, 409);

    const undo = historyRows(page)[1].querySelector('.jftn-page-undo');
    undo.click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.path), [HISTORY + '/' + entry(2).Id + '/Undo']);
    const refusal = historyRows(page)[1].querySelector('.jftn-page-refusal');
    assert.equal(refusal.textContent, '\u2068Track 2 of "Gladiator" was renamed since.\u2069');
    assert.equal(refusal.getAttribute('role'), 'alert');
    assert.equal(historyRows(page)[0].querySelectorAll('.jftn-page-refusal').length, 0);
    assert.equal(off(undo), false);
    assert.equal(fetched(page, 'GET', HISTORY).length, 1, 'nothing changed, nothing read again');

    // Again: still one sentence.
    undo.click();
    await page.flush();
    assert.equal(historyRows(page)[1].querySelectorAll('.jftn-page-refusal').length, 1);

    page.respond('POST', /^\/TrackNames\/History\/[0-9a-z]+\/Undo$/, entry(9, { UndoOf: entry(1).Id }));
    page.respond('GET', HISTORY, history([entry(9, { UndoOf: entry(1).Id }), entry(1, { UndoneBy: entry(9).Id, Undoable: false }), entry(2)]));
    historyRows(page)[0].querySelector('.jftn-page-undo').click();
    await page.flush();
    assert.ok(toasts(page).includes('Undone.'));
    assert.equal(fetched(page, 'GET', HISTORY).length, 2);
    assert.equal(historyRows(page).length, 3);
    assert.equal(historyRows(page)[1].querySelector('.jftn-page-undone').textContent, 'Undone');

    // An entry gone (404) says so and reads the page again.
    page.respond('POST', /^\/TrackNames\/History\/[0-9a-z]+\/Undo$/, { type: 'about:blank', title: 'Not Found', status: 404, detail: 'No such entry.' }, 404);
    historyRows(page)[2].querySelector('.jftn-page-undo').click();
    await page.flush();
    assert.deepEqual(notices(page, 'TrackNamesHistoryMessage'), ['This change is no longer in the history.']);
    assert.equal(fetched(page, 'GET', HISTORY).length, 3);
});

test('History shows each write that needs attention: Try the restore again (when the backup is kept) and Keep the file as it is now, asked first; either reads the tab again', { skip }, async () => {
    const { page } = await openHistory({ jobs: [job(1), job(2, { BackupKept: false, Message: 'The backup is gone.' }), job(3, { State: 'Done', Outcome: 'Written' })] });
    const boxes = () => byId(page, 'TrackNamesAttention').querySelectorAll('.jftn-page-attention');
    assert.equal(byId(page, 'TrackNamesAttention').classList.contains('hide'), false);
    assert.equal(boxes().length, 2);
    assert.deepEqual(boxes()[0].querySelectorAll('button').map((b) => b.textContent), ['Try the restore again', 'Keep the file as it is now']);
    assert.deepEqual(boxes()[1].querySelectorAll('button').map((b) => b.textContent), ['Keep the file as it is now']);
    assert.ok(boxes()[0].textContent.includes('C:\\media\\Gladiator 1.mkv'));
    assert.ok(boxes()[1].textContent.includes('The backup is gone.'));
    assert.equal(button(boxes()[0], 'Try the restore again').getAttribute('aria-label'), 'Try the restore of \u2068Gladiator 1\u2069 again');

    // A restore that fails again says so next to its file; the tab is read again.
    page.respond('POST', /^\/TrackNames\/Jobs\/[0-9a-z]+\/Restore$/, job(1, { Message: 'The restore was tried again and failed (locked).' }));
    page.respond('GET', JOBS, [job(1, { Message: 'The restore was tried again and failed (locked).' }), job(2, { BackupKept: false })]);
    button(boxes()[0], 'Try the restore again').click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.path), [JOBS + '/' + job(1).Id + '/Restore']);
    assert.equal(boxes()[0].querySelector('.jftn-page-refusal').textContent, 'The restore failed again; the reason above is the new one.');
    assert.ok(boxes()[0].textContent.includes('failed (locked)'));
    assert.equal(fetched(page, 'GET', HISTORY).length, 2);

    // Keep asks first: Cancel sends nothing.
    button(boxes()[1], 'Keep the file as it is now').click();
    await page.flush();
    assert.equal(dialog(page).querySelector('h3').textContent, 'Keep the file as it is now?');
    button(dialog(page), 'Cancel').click();
    await page.flush();
    assert.equal(posts(page).length, 1);

    page.respond('POST', /^\/TrackNames\/Jobs\/[0-9a-z]+\/Keep$/, job(2, { State: 'Failed', Outcome: 'BackupDiscarded', BackupKept: false }));
    page.respond('GET', JOBS, [job(1)]);
    button(boxes()[1], 'Keep the file as it is now').click();
    await page.flush();
    button(dialog(page), 'Keep the file').click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.path).slice(1), [JOBS + '/' + job(2).Id + '/Keep']);
    assert.ok(toasts(page).includes('The file is kept as it is now; its backup was deleted.'));
    assert.equal(boxes().length, 1);

    // A refusal (409: settled meanwhile) is the server's sentence; a restore that worked takes the box away.
    page.respond('POST', /^\/TrackNames\/Jobs\/[0-9a-z]+\/Restore$/, { type: 'about:blank', title: 'Conflict', status: 409, detail: 'That job was settled meanwhile.', code: 'NotNeedsAttention' }, 409);
    button(boxes()[0], 'Try the restore again').click();
    await page.flush();
    assert.equal(boxes()[0].querySelector('.jftn-page-refusal').textContent, '\u2068That job was settled meanwhile.\u2069');
    page.respond('POST', /^\/TrackNames\/Jobs\/[0-9a-z]+\/Restore$/, job(1, { State: 'Failed', Outcome: 'Restored', BackupKept: false }));
    page.respond('GET', JOBS, []);
    button(boxes()[0], 'Try the restore again').click();
    await page.flush();
    assert.ok(toasts(page).includes('The file was put back as it was before the write.'));
    assert.equal(byId(page, 'TrackNamesAttention').classList.contains('hide'), true);
});

test('A write that needs attention with its names in the file offers Finish recording and Keep, never Try the restore again', { skip }, async () => {
    const written = { Written: true, BackupKept: false, Outcome: 'Error', Message: 'The names are in the file, but Track Names couldn\'t record the write (The database is busy.).' };
    const { page } = await openHistory({ jobs: [job(1, written)] });
    const boxes = () => byId(page, 'TrackNamesAttention').querySelectorAll('.jftn-page-attention');
    assert.equal(boxes().length, 1);
    assert.equal(boxes()[0].querySelector('h4').textContent, 'The names are in this file, but the write wasn\'t recorded');
    assert.deepEqual(boxes()[0].querySelectorAll('button').map((b) => b.textContent), ['Finish recording', 'Keep the file as it is now']);
    assert.equal(button(boxes()[0], 'Finish recording').getAttribute('aria-label'), 'Finish recording the write into ⁨Gladiator 1⁩');

    // Finish asks nothing; failing again says so next to the file.
    page.respond('POST', /^\/TrackNames\/Jobs\/[0-9a-z]+\/Finish$/, job(1, Object.assign({}, written, { Message: 'The names are in the file, but Track Names couldn\'t record the write (still busy).' })));
    page.respond('GET', JOBS, [job(1, Object.assign({}, written, { Message: 'The names are in the file, but Track Names couldn\'t record the write (still busy).' }))]);
    button(boxes()[0], 'Finish recording').click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.path), [JOBS + '/' + job(1).Id + '/Finish']);
    assert.equal(boxes()[0].querySelector('.jftn-page-refusal').textContent, 'Recording the write failed again; the reason above is the new one.');

    // Keep says the file isn't put back.
    button(boxes()[0], 'Keep the file as it is now').click();
    await page.flush();
    assert.ok(dialog(page).textContent.includes('The file isn\'t put back.'));
    page.respond('POST', /^\/TrackNames\/Jobs\/[0-9a-z]+\/Keep$/, job(1, { State: 'Done', Outcome: 'Written', Written: true, BackupKept: false }));
    page.respond('GET', JOBS, []);
    button(dialog(page), 'Keep the file').click();
    await page.flush();
    assert.deepEqual(posts(page).map((e) => e.path).slice(1), [JOBS + '/' + job(1).Id + '/Keep']);
    assert.ok(toasts(page).includes('The file is kept with its new names.'));
    assert.equal(byId(page, 'TrackNamesAttention').classList.contains('hide'), true);

    // Finish that works takes the box away.
    const again = await openHistory({ jobs: [job(2, written)] });
    again.page.respond('POST', /^\/TrackNames\/Jobs\/[0-9a-z]+\/Finish$/, job(2, { State: 'Done', Outcome: 'Written', Written: true, BackupKept: false }));
    again.page.respond('GET', JOBS, []);
    button(byId(again.page, 'TrackNamesAttention'), 'Finish recording').click();
    await again.page.flush();
    assert.ok(toasts(again.page).includes('The write is recorded.'));
    assert.equal(byId(again.page, 'TrackNamesAttention').classList.contains('hide'), true);
});

test('History without a job that needs attention shows no attention section; a failed read of the jobs shows none either', { skip }, async () => {
    const none = await openHistory({ jobs: [job(1, { State: 'Done', Outcome: 'Written' })] });
    assert.equal(byId(none.page, 'TrackNamesAttention').classList.contains('hide'), true);
    const failed = await openHistory({ jobs: { type: 'about:blank', title: 'Error', status: 500, detail: 'Boom.' }, jobsStatus: 500 });
    assert.equal(byId(failed.page, 'TrackNamesAttention').classList.contains('hide'), true);
    assert.equal(historyRows(failed.page).length, 1);
});

test('Only this item shows one item\'s changes, with a chip that shows them all again; History pages 50 at a time', { skip }, async () => {
    const { page } = await openHistory({ history: (e) => {
        const start = Number(e.query.startIndex || 0);
        const total = e.query.itemId ? 1 : 75;
        const items = [];
        for (let i = start; i < Math.min(total, start + 50); i++) {
            items.push(entry(i + 1));
        }

        return history(items, { TotalRecordCount: total, StartIndex: start });
    } });
    assert.equal(textOf(page, 'TrackNamesHistoryCount'), '1–50 of 75');
    byId(page, 'TrackNamesHistoryNext').click();
    await page.flush();
    assert.equal(textOf(page, 'TrackNamesHistoryCount'), '51–75 of 75');

    historyRows(page)[0].querySelector('.jftn-page-only').click();
    await page.flush();
    assert.deepEqual(fetched(page, 'GET', HISTORY).at(-1).query, { startIndex: '0', limit: '50', itemId: entry(51).ItemId });
    assert.equal(historyRows(page).length, 1);
    assert.equal(historyRows(page)[0].querySelectorAll('.jftn-page-only').length, 0);
    const chip = byId(page, 'TrackNamesHistoryFilterClear');
    assert.equal(chip.textContent, 'Only Gladiator ×');
    assert.equal(chip.getAttribute('aria-label'), 'Show every item, not only \u2068Gladiator\u2069');
    chip.click();
    await page.flush();
    assert.deepEqual(fetched(page, 'GET', HISTORY).at(-1).query, { startIndex: '0', limit: '50' });
    assert.equal(hidden(byId(page, 'TrackNamesHistoryFilter')), true);
});

test('History\'s empty and error states: nothing yet, and a history that can\'t be read (503) with Try again; no user names, the list still shows', { skip }, async () => {
    const empty = await openHistory({ history: history([]) });
    assert.deepEqual(notices(empty.page, 'TrackNamesHistoryMessage'), ['Nothing has been renamed or dismissed yet.']);
    assert.equal(hidden(byId(empty.page, 'TrackNamesHistoryTable')), true);

    const broken = await openHistory({ history: { type: 'about:blank', title: 'Service Unavailable', status: 503, detail: 'Track Names can\'t read history.json.' }, historyStatus: 503 });
    assert.deepEqual(notices(broken.page, 'TrackNamesHistoryMessage'), ['The history couldn\'t be loaded. \u2068Track Names can\'t read history.json.\u2069']);
    broken.page.respond('GET', HISTORY, history([entry(1)]));
    button(byId(broken.page, 'TrackNamesHistoryMessage'), 'Try again').click();
    await broken.page.flush();
    assert.equal(historyRows(broken.page).length, 1);

    const noUsers = await openHistory({ users: { type: 'about:blank', title: 'Forbidden', status: 403 }, usersStatus: 403 });
    assert.equal(historyRows(noUsers.page).length, 1);
    assert.equal(cells(historyRows(noUsers.page)[0])[1], 'A former user');
});

const tabNamed = (root, name) => tabs(root).filter((t) => t.textContent === name)[0];

// A checkbox ticked or unticked as a person does: its state, then change.
function tick(page, box) {
    box.checked = !box.checked;
    page.dispatch(box, 'change');
}

test('a tab shown again is read again, at the same page with the selection still there: History after a dismissal, Candidates after an undo and a settings change', { skip }, async () => {
    const { page, root } = await start({ candidates: pagedCandidates(60) });
    byId(page, 'TrackNamesCandidatesNext').click();
    await page.flush();
    tick(page, rowOf(page, candidate(52).Id).querySelector('input[type="checkbox"]'));
    await page.flush();

    tabNamed(root, 'History').click();
    await page.flush();
    assert.equal(fetched(page, 'GET', HISTORY).length, 1);
    tabNamed(root, 'Candidates').click();
    await page.flush();
    const reads = fetched(page, 'GET', CANDIDATES);
    assert.equal(reads.length, 3, 'read again when shown again');
    assert.deepEqual(reads[2].query, { startIndex: '50', limit: '50' }, 'at the same page');
    assert.equal(rowOf(page, candidate(52).Id).querySelector('input[type="checkbox"]').checked, true, 'the selection kept');
    assert.equal(fetched(page, 'GET', TASKS).length, 2, 'and the task');

    tabNamed(root, 'History').click();
    await page.flush();
    assert.equal(fetched(page, 'GET', HISTORY).length, 2, 'History read again');

    // The schedule's sentence follows a settings change once Candidates is shown again.
    page.respond('GET', CANDIDATES, candidates([]));
    tabNamed(root, 'Settings').click();
    await page.flush();
    page.respond('GET', SETTINGS, settings({ CandidateScanSchedule: 'Daily' }));
    page.saved = settings({ CandidateScanSchedule: 'Daily' });
    tabNamed(root, 'Candidates').click();
    await page.flush();
    assert.equal(candidateRows(page).length, 0);
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('user names are read for each opening of the page, and again for an id they don\'t have: a user added since is named', { skip }, async () => {
    const NEW = 'a0000000000000000000000000000003';
    const { page, root, view, module } = await openHistory({ history: history([entry(1)]) });
    assert.equal(fetched(page, 'GET', USERS).length, 1);

    // A user added since the names were read.
    page.respond('GET', USERS, [{ Id: ADMIN, Name: 'Ryan' }, { Id: NEW, Name: 'Newbie' }]);
    page.respond('GET', HISTORY, history([entry(1, { ChangedBy: NEW }), entry(2)]));
    tabNamed(root, 'Candidates').click();
    tabNamed(root, 'History').click();
    await page.flush();
    assert.equal(cells(historyRows(page)[0])[1], 'Newbie');

    // A user renamed: shown again, the tab names them anew.
    page.respond('GET', USERS, [{ Id: ADMIN, Name: 'Ryan Q' }, { Id: NEW, Name: 'Newbie' }]);
    tabNamed(root, 'Candidates').click();
    tabNamed(root, 'History').click();
    await page.flush();
    assert.equal(cells(historyRows(page)[1])[1], 'Ryan Q');

    // A deleted user: one read more, then "A former user", and no read after that for the same id.
    const GONE = 'f0000000000000000000000000000009';
    page.respond('GET', HISTORY, history([entry(3, { ChangedBy: GONE })]));
    const before = fetched(page, 'GET', USERS).length;
    historyRows(page)[0].querySelector('.jftn-page-only').click();
    await page.flush();
    assert.equal(cells(historyRows(page)[0])[1], 'A former user');
    const after = fetched(page, 'GET', USERS).length;
    assert.ok(after <= before + 1, 'at most one more read for an unknown id');
    byId(page, 'TrackNamesHistoryFilterClear').click();
    await page.flush();
    assert.equal(fetched(page, 'GET', USERS).length, after, 'not again for the same id');

    // The page opened again (jellyfin-web dropped the view; the module stays loaded): its own read of the users.
    view.remove();
    const next = page.element('div', { id: 'TrackNamesConfigPage', 'data-role': 'page' }, [page.element('div', { id: 'TrackNamesRoot' })]);
    page.document.body.append(next);
    module.mount(next, { tab: 'history' });
    await page.flush();
    await page.flush();
    // One read, and one more for the deleted user's id, which this opening doesn't know yet.
    assert.equal(fetched(page, 'GET', USERS).length, after + 2);
});

test('after Undo the focus goes to the undone change\'s row, never to another Undo (one item\'s history)', { skip }, async () => {
    const one = { ItemId: 'c0000000000000000000000000000001' };
    const { page } = await openHistory({ history: history([entry(1, one), entry(2, one)]) });
    historyRows(page)[0].querySelector('.jftn-page-only').click();
    await page.flush();
    const undoEntry = entry(9, Object.assign({ UndoOf: entry(1).Id, Undoable: true }, one));
    page.respond('POST', /^\/TrackNames\/History\/[0-9a-z]+\/Undo$/, undoEntry);
    page.respond('GET', HISTORY, history([undoEntry, entry(1, Object.assign({ UndoneBy: entry(9).Id, Undoable: false }, one)), entry(2, one)]));
    const undo = historyRows(page)[0].querySelector('.jftn-page-undo');
    undo.focus();
    undo.click();
    await page.flush();

    const active = page.document.activeElement;
    assert.equal(active.tagName, 'TR');
    assert.equal(active.getAttribute('data-id'), entry(1).Id, 'the undone change\'s row');
    assert.equal(active.getAttribute('tabindex'), '-1', 'focusable, out of the tab order');
    assert.equal(active.querySelector('.jftn-page-undone').textContent, 'Undone');
});

test('a poll the server refuses for good (404) stops following the check: a banner, Run on again, the list read again', { skip }, async () => {
    const { page } = await start();
    const run = byId(page, 'TrackNamesCandidatesRun');
    page.respond('POST', TASKS + '/Running/' + TASK_ID, null, 204);
    page.respond('GET', TASKS + '/' + TASK_ID, { type: 'about:blank', title: 'Not Found', status: 404, detail: 'No such task.' }, 404);
    run.click();
    await page.flush();
    await page.advance(2000);
    assert.equal(off(run), false, 'Run on again');
    assert.notEqual(textOf(page, 'TrackNamesCandidatesScan'), 'Checking the library…');
    assert.deepEqual(notices(page, 'TrackNamesCandidatesScanBanners'), ['The check\'s progress couldn\'t be read any more, so the page stopped following it. ⁨No such task.⁩ The list shows how far it got.']);
    assert.equal(fetched(page, 'GET', CANDIDATES).length, 2, 'the list read again');
    await page.advance(20000);
    assert.equal(fetched(page, 'GET', TASKS + '/' + TASK_ID).length, 1, 'no more polling');

    // Run again: the banner goes.
    page.respond('GET', TASKS + '/' + TASK_ID, task({ State: 'Running', CurrentProgressPercentage: 5 }));
    run.click();
    await page.flush();
    assert.deepEqual(notices(page, 'TrackNamesCandidatesScanBanners'), []);
    assert.equal(textOf(page, 'TrackNamesCandidatesScan'), 'Checking the library…');
});

test('a check started elsewhere after the task was read is followed once a list says it runs: Run off, its progress, the running empty state', { skip }, async () => {
    const { page } = await start();
    const run = byId(page, 'TrackNamesCandidatesRun');
    page.respond('GET', CANDIDATES, candidates([], { ScanRunning: true }));
    page.respond('GET', TASKS + '/' + TASK_ID, task({ State: 'Running', CurrentProgressPercentage: 30 }));
    page.respond('POST', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, (e) => ({ Id: e.path.split('/')[3], AlreadyDismissed: false }));
    rowOf(page, candidate(1).Id).querySelector('.jftn-page-dismiss').click();
    await page.flush();
    assert.equal(off(run), true);
    assert.equal(textOf(page, 'TrackNamesCandidatesScan'), 'Checking the library…');
    assert.equal(notices(page, 'TrackNamesCandidatesMessage')[0], 'The check is running; the list fills in when it ends.');
    await page.advance(2000);
    assert.equal(fetched(page, 'GET', TASKS + '/' + TASK_ID).length, 1, 'following the task');
    assert.equal(textOf(page, 'TrackNamesCandidatesScan'), 'Checking the library… 30%');

    page.respond('GET', TASKS + '/' + TASK_ID, task({ State: 'Idle' }));
    page.respond('GET', CANDIDATES, candidates([candidate(3)]));
    await page.advance(2000);
    assert.equal(off(run), false);
    assert.equal(candidateRows(page).length, 1);
});

test('the last page emptied with nothing left: the first page, the pager hidden', { skip }, async () => {
    const { page } = await start({ candidates: pagedCandidates(51) });
    byId(page, 'TrackNamesCandidatesNext').click();
    await page.flush();
    page.respond('GET', CANDIDATES, (e) => candidates([], { TotalRecordCount: 0, StartIndex: Number(e.query.startIndex) }));
    page.respond('POST', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, (e) => ({ Id: e.path.split('/')[3], AlreadyDismissed: false }));
    candidateRows(page)[0].querySelector('.jftn-page-dismiss').click();
    await page.flush();
    assert.equal(fetched(page, 'GET', CANDIDATES).at(-1).query.startIndex, '0');
    assert.equal(hidden(byId(page, 'TrackNamesCandidatesNext').parentNode), true);
    assert.equal(candidateRows(page).length, 0);
});

test('the toast\'s Undo puts the focus where the row was; bulk stays off while it sends and counts only the items marked now', { skip }, async (t) => {
    const { page } = await start({ candidates: candidates([candidate(1), candidate(2), candidate(3)]) });
    page.respond('POST', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, (e) => ({ Id: e.path.split('/')[3], AlreadyDismissed: false }));
    page.respond('DELETE', /^\/TrackNames\/Candidates\/[0-9a-z]+\/Dismiss$/, null, 204);
    page.respond('GET', CANDIDATES, candidates([candidate(1), candidate(3)]));
    const dismiss = rowOf(page, candidate(2).Id).querySelector('.jftn-page-dismiss');
    dismiss.focus();
    dismiss.click();
    await page.flush();
    assert.equal(page.document.activeElement, rowOf(page, candidate(3).Id).querySelector('.jftn-page-dismiss'), 'the next row\'s');

    // The toast's Undo has the focus, and goes with its toast.
    const undo = button(page.document.querySelector('.jftn-toast'), 'Undo');
    undo.focus();
    undo.click();
    page.document.querySelectorAll('.jftn-toast').forEach((t) => t.remove());
    await page.flush();
    assert.equal(page.document.activeElement, rowOf(page, candidate(3).Id).querySelector('.jftn-page-dismiss'), 'where the row was');

    // Bulk: off while it sends, whatever the selection does. The answer never comes; kit.api's 30 s timeout is Node's
    // own timer here, so it mustn't hold the test file open.
    const realSetTimeout = globalThis.setTimeout;
    globalThis.setTimeout = (fn, ms, ...rest) => {
        const timer = realSetTimeout(fn, ms, ...rest);
        if (ms >= 30000 && timer && typeof timer.unref === 'function') {
            timer.unref();
        }

        return timer;
    };
    t.after(() => {
        globalThis.setTimeout = realSetTimeout;
    });
    page.respond('POST', CANDIDATES + '/Dismiss', null, 200, { hang: true });
    tick(page, rowOf(page, candidate(1).Id).querySelector('input[type="checkbox"]'));
    tick(page, rowOf(page, candidate(3).Id).querySelector('input[type="checkbox"]'));
    const bulk = byId(page, 'TrackNamesCandidatesDismissSelected');
    bulk.click();
    await page.flush();
    button(dialog(page), 'Not a commentary').click();
    await page.flush();
    assert.equal(off(bulk), true);
    tick(page, rowOf(page, candidate(1).Id).querySelector('input[type="checkbox"]'));
    assert.equal(off(bulk), true, 'still off while it sends');
    bulk.click();
    await page.flush();
    assert.equal(dialog(page), null, 'no second question');

    // The toast counts only the items marked now: one another administrator marked meanwhile isn't counted again.
    const other = await start({ candidates: candidates([candidate(1), candidate(3)]) });
    other.page.respond('POST', CANDIDATES + '/Dismiss', { Items: [{ Id: candidate(1).Id, AlreadyDismissed: true }, { Id: candidate(3).Id, AlreadyDismissed: false }], NotFound: [] });
    tick(other.page, byId(other.page, 'TrackNamesCandidatesSelectAll'));
    byId(other.page, 'TrackNamesCandidatesDismissSelected').click();
    await other.page.flush();
    button(dialog(other.page), 'Not a commentary').click();
    await other.page.flush();
    assert.ok(toasts(other.page).includes('1 item marked "Not a commentary".'), toasts(other.page).join(' | '));
});
