/*
 * The details section's Remove… (an admin's, on the other members' rows): its dialog with the dry run, the reason
 * and the token, its answers, and the focus after a removal.
 *
 * The settings page's Moderation tab has the same dialog (Web/admin/js/10-moderation.js, openRemove, its strings mod.*):
 * the ClientScript and the AdminScript are separate bundles, so the two can't share the code yet. A change to the flow
 * (the dry run, the token, the reasons, the 409 Changed, the focus) goes to both.
 */

// ---------------------------------------------------------------------------------------------------------- moderation

const MODERATION_REASONS = ['Spoiler', 'Offensive', 'Spam', 'OffTopic', 'Requested', 'Other'];

function canModerate(entry, review) {
    return !!entry && !!entry.can && entry.can.Moderate === true && !!review && !!review.Id
        && kit.id(review.UserId) !== kit.id(entry.userId);
}

// The dialog of "Remove…": the two removals as a choice ("Remove text only" first and chosen), an optional reason, and what
// the server's dry run says the chosen one removes, which Remove then removes (its PreviewToken: a row changed since is a
// 409 that removes nothing, and the dialog checks again). Cancel is first and focused; scopedKeys, so the TV layout's
// D-pad moves through it and Jellyfin Enhanced's keys stay out. The focus goes back to the button that opened it, or once
// the list is read again to the row in its place.
function openModeration(entry, review, opener) {
    if (entry.dead || !canModerate(entry, review)) {
        return;
    }

    const index = entry.reviews.indexOf(review);
    const state = { textOnly: true, token: null, seq: 0, busy: false, closed: false };
    // The row's stars as the dialog knows them: the list's, then the ones read again after a 409 Changed.
    let currentStars = review.Stars;
    const inputs = {};
    const hints = {};
    let cancel = null;
    const dialog = kit.dialog({
        title: kit.t('moderate.title'),
        modal: true,
        scopedKeys: true,
        initialFocus: function () { return cancel; },
        returnFocus: function () { return moderationFocusTarget(entry, review.Id, index); }
    });
    dialog.onClose(function () {
        state.closed = true;
        state.seq++;
    });
    const name = review.UserName || kit.t('details.formerMember');
    const group = kit.nextId('moderate');
    const choice = function (textOnly, label, hint) {
        const input = kit.h('input', { type: 'radio', name: group, value: textOnly ? 'text' : 'entry', class: 'jfur-moderate-radio' });
        input.checked = textOnly === state.textOnly;
        inputs[textOnly ? 'text' : 'entry'] = input;
        input.addEventListener('change', function () {
            if (input.checked && state.textOnly !== textOnly) {
                state.textOnly = textOnly;
                check();
            }
        });
        const hintNode = kit.h('span', { class: 'jfur-moderate-choice-hint', text: hint });
        hints[textOnly ? 'text' : 'entry'] = hintNode;
        return kit.h('label', { class: 'jfur-moderate-choice' }, [input, kit.h('span', { class: 'jfur-moderate-choice-text' }, [
            kit.h('span', { class: 'jfur-moderate-choice-label', text: label }),
            hintNode
        ])]);
    };
    const reasonId = kit.nextId('moderate-reason');
    const reason = kit.select({ id: reasonId, class: 'jfur-moderate-reason' }, [{ value: '', text: kit.t('moderate.reasonNone') }].concat(MODERATION_REASONS.map(function (r) {
        return { value: r, text: kit.t('moderate.reason' + r) };
    })));
    const preview = kit.h('p', { class: 'jfur-moderate-preview', role: 'status' });
    // The review as it is now, shown once it was read again after a 409 Changed: its stars and its words, isolated.
    const now = kit.h('div', { class: 'jfur-moderate-now' });
    kit.setHidden(now, true);
    const problem = kit.h('div', { class: 'jfur-moderate-problem' });
    kit.setHidden(problem, true);
    cancel = kit.button(kit.t('details.cancel'), { className: 'jfur-dialog-cancel', onClick: function () { dialog.close(); } });
    const confirm = kit.button(kit.t('moderate.confirm'), { variant: 'primary', className: 'jfur-dialog-confirm jfur-moderate-confirm', onClick: function () { remove(); } });
    confirm.disabled = true;
    kit.append(dialog.body,
        kit.h('p', { class: 'jfur-moderate-by' }, sentenceWith('moderate.by', null, 'name', isolatedText('span', 'jfur-moderate-name', name))),
        now,
        kit.h('fieldset', { class: 'jfur-moderate-what' }, [
            kit.h('legend', { text: kit.t('moderate.what') }),
            choice(true, kit.t('moderate.textOnly'), kit.t('moderate.textOnlyHint')),
            choice(false, kit.t('moderate.entry'), kit.t('moderate.entryHint'))
        ]),
        kit.h('div', { class: 'jfur-moderate-reason-field' }, [kit.h('label', { for: reasonId, text: kit.t('moderate.reason') }), reason]),
        preview,
        problem,
        kit.actions([cancel, confirm]));

    const say = function (text) {
        kit.clear(problem);
        kit.setHidden(problem, !text);
        if (text) {
            problem.append(kit.notice({ kind: 'error', text: text }));
        }
    };
    // The dry run of the chosen removal: its sentence and token; Remove waits for it.
    function check(note) {
        const seq = ++state.seq;
        state.token = null;
        confirm.disabled = true;
        say(note || null);
        preview.textContent = kit.t('moderate.checking');
        detailsRead(entry, function () {
            return ratingsApi.moderationPreview(review.Id, state.textOnly);
        }).then(function (answer) {
            if (seq !== state.seq || state.closed || !answer) {
                return;
            }

            state.token = answer.PreviewToken || null;
            const stars = Number(currentStars);
            preview.textContent = (answer.DeletesRating === true
                ? (state.textOnly ? kit.t('moderate.previewTextDeletes') : kit.t('moderate.previewEntry'))
                : kit.t('moderate.previewText', { stars: starsValueText(stars) }))
                + ' ' + kit.t('moderate.previewLog');
            confirm.disabled = !state.token || state.busy;
        }, function (e) {
            if (seq !== state.seq || state.closed) {
                return;
            }

            preview.textContent = '';
            if (e && e.userChanged) {
                dialog.close();
                return;
            }

            say(moderationProblem(e, true));
        });
    }

    function remove() {
        if (!state.token || state.busy || state.closed) {
            return;
        }

        const token = state.token;
        const textOnly = state.textOnly;
        state.busy = true;
        confirm.disabled = true;
        confirm.textContent = kit.t('moderate.removing');
        say(null);
        enqueue(entry, function () {
            return ratingsApi.moderate(review.Id, textOnly, reason.value || null, token);
        }).then(function () {
            state.busy = false;
            if (state.closed) {
                return;
            }

            dialog.close();
            const done = textOnly ? kit.t('moderate.doneText') : kit.t('moderate.doneEntry');
            announceDetails(entry, done);
            kit.toast(done);
            afterModeration(entry, review.Id, index);
        }, function (e) {
            state.busy = false;
            confirm.textContent = kit.t('moderate.confirm');
            if (state.closed) {
                return;
            }

            if (e && e.userChanged) {
                dialog.close();
                return;
            }

            if (e && e.status === 409 && e.code === 'Changed') {
                // The row changed since the dry run: nothing was removed; it is read again and shown as it is now, then
                // what it removes now is checked.
                reload();
                return;
            }

            say(moderationProblem(e, false));
            confirm.disabled = !state.token;
            if (!focusIfShown(confirm)) {
                focusIfShown(cancel);
            }
        });
    }

    // After a 409 Changed: nothing armed while the row is read again; then the review as it is
    // now (its stars and words), the choices it allows, and only then the dry run that gives the new token. The focus goes to
    // Cancel, a live control, since Remove is disabled meanwhile (the TV layout's D-pad has somewhere to be).
    function reload() {
        const seq = ++state.seq;
        state.token = null;
        confirm.disabled = true;
        say(null);
        preview.textContent = kit.t('moderate.reloading');
        focusIfShown(cancel);
        detailsRead(entry, function () {
            return ratingsApi.moderationRows(review.UserId, entry.itemId);
        }).then(function (page) {
            if (seq !== state.seq || state.closed) {
                return;
            }

            const fresh = ((page && page.Items) || []).filter(function (r) { return kit.sameId(r.RatingId, review.Id); })[0];
            if (!fresh) {
                preview.textContent = '';
                kit.setHidden(now, true);
                say(kit.t('moderate.changedGone'));
                focusIfShown(cancel);
                return;
            }

            currentStars = fresh.Stars;
            const stars = Number(fresh.Stars);
            kit.clear(now).append(
                kit.h('p', { class: 'jfur-moderate-now-stars', text: isFinite(stars) && stars > 0 ? kit.t('moderate.now', { stars: starsValueText(stars) }) : kit.t('moderate.nowNoStars') }),
                fresh.Text ? isolatedText('p', 'jfur-moderate-now-text', fresh.Text) : kit.h('p', { class: 'jfur-moderate-now-text jfur-moderate-now-none', text: kit.t('moderate.nowNoReview') }));
            kit.setHidden(now, false);
            const textNow = !!fresh.Text;
            inputs.text.disabled = !textNow;
            hints.text.textContent = textNow ? kit.t('moderate.textOnlyHint') : kit.t('moderate.noReview');
            if (!textNow && state.textOnly) {
                state.textOnly = false;
                inputs.text.checked = false;
                inputs.entry.checked = true;
            }

            check(kit.t('moderate.changed'));
            focusIfShown(cancel);
        }, function (e) {
            if (seq !== state.seq || state.closed) {
                return;
            }

            preview.textContent = '';
            if (e && e.userChanged) {
                dialog.close();
                return;
            }

            say(moderationProblem(e, true));
            focusIfShown(cancel);
        });
    }

    check();
}

// What a refused dry run or removal says: a row gone or out of reach (404), a review gone meanwhile (409, Remove text
// only), the server's sentence otherwise.
function moderationProblem(error, preview) {
    const status = error && error.status;
    if (status === 404) {
        return kit.t('moderate.gone');
    }

    if (status === 409 && error.code !== 'Changed') {
        return kit.t('moderate.noReview');
    }

    const reason = (error && error.message) || kit.t('details.refused');
    return preview ? kit.t('moderate.previewFailed', { reason: reason }) : kit.t('moderate.failed', { reason: reason });
}

// After a removal: the item read again (its summary) and the list from its first page in its order; the focus, which went
// back to the Remove… button, goes to the row in its place once that button is gone with its row.
function afterModeration(entry, ratingId, index) {
    refreshDetails(entry);
    const reloaded = changeSort(entry, entry.sort);
    if (reloaded && typeof reloaded.then === 'function') {
        reloaded.then(function () {
            const active = document.activeElement;
            if (!entry.dead && (!active || active === document.body || !active.isConnected)) {
                const target = moderationFocusTarget(entry, ratingId, index);
                if (target) {
                    target.focus();
                }
            }
        });
    }
}

// The row of the rating (its Remove… when it has one), else the row now in its place, else the last row, else the slider.
function moderationFocusTarget(entry, ratingId, index) {
    if (entry.dead || !entry.els) {
        return null;
    }

    const rows = Array.prototype.slice.call(entry.els.list.children);
    const same = rows.filter(function (row) {
        return row.getAttribute('data-jfur-review') === kit.id(ratingId);
    })[0];
    const row = same || rows[Math.min(Math.max(index, 0), rows.length - 1)] || null;
    if (row) {
        return row.querySelector('.jfur-review-remove') || row;
    }

    return entry.slider ? entry.slider.slider : null;
}
