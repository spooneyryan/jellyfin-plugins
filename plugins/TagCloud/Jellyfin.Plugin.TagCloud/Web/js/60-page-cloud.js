// The Tag Cloud page, #/jftc-cloud: the toolbar (source, scope, libraries, words, settings), the saved
// clouds, the cloud with its summary and narrowing, the selected word's titles, the held word's cloud of titles, and the
// read-only full-screen view (show=1; the view itself is 65-show-view.js). What the cloud counts lives in the hash
// (source, scope, libs, narrow, sel, cloud), so a reload, a deep link and Back show the same cloud; its look lives on
// this device (jftc:look) and in saved clouds.
// The titles list's sort and filters live on this device per user (jftc:titles:<user id>), the text typed in its
// filter box only as long as the list.

const TC_TITLES_PAGE = 50;
const TC_SPOTLIGHT_MAX = 200;
// While the index is being counted, the cloud asks again after TC_RETRY_MS, twice as long each time up to TC_RETRY_MAX_MS.
// After a Recount, the status is asked for as often until the count is done, for at most TC_RECOUNT_MAX_MS.
const TC_RETRY_MS = 3000;
const TC_RETRY_MAX_MS = 30000;
const TC_RECOUNT_MAX_MS = 10 * 60 * 1000;
// The server's code for a 503 while the first count of the index has failed: asking again won't help.
const TC_INDEX_FAILED = 'IndexFailed';
const TC_MAX_NARROW = 10;
const TC_WORDS_DEBOUNCE_MS = 250;
const TC_PEEK_WIDTH = 320;
const TC_PEOPLE = Object.freeze(['Actors', 'Directors', 'Writers']);

// The full-screen view open now, if any (it lives on document.body, above jellyfin-web's header and drawer).
let tcShowView = null;

function tcParamsOf(cloud, extra) {
    return Object.assign({
        source: cloud.source,
        scope: cloud.scope,
        libs: cloud.libraries.length ? cloud.libraries.join(',') : null,
        narrow: cloud.narrow.length ? JSON.stringify(cloud.narrow) : null,
        sel: cloud.selected || null,
        cloud: cloud.savedId || null
    }, extra || {});
}

function tcCloudFromParams(params, caps) {
    const sources = caps.Sources || [];
    let narrow = [];
    try {
        const parsed = params.narrow ? JSON.parse(params.narrow) : [];
        narrow = Array.isArray(parsed) ? parsed.filter(function (k) {
            return typeof k === 'string' && k;
        }).slice(0, TC_MAX_NARROW) : [];
    } catch (e) {
        narrow = [];
    }

    return {
        source: sources.indexOf(params.source) >= 0 ? params.source : (sources[0] || 'Tags'),
        scope: TC_SCOPES[params.scope] ? params.scope : 'Movies',
        libraries: params.libs ? String(params.libs).split(',').filter(Boolean) : [],
        narrow: narrow,
        selected: params.sel || null,
        savedId: params.cloud || null
    };
}

function tcStoredLook(caps) {
    const stored = kit.storage.get('look', null);
    const look = tcNormalizeLook(stored || TC_LOOK_DEFAULTS, caps.MaxWordsLimit);
    if (!stored && kit.layout.isTv()) {
        look.MaxWords = caps.TvMaxWordsDefault;
    }

    return look;
}

function tcDescribe(cloud, look, libraryNames) {
    const source = TC_SOURCES[cloud.source] || TC_SOURCES.Tags;
    const scope = TC_SCOPES[cloud.scope] || TC_SCOPES.Movies;
    let text = source.label + ' across ' + (cloud.scope === 'Both' ? 'movies and TV shows' : scope.many === 'shows' ? 'TV shows' : scope.many);
    if (libraryNames.length) {
        text += ' in ' + tcNameList(libraryNames);
    } else if (cloud.libraries.length) {
        text += ' in ' + tcCount(cloud.libraries.length, { one: 'library', many: 'libraries' });
    }

    if (cloud.narrow.length) {
        text += ', narrowed to ' + cloud.narrow.join(', ');
    }

    return text + ' · ' + look.MaxWords + ' words';
}

function tcSegmented(label, options, value, onPick) {
    return h('div', { class: 'jftc-seg', role: 'group', 'aria-label': label }, options.map(function (option) {
        return h('button', {
            type: 'button',
            class: 'jftc-seg-button' + (option.value === value ? ' jftc-seg-on' : ''),
            'aria-pressed': String(option.value === value),
            text: option.text,
            onclick: function () {
                if (option.value !== value) {
                    onPick(option.value);
                }
            }
        });
    }));
}

// ---- The page ------------------------------------------------------------------------------------------------------

async function renderTcPage(body, params, context) {
    body.append(kit.notice({ kind: 'info', text: 'Loading…' }));
    let caps;
    try {
        caps = await tcCapabilities();
    } catch (error) {
        if (!context.isCurrent()) {
            return;
        }

        body.textContent = '';
        body.append(kit.notice({ kind: 'error', text: error.message, action: { label: 'Retry', onClick: function () { context.reload(); } } }));
        return;
    }

    if (!context.isCurrent()) {
        return;
    }

    body.textContent = '';
    if (!caps.Sources || caps.Sources.length === 0) {
        body.append(kit.notice({ kind: 'empty', text: 'Every cloud is turned off by your server admin.' }));
        return;
    }

    const page = tcPage(body, params, context, caps);
    await page.start();
}

function tcPage(body, params, context, caps) {
    const cloud = tcCloudFromParams(params, caps);
    let look = tcStoredLook(caps);
    let words = null;
    let items = [];
    let error = null;
    let libraries = null;
    let librariesError = null;
    let saved = [];
    let savedError = null;
    let spotlight = null;
    let retryTimer = null;
    let retryDelay = TC_RETRY_MS;
    let recountTimer = null;
    let wordsTimer = null;
    let loadVersion = 0;
    // The titles' filter button had the focus when it was pressed: the cloud read again puts it on the new one.
    let refocusNarrow = false;

    const toolbar = h('div', { class: 'jftc-toolbar' });
    const savedRow = h('div', { class: 'jftc-saved', role: 'group', 'aria-label': 'Saved clouds' });
    const headerActions = h('div', { class: 'jftc-card-actions' });
    const header = h('div', { class: 'jftc-card-header' }, [h('h2', { class: 'jftc-card-title', text: 'Tag Cloud' }), headerActions]);
    const summary = h('p', { class: 'jftc-summary' });
    const narrowRow = h('div', { class: 'jftc-narrowing', role: 'group', 'aria-label': 'Narrowed to' });
    const canvas = h('div', { class: 'jftc-canvas' });
    const status = h('div', { class: 'jftc-status' });
    const titlesBox = h('div', { class: 'jftc-titles' });
    const cloudView = createTcCloud({ label: 'Tag Cloud' });
    canvas.append(cloudView.element);
    body.append(h('div', { class: 'jftc-page-body' }, [toolbar, savedRow, h('div', { class: 'jftc-card' }, [header, summary, narrowRow, status, canvas]), titlesBox]));

    function source() {
        return TC_SOURCES[cloud.source] || TC_SOURCES.Tags;
    }

    function scope() {
        return TC_SCOPES[cloud.scope] || TC_SCOPES.Movies;
    }

    function pushParams(replace) {
        kit.pages.setParams(TC_PAGE.key, tcParamsOf(cloud), { replace: !!replace });
    }

    function setLook(next, persist) {
        look = next;
        if (persist !== false) {
            kit.storage.set('look', look);
        }

        applyBackdrop();
        drawCloud();
        renderToolbar();
    }

    function applyBackdrop() {
        const backdrop = tcChoice(TC_BACKGROUNDS, look.Background);
        canvas.style.backgroundColor = backdrop.color || '';
        canvas.style.color = backdrop.ink || '';
    }

    function libraryNames() {
        if (!libraries) {
            return [];
        }

        return libraries.filter(function (l) {
            return cloud.libraries.indexOf(l.Id) >= 0;
        }).map(function (l) {
            return l.Name;
        });
    }

    // ---- toolbar --------------------------------------------------------------------------------------------------

    function renderToolbar() {
        toolbar.textContent = '';
        const sources = caps.Sources.map(function (s) {
            return { value: s, text: (TC_SOURCES[s] || { label: s }).label };
        });
        const scopes = Object.keys(TC_SCOPES).map(function (s) {
            return { value: s, text: TC_SCOPES[s].label };
        });
        const picked = libraryNames();
        const libraryButton = kit.button(picked.length ? 'Libraries (' + picked.length + ')' : (cloud.libraries.length ? 'Libraries' : 'All libraries'), { icon: 'video_library', onClick: openLibraries });
        const chips = h('div', { class: 'jftc-chips' }, (libraries || []).filter(function (l) {
            return cloud.libraries.indexOf(l.Id) >= 0;
        }).map(function (l) {
            return h('button', {
                type: 'button',
                class: 'jftc-chip',
                title: 'Count every library again instead of this one',
                text: l.Name + ' ×',
                onclick: function () {
                    setLibraries(cloud.libraries.filter(function (id) {
                        return id !== l.Id;
                    }));
                }
            });
        }));
        const wordsValue = h('span', { class: 'jftc-range-value', text: String(look.MaxWords) });
        const wordsInput = h('input', {
            type: 'range',
            class: 'jftc-range jftc-words',
            min: String(caps.WordStep),
            max: String(caps.MaxWordsLimit),
            step: String(caps.WordStep),
            value: String(look.MaxWords),
            'aria-label': 'Words'
        });
        wordsInput.addEventListener('input', function () {
            wordsValue.textContent = wordsInput.value;
            clearTimeout(wordsTimer);
            wordsTimer = setTimeout(function () {
                look = tcNormalizeLook(Object.assign({}, look, { MaxWords: Number(wordsInput.value) }), caps.MaxWordsLimit);
                kit.storage.set('look', look);
                loadWords();
            }, TC_WORDS_DEBOUNCE_MS);
        });
        kit.append(toolbar,
            tcSegmented('What to count', sources, cloud.source, function (v) {
                cloud.source = v;
                cloud.narrow = [];
                cloud.selected = null;
                cloud.savedId = null;
                pushParams(false);
                // The buttons again, so the one pressed is the new source and the old one can be picked again.
                renderToolbar();
                reload();
            }),
            tcSegmented('Which titles', scopes, cloud.scope, function (v) {
                cloud.scope = v;
                cloud.narrow = [];
                cloud.selected = null;
                cloud.savedId = null;
                pushParams(false);
                loadLibraries().then(reload);
            }),
            h('div', { class: 'jftc-libraries' }, [libraryButton, chips]),
            librariesError && !isIndexUnready(librariesError) ? kit.notice({ kind: 'error', text: 'The libraries couldn\'t be read: ' + librariesError.message, action: { label: 'Retry', onClick: retryLibraries } }) : null,
            h('label', { class: 'jftc-words-field' }, [h('span', { class: 'jftc-words-label', text: 'Words' }), wordsInput, wordsValue]),
            kit.button('Settings', { icon: 'tune', onClick: function () { openTcSettings(function () { return look; }, setLook, caps.MaxWordsLimit); } }));
    }

    function openLibraries() {
        const dialog = kit.dialog({ title: 'Libraries', scopedKeys: true });
        const list = h('div', { class: 'jftc-library-list' });
        const chosen = cloud.libraries.slice();
        (libraries || []).forEach(function (l) {
            const box = h('input', { type: 'checkbox', checked: chosen.indexOf(l.Id) >= 0 });
            box.addEventListener('change', function () {
                const at = chosen.indexOf(l.Id);
                if (box.checked && at < 0) {
                    chosen.push(l.Id);
                } else if (!box.checked && at >= 0) {
                    chosen.splice(at, 1);
                }
            });
            list.append(h('label', { class: 'jftc-library' }, [box, h('span', { class: 'jftc-library-name', text: l.Name }), h('span', { class: 'jftc-library-count', text: tcCount(l.TitleCount, scope()) })]));
        });
        kit.append(dialog.body,
            h('p', { class: 'jftc-note', text: librariesError ? 'The libraries couldn\'t be read: ' + librariesError.message : !libraries ? 'Reading the libraries…' : libraries.length ? 'Count only the titles in the libraries ticked; none ticked counts them all.' : 'No library holds any ' + scope().many + ' you can open.' }),
            list,
            h('div', { class: 'jftc-settings-actions' }, [
                kit.button('All libraries', { onClick: function () { dialog.close(); setLibraries([]); } }),
                kit.button('Done', { variant: 'primary', onClick: function () { dialog.close(); setLibraries(chosen); } })
            ]));
    }

    function setLibraries(ids) {
        cloud.libraries = ids.slice();
        cloud.selected = null;
        cloud.savedId = null;
        pushParams(false);
        renderToolbar();
        reload();
    }

    // A failure keeps the libraries the cloud counts over (the server checks them anyway) and says so with a Retry.
    async function loadLibraries() {
        try {
            libraries = await tcLibraries(cloud.scope);
            librariesError = null;
        } catch (e) {
            libraries = null;
            librariesError = e;
        }

        // Libraries the scope doesn't have are let go, so a cloud never counts over a library it can't show.
        if (libraries) {
            const known = libraries.map(function (l) {
                return l.Id;
            });
            cloud.libraries = cloud.libraries.filter(function (id) {
                return known.indexOf(id) >= 0;
            });
        }

        if (context.isCurrent()) {
            renderToolbar();
        }
    }

    // A 503 of the index being counted: the cloud's own notice says so, and asks again.
    function isCounting(e) {
        return e.status === 503 && e.code !== TC_INDEX_FAILED;
    }

    // A 503 of the index not being ready, counted now or failed: the cloud's own notice says which, so the toolbar
    // doesn't say it again for the libraries.
    function isIndexUnready(e) {
        return e.status === 503;
    }

    function retryLibraries() {
        loadLibraries().then(function () {
            renderSummary();
        });
    }

    // ---- saved clouds ---------------------------------------------------------------------------------------------

    function renderSaved() {
        savedRow.textContent = '';
        savedRow.append(h('span', { class: 'jftc-saved-label', text: 'Saved clouds' }));
        if (savedError) {
            // Never "None yet": the clouds may all be there once the server can read them.
            savedRow.append(kit.notice({ kind: 'error', text: 'The saved clouds couldn\'t be read: ' + savedError.message, action: { label: 'Retry', onClick: loadSaved } }));
            return;
        }

        if (saved.length === 0) {
            savedRow.append(h('span', { class: 'jftc-saved-none', text: 'None yet. Save a cloud to open it again, or show it full screen.' }));
        }

        saved.forEach(function (c) {
            const current = c.Id === cloud.savedId;
            savedRow.append(h('span', { class: 'jftc-pill' + (current ? ' jftc-pill-current' : '') + (c.IsMine ? '' : ' jftc-pill-shared') }, [
                h('button', {
                    type: 'button',
                    class: 'jftc-pill-open',
                    title: (c.IsMine ? '' : 'Shared by ' + c.OwnerName + '. ') + 'Open: ' + tcDescribe(savedCloud(c), c.Look, []),
                    text: c.Name,
                    onclick: function () { openSaved(c); }
                }),
                kit.iconButton('fullscreen', 'Show ' + c.Name + ' full screen', function () { openSaved(c, true); }),
                kit.iconButton('more_vert', 'More for ' + c.Name, function () { savedMenu(c); })
            ]));
        });
        savedRow.append(kit.button('Save cloud…', { icon: 'bookmark_add', onClick: openSave }));
    }

    function savedCloud(c) {
        return { source: c.Source, scope: c.Scope, libraries: c.LibraryIds || [], narrow: c.NarrowKeys || [], selected: null, savedId: c.Id };
    }

    async function loadSaved() {
        try {
            saved = await tcListClouds();
            savedError = null;
        } catch (e) {
            saved = [];
            savedError = e;
        }

        if (context.isCurrent()) {
            renderSaved();
        }
    }

    // Opens a saved cloud: its settings and its look. A click adds a history entry; a deep link (fromLink) only says
    // which cloud it opened, so Back leaves the page as it came.
    function openSaved(c, showIt, fromLink) {
        Object.assign(cloud, savedCloud(c));
        look = tcNormalizeLook(c.Look, caps.MaxWordsLimit);
        kit.storage.set('look', look);
        applyBackdrop();
        pushParams(!!fromLink);
        renderSaved();
        if (showIt) {
            // In the click's own turn, so the browser lets the view go full screen.
            enterShow(true);
        }

        return loadLibraries().then(reload);
    }

    function savedMenu(c) {
        const dialog = kit.dialog({ title: c.Name, scopedKeys: true });
        const run = function (action) {
            return function () {
                dialog.close();
                action().catch(function (e) {
                    kit.toast(e.message);
                });
            };
        };
        const buttons = [];
        if (c.IsMine) {
            buttons.push(kit.button('Rename…', { onClick: function () { dialog.close(); openSave(c, true); } }));
            // With sharing turned off, the owner of a cloud that is still shared can stop sharing it, never start.
            if (caps.AllowSharedClouds || c.Shared) {
                buttons.push(kit.button(c.Shared ? 'Stop sharing' : 'Share with everyone', {
                    onClick: run(function () {
                        return tcSaveCloud(c.Id, Object.assign(requestOf(c), { Shared: !c.Shared, IfUpdatedUtc: c.UpdatedUtc })).then(function () {
                            kit.toast(c.Shared ? 'Only you can open “' + c.Name + '” now.' : 'Everyone can open “' + c.Name + '” now.');
                            return loadSaved();
                        });
                    })
                }));
            }
        }

        buttons.push(kit.button('Duplicate', {
            onClick: run(function () {
                return tcDuplicateCloud(c.Id).then(function (copy) {
                    kit.toast('Saved a copy, “' + copy.Name + '”.');
                    return loadSaved();
                });
            })
        }));
        buttons.push(kit.button('Copy link', {
            onClick: run(function () {
                // Where the browser has no clipboard for the page, or refuses, the link is shown to copy by hand.
                const link = kit.pages.absoluteHref(TC_PAGE.key, { cloud: c.Id });
                return kit.copyText(link).then(function (copied) {
                    if (copied) {
                        kit.toast('Copied the link.');
                    } else {
                        kit.toast(link, { timeout: 15000 });
                    }
                });
            })
        }));
        if (c.IsMine || (caps.IsAdmin && c.Shared)) {
            buttons.push(kit.button('Delete', {
                variant: 'danger',
                onClick: run(function () {
                    return kit.confirm({ title: 'Delete “' + c.Name + '”?', message: c.IsMine ? 'The saved cloud goes; nothing in your library changes.' : 'It goes for everyone it is shared with.', confirmLabel: 'Delete' }).then(function (ok) {
                        if (!ok) {
                            return null;
                        }

                        return tcDeleteCloud(c.Id).then(function () {
                            if (cloud.savedId === c.Id) {
                                cloud.savedId = null;
                                pushParams(true);
                            }

                            kit.toast('Deleted the saved cloud “' + c.Name + '”.');
                            return loadSaved();
                        });
                    });
                })
            }));
        }

        dialog.body.append(h('div', { class: 'jftc-menu' }, buttons));
    }

    function requestOf(c) {
        return { Name: c.Name, Shared: c.Shared, Source: c.Source, Scope: c.Scope, LibraryIds: c.LibraryIds || [], NarrowKeys: c.NarrowKeys || [], Look: c.Look };
    }

    // The save box: a name (a name of one of yours replaces that cloud), and sharing while the admin allows it. With rename,
    // only the cloud's name changes.
    function openSave(existing, rename) {
        const current = rename ? existing : saved.filter(function (c) {
            return c.IsMine && c.Id === cloud.savedId;
        })[0];
        const dialog = kit.dialog({ title: rename ? 'Rename cloud' : 'Save cloud', scopedKeys: true });
        const name = kit.input({ maxlength: '80', value: current ? current.Name : '', 'aria-label': 'Name' });
        const share = h('input', { type: 'checkbox', checked: !!(current && current.Shared) });
        const replaceNote = h('p', { class: 'jftc-note' });
        const update = function () {
            const taken = mineNamed(name.value);
            replaceNote.textContent = taken && (!rename || taken.Id !== existing.Id) ? (rename ? 'You already have a cloud of that name.' : 'This replaces your saved cloud of that name.') : '';
        };
        name.addEventListener('input', update);
        const save = async function () {
            const text = name.value.trim();
            if (!text) {
                name.focus();
                return;
            }

            const taken = mineNamed(text);
            const target = rename ? existing : taken;
            const request = rename
                ? Object.assign(requestOf(existing), { Name: text, IfUpdatedUtc: existing.UpdatedUtc })
                : {
                    Name: text,
                    Shared: caps.AllowSharedClouds ? share.checked : !!(target && target.Shared),
                    Source: cloud.source,
                    Scope: cloud.scope,
                    LibraryIds: cloud.libraries,
                    NarrowKeys: cloud.narrow,
                    Look: look,
                    IfUpdatedUtc: target ? target.UpdatedUtc : null
                };
            try {
                const result = await tcSaveCloud(target ? target.Id : null, request);
                dialog.close();
                cloud.savedId = result.Id;
                pushParams(true);
                kit.toast((rename ? 'Renamed it “' : 'Saved the cloud “') + result.Name + '”.');
                await loadSaved();
            } catch (e) {
                replaceNote.textContent = e.message;
            }
        };
        name.addEventListener('keydown', function (event) {
            if (event.key === 'Enter') {
                event.preventDefault();
                save();
            }
        });
        kit.append(dialog.body,
            kit.field('Name', name),
            !rename && caps.AllowSharedClouds ? h('label', { class: 'jftc-check' }, [share, h('span', { text: 'Share with everyone (they see their own counts)' })]) : null,
            replaceNote,
            rename ? null : h('p', { class: 'jftc-note', text: tcDescribe(cloud, look, libraryNames()) }),
            rename ? null : h('p', { class: 'jftc-note', text: 'It keeps what the cloud counts, its libraries and filters, and every setting of its look.' }),
            h('div', { class: 'jftc-settings-actions' }, [
                kit.button('Cancel', { onClick: dialog.close }),
                kit.button('Save', { variant: 'primary', onClick: save })
            ]));
        update();
    }

    function mineNamed(text) {
        const wanted = String(text || '').trim().toLowerCase();
        return wanted ? saved.filter(function (c) {
            return c.IsMine && c.Name.toLowerCase() === wanted;
        })[0] : null;
    }

    // ---- the cloud ------------------------------------------------------------------------------------------------

    function reload() {
        closeSpotlight();
        return loadWords();
    }

    // A 503 while the index is being counted shows the server's progress and asks again, less often each time; one that
    // says the count failed, or any other failure, waits for Retry.
    async function loadWords() {
        const version = ++loadVersion;
        clearTimeout(retryTimer);
        retryTimer = null;
        status.textContent = '';
        error = null;
        let result;
        try {
            result = await tcWords(cloud, look.MaxWords);
        } catch (e) {
            if (version !== loadVersion || !context.isCurrent()) {
                return;
            }

            error = e;
            refocusNarrow = false;
            words = null;
            items = [];
            const counting = isCounting(e);
            status.append(kit.notice(counting
                ? { kind: 'info', text: e.message }
                : { kind: 'error', text: e.message, action: { label: 'Retry', onClick: function () { retryDelay = TC_RETRY_MS; loadWords(); } } }));
            if (counting) {
                retryTimer = setTimeout(function () {
                    if (context.isShown()) {
                        loadWords();
                    }
                }, retryDelay);
                retryDelay = Math.min(retryDelay * 2, TC_RETRY_MAX_MS);
            }

            renderSummary();
            drawCloud();
            return;
        }

        if (version !== loadVersion || !context.isCurrent()) {
            return;
        }

        words = result;
        retryDelay = TC_RETRY_MS;
        if (librariesError && isIndexUnready(librariesError)) {
            // Read while the index was still being counted (or had failed), which the words just read show is over.
            // Another failure waits for its own Retry, so a library list that keeps failing isn't asked for at every
            // move of the slider.
            retryLibraries();
        }

        // The narrowing the server applied: words the titles no longer carry drop out.
        cloud.narrow = result.Narrow || [];
        items = result.Words.map(function (w) {
            return { key: w.Key, text: w.Text, weight: w.Count, personId: w.PersonId || null, imageTag: w.ImageTag || null };
        });
        if (cloud.selected && !items.some(function (i) { return i.key === cloud.selected; })) {
            cloud.selected = null;
        }

        pushParams(true);
        renderSummary();
        drawCloud();
        renderTitles();
        if (refocusNarrow) {
            // The panel was drawn again: the focus goes to its new filter button; with no word listed any more, to the
            // filters left or the cloud's buttons, never to the page's body.
            refocusNarrow = false;
            kit.focus.to(titlesBox.querySelector('.jftc-titles-narrow')) || kit.focus.to(narrowRow.querySelector('button')) || kit.focus.to(headerActions.querySelector('button'));
        }

        if (tcShowView) {
            tcShowView.update(items, look, titleOf);
        }
    }

    function titleOf(item) {
        return item.text + ': ' + tcCount(item.weight, scope());
    }

    function drawCloud() {
        cloudView.update({
            items: items,
            look: look,
            title: titleOf,
            selectedKey: cloud.selected,
            spotlitKey: spotlight ? spotlight.key : null,
            onSelect: select,
            onHold: openSpotlight,
            onNarrow: narrow,
            peek: TC_PEOPLE.indexOf(cloud.source) >= 0 ? peekPerson : null
        });
    }

    // The card when the mouse rests on a person: their photo, name and how many of the titles credit them.
    function peekPerson(item) {
        return {
            name: item.text,
            detail: tcCount(item.weight, scope()),
            imageUrl: item.personId && item.imageTag ? kit.imageUrl(item.personId, item.imageTag, { maxWidth: TC_PEEK_WIDTH }) : null,
            icon: 'person'
        };
    }

    // What a word does, said for the device in hand: a remote selects, a finger taps and holds, and a mouse right-clicks
    // as well; without a right-click the word's list has the button that adds it to the filters.
    function wordHint() {
        const many = scope().many;
        if (kit.layout.isTv()) {
            return 'Select a word to list its ' + many + ', where you can add it to the filters.';
        }

        if (kit.layout.isMobile()) {
            return 'Tap a word to list its ' + many + ', where you can add it to the filters, or hold it down to see them as a cloud.';
        }

        return 'Click a word to list its ' + many + ', hold it down to see them as a cloud, or right-click it to add it to the filters.';
    }

    function renderSummary() {
        summary.textContent = '';
        headerActions.textContent = '';
        header.firstChild.textContent = cloud.source === 'Tags' ? 'Tag Cloud' : source().label + ' cloud';
        if (!words) {
            return;
        }

        const libs = libraryNames();
        let text = tcCount(words.WordCount, source()) + ' across your ' + (cloud.scope === 'Both' ? 'movies and TV shows' : scope().label === 'TV shows' ? 'TV shows' : scope().many);
        if (libs.length) {
            text += ' in ' + tcNameList(libs);
        }

        if (cloud.narrow.length) {
            text += ' that share ' + scope().many + ' with every one below';
        }

        text += '.';
        if (words.WordCount > look.MaxWords) {
            text += ' Showing the ' + look.MaxWords.toLocaleString() + ' most common.';
        }

        text += ' ' + wordHint();
        summary.textContent = text;

        narrowRow.textContent = '';
        kit.setHidden(narrowRow, cloud.narrow.length === 0);
        if (cloud.narrow.length) {
            narrowRow.append(h('span', { class: 'jftc-narrowing-label', text: 'Sharing ' + scope().many + ' with' }));
            cloud.narrow.forEach(function (key) {
                narrowRow.append(h('button', {
                    type: 'button',
                    class: 'jftc-chip jftc-chip-accent',
                    title: 'Stop narrowing by this',
                    text: textOf(key) + ' ×',
                    onclick: function () {
                        cloud.narrow = cloud.narrow.filter(function (k) {
                            return k !== key;
                        });
                        cloud.savedId = null;
                        pushParams(false);
                        reload();
                    }
                }));
            });
            if (cloud.narrow.length === 1 && !cloud.selected) {
                narrowRow.append(h('span', { class: 'jftc-narrowing-hint', role: 'status', text: 'Click at least one more item to display results' }));
            }

            narrowRow.append(kit.button('Show all', {
                onClick: function () {
                    cloud.narrow = [];
                    cloud.savedId = null;
                    pushParams(false);
                    reload();
                }
            }));
        }

        if (look.Arrangement === 'Packed') {
            headerActions.append(kit.button('New arrangement', {
                icon: 'shuffle',
                onClick: function () {
                    setLook(Object.assign({}, look, { Seed: look.Seed + 1 }));
                }
            }));
        }

        headerActions.append(kit.button('Full screen', { icon: 'fullscreen', onClick: function () { enterShow(true); } }));
        if (caps.IsAdmin) {
            headerActions.append(kit.button('Recount', {
                icon: 'refresh',
                title: 'Count the library again (administrators)',
                onClick: recount
            }));
        }
    }

    // Asks for a full count, then for the status until the build it asked for is over, and only then draws the cloud
    // again. The rebuild request answers with the status read just before it, so that build is the first whose number
    // passes its BuildsStarted; a patch of the index in between doesn't count.
    function recount() {
        clearTimeout(recountTimer);
        tcRebuild().then(function (before) {
            kit.toast('Counting the library again; the cloud updates when it is done.');
            const started = Date.now();
            let delay = TC_RETRY_MS;
            const poll = function () {
                recountTimer = setTimeout(function () {
                    if (!context.isCurrent()) {
                        return;
                    }

                    tcStatus().then(function (now) {
                        if (now.BuildsFinished > before.BuildsStarted && now.State === 'Failed') {
                            kit.toast('Counting the library failed. The plugin\'s settings page says why.');
                        } else if (now.BuildsFinished > before.BuildsStarted) {
                            loadWords();
                        } else if (Date.now() - started < TC_RECOUNT_MAX_MS) {
                            delay = Math.min(delay * 2, TC_RETRY_MAX_MS);
                            poll();
                        } else {
                            // The count goes on in the server; this page stops waiting for it and says so above the
                            // cloud it still shows, until the next load.
                            status.textContent = '';
                            status.append(kit.notice({ kind: 'info', text: 'The library is still being counted, so this is the cloud from before. Open this page again later to see the new one; the plugin\'s settings page shows the progress.' }));
                        }
                    }, function (e) {
                        kit.toast(e.message);
                    });
                }, delay);
            };
            poll();
        }, function (e) {
            kit.toast(e.message);
        });
    }

    function textOf(key) {
        const item = items.filter(function (i) {
            return i.key === key;
        })[0];
        return item ? item.text : key;
    }

    function select(key) {
        cloud.selected = key;
        pushParams(true);
        drawCloud();
        renderSummary();
        renderTitles();
    }

    function narrow(item) {
        const at = cloud.narrow.indexOf(item.key);
        if (at >= 0) {
            cloud.narrow.splice(at, 1);
        } else if (cloud.narrow.length < TC_MAX_NARROW) {
            cloud.narrow.push(item.key);
        }

        cloud.savedId = null;
        pushParams(false);
        reload();
    }

    // ---- the selected word's titles --------------------------------------------------------------------------------

    // The word whose titles are listed: the one clicked; else, with two or more filters, the first of them, whose titles
    // in the narrowed cloud are those carrying every one.
    function listedKey() {
        return cloud.selected || (cloud.narrow.length >= 2 ? cloud.narrow[0] : null);
    }

    function titleViewName() {
        return 'titles:' + (kit.user.id() || 'anyone');
    }

    // The word's titles as the library shows them: poster cards in a wrapping grid, each opening the title's details page,
    // with a filter box, a sort and its direction, a minimum resolution (movies), Unwatched only, Reset and a count above
    // them. The server filters, sorts and pages them (GET /TagCloud/Titles); the controls are built once, so the focus of a
    // remote or keyboard stays where it is while the list reloads.
    function renderTitles() {
        titlesBox.textContent = '';
        const key = listedKey();
        if (!key) {
            return;
        }

        const word = items.filter(function (i) {
            return i.key === key;
        })[0];
        const others = cloud.narrow.filter(function (k) {
            return k !== key;
        }).map(textOf);
        const heading = h('h3', { class: 'jftc-titles-title', text: (word ? word.text : textOf(key)) + (word ? ' · ' + tcCount(word.weight, scope()) : '') + (others.length ? ' with ' + others.join(', ') : '') });
        // Narrowing without a right-click (a finger, a pen, a remote): the word added to the filters, or taken out.
        const filtered = cloud.narrow.indexOf(key) >= 0;
        const filterButton = kit.button(filtered ? 'Remove from the filters' : 'Add to the filters', {
            className: 'jftc-titles-narrow',
            onClick: function () {
                refocusNarrow = document.activeElement === filterButton;
                narrow(word || { key: key, text: textOf(key) });
            }
        });
        const unit = scope();
        let view = tcTitleView.normalize(kit.storage.get(titleViewName(), null));
        let text = '';
        let loaded = 0;
        let version = 0;

        const list = kit.grid([], { className: 'jftc-title-grid' });
        const count = h('span', { class: 'jftc-titles-count', role: 'status' });
        const empty = h('p', { class: 'jftc-note jftc-titles-empty', role: 'status' });
        kit.setHidden(empty, true);
        const search = kit.searchBox({
            placeholder: 'Filter these ' + unit.many,
            label: 'Filter these ' + unit.many + ' by name',
            maxLength: tcTitleView.MAX_QUERY,
            onSearch: function (value) {
                text = value;
                changed(false);
            }
        });
        const sortSelect = kit.select({ 'aria-label': 'Sort by', class: 'jftc-title-sort' }, tcTitleView.SORTS.map(function (s) {
            return { value: s.value, text: s.text };
        }));
        sortSelect.addEventListener('change', function () {
            view.Sort = sortSelect.value;
            changed(true);
        });
        const up = h('button', { type: 'button', class: 'jftc-seg-button' });
        const down = h('button', { type: 'button', class: 'jftc-seg-button' });
        up.addEventListener('click', function () {
            if (view.Descending) {
                view.Descending = false;
                changed(true);
            }
        });
        down.addEventListener('click', function () {
            if (!view.Descending) {
                view.Descending = true;
                changed(true);
            }
        });
        const direction = h('div', { class: 'jftc-seg jftc-title-direction', role: 'group', 'aria-label': 'Direction' }, [up, down]);
        const resolution = kit.select({ 'aria-label': 'Resolution', class: 'jftc-title-resolution' }, tcTitleView.RESOLUTIONS.map(function (r) {
            return { value: r.value, text: r.text };
        }));
        resolution.addEventListener('change', function () {
            view.MinResolution = resolution.value;
            changed(true);
        });
        const unwatched = h('input', { type: 'checkbox', class: 'jftc-title-unwatched' });
        unwatched.addEventListener('change', function () {
            view.Unwatched = unwatched.checked;
            changed(true);
        });
        const reset = kit.button('Reset', {
            className: 'jftc-title-reset',
            title: 'Back to A to Z, with nothing filtered out',
            onClick: function () {
                view = tcTitleView.normalize(null);
                text = '';
                search.setSearch('');
                changed(true);
                search.focus();
            }
        });
        const controls = h('div', { class: 'jftc-title-filters', role: 'group', 'aria-label': 'Filter and sort these ' + unit.many }, [
            h('div', { class: 'jftc-title-search' }, search),
            h('label', { class: 'jftc-inline-field' }, [h('span', { text: 'Sort by' }), sortSelect]),
            direction,
            tcTitleView.resolutionApplies(cloud.scope) ? h('label', { class: 'jftc-inline-field' }, [h('span', { text: 'Resolution' }), resolution]) : null,
            h('label', { class: 'jftc-check jftc-title-check' }, [unwatched, h('span', { text: 'Unwatched only' })]),
            reset,
            count
        ]);
        const pager = kit.pager({
            onMore: function () {
                more();
            }
        });

        // The controls as the view says them: the direction's words follow the sort ("Oldest first" for dates).
        function sync() {
            const sort = tcTitleView.sortOf(view.Sort);
            sortSelect.value = view.Sort;
            resolution.value = view.MinResolution;
            unwatched.checked = view.Unwatched;
            up.textContent = sort.up;
            down.textContent = sort.down;
            [[up, !view.Descending], [down, view.Descending]].forEach(function (pair) {
                pair[0].classList.toggle('jftc-seg-on', pair[1]);
                pair[0].setAttribute('aria-pressed', String(pair[1]));
            });
            kit.setHidden(reset, tcTitleView.isDefault(view, text, cloud.scope));
        }

        function changed(persist) {
            if (persist) {
                kit.storage.set(titleViewName(), view);
            }

            sync();
            version++;
            loaded = 0;
            list.textContent = '';
            kit.setHidden(empty, true);
            pager.update({ busy: false, hasMore: false });
            more();
        }

        async function more() {
            const asked = version;
            pager.update({ busy: true });
            try {
                const result = await tcTitles(cloud, key, { startIndex: loaded, limit: TC_TITLES_PAGE, filters: tcTitleView.query(view, text, cloud.scope) });
                if (asked !== version || !titlesBox.contains(list)) {
                    return;
                }

                result.Items.forEach(function (t) {
                    list.append(kit.card({ Id: t.Id, Name: t.Name, ProductionYear: t.Year, Type: t.Kind, ImageTags: t.ImageTag ? { Primary: t.ImageTag } : null }, { icon: t.Kind === 'Series' ? 'tv' : 'movie', className: 'jftc-title-card' }));
                });
                loaded += result.Items.length;
                count.textContent = tcTitleView.countText(result.Total, result.Unfiltered, unit);
                empty.textContent = result.Unfiltered === 0 ? 'None of these ' + unit.many + ' are there any more.' : 'None of these ' + unit.many + ' match the filters.';
                kit.setHidden(empty, result.Total > 0);
                pager.update({ busy: false, hasMore: loaded < result.Total });
            } catch (e) {
                if (asked !== version) {
                    return;
                }

                pager.update({ busy: false, hasMore: false });
                titlesBox.append(kit.notice({ kind: 'error', text: e.message }));
            }
        }

        kit.append(titlesBox, h('div', { class: 'jftc-card' }, [h('div', { class: 'jftc-titles-head' }, [heading, filterButton]), controls, empty, list, pager.element]));
        sync();
        more();
    }

    // ---- hold: a cloud of the word's titles ------------------------------------------------------------------------

    async function openSpotlight(item) {
        closeSpotlight();
        const seed = tcLayout.stableHash(item.key) | 0;
        const view = createTcCloud({ label: scope().many + ' with ' + item.text, arrangingText: '' });
        const veil = h('div', { class: 'jftc-spotlight', 'aria-live': 'polite' }, [view.element, h('div', { class: 'jftc-spotlight-caption', text: item.text + ' · ' + tcCount(item.weight, scope()) })]);
        spotlight = { key: item.key, veil: veil, view: view };
        veil.addEventListener('click', function (event) {
            if (event.target === veil || !view.element.contains(event.target)) {
                closeSpotlight();
            }
        });
        canvas.append(veil);
        drawCloud();
        try {
            const result = await tcTitles(cloud, item.key, { order: 'Random', seed: seed, limit: TC_SPOTLIGHT_MAX });
            if (!spotlight || spotlight.view !== view) {
                return;
            }

            // Random sizes (and, through the palette, colours), but the same ones each time for a word.
            const random = tcPack.mulberry32(seed);
            view.update({
                items: result.Items.map(function (t) {
                    return { key: t.Id, text: t.Name, weight: 1 + Math.floor(random() * 9), imageTag: t.ImageTag || null, kind: t.Kind };
                }),
                look: tcNormalizeLook(Object.assign({}, TC_LOOK_DEFAULTS, { MaxWords: TC_SPOTLIGHT_MAX, Palette: 'Rainbow', MinFontSize: 0.7, MaxFontSize: 2.2, Scale: 'Linear', Seed: seed, Font: look.Font, TextCase: look.TextCase, Shape: look.Shape }), caps.MaxWordsLimit),
                title: function (t) {
                    return t.text;
                },
                onSelect: function (id) {
                    if (id) {
                        window.location.hash = kit.itemHref(id).replace(/^#/, '');
                    }
                },
                // Resting the mouse on a title shows its poster.
                peek: function (t) {
                    return {
                        name: t.text,
                        imageUrl: t.imageTag ? kit.imageUrl(t.key, t.imageTag, { maxWidth: TC_PEEK_WIDTH }) : null,
                        icon: t.kind === 'Series' ? 'tv' : 'movie'
                    };
                }
            });
            if (result.Total > result.Items.length) {
                veil.lastChild.textContent += ' · ' + result.Items.length + ' of them shown';
            }
        } catch (e) {
            closeSpotlight();
            kit.toast(e.message);
        }
    }

    function closeSpotlight() {
        if (!spotlight) {
            return;
        }

        spotlight.view.destroy();
        spotlight.veil.remove();
        spotlight = null;
        drawCloud();
    }

    body.addEventListener('keydown', function (event) {
        if (event.key === 'Escape' && spotlight) {
            event.preventDefault();
            closeSpotlight();
        }
    });

    // ---- full screen -----------------------------------------------------------------------------------------------

    // Called in a click's own turn (fromClick), so the browser lets the page go full screen; from a deep link, the view
    // offers a "Go full screen" button instead.
    function enterShow(fromClick) {
        if (tcShowView) {
            tcShowView.close(false);
        }

        const shown = createTcShowView(look, fromClick, function (byUser) {
            if (tcShowView === shown) {
                tcShowView = null;
            }

            if (byUser && context.isCurrent()) {
                kit.pages.setParams(TC_PAGE.key, tcParamsOf(cloud), { replace: true });
            }
        }, context);
        tcShowView = shown;
        if (words) {
            tcShowView.update(items, look, titleOf);
        }

        kit.pages.setParams(TC_PAGE.key, tcParamsOf(cloud, { show: '1' }), { replace: true });
    }

    return {
        start: async function () {
            applyBackdrop();
            renderToolbar();
            renderSaved();
            await Promise.all([loadLibraries(), loadSaved()]);
            if (!context.isCurrent()) {
                return;
            }

            // A deep link to a saved cloud opens it (its own settings, its look). While the saved clouds can't be read,
            // their row says so and the link's own settings are counted.
            let opening = null;
            if (params.cloud && !params.source && !savedError) {
                const c = saved.filter(function (s) {
                    return s.Id === params.cloud;
                })[0];
                if (c) {
                    opening = openSaved(c, false, true);
                } else {
                    status.append(kit.notice({ kind: 'info', text: 'That saved cloud isn\'t there any more.' }));
                    cloud.savedId = null;
                }
            }

            if (params.show === '1') {
                enterShow(false);
            }

            await (opening || loadWords());
        }
    };
}
