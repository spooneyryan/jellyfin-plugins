// The rename dialog: a kit.nativeDialog (jellyfin-web's dialogHelper: history-enabled, so Back closes it and never
// leaves the page), opened after the menu's sheet closed. It loads the item's tracks (GET /Items/{id}/Tracks) and the
// item as jellyfin-web reads it (what every client shows now), and shows one row per audio track: its number, what
// Jellyfin shows now, its language, codec and channels, the file's own name when a kept name hides it, a name box, the
// Commentary button (NamePattern), a kind, Reset for a kept name, and a set-aside (stale) name with its reason. Below
// them, where to save; then Save shows a preview of the change before it is applied (55-dialog-save.js). Every value
// from the server is written as text, names in their own <bdi>.
//
// Size: dialogHelper's default (small: 60% by 80% of a large window, the whole window below 80em by 45em), as Library
// Maintenance's Move; the header and the footer are the dialog's own rows and only the tracks between them scroll.
//
// Keys and focus: Tab stays inside the dialog and Escape closes it on every layout (the kit's trapFocus); the focus
// starts on the first name box once the tracks have loaded, on Close while they load or failed (autoFocus: false, or
// dialogHelper would move it to the header's back button when its entry animation ends); once closed, the focus goes
// back to what opened the menu (the card's or row's menu button, the details page's More: the kit's ctx.trigger).
// While a save runs nothing closes it (canClose; Back and Cancel wait too); the browser's Back can't be refused, so a
// save that ends after the dialog closed says how it went in a toast.
//
// Save and Back change their meaning with the mode (Save previews, then "Save changes" applies): for TR_MODE_GUARD_MS
// after a change of mode both ignore clicks, so a double click on Save never skips the preview, and a held Enter's
// repeats never press them at all.

const TR_DIALOG_TITLE = 'Rename audio tracks';

// Writing names into files (Part 2): "Also in the file" can be chosen for an MKV file when the server says a write
// could run now (FileWrite.Available); otherwise it is shown but can't be chosen, with the server's reasons under it.
// The same for MP4 and M4V, with the free space and the time a copy takes said.
const TR_FILE_WRITES = true;
const TR_FILE_WRITABLE = Object.freeze(['mkv', 'mp4', 'm4v']);
const TR_FILE_CONTAINERS = Object.freeze(['mkv', 'mp4', 'm4v']);
// The refusals that say the file can't take a name at all (the option isn't shown then, only the sentence).
const TR_FILE_KIND_CODES = Object.freeze(['UnsupportedContainer', 'Shortcut', 'DiscFolder']);

// The longest name, in characters (the server's rule, TrackNameRules).
const TR_MAX_NAME = 120;

// How long Save and Back ignore clicks after their meaning changed.
const TR_MODE_GUARD_MS = 400;

// .NET's string.Trim() (char.IsWhiteSpace), the server's trim of a name: not JavaScript's, which also trims U+FEFF and
// keeps U+0085.
const TR_SPACE = '[\\t\\n\\u000b\\f\\r \\u0085\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000]';
const TR_TRIM = new RegExp('^' + TR_SPACE + '+|' + TR_SPACE + '+$', 'g');

function trTrimName(value) {
    return String(value === undefined || value === null ? '' : value).replace(TR_TRIM, '');
}

function trCls(name) {
    return kit.cls('rename-' + name);
}

const trEl = kit.h;

const trDialogs = { open: null, ids: 0 };

// opts: { itemId, trigger }: trigger is what opened the menu, the focus's place after closing.
function trOpenRenameDialog(opts) {
    if (trDialogs.open && !trDialogs.open.closed) {
        return trDialogs.open;
    }

    const dialog = kit.nativeDialog({ title: TR_DIALOG_TITLE, trapFocus: true, autoFocus: false, returnFocus: opts.trigger || null, canClose: function () {
        return !session.busy;
    } });
    const session = {
        itemId: opts.itemId,
        dialog: dialog,
        data: null,
        native: null,
        rows: [],
        mode: 'loading',
        footerMode: null,
        modeAt: 0,
        busy: false,
        closed: false
    };
    trDialogs.open = session;
    dialog.panel.classList.add(trCls('panel'));

    const intro = trEl('div', { class: trCls('intro') });
    // The place for "Find names with AI" (1.1): a row of tools above the tracks, empty and hidden until it has one.
    const tools = trEl('div', { class: trCls('tools') });
    kit.setHidden(tools, true);
    const message = trEl('div', { class: trCls('message'), role: 'alert' });
    const content = trEl('div', { class: trCls('content') });
    const preview = trEl('section', { class: trCls('preview'), 'aria-labelledby': kit.cls('rename-preview-title') });
    kit.setHidden(preview, true);
    const status = trEl('p', { class: trCls('status'), role: 'status', 'aria-live': 'polite' });
    const cancel = kit.button('Cancel', { className: trCls('cancel'), onClick: function () {
        if (session.busy || !trSettled(session)) {
            return;
        }

        if (session.mode === 'preview') {
            trShowEdit(session);
        } else {
            dialog.close();
        }
    } });
    const save = kit.button('Save', { variant: 'primary', className: trCls('save'), onClick: function () {
        if (session.busy || !trSettled(session)) {
            return;
        }

        if (session.mode === 'preview') {
            trApply(session);
        } else {
            trPreview(session);
        }
    } });
    [cancel, save].forEach(function (button) {
        button.addEventListener('keydown', trIgnoreRepeat);
    });
    const footer = trEl('div', { class: trCls('footer') }, [status, trEl('div', { class: trCls('footer-buttons') }, [cancel, save])]);
    kit.append(dialog.body, intro, tools, message, content, preview);
    // Below the scrolling content, in the dialog itself (a column: the header, the content, this), so Save is always in
    // view; kit.dialog's fallback panel is a column too.
    kit.append(dialog.panel, footer);
    Object.assign(session, { intro: intro, tools: tools, message: message, content: content, preview: preview, status: status, cancel: cancel, save: save });

    dialog.onClose(function () {
        session.closed = true;
        if (trDialogs.open === session) {
            trDialogs.open = null;
        }
    });

    trLoad(session);
    return session;
}

// Loads (or loads again) the tracks, the item and the settings, then shows them.
function trLoad(session, after) {
    session.mode = 'loading';
    kit.clear(session.content);
    kit.clear(session.message);
    kit.setHidden(session.preview, true);
    kit.setHidden(session.content, false);
    session.status.textContent = 'Loading the tracks…';
    trFooter(session);
    trFocusLater(session, session.cancel);
    return Promise.all([trGetTracks(session.itemId), trGetNativeItem(session.itemId), trLoadMenu(false)]).then(function (answers) {
        if (session.closed) {
            return;
        }

        session.data = answers[0] || {};
        session.native = answers[1];
        trRememberTracks(session.itemId, session.data);
        trRender(session);
        if (after) {
            after();
        }
    }, function (error) {
        if (session.closed) {
            return;
        }

        if (error && error.status === 404) {
            trRemember({ ItemId: session.itemId, Eligible: false, Code: 'NotFound' });
        }

        session.mode = 'failed';
        session.status.textContent = '';
        kit.clear(session.content);
        session.content.append(trErrorBox(error, function () {
            trLoad(session);
        }));
        trFooter(session);
        trFocusLater(session, session.content.querySelector('button') || session.cancel);
    });
}

// A held Enter (or Space) repeats its keydown: a repeat never presses Save or Back (only the first press does).
function trIgnoreRepeat(event) {
    if (event.repeat && (event.key === 'Enter' || event.key === ' ' || event.key === 'Spacebar')) {
        event.preventDefault();
    }
}

// Whether the footer's buttons have meant what they say for TR_MODE_GUARD_MS.
function trSettled(session) {
    return Date.now() - session.modeAt >= TR_MODE_GUARD_MS;
}

// The buttons for the dialog's state: Cancel and Save while editing; Back and "Save changes" in the preview; Close
// alone while loading, after a failure or when nothing can be renamed. Back and Close wait while a save runs.
function trFooter(session) {
    const editing = session.mode === 'edit';
    const previewing = session.mode === 'preview';
    if (session.footerMode !== session.mode) {
        // Only between editing and the preview do the two buttons change their meaning under the pointer.
        if ((editing || previewing) && (session.footerMode === 'edit' || session.footerMode === 'preview')) {
            session.modeAt = Date.now();
        }

        session.footerMode = session.mode;
    }

    session.cancel.textContent = previewing ? 'Back' : (editing ? 'Cancel' : 'Close');
    session.save.textContent = previewing ? 'Save changes' : 'Save';
    kit.setHidden(session.save, !editing && !previewing);
    const busy = session.busy ? 'true' : 'false';
    session.save.setAttribute('aria-disabled', busy);
    session.cancel.setAttribute('aria-disabled', busy);
}

// The intro, the rows and where to save, from session.data.
function trRender(session) {
    const data = session.data;
    const tracks = Array.isArray(data.Tracks) ? data.Tracks : [];
    const inFile = tracks.filter(function (t) {
        return t.InFile !== false;
    });
    const gone = tracks.filter(function (t) {
        return t.InFile === false;
    });
    const fileWrite = data.FileWrite || null;
    const shortcut = !!(fileWrite && (fileWrite.Refusals || []).some(function (r) {
        return r.Code === 'Shortcut';
    }));

    kit.clear(session.intro);
    const leaf = trLeaf(data.Path);
    kit.append(session.intro,
        trEl('p', { class: trCls('item') }, [kit.bdi(data.Name || 'Untitled', trCls('item-name'))]),
        leaf && leaf !== data.Name ? trEl('p', { class: trCls('file') }, [kit.bdi(leaf)]) : null);

    kit.clear(session.content);
    session.rows = [];
    session.status.textContent = '';
    if (shortcut || inFile.length === 0) {
        session.mode = 'empty';
        session.content.append(trEl('p', { class: trCls('empty'), text: shortcut
            ? 'A .strm file or another shortcut has no audio tracks of its own to rename.'
            : 'This video has no audio tracks in its file, so there is nothing to rename.' }));
        gone.forEach(function (track) {
            session.rows.push(trGoneRow(session, track));
        });
        if (gone.length > 0) {
            session.mode = 'edit';
            session.content.append(trEl('ol', { class: trCls('tracks') }, session.rows.map(function (row) {
                return row.element;
            })));
        }

        trFooter(session);
        trFocusLater(session, session.cancel);
        return;
    }

    session.mode = 'edit';
    inFile.forEach(function (track) {
        session.rows.push(trTrackRow(session, track));
    });
    gone.forEach(function (track) {
        session.rows.push(trGoneRow(session, track));
    });
    const list = trEl('ol', { class: trCls('tracks'), 'aria-label': 'Audio tracks' }, session.rows.map(function (row) {
        return row.element;
    }));
    session.where = trWhere(data, fileWrite);
    kit.append(session.content,
        trEl('p', { class: trCls('hint'), text: 'Type a new name, or press Commentary. A box left empty keeps the track as it is.' }),
        list,
        session.where.element);
    trFooter(session);
    const first = session.rows.filter(function (row) {
        return row.input && !row.input.disabled;
    })[0];
    trFocusLater(session, first ? first.input : session.save);
}

// The native stream of a track (by its index): its DisplayTitle is what every client shows now.
function trNativeStream(session, track) {
    const streams = session.native && Array.isArray(session.native.MediaStreams) ? session.native.MediaStreams : [];
    return streams.filter(function (s) {
        return s.Type === 'Audio' && s.Index === track.StreamIndex;
    })[0] || null;
}

// One track of the file: its facts, its name box and buttons, and the line for its error.
function trTrackRow(session, track) {
    const position = track.AudioPosition;
    const id = kit.cls('rename-name-' + (++trDialogs.ids));
    const native = trNativeStream(session, track);
    const kept = track.Name && track.State !== 'Stale' ? String(track.Name) : '';
    const stale = track.Name && track.State === 'Stale' ? String(track.Name) : '';
    const row = {
        position: position,
        track: track,
        initialName: kept,
        initialKind: kept ? String(track.Kind || '') : '',
        reset: false
    };

    const input = kit.input({ id: id, class: trCls('name'), spellcheck: 'false', autocomplete: 'off', placeholder: kept ? '' : 'New name', 'aria-describedby': id + '-error' });
    input.value = kept;
    const kind = kit.select({ class: trCls('kind'), 'aria-label': 'Kind of track ' + position }, TR_KINDS);
    kind.value = row.initialKind;
    const commentary = kit.button('Commentary', { className: trCls('commentary'), title: 'Name it as a commentary track' });
    commentary.setAttribute('aria-label', 'Commentary: name track ' + position + ' as a commentary');
    const reset = track.Name ? kit.button('Reset', { className: trCls('reset'), title: 'Go back to the file\'s own name' }) : null;
    if (reset) {
        reset.setAttribute('aria-pressed', 'false');
        reset.setAttribute('aria-label', 'Reset track ' + position + ' to the file\'s own name');
    }

    const error = trEl('p', { id: id + '-error', class: trCls('track-error'), role: 'alert' });
    const pending = trEl('p', { class: trCls('pending') });
    kit.setHidden(pending, true);
    // The name typed is the file's own: the server keeps no name then (and so no kind), so the kind waits.
    const same = trEl('p', { class: trCls('same'), role: 'note' });
    kit.setHidden(same, true);

    const head = trEl('div', { class: trCls('track-head') }, [
        trEl('span', { class: trCls('number'), 'aria-hidden': 'true', text: String(position) }),
        trEl('div', { class: trCls('track-text') }, [
            trEl('p', { class: trCls('now') }, [
                trEl('span', { class: kit.classes(trCls('label'), trCls('sr')), text: 'Track ' + position + ' now shows: ' }),
                kit.bdi(native && native.DisplayTitle ? native.DisplayTitle : trDisplayTitle(track), trCls('now-text'))
            ]),
            trEl('p', { class: trCls('facts'), text: trFactsText(track, native) }),
            kept && track.FileTitle !== kept ? trEl('p', { class: trCls('file-name') }, track.FileTitle
                ? ['In the file: ', kit.bdi(track.FileTitle)]
                : ['The file gives it no name.']) : null
        ])
    ]);

    const staleBox = stale ? trStaleBox(row, stale, track, input, kind) : null;
    const label = trEl('label', { for: id, class: trCls('name-label'), text: kept ? 'Name' : 'New name' });
    const edit = trEl('div', { class: trCls('edit') }, [
        label,
        trEl('div', { class: trCls('edit-row') }, [input, commentary, kind, reset])
    ]);
    const element = trEl('li', { class: trCls('track'), 'data-position': String(position) }, [head, staleBox, edit, same, pending, error]);

    input.addEventListener('input', function () {
        trClearRowError(row);
        trSyncSame(row);
    });
    kind.addEventListener('change', function () {
        trClearRowError(row);
    });
    commentary.addEventListener('click', function () {
        if (row.reset) {
            return;
        }

        input.value = trCommentaryName(trNamePattern(), []);
        kind.value = 'commentary';
        trClearRowError(row);
        trSyncSame(row);
        input.focus();
    });
    if (reset) {
        reset.addEventListener('click', function () {
            trMarkReset(row, !row.reset);
        });
    }

    Object.assign(row, { element: element, input: input, kind: kind, commentary: commentary, resetButton: reset, error: error, pending: pending, same: same });
    trSyncSame(row);
    return row;
}

// Whether the row's name box holds the file's own name (trimmed as the server trims it, compared as it compares:
// ordinal). Saving it keeps no name: a kept one is forgotten, and a kind goes with it.
function trIsFileName(row) {
    if (!row.input || typeof row.track.FileTitle !== 'string' || row.track.FileTitle === '') {
        return false;
    }

    return trTrimName(row.input.value) === row.track.FileTitle;
}

// The kind choice and the row's note, for a name box that holds the file's own name.
function trSyncSame(row) {
    if (!row.same) {
        return;
    }

    const same = trIsFileName(row);
    row.kind.disabled = row.reset || same;
    kit.clear(row.same);
    if (same) {
        row.same.append(row.track.Name
            ? 'That\'s the file\'s own name: saving it forgets the kept name. A kind is only kept with a different name.'
            : 'That\'s the file\'s own name already, so nothing changes. A kind is only kept with a different name.');
    }

    kit.setHidden(row.same, !same || row.reset);
}

// A set-aside name: why, and the way to use it again (into the name box) or to reset it (below).
function trStaleBox(row, stale, track, input, kind) {
    const use = kit.button('Use this name again', { className: trCls('use-again') });
    use.addEventListener('click', function () {
        if (row.reset) {
            return;
        }

        input.value = stale;
        kind.value = String(track.Kind || '');
        trClearRowError(row);
        trSyncSame(row);
        input.focus();
    });
    return trEl('div', { class: trCls('stale'), role: 'note' }, [
        trEl('p', { class: trCls('stale-title') }, ['Set aside: ', kit.bdi(stale)]),
        trEl('p', { class: trCls('stale-text'), text: trStaleText(track.StaleReason) + (track.StaleDetail ? ' (' + kit.text.isolate(track.StaleDetail) + ')' : '') }),
        trEl('p', { class: trCls('stale-help'), text: 'Jellyfin shows the file\'s own name. Use the name again, type another, or Reset to forget it.' }),
        trEl('div', { class: trCls('stale-actions') }, [use])
    ]);
}

// A kept name whose track the file no longer has: it can only be reset.
function trGoneRow(session, track) {
    const position = track.AudioPosition;
    const row = { position: position, track: track, initialName: '', initialKind: '', reset: false, gone: true };
    const reset = kit.button('Reset', { className: trCls('reset'), title: 'Forget this name' });
    reset.setAttribute('aria-pressed', 'false');
    reset.setAttribute('aria-label', 'Reset track ' + position + ': forget its kept name');
    const error = trEl('p', { class: trCls('track-error'), role: 'alert' });
    const pending = trEl('p', { class: trCls('pending') });
    kit.setHidden(pending, true);
    const element = trEl('li', { class: kit.classes(trCls('track'), trCls('track-gone')), 'data-position': String(position) }, [
        trEl('div', { class: trCls('track-head') }, [
            trEl('span', { class: trCls('number'), 'aria-hidden': 'true', text: String(position) }),
            trEl('div', { class: trCls('track-text') }, [
                trEl('p', { class: trCls('now'), text: 'Track ' + position + ' isn\'t in the file any more.' }),
                trEl('p', { class: trCls('file-name') }, ['Kept name: ', kit.bdi(track.Name || '')])
            ])
        ]),
        trEl('div', { class: trCls('edit-row') }, [reset]),
        pending,
        error
    ]);
    reset.addEventListener('click', function () {
        trMarkReset(row, !row.reset);
    });
    Object.assign(row, { element: element, resetButton: reset, error: error, pending: pending });
    return row;
}

// Reset is chosen (or taken back) for a row: its box and buttons wait, and the row says what will happen.
function trMarkReset(row, on) {
    row.reset = !!on;
    row.resetButton.setAttribute('aria-pressed', on ? 'true' : 'false');
    row.resetButton.textContent = on ? 'Keep the name' : 'Reset';
    [row.input, row.kind, row.commentary].forEach(function (control) {
        if (control) {
            control.disabled = !!on;
        }
    });
    kit.clear(row.pending);
    if (on) {
        row.pending.append(row.gone
            ? 'Its kept name will be forgotten.'
            : (row.track.FileTitle
                ? trEl('span', {}, ['Goes back to the file\'s own name: ', kit.bdi(row.track.FileTitle)])
                : 'Goes back to the file\'s own name: none.'));
    }

    kit.setHidden(row.pending, !on);
    trClearRowError(row);
    trSyncSame(row);
}

function trClearRowError(row) {
    if (row.error.textContent) {
        row.error.textContent = '';
    }

    if (row.input) {
        row.input.removeAttribute('aria-invalid');
    }
}

function trRowError(row, text) {
    row.error.textContent = text;
    if (row.input) {
        row.input.setAttribute('aria-invalid', 'true');
    }
}

// "Where to save": in Jellyfin only (the default), or also in the file, offered for MKV and MP4 only; it can be chosen
// for an MKV or MP4 file a write could go into now, and what would refuse a write now is listed in plain words. A write
// already queued or running for the item is said, and the option waits for it.
function trWhere(data, fileWrite) {
    const name = kit.cls('rename-where-' + (++trDialogs.ids));
    const jellyfin = trEl('input', { type: 'radio', name: name, value: 'jellyfin', class: trCls('where-jellyfin') });
    jellyfin.checked = true;
    const children = [
        trEl('legend', { class: trCls('where-title'), text: 'Where to save' }),
        trEl('div', { class: trCls('where-choice') }, [
            kit.checkLabel(jellyfin, 'In Jellyfin only', trCls('where-option')),
            kit.hint('Every app shows the new name. The file isn\'t changed.', trCls('where-hint'))
        ])
    ];
    const container = String((fileWrite && fileWrite.Container) || '').toLowerCase();
    const refusals = fileWrite && Array.isArray(fileWrite.Refusals) ? fileWrite.Refusals : [];
    const kindRefusal = refusals.filter(function (r) {
        return TR_FILE_KIND_CODES.indexOf(r.Code) >= 0;
    })[0];
    let file = null;
    if (TR_FILE_CONTAINERS.indexOf(container) >= 0 && !kindRefusal) {
        file = trEl('input', { type: 'radio', name: name, value: 'file', class: trCls('where-file') });
        const later = !TR_FILE_WRITES || TR_FILE_WRITABLE.indexOf(container) < 0;
        const running = data.FileJob && !data.FileJob.Finished ? data.FileJob : null;
        file.disabled = later || !fileWrite.Available || !!running;
        const reasons = later ? [] : refusals.filter(function (r) {
            return r && r.Text;
        });
        children.push(trEl('div', { class: kit.classes(trCls('where-choice'), later ? trCls('where-later') : null), 'data-available': file.disabled ? 'false' : 'true' }, [
            kit.checkLabel(file, 'Also in the file', trCls('where-option')),
            kit.hint(trFileFacts(container, fileWrite), trCls('where-facts')),
            running ? kit.hint('A write into this file is ' + (running.State === 'Queued' ? 'waiting its turn' : 'running') + ' now; wait for it to end.', trCls('where-running')) : null,
            reasons.length > 0 ? trEl('div', { class: trCls('refusals') }, [
                trEl('p', { class: trCls('refusals-title'), text: 'Right now a name couldn\'t be written into this file:' }),
                trEl('ul', { class: trCls('refusal-list') }, reasons.map(function (r) {
                    return trEl('li', { 'data-code': String(r.Code || ''), text: kit.text.isolate(r.Text) });
                }))
            ]) : null
        ]));
    } else if (fileWrite) {
        children.push(kit.hint(kindRefusal && kindRefusal.Text
            ? kit.text.isolate(kindRefusal.Text)
            : 'Names can be written into MKV and MP4 files only; this file\'s are kept in Jellyfin.', trCls('where-none')));
    }

    return {
        element: trEl('fieldset', { class: trCls('where') }, children),
        container: container,
        encoderTag: fileWrite ? fileWrite.EncoderTag : null,
        target: function () {
            return file && file.checked && !file.disabled ? 'file' : 'jellyfin';
        }
    };
}

// What writing this file would take: MKVToolNix for an MKV; for an MP4 the free space (a copy beside it) and the time
// the copy and its check should take.
function trFileFacts(container, fileWrite) {
    if (container === 'mkv') {
        const tool = fileWrite.MkvToolNix || {};
        if (tool.Found) {
            return 'An MKV is changed in place with MKVToolNix' + (tool.Version ? ' ' + kit.text.clean(tool.Version) : '') + ', in a moment.';
        }

        return 'An MKV is changed in place with MKVToolNix, in a moment.';
    }

    const size = Number(fileWrite.SizeBytes);
    const free = Number(fileWrite.FreeBytes);
    const needed = Number(fileWrite.NeededBytes) > 0 ? Number(fileWrite.NeededBytes) : (size > 0 ? Math.ceil(size * 1.01) + 1024 * 1024 * 1024 : 0);
    const took = trSpan(fileWrite.EstimateLowSeconds, fileWrite.EstimateHighSeconds);
    // Without the room, the refusal below says what is needed and free, in the server's own numbers.
    const short = (Array.isArray(fileWrite.Refusals) ? fileWrite.Refusals : []).some(function (r) {
        return r && r.Code === 'NotEnoughSpace';
    });
    return 'An MP4 is copied with the new name beside itself, the copy checked, then swapped in'
        + (took ? ': for this file ' + took : ': that takes minutes for a large file')
        + (needed > 0 && !short ? '. It needs ' + kit.format.size(needed) + ' free on its drive' + (free >= 0 && fileWrite.FreeBytes !== null && fileWrite.FreeBytes !== undefined ? ' (' + kit.format.size(free) + ' free now)' : '') : '')
        + '.';
}

// A time in words, from seconds: "under a minute", "about 4 minutes", "about 1 h 20 min". '' for no number.
function trAbout(seconds) {
    const s = Number(seconds);
    if (!(s >= 0) || !isFinite(s)) {
        return '';
    }

    if (s < 60) {
        return 'under a minute';
    }

    const minutes = Math.round(s / 60);
    if (minutes < 60) {
        return 'about ' + minutes + (minutes === 1 ? ' minute' : ' minutes');
    }

    return 'about ' + Math.floor(minutes / 60) + ' h' + (minutes % 60 > 0 ? ' ' + (minutes % 60) + ' min' : '');
}

// The time an MP4 write should take, from its estimate: "under a minute", or "about 4 to 7 minutes".
function trSpan(low, high) {
    const lo = Number(low);
    const hi = Number(high);
    if (!(hi >= 0) || !isFinite(hi) || low === null || low === undefined || high === null || high === undefined) {
        return '';
    }

    if (hi < 60) {
        return 'under a minute';
    }

    const a = Math.max(1, Math.round(lo / 60));
    const b = Math.max(a, Math.round(hi / 60));
    return a === b || b >= 60 ? trAbout(hi) : 'about ' + a + ' to ' + b + ' minutes';
}

// An error box: the human title, the server's sentence, and Try again when asking again may help.
function trErrorBox(error, onRetry) {
    const info = trErrorInfo(error);
    return trEl('div', { class: trCls('error') }, [
        trEl('p', { class: trCls('error-title'), text: info.title }),
        info.detail ? trEl('p', { class: trCls('error-detail'), text: kit.text.isolate(info.detail) }) : null,
        info.retry && onRetry ? kit.button('Try again', { className: trCls('retry'), onClick: onRetry }) : null
    ]);
}

// The last part of a path (the file's name).
function trLeaf(path) {
    const parts = String(path || '').split(/[\\/]/).filter(Boolean);
    return parts.length > 0 ? parts[parts.length - 1] : '';
}

// After the caller's microtask (as kit.dialog's focus), and only while the dialog is open.
function trFocusLater(session, target) {
    Promise.resolve().then(function () {
        if (!session.closed && target && target.isConnected) {
            try {
                target.focus();
            } catch (e) {
                // can't take the focus
            }
        }
    });
}
