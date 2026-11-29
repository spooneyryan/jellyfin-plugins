// The Data tab's helpers (30-data.js has the tab's description, its constants and strings; one module scope with
// 32-data-tab.js and 33-data-detached.js): plurals, busy buttons, choice buttons, questions, sizes, problems and jobs.

// ------------------------------------------------------------------------------------------------- helpers

// Whether the signed-in admin lacks access to every library, as the Data tab learns it from GET Admin/Snapshots (403
// AllLibrariesNeeded), and the detached lists to tell when it changes: the server lists no detached rating to such an
// admin, so the list's empty text says why instead of "No detached ratings.".
const dataAccess = { restricted: false, listeners: [] };

function dataSetRestricted(on) {
    if (dataAccess.restricted === on) {
        return;
    }

    dataAccess.restricted = on;
    dataAccess.listeners.slice().forEach(function (listener) {
        listener(on);
    });
}

// Calls listener(restricted) on each change while alive() holds; a listener whose page is gone is dropped.
function dataOnRestricted(listener, alive) {
    const entry = function (on) {
        if (!alive()) {
            dataAccess.listeners.splice(dataAccess.listeners.indexOf(entry), 1);
            return;
        }

        listener(on);
    };
    dataAccess.listeners.push(entry);
}

// The key of a text with a count: its ".one" form for 1 ("1 review"), else the key itself ("{count} reviews").
function dataPlural(key, count) {
    return count === 1 ? key + '.one' : key;
}

// Whether an element is laid out right to left (its computed direction).
function dataRtl(el) {
    try {
        return typeof window.getComputedStyle === 'function' && window.getComputedStyle(el).direction === 'rtl';
    } catch (e) {
        return false;
    }
}

// Disables a button while its request runs, and answers the function that puts the focus back on it afterwards, when it
// had the focus and nothing else took it since: a disabled button loses the
// focus to the page's body, so a keyboard or D-pad user was left at the top of the page after Export. Called once the
// button is enabled again; while it stays disabled (another job running) the focus is left alone.
function dataBusy(button) {
    const had = document.activeElement === button;
    button.disabled = true;
    return function () {
        const now = document.activeElement;
        if (had && !button.disabled && (!now || now === button || now === document.body || now === document.documentElement)) {
            button.focus();
        }
    };
}

// A group of choice buttons (role="radio"), as the Settings tab has them: no <select>, so the TV layout's D-pad and OK
// work. textOf(value) gives a choice's words; onChange(value) runs when another is chosen. The keys of a radio group
// (the APG's pattern): the group is one Tab stop, its chosen button's (tabindex 0, the
// others -1); Right and Down choose the next, Left and Up the one before, round the end, Left and Right as they point in a
// right-to-left page. On the TV layout only Left and Right, so the D-pad's Up and Down leave the group (as the stars
// slider does); a key it handles is prevented, so jellyfin-web's window handler never moves the focus for it too.
function dataChoices(id, labelKey, values, textOf, value, onChange) {
    const label = kit.h('p', { id: id + '-label', class: 'jfur-data-label', text: kit.t(labelKey) });
    const choose = function (v) {
        if (group.value !== v) {
            set(v);
            onChange(v);
        }
    };
    const buttons = values.map(function (v) {
        const button = kit.h('button', { type: 'button', role: 'radio', class: 'jfur-data-choice', 'data-jfur-value': v, text: textOf(v) });
        button.addEventListener('click', function () {
            choose(v);
        });
        button.addEventListener('keydown', function (event) {
            if (event.defaultPrevented || event.ctrlKey || event.altKey || event.metaKey || event.isComposing) {
                return;
            }

            const arrow = kit.shortcuts.arrowOf(event);
            const tv = kit.layout.isTv();
            if (!arrow || (tv && (arrow === 'ArrowUp' || arrow === 'ArrowDown'))) {
                return;
            }

            const rtl = dataRtl(button);
            const forward = arrow === 'ArrowDown' || arrow === (rtl ? 'ArrowLeft' : 'ArrowRight');
            const at = buttons.indexOf(button);
            const next = buttons[(at + (forward ? 1 : buttons.length - 1)) % buttons.length];
            event.preventDefault();
            choose(next.getAttribute('data-jfur-value'));
            next.focus();
        });
        return button;
    });
    const set = function (v) {
        group.value = v;
        const known = values.indexOf(v) >= 0;
        buttons.forEach(function (b, i) {
            const on = b.getAttribute('data-jfur-value') === v;
            b.setAttribute('aria-checked', on ? 'true' : 'false');
            b.setAttribute('tabindex', on || (!known && i === 0) ? '0' : '-1');
        });
    };
    const group = { value: value, buttons: buttons, set: set, node: kit.h('div', { class: 'jfur-data-row' }, [label, kit.h('div', { role: 'radiogroup', class: 'jfur-data-choices', 'aria-labelledby': id + '-label' }, buttons)]) };
    set(value);
    return group;
}

// A question before a change: the kit's dialog, Cancel focused, the focus back on returnTo (or what had it). Resolves true
// for the action.
function dataAsk(opts) {
    return kit.confirm({
        title: opts.title,
        body: opts.body,
        confirmLabel: opts.confirm,
        cancelLabel: kit.t('data.cancel'),
        danger: !!opts.danger,
        confirmClass: 'jfur-data-confirm',
        cancelClass: 'jfur-data-cancel',
        actionsClass: 'jfur-data-actions jfur-data-dialog-actions',
        returnFocus: opts.returnFocus
    });
}

// A list drawn again keeps the focus that was in scope: on the button with the same attr value, else on the first of
// others() that takes it (a section's heading, tabindex -1, last), so the TV layout's D-pad never starts again from the
// page's body. Call it before drawing; call what it returns after.
function dataKeepFocus(scope, attr, others) {
    const active = document.activeElement;
    if (!active || active === document.body || !scope.contains(active)) {
        return function () {};
    }

    const key = active.getAttribute(attr);
    return function () {
        if (active.isConnected && document.activeElement === active) {
            return;
        }

        const same = key === null ? null : Array.prototype.find.call(scope.querySelectorAll('button[' + attr + ']'), function (b) {
            return b.getAttribute(attr) === key;
        });
        [same].concat(others()).some(kit.focus.to);
    };
}

function dataSize(bytes) {
    const n = Number(bytes);
    return isFinite(n) && n > 0 ? kit.t('data.size', { size: Math.max(1, Math.round(n / 1024)).toLocaleString() }) : '';
}

function dataCount(value) {
    const n = Number(value);
    return isFinite(n) ? n : 0;
}

// A refusal in words: one of our codes, else the server's words (a 409 of read-only data, a 503, anything else).
function dataProblemText(e) {
    if (e && e.code === 'AllLibrariesNeeded') {
        return kit.t('data.allLibraries');
    }

    if (e && e.code === 'JobRunning') {
        return kit.t('data.busy');
    }

    if (e && e.code === 'Changed') {
        return kit.t('data.changed');
    }

    if (e && e.status === 413) {
        return kit.t('data.tooBig');
    }

    return kit.t('data.failed', { reason: (e && e.message) || kit.t('data.refused') });
}

// A finished job that didn't succeed, as the error it carries.
function dataJobError(job) {
    return { status: job.ErrorStatus || 0, code: job.ErrorCode || null, message: job.Error || null, cancelled: job.State === 'Cancelled' };
}

function dataPhaseText(job) {
    if (job.State === 'Queued') {
        return kit.t('data.phase.Queued');
    }

    const known = ['Read', 'Resolve', 'Write', 'Archive'].indexOf(job.Phase) >= 0;
    return kit.t('data.phase.' + (known ? job.Phase : 'Other'), { processed: dataCount(job.Processed), total: dataCount(job.Total) });
}

function dataRunning(job) {
    return !!job && (job.State === 'Queued' || job.State === 'Running');
}

// Polls GET Admin/Jobs/{id} every second until the job finishes; onUpdate(job) at each answer. A request that gets no
// answer is tried again (five times); alive() false stops polling quietly.
function dataWaitForJob(id, onUpdate, alive) {
    return new Promise(function (resolve, reject) {
        let misses = 0;
        const tick = function () {
            if (!alive()) {
                resolve(null);
                return;
            }

            kit.api('GET', 'UserRatings/Admin/Jobs/' + encodeURIComponent(id)).then(function (job) {
                misses = 0;
                onUpdate(job);
                if (dataRunning(job)) {
                    window.setTimeout(tick, DATA_POLL_MS);
                } else {
                    resolve(job);
                }
            }, function (e) {
                if (e && e.status === 0 && ++misses < 5) {
                    window.setTimeout(tick, DATA_POLL_MS * 2);
                    return;
                }

                reject(e);
            });
        };
        window.setTimeout(tick, DATA_POLL_MS);
    });
}

// The export's file, fetched with the session's authorization (never a token in a link) and saved under its name.
async function dataDownload(job) {
    const response = await kit.api('GET', 'UserRatings/Admin/Jobs/' + encodeURIComponent(job.Id) + '/File', { raw: true, timeout: 120000 });
    return dataSave(response, (job.Report && job.Report.FileName) || 'userratings-export.json');
}

// A response's body saved as a file under a name (the JE export shares it); resolves with the name.
function dataSave(response, name) {
    return kit.download(response, name, { className: 'jfur-data-download-link' });
}
