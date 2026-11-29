// Dynamic collections: the editor (the tab is 65-collections.js).
//
// The editor (a kit dialog; the whole screen on a phone): the name, checked as it is typed (what is in the way, and free
// names to pick); the saved query (the user's own, and others' shared ones, which are copied on save); whose watch
// state, when the query reads watch state (an administrator picks any user); the look (order, lock, overview); manual
// changes (keep them, or always match the query; an existing one's pinned and excluded items, each removable); the
// safeguards; and the preview, with up to 20 posters a side. Save stays off until a preview of the settings as they are
// has succeeded, and sends that preview's hash. Only the creator or an administrator changes the name, the query, the
// evaluation user and whether it is on; other managers change the rest.
//
// Names, queries and users are users' text: always text nodes in <bdi>, or ssIsolate in a sentence.

// ------------------------------------------------------------------------------------------------ the editor

// opts: { id (an existing one) | queryId (a new one from that saved query), returnFocus }.
function ssOpenCollectionEditor(page, opts) {
    opts = opts || {};
    const reads = [ssApi.listQueries('All'), opts.id ? ssApi.acGet(opts.id) : null];
    Promise.all(reads).then(function (answers) {
        if (!page.context.isShown()) {
            return;
        }

        ssCollectionEditor(page, answers[0] || [], answers[1], opts);
    }, function (error) {
        kit.toast(ssErrorMessage(error));
    });
}

function ssCollectionEditor(page, queries, dto, opts) {
    const h = kit.h;
    const me = kit.id(kit.user.id());
    const isAdmin = ssAcIsAdmin(page);
    const editing = !!dto;
    const creatorFields = !editing || isAdmin || kit.id(dto.CreatedByUserId) === me;
    const usable = queries.filter(function (q) {
        return q.Supported !== false && q.Valid !== false;
    });
    const mine = usable.filter(function (q) {
        return q.IsOwner;
    });
    const others = usable.filter(function (q) {
        return !q.IsOwner && q.Shared;
    });
    if (!editing && usable.length === 0) {
        kit.confirm({ title: SS_TEXT.acNewTitle, message: SS_TEXT.acNoQueries, confirmLabel: SS_TEXT.acGoSearch, cancelLabel: SS_TEXT.cancel }).then(function (yes) {
            if (yes) {
                ssShowTab(page, 'search', true);
            }
        });
        return;
    }

    const dialog = kit.dialog({ title: editing ? SS_TEXT.acEditTitle : SS_TEXT.acNewTitle, modal: true, scopedKeys: true, returnFocus: opts.returnFocus });
    dialog.panel.classList.add('jfss-ac-editor');
    let previewed = null; // { key, hash }
    let previewGeneration = 0;
    let previewTimer = null;
    let checkTimer = null;
    let usesPerUser = editing ? !!dto.EvaluationUserId : false;

    // The name, checked as it is typed.
    const presetQuery = opts.queryId ? usable.find(function (q) {
        return kit.id(q.Id) === opts.queryId;
    }) : null;
    const name = kit.input({ class: 'jfss-ac-name', maxlength: '100', autocomplete: 'off', spellcheck: 'false', value: editing ? dto.Name : (presetQuery ? presetQuery.Name : '') });
    name.disabled = !creatorFields;
    const nameState = h('div', { class: 'jfss-ac-name-state', role: 'status' });
    const nameField = kit.field(SS_TEXT.acNameLabel, name);
    nameField.append(nameState, ssDialogFieldError('name'), h('p', { class: 'jfss-share-note', text: SS_TEXT.acNamePublic }));
    const checkName = function () {
        clearTimeout(checkTimer);
        const wanted = String(name.value || '').trim();
        kit.clear(nameState);
        if (!wanted || (editing && wanted === dto.Name)) {
            return;
        }

        nameState.textContent = SS_TEXT.acNameChecking;
        checkTimer = setTimeout(function () {
            ssApi.acCheckName(wanted, editing ? kit.id(dto.Id) : null).then(function (check) {
                if (String(name.value || '').trim() !== wanted) {
                    return;
                }

                ssShowNameCheck(nameState, check, function (suggestion) {
                    name.value = suggestion;
                    checkName();
                    schedulePreview();
                    name.focus();
                });
            }, function (error) {
                nameState.textContent = ssErrorMessage(error);
            });
        }, SS_AC_CHECK_DELAY_MS);
    };

    // The saved query.
    const source = kit.select({ class: 'jfss-ac-source-select' }, []);
    if (editing && (dto.Source || {}).Mode === 'Snapshot') {
        source.append(h('option', { value: 'snapshot', text: SS_TEXT.acSourceOwnCopy }));
    } else if (editing) {
        const current = dto.Source && dto.Source.SavedQueryId ? kit.id(dto.Source.SavedQueryId) : '';
        if (!usable.some(function (q) {
            return kit.id(q.Id) === current;
        })) {
            source.append(h('option', { value: 'current', text: SS_TEXT.acSourceCurrent }));
        }
    } else if (!presetQuery) {
        source.append(h('option', { value: '', text: SS_TEXT.acSourceNone }));
    }

    const group = function (labelText, list) {
        return list.length ? h('optgroup', { label: labelText }, list.map(function (q) {
            return h('option', { value: 'q:' + kit.id(q.Id), text: ssDisplayText(q.Name) + (q.IsOwner ? '' : ' (' + ssDisplayText(q.OwnerName) + ')') });
        })) : null;
    };
    kit.append(source, group(SS_TEXT.acSourceMine, mine), group(SS_TEXT.acSourceShared, others));
    if (editing && dto.Source && dto.Source.Mode !== 'Snapshot' && dto.Source.SavedQueryId) {
        source.value = 'q:' + kit.id(dto.Source.SavedQueryId);
        if (!source.value) {
            source.value = 'current';
        }
    } else if (presetQuery) {
        source.value = 'q:' + kit.id(presetQuery.Id);
    }

    const initialSource = source.value;
    source.disabled = !creatorFields;
    const sourceNote = h('p', { class: 'jfss-share-note jfss-ac-copy-note' });
    const openLink = h('a', { class: 'jfss-ac-open-query ' + kit.cls('link'), text: SS_TEXT.acOpenInSearch });
    const sourceField = kit.field(SS_TEXT.acSourceLabel, source);
    sourceField.append(sourceNote, openLink);
    const chosenQuery = function () {
        const value = source.value || '';
        return value.indexOf('q:') === 0 ? usable.find(function (q) {
            return kit.id(q.Id) === value.substring(2);
        }) || null : null;
    };

    // Whose watch state: only when the query reads it.
    const evaluation = kit.select({ class: 'jfss-ac-evaluation-select' }, [{ value: me, text: SS_TEXT.acEvaluationMe }]);
    if (editing && dto.EvaluationUserId && kit.id(dto.EvaluationUserId) !== me) {
        evaluation.append(h('option', { value: kit.id(dto.EvaluationUserId), text: ssDisplayText(dto.EvaluationUserName || SS_TEXT.acDeletedUser) }));
        evaluation.value = kit.id(dto.EvaluationUserId);
    }

    evaluation.disabled = !creatorFields || !isAdmin;
    const evaluationWarning = h('p', { class: 'jfss-share-note jfss-share-warning jfss-ac-evaluation-warning' });
    const evaluationField = kit.field(SS_TEXT.acEvaluationLabel, evaluation);
    evaluationField.append(evaluationWarning);
    const syncEvaluation = function () {
        kit.setHidden(evaluationField, !usesPerUser);
        const option = Array.prototype.find.call(evaluation.querySelectorAll('option'), function (o) {
            return o.value === evaluation.value;
        });
        evaluationWarning.textContent = kit.t('acEvaluationWarning', { user: ssIsolate(option && option.value !== me ? option.textContent : SS_TEXT.acEvaluationMe.toLowerCase()) });
    };
    if (isAdmin && creatorFields) {
        const c = kit.client();
        if (c && typeof c.getUsers === 'function') {
            Promise.resolve(c.getUsers()).then(function (users) {
                const kept = evaluation.value;
                (users || []).forEach(function (user) {
                    const uid = kit.id(user.Id);
                    if (uid !== me && !evaluation.querySelector('option[value="' + uid + '"]')) {
                        evaluation.append(h('option', { value: uid, text: ssDisplayText(user.Name) }));
                    }
                });
                evaluation.value = kept;
            }, function () {
                // only "Me" and the kept user then
            });
        }
    }

    // The query's facts: whether it reads watch state (POST /Validate of the saved query's definition).
    const readQuery = function () {
        const q = chosenQuery();
        sourceNote.textContent = q && !q.IsOwner ? SS_TEXT.acSourceCopyNote : '';
        kit.setHidden(openLink, !q);
        if (q) {
            openLink.setAttribute('href', kit.pages.href(SS_PAGE.key, { tab: 'search', query: kit.id(q.Id) }));
        }

        const definition = q ? ssApi.getQuery(kit.id(q.Id)).then(function (read) {
            return read && read.Query;
        }) : Promise.resolve(editing && dto.Source ? dto.Source.Query : null);
        return definition.then(function (query) {
            return query ? ssApi.validate(query) : null;
        }).then(function (result) {
            usesPerUser = result ? !!result.UsesPerUserFields : (editing && !!dto.EvaluationUserId);
            syncEvaluation();
        }, function () {
            syncEvaluation();
        });
    };

    // The look.
    const presentation = (dto && dto.Presentation) || {};
    const lock = h('input', { type: 'checkbox', class: 'jfss-ac-lock' });
    lock.checked = presentation.Lock !== false;
    const sort = kit.select({ class: 'jfss-ac-sort' }, [
        { value: 'QueryOrder', text: SS_TEXT.acSortQueryOrder },
        { value: 'PremiereDate', text: SS_TEXT.acSortPremiereDate },
        { value: 'SortName', text: SS_TEXT.acSortName }
    ]);
    sort.value = presentation.SortMode && presentation.SortMode !== 'Unknown' ? presentation.SortMode : 'PremiereDate';
    const sortNote = h('p', { class: 'jfss-share-note jfss-ac-sort-note' });
    const lockNote = h('p', { class: 'jfss-share-note jfss-ac-lock-note' });
    const syncLock = function () {
        sort.querySelectorAll('option').forEach(function (option) {
            option.disabled = !lock.checked && option.value !== 'PremiereDate';
        });
        if (!lock.checked) {
            sort.value = 'PremiereDate';
        }

        sortNote.textContent = lock.checked ? SS_TEXT.acSortSectionsNote : SS_TEXT.acSortUnlockedNote;
        lockNote.textContent = lock.checked ? SS_TEXT.acLockNote : SS_TEXT.acUnlockedNote;
    };
    const sortField = kit.field(SS_TEXT.acSortLabel, sort);
    sortField.append(sortNote);
    const overviewMode = kit.select({ class: 'jfss-ac-overview-mode' }, [
        { value: 'LeaveAsIs', text: SS_TEXT.acOverviewLeave },
        { value: 'Managed', text: SS_TEXT.acOverviewSet }
    ]);
    overviewMode.value = presentation.OverviewMode === 'Managed' ? 'Managed' : 'LeaveAsIs';
    const overview = kit.textarea({ class: 'jfss-ac-overview', rows: '3', maxlength: '2000', 'aria-label': SS_TEXT.acOverviewText });
    overview.value = presentation.Overview || '';
    const syncOverview = function () {
        kit.setHidden(overview, overviewMode.value !== 'Managed');
    };
    const overviewField = kit.field(SS_TEXT.acOverviewLabel, overviewMode);
    overviewField.append(overview);

    // Manual changes.
    const edits = (dto && dto.ManualEdits) || {};
    const editsMode = kit.select({ class: 'jfss-ac-edits-mode' }, [
        { value: 'Respect', text: SS_TEXT.acEditsRespect },
        { value: 'Overwrite', text: SS_TEXT.acEditsOverwrite }
    ]);
    editsMode.value = edits.Mode === 'Overwrite' ? 'Overwrite' : 'Respect';
    const pinned = (edits.Pinned || []).slice();
    const excluded = (edits.Excluded || []).slice();
    const itemList = function (titleText, list, cls) {
        const box = h('div', { class: 'jfss-ac-items ' + cls });
        const render = function () {
            kit.clear(box).append(h('span', { class: 'jfss-label', text: titleText }));
            if (!list.length) {
                box.append(h('p', { class: 'jfss-share-note', text: SS_TEXT.acNoneYet }));
                return;
            }

            box.append(h('ul', { class: 'jfss-ac-item-list' }, list.map(function (entry, index) {
                const text = entry.Name ? ssDisplayText(entry.Name) : SS_TEXT.acItemHidden;
                const remove = kit.iconButton('close', kit.t('acRemoveItem', { name: text }), function () {
                    list.splice(index, 1);
                    render();
                    schedulePreview();
                });
                remove.classList.add('jfss-ac-item-remove');
                return h('li', {}, [entry.Name ? kit.bdi(entry.Name) : h('span', { class: 'jfss-ac-item-hidden', text: text }), remove]);
            })));
        };
        render();
        return box;
    };
    const editsField = kit.field(SS_TEXT.acEditsLabel, editsMode);
    if (editing) {
        editsField.append(itemList(SS_TEXT.acPinned, pinned, 'jfss-ac-pinned'), itemList(SS_TEXT.acExcluded, excluded, 'jfss-ac-excluded'));
    }

    // Safety.
    const safety = (dto && dto.Safety) || {};
    const allowEmpty = h('input', { type: 'checkbox', class: 'jfss-ac-allow-empty' });
    allowEmpty.checked = !!safety.AllowEmpty;
    const threshold = kit.input({ type: 'number', class: 'jfss-ac-threshold', min: '1', max: '100', step: '1', value: safety.MaxRemovalPercent ? String(safety.MaxRemovalPercent) : '' });
    const thresholdField = kit.field(SS_TEXT.acThresholdLabel, threshold);

    // The preview.
    const previewState = h('div', { class: 'jfss-ac-preview-state', role: 'status' });
    const previewBody = h('div', { class: 'jfss-ac-preview-body' });
    const previewButton = kit.button(SS_TEXT.acPreviewRun, { className: 'jfss-ac-preview-run', onClick: function () {
        runPreview();
    } });

    const error = kit.errorLine('jfss-dialog-error');
    const save = kit.button(SS_TEXT.save, { variant: 'primary', className: 'jfss-ac-save', onClick: function () {
        submit();
    } });
    save.disabled = true;

    // The definition the form says: creator fields only for the creator or an administrator; the source only when it
    // changed (a new one always has one).
    const definition = function () {
        const def = {
            Presentation: { SortMode: sort.value, Lock: !!lock.checked, OverviewMode: overviewMode.value, Overview: overviewMode.value === 'Managed' ? String(overview.value || '') : null },
            ManualEdits: { Mode: editsMode.value },
            Safety: { AllowEmpty: !!allowEmpty.checked, MaxRemovalPercent: threshold.value ? Number(threshold.value) : null }
        };
        if (!def.Presentation.Overview) {
            delete def.Presentation.Overview;
        }

        if (editing) {
            def.ManualEdits.PinnedItemIds = pinned.map(function (e) {
                return kit.id(e.ItemId);
            });
            def.ManualEdits.ExcludedItemIds = excluded.map(function (e) {
                return kit.id(e.ItemId);
            });
        }

        if (creatorFields) {
            def.Name = String(name.value || '').trim();
            def.EvaluationUserId = usesPerUser ? evaluation.value : null;
            if (!editing) {
                def.Enabled = true;
            }
        }

        const q = chosenQuery();
        if (q && (!editing || source.value !== initialSource)) {
            def.Source = { Mode: 'Reference', SavedQueryId: kit.id(q.Id) };
        }

        return def;
    };
    const foreign = function () {
        const q = chosenQuery();
        return !!q && !q.IsOwner && (!editing || source.value !== initialSource);
    };
    const formKey = function () {
        return JSON.stringify(definition());
    };
    const syncSave = function () {
        save.disabled = !previewed || previewed.key !== formKey() || (!editing && !chosenQuery());
        if (save.disabled && !previewState.textContent) {
            previewState.textContent = SS_TEXT.acPreviewNeeded;
        }
    };
    const schedulePreview = function () {
        clearTimeout(previewTimer);
        syncSave();
        previewTimer = setTimeout(runPreview, 600);
    };
    const runPreview = function () {
        clearTimeout(previewTimer);
        if (!editing && !chosenQuery()) {
            previewState.textContent = SS_TEXT.acPreviewNeeded;
            return;
        }

        const key = formKey();
        const generation = ++previewGeneration;
        previewState.textContent = SS_TEXT.acPreviewRunning;
        const body = editing ? { DefinitionId: kit.id(dto.Id), Definition: definition() } : { Definition: definition() };
        ssApi.acPreview(body).then(function (preview) {
            if (generation !== previewGeneration) {
                return;
            }

            previewed = { key: key, hash: preview.PreviewHash };
            ssShowPreview(previewState, previewBody, preview, editing);
            syncSave();
        }, function (failure) {
            if (generation !== previewGeneration) {
                return;
            }

            previewed = null;
            kit.clear(previewBody);
            previewState.textContent = kit.t('acPreviewFailed', { message: ssErrorMessage(failure) });
            syncSave();
        });
    };

    const submit = function () {
        if (save.disabled) {
            return;
        }

        save.disabled = true;
        error.textContent = '';
        const body = { Definition: definition(), AcceptedPreviewHash: previewed.hash };
        if (foreign()) {
            body.DuplicateSourceQuery = true;
        }

        if (editing) {
            body.IfUpdatedAt = dto.UpdatedUtc;
        }

        const request = editing ? ssApi.acUpdate(kit.id(dto.Id), body) : ssApi.acCreate(body);
        request.then(function (result) {
            dialog.close();
            const busy = SS_AC_BUSY.indexOf(ssAcStatusOf(result)) >= 0;
            kit.toast(kit.t(editing ? 'acSaved' : (busy ? 'acCreating' : 'acCreated'), { name: ssIsolate(result.Name) }));
            if (page.tab !== 'collections') {
                ssShowTab(page, 'collections', true);
            }

            ssAcFollow(page, kit.id(result.Id));
        }, function (failure) {
            const code = failure && failure.code;
            if (code === 'NameTaken') {
                const problem = failure.problem || {};
                ssShowNameCheck(nameState, { Available: false, Suggestions: problem.suggestions || [] }, function (suggestion) {
                    name.value = suggestion;
                    checkName();
                    schedulePreview();
                });
                name.focus();
            } else if (code === 'PreviewStale') {
                error.textContent = SS_TEXT.acPreviewStale;
                previewed = null;
                runPreview();
            } else if (code === 'AutoCollectionChanged') {
                error.textContent = SS_TEXT.acChanged;
            } else {
                error.textContent = ssDialogErrorText(failure);
            }

            syncSave();
        });
    };

    [name, threshold, overview].forEach(function (input) {
        input.addEventListener('input', schedulePreview);
    });
    name.addEventListener('input', checkName);
    [sort, overviewMode, editsMode, allowEmpty, evaluation].forEach(function (input) {
        input.addEventListener('change', function () {
            syncOverview();
            syncEvaluation();
            schedulePreview();
        });
    });
    lock.addEventListener('change', function () {
        syncLock();
        schedulePreview();
    });
    source.addEventListener('change', function () {
        const q = chosenQuery();
        if (!editing && q && !String(name.value || '').trim()) {
            name.value = q.Name;
            checkName();
        }

        readQuery().then(schedulePreview);
    });

    const section = function (cls, children) {
        return h('div', { class: 'jfss-ac-section ' + cls }, children.filter(Boolean));
    };
    const form = h('form', { class: 'jfss-form jfss-ac-form', onsubmit: function (event) {
        event.preventDefault();
        submit();
    } }, [
        !creatorFields ? kit.notice({ kind: 'info', text: SS_TEXT.acCreatorOnly }) : null,
        section('jfss-ac-section-name', [nameField]),
        section('jfss-ac-section-source', [sourceField, evaluationField]),
        section('jfss-ac-section-look', [
            kit.checkLabel(lock, SS_TEXT.acLockLabel, 'jfss-ac-lock-label'),
            lockNote,
            sortField,
            overviewField
        ]),
        section('jfss-ac-section-edits', [editsField]),
        section('jfss-ac-section-safety', [
            kit.checkLabel(allowEmpty, SS_TEXT.acAllowEmpty, 'jfss-ac-allow-empty-label'),
            thresholdField
        ]),
        section('jfss-ac-section-preview', [h('div', { class: 'jfss-actions' }, [previewButton, previewState]), previewBody]),
        error,
        kit.actions([kit.button(SS_TEXT.cancel, { className: 'jfss-dialog-cancel', onClick: dialog.close }), save])
    ].filter(Boolean));
    dialog.body.append(form);
    kit.upgrade(form);
    dialog.onClose(function () {
        clearTimeout(previewTimer);
        clearTimeout(checkTimer);
        previewGeneration++;
    });
    syncLock();
    syncOverview();
    syncEvaluation();
    checkName();
    readQuery().then(function () {
        if (editing || chosenQuery()) {
            runPreview();
        } else {
            syncSave();
        }
    });
    if (!page.tv) {
        (creatorFields ? (editing ? name : source) : lock).focus();
    }
}

// The name check's answer: free, or what is in the way and free names to pick (onPick(name)).
function ssShowNameCheck(node, check, onPick) {
    const h = kit.h;
    kit.clear(node);
    if (check.Available) {
        node.append(h('span', { class: 'jfss-ac-name-free', text: SS_TEXT.acNameFree }));
    } else {
        node.append(h('span', { class: 'jfss-ac-name-taken', text: SS_TEXT.acNameTaken }));
        const suggestions = check.Suggestions || [];
        if (suggestions.length) {
            node.append(h('span', { class: 'jfss-ac-name-try', text: ' ' + SS_TEXT.acNameTry + ' ' }));
            suggestions.forEach(function (suggestion) {
                node.append(h('button', { type: 'button', class: 'jfss-suggestion jfss-ac-suggestion', onclick: function () {
                    onPick(suggestion);
                } }, kit.bdi(suggestion)));
            });
        }
    }

    (check.Warnings || []).forEach(function (warning) {
        node.append(h('p', { class: 'jfss-share-note jfss-share-warning jfss-ac-name-warning' }, kit.bdi(warning)));
    });
}

function ssShowPreview(state, body, preview, editing) {
    const h = kit.h;
    state.textContent = editing
        ? ssCountText('acPreviewChange', preview.Total || 0, { added: preview.WouldAdd || 0, removed: preview.WouldRemove || 0 })
        : ssCountText('acPreviewNew', preview.Total || 0);
    const parts = [];
    if (preview.HiddenFromCaller > 0) {
        parts.push(h('p', { class: 'jfss-share-note jfss-ac-preview-hidden', text: ssCountText('acPreviewHidden', preview.HiddenFromCaller) }));
    }

    if (preview.Guard && preview.Guard.WouldTrip) {
        parts.push(h('div', { class: 'jfss-ac-preview-guard' }, [h('p', { text: SS_TEXT.acPreviewGuard })].concat((preview.Guard.Reasons || []).map(function (reason) {
            return ssGuardReason(reason);
        }))));
    }

    (preview.Warnings || []).forEach(function (warning) {
        parts.push(h('p', { class: 'jfss-share-note jfss-share-warning jfss-ac-preview-warning' }, kit.bdi(warning)));
    });
    const posters = function (titleText, items, cls) {
        return items && items.length ? h('div', { class: 'jfss-ac-samples ' + cls }, [
            h('span', { class: 'jfss-label', text: titleText }),
            h('div', { class: 'jfss-ac-sample-row' }, items.map(function (item) {
                return kit.card(item);
            }))
        ]) : null;
    };
    parts.push(posters(SS_TEXT.acPreviewAdds, preview.AddSamples, 'jfss-ac-adds'), posters(SS_TEXT.acPreviewRemoves, preview.RemoveSamples, 'jfss-ac-removes'));
    kit.clear(body).append.apply(body, parts.filter(Boolean));
}
