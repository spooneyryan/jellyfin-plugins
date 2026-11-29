// The Data tab itself (mountData; its strings in 30-data.js, its helpers in 31-data-helpers.js): integrity, Export and
// Import, Jellyfin Enhanced's import, checklist and export, the snapshots with Restore, and the unknown users' tools.

// ------------------------------------------------------------------------------------------------- the Data tab

function mountData(view) {
    kit.injectStyles();
    const n = kit.nextId('data');
    const state = { file: null, mode: 'Merge', mapUsersBy: 'Id', plan: null, planOf: null, job: null, generation: 0, snapshots: [], users: null, restricted: false, damaged: false, startedEmptyUtc: null,
        je: { copies: 'First', storeUnmatched: true, recreatePurged: false, userMap: {}, unknown: {}, users: null, usersError: null, plan: null, planOptions: null, settings: null, leaveOutRestricted: true } };
    const alive = function () {
        return view.isConnected;
    };

    // The integrity banner.
    const integrity = kit.h('div', { class: 'jfur-data-integrity' });
    const restricted = kit.h('div', { class: 'jfur-data-restricted' });

    // Export.
    const exportButton = kit.button(kit.t('data.export'), { className: 'jfur-data-export', onClick: function () { runExport(); } });
    const downloadButton = kit.button(kit.t('data.download'), { className: 'jfur-data-download', onClick: function () { downloadAgain(); } });
    const exportStatus = kit.h('p', { class: 'jfur-data-status jfur-data-export-status', role: 'status' });
    const exportMessage = kit.h('div', { class: 'jfur-data-message' });
    kit.setHidden(downloadButton, true);

    // Import.
    // jellyfin-web's TV layout skips a file field for the D-pad unless it has its class "focusable".
    const fileInput = kit.makeFocusable(kit.h('input', { id: n + '-file', type: 'file', accept: '.json,application/json', class: 'jfur-data-file' }));
    fileInput.addEventListener('change', function () {
        const files = fileInput.files;
        state.file = files && files.length ? files[0] : null;
        kit.clear(report);
        kit.clear(importMessage);
        resetPlan();
    });
    const modes = dataChoices(n + '-mode', 'data.mode', ['Merge', 'Replace'], function (v) { return kit.t('data.mode.' + v); }, 'Merge', function (v) {
        state.mode = v;
        resetPlan();
    });
    const matches = dataChoices(n + '-match', 'data.match', ['Id', 'Name'], function (v) { return kit.t('data.match.' + v); }, 'Id', function (v) {
        state.mapUsersBy = v;
        resetPlan();
    });
    const dryRunButton = kit.button(kit.t('data.dryRun'), { className: 'jfur-data-dryrun', onClick: function () { runImport(true); } });
    const importButton = kit.button(kit.t('data.import'), { variant: 'primary', className: 'jfur-data-import', onClick: function () { askImport(); } });
    const stopButton = kit.button(kit.t('data.stop'), { className: 'jfur-data-stop', onClick: function () { stop(); } });
    const importHint = kit.h('p', { class: 'jfur-data-hint' });
    const progress = kit.h('p', { class: 'jfur-data-progress', role: 'status' });
    const importMessage = kit.h('div', { class: 'jfur-data-message' });
    const report = kit.h('div', { class: 'jfur-data-report', 'aria-live': 'polite' });
    kit.setHidden(stopButton, true);

    // Jellyfin Enhanced.
    const jeCopies = dataChoices(n + '-je-copies', 'je.copies', ['First', 'All'], function (v) { return kit.t('je.copies.' + v); }, 'First', function (v) {
        state.je.copies = v;
        jeResetPlan();
    });
    const jeUnmatched = dataChoices(n + '-je-unmatched', 'je.unmatched', ['Keep', 'Skip'], function (v) { return kit.t('je.unmatched.' + v); }, 'Keep', function (v) {
        state.je.storeUnmatched = v === 'Keep';
        jeResetPlan();
    });
    const jePurged = dataChoices(n + '-je-purged', 'je.purged', ['Skip', 'Make'], function (v) { return kit.t('je.purged.' + v); }, 'Skip', function (v) {
        state.je.recreatePurged = v === 'Make';
        jeResetPlan();
    });
    const jeUserMap = kit.h('div', { class: 'jfur-data-je-usermap' });
    const jeDryRunButton = kit.button(kit.t('data.dryRun'), { className: 'jfur-data-je-dryrun', onClick: function () { runJe(true); } });
    const jeImportButton = kit.button(kit.t('data.import'), { variant: 'primary', className: 'jfur-data-je-import', onClick: function () { askJe(); } });
    const jeStopButton = kit.button(kit.t('data.stop'), { className: 'jfur-data-je-stop', onClick: function () { stop(); } });
    const jeHint = kit.h('p', { class: 'jfur-data-hint jfur-data-je-hint' });
    const jeProgress = kit.h('p', { class: 'jfur-data-progress jfur-data-je-progress', role: 'status' });
    const jeMessage = kit.h('div', { class: 'jfur-data-message jfur-data-je-message' });
    const jeReport = kit.h('div', { class: 'jfur-data-report jfur-data-je-report', 'aria-live': 'polite' });
    const jeChecklist = kit.h('div', { class: 'jfur-data-je-checklist' });
    const jeHidingIntro = kit.h('p', { class: 'jfur-data-intro jfur-data-je-hiding-intro' });
    const jeHidingButton = kit.button(kit.t('je.hiding'), { className: 'jfur-data-je-hiding', onClick: function () { sameHiding(); } });
    const jeHidingRow = kit.h('div', { class: 'jfur-data-je-hiding-row' }, [jeHidingIntro, kit.h('div', { class: 'jfur-data-actions' }, [jeHidingButton])]);
    const jeHidingMessage = kit.h('div', { class: 'jfur-data-message jfur-data-je-hiding-message' });
    // The way back, the ratings as JE's own reviews.json.
    // JE 12.14 serves every review by TMDb id to any signed-in user, so by default the export leaves
    // out the ratings of titles not every member can open (the server's leaveOutRestricted, RestrictedLibrary).
    const jeRestricted = dataChoices(n + '-je-restricted', 'je.restricted', ['Leave', 'Include'], function (v) { return kit.t('je.restricted.' + v); }, 'Leave', function (v) {
        state.je.leaveOutRestricted = v === 'Leave';
    });
    const jeExportButton = kit.button(kit.t('je.export'), { className: 'jfur-data-je-export', onClick: function () { exportJe(); } });
    const jeExportStatus = kit.h('div', { class: 'jfur-data-report jfur-data-je-export-status', 'aria-live': 'polite' });
    const jeExportMessage = kit.h('div', { class: 'jfur-data-message jfur-data-je-export-message' });
    kit.setHidden(jeStopButton, true);
    kit.setHidden(jeHidingRow, true);

    // Snapshots.
    const snapshotsHeading = kit.h('h3', { tabindex: '-1', text: kit.t('data.snapshotsTitle') });
    const snapshotList = kit.h('ul', { class: 'jfur-data-snapshots' });
    const snapshotMessage = kit.h('div', { class: 'jfur-data-message' });
    const restoreReport = kit.h('div', { class: 'jfur-data-report', 'aria-live': 'polite' });

    // Unknown users.
    const usersHeading = kit.h('h3', { tabindex: '-1', text: kit.t('data.usersSectionTitle') });
    const usersIntro = kit.h('p', { class: 'jfur-data-intro' });
    const usersList = kit.h('ul', { class: 'jfur-data-users' });
    const remapButton = kit.button(kit.t('data.remap'), { className: 'jfur-data-remap', onClick: function () { remap(); } });
    const policyAllButton = kit.button(kit.t('data.policyAll'), { className: 'jfur-data-policy-all', onClick: function () { applyPolicy(null, policyAllButton); } });
    const usersActions = kit.h('div', { class: 'jfur-data-actions' }, [remapButton, policyAllButton]);
    const usersMessage = kit.h('div', { class: 'jfur-data-message' });
    const usersReport = kit.h('div', { class: 'jfur-data-report', 'aria-live': 'polite' });

    const fileLabel = kit.h('label', { for: fileInput.id, class: 'jfur-data-label', text: kit.t('data.file') });
    const sections = kit.h('div', { class: 'jfur-data-sections' }, [
        kit.h('section', { class: 'jfur-data-section jfur-data-export-section' }, [
            kit.h('h3', { text: kit.t('data.exportTitle') }),
            kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.exportIntro') }),
            kit.h('div', { class: 'jfur-data-actions' }, [exportButton, downloadButton]),
            exportStatus,
            exportMessage
        ]),
        kit.h('section', { class: 'jfur-data-section jfur-data-import-section' }, [
            kit.h('h3', { text: kit.t('data.importTitle') }),
            kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.importIntro') }),
            kit.h('div', { class: 'jfur-data-row' }, [fileLabel, fileInput]),
            modes.node,
            matches.node,
            kit.h('div', { class: 'jfur-data-actions' }, [dryRunButton, importButton, stopButton]),
            importHint,
            progress,
            importMessage,
            report
        ]),
        kit.h('section', { class: 'jfur-data-section jfur-data-je-section' }, [
            kit.h('h3', { text: kit.t('je.title') }),
            kit.h('p', { class: 'jfur-data-intro', text: kit.t('je.intro') }),
            jeCopies.node,
            jeUnmatched.node,
            jePurged.node,
            jeUserMap,
            kit.h('div', { class: 'jfur-data-actions' }, [jeDryRunButton, jeImportButton, jeStopButton]),
            jeHint,
            jeProgress,
            jeMessage,
            jeReport,
            kit.h('h4', { class: 'jfur-data-je-switch-title', text: kit.t('je.switchTitle') }),
            kit.h('p', { class: 'jfur-data-intro', text: kit.t('je.switchIntro') }),
            jeChecklist,
            jeHidingRow,
            jeHidingMessage,
            kit.h('h4', { class: 'jfur-data-je-back-title', text: kit.t('je.backTitle') }),
            kit.h('p', { class: 'jfur-data-intro', text: kit.t('je.backIntro') }),
            kit.h('p', { class: 'jfur-data-intro jfur-data-je-back-privacy', text: kit.t('je.backPrivacy') }),
            jeRestricted.node,
            kit.h('div', { class: 'jfur-data-actions' }, [jeExportButton]),
            jeExportStatus,
            jeExportMessage
        ]),
        kit.h('section', { class: 'jfur-data-section jfur-data-snapshots-section' }, [
            snapshotsHeading,
            kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.snapshotsIntro') }),
            snapshotMessage,
            snapshotList,
            restoreReport
        ])
    ]);
    const usersSection = kit.h('section', { class: 'jfur-data-section jfur-data-users-section' }, [
        usersHeading,
        usersIntro,
        usersMessage,
        usersList,
        usersActions,
        usersReport
    ]);
    const root = kit.h('div', { class: 'jfur-data' }, [integrity, restricted, sections, usersSection]);
    kit.clear(view).append(root);
    [integrity, restricted, usersActions].forEach(function (node) {
        kit.setHidden(node, true);
    });
    resetPlan();
    jeResetPlan();

    // Tells the page the data changed (its Diagnostics and banners are read again).
    function changed() {
        view.dispatchEvent(new CustomEvent('jfur-data-changed', { bubbles: true }));
    }

    function retryNotice(text, again) {
        return kit.notice({ kind: 'error', text: text, action: again ? { label: kit.t('data.retry'), onClick: again } : null });
    }

    // ---- reading

    function load() {
        const generation = ++state.generation;
        kit.clear(snapshotMessage).append(kit.notice({ kind: 'empty', text: kit.t('data.loading') }));
        kit.api('GET', 'UserRatings/Admin/Snapshots').then(function (answer) {
            if (generation !== state.generation) {
                return;
            }

            setRestricted(false);
            renderIntegrity((answer && answer.Integrity) || {});
            renderSnapshots((answer && answer.Snapshots) || []);
        }, function (e) {
            if (generation !== state.generation) {
                return;
            }

            if (e && e.code === 'AllLibrariesNeeded') {
                setRestricted(true);
                return;
            }

            kit.clear(snapshotMessage).append(retryNotice(kit.t('data.loadFailed', { reason: (e && e.message) || '' }), load));
        });
        loadUsers();
        if (!state.job) {
            kit.api('GET', 'UserRatings/Admin/Jobs').then(function (jobs) {
                const running = (jobs || []).find(dataRunning);
                if (running && !state.job && generation === state.generation) {
                    follow(running).then(function (finished) {
                        if (finished) {
                            showFinished(finished);
                        }
                    }, function (e) {
                        kit.clear(importMessage).append(retryNotice(dataProblemText(e), null));
                    });
                }
            }, function () {
                // The jobs are read again with the tab.
            });
        }
    }

    function setRestricted(on) {
        state.restricted = on;
        dataSetRestricted(on);
        kit.setHidden(sections, on);
        kit.setHidden(restricted, !on);
        // The unknown users' tools too: Remap and the policy change every library's ratings.
        kit.setHidden(usersSection, on);
        kit.clear(restricted);
        if (on) {
            restricted.append(kit.notice({ kind: 'info', text: kit.t('data.allLibraries') }));
        }

        if (on) {
            kit.setHidden(integrity, true);
        }
    }

    function renderIntegrity(info) {
        const notes = [];
        if (info.Damaged === true) {
            notes.push(kit.notice({ kind: 'error', text: kit.t('data.damaged', { message: info.Message || '' }).trim() }));
            // Start empty: when no snapshot repairs it, or the admin would rather not go back to one.
            const startEmptyButton = kit.button(kit.t('data.startEmpty'), { className: 'jfur-data-start-empty', onClick: function () { startEmpty(); } });
            notes.push(kit.h('div', { class: 'jfur-data-start-empty-row' }, [kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.startEmptyIntro') }), startEmptyButton]));
        } else if (info.ReadOnly === true) {
            notes.push(kit.notice({ kind: 'error', text: kit.t('data.readOnly', { message: info.Message || '' }).trim() }));
        }

        const recovery = info.LastRecovery;
        if (recovery && recovery.RestoredFrom) {
            notes.push(kit.notice({ kind: 'info', text: kit.t('data.recovered', { snapshot: recovery.RestoredFrom, when: kit.format.dateTime(recovery.Utc), reason: recovery.Reason || '', lost: recovery.LostSpan || '' }) }));
        } else if (recovery && recovery.StartedEmpty === true) {
            // Start empty restores nothing: its time and why (RestoredFrom is null then).
            notes.push(kit.notice({ kind: 'info', text: kit.t('data.recoveredEmpty', { when: kit.format.dateTime(recovery.Utc), reason: recovery.Reason || '' }) }));
        }

        // A snapshot from before that start empty can't keep the deletions made between the two.
        state.startedEmptyUtc = recovery && recovery.StartedEmpty === true && recovery.Utc ? recovery.Utc : null;

        const quarantines = info.Quarantines || [];
        if (quarantines.length > 0) {
            notes.push(kit.notice({ kind: 'info', text: kit.t('data.quarantines', { names: quarantines.map(function (q) { return q.Name; }).join(', ') }) }));
        }

        state.damaged = info.Damaged === true;
        const hadFocus = integrity.contains(document.activeElement);
        integrity.append.apply(kit.clear(integrity), notes);
        kit.setHidden(integrity, notes.length === 0);
        if (hadFocus && !integrity.contains(document.activeElement)) {
            // Start empty's button went with the damage: the focus goes to the snapshots, never to the page's body.
            snapshotsHeading.focus();
        }
    }

    function startEmpty() {
        kit.clear(restoreReport);
        dataAsk({
            title: kit.t('data.startEmptyTitle'),
            body: kit.h('p', { text: kit.t('data.startEmptyQuestion') }),
            confirm: kit.t('data.startEmptyConfirm'),
            danger: true,
            returnFocus: function () { return integrity.querySelector('.jfur-data-start-empty') || snapshotsHeading; }
        }).then(function (yes) {
            if (!yes) {
                return null;
            }

            kit.clear(restoreReport).append(kit.notice({ kind: 'empty', text: kit.t('data.startingEmpty') }));
            return kit.api('POST', 'UserRatings/Admin/Data/StartEmpty', { timeout: 120000 }).then(function (r) {
                const parts = [kit.h('p', { class: 'jfur-data-summary', text: kit.t('data.startedEmpty') })];
                if (r && r.QuarantineFolder) {
                    parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.startedEmptyKept', { folder: r.QuarantineFolder }) }));
                }

                restoreReport.append.apply(kit.clear(restoreReport), parts);
                kit.toast(kit.t('data.startedEmpty'));
                load();
                changed();
            }, function (e) {
                kit.clear(restoreReport).append(retryNotice(dataProblemText(e), startEmpty));
            });
        });
    }

    function renderSnapshots(list) {
        // After a restore the list is read again: the focus stays on that snapshot's Restore….
        const keep = dataKeepFocus(snapshotList, 'data-jfur-name', function () {
            return [snapshotList.querySelector('.jfur-data-restore'), snapshotsHeading];
        });
        state.snapshots = list;
        kit.clear(snapshotMessage);
        if (list.length === 0) {
            kit.clear(snapshotList);
            snapshotMessage.append(kit.notice({ kind: 'empty', text: kit.t('data.snapshotsEmpty') }));
            keep();
            return;
        }

        snapshotList.append.apply(kit.clear(snapshotList), list.map(function (s) {
            const operation = DATA_OPERATIONS.indexOf(s.Operation) >= 0 ? s.Operation : 'other';
            const kind = s.Kind === 'PreOp' ? kit.t('data.before', { operation: kit.t('data.op.' + operation) }) : kit.t('data.daily');
            const button = kit.button(kit.t('data.restore'), { className: 'jfur-data-restore', onClick: function () { restore(s, button); } });
            button.setAttribute('aria-label', kit.t('data.restoreLabel', { name: s.Name }));
            button.setAttribute('data-jfur-name', s.Name);
            return kit.h('li', { class: 'jfur-data-snapshot' }, [
                kit.h('div', { class: 'jfur-data-snapshot-text' }, [
                    modIsolated('span', 'jfur-data-snapshot-name', s.Name),
                    kit.h('span', { class: 'jfur-data-snapshot-meta', text: [kind, kit.format.dateTime(s.Utc), dataSize(s.Size), s.Kept ? kit.t('data.kept') : ''].filter(Boolean).join(' · ') })
                ]),
                button
            ]);
        }));
        keep();
    }

    function loadUsers() {
        kit.api('GET', 'UserRatings/Admin/Diagnostics').then(function (d) {
            renderUsers((d && d.Users) || {});
            renderJeChecklist((d && d.JellyfinEnhanced) || null);
        }, function (e) {
            kit.clear(usersMessage).append(retryNotice(kit.t('data.loadFailed', { reason: (e && e.message) || '' }), loadUsers));
        });
    }

    function renderUsers(users) {
        // After Remap or the policy the users are read again: the focus stays on that user's button, else the next.
        const keep = dataKeepFocus(usersSection, 'data-jfur-user', function () {
            return [usersList.querySelector('.jfur-data-policy')].concat(kit.isHidden(usersActions) ? [] : [remapButton]).concat([usersHeading]);
        });
        state.users = users;
        if (users.FailedEntry) {
            // Diagnostics couldn't describe the users (the kit's { FailedEntry, Error } entry): it says so, never "no
            // unknown users".
            usersIntro.textContent = '';
            kit.clear(usersList);
            kit.setHidden(usersActions, true);
            kit.clear(usersMessage).append(retryNotice(kit.t('data.loadFailed', { reason: String(users.Error || '') }), loadUsers));
            keep();
            return;
        }

        const policy = users.DeletedUserPolicy || 'KeepAsOrphan';
        usersIntro.textContent = kit.t('data.usersIntro', { policy: kit.t('data.policy.' + (['Delete', 'Anonymize', 'KeepAsOrphan'].indexOf(policy) >= 0 ? policy : 'KeepAsOrphan')) });
        kit.clear(usersMessage);
        const orphans = users.OrphanUsers || [];
        kit.setHidden(usersActions, orphans.length === 0);
        if (orphans.length === 0) {
            kit.clear(usersList);
            usersMessage.append(kit.notice({ kind: 'empty', text: kit.t('data.usersNone') }));
            keep();
            return;
        }

        usersList.append.apply(kit.clear(usersList), orphans.map(function (u) {
            const name = u.LastKnownName || kit.t('data.unknownName', { id: u.UserId });
            const button = kit.button(kit.t('data.policy'), { className: 'jfur-data-policy', onClick: function () { applyPolicy([u.UserId], button); } });
            button.setAttribute('data-jfur-user', u.UserId);
            return kit.h('li', { class: 'jfur-data-user' }, [
                kit.h('span', { class: 'jfur-data-user-text' }, modSentence('data.userRow', { name: modIsolated('span', null, name), count: document.createTextNode(String(dataCount(u.Records))) })
                    .concat(u.PolicyPending ? [document.createTextNode(' (' + kit.t('data.policyPending') + ')')] : [])),
                button
            ]);
        }));
        keep();
    }

    // ---- jobs

    // Follows a job until it finishes (null when the tab left the page): its phase as it goes, Stop while it can stop.
    function follow(job) {
        state.job = job;
        showProgress(job);
        return dataWaitForJob(job.Id, showProgress, alive).then(function (finished) {
            state.job = null;
            showProgress(null);
            return finished;
        }, function (e) {
            state.job = null;
            showProgress(null);
            throw e;
        });
    }

    function showProgress(job) {
        const running = dataRunning(job);
        // The Jellyfin Enhanced import's job shows in its own section, every other job in the import's.
        const je = running && job.Kind === DATA_JE_JOB;
        progress.textContent = running && !je ? dataPhaseText(job) : '';
        jeProgress.textContent = je ? dataPhaseText(job) : '';
        kit.setHidden(stopButton, !running || je || job.Writing === true);
        kit.setHidden(jeStopButton, !je || job.Writing === true);
        [stopButton, jeStopButton].forEach(function (b) {
            b.disabled = false;
            b.textContent = kit.t('data.stop');
        });
        exportButton.disabled = running;
        dryRunButton.disabled = running || !state.file;
        importButton.disabled = running || !planReady();
        jeDryRunButton.disabled = running;
        jeImportButton.disabled = running || !jePlanReady();
        const busy = !!state.job || running;
        snapshotList.querySelectorAll('.jfur-data-restore').forEach(function (b) {
            b.disabled = busy;
        });
    }

    // A job this tab didn't start (one running when it was opened): what it ended with.
    function showFinished(job) {
        if (job.Kind === 'Export' && job.State === 'Succeeded') {
            exported(job);
            return;
        }

        if (job.Kind === DATA_JE_JOB) {
            if (job.State === 'Succeeded' && job.Report) {
                renderJeReport(job.Report);
                if (!job.DryRun) {
                    load();
                    changed();
                }
            } else {
                kit.clear(jeMessage).append(job.State === 'Cancelled' ? kit.notice({ kind: 'info', text: kit.t('data.cancelled') }) : retryNotice(jeProblemText(dataJobError(job)), null));
            }

            return;
        }

        if (job.State === 'Succeeded' && job.Report) {
            renderReport(job.Report);
            if (!job.DryRun) {
                load();
                changed();
            }

            return;
        }

        kit.clear(importMessage).append(job.State === 'Cancelled' ? kit.notice({ kind: 'info', text: kit.t('data.cancelled') }) : retryNotice(dataProblemText(dataJobError(job)), null));
    }

    function stop() {
        const job = state.job;
        if (!job) {
            return;
        }

        const je = job.Kind === DATA_JE_JOB;
        const button = je ? jeStopButton : stopButton;
        const message = je ? jeMessage : importMessage;
        button.disabled = true;
        button.textContent = kit.t('data.stopping');
        kit.api('DELETE', 'UserRatings/Admin/Jobs/' + encodeURIComponent(job.Id)).then(null, function (e) {
            button.disabled = false;
            button.textContent = kit.t('data.stop');
            if (e && e.code === 'JobWriting') {
                kit.setHidden(button, true);
                kit.clear(message).append(kit.notice({ kind: 'info', text: kit.t('data.writing') }));
            } else if (!(e && e.code === 'JobFinished')) {
                kit.clear(message).append(retryNotice(dataProblemText(e), null));
            }
        });
    }

    // ---- export

    function runExport() {
        kit.clear(exportMessage);
        exportStatus.textContent = kit.t('data.exporting');
        const refocus = dataBusy(exportButton);
        kit.api('POST', 'UserRatings/Admin/Export').then(follow).then(function (finished) {
            if (!finished) {
                return null;
            }

            if (finished.State !== 'Succeeded') {
                throw dataJobError(finished);
            }

            return dataDownload(finished).then(function () {
                exported(finished);
            });
        }).then(null, function (e) {
            exportStatus.textContent = '';
            kit.clear(exportMessage).append(retryNotice(dataProblemText(e), runExport));
        }).then(function () {
            exportButton.disabled = !!state.job;
            refocus();
        });
    }

    function exported(job) {
        const r = job.Report || {};
        state.exportJob = job;
        // A job listed after its hour has no file left to download again.
        kit.setHidden(downloadButton, job.HasFile === false);
        exportStatus.textContent = kit.t('data.exported', { ratings: dataCount(r.Ratings), reviews: dataCount(r.Reviews), detached: dataCount(r.Detached), archived: dataCount(r.Archived), file: r.FileName || '' });
    }

    function downloadAgain() {
        if (!state.exportJob) {
            return;
        }

        kit.clear(exportMessage);
        dataDownload(state.exportJob).then(null, function (e) {
            // The server keeps the file an hour, and for the last ten jobs only.
            kit.setHidden(downloadButton, true);
            kit.clear(exportMessage).append(retryNotice(dataProblemText(e), runExport));
        });
    }

    // ---- import

    function options() {
        return state.mode + '|' + state.mapUsersBy;
    }

    function planReady() {
        return !!state.plan && state.planOf === state.file && state.planOptions === options();
    }

    function resetPlan() {
        state.plan = null;
        state.planOf = null;
        state.planOptions = null;
        dryRunButton.disabled = !state.file || !!state.job;
        importButton.disabled = true;
        importHint.textContent = state.file ? kit.t('data.needDryRun') : kit.t('data.chooseFile');
    }

    function runImport(dryRun) {
        const file = state.file;
        if (!file) {
            resetPlan();
            return Promise.resolve();
        }

        const opts = options();
        const plan = state.plan;
        kit.clear(importMessage);
        if (Number(file.size) > DATA_MAX_IMPORT_BYTES) {
            importMessage.append(kit.notice({ kind: 'error', text: kit.t('data.tooBig') }));
            return Promise.resolve();
        }

        dryRunButton.disabled = true;
        importButton.disabled = true;
        kit.clear(report);
        progress.textContent = kit.t('data.phase.Read');
        return Promise.resolve().then(function () {
            const query = { mode: state.mode, dryRun: dryRun ? 'true' : 'false', mapUsersBy: state.mapUsersBy };
            if (!dryRun) {
                query.ifPlan = plan;
            }

            // The file itself, byte for byte: file.text() dropped a BOM, replaced invalid UTF-8 and
            // made two string copies of up to 100 MB; fetch reads the Blob as it sends it.
            return kit.api('POST', 'UserRatings/Admin/Import', { query: query, blob: file, timeout: 300000 }).then(follow).then(function (finished) {
                if (!finished) {
                    return;
                }

                if (finished.State === 'Cancelled') {
                    kit.clear(importMessage).append(kit.notice({ kind: 'info', text: kit.t('data.cancelled') }));
                    state.plan = null;
                    return;
                }

                if (finished.State !== 'Succeeded') {
                    throw dataJobError(finished);
                }

                renderReport(finished.Report || {});
                if (dryRun) {
                    // The plan is this file's with these options; another file or option needs another dry run.
                    state.plan = (finished.Report && finished.Report.PlanToken) || null;
                    state.planOf = file === state.file && opts === options() ? file : null;
                    state.planOptions = opts;
                } else {
                    state.plan = null;
                    load();
                    changed();
                }
            });
        }, function (e) {
            throw { unreadable: true, message: kit.t('data.unreadableFile', { reason: (e && e.message) || '' }) };
        }).then(null, function (e) {
            state.plan = null;
            kit.clear(importMessage).append(retryNotice(e && e.unreadable ? e.message : dataProblemText(e), null));
            if (e && e.code === 'JobRunning') {
                load();
            }
        }).then(function () {
            progress.textContent = '';
            dryRunButton.disabled = !state.file || !!state.job;
            importButton.disabled = !!state.job || !planReady();
            importHint.textContent = !state.file ? kit.t('data.chooseFile') : planReady() ? '' : kit.t('data.needDryRun');
        });
    }

    function askImport() {
        if (!planReady()) {
            resetPlan();
            return;
        }

        dataAsk({
            title: kit.t('data.confirmImportTitle'),
            body: kit.h('p', { text: kit.t(state.mode === 'Replace' ? 'data.confirmReplace' : 'data.confirmMerge') }),
            confirm: kit.t('data.import'),
            danger: state.mode === 'Replace',
            returnFocus: function () { return importButton.disabled ? dryRunButton : importButton; }
        }).then(function (yes) {
            if (yes && planReady()) {
                runImport(false);
            }
        });
    }

    function renderReport(r) {
        const dry = r.DryRun !== false;
        const records = r.Records || {};
        const parts = [kit.h('p', { class: 'jfur-data-summary', text: kit.t(dry ? 'data.dry' : 'data.done') + ' ' + kit.t('data.fileIs', { version: r.SourcePluginVersion || '?', when: kit.format.dateTime(r.ExportedUtc), count: dataCount(records.Incoming) }) })];
        if (r.Mode === 'Replace') {
            parts.push(kit.h('p', { class: 'jfur-data-note', text: kit.t('data.replaceNote') }));
        }

        const outcomes = r.Outcomes || {};
        const known = DATA_OUTCOMES.filter(function (key) { return dataCount(outcomes[key]) > 0; });
        const others = Object.keys(outcomes).filter(function (key) { return DATA_OUTCOMES.indexOf(key) < 0 && dataCount(outcomes[key]) > 0; });
        if (known.length + others.length > 0) {
            parts.push(kit.h('ul', { class: 'jfur-data-outcomes' }, known.map(function (key) {
                return kit.h('li', { 'data-jfur-outcome': key, text: kit.t('data.outcome.' + key) + ': ' + dataCount(outcomes[key]) });
            }).concat(others.map(function (key) {
                return kit.h('li', { 'data-jfur-outcome': key, text: key + ': ' + dataCount(outcomes[key]) });
            }))));
        }

        if (dataCount(r.Unusable) > 0) {
            // Each row left out, with its reason; the server lists the first 100.
            parts.push(kit.h('p', { class: 'jfur-data-note', text: kit.t('data.unusable', { count: dataCount(r.Unusable) }) }));
            const rows = Array.isArray(r.UnusableRows) ? r.UnusableRows : [];
            if (rows.length > 0) {
                const more = dataCount(r.Unusable) - rows.length;
                parts.push(kit.h('ul', { class: 'jfur-data-unusable' }, rows.map(function (u) {
                    const args = { table: String(u.Table || '?'), row: dataCount(u.Row), id: String(u.Id || ''), reason: String(u.Reason || '') };
                    return kit.h('li', { text: kit.t(u.Id ? 'data.unusableRowId' : 'data.unusableRow', args) });
                }).concat(more > 0 ? [kit.h('li', { text: kit.t('data.unusableMore', { count: more }) })] : [])));
            }
        }

        const users = r.Users || {};
        const mapped = users.Mapped || [];
        const unknown = users.Unknown || [];
        if (mapped.length + unknown.length > 0) {
            parts.push(kit.h('p', { class: 'jfur-data-label', text: kit.t('data.usersTitle') }));
            parts.push(kit.h('ul', { class: 'jfur-data-report-users' }, mapped.map(function (u) {
                return kit.h('li', null, modSentence('data.userFound', { name: modIsolated('span', null, u.Name || u.Id), count: document.createTextNode(String(dataCount(u.Records))) }));
            }).concat(unknown.map(function (u) {
                return kit.h('li', { class: 'jfur-data-unknown' }, modSentence('data.userUnknown', { name: modIsolated('span', null, u.Name || u.Id), count: document.createTextNode(String(dataCount(u.Records))) }));
            }))));
        }

        const archive = r.Archive || {};
        if (dataCount(archive.Records) > 0) {
            parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.archive', { records: dataCount(archive.Records), imported: dataCount(archive.Imported) }) }));
        }

        [archive.Note].concat(r.Notes || []).filter(Boolean).forEach(function (note) {
            parts.push(kit.h('p', { class: 'jfur-data-note', text: String(note) }));
        });
        if (r.SafetySnapshot) {
            parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.safety', { name: r.SafetySnapshot }) }));
        }

        report.append.apply(kit.clear(report), parts);
    }

    // ---- Jellyfin Enhanced

    // The request's body: the options, and the UserMap of the members mapped (one left out is not sent).
    function jeBody() {
        const map = {};
        Object.keys(state.je.userMap).sort().forEach(function (id) {
            if (state.je.userMap[id]) {
                map[id] = state.je.userMap[id];
            }
        });
        return { Copies: state.je.copies, StoreUnmatched: state.je.storeUnmatched, RecreatePurged: state.je.recreatePurged, UserMap: map };
    }

    function jeOptions() {
        return JSON.stringify(jeBody());
    }

    function jePlanReady() {
        return !!state.je.plan && state.je.planOptions === jeOptions();
    }

    function jeResetPlan() {
        state.je.plan = null;
        state.je.planOptions = null;
        jeDryRunButton.disabled = !!state.job;
        jeImportButton.disabled = true;
        jeHint.textContent = kit.t('je.needDryRun');
    }

    function jeProblemText(e) {
        if (e && e.code === 'JeDataNotFound') {
            return kit.t('je.noData');
        }

        if (e && e.code === 'UnsupportedFormat') {
            return kit.t('je.format', { reason: e.message || '' }).trim();
        }

        return dataProblemText(e);
    }

    function runJe(dryRun) {
        const opts = jeOptions();
        const plan = state.je.plan;
        const query = { dryRun: dryRun ? 'true' : 'false' };
        if (!dryRun) {
            query.ifPlan = plan;
        }

        kit.clear(jeMessage);
        kit.clear(jeReport);
        jeDryRunButton.disabled = true;
        jeImportButton.disabled = true;
        jeProgress.textContent = kit.t('data.phase.Read');
        return kit.api('POST', 'UserRatings/Admin/Import/JellyfinEnhanced', { query: query, body: jeBody(), timeout: 120000 }).then(follow).then(function (finished) {
            if (!finished) {
                return;
            }

            if (finished.State === 'Cancelled') {
                kit.clear(jeMessage).append(kit.notice({ kind: 'info', text: kit.t('data.cancelled') }));
                state.je.plan = null;
                return;
            }

            if (finished.State !== 'Succeeded') {
                throw dataJobError(finished);
            }

            renderJeReport(finished.Report || {});
            if (dryRun) {
                // The plan is these options'; another option or member mapping needs another dry run.
                state.je.plan = (finished.Report && finished.Report.PlanToken) || null;
                state.je.planOptions = opts === jeOptions() ? opts : null;
            } else {
                state.je.plan = null;
                load();
                changed();
            }
        }).then(null, function (e) {
            state.je.plan = null;
            kit.clear(jeMessage).append(retryNotice(jeProblemText(e), null));
            if (e && e.code === 'JobRunning') {
                load();
            }
        }).then(function () {
            jeProgress.textContent = '';
            jeDryRunButton.disabled = !!state.job;
            jeImportButton.disabled = !!state.job || !jePlanReady();
            jeHint.textContent = jePlanReady() ? '' : kit.t('je.needDryRun');
        });
    }

    function askJe() {
        if (!jePlanReady()) {
            jeResetPlan();
            return;
        }

        dataAsk({
            title: kit.t('je.confirmTitle'),
            body: kit.h('p', { text: kit.t('je.confirm') }),
            confirm: kit.t('data.import'),
            returnFocus: function () { return jeImportButton.disabled ? jeDryRunButton : jeImportButton; }
        }).then(function (yes) {
            if (yes && jePlanReady()) {
                runJe(false);
            }
        });
    }

    function jeOutcomeText(codes) {
        return String(codes || '').split(', ').filter(Boolean).map(function (code) {
            return DATA_JE_COUNTS.indexOf(code) >= 0 ? kit.t('je.count.' + code) : code;
        }).join(', ');
    }

    // The report, as text: the counts above zero, the notes, JE's field names, the entries left out and the first reviews
    // (member, title, stars, whether it has a review, what Import does; never the review itself).
    function renderJeReport(r) {
        const dry = r.DryRun !== false;
        const parts = [kit.h('p', { class: 'jfur-data-summary', text: kit.t(dry ? 'je.dry' : 'je.done') + ' ' + kit.t(dataPlural('je.total', dataCount(r.Total)), { count: dataCount(r.Total) }) })];
        const counts = DATA_JE_COUNTS.map(function (key) {
            const field = dry && key === 'Created' ? 'WouldCreate' : dry && key === 'Updated' ? 'WouldUpdate' : key;
            return { key: key, value: dataCount(r[field]) };
        }).filter(function (c) { return c.value > 0; });
        if (counts.length > 0) {
            parts.push(kit.h('ul', { class: 'jfur-data-outcomes jfur-data-je-counts' }, counts.map(function (c) {
                return kit.h('li', { 'data-jfur-count': c.key, text: kit.t('je.count.' + c.key) + ': ' + c.value });
            })));
        }

        [r.CopiesNote].concat(r.Notes || []).filter(Boolean).forEach(function (note) {
            parts.push(kit.h('p', { class: 'jfur-data-note', text: String(note) }));
        });
        [r.MirrorNote, r.SpoilerNote].filter(Boolean).forEach(function (note) {
            parts.push(kit.h('p', { class: 'jfur-data-intro', text: String(note) }));
        });
        const fields = Array.isArray(r.SourceFields) ? r.SourceFields : [];
        if (fields.length > 0) {
            parts.push(kit.h('p', { class: 'jfur-data-intro jfur-data-je-fields', text: kit.t('je.fields', { fields: fields.map(String).join(', ') }) }));
        }

        const leftOut = Array.isArray(r.LeftOut) ? r.LeftOut : [];
        if (leftOut.length > 0) {
            parts.push(kit.h('p', { class: 'jfur-data-label', text: kit.t('je.leftOut') }));
            parts.push(kit.h('ul', { class: 'jfur-data-unusable jfur-data-je-leftout' }, leftOut.map(function (l) {
                return kit.h('li', { text: kit.t('je.leftOutRow', { key: String(l.Key || '?'), reason: String(l.Reason || '') }) });
            })));
        }

        const samples = Array.isArray(r.Samples) ? r.Samples : [];
        if (samples.length > 0) {
            parts.push(kit.h('p', { class: 'jfur-data-label', text: kit.t('je.samples') }));
            parts.push(kit.h('ul', { class: 'jfur-data-report-users jfur-data-je-samples' }, samples.map(function (s) {
                // An entry left out before its member or its title was looked up (no stars and no text, one that can't be
                // read, a member who isn't a user here) is named by its key in JE's file, without a "?" for the member; one
                // with neither stars nor text says only what Import does with it, not "No stars · stars only".
                const stars = modStars(s.Stars);
                const bare = !stars && !s.HasReview;
                const line = modSentence('je.sample' + (bare ? '.bare' : '') + (s.User ? '' : '.noUser'), {
                    user: modIsolated('span', null, s.User),
                    item: s.Item ? modIsolated('span', null, s.Item) : kit.h('span', null, modSentence('je.sampleEntry', { key: modIsolated('span', null, s.Key || '?') })),
                    stars: document.createTextNode(stars ? kit.t('mod.stars', { stars: stars }) : kit.t('mod.noStars')),
                    review: document.createTextNode(kit.t(s.HasReview ? 'je.withReview' : 'je.starsOnly')),
                    outcome: document.createTextNode(jeOutcomeText(s.Outcome))
                });
                if (dataCount(s.AlsoMatched) > 0) {
                    line.push(document.createTextNode(' (' + kit.t(dataPlural('je.alsoMatched', dataCount(s.AlsoMatched)), { count: dataCount(s.AlsoMatched) }) + ')'));
                }

                return kit.h('li', null, line);
            })));
        }

        if (r.SafetySnapshot) {
            parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.safety', { name: r.SafetySnapshot }) }));
        }

        jeReport.append.apply(kit.clear(jeReport), parts);
        if (dry) {
            // The members to map: those this dry run found unknown, and those mapped before (no longer unknown now).
            const unknown = {};
            (Array.isArray(r.UnknownUserIds) ? r.UnknownUserIds : []).forEach(function (u) {
                unknown[String(u.JeUserId)] = dataCount(u.Reviews);
            });
            Object.keys(state.je.userMap).forEach(function (id) {
                if (state.je.userMap[id] && !(id in unknown)) {
                    unknown[id] = dataCount(state.je.unknown[id]);
                }
            });
            state.je.unknown = unknown;
            renderJeUserMap();
        }
    }

    // A row per JE member who isn't a user here: Leave out, or one of the server's users (GET Admin/Settings has them).
    function renderJeUserMap() {
        const ids = Object.keys(state.je.unknown).sort();
        if (ids.length === 0) {
            kit.clear(jeUserMap);
            return;
        }

        if (!state.je.users && !state.je.usersError) {
            kit.api('GET', 'UserRatings/Admin/Settings').then(function (answer) {
                state.je.users = ((answer && answer.Users) || []).filter(function (u) { return u.Missing !== true; });
                renderJeUserMap();
            }, function (e) {
                state.je.usersError = (e && e.message) || kit.t('data.refused');
                renderJeUserMap();
            });
            return;
        }

        const users = state.je.users || [];
        const rows = ids.map(function (id) {
            const group = dataChoices(n + '-je-map-' + id.replace(/[^0-9a-z]/gi, ''), 'je.unknownTitle', [''].concat(users.map(function (u) { return String(u.Id); })), function (v) {
                const user = users.find(function (u) { return String(u.Id) === v; });
                return v === '' ? kit.t('je.leaveOut') : String((user && user.Name) || v);
            }, state.je.userMap[id] || '', function (v) {
                state.je.userMap[id] = v;
                jeResetPlan();
            });
            const label = group.node.querySelector('.jfur-data-label');
            label.append.apply(kit.clear(label), modSentence(dataPlural('je.unknownUser', dataCount(state.je.unknown[id])), { id: modIsolated('span', null, id), count: document.createTextNode(String(dataCount(state.je.unknown[id]))) }));
            group.node.setAttribute('data-jfur-je-user', id);
            return group.node;
        });
        jeUserMap.append.apply(kit.clear(jeUserMap), [
            kit.h('p', { class: 'jfur-data-label', text: kit.t('je.unknownTitle') }),
            kit.h('p', { class: 'jfur-data-intro', text: kit.t('je.unknownIntro') })
        ].concat(state.je.usersError ? [kit.notice({ kind: 'error', text: kit.t('je.usersFailed', { reason: state.je.usersError }) })] : []).concat(rows));
    }

    // The switch-over checklist: every JE review setting as the kit reads it, required ones Done or To
    // do, the others Optional; each item's text and detail are the server's, as text. Read only: the admin changes them in
    // Jellyfin Enhanced (User Ratings never writes its settings). While JE's settings file can't be read (half
    // written, malformed: SettingsReadable false), every item is Unknown, never Done, with the reason first (it once
    // showed JE's defaults as its values, user reviews Done), and the files that couldn't be read
    // (the diagnostics' Problems, by name and a plain reason) are listed.
    function renderJeChecklist(je) {
        const overlap = (je && je.Overlap) || null;
        state.je.settings = (je && je.Settings) || null;
        state.je.readable = !je || (je.SettingsReadable !== false && !je.FailedEntry);
        if (je && je.FailedEntry) {
            // Diagnostics couldn't describe Jellyfin Enhanced (the kit's { FailedEntry, Error } entry): it says so, never
            // "isn't installed".
            kit.clear(jeChecklist).append(retryNotice(kit.t('data.loadFailed', { reason: String(je.Error || '') }), loadUsers));
            kit.setHidden(jeHidingRow, true);
            return;
        }

        if (!je || !je.Installed || !overlap) {
            kit.clear(jeChecklist).append(kit.notice({ kind: 'empty', text: kit.t('je.notInstalled') }));
            kit.setHidden(jeHidingRow, true);
            return;
        }

        const items = overlap.Checklist || [];
        const pending = items.filter(function (item) { return !item.Done && !item.Optional; }).length;
        const problems = (je.Problems || []).filter(Boolean);
        jeChecklist.append.apply(kit.clear(jeChecklist), [
            state.je.readable
                ? kit.notice({ kind: 'info', text: overlap.Complete ? kit.t('je.complete') : kit.t('je.incomplete', { count: pending }) })
                : kit.notice({ kind: 'error', text: kit.t('je.unreadable') })
        ].concat(problems.length ? [kit.h('div', { class: 'jfur-data-je-problems' }, [
            kit.h('p', { class: 'jfur-data-label', text: kit.t('je.problems') }),
            kit.h('ul', {}, problems.map(function (p) { return kit.h('li', { text: String(p) }); }))
        ])] : []).concat([
            kit.h('ul', { class: 'jfur-data-je-items' }, items.map(function (item) {
                const stateKey = item.Unknown ? 'unknown' : item.Optional ? 'optional' : item.Done ? 'done' : 'todo';
                return kit.h('li', { class: 'jfur-data-je-item' + (stateKey === 'todo' || stateKey === 'unknown' ? ' jfur-data-je-todo' : ''), 'data-jfur-key': String(item.Key || ''), 'data-jfur-done': item.Done && !item.Unknown ? 'true' : 'false', 'data-jfur-state': stateKey }, [
                    kit.h('span', { class: 'jfur-data-je-state', text: kit.t('je.state.' + stateKey) + ': ' }),
                    kit.h('span', { class: 'jfur-data-je-text', text: String(item.Text || '') }),
                    item.Detail ? kit.h('span', { class: 'jfur-data-je-detail', text: String(item.Detail) }) : null
                ].filter(Boolean));
            }))
        ]));
        const flags = state.je.settings || {};
        jeHidingIntro.textContent = state.je.readable
            ? kit.t('je.hidingIntro', { hidden: kit.t(flags.HideReviewsFromHiddenUsers ? 'je.yes' : 'je.no'), disabled: kit.t(flags.HideReviewsFromDisabledUsers ? 'je.yes' : 'je.no') })
            : kit.t('je.hidingUnknownIntro');
        kit.setHidden(jeHidingRow, false);
    }

    // "Export for Jellyfin Enhanced": the server builds JE's reviews.json in memory and
    // sends it; its headers count what it holds and left out, and the tab says so in words. leaveOutRestricted is the
    // tab's choice. The button is disabled while it runs, and the focus goes back to it if it had it (a
    // disabled button drops the focus to the page).
    function exportJe() {
        kit.clear(jeExportMessage);
        kit.clear(jeExportStatus).append(kit.h('p', { text: kit.t('je.exporting') }));
        const refocus = dataBusy(jeExportButton);
        let counts = null;
        kit.api('GET', 'UserRatings/Admin/Export/JellyfinEnhanced', { raw: true, timeout: 120000, query: { leaveOutRestricted: state.je.leaveOutRestricted === false ? 'false' : 'true' } }).then(function (response) {
            const header = function (name) {
                return response.headers && typeof response.headers.get === 'function' ? response.headers.get(name) : null;
            };
            counts = { reviews: dataCount(Number(header('X-UserRatings-Exported'))), skipped: dataCount(Number(header('X-UserRatings-Skipped'))), detail: String(header('X-UserRatings-Skipped-Detail') || ''), merged: dataCount(Number(header('X-UserRatings-Merged-Copies'))), over: dataCount(Number(header('X-UserRatings-Over-Je-Limit'))) };
            return dataSave(response, 'reviews.json');
        }).then(function (name) {
            const lines = [kit.h('p', { text: kit.t(dataPlural('je.exported', counts.reviews), { file: name, count: counts.reviews }) })];
            if (counts.skipped > 0) {
                const reasons = counts.detail.split(',').map(function (part) {
                    const pair = part.split('=');
                    const key = 'je.skip.' + pair[0];
                    return kit.t(key) === key ? null : kit.t(key, { count: dataCount(Number(pair[1])) });
                }).filter(Boolean).join('; ');
                lines.push(kit.h('p', { text: kit.t(dataPlural('je.exportSkipped', counts.skipped), { count: counts.skipped, reasons: reasons }) }));
            }

            if (counts.merged > 0) {
                lines.push(kit.h('p', { text: kit.t(dataPlural('je.exportMerged', counts.merged), { count: counts.merged }) }));
            }

            if (counts.over > 0) {
                lines.push(kit.h('p', { text: kit.t(dataPlural('je.exportOverLimit', counts.over), { count: counts.over }) }));
            }

            jeExportStatus.append.apply(kit.clear(jeExportStatus), lines);
        }, function (e) {
            kit.clear(jeExportStatus);
            kit.clear(jeExportMessage).append(retryNotice(dataProblemText(e), exportJe));
        }).then(function () {
            jeExportButton.disabled = false;
            refocus();
        });
    }

    // "Use the same hiding rules": User Ratings' two settings set as JE has its own, through the
    // Settings route: its dry run shows the change, a question, then the save; nothing when they are the same already.
    // JE's settings are read again first, and while they can't be read nothing is changed (it once
    // worked from JE's defaults).
    function sameHiding() {
        kit.clear(jeHidingMessage);
        let flags = {};
        kit.api('GET', 'UserRatings/Admin/Diagnostics').then(function (d) {
            const je = (d && d.JellyfinEnhanced) || null;
            renderJeChecklist(je);
            if (!je || !je.Installed || je.SettingsReadable === false) {
                kit.clear(jeHidingMessage).append(kit.notice({ kind: 'error', text: kit.t('je.hidingUnreadable') }));
                return null;
            }

            flags = je.Settings || {};
            return kit.api('GET', 'UserRatings/Admin/Settings');
        }).then(function (answer) {
            if (answer === null) {
                return null;
            }

            const saved = (answer && answer.Settings) || {};
            const body = {};
            ['HideReviewsFromHiddenUsers', 'HideReviewsFromDisabledUsers'].forEach(function (field) {
                if (saved[field] !== (flags[field] === true)) {
                    body[field] = flags[field] === true;
                }
            });
            if (Object.keys(body).length === 0) {
                kit.clear(jeHidingMessage).append(kit.notice({ kind: 'info', text: kit.t('je.hidingSame') }));
                return null;
            }

            const version = answer.Version;
            return kit.api('POST', 'UserRatings/Admin/Settings', { query: { version: version }, body: body }).then(function (report) {
                const lines = ((report && report.Changes) || []).map(function (c) {
                    return kit.h('li', { text: String(c.Label || c.Field) + ': ' + String(c.From) + ' → ' + String(c.To) });
                });
                const consequences = ((report && report.Consequences) || []).map(function (c) {
                    return kit.h('li', { text: String(c) });
                });
                return dataAsk({
                    title: kit.t('je.hiding'),
                    body: [kit.h('p', { text: kit.t('je.hidingQuestion') }), kit.h('ul', { class: 'jfur-data-je-changes' }, lines)].concat(consequences.length ? [kit.h('ul', { class: 'jfur-data-je-consequences' }, consequences)] : []),
                    confirm: kit.t('je.hidingSave'),
                    returnFocus: function () { return jeHidingButton; }
                }).then(function (yes) {
                    if (!yes) {
                        return null;
                    }

                    return kit.api('POST', 'UserRatings/Admin/Settings', { query: { version: version, dryRun: 'false' }, body: body }).then(function () {
                        kit.clear(jeHidingMessage).append(kit.notice({ kind: 'info', text: kit.t('je.hidingSaved') }));
                        kit.toast(kit.t('je.hidingSaved'));
                        changed();
                    });
                });
            });
        }).then(null, function (e) {
            kit.clear(jeHidingMessage).append(retryNotice(dataProblemText(e), sameHiding));
        });
    }

    // ---- restore

    function restore(snapshot, button) {
        kit.clear(restoreReport);
        dataAsk({
            title: kit.t('data.restoreTitle'),
            body: kit.h('p', { text: restoreQuestion(snapshot) }),
            confirm: kit.t('data.restoreConfirm'),
            danger: true,
            returnFocus: function () { return snapshotList.querySelector('[data-jfur-name="' + snapshot.Name.replace(/["\\]/g, '') + '"]') || button; }
        }).then(function (yes) {
            if (!yes) {
                return null;
            }

            kit.clear(restoreReport).append(kit.notice({ kind: 'empty', text: kit.t('data.restoring') }));
            return kit.api('POST', 'UserRatings/Admin/Snapshots/Restore', { query: { name: snapshot.Name }, timeout: 120000 }).then(function (r) {
                const parts = [kit.h('p', { class: 'jfur-data-summary', text: kit.t('data.restored', { name: (r && r.RestoredFrom) || snapshot.Name }) })];
                if (r && r.ArchiveRestoredFrom) {
                    parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.restoredArchive') }));
                }

                if (r && r.ArchiveRestored === false) {
                    parts.push(kit.notice({ kind: 'error', text: kit.t('data.restoredArchiveFailed', { reason: r.ArchiveError || kit.t('data.refused') }) }));
                }

                if (r && r.DeletionsError) {
                    parts.push(kit.notice({ kind: 'error', text: kit.t('data.restoredKeptFailed', { reason: r.DeletionsError }) }));
                }

                if (r && dataCount(r.DeletionsKept) + dataCount(r.ReviewRemovalsKept) + dataCount(r.FormerMembersKept) > 0) {
                    parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.restoredKept', { ratings: dataCount(r.DeletionsKept), reviews: dataCount(r.ReviewRemovalsKept), former: dataCount(r.FormerMembersKept) }) }));
                }

                if (r && dataCount(r.ImportDeletionsUndone) + dataCount(r.ImportFormerMembersUndone) > 0) {
                    parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.restoredImports', { ratings: dataCount(r.ImportDeletionsUndone), former: dataCount(r.ImportFormerMembersUndone) }) }));
                }

                if (r && r.SafetySnapshot) {
                    parts.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.safety', { name: r.SafetySnapshot }) }));
                }

                restoreReport.append.apply(kit.clear(restoreReport), parts);
                kit.toast(kit.t('data.restored', { name: (r && r.RestoredFrom) || snapshot.Name }));
                load();
                changed();
            }, function (e) {
                kit.clear(restoreReport).append(retryNotice(dataProblemText(e), function () { restore(snapshot, button); }));
                if (e && e.code === 'Damaged') {
                    // The restore's own check found the database damaged: the banner,
                    // Start empty and the damaged database's restore come with the tab read again.
                    load();
                }
            });
        });
    }

    // The question names what the restore keeps: deletions made on this server since (a damaged database, or a start empty
    // after the snapshot, can't tell them all).
    function restoreQuestion(snapshot) {
        const values = { name: snapshot.Name, when: kit.format.dateTime(snapshot.Utc) };
        if (state.damaged) {
            return kit.t('data.restoreDamaged', values);
        }

        if (state.startedEmptyUtc && Date.parse(state.startedEmptyUtc) > Date.parse(snapshot.Utc)) {
            return kit.t('data.restoreAfterEmpty', Object.assign(values, { emptied: kit.format.dateTime(state.startedEmptyUtc) }));
        }

        return kit.t('data.restoreQuestion', values);
    }

    // ---- unknown users

    function remap() {
        kit.clear(usersReport).append(kit.notice({ kind: 'empty', text: kit.t('data.remapChecking') }));
        kit.api('POST', 'UserRatings/Admin/Users/Remap', { query: { by: 'Name', dryRun: 'true' } }).then(function (plan) {
            kit.clear(usersReport);
            const mapped = (plan && plan.Mapped) || [];
            const unmatched = (plan && plan.Unmatched) || [];
            const lines = mapped.map(function (m) {
                return kit.h('li', null, modSentence('data.remapPair', { name: modIsolated('span', null, m.Name || m.OldId), count: document.createTextNode(String(dataCount(m.Records))) }));
            }).concat(unmatched.map(function (u) {
                return kit.h('li', { class: 'jfur-data-unknown' }, modSentence('data.remapUnmatched', { name: modIsolated('span', null, u.Name || u.OldId), reason: document.createTextNode(String(u.Reason || '')) }));
            }));
            if (mapped.length === 0) {
                kit.clear(usersReport).append(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.remapNone') }));
                if (lines.length) {
                    usersReport.append(kit.h('ul', { class: 'jfur-data-remap-list' }, lines));
                }

                return null;
            }

            const body = [kit.h('ul', { class: 'jfur-data-remap-list' }, lines)];
            if (dataCount(plan.Ambiguous) > 0) {
                body.push(kit.h('p', { class: 'jfur-data-note', text: kit.t('data.remapAmbiguous', { count: dataCount(plan.Ambiguous) }) }));
            }

            if (dataCount(plan.ArchivedRecords) > 0) {
                body.push(kit.h('p', { class: 'jfur-data-intro', text: kit.t('data.remapArchived', { count: dataCount(plan.ArchivedRecords) }) }));
            }

            return dataAsk({ title: kit.t('data.remapTitle'), body: body, confirm: kit.t('data.remapConfirm'), returnFocus: function () { return remapButton; } }).then(function (yes) {
                if (!yes) {
                    return null;
                }

                return kit.api('POST', 'UserRatings/Admin/Users/Remap', { query: { by: 'Name', dryRun: 'false', ifPlan: plan.PlanToken } }).then(function (done) {
                    kit.clear(usersReport).append(kit.h('p', { class: 'jfur-data-summary', text: kit.t('data.remapped', { count: dataCount(done && done.MovedRecords) }) }));
                    loadUsers();
                    changed();
                });
            });
        }).then(null, function (e) {
            kit.clear(usersReport).append(retryNotice(dataProblemText(e), remap));
            loadUsers();
        });
    }

    function applyPolicy(ids, button) {
        const orphans = (state.users && state.users.OrphanUsers) || [];
        const userIds = ids || orphans.map(function (u) { return u.UserId; });
        if (userIds.length === 0) {
            return;
        }

        const policy = (state.users && state.users.DeletedUserPolicy) || 'KeepAsOrphan';
        dataAsk({
            title: kit.t('data.policyTitle'),
            body: kit.h('p', { text: kit.t('data.policyQuestion', { policy: kit.t('data.policy.' + (['Delete', 'Anonymize', 'KeepAsOrphan'].indexOf(policy) >= 0 ? policy : 'KeepAsOrphan')), count: userIds.length }) }),
            confirm: kit.t('data.policyConfirm'),
            danger: policy === 'Delete',
            returnFocus: function () { return button && button.isConnected ? button : remapButton.isConnected && !kit.isHidden(usersActions) ? remapButton : usersReport; }
        }).then(function (yes) {
            if (!yes) {
                return null;
            }

            return kit.api('POST', 'UserRatings/Admin/Users/ApplyPolicy', { body: { UserIds: userIds } }).then(function (r) {
                kit.clear(usersReport).append(kit.h('p', { class: 'jfur-data-summary', text: kit.t('data.policyDone', { count: dataCount(r && r.Affected) }) }));
                loadUsers();
                changed();
            });
        }).then(null, function (e) {
            kit.clear(usersReport).append(retryNotice(dataProblemText(e), function () { applyPolicy(ids, button); }));
        });
    }

    // The first reads after mount returns, through the page's own timer (so importing and mounting send nothing at once).
    window.setTimeout(load, 0);

    return {
        refresh: function () {
            load();
        }
    };
}
