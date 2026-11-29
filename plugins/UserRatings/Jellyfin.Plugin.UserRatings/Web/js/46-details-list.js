/*
 * The details section's list (Load more and the order) and its life: mount, read, unmount, the scanner's sync and
 * the view and user changes.
 */

// ----------------------------------------------------------------------------------------------------- the list

// Load more: the next page of the others' rows in the order chosen; its 403 means reviews were turned
// off since the page was read ("Reviews are turned off on this server.", the list and the form gone, no Retry).
function loadMore(entry) {
    if (entry.dead || entry.loadingMore || entry.reviewsOff || entry.offset >= entry.total) {
        return;
    }

    const generation = entry.listGeneration;
    const hadFocus = document.activeElement && entry.els.pager.contains(document.activeElement);
    entry.loadingMore = true;
    showNotice(entry.els.listMessage, null);
    updatePager(entry);
    detailsRead(entry, function () {
        return ratingsApi.reviews(entry.itemId, { startIndex: entry.offset, limit: detailsPageSize(entry), sort: entry.sort });
    }).then(function (page) {
        if (entry.dead || generation !== entry.listGeneration) {
            return;
        }

        const items = (page && page.Items) || [];
        entry.loadingMore = false;
        entry.reviews = mergeReviews(entry.reviews, items);
        entry.offset += items.length;
        entry.total = items.length === 0 ? entry.offset : Math.max(entry.offset, Number(page.TotalRecordCount) || 0);
        const added = renderList(entry, 'append');
        if (hadFocus && !focusIfShown(entry.els.more) && added) {
            // The last page: Load more went, so the focus goes to the first row it brought (no tab stop of its own).
            added.focus();
        }
    }, function (e) {
        if (entry.dead || generation !== entry.listGeneration) {
            return;
        }

        entry.loadingMore = false;
        listFailed(entry, e, function () {
            loadMore(entry);
        });
    });
}

function listFailed(entry, error, retry) {
    const failure = detailsFailure(error, 'more');
    if (failure.kind === 'gone') {
        goneDetails(entry);
        return;
    }

    if (failure.kind === 'reviewsOff') {
        const hadFocus = document.activeElement && entry.els.reviews.contains(document.activeElement);
        entry.reviewsOff = true;
        entry.reviewsOffSaid = true;
        renderDetails(entry, 'all');
        if (hadFocus) {
            focusIfShown(entry.slider.slider);
        }

        return;
    }

    renderList(entry, null);
    showNotice(entry.els.listMessage, 'error', kit.t('details.moreFailed', { reason: failure.message }), retry);
}

// A new order: the first page again in that order.
function changeSort(entry, sort) {
    if (entry.dead || DETAILS_SORTS.indexOf(sort) < 0) {
        return;
    }

    entry.sort = sort;
    entry.listGeneration++;
    const generation = entry.listGeneration;
    const hadFocus = document.activeElement === entry.els.sort;
    entry.loadingMore = true;
    entry.els.sort.disabled = true;
    showNotice(entry.els.listMessage, null);
    updatePager(entry);
    return detailsRead(entry, function () {
        return ratingsApi.reviews(entry.itemId, { startIndex: 0, limit: detailsPageSize(entry), sort: sort });
    }).then(function (page) {
        if (entry.dead || generation !== entry.listGeneration) {
            return;
        }

        const items = (page && page.Items) || [];
        entry.loadingMore = false;
        entry.els.sort.disabled = false;
        entry.reviews = mergeReviews([], items);
        entry.offset = items.length;
        entry.total = Math.max(entry.offset, Number(page.TotalRecordCount) || 0);
        renderList(entry, 'replace');
        if (hadFocus) {
            // The select was disabled while the page loaded, which took the focus from it.
            focusIfShown(entry.els.sort);
        }
    }, function (e) {
        if (entry.dead || generation !== entry.listGeneration) {
            return;
        }

        entry.loadingMore = false;
        entry.els.sort.disabled = false;
        listFailed(entry, e, function () {
            changeSort(entry, sort);
        });
    });
}

// --------------------------------------------------------------------------------------------- mount and unmount

function insertDetails(entry) {
    if (!entry.els || entry.els.section.isConnected) {
        return;
    }

    const place = sectionPlace(entry.page);
    if (place) {
        place.parent.insertBefore(entry.els.section, place.before);
        syncDetailsExtras();
    }
}

// Unmounts: the slider hands a waiting change on (saved once, after the save in flight) and goes inert, the section
// goes. A write still in the queue finishes, and its answer is dropped.
function teardownDetails(entry) {
    if (entry.dead) {
        return;
    }

    entry.dead = true;
    // An open form's text is the member's draft: Back on the TV layout, another item, another view.
    entry.draftKept = !!entry.form && saveDraft(entry, entry.form);
    if (entry.slider) {
        entry.slider.destroy();
    }

    if (entry.els) {
        entry.els.section.remove();
    }

    // The chip and the Rate button go with it (50-chip.js).
    syncDetailsExtras();
}

// The item answered 403 or 404 (after a write too): nothing shown for it until the page is shown again (another item,
// a restored view), so the scanner doesn't read it over and over.
function goneDetails(entry) {
    const hadForm = !!entry.form && !entry.dead;
    teardownDetails(entry);
    entry.state = 'none';
    if (hadForm && entry.draftKept) {
        // The section went with the member's unsaved text in it: it is kept, and they are told where.
        kit.toast(kit.t('details.draftKept'));
    }
}

function leaveDetails(entry) {
    teardownDetails(entry);
    if (detailsState.entry === entry) {
        detailsState.entry = null;
    }
}

function showDetails(entry, dto) {
    if (!entry.els) {
        entry.expanded = !(entry.caps && entry.caps.Display && entry.caps.Display.SectionExpandedByDefault === false);
        entry.mine = dto && dto.Mine ? dto.Mine : null;
        buildDetailsSection(entry);
    }

    showNotice(entry.els.loadError, null);
    [entry.els.summary, entry.els.mine, entry.els.reviews].forEach(function (node) {
        kit.setHidden(node, false);
    });
    entry.state = 'shown';
    applyItem(entry, dto, { reviews: true, stars: true });
    insertDetails(entry);
}

// A read that failed for a reason of its own (busy, no answer): the section with the sentence and Retry.
function showLoadError(entry, failure) {
    if (!entry.els) {
        entry.expanded = true;
        buildDetailsSection(entry);
    }

    [entry.els.summary, entry.els.copies, entry.els.mine, entry.els.reviews].forEach(function (node) {
        kit.setHidden(node, true);
    });
    showNotice(entry.els.loadError, 'error', kit.t('details.loadFailed', { reason: failure.message }), function () {
        loadDetails(entry);
    });
    insertDetails(entry);
}

function loadDetails(entry) {
    entry.state = 'loading';
    Promise.all([ratingsApi.capabilities(), ratingsApi.item(entry.itemId)]).then(function (answers) {
        if (entry.dead) {
            return;
        }

        entry.caps = answers[0] || RATINGS_DEFAULT_CAPABILITIES;
        if (entry.caps.Enabled === false) {
            goneDetails(entry);
            return;
        }

        showDetails(entry, answers[1]);
    }, function (e) {
        if (entry.dead) {
            return;
        }

        const failure = detailsFailure(e, 'read');
        if (failure.kind === 'gone') {
            goneDetails(entry);
            return;
        }

        if (!entry.caps) {
            entry.caps = RATINGS_DEFAULT_CAPABILITIES;
        }

        entry.state = 'error';
        showLoadError(entry, failure);
    });
}

function createDetailsEntry(page, itemId) {
    return {
        page: page,
        itemId: itemId,
        // The member the section is for: its writes go only while they are the one signed in.
        userId: detailsCurrentUser(),
        userToastShown: false,
        // The member's session expired: no more drafts are written for this section.
        noDrafts: false,
        state: 'loading',
        dead: false,
        queue: Promise.resolve(),
        caps: null,
        summary: null,
        mine: null,
        can: null,
        copies: [],
        partial: false,
        reviews: [],
        offset: 0,
        total: 0,
        sort: DETAILS_SORTS[0],
        listGeneration: 0,
        loadingMore: false,
        reviewsOff: false,
        reviewsOffSaid: false,
        formOpen: false,
        form: null,
        busy: false,
        expanded: true,
        sliderState: undefined,
        ownKey: null,
        ownButtons: null,
        els: null,
        slider: null,
        // The chip and the Rate button (50-chip.js), and the item's type for ShowDetailButton Auto, asked once.
        chip: null,
        rateButton: null,
        typeAsked: false,
        itemType: null
    };
}

// The scanner (kit.observe: after DOM changes, viewshow and hash changes): one section, on the shown details page, for
// the item in the hash. Another page or item unmounts the one there was; a section of ours left anywhere else goes.
function syncDetailsSection() {
    const page = shownDetailPage();
    const itemId = page ? kit.id(kit.hashParams().get('id')) : '';
    let entry = detailsState.entry;
    if (entry && (!page || entry.page !== page || entry.itemId !== itemId)) {
        leaveDetails(entry);
        entry = null;
    }

    document.querySelectorAll('.jfur-section').forEach(function (node) {
        if (!entry || !entry.els || node !== entry.els.section) {
            node.remove();
        }
    });
    if (!page || !itemId) {
        return;
    }

    if (entry) {
        if (entry.state === 'shown' || entry.state === 'error') {
            // jellyfin-web wrote the column again: the same section goes back in.
            insertDetails(entry);
        }

        return;
    }

    entry = createDetailsEntry(page, itemId);
    detailsState.entry = entry;
    loadDetails(entry);
}

// viewshow: a restored view (Back, the view cache) reads the item again, since another member may have rated
// it meanwhile; the scanner, which runs after every viewshow, mounts the section again.
function onDetailsViewShow(view, detail) {
    if (detail && detail.isRestored === true && detailsState.entry) {
        // The chip stays, saying what it said, until the new read answers (50-chip.js).
        keepChip(detailsState.entry);
        leaveDetails(detailsState.entry);
    }
}

// A sign-out or another user (kit.user.onChange): the section and the capabilities are the previous user's.
function onDetailsUserChange(userId) {
    ratingsApi.forget();
    if (detailsState.entry) {
        leaveDetails(detailsState.entry);
    }

    // The drafts are the member's who wrote them: those of a member who signed out go, and so does any other
    // member's when one signs in (a sign-out this page didn't see).
    removeOtherDrafts(userId || null);
}
