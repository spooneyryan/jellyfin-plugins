// The rename dialog's save: what changed, a preview of it (each track's old name and new one), then the change itself:
// the new names in one POST /Items/{id}/Tracks (the server checks every name before it saves any), then a DELETE for
// each reset. A refused name is shown next to its track, anything else at the top, in plain words; after a save that
// worked the dialog closes and a toast says so. Names on the server: the last save wins (nothing checks what another
// administrator saved meanwhile).
//
// Into the file (the "file" target): the resets first (they are names kept in Jellyfin, refused while a write into the
// file runs), then the names, which the server checks and queues as a file job (202); the dialog follows the job
// (GET /Jobs/{id}, every TR_JOB_POLL_MS), saying where it is, and closes with a toast when the names are in the file,
// or shows why not (the server's sentence: refused, or written and put back). It follows a job TR_JOB_FOLLOW_MS at most
// (a long queue, a restore trying again), an MP4's longer by its estimate: then it says the job still runs and where
// to see how it ended. An MP4's copy and check show how far they are and the time left.

const TR_JOB_POLL_MS = 1000;
const TR_JOB_FOLLOW_MS = 5 * 60 * 1000;

// A file job's state, in words, while it runs.
const TR_JOB_STEPS = Object.freeze({
    Queued: 'Waiting its turn (one write at a time)…',
    Checking: 'Checking the file…',
    Writing: 'Writing into the file…',
    Verifying: 'Checking the file after the write…',
    Restoring: 'The write didn\'t check out; putting the file back…',
    Recording: 'Recording the change…',
    Refreshing: 'Showing the new names in Jellyfin…'
});

// An MP4 job's steps (the file read through, a copy beside it, checked, swapped in), where they differ. Its check
// reads the file through once its tracks are checked: "Reading…" while that runs.
const TR_JOB_STEPS_MP4 = Object.freeze({
    Reading: 'Reading the file through before the copy',
    Writing: 'Copying the file with the new names',
    Verifying: 'Checking the copy',
    Swapping: 'Swapping the checked copy in…',
    Restoring: 'The write didn\'t check out; putting the original back…'
});

// A running job's step in words, with an MP4's percent and time left.
function trJobStep(job) {
    const mp4 = job.Container === 'mp4' || job.Container === 'm4v';
    const reading = mp4 && job.State === 'Checking' && typeof job.Percent === 'number';
    const words = (reading && TR_JOB_STEPS_MP4.Reading) || (mp4 && TR_JOB_STEPS_MP4[job.State]) || TR_JOB_STEPS[job.State] || 'Writing into the file…';
    if (!reading && (!mp4 || (job.State !== 'Writing' && job.State !== 'Verifying'))) {
        return words;
    }

    const percent = typeof job.Percent === 'number' ? ' ' + job.Percent + ' %' : '';
    const left = typeof job.RemainingSeconds === 'number' && job.RemainingSeconds >= 0 ? ' (' + trAbout(job.RemainingSeconds) + ' left)' : '';
    return words + '…' + percent + left;
}

// How long the dialog follows a job: TR_JOB_FOLLOW_MS, an MP4's twice its estimate more.
function trFollowFor(job) {
    const estimate = Number(job.EstimatedSeconds);
    return TR_JOB_FOLLOW_MS + (estimate > 0 && isFinite(estimate) ? estimate * 2000 : 0);
}

// What Jellyfin shows for a row's track now, for the preview's "old": the stored title (a kept name when it is
// applied, the file's own when the kept name is set aside); a track gone from the file, its kept name.
function trShownNow(row) {
    if (row.gone) {
        return row.track.Name || '';
    }

    return row.track.Title || row.track.FileTitle || '';
}

// The changes the rows ask for, or null when a row's value can't be sent (the row says why):
//   { type: 'rename', position, name, kind, old }: a new name (and kind);
//   { type: 'file', position, name, old, kind }: the file's own name typed over a kept one (sent as a name; the server
//     keeps none then, so the kept name and its kind are forgotten);
//   { type: 'same', position, name, old }: the file's own name typed where none is kept: no change, not sent;
//   { type: 'reset', position, old, now, stale }.
function trChanges(session) {
    const changes = [];
    let invalid = null;
    session.rows.forEach(function (row) {
        trClearRowError(row);
        if (row.reset) {
            changes.push({ type: 'reset', position: row.position, old: trShownNow(row), now: row.track.FileTitle || '', stale: row.track.State === 'Stale', gone: !!row.gone });
            return;
        }

        if (!row.input) {
            return;
        }

        const name = trTrimName(row.input.value);
        const kind = trIsFileName(row) ? '' : String(row.kind.value || '');
        if (!name) {
            if (kind && kind !== row.initialKind) {
                trRowError(row, 'Type a name for this kind, or press Commentary.');
                invalid = invalid || row;
            }

            return;
        }

        if (Array.from(name).length > TR_MAX_NAME) {
            trRowError(row, 'A name can be ' + TR_MAX_NAME + ' characters at most.');
            invalid = invalid || row;
            return;
        }

        if (name === row.initialName && kind === row.initialKind) {
            return;
        }

        if (trIsFileName(row)) {
            changes.push({ type: row.track.Name ? 'file' : 'same', position: row.position, name: name, old: trShownNow(row), kind: String(row.kind.value || '') });
            return;
        }

        changes.push({ type: 'rename', position: row.position, name: name, kind: kind, old: trShownNow(row) });
    });
    if (invalid) {
        invalid.input.focus();
        return null;
    }

    return changes;
}

// Save, first press: the preview of the changes, or a word when there is none.
function trPreview(session) {
    if (session.busy || session.mode !== 'edit') {
        return;
    }

    kit.clear(session.message);
    const changes = trChanges(session);
    if (changes === null) {
        session.status.textContent = 'A name can\'t be saved as it is; the track says why.';
        return;
    }

    if (changes.length === 0) {
        session.status.textContent = 'Nothing to save: type a name, or press Commentary or Reset.';
        return;
    }

    if (trSent(changes).length === 0) {
        session.status.textContent = 'Nothing to save: the names typed are the file\'s own already.';
        return;
    }

    session.changes = changes;
    session.mode = 'preview';
    session.status.textContent = '';
    kit.clear(session.preview);
    const count = trSent(changes).length;
    const title = trEl('h4', { id: kit.cls('rename-preview-title'), class: trCls('preview-title'), text: count === 1 ? 'Save this change?' : 'Save these ' + count + ' changes?' });
    const list = trEl('ul', { class: trCls('changes') }, changes.map(trChangeItem));
    const target = session.where ? session.where.target() : 'jellyfin';
    kit.append(session.preview,
        title,
        list,
        trEl('p', { class: trCls('preview-note'), text: trPreviewNote(target, session.where ? session.where.container : '', session.where ? session.where.encoderTag : null) }));
    kit.setHidden(session.content, true);
    kit.setHidden(session.preview, false);
    trFooter(session);
    trFocusLater(session, session.save);
}

// The preview's note: where the names go, and how; for an MP4 the one other change a copy makes, its encoder tag
// (ffmpeg writes its own, Lavf...).
function trPreviewNote(target, container, encoderTag) {
    if (target !== 'file') {
        return 'The names are kept in Jellyfin and shown by every app; the file isn\'t changed.';
    }

    if (container === 'mp4' || container === 'm4v') {
        return 'The file is copied with the new names beside itself, the copy checked, then swapped in for the original; every app shows them. A name kept in Jellyfin for the track is let go.'
            + trEncoderNote(encoderTag);
    }

    return 'The names are written into the file with MKVToolNix, then Jellyfin reads the file again; every app shows them. A name kept in Jellyfin for the track is let go.';
}

// The one change an MP4 copy makes besides the names: ffmpeg writes its own encoder tag. '' when the tag wasn't read.
function trEncoderNote(tag) {
    if (tag === null || tag === undefined) {
        return '';
    }

    return String(tag) === ''
        ? ' The file will get an "encoder" tag saying Lavf… (ffmpeg\'s own).'
        : ' The file\'s "encoder" tag will say Lavf… (ffmpeg\'s own) instead of ' + kit.text.isolate(tag) + '.';
}

// The changes that are sent (a 'same' row is shown, never sent).
function trSent(changes) {
    return changes.filter(function (c) {
        return c.type !== 'same';
    });
}

// One change of the preview: "Track 2: ENG - DOLBY → Commentary (Commentary)".
function trChangeItem(change) {
    const none = function (text) {
        return text ? kit.bdi(text, trCls('change-name')) : trEl('span', { class: trCls('change-none'), text: 'no name' });
    };
    const note = function (text) {
        return trEl('span', { class: trCls('change-note'), text: ' (' + text + ')' });
    };
    const track = trEl('span', { class: trCls('change-track'), text: 'Track ' + change.position + ': ' });
    const arrow = function () {
        return trEl('span', { class: trCls('change-arrow'), 'aria-label': ' becomes ', text: ' → ' });
    };
    const kindNote = change.kind ? ' A kind is only kept with a different name.' : '';
    let parts;
    if (change.type === 'same') {
        parts = [track, none(change.old), note('no change: that\'s the file\'s own name already.' + kindNote)];
    } else if (change.type === 'file') {
        parts = [track, none(change.old), arrow(), none(change.name), note('back to the file\'s own name; the kept name is forgotten.' + kindNote)];
    } else if (change.type === 'reset') {
        let why = 'the file\'s own name';
        if (change.gone) {
            why = 'the kept name is forgotten';
        } else if (change.stale) {
            why = 'no change to what is shown: the set-aside name is forgotten';
        }

        parts = [track, none(change.old), arrow(), none(change.gone ? '' : change.now), note(why)];
    } else {
        parts = [track, none(change.old), arrow(), none(change.name)];
        if (change.kind) {
            parts.push(note(trKindText(change.kind)));
        }
    }

    return trEl('li', { class: trCls('change'), 'data-position': String(change.position), 'data-type': change.type }, parts);
}

// Back from the preview to the rows, as they were.
function trShowEdit(session) {
    session.mode = 'edit';
    kit.setHidden(session.preview, true);
    kit.setHidden(session.content, false);
    session.status.textContent = '';
    trFooter(session);
    const first = session.rows.filter(function (row) {
        return row.input && !row.input.disabled;
    })[0];
    trFocusLater(session, first ? first.input : session.save);
}

function trSetBusy(session, busy) {
    session.busy = !!busy;
    trFooter(session);
}

// "Save changes": the names, then the resets. A refused name goes back to its row; a reset that fails after names were
// saved is said at the top, with the tracks as they are now.
function trApply(session) {
    if (session.busy || session.mode !== 'preview') {
        return;
    }

    const changes = trSent(session.changes || []);
    const target = session.where ? session.where.target() : 'jellyfin';
    const renames = changes.filter(function (c) {
        return c.type === 'rename' || c.type === 'file';
    }).map(function (c) {
        return { AudioPosition: c.position, Name: c.name, Kind: c.type === 'rename' ? (c.kind || null) : null, Target: target };
    });
    const resets = changes.filter(function (c) {
        return c.type === 'reset';
    });
    if (target === 'file') {
        trApplyToFile(session, renames, resets);
        return;
    }

    trSetBusy(session, true);
    session.status.textContent = 'Saving…';
    const saveNames = renames.length > 0 ? trSaveTracks(session.itemId, renames) : Promise.resolve(null);
    const done = function () {
        const count = changes.length;
        kit.toast(count === 1 ? 'Saved the change to 1 track.' : 'Saved the changes to ' + count + ' tracks.');
    };
    saveNames.then(function () {
        return trResetAll(session, resets);
    }, function (error) {
        trSetBusy(session, false);
        if (session.closed) {
            // Closed by the browser's Back while it saved: how it went, in a toast.
            const info = trErrorInfo(error);
            kit.toast('The names weren\'t saved. ' + info.title + (info.detail ? ': ' + kit.text.isolate(info.detail) : '.'));
            return null;
        }

        trShowEdit(session);
        trShowSaveError(session, error);
        return null;
    }).then(function (failed) {
        if (failed === null || failed === undefined) {
            return;
        }

        trSetBusy(session, false);
        if (session.closed) {
            if (failed.length === 0) {
                done();
            } else {
                const which = failed.length === 1 ? 'track ' + failed[0].position + ' couldn\'t be reset.' : failed.length + ' tracks couldn\'t be reset.';
                kit.toast(renames.length > 0 || resets.length > failed.length
                    ? 'The other changes were saved, but ' + which
                    : which.charAt(0).toUpperCase() + which.slice(1));
            }

            return;
        }

        if (failed.length === 0) {
            session.dialog.close();
            done();
            return;
        }

        // Some resets failed: the tracks again, as the server has them now, and why at the top.
        trLoad(session, function () {
            const first = failed[0];
            const info = trErrorInfo(first.error);
            const saved = renames.length > 0 || resets.length > failed.length;
            kit.clear(session.message);
            session.message.append(trEl('div', { class: trCls('error') }, [
                trEl('p', { class: trCls('error-title'), text: (saved ? 'The other changes were saved, but ' : '') + (failed.length === 1
                    ? 'track ' + first.position + ' couldn\'t be reset.'
                    : failed.length + ' tracks couldn\'t be reset.') }),
                trEl('p', { class: trCls('error-detail'), text: info.title + (info.detail ? ': ' + kit.text.isolate(info.detail) : '') })
            ]));
        });
    }).then(null, function (error) {
        kit.report(error, 'Track Names save');
        trSetBusy(session, false);
        if (!session.closed) {
            trShowEdit(session);
            trShowSaveError(session, error);
        }
    });
}

// The resets one at a time; resolves the ones that failed ([{ position, error }]). A 404 means the name is gone
// already, which is what a reset wants.
function trResetAll(session, resets) {
    const failed = [];
    return resets.reduce(function (chain, change) {
        return chain.then(function () {
            return trResetTrack(session.itemId, change.position).then(null, function (error) {
                if (!error || error.status !== 404) {
                    failed.push({ position: change.position, error: error });
                }
            });
        });
    }, Promise.resolve()).then(function () {
        return failed;
    });
}

// A refused save: a name's 400 next to its track; anything else at the top, in plain words, with Try again when it
// may help.
function trShowSaveError(session, error) {
    session.status.textContent = '';
    const position = error && error.status === 400 ? trErrorTrack(error) : 0;
    const row = position ? session.rows.filter(function (r) {
        return r.position === position;
    })[0] : null;
    if (row) {
        trRowError(row, trErrorSentence(error));
        session.status.textContent = 'Track ' + position + '\'s name can\'t be saved; the track says why.';
        trFocusLater(session, row.input || row.resetButton);
        return;
    }

    // Try again: after a conflict the tracks are read again first (they changed); otherwise the same preview again.
    kit.clear(session.message);
    session.message.append(trErrorBox(error, function () {
        kit.clear(session.message);
        if (error && error.status === 409) {
            trLoad(session);
        } else {
            trPreview(session);
        }
    }));
}

// "Save changes" into the file: the resets, then the names (a job), then the job followed to its end.
function trApplyToFile(session, renames, resets) {
    trSetBusy(session, true);
    session.status.textContent = 'Saving…';
    trResetAll(session, resets).then(function (failed) {
        if (failed.length > 0) {
            throw failed[0].error;
        }

        return renames.length > 0 ? trSaveTracks(session.itemId, renames) : null;
    }).then(function (answer) {
        const job = answer && answer.FileJob;
        if (!job) {
            trSetBusy(session, false);
            if (!session.closed) {
                session.dialog.close();
            }

            kit.toast('Saved.');
            return;
        }

        trFollowJob(session, job);
    }, function (error) {
        trSetBusy(session, false);
        if (session.closed) {
            const info = trErrorInfo(error);
            kit.toast('The names weren\'t written into the file. ' + info.title + (info.detail ? ': ' + kit.text.isolate(info.detail) : '.'));
            return;
        }

        trShowEdit(session);
        trShowSaveError(session, error);
    }).then(null, function (error) {
        kit.report(error, 'Track Names file save');
        trSetBusy(session, false);
    });
}

// Follows a file job until it ends, TR_JOB_FOLLOW_MS at most: its step in the status line; then the toast (written),
// or why not, with the tracks read again.
function trFollowJob(session, job) {
    let misses = 0;
    let waited = 0;
    const step = function (current) {
        if (!session.closed) {
            session.status.textContent = trJobStep(current);
            if (session.preview) {
                session.preview.setAttribute('data-job-state', String(current.State || ''));
            }
        }

        if (!current.Finished) {
            if (waited >= trFollowFor(current)) {
                trJobStillRunning(session);
                return;
            }

            waited += TR_JOB_POLL_MS;
            setTimeout(function () {
                trGetJob(current.Id).then(function (next) {
                    misses = 0;
                    step(next || current);
                }, function (error) {
                    misses++;
                    if (misses >= 5) {
                        kit.report(error, 'Track Names file job');
                        trJobLost(session);
                        return;
                    }

                    step(current);
                });
            }, TR_JOB_POLL_MS);
            return;
        }

        trJobEnded(session, current);
    };
    step(job);
}

function trJobEnded(session, job) {
    trSetBusy(session, false);
    const message = kit.text.isolate(String(job.Message || ''));
    if (job.Written || job.Outcome === 'NoChange') {
        if (!session.closed) {
            session.dialog.close();
        }

        kit.toast(job.Outcome === 'Written'
            ? (job.Tracks && job.Tracks.length > 1 ? 'Wrote the names into the file.' : 'Wrote the name into the file.')
            : message || 'Saved.');
        return;
    }

    const mp4 = job.Container === 'mp4' || job.Container === 'm4v';
    const title = job.Outcome === 'Restored'
        ? (mp4 ? 'The name wasn\'t written: the file is as it was.' : 'The name wasn\'t written: the file was put back as it was.')
        : (job.Outcome === 'RestoreFailed' ? 'The write failed, and the file needs attention.' : 'The name wasn\'t written into the file.');
    if (session.closed) {
        kit.toast(title + (message ? ' ' + message : ''));
        return;
    }

    trLoad(session, function () {
        kit.clear(session.message);
        session.message.append(trEl('div', { class: trCls('error'), 'data-outcome': String(job.Outcome || '') }, [
            trEl('p', { class: trCls('error-title'), text: title }),
            message ? trEl('p', { class: trCls('error-detail'), text: message }) : null
        ]));
    });
}

// The job couldn't be read five times in a row: it goes on on the server; History says how it ended.
function trJobLost(session) {
    trJobLeft(session, 'Track Names couldn\'t follow the write into the file; it goes on, and History says how it ended.');
}

// The job still runs after TR_JOB_FOLLOW_MS: the dialog stops following it.
function trJobStillRunning(session) {
    trJobLeft(session, 'The write into the file is still running. It goes on without this dialog: Track Names\'s History tab (or Diagnostics) says how it ended.');
}

function trJobLeft(session, text) {
    trSetBusy(session, false);
    if (session.closed) {
        kit.toast(text);
        return;
    }

    trLoad(session, function () {
        kit.clear(session.message);
        session.message.append(trEl('div', { class: trCls('error') }, [trEl('p', { class: trCls('error-title'), text: text })]));
    });
}
