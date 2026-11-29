/*
 * The details section's review form: open, update and close, the drafts kept in the browser, the 409 with its
 * Reload and Overwrite, and the review's send.
 */

// ----------------------------------------------------------------------------------------------- the review form

// "Write a review" or Edit: an inline form, its text area as long as Capabilities.MaxReviewLength
// allows, a live counter (the text area's description), "Contains spoilers" where the server keeps the flag
// (AllowSpoilerFlag; an edit starts from the row's flag), Save and Cancel. Its starting point (base) is the member's row as
// it opened on. A draft of the member's for the item is put back into it, with "Your unsaved text was
// restored." and Discard; when the review changed in another window since the draft was written, the draft's own
// starting point stays, so Save gets the 409 and its Reload and Overwrite. Nothing while a clear or a delete is under way
// (once, Edit and Write a review, marked aria-disabled, still opened the form during a Delete).
function openForm(entry) {
    const offers = detailsOffers(entry.can);
    if (entry.dead || entry.formOpen || entry.busy || !offers.review || entry.reviewsOff) {
        return;
    }

    const max = Math.max(1, Math.floor(Number(entry.caps && entry.caps.MaxReviewLength) || RATINGS_DEFAULT_CAPABILITIES.MaxReviewLength));
    entry.formOpen = true;
    const counterId = kit.nextId('review-counter');
    // The counter is the text area's description: heard with it, never announced on every key.
    const textarea = kit.textarea({ class: 'jfur-review-input', maxlength: String(max), rows: '5', dir: 'auto', 'aria-describedby': counterId });
    const counter = kit.h('div', { id: counterId, class: 'jfur-review-counter', 'aria-live': 'off' });
    const allowFlag = !(entry.caps && entry.caps.AllowSpoilerFlag === false);
    const spoiler = allowFlag ? kit.h('input', { type: 'checkbox', class: 'jfur-review-spoiler', id: kit.nextId('review-spoiler') }) : null;
    const restored = kit.h('div', { class: 'jfur-review-restored' });
    const notice = kit.h('div', { class: 'jfur-review-notice' });
    const error = kit.h('div', { class: 'jfur-review-error' });
    const aside = kit.h('div', { class: 'jfur-review-kept' });
    [restored, notice, error, aside].forEach(function (node) {
        kit.setHidden(node, true);
    });
    const save = kit.button(kit.t('details.save'), { variant: 'primary', className: 'jfur-review-save', onClick: function () { sendReview(entry, false); } });
    const cancel = kit.button(kit.t('details.cancel'), { className: 'jfur-review-cancel', onClick: function () { cancelForm(entry); } });
    const form = kit.h('div', { class: 'jfur-review-form' }, [
        kit.field(kit.t('details.yourReview'), textarea),
        counter,
        spoiler ? kit.h('label', { class: 'jfur-review-spoiler-field', for: spoiler.id }, [spoiler, kit.h('span', { text: kit.t('details.spoilerCheck') })]) : null,
        restored,
        notice,
        error,
        aside,
        kit.h('div', { class: kit.cls('actions') + ' jfur-review-actions' }, [cancel, save])
    ]);
    const base = reviewBase(entry.mine);
    entry.form = {
        element: form,
        textarea: textarea,
        counter: counter,
        spoiler: spoiler,
        restored: restored,
        notice: notice,
        error: error,
        asidePlace: aside,
        save: save,
        cancel: cancel,
        max: max,
        busy: false,
        // The starting point: the review's precondition comes from it; only Reload and Discard move it.
        base: base,
        changedElsewhere: false,
        locked: null,
        // The texts kept beside the form after a Reload: [{ text, mine }] (mine: the member's own words), never
        // dropped through any number of 409s until the form is saved or the member discards them.
        kept: [],
        // The member's row as the 409 showed it: Overwrite sends its review's time; null until it is read.
        conflict: null,
        draft: draftName(entry.userId, entry.itemId),
        draftTimer: null,
        // A Cancel refused once because this browser can't keep the draft: the next one closes.
        cancelWarned: false
    };
    textarea.value = (base && base.Text) || '';
    if (spoiler) {
        spoiler.checked = !!(base && base.IsSpoiler);
        spoiler.addEventListener('change', function () {
            scheduleDraft(entry);
        });
    }

    textarea.addEventListener('input', function () {
        updateForm(entry);
        scheduleDraft(entry);
    });
    restoreDraft(entry);
    updateForm(entry);
    renderKept(entry);
    kit.clear(entry.els.formHost).append(form);
    renderMine(entry);
    focusIfShown(textarea);
}

function updateForm(entry) {
    const form = entry.form;
    if (!form) {
        return;
    }

    const text = String(form.textarea.value || '');
    const locked = !!form.locked;
    form.counter.textContent = kit.t('details.counter', { count: text.length, max: form.max });
    form.save.disabled = form.busy || locked || text.trim() === '';
    kit.setHidden(form.save, locked);
    form.cancel.disabled = form.busy;
    form.cancel.textContent = locked ? kit.t('details.close') : kit.t('details.cancel');
    // Read-only, never disabled, while locked: the text can still be selected and copied.
    form.textarea.readOnly = locked;
    form.textarea.disabled = form.busy;
    if (form.spoiler) {
        form.spoiler.disabled = form.busy || locked;
    }

    Array.prototype.forEach.call(form.element.querySelectorAll('.jfur-review-kept button, .jfur-review-error button, .jfur-review-restored button'), function (button) {
        button.disabled = form.busy;
    });
    form.save.textContent = form.busy ? kit.t('details.saving') : kit.t('details.save');
}

// The open form while the member may not write a review: read-only, its text kept, Save gone and Cancel "Close", with
// why (message); null makes it a form again once writing is allowed. Its focus stays where it was, and its draft is kept.
function lockForm(entry, message) {
    const form = entry.form;
    if (!form || (form.locked || null) === (message || null)) {
        return;
    }

    form.locked = message || null;
    showNotice(form.notice, 'info', message || (form.changedElsewhere ? kit.t('details.changedNotice') : null));
    if (message) {
        showNotice(form.error, null);
    }

    updateForm(entry);
}

// Cancel: the form goes and what it holds stays as the draft (closeForm). Where this browser refuses to keep it (no
// storage, full or blocked), the first Cancel leaves the form open and says so, since closing it would lose the member's
// words and every text kept beside the form; a second Cancel closes it. A member whose session
// expired keeps no drafts, and their Cancel closes the form as before.
function cancelForm(entry) {
    const form = entry.form;
    if (!form) {
        return;
    }

    const text = String(form.textarea.value || '');
    const spoiler = !!(form.spoiler && form.spoiler.checked);
    if (!form.cancelWarned && !entry.noDrafts && detailsCurrentUser() === entry.userId && draftDiffers(text, spoiler, form.kept, form.base) && !saveDraft(entry, form)) {
        form.cancelWarned = true;
        showNotice(form.error, 'error', kit.t('details.cancelNotKept'));
        focusIfShown(form.textarea);
        return;
    }

    closeForm(entry, true);
}

// The form goes; with refocus (Cancel, a save) the focus returns to Write a review or Edit, else the slider. What it holds
// stays as the member's draft (Cancel never throws text away: Discard, in the form, does).
function closeForm(entry, refocus) {
    if (!entry.formOpen) {
        return;
    }

    saveDraft(entry, entry.form);
    entry.formOpen = false;
    entry.form = null;
    kit.clear(entry.els.formHost);
    renderMine(entry);
    if (refocus) {
        const edit = entry.els.own.querySelector('.jfur-own-edit');
        if (!focusIfShown(edit) && !focusIfShown(entry.els.write)) {
            focusIfShown(entry.slider.slider);
        }
    }
}

// -------------------------------------------------------------------------------------------------------- drafts
// The member's unsaved review of an item: saved on every input (DETAILS_DRAFT_MS after the
// last, and at once when the form closes, the section goes, the page is hidden or left), in the kit's storage under
// "jfur:draft:<userId>:<itemId>" (localStorage, each access in try/catch: without storage the page works and keeps no
// draft), with the form's flag, its starting point, the texts kept beside it and when it was saved; put back when the form
// opens again; cleared by a save that went through or by Discard; every draft of a member is removed when they sign out
// (and those of any other member when one signs in) and when their session expires, and any draft saved more than 30 days
// ago goes at the next start. Only ever written for the member the section is for, while they
// are signed in, and a write the browser refuses leaves no older draft behind. Never sent anywhere.

function readStoredDraft(name) {
    const draft = readDraft(kit.storage.get(name, null));
    if (draft && draftExpired(draft)) {
        kit.storage.remove(name);
        return null;
    }

    return draft;
}

function hasDraft(entry) {
    const draft = readStoredDraft(draftName(entry.userId, entry.itemId));
    return !!draft && draftDiffers(draft.text, draft.spoiler, draft.kept, reviewBase(entry.mine));
}

function scheduleDraft(entry) {
    const form = entry.form;
    if (!form) {
        return;
    }

    clearTimeout(form.draftTimer);
    form.draftTimer = setTimeout(function () {
        saveDraft(entry, form);
    }, DETAILS_DRAFT_MS);
}

// Writes what the form holds now as the draft, or removes the draft when it holds nothing to keep. Nothing for a member
// who is no longer the one signed in (once, a save that failed after a sign-out wrote the draft back), or once their session
// expired; a write the browser refuses removes the draft there was (once, an older draft was later put back as
// "your unsaved text"). Returns whether the draft is stored now.
function saveDraft(entry, form) {
    if (!form) {
        return false;
    }

    clearTimeout(form.draftTimer);
    form.draftTimer = null;
    if (entry.noDrafts || detailsCurrentUser() !== entry.userId) {
        return false;
    }

    const text = String(form.textarea.value || '');
    const spoiler = !!(form.spoiler && form.spoiler.checked);
    if (!draftDiffers(text, spoiler, form.kept, form.base)) {
        kit.storage.remove(form.draft);
        return false;
    }

    if (!kit.storage.set(form.draft, { v: 2, text: text, spoiler: spoiler, base: form.base, kept: form.kept, savedUtc: new Date().toISOString() })) {
        kit.storage.remove(form.draft);
        return false;
    }

    return true;
}

// The draft put back into a form just opened. One that holds what the row has now (saved since, here or elsewhere) goes.
function restoreDraft(entry) {
    const form = entry.form;
    const draft = readStoredDraft(form.draft);
    if (!draft) {
        return;
    }

    if (!draftDiffers(draft.text, draft.spoiler, draft.kept, reviewBase(entry.mine))) {
        kit.storage.remove(form.draft);
        return;
    }

    form.textarea.value = draft.text;
    if (form.spoiler) {
        form.spoiler.checked = draft.spoiler;
    }

    form.kept = draft.kept.slice();
    if (reviewChangedSince(draft.base, entry.mine)) {
        // Written against a review that has changed since: the draft's starting point stays, so Save gets the 409.
        form.base = draft.base;
        form.changedElsewhere = true;
        showNotice(form.notice, 'info', kit.t('details.draftChanged'));
    }

    kit.clear(form.restored).append(kit.notice({ kind: 'info', text: kit.t('details.draftRestored'), action: { label: kit.t('details.discard'), onClick: function () { discardDraft(entry); } } }));
    form.restored.querySelector('button').classList.add('jfur-draft-discard');
    kit.setHidden(form.restored, false);
}

// Discard: the draft goes, and the form holds the review as the server has it now.
function discardDraft(entry) {
    const form = entry.form;
    if (!form || form.busy) {
        return;
    }

    kit.storage.remove(form.draft);
    clearTimeout(form.draftTimer);
    form.base = reviewBase(entry.mine);
    form.changedElsewhere = false;
    form.kept = [];
    form.conflict = null;
    form.textarea.value = (form.base && form.base.Text) || '';
    if (form.spoiler) {
        form.spoiler.checked = !!(form.base && form.base.IsSpoiler);
    }

    showNotice(form.restored, null);
    showNotice(form.notice, form.locked ? 'info' : null, form.locked);
    showNotice(form.error, null);
    updateForm(entry);
    renderKept(entry);
    focusIfShown(form.textarea);
}

// A form's draft at once, wherever it is: the section going, the page hidden or left (90-main.js).
function flushDetailsDraft() {
    const entry = detailsState.entry;
    if (entry && entry.form) {
        saveDraft(entry, entry.form);
    }
}

// A member signed in (id), or none: every draft of anyone else goes, those of the member who signed out among them.
function removeOtherDrafts(userId) {
    const keep = userId ? draftName(userId) : null;
    kit.storage.names('draft:').forEach(function (name) {
        if (!keep || name.indexOf(keep) !== 0) {
            kit.storage.remove(name);
        }
    });
}

// Every draft of a member (their session expired).
function removeDraftsOf(userId) {
    if (!userId) {
        return;
    }

    const start = draftName(userId);
    kit.storage.names('draft:').forEach(function (name) {
        if (name.indexOf(start) === 0) {
            kit.storage.remove(name);
        }
    });
}

// At start: every draft saved more than 30 days ago goes, and anything under the drafts' name that isn't one;
// a draft without a time of its own is dated now, so it is kept for 30 days from here.
function purgeExpiredDrafts() {
    const now = Date.now();
    kit.storage.names('draft:').forEach(function (name) {
        const stored = kit.storage.get(name, null);
        const draft = readDraft(stored);
        if (draftExpired(draft, now)) {
            kit.storage.remove(name);
        } else if (!draft.savedUtc) {
            kit.storage.set(name, Object.assign({}, stored, { savedUtc: new Date(now).toISOString() }));
        }
    });
}

// The kit's session-expired: the drafts of the member whose session it was go, and the open section writes no
// more of them (a new sign-in mounts a new section).
function onDetailsSessionExpired() {
    const entry = detailsState.entry;
    if (entry) {
        entry.noDrafts = true;
        if (entry.form) {
            clearTimeout(entry.form.draftTimer);
        }

        removeDraftsOf(entry.userId);
    }

    removeDraftsOf(detailsCurrentUser());
}

// The page shown again: a member told they must play the item first, or that rating is limited to
// selected members, may have played it elsewhere or been let in meanwhile, so the item is read again.
function refreshDetailsOnReturn() {
    const entry = detailsState.entry;
    if (!entry || entry.dead || entry.state !== 'shown' || entry.busy) {
        return;
    }

    const offers = detailsOffers(entry.can);
    if (!offers.rate && DETAILS_RECHECK_REASONS.indexOf(offers.reason) >= 0) {
        refreshDetails(entry);
    }
}

// ---------------------------------------------------------------------------------------------------------- the 409

// The texts kept beside the form after a Reload: the member's own words, each in its own group,
// while the text area holds the review saved in another window, or that review once "Use my text" put theirs in the text
// area. A second Reload keeps the text area's words too when they are the member's (they differ from the review the form
// last took from the server), so none of the member's texts is ever dropped, through any number of 409s; only the
// other window's older review, which the newer one replaces in the text area, goes. All of them stay in view (and in the
// draft) until the form is saved or the member discards them.
function renderKept(entry) {
    const form = entry.form;
    if (!form) {
        return;
    }

    if (form.kept.length === 0) {
        kit.clear(form.asidePlace);
        kit.setHidden(form.asidePlace, true);
        return;
    }

    form.asidePlace.append.apply(kit.clear(form.asidePlace), form.kept.map(function (kept, index) {
        const labelId = kit.nextId('review-aside');
        const use = kit.button(kit.t(kept.mine ? 'details.useMine' : 'details.useTheirs'), { className: 'jfur-aside-use', onClick: function () { useKept(entry, index); } });
        use.setAttribute('data-jfur-kept', String(index));
        return kit.h('div', { class: 'jfur-review-aside', role: 'group', 'aria-labelledby': labelId }, [
            kit.h('div', { id: labelId, class: 'jfur-aside-label', text: kit.t(kept.mine ? 'details.asideMine' : 'details.asideTheirs') }),
            isolatedText('div', 'jfur-aside-text', kept.text),
            kit.actions([use])
        ]);
    }));
    kit.setHidden(form.asidePlace, false);
    updateForm(entry);
}

// "Use my text" / "Use that text": the kept text goes into the text area, and what the text area held takes its place in
// the list (the member's words when they differ from the review the form last took from the server, else that review).
function useKept(entry, index) {
    const form = entry.form;
    const chosen = form && form.kept[index];
    if (!chosen || form.busy || form.locked) {
        return;
    }

    const current = String(form.textarea.value || '');
    form.textarea.value = chosen.text;
    form.kept.splice(index, 1);
    keepText(form.kept, current, current !== String((form.base && form.base.Text) || ''));
    updateForm(entry);
    renderKept(entry);
    saveDraft(entry, form);
    const buttons = form.asidePlace.querySelectorAll('.jfur-aside-use');
    if (!focusIfShown(buttons[Math.min(index, buttons.length - 1)])) {
        focusIfShown(form.textarea);
    }
}

// A 409: the review was changed in another window, so this text wasn't saved: the form keeps it, says so, and offers
// Reload (the newer review in the text area, this text beside it) and Overwrite (this text over the newer one). The newer
// review is read at once and shown under the sentence, read-only, isolated and spoiler-aware, so
// the member sees what Overwrite replaces; Overwrite sends that row's review time, so a change made after it was shown is
// a 409 again, with that newer text shown. The focus goes to Reload.
function showConflict(entry) {
    const form = entry.form;
    if (!form) {
        return;
    }

    form.conflict = null;
    const notice = kit.notice({ kind: 'error', text: kit.t('details.conflict'), action: { label: kit.t('details.reload'), onClick: function () { reloadForm(entry); } } });
    notice.querySelector('button').classList.add('jfur-conflict-reload');
    const overwrite = kit.button(kit.t('details.overwrite'), { className: kit.cls('notice-action') + ' jfur-conflict-overwrite', onClick: function () { sendReview(entry, true); } });
    kit.setHidden(overwrite, true);
    notice.append(overwrite);
    const shown = kit.h('div', { class: 'jfur-conflict-review' });
    kit.clear(form.error).append(notice, shown);
    form.conflictEls = { overwrite: overwrite, shown: shown };
    kit.setHidden(form.error, false);
    updateForm(entry);
    focusIfShown(notice.querySelector('.jfur-conflict-reload'));
    readConflict(entry, form);
}

// Reads the member's row as it is now for the 409's panel; Overwrite shows once it is there.
function readConflict(entry, form) {
    const els = form.conflictEls;
    kit.clear(els.shown).append(kit.h('p', { class: 'jfur-conflict-status', role: 'status', text: kit.t('details.conflictReading') }));
    kit.setHidden(els.overwrite, true);
    detailsRead(entry, function () {
        return ratingsApi.item(entry.itemId);
    }).then(function (dto) {
        if (entry.dead || entry.form !== form || form.conflictEls !== els) {
            return;
        }

        applyItem(entry, dto, { stars: true });
        if (entry.form !== form) {
            return;
        }

        const mine = dto && dto.Mine ? dto.Mine : null;
        form.conflict = { base: reviewBase(mine) };
        if (mine && mine.Text) {
            const label = kit.nextId('conflict-review');
            const text = reviewText(mine.Text, mine.IsSpoiler === true);
            text.classList.add('jfur-conflict-text');
            kit.clear(els.shown).append(kit.h('div', { class: 'jfur-conflict-newer', role: 'group', 'aria-labelledby': label }, [
                kit.h('div', { id: label, class: 'jfur-conflict-label', text: kit.t('details.conflictNewer') }),
                text
            ]));
        } else {
            kit.clear(els.shown).append(kit.h('p', { class: 'jfur-conflict-label', text: kit.t('details.conflictDeleted') }));
        }

        kit.setHidden(els.overwrite, false);
        updateForm(entry);
    }, function (e) {
        if ((e && e.userChanged) || entry.dead || entry.form !== form || form.conflictEls !== els) {
            return;
        }

        const failure = detailsFailure(e, 'read');
        if (failure.kind === 'gone') {
            goneDetails(entry);
            return;
        }

        // Without the row as it is now, Overwrite has nothing to send against: Reload, or read it again.
        const retry = kit.notice({ kind: 'error', text: kit.t('details.conflictUnread', { reason: failure.message }), action: { label: kit.t('details.retry'), onClick: function () { readConflict(entry, form); } } });
        kit.clear(els.shown).append(retry);
        updateForm(entry);
    });
}

// Reload: the item read again; the text area takes the review as it is now (its flag too), the member's words go beside
// it with any kept before, and the starting point is the row as it is now.
function reloadForm(entry) {
    const form = entry.form;
    if (!form || form.busy || entry.dead) {
        return;
    }

    form.busy = true;
    showNotice(form.error, null);
    form.conflict = null;
    form.conflictEls = null;
    updateForm(entry);
    detailsRead(entry, function () {
        return ratingsApi.item(entry.itemId);
    }).then(function (dto) {
        form.busy = false;
        if (entry.dead || entry.form !== form) {
            return;
        }

        applyItem(entry, dto, { stars: true });
        if (entry.form !== form) {
            return;
        }

        const mine = entry.mine;
        const current = String(form.textarea.value || '');
        const newer = mine && mine.Text ? String(mine.Text) : '';
        if (current !== String((form.base && form.base.Text) || '')) {
            // The text area holds the member's words (typed, a draft, or a kept text they chose): kept, with the others.
            keepText(form.kept, current, true);
        }

        // The other window's older review, kept beside the form, is the newer one's now; a kept text the newer review is
        // word for word is in the text area.
        form.kept = form.kept.filter(function (kept) {
            return kept.mine && kept.text !== newer;
        });
        form.textarea.value = newer;
        if (form.spoiler) {
            form.spoiler.checked = !!(mine && mine.Text && mine.IsSpoiler);
        }

        form.base = reviewBase(mine);
        form.changedElsewhere = false;
        showNotice(form.restored, null);
        showNotice(form.notice, 'info', form.locked || kit.t(newer ? 'details.reloaded' : 'details.reloadedNone'));
        updateForm(entry);
        renderKept(entry);
        saveDraft(entry, form);
        focusIfShown(form.textarea);
    }, function (e) {
        form.busy = false;
        if ((e && e.userChanged) || entry.dead || entry.form !== form) {
            return;
        }

        updateForm(entry);
        const failure = detailsFailure(e, 'read');
        if (failure.kind === 'gone') {
            goneDetails(entry);
            return;
        }

        showNotice(form.error, 'error', kit.t('details.reloadFailed', { reason: failure.message }), function () {
            reloadForm(entry);
        });
        keepFocusInSection(entry, form.error);
    });
}

function formFailed(entry, error) {
    const failure = detailsFailure(error, 'review');
    if (failure.kind === 'gone') {
        goneDetails(entry);
        return;
    }

    const place = function () {
        return entry.form ? entry.form.error : entry.els.mineMessage;
    };
    if (failure.kind === 'recheck') {
        // Reviews or ratings turned off, or the member left out of WhoCanRate since: the read decides what stays.
        recheckDetails(entry, failure, place);
        return;
    }

    if (failure.kind === 'conflict' && entry.form) {
        showConflict(entry);
        return;
    }

    showNotice(place(), 'error', kit.t('details.reviewNotSaved', { reason: failure.message }), failure.kind === 'retry' ? function () {
        sendReview(entry, false);
    } : null);
    if (entry.form) {
        focusIfShown(entry.form.textarea);
    }
}

// Save, or Overwrite (overwrite): PUT Mine/Review with the text, the form's flag and the review's own precondition
// (reviewBody): Save's from the form's starting point (the review as the form found it: its time, or "no review
// yet"), which the page's own rating saves never move and another window's review never becomes; Overwrite's from
// the row the 409 showed, so a change made after it was shown is a 409 again. A save that went through clears
// the draft and closes the form, unless other unsaved texts of the member's were kept beside it: then the form stays
// open on the review as saved, its new starting point, with those texts beside it and in the draft (a Save
// of one of them once dropped the others without a word).
function sendReview(entry, overwrite) {
    const form = entry.form;
    if (!form || form.busy || form.locked || entry.dead || (overwrite && !form.conflict)) {
        return;
    }

    const text = String(form.textarea.value || '');
    if (text.trim() === '') {
        return;
    }

    const spoiler = !!(form.spoiler && form.spoiler.checked);
    const base = overwrite ? form.conflict.base : form.base;
    form.busy = true;
    showNotice(form.error, null);
    form.conflictEls = null;
    updateForm(entry);
    saveDraft(entry, form);
    enqueue(entry, function () {
        return ratingsApi.setReview(entry.itemId, reviewBody(text, spoiler, base));
    }).then(function (dto) {
        form.busy = false;
        clearTimeout(form.draftTimer);
        kit.storage.remove(form.draft);

        // The member's other unsaved texts (never the other window's review, which this save replaced as they chose).
        const saved = dto && dto.Mine ? String(dto.Mine.Text || '') : text;
        const others = form.kept.filter(function (k) {
            return k.mine && k.text !== text && k.text !== saved;
        });
        if (entry.dead) {
            // The page was left while it was saved: those texts wait in the draft for the next Edit.
            if (others.length > 0 && !entry.noDrafts && detailsCurrentUser() === entry.userId) {
                const mineNow = reviewBase((dto && dto.Mine) || null);
                kit.storage.set(form.draft, { v: 2, text: (mineNow && mineNow.Text) || saved, spoiler: !!(mineNow && mineNow.IsSpoiler), base: mineNow, kept: others, savedUtc: new Date().toISOString() });
            }

            return;
        }

        if (entry.form === form && others.length > 0) {
            keepOthersAfterSave(entry, form, dto, others);
            return;
        }

        if (entry.form === form) {
            entry.formOpen = false;
            entry.form = null;
            kit.clear(entry.els.formHost);
        }

        applyItem(entry, dto);
        announceDetails(entry, kit.t('details.reviewSaved'));
        const edit = entry.els.own.querySelector('.jfur-own-edit');
        if (!focusIfShown(edit)) {
            focusIfShown(entry.slider.slider);
        }
    }, function (e) {
        form.busy = false;
        if (e && e.userChanged) {
            return;
        }

        if (entry.dead) {
            // The page was left while it was saved: said, as a rating's is, whatever the reason but the item gone, with
            // the draft kept for the next time the form opens; nothing at all once the member who wrote it is no longer the
            // one signed in (once, the draft was written back after the sign-out had removed it, with a toast for them).
            const failure = detailsFailure(e, 'review');
            if (failure.kind !== 'gone' && detailsCurrentUser() === entry.userId) {
                const kept = saveDraft(entry, form);
                kit.toast(kit.t(kept ? 'details.reviewNotSavedKept' : 'details.reviewNotSaved', { reason: failure.message || kit.t('details.refused') }));
            }

            return;
        }

        updateForm(entry);
        formFailed(entry, e);
    });
}

// A save that went through while other texts were kept beside the form (sendReview): the review as saved is the form's
// text and starting point (so Save again is no 409, and the answer is no change from elsewhere), the other texts stay
// beside it and in the draft, and the member hears that they are still there, with Discard to let them go (then Cancel
// closes the form with nothing kept).
function keepOthersAfterSave(entry, form, dto, others) {
    const mineNow = (dto && dto.Mine) || null;
    form.base = reviewBase(mineNow);
    form.changedElsewhere = false;
    form.conflict = null;
    form.conflictEls = null;
    form.cancelWarned = false;
    form.kept = others;
    form.textarea.value = (form.base && form.base.Text) || '';
    if (form.spoiler) {
        form.spoiler.checked = !!(form.base && form.base.IsSpoiler);
    }

    showNotice(form.error, null);
    showNotice(form.notice, form.locked ? 'info' : null, form.locked);
    kit.clear(form.restored).append(kit.notice({ kind: 'info', text: kit.t('details.reviewSavedKept'), action: { label: kit.t('details.discard'), onClick: function () { discardDraft(entry); } } }));
    form.restored.querySelector('button').classList.add('jfur-draft-discard');
    kit.setHidden(form.restored, false);
    applyItem(entry, dto);
    updateForm(entry);
    renderKept(entry);
    saveDraft(entry, form);
    announceDetails(entry, kit.t('details.reviewSavedKept'));
    focusIfShown(form.textarea);
}
