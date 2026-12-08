// The History tab: GET …/History, the newest change first, 50 a page, of one item when "Only this item" was chosen:
// when, who (the user's name from Jellyfin's users; an API key; Track Names itself), the item (and its version), the
// track, the old and the new name (or what happened, for Track Names' own entries and "Not a commentary"), where (in
// Jellyfin, later in the file) and the source; and Undo for an entry that can be undone. An undo that the server refuses
// (409: the track changed since, say) says why next to its row; one that worked reads the page again, which then starts
// with the undo's own entry, and the focus goes to the undone entry's row (never to another Undo, which a second Enter
// would press). The tab is read again each time it is shown, at the same page: the other tabs change what it lists.
// Above the list, each write into a file that needs attention (GET …/Jobs, its State NeedsAttention): the file, why, and
// the two ways to settle it, "Try the restore again" (POST …/Jobs/{id}/Restore, when the backup is kept) and "Keep the
// file as it is now" (POST …/Jobs/{id}/Keep, asked first: the backup is deleted). Either reads the tab again.
const TR_HISTORY_PAGE = 50;

function trHistoryTab(ctx) {
    const state = { start: 0, data: null, error: null, users: {}, loaded: false, loading: false, generation: 0, item: null, refusals: {}, note: null, jobs: [], jobNotes: {}, jobsGeneration: 0 };

    const chips = trEl('div', { id: 'TrackNamesHistoryFilter', class: trClass('chips') });
    const message = trEl('div', { id: 'TrackNamesHistoryMessage' });
    const attention = trEl('div', { id: 'TrackNamesAttention', role: 'region', 'aria-label': kit.t('hist.attention.region') });
    const body = trEl('tbody');
    const table = trEl('table', { id: 'TrackNamesHistoryTable', class: trClass('table') + ' ' + trClass('history') }, [
        trEl('thead', null, trEl('tr', null, ['colWhen', 'colWho', 'colItem', 'colTrack', 'colChange', 'colWhere', 'colSource', 'colUndo'].map(function (key) {
            return trEl('th', { scope: 'col', text: kit.t('hist.' + key) });
        }))),
        body
    ]);
    const pager = trPager('TrackNamesHistory', function (step) {
        state.start = Math.max(0, state.start + step * TR_HISTORY_PAGE);
        state.refusals = {};
        load(step > 0 ? pager.next : pager.previous);
    });
    const element = trEl('div', { class: trClass('section') + ' ' + trClass('wide') }, [
        trEl('h3', { class: trClass('heading'), text: kit.t('hist.title') }),
        trEl('p', { class: trClass('hint'), text: kit.t('hist.intro') }),
        attention,
        chips,
        message,
        trEl('div', { class: trClass('scroll') }, [table]),
        pager.element
    ]);
    kit.setHidden(table, true);
    kit.setHidden(pager.element, true);
    kit.setHidden(chips, true);
    kit.setHidden(attention, true);

    // The jobs that need attention; a failed read shows nothing (the list below says what failed, if it did too).
    function loadAttention() {
        const generation = ++state.jobsGeneration;
        return kit.settle(trGet('Jobs')).then(function (result) {
            if (generation !== state.jobsGeneration || !result.ok) {
                return;
            }

            state.jobs = (result.value || []).filter(function (job) {
                return job && job.State === 'NeedsAttention';
            });
            renderAttention();
        });
    }

    function renderAttention(focusId) {
        kit.clear(attention);
        state.jobs.forEach(function (job) {
            attention.append(attentionBox(job));
        });
        kit.setHidden(attention, !state.jobs.length);
        if (focusId) {
            kit.focus.to(attention.querySelector('[data-job="' + focusId + '"]'));
        }
    }

    function attentionBox(job) {
        const id = kit.id(job.Id);
        const name = String(job.ItemName || job.Path || '');
        const actions = trEl('div', { class: trClass('row-actions') });

        // A write that checked out is only recorded, never put back.
        if (job.Written) {
            const finish = kit.button(kit.t('hist.attention.finish'), { className: trClass('attention-finish') });
            finish.setAttribute('aria-label', kit.t('hist.attention.finishLabel', { name: kit.text.isolate(name) }));
            finish.addEventListener('click', function () {
                onSettle(job, 'Finish', finish);
            });
            actions.append(finish);
        } else if (job.BackupKept) {
            const restore = kit.button(kit.t('hist.attention.restore'), { className: trClass('attention-restore') });
            restore.setAttribute('aria-label', kit.t('hist.attention.restoreLabel', { name: kit.text.isolate(name) }));
            restore.addEventListener('click', function () {
                onSettle(job, 'Restore', restore);
            });
            actions.append(restore);
        }

        const keep = kit.button(kit.t('hist.attention.keep'), { className: trClass('attention-keep') });
        keep.setAttribute('aria-label', kit.t('hist.attention.keepLabel', { name: kit.text.isolate(name) }));
        keep.addEventListener('click', function () {
            onSettle(job, 'Keep', keep);
        });
        actions.append(keep);
        const box = trEl('div', { class: trClass('attention'), 'data-job': id, tabindex: '-1' }, [
            trEl('h4', { class: trClass('attention-title'), text: kit.t(job.Written ? 'hist.attention.titleWritten' : 'hist.attention.title') }),
            trEl('div', { class: trClass('title') }, [trName(name)]),
            trEl('div', { class: trClass('hint') }, [trName(String(job.Path || ''))]),
            trEl('p', { class: trClass('attention-message'), text: kit.text.isolate(String(job.Message || '')) }),
            actions
        ]);
        if (state.jobNotes[id]) {
            box.append(trEl('p', { class: trClass('refusal'), role: 'alert', text: state.jobNotes[id] }));
        }

        return box;
    }

    function onSettle(job, action, button) {
        if (button.getAttribute('aria-disabled') === 'true') {
            return;
        }

        const id = kit.id(job.Id);
        const name = String(job.ItemName || job.Path || '');
        const asked = action === 'Keep'
            ? kit.confirm({
                title: kit.t('hist.attention.keepTitle'),
                message: kit.t(job.Written ? 'hist.attention.keepWrittenMessage' : 'hist.attention.keepMessage', { name: kit.text.isolate(name) }),
                confirmLabel: kit.t('hist.attention.keepConfirm'),
                danger: true,
                returnFocus: button
            })
            : Promise.resolve(true);
        asked.then(function (yes) {
            if (!yes) {
                return;
            }

            button.setAttribute('aria-disabled', 'true');
            delete state.jobNotes[id];
            kit.settle(trPost('Jobs/' + id + '/' + action)).then(function (result) {
                if (result.ok) {
                    const job = result.value || {};
                    if (job.State === 'NeedsAttention') {
                        state.jobNotes[id] = kit.t(job.Written ? 'hist.attention.stillNotRecorded' : 'hist.attention.stillFailed');
                    } else if (action === 'Finish') {
                        kit.toast(kit.t('hist.attention.finished'));
                    } else if (action === 'Keep') {
                        kit.toast(kit.t(job.Written ? 'hist.attention.keptWritten' : 'hist.attention.kept'));
                    } else {
                        kit.toast(kit.t('hist.attention.restored'));
                    }
                } else {
                    state.jobNotes[id] = trServerText(result.error);
                }

                // Read both again: the job's new state, and the history line it left.
                loadAttention().then(function () {
                    if (!kit.focus.to(attention.querySelector('[data-job="' + id + '"]'))) {
                        kit.focus.to(body.querySelector('tr'));
                    }
                });
                load();
            });
        });
    }

    // The page of entries, then the names of the users it names; a later read wins.
    function load(focusAfter) {
        const generation = ++state.generation;
        state.loading = true;
        if (!state.data && !state.error) {
            kit.clear(message).append(kit.notice({ kind: 'info', text: kit.t('page.loading') }));
        }

        const query = { startIndex: state.start, limit: TR_HISTORY_PAGE };
        if (state.item) {
            query.itemId = state.item.id;
        }

        return kit.settle(trGet('History', { query: query })).then(function (result) {
            if (generation !== state.generation || !result.ok) {
                return { result: result, users: {} };
            }

            const ids = ((result.value && result.value.Items) || []).map(function (entry) {
                return entry.ChangedBy ? kit.id(entry.ChangedBy) : null;
            });
            return ctx.users.names(ids).then(function (users) {
                return { result: result, users: users };
            });
        }).then(function (got) {
            if (generation !== state.generation) {
                return null;
            }

            state.loading = false;
            state.loaded = true;
            state.users = got.users || {};
            const result = got.result;
            if (!result.ok) {
                state.error = result.error;
                state.data = null;
            } else {
                const page = result.value || {};
                const total = Number(page.TotalRecordCount) || 0;
                if (!(page.Items || []).length && state.start > 0) {
                    // The page emptied: the last page there is, or the first.
                    state.start = total > 0 ? Math.max(0, Math.floor((total - 1) / TR_HISTORY_PAGE) * TR_HISTORY_PAGE) : 0;
                    return load(focusAfter);
                }

                state.error = null;
                state.data = page;
            }

            render(focusAfter);
            return null;
        });
    }

    function filterBy(item) {
        state.item = item;
        state.start = 0;
        state.refusals = {};
        state.note = null;
        load();
    }

    function render(focusAfter) {
        const active = document.activeElement;
        const hadFocus = !!active && element.contains(active);
        kit.clear(message);
        kit.clear(body);
        kit.clear(chips);
        if (state.item) {
            const clear = trEl('button', { type: 'button', class: kit.cls('button') + ' ' + trClass('chip'), 'aria-label': kit.t('hist.filterClear', { name: kit.text.isolate(state.item.name) }) },
                kit.tNodes('hist.filter', null, { name: trName(state.item.name) }).concat([' ×']));
            clear.id = 'TrackNamesHistoryFilterClear';
            clear.addEventListener('click', function () {
                filterBy(null);
            });
            chips.append(clear);
        }

        kit.setHidden(chips, !state.item);
        if (state.note) {
            message.append(kit.notice({ kind: 'info', text: state.note }));
        }

        if (state.error) {
            message.append(kit.notice({ kind: 'error', text: kit.t('hist.loadFailed', { reason: trServerText(state.error) }), action: { label: kit.t('page.retry'), onClick: function () {
                load();
            } } }));
            kit.setHidden(table, true);
            kit.setHidden(pager.element, true);
        } else {
            const items = (state.data && state.data.Items) || [];
            if (!items.length) {
                message.append(kit.notice({ kind: 'empty', text: kit.t(state.item ? 'hist.emptyItem' : 'hist.empty') }));
            }

            items.forEach(function (entry) {
                body.append(row(entry));
            });
            kit.setHidden(table, !items.length);
            pager.update(state.start, items.length, Number(state.data && state.data.TotalRecordCount) || 0, TR_HISTORY_PAGE);
        }

        if (hadFocus && kit.focus.isLost()) {
            if (focusAfter && focusAfter.row) {
                // A row (focusable, out of the tab order) rather than a control in it: an Undo there would be pressed
                // again by the next Enter.
                if (kit.focus.to(body.querySelector('tr[data-id="' + focusAfter.row + '"]'))) {
                    return;
                }
            } else if (kit.focus.to(focusAfter)) {
                return;
            }

            kit.focus.to(body.querySelector('tr') || chips.querySelector('button') || kit.focus.first([pager.previous, pager.next]));
        }
    }

    function who(entry) {
        if (entry.ChangedBy) {
            return state.users[kit.id(entry.ChangedBy)] || kit.t('who.former');
        }

        return entry.Source === 'system' ? kit.t('who.plugin') : kit.t('who.apiKey');
    }

    function known(key, fallback) {
        const text = kit.t(key);
        return text === key ? String(fallback === undefined || fallback === null ? '' : fallback) : text;
    }

    // What changed: old → new for a rename, a reset and a name the file now has; a sentence for the others.
    function change(entry) {
        const kind = String(entry.Kind || '');
        const nodes = [trEl('div', { class: trClass('change-kind'), text: known('hist.kind.' + kind, kind) })];
        if (kind === 'rename' || kind === 'reset' || kind === 'dropped' || kind === 'stale') {
            const old = entry.OldName ? trName(entry.OldName) : trEl('em', { text: kit.t('hist.noName') });
            const next = entry.NewName ? trName(entry.NewName) : trEl('em', { text: kit.t('hist.noName') });
            const line = trEl('div', { class: trClass('change-names') }, [old, ' → ', next]);
            if (kind === 'reset') {
                line.append(' ', trEl('span', { class: trClass('hint-inline'), text: kit.t('hist.fileName') }));
            } else if (kind === 'rename' && entry.NameKind) {
                line.append(' ', trEl('span', { class: trClass('hint-inline'), text: '(' + known('hist.nameKind.' + entry.NameKind, entry.NameKind) + ')' }));
            }

            nodes.push(line);
        }

        if (entry.Detail) {
            nodes.push(trEl('div', { class: trClass('hint'), text: kit.text.isolate(entry.Detail) }));
        }

        if (entry.UndoOf) {
            nodes.push(trEl('div', { class: trClass('hint'), text: kit.t('hist.undoOf') }));
        }

        return nodes;
    }

    function itemName(entry) {
        return String(entry.ItemName || entry.VersionName || '');
    }

    function row(entry) {
        const id = kit.id(entry.Id);
        const name = itemName(entry);
        const item = [trEl('div', { class: trClass('title') }, [trName(name)])];
        if (entry.VersionName && entry.VersionName !== entry.ItemName) {
            item.push(trEl('div', { class: trClass('hint') }, [trName(entry.VersionName)]));
        }

        if (!state.item && entry.ItemId) {
            const only = kit.linkButton(kit.t('hist.onlyItem'), function () {
                filterBy({ id: kit.id(entry.ItemId), name: name });
            }, { class: kit.cls('link') + ' ' + trClass('only'), 'aria-label': kit.t('hist.onlyItemLabel', { name: kit.text.isolate(name) }) });
            item.push(only);
        }

        const undoCell = trEl('td', { class: trClass('row-actions') });
        if (entry.UndoneBy) {
            undoCell.append(trEl('span', { class: trClass('undone'), text: kit.t('hist.undone') }));
        } else if (entry.Undoable) {
            const undo = kit.button(kit.t('hist.undo'), { className: trClass('undo') });
            undo.setAttribute('aria-label', kit.t('hist.undoLabel', { name: kit.text.isolate(name) }));
            undo.addEventListener('click', function () {
                onUndo(entry, id, undo);
            });
            undoCell.append(undo);
        }

        if (state.refusals[id]) {
            undoCell.append(trEl('p', { class: trClass('refusal'), role: 'alert', text: state.refusals[id] }));
        }

        const where = entry.Where ? known('hist.where.' + entry.Where, entry.Where) : kit.t('hist.where.none');
        return trEl('tr', { class: trClass('entry'), 'data-id': id, 'data-kind': String(entry.Kind || ''), tabindex: '-1' }, [
            trEl('td', null, [trEl('time', { datetime: String(entry.ChangedUtc || ''), text: kit.format.dateTime(entry.ChangedUtc) })]),
            trEl('td', null, [trName(who(entry))]),
            trEl('td', null, item),
            trEl('td', { text: entry.AudioPosition ? kit.t('hist.track', { position: entry.AudioPosition }) : kit.t('hist.noTrack') }),
            trEl('td', null, change(entry)),
            trEl('td', { text: where }),
            trEl('td', { text: known('hist.source.' + entry.Source, entry.Source) }),
            undoCell
        ]);
    }

    function onUndo(entry, id, button) {
        if (button.getAttribute('aria-disabled') === 'true') {
            return;
        }

        button.setAttribute('aria-disabled', 'true');
        delete state.refusals[id];
        state.note = null;
        kit.settle(trPost('History/' + id + '/Undo')).then(function (result) {
            if (result.ok) {
                kit.toast(kit.t('hist.undoneToast'));
                load({ row: id });
                return;
            }

            const status = result.error && result.error.status;
            if (status === 409) {
                // Why it can't be undone, next to its row; nothing changed, so the page stays as it is.
                state.refusals[id] = trServerText(result.error);
                const cell = button.parentNode;
                const old = cell && cell.querySelector('.' + trClass('refusal'));
                if (old) {
                    old.remove();
                }

                button.setAttribute('aria-disabled', 'false');
                if (cell) {
                    cell.append(trEl('p', { class: trClass('refusal'), role: 'alert', text: state.refusals[id] }));
                }

                return;
            }

            state.note = status === 404 ? kit.t('hist.gone') : trErrorText(result.error);
            load({ row: id });
        });
    }

    // Read again, at the same page: what other tabs or another administrator changed, and the users' names anew.
    function again() {
        state.refusals = {};
        state.note = null;
        state.jobNotes = {};
        ctx.users.forget();
        loadAttention();
        load();
    }

    return {
        element: element,
        update: function () {},
        // The first show loads the history; each later one reads it again (a rename or a dismissal on Candidates).
        show: function () {
            if (!state.loaded) {
                if (!state.loading) {
                    loadAttention();
                    load();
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
