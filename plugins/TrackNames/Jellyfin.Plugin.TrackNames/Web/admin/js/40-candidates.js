// The Candidates tab: what the last check found (GET …/Candidates, the likeliest first, 50 a page): each item's title,
// year (an episode's series, season and episode), its file when it is one version of several, and each suspect track
// with what it shows now, its facts and why it looks unnamed, in the page's words. Each row: Rename… (the rename
// dialog of the web client's script, Web/js, when this browser has it; else Open, the item's details page) and Not a
// commentary (with Undo in its toast). Rows can be selected, also every row of the page at once, and marked "Not a
// commentary" together after a question. Above the list: Run the check now (Jellyfin's scheduled task, started and
// followed through its own API every 2 s while it runs; the list is read again when it ends) and how the last check
// went. Dismissed shows the items marked "Not a commentary", 50 a page, each with Undo. Whether a proposal waits (1.1)
// isn't shown before there are proposals. The tab is read again each time it is shown, at the same page and with the
// rows still selected that are still there: History's Undo and the settings change what it shows.
const TR_CANDIDATES_PAGE = 50;
const TR_DISMISSED_PAGE = 50;
const TR_SCAN_POLL_MS = 2000;

// The codec and the channels as the rename dialog writes them (its Web/js/30-texts.js; this module is a script of its own).
const TR_PAGE_CODECS = {
    ac3: 'AC3', eac3: 'EAC3', truehd: 'TrueHD', dts: 'DTS', aac: 'AAC', mp3: 'MP3', mp2: 'MP2', flac: 'FLAC', opus: 'Opus',
    vorbis: 'Vorbis', alac: 'ALAC', pcm_s16le: 'PCM', pcm_s24le: 'PCM', pcm_bluray: 'PCM', pcm_dvd: 'PCM', mlp: 'MLP'
};

function trCodecText(codec) {
    const key = String(codec || '').toLowerCase();
    return TR_PAGE_CODECS[key] || (key ? key.toUpperCase() : '');
}

function trChannelsText(channels) {
    const n = Number(channels);
    return n ? (({ 1: '1.0', 2: '2.0', 3: '2.1', 6: '5.1', 7: '6.1', 8: '7.1' })[n] || n + ' ch') : '';
}

// A language code's name in the browser's language, else the code; none for und, mis and zxx.
function trLanguageText(code) {
    const value = String(code || '').trim();
    if (!value || /^(und|mis|zxx)$/i.test(value)) {
        return '';
    }

    try {
        if (typeof Intl !== 'undefined' && Intl.DisplayNames) {
            const name = new Intl.DisplayNames([(typeof navigator !== 'undefined' && navigator.language) || 'en'], { type: 'language' }).of(value);
            if (name && name.toLowerCase() !== value.toLowerCase()) {
                return name.charAt(0).toUpperCase() + name.slice(1);
            }
        }
    } catch (e) {
        // an unknown code: the code itself
    }

    return value;
}

// The web client's script in this browser and its way to the rename dialog (Web/js/90-main.js), or null: the
// script isn't here (EnableWebUi off, or a page loaded before the plugin), or the TV layout, where the item menu has no
// rename either.
function trRenameHook() {
    try {
        const script = window.__jfkit && window.__jfkit[KIT_BUILD.prefix];
        return !kit.layout.isTv() && script && typeof script.openRenameDialog === 'function' ? script.openRenameDialog : null;
    } catch (e) {
        return null;
    }
}

// A candidate's title in one line of plain text (for labels and questions): an episode's series and number first.
function trCandidateName(candidate) {
    const name = String(candidate.Name || '');
    if (candidate.Type === 'Episode' && candidate.SeriesName) {
        return candidate.SeriesName + ' ' + trEpisodeNumber(candidate) + ' · ' + name;
    }

    return trYearShown(candidate) ? name + ' (' + candidate.Year + ')' : name;
}

// The year after a movie's title, unless the title ends with it already (a library without metadata keeps the
// folder's "Title (Year)" as the name).
function trYearShown(candidate) {
    return !!candidate.Year && candidate.Type !== 'Episode' && !String(candidate.Name || '').endsWith('(' + candidate.Year + ')');
}

function trEpisodeNumber(candidate) {
    return kit.t('cand.episode', {
        season: candidate.SeasonNumber === null || candidate.SeasonNumber === undefined ? '?' : candidate.SeasonNumber,
        episode: candidate.EpisodeNumber === null || candidate.EpisodeNumber === undefined ? '?' : candidate.EpisodeNumber
    });
}

function trCandidatesTab(ctx) {
    const state = { start: 0, data: null, error: null, loaded: false, loading: false, generation: 0, selected: {}, view: 'list', bulkBusy: false };
    const scan = { task: null, taskError: null, taskLoaded: false, info: null, timer: null, polling: false, starting: false, startError: null, followError: null };
    const dis = { start: 0, data: null, error: null, generation: 0, note: null };

    const run = kit.button(kit.t('scan.run'), { variant: 'primary', onClick: runNow });
    run.id = 'TrackNamesCandidatesRun';
    run.setAttribute('aria-disabled', 'true');
    const scanStatus = trEl('p', { id: 'TrackNamesCandidatesScan', class: trClass('status'), role: 'status' });
    const scanBanners = trEl('div', { id: 'TrackNamesCandidatesScanBanners' });
    const message = trEl('div', { id: 'TrackNamesCandidatesMessage' });

    const selectAll = trCheckbox({ text: kit.t('cand.selectAll'), onChange: function (checked) {
        rows().forEach(function (candidate) {
            if (checked) {
                state.selected[kit.id(candidate.Id)] = true;
            } else {
                delete state.selected[kit.id(candidate.Id)];
            }
        });
        syncSelection();
    } });
    selectAll.input.id = 'TrackNamesCandidatesSelectAll';
    const dismissSelected = kit.button(kit.t('cand.dismissSelectedNone'), { onClick: onDismissSelected });
    dismissSelected.id = 'TrackNamesCandidatesDismissSelected';
    const showDismissed = kit.linkButton(kit.t('cand.showDismissed', { count: 0 }), function () {
        setView('dismissed');
    }, { id: 'TrackNamesCandidatesShowDismissed', class: kit.cls('link') + ' ' + trClass('dismissed-link') });
    const toolbar = trEl('div', { class: trClass('toolbar') }, [selectAll.element, dismissSelected, showDismissed]);
    const body = trEl('tbody');
    const table = trEl('table', { id: 'TrackNamesCandidatesTable', class: trClass('table') + ' ' + trClass('candidates') }, [
        trEl('thead', null, trEl('tr', null, ['colSelect', 'colTitle', 'colTracks', 'colScore', 'colActions'].map(function (key) {
            return trEl('th', { scope: 'col', class: trClass('col-' + key), text: kit.t('cand.' + key) });
        }))),
        body
    ]);
    const pager = trPager('TrackNamesCandidates', function (step) {
        state.start = Math.max(0, state.start + step * TR_CANDIDATES_PAGE);
        state.selected = {};
        load(step > 0 ? pager.next : pager.previous);
    });
    const listView = trEl('div', { id: 'TrackNamesCandidatesList' }, [
        trEl('div', { class: trClass('actions') }, [run, scanStatus]),
        scanBanners,
        message,
        toolbar,
        trEl('div', { class: trClass('scroll') }, [table]),
        pager.element
    ]);

    // Dismissed
    const back = kit.button(kit.t('dis.back'), { onClick: function () {
        setView('list');
    } });
    back.id = 'TrackNamesDismissedBack';
    const disMessage = trEl('div', { id: 'TrackNamesDismissedMessage' });
    const disBody = trEl('tbody');
    const disTable = trEl('table', { id: 'TrackNamesDismissedTable', class: trClass('table') }, [
        trEl('thead', null, trEl('tr', null, ['colTitle', 'colWhen', 'colActions'].map(function (key) {
            return trEl('th', { scope: 'col', text: kit.t('dis.' + key) });
        }))),
        disBody
    ]);
    const disPager = trPager('TrackNamesDismissed', function (step) {
        dis.start = Math.max(0, dis.start + step * TR_DISMISSED_PAGE);
        loadDismissed(step > 0 ? disPager.next : disPager.previous);
    });
    const dismissedView = trEl('div', { id: 'TrackNamesDismissedView', hidden: true }, [
        trEl('h4', { class: trClass('heading'), text: kit.t('dis.title') }),
        trEl('p', { class: trClass('hint'), text: kit.t('dis.intro') }),
        trEl('div', { class: trClass('actions') }, [back]),
        disMessage,
        trEl('div', { class: trClass('scroll') }, [disTable]),
        disPager.element
    ]);

    const element = trEl('div', { class: trClass('section') + ' ' + trClass('wide') }, [
        trEl('h3', { class: trClass('heading'), text: kit.t('cand.title') }),
        trEl('p', { class: trClass('hint'), text: kit.t('cand.intro') }),
        listView,
        dismissedView
    ]);
    [toolbar, table].forEach(function (node) {
        kit.setHidden(node, true);
    });
    kit.setHidden(pager.element, true);
    kit.setHidden(disTable, true);
    kit.setHidden(disPager.element, true);

    function rows() {
        return (state.data && state.data.Items) || [];
    }

    // ---------------------------------------------------------------- the check

    function taskRunning(info) {
        return !!info && !!info.State && info.State !== 'Idle';
    }

    // Running: being started from here, the task's state, or the list's ScanRunning (a check started elsewhere since the
    // task was read), unless following the task failed for good.
    function scanRunning() {
        return scan.starting || taskRunning(scan.info) || (!scan.followError && !!state.data && state.data.ScanRunning === true);
    }

    function loadTask() {
        return kit.settle(trScanTask()).then(function (result) {
            scan.taskLoaded = true;
            if (result.ok) {
                scan.task = result.value;
                scan.info = result.value;
                scan.taskError = null;
                scan.followError = null;
            } else {
                scan.taskError = result.error;
            }

            renderScan();
            if (scanRunning()) {
                schedule();
            }
        });
    }

    function schedule() {
        if (!scan.timer && !scan.polling) {
            scan.timer = window.setTimeout(poll, TR_SCAN_POLL_MS);
        }
    }

    // While the check runs: its task again (or, without one, the list), until it ends; then the list again.
    function poll() {
        scan.timer = null;
        if (!element.isConnected) {
            // jellyfin-web dropped the view; a later open mounts the page again.
            return;
        }

        scan.polling = true;
        const request = scan.task ? kit.settle(trTaskInfo(scan.task.Id)) : Promise.resolve(null);
        request.then(function (result) {
            scan.polling = false;
            if (result === null) {
                load();
                return;
            }

            if (!result.ok) {
                if (trIsTransient(result.error)) {
                    schedule();
                    return;
                }

                // The task is gone, or this user may no longer read it (404, 401, 403): stop following it, say so, let
                // Run try again, and read the list, which tells how the check went.
                scan.followError = result.error;
                scan.info = null;
                renderScan();
                load();
                return;
            }

            scan.followError = null;
            scan.info = result.value;
            if (taskRunning(scan.info)) {
                renderScan();
                schedule();
            } else {
                renderScan();
                load();
            }
        });
    }

    function runNow() {
        if (run.getAttribute('aria-disabled') === 'true' || !scan.task) {
            return;
        }

        scan.starting = true;
        scan.startError = null;
        scan.followError = null;
        renderScan();
        kit.settle(trStartTask(scan.task.Id)).then(function (result) {
            scan.starting = false;
            if (result.ok) {
                scan.info = Object.assign({}, scan.info || {}, { State: 'Running', CurrentProgressPercentage: null });
                schedule();
            } else {
                scan.startError = result.error;
            }

            renderScan();
            kit.focus.ifLost(run);
        });
    }

    function lastScanText(last) {
        if (!last) {
            return kit.t('scan.never');
        }

        const files = Number(last.Files) || 0;
        return kit.t('scan.last', {
            when: kit.format.dateTime(last.FinishedUtc || last.StartedUtc),
            files: files === 1 ? kit.t('scan.file') : kit.t('scan.files', { count: files.toLocaleString() }),
            found: (Number(last.Candidates) || 0).toLocaleString()
        });
    }

    function renderScan() {
        const running = scanRunning();
        run.setAttribute('aria-disabled', !scan.task || running ? 'true' : 'false');
        if (scan.starting) {
            scanStatus.textContent = kit.t('scan.starting');
        } else if (running) {
            const percent = scan.info && typeof scan.info.CurrentProgressPercentage === 'number' ? Math.floor(scan.info.CurrentProgressPercentage) : null;
            scanStatus.textContent = percent === null ? kit.t('scan.running') : kit.t('scan.runningPercent', { percent: percent });
        } else if (state.data) {
            scanStatus.textContent = lastScanText(state.data.LastScan);
        } else {
            scanStatus.textContent = '';
        }

        kit.clear(scanBanners);
        const last = state.data && state.data.LastScan;
        if (!running && last && last.Outcome === 'Failed') {
            scanBanners.append(kit.notice({ kind: 'error', text: last.Error ? kit.t('scan.failed', { error: kit.text.isolate(last.Error) }) : kit.t('scan.failedNoError') }));
        } else if (!running && last && last.Outcome === 'Cancelled') {
            scanBanners.append(kit.notice({ kind: 'info', text: kit.t('scan.cancelled') }));
        }

        if (scan.startError) {
            scanBanners.append(kit.notice({ kind: 'error', text: kit.t('scan.startFailed', { reason: trServerText(scan.startError) }) }));
        }

        if (scan.followError) {
            scanBanners.append(kit.notice({ kind: 'error', text: kit.t('scan.followFailed', { reason: trServerText(scan.followError) }) }));
        }

        if (scan.taskError) {
            scanBanners.append(kit.notice({ kind: 'info', text: kit.t('scan.taskFailed', { reason: trServerText(scan.taskError) }), action: { label: kit.t('page.retry'), onClick: loadTask } }));
        } else if (scan.taskLoaded && !scan.task) {
            scanBanners.append(kit.notice({ kind: 'info', text: kit.t('scan.noTask') }));
        }
    }

    // ---------------------------------------------------------------- the list

    // The page of candidates; a later read wins. focusAfter: where the focus goes when the control that had it went
    // with the rows (a page, a dismissal).
    function load(focusAfter) {
        const generation = ++state.generation;
        state.loading = true;
        if (!state.data && !state.error) {
            kit.clear(message).append(kit.notice({ kind: 'info', text: kit.t('page.loading') }));
        }

        return kit.settle(trGet('Candidates', { query: { startIndex: state.start, limit: TR_CANDIDATES_PAGE } })).then(function (result) {
            if (generation !== state.generation) {
                return null;
            }

            state.loading = false;
            state.loaded = true;
            if (!result.ok) {
                state.error = result.error;
                state.data = null;
                render(focusAfter);
                return null;
            }

            const page = result.value || {};
            const items = Array.isArray(page.Items) ? page.Items : [];
            const total = Number(page.TotalRecordCount) || 0;
            if (items.length === 0 && state.start > 0) {
                // The last page emptied (a dismissal, a rename): the last page there is, or the first.
                state.start = total > 0 ? Math.max(0, Math.floor((total - 1) / TR_CANDIDATES_PAGE) * TR_CANDIDATES_PAGE) : 0;
                return load(focusAfter);
            }

            state.error = null;
            state.data = page;
            // A selection keeps the rows still on the page.
            const kept = {};
            items.forEach(function (candidate) {
                if (state.selected[kit.id(candidate.Id)]) {
                    kept[kit.id(candidate.Id)] = true;
                }
            });
            state.selected = kept;
            render(focusAfter);
            if (scanRunning()) {
                schedule();
            }

            return null;
        });
    }

    function scheduleSentence() {
        const settings = ctx.settings();
        const schedule = settings && settings.CandidateScanSchedule;
        return kit.t(schedule === 'Weekly' || schedule === 'Daily' || schedule === 'Manual' ? 'cand.schedule.' + schedule : 'cand.schedule.none');
    }

    function render(focusAfter) {
        const active = document.activeElement;
        const hadFocus = !!active && element.contains(active);
        kit.clear(message);
        kit.clear(body);
        renderScan();
        if (state.error) {
            message.append(kit.notice({ kind: 'error', text: kit.t('cand.loadFailed', { reason: trServerText(state.error) }), action: { label: kit.t('page.retry'), onClick: function () {
                load(run);
            } } }));
            [toolbar, table, pager.element].forEach(function (node) {
                kit.setHidden(node, true);
            });
            refocus(hadFocus, focusAfter);
            return;
        }

        const page = state.data || {};
        const items = rows();
        const total = Number(page.TotalRecordCount) || 0;
        showDismissed.textContent = kit.t('cand.showDismissed', { count: (Number(page.DismissedCount) || 0).toLocaleString() });
        kit.setHidden(showDismissed, !(Number(page.DismissedCount) > 0));
        if (items.length === 0) {
            const text = scanRunning() ? kit.t('cand.emptyRunning')
                : !page.LastScan ? kit.t('cand.emptyFirst') + ' ' + scheduleSentence()
                    : kit.t('cand.empty') + ' ' + scheduleSentence();
            message.append(kit.notice({ kind: 'empty', text: text }));
        } else if (!trRenameHook() && !kit.layout.isTv()) {
            const settings = ctx.settings();
            const off = !!settings && settings.EnableWebUi === false;
            message.append(kit.notice({
                kind: 'info',
                text: kit.t(off ? 'cand.renameOff' : 'cand.renameMissing'),
                action: off ? { label: kit.t('cand.openSettings'), onClick: function () {
                    ctx.openTab('Settings');
                } } : undefined
            }));
        }

        items.forEach(function (candidate) {
            body.append(row(candidate));
        });
        kit.setHidden(table, items.length === 0);
        // The toolbar stays while Dismissed has items, so the way to them is there with an empty list too.
        kit.setHidden(toolbar, items.length === 0 && !(Number(page.DismissedCount) > 0));
        kit.setHidden(selectAll.element, items.length === 0);
        kit.setHidden(dismissSelected, items.length === 0);
        pager.update(state.start, items.length, total, TR_CANDIDATES_PAGE);
        syncSelection();
        refocus(hadFocus, focusAfter);
    }

    // After the rows were built again, when the focus went with them: the control asked for (an element, or { id, cls,
    // index }: that row's control of the class, else the one at the same place), else the first row's first button,
    // else Run.
    function refocus(hadFocus, focusAfter) {
        // force: the focus was outside the tab (a toast's Undo, gone with its toast), and is taken back only while
        // nothing has it and the tab is shown.
        const forced = !!focusAfter && focusAfter.force === true && !element.closest('[hidden]');
        if ((!hadFocus && !forced) || !kit.focus.isLost()) {
            return;
        }

        if (focusAfter && focusAfter.cls) {
            const same = body.querySelector('tr[data-id="' + focusAfter.id + '"] .' + focusAfter.cls);
            const all = body.querySelectorAll('.' + focusAfter.cls);
            if (kit.focus.to(same) || kit.focus.to(all[Math.min(focusAfter.index || 0, all.length - 1)])) {
                return;
            }
        } else if (kit.focus.to(focusAfter)) {
            return;
        }

        if (!kit.focus.to(kit.focus.first(body.querySelectorAll('button, a[href]')))) {
            kit.focus.to(run);
        }
    }

    function row(candidate) {
        const id = kit.id(candidate.Id);
        const name = trCandidateName(candidate);
        const box = trCheckbox({ label: kit.t('cand.select', { name: kit.text.isolate(name) }), onChange: function (checked) {
            if (checked) {
                state.selected[id] = true;
            } else {
                delete state.selected[id];
            }

            syncSelection();
        } });
        box.input.checked = !!state.selected[id];
        box.input.setAttribute('data-id', id);

        return trEl('tr', { class: trClass('candidate'), 'data-id': id }, [
            trEl('td', { class: trClass('col-colSelect') }, [box.element]),
            trEl('td', { class: trClass('title-cell') }, titleCell(candidate)),
            trEl('td', null, trEl('ul', { class: trClass('tracks') }, (candidate.Tracks || []).map(trackItem))),
            trEl('td', { class: trClass('score'), text: String(Number(candidate.Score) || 0) }),
            trEl('td', { class: trClass('row-actions') }, actions(candidate, id, name))
        ]);
    }

    function titleCell(candidate) {
        const nodes = [];
        if (candidate.Type === 'Episode' && candidate.SeriesName) {
            nodes.push(trEl('div', { class: trClass('series') }, [trName(candidate.SeriesName), ' ' + trEpisodeNumber(candidate)]));
        }

        nodes.push(trEl('div', { class: trClass('title') }, [
            trName(candidate.Name || ''),
            trYearShown(candidate) ? ' (' + candidate.Year + ')' : null
        ]));
        if (candidate.PrimaryItemId && candidate.Path) {
            // One version of several: which file.
            nodes.push(trEl('div', { class: trClass('hint') }, kit.tNodes('cand.file', null, { name: trName(trLeaf(candidate.Path)) })));
        }

        return nodes;
    }

    function trackItem(track) {
        const facts = [trLanguageText(track.Language), trCodecText(track.Codec), trChannelsText(track.Channels),
            Number(track.BitRate) > 0 ? Math.round(Number(track.BitRate) / 1000) + ' kb/s' : '',
            kit.t('cand.score', { score: Number(track.Score) || 0 })].filter(Boolean);
        const shown = track.Title ? trName(track.Title, trClass('track-name')) : trEl('em', { class: trClass('track-name'), text: kit.t('cand.noName') });
        const reasons = (track.Reasons || []).map(function (reason) {
            const key = 'cand.reason.' + reason.Code;
            const text = kit.t(key);
            // A reason this page has no words for (a newer server's) in the server's own sentence, which may quote a name.
            return trEl('li', { 'data-code': String(reason.Code || ''), text: text === key ? kit.text.isolate(reason.Text || reason.Code || '') : text });
        });
        if (track.Kind && kit.t('cand.kind.' + track.Kind) !== 'cand.kind.' + track.Kind) {
            reasons.push(trEl('li', { class: trClass('kind'), text: kit.t('cand.kind.' + track.Kind) }));
        }

        return trEl('li', { class: trClass('track'), 'data-position': String(track.AudioPosition) }, [
            trEl('div', { class: trClass('track-head') }, [
                trEl('strong', { text: kit.t('cand.track', { position: track.AudioPosition }) }),
                ': ',
                shown,
                facts.length ? ' · ' + facts.join(' · ') : null
            ]),
            trEl('ul', { class: trClass('reasons') }, reasons)
        ]);
    }

    function actions(candidate, id, name) {
        const nodes = [];
        const hook = trRenameHook();
        if (hook) {
            const rename = kit.button(kit.t('cand.rename'), { className: trClass('rename') });
            rename.setAttribute('aria-label', kit.t('cand.renameLabel', { name: kit.text.isolate(name) }));
            rename.addEventListener('click', function () {
                const index = rows().indexOf(candidate);
                Promise.resolve(hook(id, { trigger: rename, onClose: function () {
                    load({ id: id, cls: trClass('rename'), index: index });
                } })).then(null, function (error) {
                    kit.report(error, 'Track Names dialog from the Dashboard');
                });
            });
            nodes.push(rename);
        } else {
            nodes.push(trEl('a', {
                class: kit.cls('button') + ' ' + trClass('open'),
                href: kit.itemHref(candidate.PrimaryItemId || candidate.Id),
                'aria-label': kit.t('cand.openLabel', { name: kit.text.isolate(name) }),
                text: kit.t('cand.open')
            }));
        }

        const dismiss = kit.button(kit.t('cand.dismiss'), { className: trClass('dismiss') });
        dismiss.setAttribute('aria-label', kit.t('cand.dismissLabel', { name: kit.text.isolate(name) }));
        dismiss.addEventListener('click', function () {
            dismissOne(candidate, id, name, dismiss);
        });
        nodes.push(dismiss);
        return nodes;
    }

    function syncSelection() {
        const items = rows();
        const count = items.filter(function (candidate) {
            return state.selected[kit.id(candidate.Id)];
        }).length;
        body.querySelectorAll('input[type="checkbox"]').forEach(function (input) {
            input.checked = !!state.selected[input.getAttribute('data-id')];
        });
        selectAll.input.checked = items.length > 0 && count === items.length;
        selectAll.input.indeterminate = count > 0 && count < items.length;
        dismissSelected.textContent = count ? kit.t('cand.dismissSelected', { count: count }) : kit.t('cand.dismissSelectedNone');
        dismissSelected.setAttribute('aria-disabled', count && !state.bulkBusy ? 'false' : 'true');
    }

    // One "Not a commentary": at once (Undo in the toast takes it back), then the list again.
    function dismissOne(candidate, id, name, button) {
        if (button.getAttribute('aria-disabled') === 'true') {
            return;
        }

        button.setAttribute('aria-disabled', 'true');
        const index = rows().indexOf(candidate);
        kit.settle(trPost('Candidates/' + id + '/Dismiss')).then(function (result) {
            if (result.ok) {
                delete state.selected[id];
                kit.toast(kit.t('cand.dismissed', { name: kit.text.isolate(name) }), { action: { label: kit.t('cand.dismissedUndo'), onClick: function () {
                    kit.settle(trDelete('Candidates/' + id + '/Dismiss')).then(function (undone) {
                        kit.toast(undone.ok ? kit.t('cand.dismissedBack', { name: kit.text.isolate(name) }) : trServerText(undone.error));
                        // The item comes back with the next check; the focus goes where its row was.
                        load({ id: id, cls: trClass('dismiss'), index: index, force: true });
                    });
                } } });
            } else if (result.error && result.error.status === 404) {
                kit.toast(kit.t('cand.dismissGone'));
            } else {
                button.setAttribute('aria-disabled', 'false');
                kit.clear(message).append(kit.notice({ kind: 'error', text: trServerText(result.error) }));
                return;
            }

            load({ id: id, cls: trClass('dismiss'), index: index });
        });
    }

    // The selected rows "Not a commentary", after a question.
    function onDismissSelected() {
        if (dismissSelected.getAttribute('aria-disabled') === 'true' || state.bulkBusy) {
            return;
        }

        const ids = rows().map(function (candidate) {
            return kit.id(candidate.Id);
        }).filter(function (id) {
            return state.selected[id];
        });
        if (!ids.length) {
            return;
        }

        const count = ids.length === 1 ? kit.t('cand.item') : kit.t('cand.items', { count: ids.length });
        kit.confirm({
            title: kit.t('cand.confirmTitle', { count: count }),
            message: kit.t('cand.confirmText'),
            confirmLabel: kit.t('cand.confirmButton'),
            danger: true,
            returnFocus: dismissSelected
        }).then(function (yes) {
            if (!yes) {
                return;
            }

            // Off until the answer, whatever the selection does meanwhile.
            state.bulkBusy = true;
            dismissSelected.setAttribute('aria-disabled', 'true');
            kit.settle(trPost('Candidates/Dismiss', { ItemIds: ids })).then(function (result) {
                state.bulkBusy = false;
                if (!result.ok) {
                    kit.clear(message).append(kit.notice({ kind: 'error', text: trServerText(result.error) }));
                    syncSelection();
                    return;
                }

                // The ones marked now: an item another administrator marked meanwhile isn't counted again.
                const done = ((result.value && result.value.Items) || []).filter(function (item) {
                    return !item.AlreadyDismissed;
                }).length;
                const missing = ((result.value && result.value.NotFound) || []).length;
                const counted = function (count) {
                    return count === 1 ? kit.t('cand.item') : kit.t('cand.items', { count: count });
                };
                state.selected = {};
                kit.toast((done || !missing ? kit.t('cand.dismissedMany', { count: counted(done) }) : '')
                    + (done && missing ? ' ' : '')
                    + (missing ? kit.t('cand.dismissedNotFound', { count: counted(missing) }) : ''));
                load(dismissSelected);
            });
        });
    }

    // ---------------------------------------------------------------- Dismissed

    function setView(view) {
        state.view = view;
        [[listView, 'list'], [dismissedView, 'dismissed']].forEach(function (pair) {
            if (pair[1] === view) {
                pair[0].removeAttribute('hidden');
            } else {
                pair[0].setAttribute('hidden', '');
            }
        });
        if (view === 'dismissed') {
            dis.start = 0;
            dis.note = null;
            loadDismissed(back);
            kit.focus.to(back);
        } else {
            load(showDismissed);
            kit.focus.to(kit.focus.first([showDismissed, run]));
        }
    }

    function loadDismissed(focusAfter) {
        const generation = ++dis.generation;
        if (!dis.data) {
            kit.clear(disMessage).append(kit.notice({ kind: 'info', text: kit.t('page.loading') }));
        }

        return kit.settle(trGet('Candidates/Dismissed', { query: { startIndex: dis.start, limit: TR_DISMISSED_PAGE } })).then(function (result) {
            if (generation !== dis.generation || !result.ok) {
                return [result, {}];
            }

            return ctx.users.names(((result.value && result.value.Items) || []).map(function (item) {
                return item.DismissedBy ? kit.id(item.DismissedBy) : null;
            })).then(function (users) {
                return [result, users];
            });
        }).then(function (results) {
            if (generation !== dis.generation) {
                return null;
            }

            const result = results[0];
            if (!result.ok) {
                dis.error = result.error;
                dis.data = null;
            } else {
                const page = result.value || {};
                const total = Number(page.TotalRecordCount) || 0;
                if (!(page.Items || []).length && dis.start > 0) {
                    dis.start = total > 0 ? Math.max(0, Math.floor((total - 1) / TR_DISMISSED_PAGE) * TR_DISMISSED_PAGE) : 0;
                    return loadDismissed(focusAfter);
                }

                dis.error = null;
                dis.data = page;
            }

            renderDismissed(results[1], focusAfter);
            return null;
        });
    }

    function renderDismissed(users, focusAfter) {
        const active = document.activeElement;
        const hadFocus = !!active && dismissedView.contains(active);
        kit.clear(disMessage);
        kit.clear(disBody);
        if (dis.note) {
            disMessage.append(kit.notice({ kind: 'info', text: dis.note }));
        }

        if (dis.error) {
            disMessage.append(kit.notice({ kind: 'error', text: kit.t('dis.loadFailed', { reason: trServerText(dis.error) }), action: { label: kit.t('page.retry'), onClick: function () {
                loadDismissed(back);
            } } }));
            kit.setHidden(disTable, true);
            kit.setHidden(disPager.element, true);
        } else {
            const items = (dis.data && dis.data.Items) || [];
            if (!items.length) {
                disMessage.append(kit.notice({ kind: 'empty', text: kit.t('dis.empty') }));
            }

            items.forEach(function (item) {
                disBody.append(dismissedRow(item, users));
            });
            kit.setHidden(disTable, !items.length);
            disPager.update(dis.start, items.length, Number(dis.data && dis.data.TotalRecordCount) || 0, TR_DISMISSED_PAGE);
        }

        if (hadFocus && kit.focus.isLost() && !kit.focus.to(focusAfter)) {
            kit.focus.to(kit.focus.first(disBody.querySelectorAll('button')) || back);
        }
    }

    function dismissedRow(item, users) {
        const id = kit.id(item.Id);
        const name = String(item.Name || '');
        const undo = kit.button(kit.t('dis.undo'), { className: trClass('undo') });
        undo.setAttribute('aria-label', kit.t('dis.undoLabel', { name: kit.text.isolate(name) }));
        undo.addEventListener('click', function () {
            if (undo.getAttribute('aria-disabled') === 'true') {
                return;
            }

            undo.setAttribute('aria-disabled', 'true');
            kit.settle(trDelete('Candidates/' + id + '/Dismiss')).then(function (result) {
                dis.note = null;
                if (result.ok) {
                    kit.toast(kit.t('cand.dismissedBack', { name: kit.text.isolate(name) }));
                } else if (result.error && result.error.status === 404) {
                    dis.note = kit.t('dis.gone');
                } else {
                    dis.note = trErrorText(result.error);
                }

                loadDismissed(back);
            });
        });
        const who = item.DismissedBy ? (users[kit.id(item.DismissedBy)] || kit.t('who.former')) : kit.t('who.apiKey');
        return trEl('tr', { class: trClass('dismissed'), 'data-id': id }, [
            trEl('td', null, [
                trEl('div', { class: trClass('title') }, [trName(name)]),
                item.Path ? trEl('div', { class: trClass('hint') }, kit.tNodes('cand.file', null, { name: trName(trLeaf(item.Path)) })) : null
            ]),
            trEl('td', null, kit.tNodes('dis.by', { when: kit.format.dateTime(item.DismissedUtc) }, { who: trName(who) })),
            trEl('td', { class: trClass('row-actions') }, [undo])
        ]);
    }

    // Read again, at the same page (the selection keeps the rows still there): the list or Dismissed, and the task.
    function again() {
        ctx.users.forget();
        if (state.view === 'dismissed') {
            dis.note = null;
            loadDismissed();
        } else {
            load();
        }

        loadTask();
    }

    return {
        element: element,
        // The settings arrived or changed: the words that follow them (the schedule, the web client's script).
        update: function () {
            if (state.loaded && !state.loading) {
                render();
            }
        },
        // The first show loads the list and the task; each later show reads them again (History's Undo, a check run
        // elsewhere, the settings' schedule), as does a view jellyfin-web kept and shows again.
        show: function () {
            if (!state.loaded) {
                if (!state.loading) {
                    load();
                    loadTask();
                }

                return;
            }

            again();
        },
        reload: function () {
            if (state.loaded) {
                again();
            }
        }
    };
}
