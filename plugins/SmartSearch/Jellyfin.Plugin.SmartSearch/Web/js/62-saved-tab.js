// Saved queries: the Saved queries tab (its list and rows). What it offers is described in 60-saved.js.

// ------------------------------------------------------------------------------------------------ the Saved queries tab

function ssBuildSavedTab(page) {
    const h = kit.h;
    page.filterButtons = [['Mine', SS_TEXT.filterMine], ['Shared', SS_TEXT.filterShared], ['', SS_TEXT.filterAll]].map(function (filter) {
        return h('button', {
            type: 'button',
            class: 'jfss-segment jfss-filter',
            'data-jfss-filter': filter[0] || 'All',
            'aria-pressed': page.state.scope === filter[0] ? 'true' : 'false',
            text: filter[1],
            onclick: function () {
                if (page.state.scope === filter[0]) {
                    return;
                }

                page.state.scope = filter[0];
                page.filterButtons.forEach(function (b) {
                    b.setAttribute('aria-pressed', b.getAttribute('data-jfss-filter') === (filter[0] || 'All') ? 'true' : 'false');
                });
                kit.pages.setParams(SS_PAGE.key, ssPageParams(page));
                ssLoadSaved(page);
            }
        });
    });
    page.findInput = kit.searchBox({
        value: page.state.find,
        placeholder: SS_TEXT.findPlaceholder,
        maxLength: SS_TEXT_MAX,
        onSearch: function (text) {
            page.state.find = text;
            kit.pages.setParams(SS_PAGE.key, ssPageParams(page), { replace: true });
            ssRenderSaved(page);
        }
    });
    page.findInput.classList.add('jfss-find');
    const filterId = kit.nextId('filter');
    const findField = kit.field(SS_TEXT.findLabel, page.findInput);
    findField.classList.add('jfss-find-field');
    page.savedCount = h('p', { class: 'jfss-count jfss-saved-count', role: 'status' });
    page.savedNotices = h('div', { class: 'jfss-notices jfss-saved-notices' });
    page.savedList = h('div', { class: 'jfss-saved-list', role: 'list', 'aria-label': SS_TEXT.savedList });
    page.savedPanel = h('div', { class: 'jfss-tabpanel jfss-saved-panel', role: 'tabpanel', id: kit.nextId('panel-saved') }, [
        h('div', { class: 'jfss-saved-tools' }, [
            h('div', { class: kit.cls('field') + ' jfss-filter-field' }, [
                h('span', { class: 'jfss-label', id: filterId, text: SS_TEXT.filterLabel }),
                h('div', { class: 'jfss-segments', role: 'group', 'aria-labelledby': filterId }, page.filterButtons)
            ]),
            findField
        ]),
        page.savedCount,
        page.savedNotices,
        page.savedList
    ]);
    page.savedItems = null;
    page.savedGeneration = 0;
    return page.savedPanel;
}

// The list read again (each time the tab shows, and after a change); a newer read wins over an older one.
function ssLoadSaved(page) {
    const generation = ++page.savedGeneration;
    page.savedCount.textContent = SS_TEXT.loading;
    return ssApi.listQueries(page.state.scope || 'All').then(function (items) {
        if (generation !== page.savedGeneration || !page.context.isShown()) {
            return;
        }

        page.savedItems = items;
        ssRenderSaved(page);
    }, function (error) {
        if (generation !== page.savedGeneration || !page.context.isShown()) {
            return;
        }

        page.savedItems = null;
        page.savedCount.textContent = '';
        kit.clear(page.savedList);
        kit.clear(page.savedNotices).append(kit.notice({
            kind: 'error',
            text: error && error.isFeatureDisabled ? error.message : kit.t('savedLoadFailed', { message: ssErrorMessage(error) }),
            action: error && error.isFeatureDisabled ? null : { label: SS_TEXT.retry, onClick: function () {
                ssLoadSaved(page);
            } }
        }));
    });
}

// Folded for finding: no case, no accents.
function ssFold(text) {
    return String(text || '').normalize('NFD').replace(/[̀-ͯ]/g, '').toLowerCase();
}

function ssRenderSaved(page) {
    if (!page.savedItems) {
        return;
    }

    const find = ssFold(page.state.find).trim();
    const items = page.savedItems.filter(function (item) {
        return !find || ssFold(item.Name).indexOf(find) >= 0 || ssFold(item.Description).indexOf(find) >= 0;
    });
    kit.clear(page.savedNotices);
    page.savedCount.textContent = items.length === 1 ? SS_TEXT.savedCountOne : kit.t('savedCount', { count: items.length.toLocaleString() });
    kit.clear(page.savedList);
    if (items.length === 0) {
        if (find && page.savedItems.length > 0) {
            page.savedNotices.append(kit.notice({ kind: 'empty', text: SS_TEXT.savedNoMatch }));
        } else if (page.state.scope === 'Shared') {
            page.savedNotices.append(kit.notice({ kind: 'empty', text: SS_TEXT.savedEmptyShared }));
        } else {
            const form = page.titleInput ? ssReadForm(page) : null;
            const save = kit.button(SS_TEXT.saveCurrent, { className: 'jfss-save-current', onClick: function () {
                ssSaveAsNew(page);
            } });
            save.disabled = !form || page.locked || !ssHasRules(form);
            page.savedNotices.append(kit.notice({ kind: 'empty', text: SS_TEXT.savedEmpty }), kit.h('div', { class: 'jfss-actions' }, [save]));
        }

        return;
    }

    items.forEach(function (item) {
        page.savedList.append(ssSavedRow(page, item));
    });
    kit.upgrade(page.savedList);
}

function ssSavedRow(page, item) {
    const h = kit.h;
    const id = kit.id(item.Id);
    const label = ssDisplayText(item.Name);
    const open = kit.pages.link(SS_PAGE.key, { tab: 'search', query: id }, kit.bdi(item.Name));
    open.classList.add('jfss-saved-open');
    const meta = [];
    if (!item.IsOwner) {
        meta.push(h('span', { class: 'jfss-saved-owner' }, ssSentence('sharedBy', 'owner', kit.bdi(item.OwnerName))));
    } else if (item.Shared) {
        meta.push(h('span', { class: 'jfss-badge jfss-badge-shared', text: SS_TEXT.sharedBadge }));
    }

    const updated = item.UpdatedUtc ? kit.format.date(item.UpdatedUtc) : '';
    if (updated) {
        meta.push(h('span', { class: 'jfss-saved-updated', text: kit.t('updated', { date: updated }) }));
    }

    if (item.AutoCollectionCount > 0) {
        meta.push(h('span', { class: 'jfss-saved-used', text: item.AutoCollectionCount === 1 ? SS_TEXT.usedByOne : kit.t('usedBy', { count: item.AutoCollectionCount }) }));
    }

    if (item.Supported === false) {
        meta.push(h('span', { class: 'jfss-badge jfss-badge-newer', text: SS_TEXT.needsNewer }));
    } else if (item.Valid === false) {
        meta.push(h('span', { class: 'jfss-badge jfss-badge-errors', text: SS_TEXT.hasErrors }));
    }

    const row = h('div', { class: 'jfss-saved-row', role: 'listitem', 'data-jfss-query': id });
    const action = function (icon, key, cls, run) {
        const button = kit.iconButton(icon, kit.t(key, { name: label }), function () {
            run(button);
        });
        button.classList.add('jfss-saved-action', cls);
        return button;
    };
    const refresh = function () {
        ssLoadSaved(page);
    };
    const actions = [];
    if (item.IsOwner && item.Supported !== false) {
        actions.push(action('edit', 'renameName', 'jfss-rename', function (button) {
            ssApi.getQuery(id).then(function (dto) {
                ssOpenSaveDialog(page, {
                    mode: 'rename',
                    dto: dto,
                    returnFocus: button,
                    onSaved: function (changed) {
                        if (page.saved && kit.id(page.saved.Id) === id) {
                            ssSetSaved(page, changed, page.savedState);
                        }

                        refresh();
                    }
                });
            }, function (error) {
                kit.toast(ssErrorMessage(error));
            });
        }));
    }

    actions.push(action('content_copy', 'duplicateName', 'jfss-duplicate', function (button) {
        ssOpenDuplicateDialog(page, item, refresh, button);
    }));
    if (ssCanManageCollections(page) && item.Supported !== false && item.Valid !== false) {
        actions.push(action('video_library', 'acCreateFromQuery', 'jfss-create-collection', function (button) {
            ssOpenCollectionEditor(page, { queryId: id, returnFocus: button });
        }));
    }

    if (item.IsOwner && item.Supported !== false && (item.Shared || page.allowSharing)) {
        actions.push(action(item.Shared ? 'lock' : 'share', item.Shared ? 'unshareName' : 'shareName', 'jfss-share', function (button) {
            ssToggleShare(page, item, function (dto) {
                if (page.saved && kit.id(page.saved.Id) === id) {
                    ssSetSaved(page, dto, page.savedState);
                }

                refresh();
            }, button);
        }));
    }

    if (!page.tv) {
        actions.push(action('link', 'copyLinkName', 'jfss-copy-link', function (button) {
            ssCopyLink(item, button);
        }));
    }

    if (item.IsOwner) {
        actions.push(action('delete', 'deleteName', 'jfss-delete', function () {
            ssDeleteQuery(page, item, refresh);
        }));
    }

    row.append(
        h('div', { class: 'jfss-saved-info' }, [
            h('div', { class: 'jfss-saved-title' }, open),
            meta.length ? h('div', { class: 'jfss-saved-meta' }, meta) : null,
            item.Description ? h('div', { class: 'jfss-saved-description' }, kit.bdi(item.Description)) : null
        ]),
        h('div', { class: 'jfss-saved-actions' }, actions));
    return row;
}
