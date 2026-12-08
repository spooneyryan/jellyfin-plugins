// Track Names' web client in the kit's fake page. ClientScriptTests runs it with the built ClientScript:
//   KIT_CLIENT_SCRIPT=<file> KIT_PREFIX=jftn node --test plugins/TrackNames/tests/Jellyfin.Plugin.TrackNames.Tests/Web/rename.test.mjs
// jellyfin-web's action sheet and dialogHelper are played as the kit's own tests (and Library Maintenance's) play them:
// a new div.actionSheet in a div.dialogContainer appended to <body>; a click on a row closes the sheet; close (not
// bubbling) after the history pop.
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { createPage, plain } from '../../../../../kit/web/tests/fake-dom.mjs';

const file = process.env.KIT_CLIENT_SCRIPT;
const skip = !file ? 'KIT_CLIENT_SCRIPT is not set' : false;
const source = skip ? '' : fs.readFileSync(file, 'utf8');

const ITEM_MENU = ['resume', 'playallfromhere', 'addtocollection', 'refresh', 'moremediainfo', 'identify', 'edit', 'editimages', 'delete'];
const SERIES_MENU = ['shuffle', 'addtocollection', 'playlist', 'refresh', 'identify', 'edit', 'editimages', 'delete'];
const VIEWER_MENU = ['resume', 'playallfromhere', 'markplayed', 'moremediainfo'];
const BULK_MENU = ['selectall', 'addtocollection', 'playlist', 'groupvideos', 'markplayed', 'markunplayed', 'refresh'];
const ROW_CLASS = 'listItem listItem-button actionSheetMenuItem emby-button';
const ENTRY = 'jftn-rename-tracks';

const MOVIE = 'aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
const MOVIE_DASHED = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa';
const OTHER = 'bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
const SILENT = 'cccccccccccccccccccccccccccccccc';

const MENU = { EnableContextMenu: true, NamePattern: 'Commentary with {people}', Items: [] };

// Gladiator's three audio tracks: the main one, an unnamed commentary ("ENG - DOLBY", the file's generic name), and one
// renamed in Jellyfin.
function track(overrides) {
    return Object.assign({
        AudioPosition: 1, InFile: true, StreamIndex: 1, Codec: 'ac3', Profile: null, Channels: 6, ChannelLayout: '5.1', Language: 'eng',
        BitRate: 448000, IsDefault: false, Title: null, FileTitle: null, Name: null, Kind: null, State: null, StaleReason: null,
        StaleDetail: null, Source: null, ChangedBy: null, ChangedUtc: null
    }, overrides || {});
}

function tracks(overrides) {
    return Object.assign({
        Id: MOVIE_DASHED,
        Name: 'Gladiator',
        Path: 'C:\\media\\Movies\\Gladiator (2000)\\Gladiator (2000).mkv',
        Container: 'mkv',
        FileWrite: { Container: 'mkv', Available: true, MkvToolNix: { Found: true, Folder: 'C:\\Tools', FoundIn: 'setting', Version: '96.0', Problem: null, Checking: false }, SizeBytes: 8 * 1024 * 1024 * 1024, FreeBytes: 100 * 1024 * 1024 * 1024, Refusals: [] },
        Tracks: [
            track({ AudioPosition: 1, StreamIndex: 1, IsDefault: true }),
            track({ AudioPosition: 2, StreamIndex: 2, Channels: 2, ChannelLayout: 'stereo', Title: 'ENG - DOLBY', FileTitle: 'ENG - DOLBY' }),
            track({ AudioPosition: 3, StreamIndex: 3, Channels: 2, ChannelLayout: 'stereo', Title: 'Commentary with Russell Crowe', FileTitle: 'ENG - DOLBY', Name: 'Commentary with Russell Crowe', Kind: 'commentary', State: 'Applied', Source: 'manual' })
        ]
    }, overrides || {});
}

// The item as jellyfin-web reads it: what every client shows now.
function nativeItem() {
    return {
        Id: MOVIE, Name: 'Gladiator', Type: 'Movie',
        MediaStreams: [
            { Type: 'Video', Index: 0, DisplayTitle: '1080p H264 SDR' },
            { Type: 'Audio', Index: 1, DisplayTitle: 'English - Dolby Digital - 5.1 - Default', Language: 'eng' },
            { Type: 'Audio', Index: 2, DisplayTitle: 'ENG - DOLBY - English - Stereo', Language: 'eng' },
            { Type: 'Audio', Index: 3, DisplayTitle: 'Commentary with Russell Crowe - English - Stereo', Language: 'eng' }
        ]
    };
}

function fakeDialogHelper(page) {
    const log = [];
    page.context.Dashboard = {
        dialogHelper: {
            createDialog: (options) => {
                log.push(['create', plain(options)]);
                return page.element('div', { class: 'focuscontainer dialog dialog-fixedSize dialog-small', 'data-history': 'true', 'data-removeonclose': 'true' });
            },
            open: (dlg) => {
                log.push(['open']);
                page.document.body.append(page.element('div', { class: 'dialogContainer' }, [dlg]));
                return Promise.resolve();
            },
            close: (dlg) => {
                log.push(['close']);
                page.context.setTimeout(() => {
                    dlg.dispatchEvent(new page.Event('close', { bubbles: false }));
                    if (dlg.parentNode) {
                        dlg.parentNode.remove();
                    }
                }, 20);
            }
        }
    };
    return log;
}

// The page with the ClientScript running and a signed-in user (an admin unless options.admin is false).
async function start(options) {
    options = options || {};
    const page = createPage();
    if (options.tv) {
        page.document.documentElement.classList.add('layout-tv');
    }

    const menu = Object.assign({}, MENU, options.menu || {});
    page.respond('GET', '/TrackNames/Items/Menu', options.eligibility
        ? (entry) => Object.assign({}, menu, { Items: entry.query.ids ? options.eligibility(entry.query.ids.split(',')) : [] })
        : (entry) => Object.assign({}, menu, { Items: entry.query.ids ? entry.query.ids.split(',').map((id) => ({ ItemId: id, Eligible: true, AudioTracks: 3 })) : [] }));
    page.respond('POST', '/TrackNames/Diagnostics/ClientHealth', null, 204);
    page.respond('GET', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, options.tracks || (() => tracks()));
    page.respond('POST', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, options.save || (() => tracks()));
    page.respond('DELETE', /^\/TrackNames\/Items\/[^/]+\/Tracks\/\d+$/, null, 204);
    page.respond('GET', /^\/Items\/[^/]+$/, options.native === undefined ? nativeItem() : options.native, options.nativeStatus);
    page.dialogs = fakeDialogHelper(page);
    page.run(source, file);
    await page.advance(50);
    page.installApiClient({ userId: options.userId || 'admin-1', admin: options.admin !== false });
    await page.advance(400);
    return page;
}

function itemsContainer(page, children) {
    const container = page.element('div', { class: 'itemsContainer vertical-wrap' }, children);
    container.addEventListener('click', (event) => event.stopPropagation());
    page.document.body.append(container);
    return container;
}

function card(page, id, attrs) {
    const menu = page.element('button', { is: 'paper-icon-button-light', class: 'cardOverlayButton itemAction', 'data-action': 'menu' });
    const node = page.element('div', Object.assign({ class: 'card portraitCard', 'data-id': id, 'data-type': 'Movie', 'data-isfolder': 'false', 'data-serverid': 'server-1' }, attrs || {}), [menu]);
    node.menu = menu;
    return node;
}

function openSheet(page, commands) {
    const sheet = page.element('div', { class: 'focuscontainer dialog actionsheet-not-fullscreen actionSheet', 'data-history': 'true', 'data-removeonclose': 'true' });
    const scroller = page.element('div', { class: 'actionSheetScroller scrollY' });
    commands.forEach((command) => {
        scroller.append(page.element('button', { is: 'emby-button', type: 'button', class: ROW_CLASS, 'data-id': command }, [
            page.element('span', { class: 'actionsheetMenuItemIcon listItemIcon listItemIcon-transparent material-icons play_arrow', 'aria-hidden': 'true' }),
            page.element('div', { class: 'listItemBody actionsheetListItemBody' }, [page.element('div', { class: 'listItemBodyText actionSheetItemText' })])
        ]));
    });
    sheet.append(page.element('div', { class: 'actionSheetContent' }, [scroller]));
    const container = page.element('div', { class: 'dialogContainer' }, [sheet]);
    sheet.addEventListener('click', (event) => {
        const row = event.target.closest('.actionSheetMenuItem');
        if (!row) {
            return;
        }

        page.context.setTimeout(() => {
            sheet.dispatchEvent(new page.Event('close', { bubbles: false }));
            page.context.setTimeout(() => container.remove(), 100);
        }, 40);
    });
    page.document.body.append(container);
    return { sheet, scroller, container };
}

function rows(scroller) {
    return scroller.querySelectorAll('.actionSheetMenuItem').map((row) => row.getAttribute('data-id'));
}

// A card's "⋮" and the sheet it opens, after the kit filled it.
async function menuOf(page, node, commands) {
    page.dispatch(node.menu, 'click');
    const sheet = openSheet(page, commands || ITEM_MENU);
    await page.flush();
    return sheet;
}

async function closeSheet(page, sheet) {
    sheet.container.remove();
    await page.flush();
}

function detailsPage(page, id, withMore) {
    const more = withMore === false ? null : page.element('button', { is: 'emby-button', class: 'button-flat btnMoreCommands detailButton' });
    const view = page.element('div', { id: 'itemDetailPage', 'data-role': 'page', class: 'page libraryPage itemDetailPage' }, [page.element('div', { class: 'mainDetailButtons' }, more ? [more] : [])]);
    page.document.body.append(view);
    page.context.location.hash = '#/details?id=' + id + '&serverId=server-1';
    page.dispatch(view, 'viewshow');
    return { view, more };
}

function fetches(page, method, path) {
    return page.fetchLog.filter((e) => e.method === method && (path instanceof RegExp ? path.test(e.path) : e.path === path));
}

function menuAsks(page) {
    return fetches(page, 'GET', '/TrackNames/Items/Menu');
}

// The rename dialog, opened from a card's menu, loaded.
async function openDialog(options) {
    const page = await start(options);
    const movie = card(page, MOVIE);
    itemsContainer(page, [movie]);
    const sheet = await menuOf(page, movie);
    page.dispatch(sheet.scroller.querySelector('[data-id="' + ENTRY + '"]'), 'click');
    await page.advance(200);
    const dialog = page.document.querySelector('.jftn-rename-panel');
    assert.ok(dialog, 'the dialog is open');
    return { page, dialog, movie };
}

function text(node) {
    return node ? node.textContent : null;
}

function trackRows(dialog) {
    return dialog.querySelectorAll('li.jftn-rename-track');
}

function rowOf(dialog, position) {
    return dialog.querySelector('li.jftn-rename-track[data-position="' + position + '"]');
}

function type(page, input, value) {
    input.value = value;
    page.dispatch(input, 'input');
}

function choose(page, select, value) {
    select.value = value;
    page.dispatch(select, 'change');
}

// Save and Back/Cancel ignore clicks for 400 ms after their meaning changed: a person's click comes later than that.
const MODE_GUARD_MS = 400;

async function click(page, node, ms) {
    assert.ok(node, 'the button is there');
    if (node.classList.contains('jftn-rename-save') || node.classList.contains('jftn-rename-cancel')) {
        await page.advance(MODE_GUARD_MS);
    }

    page.dispatch(node, 'click');
    await page.advance(ms === undefined ? 50 : ms);
}

// A server sentence (or a name) set off from the dialog's own words, as kit.text.isolate does.
function iso(value) {
    return '⁨' + value + '⁩';
}

function save(dialog) {
    return dialog.querySelector('.jftn-rename-save');
}

function cancel(dialog) {
    return dialog.querySelector('.jftn-rename-cancel');
}

function isHidden(node) {
    return node.classList.contains('hide');
}

// No status code is ever shown: the dialog's words only.
function assertNoCode(dialog) {
    assert.equal(/\b(400|404|409|500|503)\b/.test(text(dialog)), false, text(dialog));
}

// ------------------------------------------------------------------------------------------------ the menu entry

test('the entry: after Refresh metadata on a card, for an admin, with its text and icon; the settings asked once, the item when its menu opens', { skip }, async () => {
    const page = await start();
    const movie = card(page, MOVIE);
    itemsContainer(page, [movie]);
    assert.deepEqual(menuAsks(page).map((e) => e.query.ids), [undefined], 'the settings, once the user was known');

    const { scroller } = await menuOf(page, movie);
    assert.deepEqual(rows(scroller).slice(3, 6), ['refresh', ENTRY, 'moremediainfo']);
    const row = scroller.querySelector('[data-id="' + ENTRY + '"]');
    assert.equal(text(row), 'Rename audio tracks…');
    assert.ok(row.querySelector('.material-icons.drive_file_rename_outline'));
    await page.advance(60);
    assert.deepEqual(menuAsks(page).map((e) => e.query.ids), [undefined, MOVIE]);
});

test('the rule: a movie, episode, music video or video that isn\'t a folder; never a series, a song, a trailer, a folder, the bulk menu or TV', { skip }, async () => {
    const page = await start();
    const nodes = {
        episode: card(page, 'e'.repeat(32), { 'data-type': 'Episode' }),
        musicVideo: card(page, 'f'.repeat(32), { 'data-type': 'MusicVideo' }),
        video: card(page, 'd'.repeat(32), { 'data-type': 'Video' }),
        series: card(page, '1'.repeat(32), { 'data-type': 'Series', 'data-isfolder': 'true' }),
        season: card(page, '3'.repeat(32), { 'data-type': 'Season', 'data-isfolder': 'true' }),
        song: card(page, '5'.repeat(32), { 'data-type': 'Audio' }),
        trailer: card(page, '6'.repeat(32), { 'data-type': 'Trailer' }),
        folderMovie: card(page, '4'.repeat(32), { 'data-isfolder': 'true' })
    };
    itemsContainer(page, Object.values(nodes));
    const seen = {};
    for (const [name, node] of Object.entries(nodes)) {
        const sheet = await menuOf(page, node, name === 'series' || name === 'season' ? SERIES_MENU : ITEM_MENU);
        seen[name] = rows(sheet.scroller).includes(ENTRY);
        await closeSheet(page, sheet);
    }

    assert.deepEqual(seen, { episode: true, musicVideo: true, video: true, series: false, season: false, song: false, trailer: false, folderMovie: false });

    // The selection bar's bulk menu: never (one item at a time).
    const panel = page.element('div', { class: 'selectionCommandsPanel' }, [page.element('button', { class: 'btnSelectionPanelOptions' })]);
    page.document.body.append(panel);
    page.dispatch(panel.firstChild, 'click');
    const bulk = openSheet(page, BULK_MENU);
    await page.flush();
    assert.equal(rows(bulk.scroller).includes(ENTRY), false);
    await closeSheet(page, bulk);

    // The TV layout: no entry, and nothing asked.
    const tv = await start({ tv: true });
    const movie = card(tv, MOVIE);
    itemsContainer(tv, [movie]);
    for (let i = 0; i < 2; i++) {
        const sheet = await menuOf(tv, movie);
        assert.equal(rows(sheet.scroller).includes(ENTRY), false);
        await closeSheet(tv, sheet);
        await tv.advance(100);
    }

    assert.equal(menuAsks(tv).length, 0, 'the TV layout never asks');
});

test('a viewer never asks and never sees it; EnableContextMenu off hides it; the settings again after a minute; a new user\'s own', { skip }, async () => {
    const viewer = await start({ admin: false, userId: 'viewer-1' });
    const movie = card(viewer, MOVIE);
    itemsContainer(viewer, [movie]);
    for (const commands of [VIEWER_MENU, ITEM_MENU]) {
        const sheet = await menuOf(viewer, movie, commands);
        assert.equal(rows(sheet.scroller).includes(ENTRY), false);
        await closeSheet(viewer, sheet);
    }

    await viewer.advance(100);
    assert.equal(viewer.fetchLog.filter((e) => e.path.indexOf('/TrackNames/') === 0 && e.path !== '/TrackNames/Diagnostics/ClientHealth').length, 0, 'a viewer\'s page never asks');

    const off = await start({ menu: { EnableContextMenu: false } });
    const node = card(off, MOVIE);
    itemsContainer(off, [node]);
    const offSheet = await menuOf(off, node);
    assert.equal(rows(offSheet.scroller).includes(ENTRY), false);
    await off.advance(100);
    assert.deepEqual(menuAsks(off).map((e) => e.query.ids), [undefined], 'no item is asked about while the entry is off');
    await closeSheet(off, offSheet);

    // Turned on in Settings: the next viewshow after a minute asks again, and the entry is back.
    off.respond('GET', '/TrackNames/Items/Menu', (entry) => Object.assign({}, MENU, { Items: entry.query.ids ? entry.query.ids.split(',').map((id) => ({ ItemId: id, Eligible: true, AudioTracks: 2 })) : [] }));
    off.dispatch(off.document.body, 'viewshow');
    await off.advance(100);
    assert.equal(menuAsks(off).length, 1, 'not again within the minute');
    await off.advance(60 * 1000);
    off.dispatch(off.document.body, 'viewshow');
    await off.advance(100);
    assert.equal(menuAsks(off).length, 2);
    const onSheet = await menuOf(off, node);
    assert.equal(rows(onSheet.scroller).includes(ENTRY), true);
    await closeSheet(off, onSheet);

    // Another user signs in without a reload: asked for anew, as that user.
    off.respond('GET', '/TrackNames/Items/Menu', Object.assign({}, MENU, { EnableContextMenu: false }));
    off.clientState.userId = 'admin-2';
    off.dispatch(off.document.body, 'viewshow');
    await off.advance(100);
    assert.equal(menuAsks(off).slice(-1)[0].userId, 'admin-2');
    const otherSheet = await menuOf(off, node);
    assert.equal(rows(otherSheet.scroller).includes(ENTRY), false);
});

test('eligibility: menus within 50 ms are one request; a video with no audio track or a .strm loses the entry; kept 5 minutes', { skip }, async () => {
    const page = await start({
        eligibility: (ids) => ids.map((id) => id === OTHER
            ? { ItemId: id, Eligible: false, Code: 'Shortcut', Reason: 'A .strm file or another shortcut has no audio tracks of its own to rename.' }
            : (id === SILENT ? { ItemId: id, Eligible: false, Code: 'NoAudio', Reason: 'The file has no audio track.' } : { ItemId: MOVIE_DASHED, Eligible: true, AudioTracks: 3 }))
    });
    const movie = card(page, MOVIE);
    const other = card(page, OTHER);
    const silent = card(page, SILENT);
    itemsContainer(page, [movie, other, silent]);

    for (const node of [movie, other, silent]) {
        const sheet = await menuOf(page, node);
        assert.equal(rows(sheet.scroller).includes(ENTRY), true, 'not known yet: the dialog would say');
        await closeSheet(page, sheet);
    }

    await page.advance(60);
    assert.deepEqual(menuAsks(page).slice(1).map((e) => e.query.ids.split(',').length), [3]);

    const seen = {};
    for (const [name, node] of [['movie', movie], ['other', other], ['silent', silent]]) {
        const sheet = await menuOf(page, node);
        seen[name] = rows(sheet.scroller).includes(ENTRY);
        await closeSheet(page, sheet);
    }

    assert.deepEqual(seen, { movie: true, other: false, silent: false }, 'the answer with dashes is the card\'s id without');
    await page.advance(100);
    assert.equal(menuAsks(page).length, 2, 'kept: not asked again');

    await page.advance(5 * 60 * 1000);
    const sheet = await menuOf(page, other);
    assert.equal(rows(sheet.scroller).includes(ENTRY), true, 'five minutes on, unknown again');
    await page.advance(60);
    assert.equal(menuAsks(page).slice(-1)[0].query.ids, OTHER);
});

test('the details page: its item asked about on viewshow; the entry follows the answer, else "Media info"; More missing is reported once', { skip }, async () => {
    const page = await start({ eligibility: (ids) => ids.map((id) => ({ ItemId: id, Eligible: id === MOVIE, Code: id === MOVIE ? null : 'NoAudio' })) });
    const details = detailsPage(page, MOVIE);
    await page.advance(100);
    assert.deepEqual(menuAsks(page).slice(1).map((e) => e.query.ids), [MOVIE], 'one request on viewshow');

    page.dispatch(details.more, 'click');
    let sheet = openSheet(page, ITEM_MENU.filter((c) => c !== 'moremediainfo'));
    await page.flush();
    assert.equal(rows(sheet.scroller).includes(ENTRY), true, 'the answer decides, not "Media info"');
    await closeSheet(page, sheet);

    detailsPage(page, OTHER);
    await page.advance(100);
    page.dispatch(page.document.querySelectorAll('.btnMoreCommands')[1], 'click');
    sheet = openSheet(page, ITEM_MENU);
    await page.flush();
    assert.equal(rows(sheet.scroller).includes(ENTRY), false, 'no audio track: no entry, even with "Media info"');
    await closeSheet(page, sheet);

    // Before an answer: "Media info" decides; a series page's sheet has none.
    const waiting = await start();
    waiting.respond('GET', '/TrackNames/Items/Menu', null, 0, { hang: true });
    const third = detailsPage(waiting, MOVIE);
    await waiting.advance(100);
    waiting.dispatch(third.more, 'click');
    sheet = openSheet(waiting, ITEM_MENU);
    await waiting.flush();
    assert.equal(rows(sheet.scroller).includes(ENTRY), true);
    await closeSheet(waiting, sheet);
    waiting.dispatch(third.more, 'click');
    sheet = openSheet(waiting, SERIES_MENU);
    await waiting.flush();
    assert.equal(rows(sheet.scroller).includes(ENTRY), false);

    // A details page without its More button: warned and reported once.
    const missing = await start();
    const view = detailsPage(missing, MOVIE, false).view;
    missing.dispatch(view, 'viewshow');
    await missing.advance(4500);
    assert.equal(missing.warnings.filter((w) => w.includes('"kit.detailsMoreButton" missing on menus')).length, 1);
    await missing.advance(11 * 60 * 1000);
    assert.deepEqual(fetches(missing, 'POST', '/TrackNames/Diagnostics/ClientHealth').map((e) => plain(e.body.Missing)), [[{ Anchor: 'kit.detailsMoreButton', View: 'menus', Count: 1 }]]);
});

// ----------------------------------------------------------------------------------------------- the dialog

test('the dialog: opened after the sheet closed; a row per track with what Jellyfin shows now, its facts and the file\'s own name', { skip }, async () => {
    const { page, dialog } = await openDialog();
    assert.deepEqual(page.dialogs.slice(0, 2), [['create', { size: 'small', removeOnClose: true, scrollY: false, autoFocus: false }], ['open']]);
    assert.equal(text(dialog.querySelector('.formDialogHeader h3')), 'Rename audio tracks');
    assert.equal(fetches(page, 'GET', '/TrackNames/Items/' + MOVIE + '/Tracks').length, 1);
    assert.equal(fetches(page, 'GET', '/Items/' + MOVIE)[0].query.userId, 'admin-1');
    assert.equal(text(dialog.querySelector('.jftn-rename-item')), 'Gladiator');
    assert.equal(text(dialog.querySelector('.jftn-rename-file')), 'Gladiator (2000).mkv');

    const list = trackRows(dialog);
    assert.equal(list.length, 3);
    assert.deepEqual(list.map((r) => text(r.querySelector('.jftn-rename-number'))), ['1', '2', '3']);
    assert.deepEqual(list.map((r) => text(r.querySelector('.jftn-rename-now-text'))), [
        'English - Dolby Digital - 5.1 - Default', 'ENG - DOLBY - English - Stereo', 'Commentary with Russell Crowe - English - Stereo'
    ], 'what jellyfin-web shows, by stream index');
    assert.equal(list[0].querySelector('.jftn-rename-now-text').tagName, 'BDI');
    assert.equal(text(list[1].querySelector('.jftn-rename-sr')), 'Track 2 now shows: ');
    assert.deepEqual(list.map((r) => text(r.querySelector('.jftn-rename-facts'))), ['English · AC3 · 5.1', 'English · AC3 · 2.0', 'English · AC3 · 2.0']);
    assert.equal(list[0].querySelector('.jftn-rename-file-name'), null);
    assert.equal(text(list[2].querySelector('.jftn-rename-file-name')), 'In the file: ENG - DOLBY', 'a kept name shows the file\'s own');

    // The name boxes: empty for a track without a kept name, the kept name otherwise; Reset only for a kept name.
    assert.deepEqual(list.map((r) => r.querySelector('input.jftn-rename-name').value), ['', '', 'Commentary with Russell Crowe']);
    assert.deepEqual(list.map((r) => r.querySelector('select.jftn-rename-kind').value), ['', '', 'commentary']);
    assert.deepEqual(list.map((r) => !!r.querySelector('.jftn-rename-reset')), [false, false, true]);
    assert.deepEqual(list[1].querySelector('select.jftn-rename-kind').querySelectorAll('option').map(text), ['No kind', 'Commentary', 'Audio description', 'Isolated score']);
    const input = list[1].querySelector('input.jftn-rename-name');
    assert.equal(dialog.querySelector('label[for="' + input.id + '"]').textContent, 'New name');

    // No "Find names with AI" yet: its place is there, hidden.
    assert.equal(isHidden(dialog.querySelector('.jftn-rename-tools')), true);
    assert.equal(text(save(dialog)), 'Save');
    assert.equal(text(cancel(dialog)), 'Cancel');
    const footer = dialog.querySelector('.jftn-rename-footer');
    assert.equal(footer.parentNode, dialog, 'the footer is in the dialog itself, below the scrolling content');
    assert.equal(page.document.activeElement, list[0].querySelector('input.jftn-rename-name'), 'the focus starts on the first name box');
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('without the item as jellyfin-web reads it, the dialog writes what Jellyfin shows itself', { skip }, async () => {
    const { dialog } = await openDialog({ native: null, nativeStatus: 500 });
    assert.deepEqual(trackRows(dialog).map((r) => text(r.querySelector('.jftn-rename-now-text'))), [
        'English - AC3 - 5.1 - Default', 'ENG - DOLBY - English - AC3 - 2.0', 'Commentary with Russell Crowe - English - AC3 - 2.0'
    ]);
});

test('Commentary fills the box from NamePattern ("Commentary" with no people known) and sets the kind; any pattern', { skip }, async () => {
    const cases = [
        ['Commentary with {people}', 'Commentary'],
        ['Audiokommentar mit {people}', 'Audiokommentar'],
        ['{people}: commentary', 'commentary'],
        ['Director\'s commentary', 'Director\'s commentary'],
        ['With {people}', 'With'],
        ['{people}', 'Commentary']
    ];
    for (const [pattern, expected] of cases) {
        const { page, dialog } = await openDialog({ menu: { NamePattern: pattern } });
        const row = rowOf(dialog, 2);
        await click(page, row.querySelector('.jftn-rename-commentary'), 0);
        assert.equal(row.querySelector('input.jftn-rename-name').value, expected, pattern);
        assert.equal(row.querySelector('select.jftn-rename-kind').value, 'commentary');
        assert.equal(page.document.activeElement, row.querySelector('input.jftn-rename-name'));
    }
});

test('save shows the preview first (old → new per track), Back keeps what was typed, then one POST and the resets; the dialog closes with a toast', { skip }, async () => {
    const { page, dialog } = await openDialog();
    const two = rowOf(dialog, 2);
    const three = rowOf(dialog, 3);
    type(page, two.querySelector('input.jftn-rename-name'), '  Commentary with Ridley Scott ');
    choose(page, two.querySelector('select.jftn-rename-kind'), 'commentary');
    await click(page, three.querySelector('.jftn-rename-reset'));
    assert.equal(text(three.querySelector('.jftn-rename-reset')), 'Keep the name');
    assert.equal(three.querySelector('.jftn-rename-reset').getAttribute('aria-pressed'), 'true');
    assert.equal(three.querySelector('input.jftn-rename-name').disabled, true);
    assert.equal(text(three.querySelector('.jftn-rename-pending')), 'Goes back to the file\'s own name: ENG - DOLBY');

    await click(page, save(dialog));
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 0, 'nothing is saved before the preview');
    const preview = dialog.querySelector('.jftn-rename-preview');
    assert.equal(isHidden(preview), false);
    assert.equal(isHidden(dialog.querySelector('.jftn-rename-content')), true);
    assert.equal(text(preview.querySelector('h4')), 'Save these 2 changes?');
    assert.deepEqual(preview.querySelectorAll('li.jftn-rename-change').map(text), [
        'Track 2: ENG - DOLBY → Commentary with Ridley Scott (Commentary)',
        'Track 3: Commentary with Russell Crowe → ENG - DOLBY (the file\'s own name)'
    ]);
    assert.equal(text(preview.querySelector('.jftn-rename-preview-note')), 'The names are kept in Jellyfin and shown by every app; the file isn\'t changed.');
    assert.deepEqual([text(cancel(dialog)), text(save(dialog))], ['Back', 'Save changes']);
    assert.equal(page.document.activeElement, save(dialog));

    // Back: the rows as they were.
    await click(page, cancel(dialog));
    assert.equal(isHidden(preview), true);
    assert.equal(two.querySelector('input.jftn-rename-name').value, '  Commentary with Ridley Scott ');
    assert.equal(three.querySelector('.jftn-rename-reset').getAttribute('aria-pressed'), 'true');

    await click(page, save(dialog));
    await click(page, save(dialog), 100);
    const posts = fetches(page, 'POST', '/TrackNames/Items/' + MOVIE + '/Tracks');
    assert.equal(posts.length, 1);
    assert.deepEqual(plain(posts[0].body), { Tracks: [{ AudioPosition: 2, Name: 'Commentary with Ridley Scott', Kind: 'commentary', Target: 'jellyfin' }] });
    assert.deepEqual(fetches(page, 'DELETE', /\/Tracks\/\d+$/).map((e) => e.path), ['/TrackNames/Items/' + MOVIE + '/Tracks/3']);
    assert.ok(posts[0].t <= fetches(page, 'DELETE', /\/Tracks\/\d+$/)[0].t, 'the names first');
    await page.advance(100);
    assert.equal(page.document.querySelector('.jftn-rename-panel'), null, 'closed');
    assert.equal(text(page.document.querySelector('.jftn-toast')), 'Saved the changes to 2 tracks.');
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('nothing to save says so; a kind needs a name; a name over 120 characters is stopped before it is sent', { skip }, async () => {
    const { page, dialog } = await openDialog();
    await click(page, save(dialog));
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Nothing to save: type a name, or press Commentary or Reset.');
    assert.equal(isHidden(dialog.querySelector('.jftn-rename-preview')), true);

    // A kept name typed again unchanged is no change either.
    const three = rowOf(dialog, 3);
    type(page, three.querySelector('input.jftn-rename-name'), 'Commentary with Russell Crowe');
    await click(page, save(dialog));
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Nothing to save: type a name, or press Commentary or Reset.');

    const two = rowOf(dialog, 2);
    choose(page, two.querySelector('select.jftn-rename-kind'), 'audio-description');
    await click(page, save(dialog));
    assert.equal(text(two.querySelector('.jftn-rename-track-error')), 'Type a name for this kind, or press Commentary.');
    assert.equal(two.querySelector('input.jftn-rename-name').getAttribute('aria-invalid'), 'true');
    assert.equal(page.document.activeElement, two.querySelector('input.jftn-rename-name'));

    type(page, two.querySelector('input.jftn-rename-name'), 'x'.repeat(121));
    assert.equal(text(two.querySelector('.jftn-rename-track-error')), '', 'typing clears the row\'s error');
    await click(page, save(dialog));
    assert.equal(text(two.querySelector('.jftn-rename-track-error')), 'A name can be 120 characters at most.');
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 0);
});

test('a set-aside name: its reason in words, the file\'s name shown, Use this name again; a track gone from the file can only be reset', { skip }, async () => {
    const { page, dialog } = await openDialog({
        tracks: () => tracks({
            Tracks: [
                track({ AudioPosition: 1, StreamIndex: 1, IsDefault: true }),
                track({ AudioPosition: 2, StreamIndex: 2, Channels: 2, Title: 'Director', FileTitle: 'Director', Name: 'Commentary with Ridley Scott', Kind: 'commentary', State: 'Stale', StaleReason: 'FileNamed', StaleDetail: 'The file calls it "Director".' }),
                track({ AudioPosition: 4, InFile: false, StreamIndex: null, Codec: null, Channels: null, Language: null, Name: 'Isolated score', Kind: 'isolated-score', State: 'Stale', StaleReason: 'TrackChanged' })
            ]
        })
    });
    const two = rowOf(dialog, 2);
    const stale = two.querySelector('.jftn-rename-stale');
    assert.equal(text(stale.querySelector('.jftn-rename-stale-title')), 'Set aside: Commentary with Ridley Scott');
    assert.equal(text(stale.querySelector('.jftn-rename-stale-text')), 'The file now gives this track a name of its own. (' + iso('The file calls it "Director".') + ')');
    assert.equal(two.querySelector('input.jftn-rename-name').value, '', 'the box starts empty: Jellyfin shows the file\'s name');
    await click(page, stale.querySelector('.jftn-rename-use-again'), 0);
    assert.equal(two.querySelector('input.jftn-rename-name').value, 'Commentary with Ridley Scott');
    assert.equal(two.querySelector('select.jftn-rename-kind').value, 'commentary');

    const gone = rowOf(dialog, 4);
    assert.ok(gone.classList.contains('jftn-rename-track-gone'));
    assert.equal(text(gone.querySelector('.jftn-rename-now')), 'Track 4 isn\'t in the file any more.');
    assert.equal(gone.querySelector('input'), null);
    await click(page, gone.querySelector('.jftn-rename-reset'));
    assert.equal(text(gone.querySelector('.jftn-rename-pending')), 'Its kept name will be forgotten.');

    await click(page, save(dialog));
    assert.deepEqual(dialog.querySelectorAll('li.jftn-rename-change').map(text), [
        'Track 2: Director → Commentary with Ridley Scott (Commentary)',
        'Track 4: Isolated score → no name (the kept name is forgotten)'
    ]);
    await click(page, save(dialog), 100);
    assert.deepEqual(fetches(page, 'DELETE', /\/Tracks\/\d+$/).map((e) => e.path), ['/TrackNames/Items/' + MOVIE + '/Tracks/4']);
    await page.advance(100);
    assert.equal(text(page.document.querySelector('.jftn-toast')), 'Saved the changes to 2 tracks.');
});

test('the other stale reasons have their own words', { skip }, async () => {
    for (const [reason, words] of [['TrackChanged', 'The file changed and this track isn\'t the one that was renamed.'], ['Ambiguous', 'The file changed and another track looks the same, so Track Names can\'t tell which one was renamed.']]) {
        const { dialog } = await openDialog({
            tracks: () => tracks({ Tracks: [track({ AudioPosition: 1, StreamIndex: 1, Title: 'ENG', FileTitle: 'ENG', Name: 'Commentary', State: 'Stale', StaleReason: reason })] })
        });
        assert.equal(text(dialog.querySelector('.jftn-rename-stale-text')), words);
    }
});

test('a refused name (400) is shown next to its track, in the server\'s words without the track number and with no code', { skip }, async () => {
    const { page, dialog } = await openDialog();
    page.respond('POST', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, { title: 'Bad Request', status: 400, detail: 'Track 2: a name can\'t hold "/" (it would be a folder on some systems).' }, 400);
    const two = rowOf(dialog, 2);
    type(page, two.querySelector('input.jftn-rename-name'), 'AC/DC');
    await click(page, save(dialog));
    await click(page, save(dialog), 100);
    assert.equal(isHidden(dialog.querySelector('.jftn-rename-preview')), true, 'back to the rows');
    assert.equal(text(two.querySelector('.jftn-rename-track-error')), 'A name can\'t hold "/" (it would be a folder on some systems).');
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Track 2\'s name can\'t be saved; the track says why.');
    assert.equal(two.querySelector('input.jftn-rename-name').value, 'AC/DC', 'what was typed stays');
    await page.advance(10);
    assert.equal(page.document.activeElement, two.querySelector('input.jftn-rename-name'));
    assertNoCode(dialog);

    // A 400 for no track in particular: at the top.
    page.respond('POST', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, { title: 'Bad Request', status: 400, detail: 'Track Names can\'t keep track names for a .strm file or another shortcut.' }, 400);
    await click(page, save(dialog));
    await click(page, save(dialog), 100);
    assert.equal(text(dialog.querySelector('.jftn-rename-message .jftn-rename-error-title')), 'That can\'t be saved');
    assert.equal(text(dialog.querySelector('.jftn-rename-message .jftn-rename-error-detail')), iso('Track Names can\'t keep track names for a .strm file or another shortcut.'));
    assert.equal(dialog.querySelector('.jftn-rename-message .jftn-rename-retry'), null);
    assertNoCode(dialog);
});

test('409 says the tracks changed and Try again reads them anew; 503 says names can\'t be saved now and Try again previews again; never a code', { skip }, async () => {
    const { page, dialog } = await openDialog();
    page.respond('POST', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, { title: 'Conflict', status: 409, detail: 'The file changed since its tracks were read. Look at them again.' }, 409);
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    await click(page, save(dialog), 100);
    const message = dialog.querySelector('.jftn-rename-message');
    assert.equal(text(message.querySelector('.jftn-rename-error-title')), 'The tracks changed meanwhile');
    assert.equal(text(message.querySelector('.jftn-rename-error-detail')), iso('The file changed since its tracks were read. Look at them again.'));
    assertNoCode(dialog);
    const reads = fetches(page, 'GET', /\/Tracks$/).length;
    await click(page, message.querySelector('.jftn-rename-retry'), 100);
    assert.equal(fetches(page, 'GET', /\/Tracks$/).length, reads + 1, 'read again');
    assert.equal(text(message), '');

    page.respond('POST', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, { title: 'Service Unavailable', status: 503, detail: 'Track Names\'s names file can\'t be written; the server\'s log says why.' }, 503);
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    await click(page, save(dialog), 100);
    assert.equal(text(message.querySelector('.jftn-rename-error-title')), 'Track Names can\'t save names right now');
    assertNoCode(dialog);
    await click(page, message.querySelector('.jftn-rename-retry'));
    assert.equal(isHidden(dialog.querySelector('.jftn-rename-preview')), false, 'the same preview again');
    assert.equal(text(dialog.querySelector('li.jftn-rename-change')), 'Track 2: ENG - DOLBY → Commentary');
});

test('a reset that fails after the names were saved: the tracks as they are now, and why at the top', { skip }, async () => {
    const { page, dialog } = await openDialog();
    page.respond('DELETE', /^\/TrackNames\/Items\/[^/]+\/Tracks\/\d+$/, { title: 'Service Unavailable', status: 503, detail: 'The names file is read-only.' }, 503);
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, rowOf(dialog, 3).querySelector('.jftn-rename-reset'));
    await click(page, save(dialog));
    await click(page, save(dialog), 200);
    assert.ok(page.document.querySelector('.jftn-rename-panel'), 'still open');
    assert.equal(text(dialog.querySelector('.jftn-rename-message .jftn-rename-error-title')), 'The other changes were saved, but track 3 couldn\'t be reset.');
    assert.equal(text(dialog.querySelector('.jftn-rename-message .jftn-rename-error-detail')), 'Track Names can\'t save names right now: ' + iso('The names file is read-only.'));
    assert.equal(trackRows(dialog).length, 3, 'the rows again');
    assertNoCode(dialog);
});

test('loading: a 404 has no Try again and only Close; a network failure has Try again; neither shows a code', { skip }, async () => {
    const gone = await openDialog({ tracks: () => ({ title: 'Not Found', status: 404, detail: 'There is no such item.' }) });
    gone.page.respond('GET', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, { title: 'Not Found', status: 404, detail: 'There is no such item.' }, 404);
    // Opened again on the 404.
    gone.page.dispatch(cancel(gone.dialog), 'click');
    await gone.page.advance(100);
    const sheet = await menuOf(gone.page, gone.movie);
    gone.page.dispatch(sheet.scroller.querySelector('[data-id="' + ENTRY + '"]'), 'click');
    await gone.page.advance(200);
    const dialog = gone.page.document.querySelector('.jftn-rename-panel');
    assert.equal(text(dialog.querySelector('.jftn-rename-error-title')), 'This item isn\'t in the library any more');
    assert.equal(dialog.querySelector('.jftn-rename-retry'), null);
    assert.equal(isHidden(save(dialog)), true);
    assert.equal(text(cancel(dialog)), 'Close');
    assertNoCode(dialog);
    await closeSheet(gone.page, sheet);
    // Known now: the item's menu has no entry any more.
    const again = await menuOf(gone.page, gone.movie);
    assert.equal(rows(again.scroller).includes(ENTRY), false);

    const page = await start();
    page.respond('GET', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, null, 0, { networkError: true });
    const movie = card(page, MOVIE);
    itemsContainer(page, [movie]);
    const menu = await menuOf(page, movie);
    page.dispatch(menu.scroller.querySelector('[data-id="' + ENTRY + '"]'), 'click');
    await page.advance(200);
    const failed = page.document.querySelector('.jftn-rename-panel');
    assert.equal(text(failed.querySelector('.jftn-rename-error-title')), 'The server can\'t be reached');
    const retry = failed.querySelector('.jftn-rename-retry');
    assert.equal(page.document.activeElement, retry, 'the focus goes to Try again');
    page.respond('GET', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, () => tracks());
    await click(page, retry, 100);
    assert.equal(trackRows(failed).length, 3);
});

test('where to save: in Jellyfin only by default; for an MKV a write can\'t go into now, "Also in the file" can\'t be chosen, with the refusals in words', { skip }, async () => {
    const refusals = [
        { Code: 'Playing', Text: 'Someone is playing this file; a name can be written once it stops.' },
        { Code: 'HardLinked', Text: 'The file has 2 hard links: the same file is also under another name.' }
    ];
    const { page, dialog } = await openDialog({ tracks: () => tracks({ FileWrite: Object.assign(tracks().FileWrite, { Available: false, Refusals: refusals }) }) });
    const where = dialog.querySelector('fieldset.jftn-rename-where');
    assert.equal(text(where.querySelector('legend')), 'Where to save');
    const jellyfin = where.querySelector('input.jftn-rename-where-jellyfin');
    const fileOption = where.querySelector('input.jftn-rename-where-file');
    assert.equal(jellyfin.checked, true);
    assert.equal(fileOption.disabled, true);
    assert.equal(fileOption.getAttribute('name'), jellyfin.getAttribute('name'), 'one choice');
    assert.ok(text(where).includes('Also in the file'));
    assert.ok(!text(where).includes('later version'));
    assert.ok(text(where).includes('An MKV is changed in place with MKVToolNix 96.0, in a moment.'));
    assert.equal(text(where.querySelector('.jftn-rename-refusals-title')), 'Right now a name couldn\'t be written into this file:');
    assert.deepEqual(where.querySelectorAll('.jftn-rename-refusal-list li').map((li) => [li.getAttribute('data-code'), text(li)]), refusals.map((r) => [r.Code, iso(r.Text)]));

    // Even when it is clicked, the names are kept in Jellyfin.
    fileOption.checked = true;
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    assert.equal(text(dialog.querySelector('.jftn-rename-preview-note')), 'The names are kept in Jellyfin and shown by every app; the file isn\'t changed.');
    await click(page, save(dialog), 100);
    assert.equal(fetches(page, 'POST', /\/Tracks$/)[0].body.Tracks[0].Target, 'jellyfin');
});

// A file job as the server sends it.
function job(overrides) {
    return Object.assign({
        Id: 'job-1', Kind: 'write', ItemId: MOVIE, ItemName: 'Gladiator', Path: 'C:\\media\\Gladiator.mkv', State: 'Queued', Finished: false,
        Written: false, Outcome: null, Message: null, Refusals: [], Tracks: [{ AudioPosition: 2, Name: 'Commentary', OldName: null, Kind: null, CommentaryFlag: null }],
        CreatedUtc: '2026-12-07T10:00:00Z', StartedUtc: null, FinishedUtc: null, Recovered: false, UndoOf: null, HistoryIds: []
    }, overrides || {});
}

test('into the file: the names go to the server as a file job; the dialog says where it is, then closes with a toast', { skip }, async () => {
    const steps = [job({ State: 'Writing' }), job({ State: 'Refreshing', Written: true }), job({ State: 'Done', Finished: true, Written: true, Outcome: 'Written', Message: 'The names are in the file, and Jellyfin shows them.' })];
    const { page, dialog } = await openDialog({ save: () => Object.assign(tracks(), { FileJob: job() }) });
    page.respond('GET', '/TrackNames/Jobs/job-1', () => steps.length > 1 ? steps.shift() : steps[0]);
    const where = dialog.querySelector('fieldset.jftn-rename-where');
    const fileOption = where.querySelector('input.jftn-rename-where-file');
    assert.equal(fileOption.disabled, false);
    assert.ok(!text(where).includes('later version'));
    fileOption.checked = true;
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    assert.ok(text(dialog.querySelector('.jftn-rename-preview-note')).startsWith('The names are written into the file with MKVToolNix'));
    await click(page, save(dialog), 50);
    const post = fetches(page, 'POST', /\/Tracks$/)[0];
    assert.deepEqual(post.body.Tracks, [{ AudioPosition: 2, Name: 'Commentary', Kind: null, Target: 'file' }]);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Waiting its turn (one write at a time)…');
    await page.advance(1100);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Writing into the file…');
    await page.advance(1100);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Showing the new names in Jellyfin…');
    await page.advance(1100);
    assert.equal(page.document.querySelector('.jftn-rename-panel'), null, 'closed');
    assert.equal(text(page.document.querySelector('.jftn-toast')), 'Wrote the name into the file.');
});

test('into the file: a refused or restored write says why, with the tracks read again; a 409 before the job is shown as an error', { skip }, async () => {
    const refused = await openDialog({ save: () => Object.assign(tracks(), { FileJob: job() }) });
    refused.page.respond('GET', '/TrackNames/Jobs/job-1', job({ State: 'Failed', Finished: true, Outcome: 'Restored', Message: 'The write didn\'t check out (mkvpropedit failed); the file was put back as it was, byte for byte. Nothing was changed.' }));
    refused.dialog.querySelector('input.jftn-rename-where-file').checked = true;
    type(refused.page, rowOf(refused.dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(refused.page, save(refused.dialog));
    await click(refused.page, save(refused.dialog), 50);
    await refused.page.advance(1500);
    const error = refused.dialog.querySelector('.jftn-rename-message .jftn-rename-error');
    assert.equal(error.getAttribute('data-outcome'), 'Restored');
    assert.equal(text(error.querySelector('.jftn-rename-error-title')), 'The name wasn\'t written: the file was put back as it was.');
    assert.ok(text(error.querySelector('.jftn-rename-error-detail')).includes('byte for byte'));
    assert.equal(trackRows(refused.dialog).length, 3, 'the tracks read again');

    const playing = await openDialog();
    playing.page.respond('POST', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, { title: 'Conflict', status: 409, code: 'Playing', detail: 'It is playing in a session; its file can\'t be written while it plays.' }, 409);
    playing.dialog.querySelector('input.jftn-rename-where-file').checked = true;
    type(playing.page, rowOf(playing.dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(playing.page, save(playing.dialog));
    await click(playing.page, save(playing.dialog), 100);
    assert.equal(text(playing.dialog.querySelector('.jftn-rename-message .jftn-rename-error-detail')), iso('It is playing in a session; its file can\'t be written while it plays.'));
});

test('into the file: a job still running after five minutes is left to History; the dialog says so and stops asking', { skip }, async () => {
    const { page, dialog } = await openDialog({ save: () => Object.assign(tracks(), { FileJob: job() }) });
    page.respond('GET', '/TrackNames/Jobs/job-1', job({ State: 'Restoring' }));
    dialog.querySelector('input.jftn-rename-where-file').checked = true;
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    await click(page, save(dialog), 50);
    await page.advance(4 * 60 * 1000);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'The write didn\'t check out; putting the file back…');
    assert.equal(dialog.querySelector('.jftn-rename-message .jftn-rename-error'), null);
    await page.advance(62 * 1000);
    const error = dialog.querySelector('.jftn-rename-message .jftn-rename-error');
    assert.ok(text(error).startsWith('The write into the file is still running.'), text(error));
    assert.ok(text(error).includes('History tab (or Diagnostics)'));
    const asked = fetches(page, 'GET', /\/TrackNames\/Jobs\/job-1$/).length;
    await page.advance(10 * 1000);
    assert.equal(fetches(page, 'GET', /\/TrackNames\/Jobs\/job-1$/).length, asked, 'no more requests');
});

test('into the file: a write already running is said, and the option waits for it; an MP4 can be chosen', { skip }, async () => {
    const running = await openDialog({ tracks: () => tracks({ FileJob: job({ State: 'Writing' }) }) });
    const where = running.dialog.querySelector('fieldset.jftn-rename-where');
    assert.equal(where.querySelector('input.jftn-rename-where-file').disabled, true);
    assert.equal(text(where.querySelector('.jftn-rename-where-running')), 'A write into this file is running now; wait for it to end.');

    const mp4 = await openDialog({ tracks: () => tracks({ Container: 'mp4', FileWrite: { Container: 'mp4', Available: true, MkvToolNix: null, SizeBytes: 100, FreeBytes: 1e12, Refusals: [] } }) });
    const option = mp4.dialog.querySelector('input.jftn-rename-where-file');
    assert.equal(option.disabled, false);
    assert.ok(!text(mp4.dialog.querySelector('fieldset.jftn-rename-where')).includes('later version'));
    const m4v = await openDialog({ tracks: () => tracks({ Container: 'm4v', FileWrite: { Container: 'm4v', Available: false, MkvToolNix: null, SizeBytes: 100, FreeBytes: 100, Refusals: [{ Code: 'NotEnoughSpace', Text: 'Writing a name copies the file: its drive needs 1.0 GB free (the file\'s size, 1 % more and 1 GB to spare) and has 100 B.' }] } }) });
    assert.equal(m4v.dialog.querySelector('input.jftn-rename-where-file').disabled, true);
    assert.ok(text(m4v.dialog.querySelector('.jftn-rename-refusals')).includes('its drive needs 1.0 GB free'));
    assert.equal(text(m4v.dialog.querySelector('.jftn-rename-where-facts')), 'An MP4 is copied with the new name beside itself, the copy checked, then swapped in: that takes minutes for a large file.', 'the space said once, by the refusal');
});

test('into an MP4: the preview says the file is copied; the read\'s, the copy\'s and the check\'s progress with the time left, the swap, then the toast', { skip }, async () => {
    const mp4 = { Container: 'mp4' };
    const steps = [
        job(Object.assign({ State: 'Checking' }, mp4)),
        job(Object.assign({ State: 'Checking', Percent: 12, RemainingSeconds: 190, EstimatedSeconds: 400 }, mp4)),
        job(Object.assign({ State: 'Writing', Percent: 42, RemainingSeconds: 190, EstimatedSeconds: 400 }, mp4)),
        job(Object.assign({ State: 'Verifying', Percent: 10, RemainingSeconds: 20, EstimatedSeconds: 400 }, mp4)),
        job(Object.assign({ State: 'Swapping' }, mp4)),
        job(Object.assign({ State: 'Done', Finished: true, Written: true, Outcome: 'Written' }, mp4))
    ];
    const { page, dialog } = await openDialog({
        tracks: () => tracks({ Container: 'mp4', FileWrite: { Container: 'mp4', Available: true, MkvToolNix: null, SizeBytes: 100, FreeBytes: 1e12, EncoderTag: 'HandBrake 1.7.3 2024022300', Refusals: [] } }),
        save: () => Object.assign(tracks(), { FileJob: job(mp4) })
    });
    page.respond('GET', '/TrackNames/Jobs/job-1', () => steps.length > 1 ? steps.shift() : steps[0]);
    dialog.querySelector('input.jftn-rename-where-file').checked = true;
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    const note = text(dialog.querySelector('.jftn-rename-preview-note'));
    assert.ok(note.startsWith('The file is copied with the new names beside itself, the copy checked, then swapped in'), note);
    assert.ok(note.endsWith(' The file\'s "encoder" tag will say Lavf… (ffmpeg\'s own) instead of ⁨HandBrake 1.7.3 2024022300⁩.'), 'the one other change a copy makes: ' + note);
    await click(page, save(dialog), 50);
    await page.advance(1100);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Checking the file…', 'before the read');
    await page.advance(1100);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Reading the file through before the copy… 12 % (about 3 minutes left)');
    await page.advance(1100);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Copying the file with the new names… 42 % (about 3 minutes left)');
    await page.advance(1100);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Checking the copy… 10 % (under a minute left)');
    await page.advance(1100);
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Swapping the checked copy in…');
    await page.advance(1100);
    assert.equal(page.document.querySelector('.jftn-rename-panel'), null, 'closed');
    assert.equal(text(page.document.querySelector('.jftn-toast')), 'Wrote the name into the file.');
});

test('where to save: an MP4 says the space a copy needs; an AVI, a disc folder or a .strm says why only Jellyfin can keep its names', { skip }, async () => {
    const gib = 1024 * 1024 * 1024;
    const mp4 = await openDialog({ tracks: () => tracks({ Path: 'C:\\media\\Movies\\Gladiator (2000).mp4', Container: 'mp4', FileWrite: { Container: 'mp4', Available: true, MkvToolNix: null, SizeBytes: 10 * gib, FreeBytes: 50 * gib, NeededBytes: Math.ceil(10 * gib * 1.01) + gib, EstimateLowSeconds: 129, EstimateHighSeconds: 215, Refusals: [] } }) });
    const facts = text(mp4.dialog.querySelector('.jftn-rename-where-facts'));
    assert.equal(facts.indexOf('An MP4 is copied with the new name beside itself, the copy checked, then swapped in: for this file about 2 to 4 minutes.'), 0, facts);
    const small = await openDialog({ tracks: () => tracks({ Container: 'mp4', FileWrite: { Container: 'mp4', Available: true, MkvToolNix: null, SizeBytes: 100, FreeBytes: 50 * gib, EstimateLowSeconds: 1, EstimateHighSeconds: 1, Refusals: [] } }) });
    assert.ok(text(small.dialog.querySelector('.jftn-rename-where-facts')).includes('for this file under a minute'));
    assert.ok(/needs 11(\.\d+)? GB free on its drive \(50(\.0)? GB free now\)\.$/.test(facts), facts);
    assert.ok(mp4.dialog.querySelector('input.jftn-rename-where-file'));

    const avi = await openDialog({ tracks: () => tracks({ Container: 'avi', FileWrite: { Container: 'other', Available: false, MkvToolNix: null, SizeBytes: 100, FreeBytes: 100, Refusals: [] } }) });
    assert.equal(avi.dialog.querySelector('input.jftn-rename-where-file'), null);
    assert.equal(text(avi.dialog.querySelector('.jftn-rename-where-none')), 'Names can be written into MKV and MP4 files only; this file\'s are kept in Jellyfin.');

    const disc = await openDialog({ tracks: () => tracks({ FileWrite: { Container: 'mkv', Available: false, MkvToolNix: null, SizeBytes: null, FreeBytes: null, Refusals: [{ Code: 'DiscFolder', Text: 'A disc folder (BDMV, VIDEO_TS) has no file to write a name into.' }] } }) });
    assert.equal(disc.dialog.querySelector('input.jftn-rename-where-file'), null);
    assert.equal(text(disc.dialog.querySelector('.jftn-rename-where-none')), iso('A disc folder (BDMV, VIDEO_TS) has no file to write a name into.'));

    const strm = await openDialog({ tracks: () => tracks({ FileWrite: { Container: 'other', Available: false, Refusals: [{ Code: 'Shortcut', Text: 'A .strm file has no tracks of its own.' }] } }) });
    assert.equal(text(strm.dialog.querySelector('.jftn-rename-empty')), 'A .strm file or another shortcut has no audio tracks of its own to rename.');
    assert.equal(trackRows(strm.dialog).length, 0);
    assert.equal(isHidden(save(strm.dialog)), true);
    assert.equal(text(cancel(strm.dialog)), 'Close');

    const silent = await openDialog({ tracks: () => tracks({ Tracks: [] }) });
    assert.equal(text(silent.dialog.querySelector('.jftn-rename-empty')), 'This video has no audio tracks in its file, so there is nothing to rename.');
    assert.equal(isHidden(save(silent.dialog)), true);
});

test('names are text: markup and bidi controls in a name, the item or the file are shown, never obeyed', { skip }, async () => {
    const { dialog } = await openDialog({
        tracks: () => tracks({
            Name: '<b>Gladiator</b>',
            Path: 'C:\\media\\<img src=x>.mkv',
            Tracks: [track({ AudioPosition: 1, StreamIndex: 1, Title: '<img src=x onerror=alert(1)>', FileTitle: 'evil\u202Etxt.exe', Name: '<img src=x onerror=alert(1)>', State: 'Applied' })]
        }),
        native: null,
        nativeStatus: 500
    });
    assert.equal(text(dialog.querySelector('.jftn-rename-item')), '<b>Gladiator</b>');
    assert.equal(text(dialog.querySelector('.jftn-rename-file')), '<img src=x>.mkv');
    assert.equal(dialog.querySelector('b, i, img'), null);
    const row = rowOf(dialog, 1);
    assert.equal(row.querySelector('.jftn-rename-file-name bdi').textContent, 'evil\u202Etxt.exe');
    assert.equal(row.querySelector('input.jftn-rename-name').value, '<img src=x onerror=alert(1)>');
});

test('keys: Tab stays in the dialog, Escape closes it from a name box, and the focus goes back to the card\'s menu button', { skip }, async () => {
    const { page, dialog, movie } = await openDialog();
    let pageKeys = 0;
    page.document.addEventListener('keydown', () => pageKeys++, true);
    const last = save(dialog);
    last.focus();
    page.key(last, 'Tab');
    assert.ok(dialog.contains(page.document.activeElement), 'from the last control back into the dialog');
    assert.notEqual(page.document.activeElement, last);
    page.key(page.document.activeElement, 'Tab', { shiftKey: true });
    assert.equal(page.document.activeElement, last, 'Shift+Tab from the first to the last');
    assert.equal(pageKeys, 0, 'the page saw none of them');

    const input = rowOf(dialog, 2).querySelector('input.jftn-rename-name');
    input.focus();
    type(page, input, 'Half typed');
    const before = page.context.location.hash;
    page.key(input, 'Escape');
    await page.advance(100);
    assert.equal(page.document.querySelector('.jftn-rename-panel'), null, 'closed');
    assert.equal(page.context.location.hash, before);
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 0, 'nothing saved');
    assert.equal(page.document.activeElement, movie.menu, 'the focus is back on the card\'s menu button');

    // Opened from the details page's More, the focus goes back there; Back (the history pop) closes it too.
    const details = detailsPage(page, MOVIE);
    await page.advance(100);
    page.dispatch(details.more, 'click');
    const sheet = openSheet(page, ITEM_MENU);
    await page.flush();
    page.dispatch(sheet.scroller.querySelector('[data-id="' + ENTRY + '"]'), 'click');
    await page.advance(200);
    const second = page.document.querySelector('.jftn-rename-panel');
    assert.ok(second);
    // dialogHelper's history pop: the close event, then the dialog is taken away; the kit doesn't close it again.
    const closes = page.dialogs.filter((l) => l[0] === 'close').length;
    second.dispatchEvent(new page.Event('close', { bubbles: false }));
    second.parentNode.remove();
    await page.advance(100);
    assert.equal(page.dialogs.filter((l) => l[0] === 'close').length, closes, 'Back closed it; no second close');
    assert.equal(page.document.activeElement, details.more);
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

// ------------------------------------------------------------------------------------------------ the review's cases

test("a double click on Save shows the preview and saves nothing; a double click on Back never closes; a held Enter's repeats press nothing", { skip }, async () => {
    const { page, dialog } = await openDialog();
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    page.dispatch(save(dialog), 'click');
    await page.advance(120);
    page.dispatch(save(dialog), 'click');
    await page.advance(200);
    assert.equal(isHidden(dialog.querySelector('.jftn-rename-preview')), false, 'the preview');
    assert.equal(text(save(dialog)), 'Save changes');
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 0, "the double click's second click saved nothing");

    await page.advance(MODE_GUARD_MS);
    page.dispatch(cancel(dialog), 'click');
    await page.advance(100);
    page.dispatch(cancel(dialog), 'click');
    await page.advance(100);
    assert.ok(page.document.querySelector('.jftn-rename-panel'), "Back's double click went back to the rows and didn't close the dialog");
    assert.equal(text(cancel(dialog)), 'Cancel');

    // A held Enter: the first keydown presses the button as the browser does; its repeats are refused.
    assert.equal(page.key(save(dialog), 'Enter'), true, 'the first press is the browser');
    assert.equal(page.key(save(dialog), 'Enter', { repeat: true }), false, 'a repeat is prevented');
    assert.equal(page.key(cancel(dialog), ' ', { repeat: true }), false);

    // Slow clicks: the preview, then the save, once.
    await click(page, save(dialog));
    await click(page, save(dialog), 100);
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 1);
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('while a save runs nothing closes the dialog and a second "Save changes" sends nothing; closed by the browser\'s Back, a toast says how it went', { skip }, async () => {
    const { page, dialog } = await openDialog();
    page.respond('POST', /^\/TrackNames\/Items\/[^/]+\/Tracks$/, null, 200, { hang: true });
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    await click(page, save(dialog));
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), 'Saving…');
    assert.equal(save(dialog).getAttribute('aria-disabled'), 'true');
    assert.equal(cancel(dialog).getAttribute('aria-disabled'), 'true');
    await click(page, save(dialog));
    await click(page, cancel(dialog));
    page.key(save(dialog), 'Escape');
    page.dispatch(dialog.querySelector('.formDialogHeader button'), 'click');
    await page.advance(100);
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 1, 'one save');
    assert.ok(page.document.querySelector('.jftn-rename-panel'), 'still open');
    assert.equal(page.dialogs.filter((l) => l[0] === 'close').length, 0, 'never asked to close');

    // The browser's Back can't be refused: the save's end, a failure here (the request timed out), is a toast.
    dialog.dispatchEvent(new page.Event('close', { bubbles: false }));
    dialog.parentNode.remove();
    await page.advance(31000);
    const toast = text(page.document.querySelector('.jftn-toast'));
    assert.ok(toast && toast.indexOf("The names weren't saved. The server can't be reached") === 0, toast);
    assert.equal(page.errors.length, 0, page.errors.join('\n'));
});

test('a save that ends after the dialog was closed by Back still says it was saved', { skip }, async () => {
    const { page, dialog } = await openDialog();
    const fetch = page.context.fetch;
    page.context.fetch = (url, init) => new Promise((resolve) => page.context.setTimeout(() => resolve(fetch(url, init)), 500));
    type(page, rowOf(dialog, 2).querySelector('input.jftn-rename-name'), 'Commentary');
    await click(page, save(dialog));
    await click(page, save(dialog), 10);
    dialog.dispatchEvent(new page.Event('close', { bubbles: false }));
    dialog.parentNode.remove();
    await page.advance(1000);
    page.context.fetch = fetch;
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 1);
    assert.equal(text(page.document.querySelector('.jftn-toast')), 'Saved the change to 1 track.');
});

test("the file's own name typed: the kind waits and the row says why; the preview says no change or back to the file's name, and only that is sent", { skip }, async () => {
    const { page, dialog } = await openDialog();
    const two = rowOf(dialog, 2);
    const three = rowOf(dialog, 3);
    const twoKind = two.querySelector('select.jftn-rename-kind');
    choose(page, twoKind, 'commentary');
    // Trimmed as the server trims (.NET): spaces and U+0085 go; U+FEFF stays, so that name isn't the file's.
    type(page, two.querySelector('input.jftn-rename-name'), 'ENG - DOLBY' + String.fromCharCode(0xfeff));
    assert.equal(twoKind.disabled, false);
    assert.equal(isHidden(two.querySelector('.jftn-rename-same')), true);
    type(page, two.querySelector('input.jftn-rename-name'), String.fromCharCode(0x85) + '  ENG - DOLBY ');
    assert.equal(twoKind.disabled, true, 'the kind waits');
    assert.equal(isHidden(two.querySelector('.jftn-rename-same')), false);
    assert.equal(text(two.querySelector('.jftn-rename-same')), "That's the file's own name already, so nothing changes. A kind is only kept with a different name.");

    await click(page, save(dialog));
    assert.equal(text(dialog.querySelector('.jftn-rename-status')), "Nothing to save: the names typed are the file's own already.");
    assert.equal(isHidden(dialog.querySelector('.jftn-rename-preview')), true);

    type(page, three.querySelector('input.jftn-rename-name'), 'ENG - DOLBY');
    assert.equal(three.querySelector('select.jftn-rename-kind').disabled, true);
    assert.equal(text(three.querySelector('.jftn-rename-same')), "That's the file's own name: saving it forgets the kept name. A kind is only kept with a different name.");
    await click(page, save(dialog));
    const preview = dialog.querySelector('.jftn-rename-preview');
    assert.equal(text(preview.querySelector('h4')), 'Save this change?');
    assert.deepEqual(preview.querySelectorAll('li.jftn-rename-change').map(text), [
        "Track 2: ENG - DOLBY (no change: that's the file's own name already. A kind is only kept with a different name.)",
        "Track 3: Commentary with Russell Crowe → ENG - DOLBY (back to the file's own name; the kept name is forgotten. A kind is only kept with a different name.)"
    ]);
    await click(page, save(dialog), 100);
    const posts = fetches(page, 'POST', /\/Tracks$/);
    assert.equal(posts.length, 1);
    assert.deepEqual(plain(posts[0].body), { Tracks: [{ AudioPosition: 3, Name: 'ENG - DOLBY', Kind: null, Target: 'jellyfin' }] });
    await page.advance(100);
    assert.equal(text(page.document.querySelector('.jftn-toast')), 'Saved the change to 1 track.');

    // Back to another name, the kind is free again.
    const again = await openDialog();
    const box = rowOf(again.dialog, 2).querySelector('input.jftn-rename-name');
    type(again.page, box, 'ENG - DOLBY');
    type(again.page, box, 'ENG - DOLBY 2');
    assert.equal(rowOf(again.dialog, 2).querySelector('select.jftn-rename-kind').disabled, false);
});

test("the preview's old name is what Jellyfin shows now: a set-aside name's Reset reads as no change to what is shown", { skip }, async () => {
    const { page, dialog } = await openDialog({
        tracks: () => tracks({
            Tracks: [
                track({ AudioPosition: 1, StreamIndex: 1, IsDefault: true }),
                track({ AudioPosition: 2, StreamIndex: 2, Channels: 2, Title: 'Director', FileTitle: 'Director', Name: 'Commentary with Ridley Scott', Kind: 'commentary', State: 'Stale', StaleReason: 'FileNamed' }),
                track({ AudioPosition: 3, StreamIndex: 3, Channels: 2, Title: 'Commentary with Russell Crowe', FileTitle: null, Name: 'Commentary with Russell Crowe', Kind: 'commentary', State: 'Applied' })
            ]
        })
    });
    await click(page, rowOf(dialog, 2).querySelector('.jftn-rename-reset'));
    await click(page, rowOf(dialog, 3).querySelector('.jftn-rename-reset'));
    await click(page, save(dialog));
    assert.deepEqual(dialog.querySelectorAll('li.jftn-rename-change').map(text), [
        'Track 2: Director → Director (no change to what is shown: the set-aside name is forgotten)',
        "Track 3: Commentary with Russell Crowe → no name (the file's own name)"
    ]);
});

test('Commentary and Reset: Commentary does nothing to a row being reset, and a Reset after Commentary is a reset, not a name', { skip }, async () => {
    const { page, dialog } = await openDialog();
    const three = rowOf(dialog, 3);
    const input = three.querySelector('input.jftn-rename-name');
    const kind = three.querySelector('select.jftn-rename-kind');
    choose(page, kind, '');
    await click(page, three.querySelector('.jftn-rename-reset'));
    assert.equal(kind.disabled, true);
    await click(page, three.querySelector('.jftn-rename-commentary'));
    assert.equal(input.value, 'Commentary with Russell Crowe', 'unchanged');
    assert.equal(kind.value, '');

    await click(page, three.querySelector('.jftn-rename-reset'));
    assert.equal(kind.disabled, false, 'Keep the name frees the kind');
    await click(page, three.querySelector('.jftn-rename-commentary'));
    assert.equal(input.value, 'Commentary');
    assert.equal(kind.value, 'commentary');
    await click(page, three.querySelector('.jftn-rename-reset'));
    await click(page, save(dialog));
    assert.deepEqual(dialog.querySelectorAll('li.jftn-rename-change').map((li) => li.getAttribute('data-type')), ['reset']);
    await click(page, save(dialog), 100);
    assert.equal(fetches(page, 'POST', /\/Tracks$/).length, 0, 'no name sent');
    assert.deepEqual(fetches(page, 'DELETE', /\/Tracks\/\d+$/).map((e) => e.path), ['/TrackNames/Items/' + MOVIE + '/Tracks/3']);
});

test('a reset the server answers 404 for (the name is gone already) counts as done', { skip }, async () => {
    const { page, dialog } = await openDialog();
    page.respond('DELETE', /^\/TrackNames\/Items\/[^/]+\/Tracks\/\d+$/, { title: 'Not Found', status: 404, detail: 'Track 3 has no kept name.' }, 404);
    await click(page, rowOf(dialog, 3).querySelector('.jftn-rename-reset'));
    await click(page, save(dialog));
    await click(page, save(dialog), 200);
    assert.equal(page.document.querySelector('.jftn-rename-panel'), null, 'closed');
    assert.equal(text(page.document.querySelector('.jftn-toast')), 'Saved the change to 1 track.');
});

test("tracks are matched to jellyfin-web's streams by StreamIndex, not by their audio position, when an external subtitle shifts the indexes", { skip }, async () => {
    const shifted = {
        Id: MOVIE, Name: 'Gladiator', Type: 'Movie',
        MediaStreams: [
            { Type: 'Subtitle', Index: 0, IsExternal: true, DisplayTitle: 'English - SUBRIP - External' },
            { Type: 'Video', Index: 1, DisplayTitle: '1080p H264 SDR' },
            { Type: 'Audio', Index: 2, DisplayTitle: 'English - Dolby Digital - 5.1 - Default', Language: 'eng' },
            { Type: 'Audio', Index: 3, DisplayTitle: 'ENG - DOLBY - English - Stereo', Language: 'eng' },
            { Type: 'Audio', Index: 4, DisplayTitle: 'Commentary with Russell Crowe - English - Stereo', Language: 'eng' }
        ]
    };
    const { dialog } = await openDialog({
        native: shifted,
        tracks: () => tracks({ Tracks: tracks().Tracks.map((t) => Object.assign({}, t, { StreamIndex: t.StreamIndex + 1 })) })
    });
    assert.deepEqual(trackRows(dialog).map((li) => text(li.querySelector('.jftn-rename-now-text'))), [
        'English - Dolby Digital - 5.1 - Default',
        'ENG - DOLBY - English - Stereo',
        'Commentary with Russell Crowe - English - Stereo'
    ]);
});

test('eligibility: more than 100 items waiting are asked about in requests of 100 at most', { skip }, async () => {
    const page = await start();
    const cards = [];
    for (let i = 0; i < 101; i++) {
        cards.push(card(page, String(i).padStart(32, '0')));
    }

    itemsContainer(page, cards);
    const before = menuAsks(page).length;
    for (const node of cards) {
        page.dispatch(node.menu, 'click');
        const sheet = openSheet(page, ITEM_MENU);
        await page.flush();
        sheet.container.remove();
        await page.flush();
    }

    await page.advance(100);
    const asks = menuAsks(page).slice(before).map((e) => e.query.ids.split(',').length);
    assert.deepEqual(asks, [100, 1]);
});

test("the Dashboard page's way in: window.__jfkit.jftn.openRenameDialog opens the dialog for an administrator and calls onClose once", { skip }, async () => {
    const page = await start();
    const hook = page.context.__jfkit && page.context.__jfkit.jftn && page.context.__jfkit.jftn.openRenameDialog;
    assert.equal(typeof hook, 'function', 'the hook is there');

    assert.equal(await hook('not-an-id'), false, 'a bad id opens nothing');
    let closed = 0;
    const opened = hook(MOVIE_DASHED, { onClose: () => closed++ });
    await page.advance(200);
    assert.equal(await opened, true);
    const dialog = page.document.querySelector('.jftn-rename-panel');
    assert.ok(dialog, 'the dialog is open');
    assert.equal(fetches(page, 'GET', '/TrackNames/Items/' + MOVIE + '/Tracks').length, 1, 'its tracks were read');

    await click(page, cancel(dialog), 200);
    assert.equal(page.document.querySelector('.jftn-rename-panel'), null, 'closed');
    assert.equal(closed, 1, 'onClose was called once');
});

test('the Dashboard hook opens nothing for a viewer or on the TV layout', { skip }, async () => {
    const viewer = await start({ admin: false });
    assert.equal(await viewer.context.__jfkit.jftn.openRenameDialog(MOVIE), false);
    await viewer.advance(200);
    assert.equal(viewer.document.querySelector('.jftn-rename-panel'), null);

    const tv = await start({ tv: true });
    assert.equal(await tv.context.__jfkit.jftn.openRenameDialog(MOVIE), false);
    await tv.advance(200);
    assert.equal(tv.document.querySelector('.jftn-rename-panel'), null);
});
