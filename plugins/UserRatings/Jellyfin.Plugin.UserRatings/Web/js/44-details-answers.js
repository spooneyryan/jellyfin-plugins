/*
 * The details section's answers and writes: an item answer applied, the member's change seen, the one write queue,
 * the rating's save and its failures, Clear and Delete.
 */

// --------------------------------------------------------------------------------------------- the answers

// An item answer (GET Items, or a write's answer): Mine and Can always; the summary and the copies unless
// it is partial (IsPartial: they stay as shown, and the next view reads them again); the first page of the others'
// rows only for a read of the page's own (opts.reviews), since a member's own write never changes them. opts.stars puts
// the slider at the server's stars unless a change of the member's is waiting or being saved.
function applyItem(entry, dto, opts) {
    if (!dto || entry.dead) {
        return;
    }

    opts = opts || {};
    entry.mine = dto.Mine || null;
    if (dto.Can) {
        entry.can = dto.Can;
    }

    noticeReviewChanged(entry);
    if (dto.IsPartial === true) {
        entry.partial = true;
    } else {
        entry.partial = false;
        if (dto.Summary) {
            entry.summary = dto.Summary;
        }

        entry.copies = Array.isArray(dto.OtherCopies) ? dto.OtherCopies : [];
        if (opts.reviews && dto.Reviews) {
            entry.reviews = mergeReviews([], dto.Reviews.Items);
            entry.offset = (dto.Reviews.Items || []).length;
            entry.total = Math.max(entry.offset, Number(dto.Reviews.TotalRecordCount) || 0);
        }
    }

    if (opts.stars && entry.slider && !entry.slider.isPending() && !entry.slider.isSaving()) {
        const stars = entry.mine && Number(entry.mine.Stars) > 0 ? Number(entry.mine.Stars) : 0;
        if (entry.slider.savedValue() !== stars || entry.slider.value() !== stars) {
            entry.slider.setValue(stars);
        }
    }

    renderDetails(entry, opts.reviews ? 'all' : null);
}

// An open form after an answer: its starting point never moves (the review's own precondition, IfReviewUpdatedUtc or
// IfNoReview, is untouched by the page's own rating saves); once the answer shows another window changed the review
// (its text, its flag or its own time), the form says so, and Save gets the 409.
function noticeReviewChanged(entry) {
    const form = entry.form;
    if (!form || form.changedElsewhere) {
        return;
    }

    if (reviewChangedSince(form.base, entry.mine)) {
        form.changedElsewhere = true;
        if (!form.locked) {
            showNotice(form.notice, 'info', kit.t('details.changedNotice'));
        }
    }
}

// The signed-in member's id now (the API reads the token per call).
function detailsCurrentUser() {
    return ratingsUserKey();
}

// A queued write (or a read, quiet) of a member who is no longer signed in: never sent with the next member's session,
// and its answer never shown in their section. A write says once that it wasn't saved; a read says nothing.
function detailsUserChanged(entry, quiet) {
    const error = new Error('The signed-in member changed');
    error.userChanged = true;
    if (!quiet && !entry.userToastShown) {
        entry.userToastShown = true;
        kit.toast(kit.t('details.notSavedUserChanged'));
    }

    if (!entry.dead) {
        // What the section shows is the previous member's: it goes, and the scanner mounts the new member's.
        leaveDetails(entry);
    }

    return error;
}

// A read of the section (the item again, Reload, the 409's newer review, a page of rows): sent only while the member the
// section is for is the one signed in, and its answer used only while they still are (once, Reload and
// refreshDetails read under the next member's session and showed their row in the previous member's section).
function detailsRead(entry, call) {
    if (detailsCurrentUser() !== entry.userId) {
        return Promise.reject(detailsUserChanged(entry, true));
    }

    return call().then(function (answer) {
        if (detailsCurrentUser() !== entry.userId) {
            throw detailsUserChanged(entry, true);
        }

        return answer;
    });
}

// Every write of the section, in the order made (one at a time), each only while the member who made it is the one signed
// in (once, the queued writes and the slider's hand-off went out under the next member's session after a user change).
function enqueue(entry, task) {
    const run = entry.queue.then(function () {
        if (detailsCurrentUser() !== entry.userId) {
            throw detailsUserChanged(entry);
        }

        return task();
    });
    entry.queue = run.then(function () {}, function () {});
    return run;
}

// Reads the item again (after a write's 403, a delete's 204): the server decides what is shown; 403 or 404 removes the
// section.
function refreshDetails(entry) {
    return detailsRead(entry, function () {
        return ratingsApi.item(entry.itemId);
    }).then(function (dto) {
        applyItem(entry, dto, { stars: true });
        return true;
    }, function (e) {
        if (e && e.userChanged) {
            return false;
        }

        if (detailsFailure(e, 'read').kind === 'gone') {
            goneDetails(entry);
        } else {
            kit.report(e);
        }

        return false;
    });
}

// A write's answer of 403: read the item again; the section stays only when that read is a 200, and then the server's
// sentence says why the write didn't go.
function recheckDetails(entry, failure, place) {
    return refreshDetails(entry).then(function (ok) {
        if (ok && !entry.dead) {
            showNotice(place(), 'error', failure.message || kit.t('details.refused'), null);
        }
    });
}

function ratingFailed(entry, error, value) {
    if (error && error.userChanged) {
        // Never sent; its toast is said once.
        throw error;
    }

    const failure = detailsFailure(error, 'rating');
    if (entry.dead) {
        // The page was left with this change waiting (destroy's hand-off): say so once it fails for a reason of its own.
        if (failure.kind === 'retry' || failure.kind === 'invalid') {
            kit.toast(kit.t('details.ratingNotSaved', { reason: failure.message }));
        }

        throw error;
    }

    if (failure.kind === 'gone') {
        // Saved, or not, the section goes either way; no "couldn't save".
        goneDetails(entry);
        return;
    }

    if (failure.kind === 'recheck') {
        recheckDetails(entry, failure, function () {
            return entry.els && entry.els.mineMessage;
        });
        throw error;
    }

    showNotice(entry.els.mineMessage, 'error', kit.t('details.ratingNotSaved', { reason: failure.message }), failure.kind === 'retry' ? function () {
        retryRating(entry, value);
    } : null);
    throw error;
}

// The slider's onCommit: PUT Mine/Rating; the widget shows "Saving…", says "Saved" on success and puts
// the last saved value back on a failure (the promise rejects), which is when the page shows why, with Retry.
function saveRating(entry, value) {
    return enqueue(entry, function () {
        return ratingsApi.setRating(entry.itemId, value).then(function (dto) {
            if (!entry.dead) {
                showNotice(entry.els.mineMessage, null);
                applyItem(entry, dto);
            }
        }, function (e) {
            return ratingFailed(entry, e, value);
        });
    });
}

// Retry of a rating the server didn't take: the same value again; its answer is the server's value for the slider.
function retryRating(entry, value) {
    showNotice(entry.els.mineMessage, null);
    enqueue(entry, function () {
        return ratingsApi.setRating(entry.itemId, value);
    }).then(function (dto) {
        if (entry.dead) {
            return;
        }

        applyItem(entry, dto, { stars: true });
        entry.slider.announce(value === 1 ? kit.t('stars.savedOne') : kit.t('stars.saved', { stars: formatStars(value) }));
    }, function (e) {
        try {
            ratingFailed(entry, e, value);
        } catch (ignored) {
            // shown by ratingFailed
        }
    });
}

// Clear: only the stars (DELETE Mine/Rating); with a review it asks first. A change not handed on yet
// is dropped; one being saved goes first (the queue), then the clear.
function onClear(entry) {
    if (entry.busy || entry.dead) {
        return;
    }

    const text = !!(entry.mine && entry.mine.Text);
    const asked = text
        ? detailsConfirm({ title: kit.t('details.clearTitle'), message: kit.t('details.clearMessage'), confirm: kit.t('details.clearConfirm') })
        : Promise.resolve(true);
    asked.then(function (yes) {
        if (!yes || entry.dead) {
            return;
        }

        const slider = entry.slider;
        const onServer = !!(entry.mine && Number(entry.mine.Stars) > 0) || slider.isSaving();
        slider.setValue(slider.savedValue());
        if (!onServer) {
            // Nothing saved yet: the waiting change is all there was.
            slider.setValue(0);
            slider.announce(kit.t('details.cleared'));
            renderMineActions(entry);
            focusIfShown(slider.slider);
            return;
        }

        runWrite(entry, 'clear', function () {
            return ratingsApi.clearRating(entry.itemId);
        }, function (dto) {
            slider.setValue(0);
            applyItem(entry, dto);
            slider.announce(kit.t('details.cleared'));
            focusIfShown(slider.slider);
        }, function () {
            return entry.els.mineMessage;
        }, function () {
            onClear(entry);
        });
    });
}

// Delete on the own review card: the rating and the review (DELETE Mine, 204), after asking.
function onDelete(entry) {
    if (entry.busy || entry.dead) {
        return;
    }

    detailsConfirm({ title: kit.t('details.deleteTitle'), message: kit.t('details.deleteMessage'), confirm: kit.t('details.deleteConfirm') }).then(function (yes) {
        if (!yes || entry.dead) {
            return;
        }

        entry.slider.setValue(entry.slider.savedValue());
        runWrite(entry, 'delete', function () {
            return ratingsApi.deleteMine(entry.itemId);
        }, function () {
            entry.mine = null;
            entry.slider.setValue(0);
            renderDetails(entry, null);
            announceDetails(entry, kit.t('details.deleted'));
            focusIfShown(entry.slider.slider);
            return refreshDetails(entry);
        }, function () {
            return entry.els.mineMessage;
        }, function () {
            onDelete(entry);
        });
    });
}

// A clear or a delete through the queue, with the section's controls disabled meanwhile; a failure as detailsFailure says.
function runWrite(entry, op, call, done, place, retry) {
    entry.busy = true;
    showNotice(place(), null);
    renderDetails(entry, null);
    return enqueue(entry, call).then(function (answer) {
        entry.busy = false;
        if (!entry.dead) {
            return done(answer);
        }
    }, function (e) {
        entry.busy = false;
        if (entry.dead) {
            return;
        }

        const failure = detailsFailure(e, op);
        renderDetails(entry, null);
        if (failure.kind === 'gone') {
            goneDetails(entry);
        } else if (failure.kind === 'recheck') {
            recheckDetails(entry, failure, place);
        } else {
            showNotice(place(), 'error', kit.t(op === 'delete' ? 'details.deleteFailed' : 'details.clearFailed', { reason: failure.message }), failure.kind === 'retry' ? retry : null);
            keepFocusInSection(entry, place());
        }
    });
}

// After a failed write the focus stays on the control that had it; should it have gone to the page's body all the
// same, it goes to the notice's Try again, so the TV layout's D-pad and Enter stay in the section.
function keepFocusInSection(entry, place) {
    const active = document.activeElement;
    if (entry.dead || (active && active !== document.body && active.isConnected)) {
        return;
    }

    focusIfShown(place && place.querySelector('button'));
}
