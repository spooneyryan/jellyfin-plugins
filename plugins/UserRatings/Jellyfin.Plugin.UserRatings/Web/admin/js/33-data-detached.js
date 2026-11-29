// The Data tab's "Detached & ambiguous" list (mountDetached): its pages, Relink and Purge….

// ------------------------------------------------------------------------------------------------- the detached list

function mountDetached(view) {
    kit.injectStyles();
    const state = { reason: '', startIndex: 0, total: 0, generation: 0, empty: false };
    const n = kit.nextId('det');
    const reasons = dataChoices(n + '-reason', 'det.reason', [''].concat(DATA_REASONS), function (v) {
        return v ? kit.t('mod.reason' + v).replace(/^./, function (c) { return c.toUpperCase(); }) : kit.t('det.reasonAll');
    }, '', function (v) {
        state.reason = v;
        state.startIndex = 0;
        load();
    });
    const message = kit.h('div', { class: 'jfur-data-message' });
    // What a Relink or a Purge ended with, kept while the list is read again after it.
    const notice = kit.h('div', { class: 'jfur-data-message jfur-det-notice', role: 'status' });
    const list = kit.h('ul', { class: 'jfur-det-list' });
    const previous = kit.button(kit.t('mod.previous'), { className: 'jfur-det-previous', onClick: function () { page(-1); } });
    const next = kit.button(kit.t('mod.next'), { className: 'jfur-det-next', onClick: function () { page(1); } });
    const count = kit.h('span', { class: 'jfur-mod-count' });
    const pager = kit.h('div', { class: 'jfur-mod-pager jfur-det-pager' }, [previous, count, next]);
    const root = kit.h('div', { class: 'jfur-data jfur-det' }, [
        kit.h('p', { class: 'jfur-data-intro', text: kit.t('det.intro') }),
        reasons.node,
        notice,
        message,
        list,
        pager
    ]);
    kit.clear(view).append(root);
    kit.setHidden(pager, true);

    function changed() {
        view.dispatchEvent(new CustomEvent('jfur-data-changed', { bubbles: true }));
    }

    function page(step) {
        const start = state.startIndex + step * DATA_DETACHED_PAGE;
        if (start < 0 || start >= state.total) {
            return;
        }

        state.startIndex = start;
        load(step > 0 ? next : previous);
    }

    // focusAfter: the control to focus once the list is drawn; true, or one the list replaced: the list's first button,
    // else the reasons (a row gone takes its buttons with it, and the focus must not fall to the page's body).
    function load(focusAfter) {
        const generation = ++state.generation;
        const query = { startIndex: state.startIndex, limit: DATA_DETACHED_PAGE };
        if (state.reason) {
            query.reason = state.reason;
        }

        kit.api('GET', 'UserRatings/Admin/Detached', { query: query }).then(function (page) {
            if (generation !== state.generation) {
                return;
            }

            const items = (page && page.Items) || [];
            state.total = dataCount(page && page.TotalRecordCount);
            if (items.length === 0 && state.startIndex > 0 && state.total > 0) {
                state.startIndex = Math.max(0, Math.floor((state.total - 1) / DATA_DETACHED_PAGE) * DATA_DETACHED_PAGE);
                load(focusAfter);
                return;
            }

            render(items);
            if (focusAfter && (focusAfter === true || !kit.focus.to(focusAfter))) {
                kit.focus.to(list.querySelector('button:not([disabled])')) || kit.focus.to(reasons.buttons[0]);
            }
        }, function (e) {
            if (generation !== state.generation) {
                return;
            }

            state.empty = false;
            kit.clear(list);
            kit.setHidden(pager, true);
            kit.clear(message).append(kit.notice({ kind: 'error', text: kit.t('data.loadFailed', { reason: (e && e.message) || '' }), action: { label: kit.t('data.retry'), onClick: function () { load(); } } }));
        });
    }

    function itemName(e) {
        const name = String(e.Name || '');
        if (e.SeriesName && e.Season !== null && e.Season !== undefined && e.Episode !== null && e.Episode !== undefined) {
            return e.SeriesName + ' ' + kit.t('mod.episode', { season: e.Season, episode: e.Episode }) + ' · ' + name;
        }

        const year = e.Year ? '(' + e.Year + ')' : '';
        return year && name.indexOf(year) < 0 ? name + ' ' + year : name;
    }

    // An empty list: for an admin without every library the server lists none, so the text says why and how to get access.
    function emptyNotice() {
        return dataAccess.restricted
            ? kit.notice({ kind: 'info', text: kit.t('det.allLibraries') })
            : kit.notice({ kind: 'empty', text: kit.t(state.reason ? 'det.emptyReason' : 'det.empty') });
    }

    function render(items) {
        kit.clear(message);
        state.empty = items.length === 0;
        if (items.length === 0) {
            kit.clear(list);
            kit.setHidden(pager, true);
            message.append(emptyNotice());
            return;
        }

        list.append.apply(kit.clear(list), items.map(row));
        kit.setHidden(pager, state.total <= DATA_DETACHED_PAGE);
        count.textContent = kit.t('mod.count', { from: state.startIndex + 1, to: state.startIndex + items.length, total: state.total });
        previous.disabled = state.startIndex === 0;
        next.disabled = state.startIndex + items.length >= state.total;
    }

    function row(e) {
        const member = e.UserName || kit.t('det.unknownMember');
        const title = itemName(e);
        const reason = DATA_REASONS.indexOf(e.DetachReason) >= 0 ? kit.t('mod.reason' + e.DetachReason) : String(e.DetachReason || '');
        const stars = modStars(e.Stars);
        const candidates = (e.Candidates || []).map(function (c) {
            const target = itemName({ Name: c.Name, Year: c.Year, SeriesName: c.SeriesName });
            const button = kit.button(kit.t('det.relink'), { className: 'jfur-det-relink', onClick: function () { relink(e, c, button); } });
            button.setAttribute('aria-label', kit.t('det.relinkLabel', { name: member, item: target }));
            button.setAttribute('data-jfur-item', c.ItemId);
            button.disabled = c.MemberRatesIt === true;
            return kit.h('li', { class: 'jfur-det-candidate' }, [
                kit.h('span', { class: 'jfur-det-candidate-text' }, [
                    modIsolated('span', 'jfur-det-candidate-name', target),
                    kit.h('span', { class: 'jfur-data-snapshot-meta', text: (kit.t('det.strength.' + (['Exact', 'Strong', 'Weak', 'None'].indexOf(c.Strength) >= 0 ? c.Strength : 'None'))) + (c.MemberRatesIt ? ' · ' + kit.t('det.ratesIt') : '') })
                ]),
                button
            ]);
        });
        const purge = kit.button(kit.t('det.purge'), { variant: 'danger', className: 'jfur-det-purge', onClick: function () { purgeRow(e, purge); } });
        purge.setAttribute('aria-label', kit.t('det.purgeLabel', { name: member, item: title }));
        return kit.h('li', { class: 'jfur-det-row', 'data-jfur-rating': e.Id }, [
            modIsolated('p', 'jfur-det-title', title),
            kit.h('p', { class: 'jfur-det-meta' }, modSentence('det.by', { name: modIsolated('span', null, member) }).concat([
                document.createTextNode(' · ' + (stars ? kit.t('mod.stars', { stars: stars }) : kit.t('mod.noStars')) + ', ' + kit.t(e.HasReview ? 'det.review' : 'det.noReview'))
            ])),
            kit.h('p', { class: 'jfur-det-meta', text: kit.t('det.when', { when: kit.format.dateTime(e.DetachedUtc), reason: reason }) }),
            kit.h('p', { class: 'jfur-data-label', text: kit.t('det.candidates') }),
            candidates.length ? kit.h('ul', { class: 'jfur-det-candidates' }, candidates) : kit.h('p', { class: 'jfur-data-intro jfur-det-none', text: kit.t('det.noCandidates') }),
            kit.h('div', { class: 'jfur-data-actions' }, [purge])
        ]);
    }

    // After a change, the focus goes to the row in its place once the list is read again (or the filters).
    function focusNear(id) {
        return function () {
            return list.querySelector('[data-jfur-rating="' + String(id).replace(/["\\]/g, '') + '"] button:not([disabled])') || list.querySelector('button:not([disabled])') || reasons.buttons[0];
        };
    }

    function problem(e) {
        if (e && e.status === 404) {
            return kit.t('det.gone');
        }

        if (e && e.code === 'AlreadyRated') {
            return kit.t('det.alreadyRated');
        }

        if (e && e.status === 400) {
            return kit.t('det.notRelinkable', { reason: e.message || '' });
        }

        return dataProblemText(e);
    }

    function relink(e, c, button) {
        kit.clear(notice);
        const member = e.UserName || kit.t('det.unknownMember');
        dataAsk({
            title: kit.t('det.relinkTitle'),
            body: kit.h('p', null, modSentence('det.relinkQuestion', {
                name: modIsolated('span', null, member),
                from: modIsolated('span', null, itemName(e)),
                to: modIsolated('span', null, itemName({ Name: c.Name, Year: c.Year, SeriesName: c.SeriesName }))
            })),
            confirm: kit.t('det.relink'),
            returnFocus: function () { return button.isConnected ? button : focusNear(e.Id)(); }
        }).then(function (yes) {
            if (!yes) {
                return null;
            }

            return kit.api('POST', 'UserRatings/Admin/Detached/' + encodeURIComponent(e.Id) + '/Relink', { body: { ItemId: c.ItemId } }).then(function () {
                kit.toast(kit.t('det.relinked'));
                changed();
                load(focusNear(e.Id)());
            });
        }).then(null, function (err) {
            kit.clear(notice).append(kit.notice({ kind: 'error', text: problem(err) }));
            if (err && (err.status === 404 || err.code === 'AlreadyRated')) {
                load(true);
            }
        });
    }

    function purgeRow(e, button) {
        kit.clear(notice);
        const member = e.UserName || kit.t('det.unknownMember');
        dataAsk({
            title: kit.t('det.purgeTitle'),
            body: kit.h('p', null, modSentence('det.purgeQuestion', { name: modIsolated('span', null, member), item: modIsolated('span', null, itemName(e)) })),
            confirm: kit.t('det.purgeConfirm'),
            danger: true,
            returnFocus: function () { return button.isConnected ? button : focusNear(e.Id)(); }
        }).then(function (yes) {
            if (!yes) {
                return null;
            }

            return kit.api('DELETE', 'UserRatings/Admin/Detached/' + encodeURIComponent(e.Id)).then(function () {
                kit.toast(kit.t('det.purged'));
                changed();
                const after = list.querySelector('[data-jfur-rating="' + String(e.Id).replace(/["\\]/g, '') + '"]');
                const neighbour = after && (after.nextElementSibling || after.previousElementSibling);
                load((neighbour && neighbour.querySelector('button:not([disabled])')) || true);
            });
        }).then(null, function (err) {
            kit.clear(notice).append(kit.notice({ kind: 'error', text: problem(err) }));
            if (err && err.status === 404) {
                load(true);
            }
        });
    }

    // The Data tab's answer may come after the list's: an empty list drawn already is worded again.
    dataOnRestricted(function () {
        if (state.empty) {
            kit.clear(message).append(emptyNotice());
        }
    }, function () {
        return root.isConnected;
    });

    window.setTimeout(load, 0);

    return {
        refresh: function () {
            load();
        }
    };
}
