// Helpers for Track Names' Dashboard page webcheck (tracknames-admin.json), with tracknames-rename-helpers.js
// (initScript, in every document before jellyfin-web). They only read the page and click what a person would; the
// clean-up calls Track Names' own API with the page's session (never printed).
window.__tra = {
    page: function () {
        return document.querySelector('#TrackNamesConfigPage:not(.hide)');
    },
    q: function (selector) {
        const page = window.__tra.page();
        return page ? page.querySelector(selector) : null;
    },
    shown: function (el) {
        return !!el && el.getClientRects().length > 0 && !el.closest('[hidden]') && !el.closest('.hide');
    },
    // The Candidates rows: the title, the tracks' positions and the buttons.
    candidates: function () {
        const page = window.__tra.page();
        return page ? Array.prototype.map.call(page.querySelectorAll('#TrackNamesCandidatesTable tbody tr.jftn-page-candidate'), function (tr) {
            return {
                id: tr.getAttribute('data-id'),
                title: tr.querySelector('.jftn-page-title').textContent,
                tracks: Array.prototype.map.call(tr.querySelectorAll('li.jftn-page-track'), function (li) {
                    return Number(li.getAttribute('data-position'));
                }),
                reasons: Array.prototype.map.call(tr.querySelectorAll('ul.jftn-page-reasons li'), function (li) {
                    return li.textContent;
                }),
                score: tr.querySelector('.jftn-page-score').textContent,
                buttons: Array.prototype.map.call(tr.querySelectorAll('.jftn-page-row-actions button, .jftn-page-row-actions a'), function (b) {
                    return b.textContent;
                })
            };
        }) : [];
    },
    candidate: function (title) {
        const page = window.__tra.page();
        return page ? Array.prototype.filter.call(page.querySelectorAll('#TrackNamesCandidatesTable tbody tr.jftn-page-candidate'), function (tr) {
            return tr.querySelector('.jftn-page-title').textContent.indexOf(title) === 0;
        })[0] || null : null;
    },
    dismissed: function () {
        const page = window.__tra.page();
        return page && window.__tra.shown(page.querySelector('#TrackNamesDismissedTable')) ? Array.prototype.map.call(page.querySelectorAll('#TrackNamesDismissedTable tbody tr'), function (tr) {
            return { id: tr.getAttribute('data-id'), title: tr.querySelector('.jftn-page-title').textContent, by: tr.children[1].textContent };
        }) : [];
    },
    history: function () {
        const page = window.__tra.page();
        return page && window.__tra.shown(page.querySelector('#TrackNamesHistoryTable')) ? Array.prototype.map.call(page.querySelectorAll('#TrackNamesHistoryTable tbody tr'), function (tr) {
            const cells = Array.prototype.map.call(tr.children, function (td) {
                return td.textContent;
            });
            return {
                id: tr.getAttribute('data-id'),
                kind: tr.getAttribute('data-kind'),
                who: cells[1],
                item: cells[2],
                track: cells[3],
                change: cells[4],
                where: cells[5],
                source: cells[6],
                undo: cells[7],
                undoButton: !!tr.querySelector('button.jftn-page-undo')
            };
        }) : [];
    },
    scanText: function () {
        const status = window.__tra.q('#TrackNamesCandidatesScan');
        return status ? status.textContent : null;
    },
    runEnabled: function () {
        const run = window.__tra.q('#TrackNamesCandidatesRun');
        return !!run && run.getAttribute('aria-disabled') === 'false';
    },
    // Every toast's text as it comes (a toast goes after a few seconds, maybe before a wait sees it).
    seen: [],
    watchToasts: function () {
        new MutationObserver(function () {
            document.querySelectorAll('.jftn-toast').forEach(function (t) {
                if (window.__tra.seen.indexOf(t.textContent) < 0) {
                    window.__tra.seen.push(t.textContent);
                }
            });
        }).observe(document.body, { childList: true, subtree: true });
        return true;
    },
    toastAction: function () {
        const toasts = document.querySelectorAll('.jftn-toast');
        const last = toasts.length ? toasts[toasts.length - 1] : null;
        return last ? last.querySelector('button') : null;
    },
    // Clean-up: these items not dismissed (a 404 is fine).
    undismiss: async function (itemIds) {
        const done = [];
        const headers = { Authorization: 'MediaBrowser Token="' + ApiClient.accessToken() + '"' };
        for (const id of itemIds) {
            const r = await fetch(ApiClient.getUrl('TrackNames/Candidates/' + id + '/Dismiss'), { method: 'DELETE', headers: headers });
            if (r.status === 204) {
                done.push(id);
            }
        }

        return done;
    }
};
