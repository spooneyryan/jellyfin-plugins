// Dynamic collections: the page's third tab (tab=collections), for users who manage collections (administrators, and users
// allowed to manage collections; GET /SmartSearch/Fields' AutoCollections says so, and the server checks every call).
//
// The tab: New dynamic collection, Refresh all, a filter (All | Needs review | Errors) and the list: each row the collection
// (a link to its page once made), what it follows, its status, its members and last change, whose watch state it reads,
// Mixed audience, and Refresh now, Edit, Turn on or off, History and Delete. While a row is Queued or Running the list is
// read again every 4 s, otherwise every 30 s while the browser tab is visible, and again when the browser tab or window
// comes back, so changes made elsewhere (another tab, the API, a scan) show up; a background read that finds nothing new
// leaves the list (and the focus) alone. A row that finishes says how it ended in a toast ("Horror 80s: +3 −1"). A row whose removals
// are held shows them with Apply removals, Keep these items and Wait; a row whose collection was replaced, deleted or
// never made offers Recreate (or Create), and one that lost its query Choose another query.
//
// Names, queries and users are users' text: always text nodes in <bdi>, or ssIsolate in a sentence.

const SS_AC_POLL_MS = 4000;
const SS_AC_IDLE_POLL_MS = 30000;
const SS_AC_WAKE_GAP_MS = 2000;
const SS_AC_CHECK_DELAY_MS = 400;
const SS_AC_REVIEW = Object.freeze(['Guarded', 'TetherMissing']);
const SS_AC_ERRORS = Object.freeze(['Error', 'QueryMissing', 'QueryInvalid', 'EvaluationUserMissing', 'CreatorMissing', 'NeedsNewerVersion', 'Orphaned']);
const SS_AC_BUSY = Object.freeze(['Queued', 'Running']);
const SS_AC_REASONS = Object.freeze(['PostScan', 'Events', 'Daily', 'Manual', 'Saved', 'Startup', 'ManualEdit', 'Moved', 'WatchState']);
const SS_AC_OUTCOMES = Object.freeze(['Created', 'Written', 'NoChange', 'Stopped', 'Failed']);
const SS_AC_GUARD_REASONS = Object.freeze(['Empty', 'ScanRunning', 'LocationUnreachable', 'CandidateDrop', 'StartupPass', 'NoBaseline']);

function ssCanManageCollections(page) {
    return !!(page && page.acAccess && page.acAccess.CanManage);
}

function ssAcIsAdmin(page) {
    return !!(page && page.acAccess && page.acAccess.IsAdmin);
}

function ssAcStatusOf(item) {
    return String(item && item.State && item.State.Status || 'NotCreated');
}

// The status chip: its text and its kind (ok, busy, review, error, off), from the state and Enabled.
function ssAcChip(item) {
    const status = ssAcStatusOf(item);
    if (SS_AC_BUSY.indexOf(status) >= 0) {
        return { kind: 'busy', text: item.State.Reason === 'WaitingForScan' ? SS_TEXT.acStatusWaitingForScan : SS_TEXT.acStatusUpdating };
    }

    if (!item.Enabled) {
        return { kind: 'off', text: SS_TEXT.acStatusDisabled };
    }

    if (status === 'Ok') {
        return { kind: 'ok', text: SS_TEXT.acStatusOk };
    }

    if (SS_AC_REVIEW.indexOf(status) >= 0) {
        return { kind: 'review', text: SS_TEXT.acStatusReview };
    }

    const key = 'acStatus' + status;
    return { kind: status === 'NotCreated' || status === 'Disabled' ? 'off' : 'error', text: Object.prototype.hasOwnProperty.call(SS_TEXT, key) ? SS_TEXT[key] : SS_TEXT.acStatusError };
}

function ssAcIsMine(item) {
    return kit.id(item && item.CreatedByUserId) === kit.id(kit.user.id());
}

// ------------------------------------------------------------------------------------------------ the tab

function ssBuildCollectionsTab(page) {
    const h = kit.h;
    page.acFilter = '';
    page.acFilterButtons = [['', SS_TEXT.acFilterAll], ['review', SS_TEXT.acFilterReview], ['errors', SS_TEXT.acFilterErrors]].map(function (filter) {
        return h('button', {
            type: 'button',
            class: 'jfss-segment jfss-ac-filter',
            'data-jfss-ac-filter': filter[0] || 'all',
            'aria-pressed': filter[0] === '' ? 'true' : 'false',
            text: filter[1],
            onclick: function () {
                page.acFilter = filter[0];
                page.acFilterButtons.forEach(function (b) {
                    b.setAttribute('aria-pressed', b.getAttribute('data-jfss-ac-filter') === (filter[0] || 'all') ? 'true' : 'false');
                });
                ssRenderCollections(page);
            }
        });
    });
    const filterId = kit.nextId('ac-filter');
    page.acNewButton = kit.button(SS_TEXT.acNew, { variant: 'primary', className: 'jfss-ac-new', onClick: function () {
        ssOpenCollectionEditor(page, { returnFocus: page.acNewButton });
    } });
    page.acRefreshAllButton = kit.button(SS_TEXT.acRefreshAll, { className: 'jfss-ac-refresh-all', onClick: function () {
        ssApi.acRefreshAll().then(function () {
            kit.toast(SS_TEXT.acRefreshAllDone);
            ssLoadCollections(page);
        }, function (error) {
            kit.toast(ssErrorMessage(error));
        });
    } });
    page.acCount = h('p', { class: 'jfss-count jfss-ac-count', role: 'status' });
    page.acNotices = h('div', { class: 'jfss-notices jfss-ac-notices' });
    page.acList = h('div', { class: 'jfss-ac-list', role: 'list', 'aria-label': SS_TEXT.acList });
    page.acItems = null;
    page.acGeneration = 0;
    page.acPoll = null;
    page.acJson = null;
    page.acReadAt = 0;
    ssWatchCollectionsWake(page);
    page.acSeen = {};
    page.acWaiting = {};
    page.acWaited = {};
    const off = page.acAccess && page.acAccess.Enabled === false;
    return h('div', { class: 'jfss-tabpanel jfss-collections-panel', role: 'tabpanel', id: kit.nextId('panel-collections') }, [
        off ? kit.notice({ kind: 'info', text: SS_TEXT.acOff }) : null,
        h('div', { class: 'jfss-ac-tools' }, [
            h('div', { class: 'jfss-actions' }, [page.acNewButton, page.acRefreshAllButton]),
            h('div', { class: kit.cls('field') + ' jfss-filter-field' }, [
                h('span', { class: 'jfss-label', id: filterId, text: SS_TEXT.acFilterLabel }),
                h('div', { class: 'jfss-segments', role: 'group', 'aria-labelledby': filterId }, page.acFilterButtons)
            ])
        ]),
        page.acCount,
        page.acNotices,
        page.acList
    ].filter(Boolean));
}

function ssStopCollectionsPoll(page) {
    if (page && page.acPoll) {
        clearTimeout(page.acPoll);
        page.acPoll = null;
    }
}

// Reads the list again when the browser tab becomes visible or the window gets the focus while the Dynamic collections tab
// shows (the two together, or right after another read, count once). The page has no teardown, so a listener of a page
// that is no longer current removes itself.
function ssWatchCollectionsWake(page) {
    const wake = function () {
        if (!page.context.isCurrent()) {
            document.removeEventListener('visibilitychange', wake);
            window.removeEventListener('focus', wake);
            return;
        }

        if (document.visibilityState === 'visible' && page.tab === 'collections' && page.context.isShown()
            && Date.now() - page.acReadAt >= SS_AC_WAKE_GAP_MS) {
            ssLoadCollections(page, { quiet: true });
        }
    };
    document.addEventListener('visibilitychange', wake);
    window.addEventListener('focus', wake);
}

// The next read: every 4 s while a row updates, else every 30 s; only while the tab shows and the browser tab is visible
// (a hidden one is read again when it comes back).
function ssScheduleCollections(page, busy) {
    ssStopCollectionsPoll(page);
    if (page.tab !== 'collections') {
        return;
    }

    page.acPoll = setTimeout(function () {
        page.acPoll = null;
        if (page.tab === 'collections' && page.context.isShown() && document.visibilityState === 'visible') {
            ssLoadCollections(page, { quiet: true });
        }
    }, busy ? SS_AC_POLL_MS : SS_AC_IDLE_POLL_MS);
}

// Whether any row is queued or updating.
function ssAnyBusy(items) {
    return items.some(function (item) {
        return SS_AC_BUSY.indexOf(ssAcStatusOf(item)) >= 0;
    });
}

// The list read again (each time the tab shows, after a change, and on the schedule above); a newer read wins. quiet: a
// background read, which leaves the list as it is when nothing changed and keeps it when the read fails.
function ssLoadCollections(page, options) {
    if (!page.collectionsPanel) {
        return Promise.resolve();
    }

    const quiet = !!(options && options.quiet);
    ssStopCollectionsPoll(page);
    const generation = ++page.acGeneration;
    page.acReadAt = Date.now();
    if (!page.acItems) {
        page.acCount.textContent = SS_TEXT.loading;
    }

    return ssApi.acList().then(function (items) {
        if (generation !== page.acGeneration || !page.context.isShown()) {
            return;
        }

        const list = Array.isArray(items) ? items : [];
        const json = JSON.stringify(list);
        const unchanged = quiet && page.acItems !== null && json === page.acJson;
        page.acJson = json;
        if (!unchanged) {
            page.acItems = list;
            ssAnnounceFinished(page);
            ssRenderCollections(page);
        }

        if (page.state.edit) {
            const wanted = page.state.edit;
            page.state.edit = null;
            kit.pages.setParams(SS_PAGE.key, ssPageParams(page), { replace: true });
            if (page.acItems.some(function (item) {
                return kit.id(item.Id) === wanted;
            })) {
                ssOpenCollectionEditor(page, { id: wanted });
            }
        }

        ssScheduleCollections(page, ssAnyBusy(page.acItems));
    }, function (error) {
        if (generation !== page.acGeneration || !page.context.isShown()) {
            return;
        }

        // A background read that failed keeps the list and tries again at the same pace.
        if (quiet && page.acItems) {
            ssScheduleCollections(page, ssAnyBusy(page.acItems));
            return;
        }

        page.acItems = null;
        page.acJson = null;
        page.acCount.textContent = '';
        kit.clear(page.acList);
        kit.clear(page.acNotices).append(kit.notice({
            kind: 'error',
            text: error && error.isFeatureDisabled ? error.message : kit.t('acLoadFailed', { message: ssErrorMessage(error) }),
            action: error && error.isFeatureDisabled ? null : { label: SS_TEXT.retry, onClick: function () {
                ssLoadCollections(page);
            } }
        }));
    });
}

// A row that was updating (as this page saw it, or asked for it) and isn't any more: a toast says how it ended.
function ssAnnounceFinished(page) {
    page.acItems.forEach(function (item) {
        const id = kit.id(item.Id);
        const status = ssAcStatusOf(item);
        const busy = SS_AC_BUSY.indexOf(status) >= 0;
        if (!busy && (SS_AC_BUSY.indexOf(page.acSeen[id]) >= 0 || page.acWaiting[id])) {
            delete page.acWaiting[id];
            const state = item.State || {};
            kit.toast(status === 'Ok'
                ? kit.t('acToastChange', { name: ssIsolate(item.Name), added: state.LastAdded || 0, removed: state.LastRemoved || 0 })
                : kit.t('acToastStatus', { name: ssIsolate(item.Name), status: ssAcChip(item).text }));
        }

        page.acSeen[id] = status;
    });
}

// Asks for a row's update and follows it: the list polls until it ends, and its toast comes then.
function ssAcFollow(page, id) {
    page.acWaiting[kit.id(id)] = true;
    ssLoadCollections(page);
}

function ssRenderCollections(page) {
    if (!page.acItems) {
        return;
    }

    const filter = page.acFilter;
    const items = page.acItems.filter(function (item) {
        const status = ssAcStatusOf(item);
        return !filter || (filter === 'review' ? SS_AC_REVIEW.indexOf(status) >= 0 : SS_AC_ERRORS.indexOf(status) >= 0);
    });
    kit.clear(page.acNotices);
    page.acCount.textContent = items.length === 1 ? SS_TEXT.acCountOne : kit.t('acCount', { count: items.length.toLocaleString() });
    kit.clear(page.acList);
    if (items.length === 0) {
        page.acNotices.append(kit.notice({ kind: 'empty', text: filter && page.acItems.length > 0 ? SS_TEXT.acEmptyFilter : SS_TEXT.acEmpty }));
        return;
    }

    items.forEach(function (item) {
        page.acList.append(ssCollectionRow(page, item));
    });
    kit.upgrade(page.acList);
}

function ssCollectionRow(page, item) {
    const h = kit.h;
    const id = kit.id(item.Id);
    const label = ssDisplayText(item.Name);
    const state = item.State || {};
    const status = ssAcStatusOf(item);
    const chip = ssAcChip(item);
    const title = item.CollectionId && ['Orphaned', 'NotCreated', 'TetherMissing'].indexOf(status) < 0
        ? h('a', { class: 'jfss-ac-open ' + kit.cls('link'), href: kit.itemHref(item.CollectionId) }, kit.bdi(item.Name))
        : h('span', { class: 'jfss-ac-open' }, kit.bdi(item.Name));
    const meta = [h('span', { class: 'jfss-ac-status jfss-ac-status-' + chip.kind, 'data-jfss-status': status, text: chip.text })];
    const source = item.Source || {};
    if (source.Mode === 'Snapshot') {
        meta.push(h('span', { class: 'jfss-ac-source', text: SS_TEXT.acSourceSnapshot }));
    } else if (source.QueryName) {
        meta.push(h('span', { class: 'jfss-ac-source' }, ssSentence('acSource', 'query', kit.bdi(source.QueryName))));
    } else if (status !== 'QueryMissing') {
        meta.push(h('span', { class: 'jfss-ac-source' }, ssSentence('acSourceHidden', 'owner', kit.bdi(item.CreatedByName || SS_TEXT.acDeletedUser))));
    }

    if (state.LastSuccessUtc) {
        meta.push(h('span', { class: 'jfss-ac-members', text: (state.LastMemberCount === 1 ? SS_TEXT.acMembersOne : kit.t('acMembers', { count: (state.LastMemberCount || 0).toLocaleString() }))
            + ' · ' + kit.t('acChange', { added: state.LastAdded || 0, removed: state.LastRemoved || 0 }) }));
        meta.push(h('span', { class: 'jfss-ac-updated', text: kit.t('acUpdated', { date: kit.format.date(state.LastSuccessUtc) }) }));
    } else {
        meta.push(h('span', { class: 'jfss-ac-updated', text: SS_TEXT.acNeverUpdated }));
    }

    if (item.EvaluationUserId) {
        meta.push(h('span', { class: 'jfss-ac-evaluation' }, ssSentence('acEvaluationUser', 'user', kit.bdi(item.EvaluationUserName || SS_TEXT.acDeletedUser))));
    }

    if (state.MixedAudience) {
        meta.push(h('span', { class: 'jfss-badge jfss-badge-errors jfss-ac-mixed', title: SS_TEXT.acMixedAudienceNote, text: SS_TEXT.acMixedAudience }));
    }

    const action = function (icon, key, cls, run) {
        const button = kit.iconButton(icon, kit.t(key, { name: label }), function () {
            run(button);
        });
        button.classList.add('jfss-ac-action', cls);
        return button;
    };
    const actions = [
        action('refresh', 'acRefreshName', 'jfss-ac-refresh', function () {
            ssApi.acRefresh(id).then(function () {
                kit.toast(kit.t('acQueued', { name: ssIsolate(item.Name) }));
                ssAcFollow(page, id);
            }, function (error) {
                kit.toast(ssErrorMessage(error));
            });
        }),
        action('edit', 'acEditName', 'jfss-ac-edit', function (button) {
            ssOpenCollectionEditor(page, { id: id, returnFocus: button });
        })
    ];
    if (ssAcIsAdmin(page) || ssAcIsMine(item)) {
        actions.push(action(item.Enabled ? 'pause_circle' : 'play_circle', item.Enabled ? 'acDisableName' : 'acEnableName', 'jfss-ac-toggle', function () {
            ssApi.acUpdate(id, { Definition: { Enabled: !item.Enabled }, IfUpdatedAt: item.UpdatedUtc }).then(function (dto) {
                kit.toast(kit.t(dto.Enabled ? 'acTurnedOn' : 'acTurnedOff', { name: ssIsolate(dto.Name) }));
                ssLoadCollections(page);
            }, function (error) {
                kit.toast(ssErrorMessage(error));
                ssLoadCollections(page);
            });
        }));
    }

    actions.push(action('history', 'acHistoryName', 'jfss-ac-history', function (button) {
        ssCollectionHistory(page, item, button);
    }));
    actions.push(action('delete', 'acDeleteName', 'jfss-ac-delete', function (button) {
        ssDeleteCollection(page, item, button);
    }));

    const row = h('div', { class: 'jfss-ac-row', role: 'listitem', 'data-jfss-ac': id });
    row.append(
        h('div', { class: 'jfss-saved-info jfss-ac-info' }, [
            h('div', { class: 'jfss-saved-title jfss-ac-title' }, title),
            h('div', { class: 'jfss-saved-meta jfss-ac-meta' }, meta),
            ssCollectionPanel(page, item)
        ].filter(Boolean)),
        h('div', { class: 'jfss-saved-actions jfss-ac-actions' }, actions));
    return row;
}

// What a row needs a manager for: held removals, a replaced, deleted or unmade collection, a lost query, an error.
function ssCollectionPanel(page, item) {
    const h = kit.h;
    const id = kit.id(item.Id);
    const state = item.State || {};
    const status = ssAcStatusOf(item);
    const parts = [];
    if (status === 'Guarded' && state.PendingGuard && page.acWaited[id] === String(state.PendingGuard.DetectedUtc)) {
        parts.push(h('div', { class: 'jfss-actions' }, [kit.button(SS_TEXT.acGuardReview, { className: 'jfss-ac-guard-review', onClick: function () {
            delete page.acWaited[id];
            ssRenderCollections(page);
            const again = page.acList.querySelector('[data-jfss-ac="' + id + '"] .jfss-ac-guard-keep');
            if (again) {
                again.focus();
            }
        } })]));
    } else if (status === 'Guarded' && state.PendingGuard) {
        parts.push.apply(parts, ssGuardPanel(page, item, state.PendingGuard));
    } else if (status === 'TetherMissing' || status === 'Orphaned' || status === 'NotCreated') {
        const text = status === 'TetherMissing' ? SS_TEXT.acTetherMessage : (status === 'Orphaned' ? SS_TEXT.acOrphanedMessage : SS_TEXT.acNotCreatedMessage);
        const recreate = kit.button(status === 'NotCreated' ? SS_TEXT.acCreate : SS_TEXT.acRecreate, { variant: 'primary', className: 'jfss-ac-recreate', onClick: function () {
            recreate.disabled = true;
            ssApi.acRecreate(id).then(function (dto) {
                const busy = SS_AC_BUSY.indexOf(ssAcStatusOf(dto)) >= 0;
                kit.toast(kit.t(busy ? 'acRecreateQueued' : 'acRecreated', { name: ssIsolate(dto.Name) }));
                if (busy) {
                    ssAcFollow(page, id);
                } else {
                    ssLoadCollections(page);
                }
            }, function (error) {
                recreate.disabled = false;
                if (error && error.code === 'NameTaken') {
                    ssOpenCollectionEditor(page, { id: id });
                }

                kit.toast(ssErrorMessage(error));
            });
        } });
        const stop = status === 'TetherMissing' ? kit.button(SS_TEXT.acStopManaging, { className: 'jfss-ac-stop', onClick: function (event) {
            ssDeleteCollection(page, item, event && event.currentTarget, true);
        } }) : null;
        parts.push(h('p', { class: 'jfss-ac-panel-text', text: text }), h('div', { class: 'jfss-actions' }, [recreate, stop].filter(Boolean)));
    } else if (status === 'CreatorMissing' && ssAcIsAdmin(page)) {
        parts.push.apply(parts, ssReassignPanel(page, item));
    } else if (status === 'QueryMissing' || status === 'QueryInvalid' || status === 'EvaluationUserMissing') {
        parts.push(h('div', { class: 'jfss-actions' }, [kit.button(SS_TEXT.acChooseQuery, { className: 'jfss-ac-choose', onClick: function () {
            ssOpenCollectionEditor(page, { id: id });
        } })]));
    }

    if (state.LastError && (status === 'Error' || SS_AC_ERRORS.indexOf(status) >= 0)) {
        parts.unshift(h('p', { class: 'jfss-ac-error' }, kit.bdi(kit.t('acLastError', { message: state.LastError }))));
    }

    return parts.length ? h('div', { class: 'jfss-ac-panel jfss-ac-panel-' + status.toLowerCase() }, parts) : null;
}

// A deleted creator's dynamic collection (administrators): the server's administrators and collection managers to pick
// from (only they can be given one), and Give to this user, on once someone is picked. Its saved query moves too when
// it follows one that is still there; one that keeps its own copy of the query moves alone.
function ssReassignPanel(page, item) {
    const h = kit.h;
    const id = kit.id(item.Id);
    const follows = !!(item.Source && item.Source.Mode === 'Reference' && item.Source.QueryName != null);
    const select = kit.select({ class: 'jfss-ac-reassign-select', 'aria-label': SS_TEXT.acReassignLabel }, [{ value: '', text: SS_TEXT.acReassignPick }]);
    const give = kit.button(SS_TEXT.acReassign, { variant: 'primary', className: 'jfss-ac-reassign', onClick: function () {
        if (!select.value) {
            return;
        }

        const userId = select.value;
        const chosen = Array.prototype.find.call(select.querySelectorAll('option'), function (option) {
            return option.value === userId;
        });
        const user = ssIsolate(chosen ? chosen.textContent : '');
        kit.confirm({
            title: SS_TEXT.acReassignTitle,
            message: kit.t(follows ? 'acReassignConfirm' : 'acReassignConfirmCopy', { name: ssIsolate(item.Name), user: user }),
            confirmLabel: SS_TEXT.acReassign,
            cancelLabel: SS_TEXT.cancel
        }).then(function (yes) {
            if (!yes) {
                return;
            }

            give.disabled = true;
            ssApi.acReassign(id, userId).then(function () {
                kit.toast(kit.t('acReassigned', { name: ssIsolate(item.Name), user: user }));
                ssLoadCollections(page);
            }, function (error) {
                give.disabled = false;
                kit.toast(ssErrorMessage(error));
            });
        });
    } });
    give.disabled = true;
    select.addEventListener('change', function () {
        give.disabled = !select.value;
    });
    const c = kit.client();
    if (c && typeof c.getUsers === 'function') {
        Promise.resolve(c.getUsers()).then(function (users) {
            (users || []).filter(function (user) {
                const policy = user && user.Policy;
                return !policy || policy.IsAdministrator || policy.EnableCollectionManagement;
            }).forEach(function (user) {
                select.append(h('option', { value: kit.id(user.Id), text: ssDisplayText(user.Name) }));
            });
            give.disabled = !select.value;
        }, function () {
            // nothing to pick from: the button stays off
        });
    }

    return [
        h('p', { class: 'jfss-ac-panel-text', text: follows ? SS_TEXT.acCreatorMissingMessage : SS_TEXT.acCreatorMissingMessageCopy }),
        h('div', { class: 'jfss-actions' }, [select, give])
    ];
}

// A text with a {count}: its ...One form for 1, else the count in the reader's number format.
function ssCountText(key, count, vars) {
    return count === 1 ? kit.t(key + 'One', vars) : kit.t(key, Object.assign({}, vars, { count: (count || 0).toLocaleString() }));
}

// One of the guard's reasons (GuardReasons.cs) in words; a code this page doesn't know shows as it is.
function ssGuardReason(reason) {
    return SS_AC_GUARD_REASONS.indexOf(reason) >= 0
        ? kit.h('p', { class: 'jfss-ac-guard-reason', text: SS_TEXT['acGuardReason' + reason] })
        : kit.h('p', { class: 'jfss-ac-guard-reason' }, kit.bdi(reason));
}

function ssGuardPanel(page, item, guard) {
    const h = kit.h;
    const id = kit.id(item.Id);
    const parts = [h('p', { class: 'jfss-ac-panel-text jfss-ac-guard-text', text: kit.t('acGuardMessage', { count: (guard.WouldRemoveCount || 0).toLocaleString() }) })];
    (guard.Reasons || []).forEach(function (reason) {
        parts.push(ssGuardReason(reason));
    });
    if (guard.HiddenCount > 0) {
        parts.push(h('p', { class: 'jfss-ac-guard-hidden', text: ssCountText('acGuardHidden', guard.HiddenCount) }));
    }

    // Dead links can't be pinned: Keep approves them, except when they are all there is and the collection would be left
    // empty (the server holds that again).
    if (guard.DeadLinks > 0) {
        const only = guard.DeadLinks >= guard.WouldRemoveCount && (guard.Reasons || []).indexOf('Empty') >= 0;
        parts.push(h('p', { class: 'jfss-ac-guard-dead', text: ssCountText(only ? 'acGuardDeadLinksOnly' : 'acGuardDeadLinks', guard.DeadLinks) }));
    }

    if (Array.isArray(guard.Locations) && guard.Locations.length) {
        parts.push(h('p', { class: 'jfss-ac-guard-locations' }, kit.bdi(kit.t('acGuardLocations', { list: guard.Locations.join(', ') }))));
    }

    if (guard.Approved) {
        parts.push(h('p', { class: 'jfss-ac-guard-approved', text: SS_TEXT.acGuardApproved }));
        return parts;
    }

    const apply = kit.button(SS_TEXT.acGuardApply, { variant: 'danger', className: 'jfss-ac-guard-apply', onClick: function () {
        kit.confirm({
            title: SS_TEXT.acGuardApply,
            message: ssCountText('acGuardApplyConfirm', guard.WouldRemoveCount, { name: ssIsolate(item.Name) }),
            confirmLabel: SS_TEXT.acGuardApply,
            cancelLabel: SS_TEXT.cancel
        }).then(function (yes) {
            return yes ? ssApi.acGuardApply(id, guard.DetectedUtc).then(function () {
                kit.toast(kit.t('acGuardApplied', { name: ssIsolate(item.Name) }));
                ssAcFollow(page, id);
            }) : null;
        }).catch(function (error) {
            kit.toast(ssErrorMessage(error));
            ssLoadCollections(page);
        });
    } });
    const keep = kit.button(SS_TEXT.acGuardKeep, { variant: 'primary', className: 'jfss-ac-guard-keep', onClick: function () {
        keep.disabled = true;
        ssApi.acGuardKeep(id, guard.DetectedUtc).then(function () {
            kit.toast(kit.t('acGuardKept', { name: ssIsolate(item.Name) }));
            ssAcFollow(page, id);
        }, function (error) {
            keep.disabled = false;
            kit.toast(ssErrorMessage(error));
            ssLoadCollections(page);
        });
    } });
    // Wait: nothing is sent; the panel folds away until the guard changes (or Review removals opens it again).
    const wait = kit.button(SS_TEXT.acGuardWait, { className: 'jfss-ac-guard-wait', title: SS_TEXT.acGuardWaitNote, onClick: function () {
        page.acWaited[id] = String(guard.DetectedUtc);
        kit.toast(SS_TEXT.acGuardWaitNote);
        ssRenderCollections(page);
        const review = page.acList.querySelector('[data-jfss-ac="' + id + '"] .jfss-ac-guard-review');
        if (review) {
            review.focus();
        }
    } });
    parts.push(h('div', { class: 'jfss-actions' }, [keep, apply, wait]));
    return parts;
}

// ------------------------------------------------------------------------------------------------ delete and history

// Delete, asking whether the collection stays (the default) or goes too; stopOnly: "Stop managing" a replaced collection
// (the collection found isn't ours, so it always stays).
function ssDeleteCollection(page, item, returnFocus, stopOnly) {
    const h = kit.h;
    const id = kit.id(item.Id);
    const dialog = kit.dialog({ title: stopOnly ? SS_TEXT.acStopTitle : SS_TEXT.acDeleteTitle, modal: true, scopedKeys: true, returnFocus: returnFocus });
    const name = 'jfss-ac-delete-' + id;
    const keep = h('input', { type: 'radio', name: name, value: 'keep', class: 'jfss-ac-delete-keep' });
    const drop = h('input', { type: 'radio', name: name, value: 'delete', class: 'jfss-ac-delete-too' });
    keep.checked = true;
    const confirm = kit.button(stopOnly ? SS_TEXT.acStopManaging : SS_TEXT.delete, { variant: 'danger', className: 'jfss-ac-delete-confirm', onClick: function () {
        confirm.disabled = true;
        ssApi.acDelete(id, !stopOnly && drop.checked).then(function () {
            dialog.close();
            kit.toast(kit.t('acDeleted', { name: ssIsolate(item.Name) }));
            ssLoadCollections(page);
        }, function (error) {
            confirm.disabled = false;
            kit.toast(ssErrorMessage(error));
        });
    } });
    dialog.body.append(
        h('p', { text: kit.t(stopOnly ? 'acStopMessage' : 'acDeleteMessage', { name: ssIsolate(item.Name) }) }),
        h('p', { text: SS_TEXT.acDeleteGoes }),
        stopOnly ? null : h('div', { class: 'jfss-ac-delete-choice', role: 'radiogroup', 'aria-label': SS_TEXT.acDeleteTitle }, [
            kit.checkLabel(keep, SS_TEXT.acDeleteKeep),
            item.CollectionId ? kit.checkLabel(drop, SS_TEXT.acDeleteToo) : null
        ].filter(Boolean)),
        kit.actions([kit.button(SS_TEXT.cancel, { onClick: dialog.close }), confirm]));
    confirm.focus();
}

function ssCollectionHistory(page, item, returnFocus) {
    const h = kit.h;
    const id = kit.id(item.Id);
    const dialog = kit.dialog({ title: SS_TEXT.acHistoryTitle, modal: true, scopedKeys: true, returnFocus: returnFocus });
    dialog.panel.classList.add('jfss-ac-history-dialog');
    const status = h('p', { class: 'jfss-count', role: 'status', text: SS_TEXT.loading });
    dialog.body.append(h('h4', { class: 'jfss-ac-history-name' }, kit.bdi(item.Name)), status);
    ssApi.acHistory(id).then(function (runs) {
        runs = Array.isArray(runs) ? runs : [];
        status.textContent = runs.length ? '' : SS_TEXT.acHistoryEmpty;
        const list = h('ol', { class: 'jfss-ac-history' }, runs.map(function (run) {
            const reasonKey = 'acReason' + run.Reason;
            const lines = [h('div', { class: 'jfss-ac-history-line', text: kit.t('acHistoryLine', {
                date: kit.format.date(run.Utc),
                reason: SS_AC_REASONS.indexOf(run.Reason) >= 0 ? SS_TEXT[reasonKey] : ssDisplayText(run.Reason),
                added: run.Added || 0,
                removed: run.Removed || 0,
                outcome: SS_AC_OUTCOMES.indexOf(run.Outcome) >= 0 ? SS_TEXT['acOutcome' + run.Outcome] : ssDisplayText(run.Outcome),
                ms: (run.DurationMs || 0).toLocaleString()
            }) })];
            if (run.Dead > 0) {
                lines.push(h('div', { class: 'jfss-ac-history-more', text: ssCountText('acHistoryDead', run.Dead) }));
            }

            if (run.Pinned > 0 || run.Excluded > 0 || run.Reverted > 0) {
                lines.push(h('div', { class: 'jfss-ac-history-more', text: kit.t('acHistoryEdits', { pinned: run.Pinned || 0, excluded: run.Excluded || 0, reverted: run.Reverted || 0 }) }));
            }

            return h('li', {}, lines);
        }));
        dialog.body.append(list);
        const last = runs.find(function (run) {
            return (run.RemovedIds && run.RemovedIds.length) || run.HiddenCount > 0;
        });
        if (last) {
            const ids = (last.RemovedIds || []).map(kit.id);
            const keep = ids.length ? kit.button(SS_TEXT.acHistoryKeep, { className: 'jfss-ac-history-keep', onClick: function () {
                keep.disabled = true;
                ssApi.acGet(id).then(function (dto) {
                    const pinned = ((dto.ManualEdits && dto.ManualEdits.Pinned) || []).map(function (p) {
                        return kit.id(p.ItemId);
                    });
                    const merged = ssUnique(pinned.concat(ids));
                    return ssApi.acUpdate(id, { Definition: { ManualEdits: { PinnedItemIds: merged } }, IfUpdatedAt: dto.UpdatedUtc });
                }).then(function () {
                    dialog.close();
                    kit.toast(kit.t('acHistoryKept', { name: ssIsolate(item.Name) }));
                    ssAcFollow(page, id);
                }, function (error) {
                    keep.disabled = false;
                    kit.toast(ssErrorMessage(error));
                });
            } }) : null;
            dialog.body.append(h('div', { class: 'jfss-ac-history-removed' }, [
                h('p', { text: ssCountText('acHistoryRemoved', ids.length + (last.HiddenCount || 0)) }),
                last.HiddenCount > 0 ? h('p', { class: 'jfss-ac-guard-hidden', text: ssCountText('acHistoryRemovedHidden', last.HiddenCount) }) : null,
                keep ? h('div', { class: 'jfss-actions' }, [keep]) : null
            ].filter(Boolean)));
        }

        dialog.body.append(kit.actions([kit.button(SS_TEXT.cancel, { className: 'jfss-ac-history-close', onClick: dialog.close })]));
    }, function (error) {
        status.textContent = ssErrorMessage(error);
    });
}

// ------------------------------------------------------------------------------------------------ create from a search

// "Create dynamic collection…" on the Search tab: the open saved query as it is saved (someone else's is copied on save);
// a search not saved yet, or changed since, is saved first through Save as new.
function ssCreateCollectionFromSearch(page) {
    const saved = page.saved;
    const dirty = !!saved && !page.locked && !!page.savedState && ssSearchKey(ssReadForm(page)) !== ssSearchKey(page.savedState);
    if (saved && !dirty) {
        ssOpenCollectionEditor(page, { queryId: kit.id(saved.Id), returnFocus: page.createCollectionButton });
        return;
    }

    ssSaveAsNew(page, function (dto) {
        ssOpenCollectionEditor(page, { queryId: kit.id(dto.Id), returnFocus: page.createCollectionButton });
    });
}
