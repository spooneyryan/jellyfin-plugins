/*
 * The details section's frame and its render: the title, the summary and histogram, the copies' hint, the member's
 * own rating and review, and the list of the others' rows.
 */

// The section's frame: its title (a disclosure button, but no tab stop on the TV layout, where the section is always
// open, so the D-pad goes from the details links straight to "Your rating"), the summary, the copies'
// hint, the member's own part and the list. Filled by renderDetails.
function buildDetailsSection(entry) {
    const n = ++detailsState.count;
    const tv = kit.layout.isTv();
    const parts = kit.section({ title: '', className: 'jfur-section' + (tv ? ' jfur-section-tv' : ''), bodyClass: 'jfur-section-body', attrs: { 'data-jfur-item': entry.itemId } });
    const bodyId = 'jfur-section-' + n + '-body';
    parts.body.id = bodyId;
    const icon = kit.icon('expand_less', 'jfur-section-toggle-icon');
    const toggle = kit.h('button', { type: 'button', class: 'jfur-section-toggle', 'aria-expanded': 'true', 'aria-controls': bodyId, tabindex: tv ? '-1' : null }, [
        kit.h('span', { class: 'jfur-section-heading', text: kit.t('details.title') }),
        icon
    ]);
    parts.title.textContent = '';
    parts.title.append(toggle);
    toggle.addEventListener('click', function () {
        setExpanded(entry, !entry.expanded);
    });

    const labelId = 'jfur-section-' + n + '-rating';
    const els = {
        section: parts.section,
        body: parts.body,
        toggle: toggle,
        toggleIcon: icon,
        loadError: kit.h('div', { class: 'jfur-load-error' }),
        summary: kit.h('div', { class: 'jfur-summary' }),
        copies: kit.h('div', { class: 'jfur-copies' }),
        mine: kit.h('div', { class: 'jfur-mine' }),
        mineMessage: kit.h('div', { class: 'jfur-mine-message' }),
        // NotARater's read-only stars and their note, in the slider's place: nothing to do with them, so no
        // tab stop; while they are shown, tabindex -1 so that they can take the focus when the slider turns read-only under
        // it (on the TV layout the focus fell to the page's body, out of the D-pad's reach).
        readOnly: kit.h('span', { class: 'jfur-mine-readonly' }),
        clear: kit.button(kit.t('details.clear'), { className: 'jfur-clear', onClick: function () { onClear(entry); } }),
        write: kit.button(kit.t('details.write'), { className: 'jfur-write', onClick: function () { openForm(entry); } }),
        actions: null,
        own: kit.h('div', { class: 'jfur-own' }),
        formHost: kit.h('div', { class: 'jfur-form-host' }),
        reviews: kit.h('div', { class: 'jfur-reviews' }),
        toolbar: null,
        sort: null,
        list: kit.h('div', { class: 'jfur-review-list', role: 'list', 'aria-label': kit.t('details.listLabel') }),
        listMessage: kit.h('div', { class: 'jfur-list-message' }),
        reviewsOff: kit.h('p', { class: 'jfur-reviews-off', role: 'status', text: kit.t('details.reviewsOff') }),
        live: kit.h('span', { class: 'jfur-sr-only jfur-section-live', role: 'status', 'aria-live': 'polite', 'aria-atomic': 'true' }),
        labelId: labelId
    };
    els.actions = kit.h('div', { class: 'jfur-mine-actions' }, [els.clear, els.write]);
    const sortId = 'jfur-section-' + n + '-sort';
    els.sort = kit.select({ id: sortId, class: 'jfur-sort' }, DETAILS_SORTS.map(function (s) {
        return { value: s, text: kit.t('details.sort' + s) };
    }));
    els.sort.value = entry.sort;
    els.sort.addEventListener('change', function () {
        changeSort(entry, els.sort.value);
    });
    els.toolbar = kit.h('div', { class: 'jfur-reviews-toolbar' }, [kit.h('label', { for: sortId, class: 'jfur-sort-label', text: kit.t('details.sort') }), els.sort]);
    els.more = kit.button(kit.t('details.loadMore'), { className: kit.cls('pager-more'), onClick: function () { loadMore(entry); } });
    els.moreStatus = kit.h('span', { class: kit.cls('pager-status'), role: 'status' });
    els.pager = kit.h('div', { class: kit.cls('pager') }, [els.more, els.moreStatus]);

    entry.slider = createStarSlider({
        value: entry.mine && entry.mine.Stars ? entry.mine.Stars : 0,
        labelledBy: labelId,
        onCommit: function (value) {
            return saveRating(entry, value);
        },
        onChange: function () {
            renderMineActions(entry);
        }
    });
    els.mine.append(
        kit.h('div', { class: 'jfur-mine-row' }, [kit.h('span', { id: labelId, class: 'jfur-mine-label', text: kit.t('stars.yourRating') }), entry.slider.element, els.readOnly]),
        els.mineMessage,
        els.actions,
        els.own,
        els.formHost
    );
    els.reviews.append(els.toolbar, els.list, els.listMessage, els.pager, els.reviewsOff);
    parts.body.append(els.loadError, els.summary, els.copies, els.mine, els.reviews, els.live);
    [els.loadError, els.mineMessage, els.listMessage, els.reviewsOff, els.readOnly].forEach(function (node) {
        kit.setHidden(node, true);
    });
    entry.els = els;
    setExpanded(entry, entry.expanded);
}

function setExpanded(entry, expanded) {
    entry.expanded = kit.layout.isTv() ? true : !!expanded;
    const els = entry.els;
    kit.setHidden(els.body, !entry.expanded);
    els.toggle.setAttribute('aria-expanded', entry.expanded ? 'true' : 'false');
    els.toggleIcon.classList.toggle('expand_less', entry.expanded);
    els.toggleIcon.classList.toggle('expand_more', !entry.expanded);
}

function renderSummary(entry, offers) {
    const s = detailsSummary(entry.summary, detailsDisplay(entry), detailsCopies(entry.copies), offers.rate, entry.reviewsOff || offers.reviewsOff);
    if (!s) {
        return;
    }

    const els = entry.els;
    const children = [];
    if (s.kind === 'average') {
        children.push(kit.h('span', { class: 'jfur-summary-average' }, [
            renderStars(s.value, { label: s.label, className: 'jfur-summary-stars' }),
            kit.h('span', { class: 'jfur-summary-value', 'aria-hidden': 'true', text: s.average })
        ]));
    } else {
        children.push(kit.h('span', { class: 'jfur-summary-empty', text: s.text }));
    }

    if (s.counts) {
        children.push(kit.h('span', { class: 'jfur-summary-counts', text: s.counts }));
    }

    // The histogram only beside an average: under MinRatingsForAverage it would show what the average hides.
    if (s.kind === 'average' && detailsDisplay(entry).ShowHistogram !== false) {
        const histogram = detailsHistogram(entry.summary.Distribution);
        children.push(kit.h('span', { class: 'jfur-histogram', role: 'img', 'aria-label': histogram.label }, histogram.bars.map(function (bar) {
            const node = kit.h('span', { class: 'jfur-histogram-bar' + (bar.count === 0 ? ' jfur-histogram-zero' : ''), 'data-stars': String(bar.stars), 'data-count': String(bar.count) });
            node.style.height = Math.max(bar.count > 0 ? 8 : 4, bar.percent) + '%';
            return node;
        })));
    }

    els.summary.setAttribute('data-jfur-summary', s.kind);
    els.summary.append.apply(kit.clear(els.summary), children);
}

function renderCopies(entry) {
    if (entry.partial) {
        return;
    }

    const els = entry.els;
    const copies = detailsCopies(entry.copies);
    els.copies.append.apply(kit.clear(els.copies), copies.map(function (copy) {
        const text = detailsCopyText(copy, detailsDisplay(entry));
        const line = kit.h('p', { class: 'jfur-copy', 'data-jfur-copy': kit.id(copy.ItemId) });
        line.append.apply(line, sentenceWith(text.key, text.vars, 'library', isolatedText('span', 'jfur-copy-library', copy.LibraryName || '')));
        if (text.mine) {
            line.append(document.createTextNode(kit.t('details.separator') + text.mine));
        }

        // The link names what it opens ("Open the copy in Movies 2"), also read alone in a screen reader's list of links.
        const open = kit.h('a', { class: kit.cls('link') + ' jfur-copy-open', href: kit.itemHref(copy.ItemId) });
        open.append.apply(open, copy.LibraryName
            ? sentenceWith('details.openCopy', {}, 'library', isolatedText('span', 'jfur-copy-library', copy.LibraryName))
            : [document.createTextNode(kit.t('details.openCopyUnnamed'))]);
        line.append(document.createTextNode(kit.t('details.separator')), open);
        return line;
    }));
    kit.setHidden(els.copies, copies.length === 0);
}

function hasStars(entry) {
    return !!(entry.mine && Number(entry.mine.Stars) > 0) || (!!entry.slider && entry.slider.value() > 0);
}

// A control of the section while a clear or a delete is under way: aria-disabled, never the
// disabled property, so a control that has the focus keeps it (a disabled one loses it, and a 503 then left the focus on
// the page's body); its own handler does nothing meanwhile (entry.busy).
function setBusyControl(button, busy) {
    if (!button) {
        return;
    }

    if (busy) {
        button.setAttribute('aria-disabled', 'true');
    } else {
        button.removeAttribute('aria-disabled');
    }
}

function renderMineActions(entry) {
    if (!entry.els || entry.dead) {
        return;
    }

    const offers = detailsOffers(entry.can);
    const els = entry.els;
    const reviewsOff = entry.reviewsOff || offers.reviewsOff;
    kit.setHidden(els.clear, !(offers.own && hasStars(entry)));
    setBusyControl(els.clear, entry.busy);
    kit.setHidden(els.write, !(offers.review && !reviewsOff && !entry.formOpen && !(entry.mine && entry.mine.Text)));
    // A draft waiting: "Continue your review".
    els.write.textContent = hasDraft(entry) ? kit.t('details.writeDraft') : kit.t('details.write');
    kit.setHidden(els.actions, kit.isHidden(els.clear) && kit.isHidden(els.write));
}

// The own review card, built again only when what it shows changed, so a control of it
// keeps the focus across the answers of other writes; a clear or a delete under way only marks its buttons (before, the card
// was built again when one began and when it failed, so the focused Delete was gone).
function renderOwn(entry, offers) {
    const els = entry.els;
    const mine = entry.mine;
    const reviewsOff = entry.reviewsOff || offers.reviewsOff;
    const show = !!(mine && mine.Text) && !entry.formOpen && !reviewsOff;
    const key = show ? JSON.stringify([mine.Text, mine.IsSpoiler === true, mine.Edited, mine.ReviewUpdatedUtc, mine.UpdatedUtc, offers.review, offers.own]) : '';
    if (key !== entry.ownKey) {
        entry.ownKey = key;
        entry.ownButtons = null;
        if (!show) {
            kit.clear(els.own);
            kit.setHidden(els.own, true);
            return;
        }

        const edit = offers.review ? kit.button(kit.t('details.edit'), { className: 'jfur-own-edit', onClick: function () { openForm(entry); } }) : null;
        const remove = offers.own ? kit.button(kit.t('details.delete'), { className: 'jfur-own-delete', onClick: function () { onDelete(entry); } }) : null;
        entry.ownButtons = { edit: edit, remove: remove };
        // The member's own text is shown to them, a spoiler too, with its flag.
        kit.clear(els.own).append(kit.h('div', { class: 'jfur-own-review' }, [
            kit.h('div', { class: 'jfur-own-head' }, [
                kit.h('span', { class: 'jfur-own-title', text: kit.t('details.yourReview') }),
                reviewTime(mine.ReviewUpdatedUtc || mine.UpdatedUtc, mine.Edited === true),
                mine.IsSpoiler === true ? kit.h('span', { class: 'jfur-spoiler-flag', text: kit.t('details.spoiler') }) : null
            ]),
            reviewText(mine.Text, false),
            edit || remove ? kit.h('div', { class: 'jfur-own-actions' }, [edit, remove]) : null
        ]));
        kit.setHidden(els.own, false);
    }

    if (entry.ownButtons) {
        setBusyControl(entry.ownButtons.edit, entry.busy);
        setBusyControl(entry.ownButtons.remove, entry.busy);
        if (entry.ownButtons.edit) {
            // A draft waiting: Edit reads "Continue editing".
            entry.ownButtons.edit.textContent = hasDraft(entry) ? kit.t('details.editDraft') : kit.t('details.edit');
        }
    }
}

// What the member's own rating shows for what they may do: the slider; while a clear or a delete is
// queued or under way the slider taking no input; NotARater read-only stars (renderStars, no tab
// stop: there is nothing to do with them) with "Rating is limited to selected members." beside them, in the reading
// order; NeedsPlay, ReadOnly and a reason the page doesn't know the disabled slider (aria-disabled, still a tab stop, so
// Tab and the D-pad reach it and hear its note, which is its description).
function renderRating(entry, offers) {
    const els = entry.els;
    const reason = offers.rate ? null : offers.reason;
    const readOnly = reason === 'NotARater';
    const stars = entry.mine && Number(entry.mine.Stars) > 0 ? Number(entry.mine.Stars) : 0;
    const state = reason ? 'reason:' + reason + (readOnly ? ':' + stars : '') : (entry.busy ? 'busy' : '');
    if (state === entry.sliderState) {
        return;
    }

    entry.sliderState = state;
    if (readOnly) {
        const active = document.activeElement;
        const hadFocus = !!active && (entry.slider.element.contains(active) || els.readOnly.contains(active));
        entry.slider.setDisabled({ reason: reason });
        kit.clear(els.readOnly).append(
            renderStars(stars, { className: 'jfur-mine-stars' }),
            kit.h('span', { class: 'jfur-mine-note jfur-isolate', dir: 'auto', text: kit.t(readOnlyNoteKey(reason)) })
        );
        kit.setHidden(entry.slider.element, true);
        els.readOnly.setAttribute('tabindex', '-1');
        kit.setHidden(els.readOnly, false);
        if (hadFocus) {
            // The slider had the focus as it went: the read-only stars, in its place, take it.
            focusIfShown(els.readOnly);
        }

        return;
    }

    if (document.activeElement && els.readOnly.contains(document.activeElement)) {
        // Allowed again while the read-only stars have the focus: the slider, in their place, takes it.
        kit.setHidden(entry.slider.element, false);
        focusIfShown(entry.slider.slider);
    }

    kit.setHidden(els.readOnly, true);
    els.readOnly.removeAttribute('tabindex');
    kit.clear(els.readOnly);
    kit.setHidden(entry.slider.element, false);
    entry.slider.setDisabled(reason ? { reason: reason, note: kit.t(readOnlyNoteKey(reason)) } : (entry.busy ? { reason: 'Busy' } : null));
}

function renderMine(entry) {
    const offers = detailsOffers(entry.can);
    renderRating(entry, offers);
    const reviewsOff = entry.reviewsOff || offers.reviewsOff;
    if (entry.formOpen) {
        // Reviews turned off, or the member may no longer write: the form stays, read-only, with its text, until the member
        // closes it (it once went, and the text with it); allowed again, it can be saved again.
        lockForm(entry, offers.review && !reviewsOff ? null : kit.t('details.formLocked'));
    }

    renderMineActions(entry);
    renderOwn(entry, offers);
}

// Load more: shown while the server has more rows, disabled with "Loading…" while a page loads. A
// button the member presses, never pressed for them when it scrolls into view (the kit's pager does that on a full page):
// in the middle of a details page that would push the cast and More like this away as the member scrolls.
function updatePager(entry) {
    const els = entry.els;
    const offers = detailsOffers(entry.can);
    const hasMore = !entry.reviewsOff && !offers.reviewsOff && entry.offset < entry.total;
    kit.setHidden(els.pager, !hasMore && !entry.loadingMore);
    kit.setHidden(els.more, !hasMore);
    els.more.disabled = !!entry.loadingMore;
    els.moreStatus.textContent = entry.loadingMore ? kit.t('details.loading') : '';
}

// The other members' rows: 'replace' builds them again (a new order), 'append' adds the rows not shown yet (Load more).
function renderList(entry, mode) {
    const els = entry.els;
    const offers = detailsOffers(entry.can);
    if (entry.reviewsOff || offers.reviewsOff) {
        kit.clear(els.list);
        [els.toolbar, els.list, els.listMessage].forEach(function (node) {
            kit.setHidden(node, true);
        });
        entry.loadingMore = false;
        updatePager(entry);
        kit.setHidden(els.reviewsOff, !entry.reviewsOffSaid);
        return;
    }

    kit.setHidden(els.reviewsOff, true);
    let added = null;
    if (mode === 'replace' || mode === 'all') {
        els.list.append.apply(kit.clear(els.list), entry.reviews.map(function (review) {
            return reviewRow(review, entry);
        }));
    } else if (mode === 'append') {
        const shown = {};
        Array.prototype.forEach.call(els.list.children, function (row) {
            shown[row.getAttribute('data-jfur-review')] = true;
        });
        entry.reviews.forEach(function (review) {
            if (!shown[kit.id(review.Id)]) {
                const row = reviewRow(review, entry);
                els.list.append(row);
                added = added || row;
            }
        });
    }

    kit.setHidden(els.list, entry.reviews.length === 0);
    kit.setHidden(els.toolbar, entry.total < 2 && entry.sort === DETAILS_SORTS[0]);
    updatePager(entry);
    return added;
}

function renderDetails(entry, listMode) {
    if (!entry.els || entry.dead) {
        return;
    }

    const offers = detailsOffers(entry.can);
    renderSummary(entry, offers);
    renderCopies(entry);
    renderMine(entry);
    if (listMode) {
        renderList(entry, listMode);
    }

    // The chip and the Rate button follow the summary and the section (50-chip.js).
    syncDetailsExtras();
}
