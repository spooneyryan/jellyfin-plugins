// Helpers for Track Names' rename webchecks (initScript, in every document before jellyfin-web).
// They only read the page and click or type what a person would. Track Names' own requests (fetch, as kit.api sends
// them) are listed in window.__trrLog: { method, path, query }, never a header or a token.
window.__s = {};
window.__trrLog = [];

(function () {
    const original = window.fetch;
    if (typeof original !== 'function') {
        return;
    }

    window.fetch = function (input, init) {
        try {
            const url = new URL(typeof input === 'string' ? input : input.url, location.href);
            const at = url.pathname.indexOf('/TrackNames/');
            if (at >= 0) {
                const query = {};
                url.searchParams.forEach(function (value, key) {
                    if (!/token|api_key/i.test(key)) {
                        query[key] = value;
                    }
                });
                window.__trrLog.push({ method: String((init && init.method) || 'GET').toUpperCase(), path: url.pathname.substring(at), query: query, t: Date.now() });
            }
        } catch (e) {
            // not a URL this log keeps
        }

        return original.apply(this, arguments);
    };
})();

window.__trr = {
    log: function (path, method) {
        return window.__trrLog.filter(function (e) {
            return (path instanceof RegExp ? path.test(e.path) : e.path === path) && (!method || e.method === method);
        });
    },
    page: function () {
        return Array.prototype.slice.call(document.querySelectorAll('[data-role="page"]')).filter(function (p) {
            return !p.classList.contains('hide');
        })[0] || document.body;
    },
    sheet: function () {
        const sheets = document.querySelectorAll('.dialogContainer > .actionSheet');
        return sheets.length ? sheets[sheets.length - 1] : null;
    },
    rows: function () {
        const sheet = window.__trr.sheet();
        return sheet ? Array.prototype.map.call(sheet.querySelectorAll('.actionSheetMenuItem'), function (b) {
            return { id: b.getAttribute('data-id'), text: b.textContent.replace(/\s+/g, ' ').trim() };
        }) : null;
    },
    ids: function () {
        return (window.__trr.rows() || []).map(function (r) {
            return r.id;
        });
    },
    afterRefresh: function (id) {
        const ids = window.__trr.ids();
        return ids.indexOf(id) > 0 && ids.indexOf(id) === ids.indexOf('refresh') + 1;
    },
    cardNamed: function (name) {
        return Array.prototype.slice.call(window.__trr.page().querySelectorAll('.card[data-id]')).filter(function (c) {
            return (c.textContent || '').indexOf(name) >= 0;
        })[0] || null;
    },
    menu: function (host) {
        host.querySelector('.itemAction[data-action="menu"]').click();
        return host.getAttribute('data-id');
    },
    closeSheet: function () {
        const open = window.__trr.sheet();
        if (!open) {
            return false;
        }

        history.back();
        return true;
    },
    // The rename dialog and its parts.
    dialog: function () {
        return document.querySelector('.dialogContainer .jftn-rename-panel');
    },
    q: function (selector) {
        const d = window.__trr.dialog();
        return d ? d.querySelector(selector) : null;
    },
    all: function (selector) {
        const d = window.__trr.dialog();
        return d ? Array.prototype.slice.call(d.querySelectorAll(selector)) : [];
    },
    text: function (selector) {
        const node = window.__trr.q(selector);
        return node ? node.textContent : null;
    },
    loaded: function () {
        return !!window.__trr.q('li.jftn-rename-track') || !!window.__trr.q('.jftn-rename-empty') || !!window.__trr.q('.jftn-rename-error');
    },
    row: function (position) {
        return window.__trr.q('li.jftn-rename-track[data-position="' + position + '"]');
    },
    // Every row as the dialog shows it.
    tracks: function () {
        return window.__trr.all('li.jftn-rename-track').map(function (li) {
            const pick = function (s) {
                const n = li.querySelector(s);
                return n ? n.textContent : null;
            };
            const input = li.querySelector('input.jftn-rename-name');
            const kind = li.querySelector('select.jftn-rename-kind');
            return {
                position: Number(li.getAttribute('data-position')),
                now: pick('.jftn-rename-now-text') || pick('.jftn-rename-now'),
                facts: pick('.jftn-rename-facts'),
                file: pick('.jftn-rename-file-name'),
                stale: pick('.jftn-rename-stale-text'),
                name: input ? input.value : null,
                kind: kind ? kind.value : null,
                reset: !!li.querySelector('.jftn-rename-reset')
            };
        });
    },
    // The where-to-save part: the choices and their state, and the hints.
    where: function () {
        const fs = window.__trr.q('fieldset.jftn-rename-where');
        if (!fs) {
            return null;
        }

        return {
            options: Array.prototype.map.call(fs.querySelectorAll('input[type=radio]'), function (r) {
                return { value: r.value, checked: r.checked, disabled: r.disabled, label: r.parentNode.textContent.trim() };
            }),
            hints: Array.prototype.map.call(fs.querySelectorAll('.jftn-hint'), function (h) {
                return h.textContent;
            }),
            refusals: Array.prototype.map.call(fs.querySelectorAll('.jftn-rename-refusal-list li'), function (li) {
                return li.getAttribute('data-code');
            })
        };
    },
    changes: function () {
        return window.__trr.all('li.jftn-rename-change').map(function (li) {
            return li.textContent;
        });
    },
    previewShown: function () {
        const p = window.__trr.q('.jftn-rename-preview');
        return !!p && !p.classList.contains('hide');
    },
    // Types into a row's name box as a person does (the value, then input).
    type: function (position, value) {
        const input = window.__trr.row(position).querySelector('input.jftn-rename-name');
        input.focus();
        input.value = value;
        input.dispatchEvent(new Event('input', { bubbles: true }));
        return input.value;
    },
    toast: function () {
        const toasts = document.querySelectorAll('.jftn-toast');
        return toasts.length ? toasts[toasts.length - 1].textContent : null;
    },
    // What the server says Jellyfin shows for an item's audio tracks now (jellyfin-web's own item request).
    audio: async function (itemId) {
        const item = await ApiClient.getItem(ApiClient.getCurrentUserId(), itemId);
        return (item.MediaStreams || []).filter(function (s) {
            return s.Type === 'Audio';
        }).map(function (s) {
            return s.DisplayTitle;
        });
    },
    // Clean-up before a run: forgets every kept name of these items, on every track the item has (GET
    // /Items/{id}/Tracks, then DELETE /Items/{id}/Tracks/{n} for each one with a name; a 404 is fine).
    forget: async function (itemIds) {
        const done = [];
        const headers = { Authorization: 'MediaBrowser Token="' + ApiClient.accessToken() + '"' };
        for (const id of itemIds) {
            const read = await fetch(ApiClient.getUrl('TrackNames/Items/' + id + '/Tracks'), { headers: headers });
            const tracks = read.ok ? ((await read.json()).Tracks || []) : [];
            const named = tracks.filter(function (t) {
                return !!t.Name;
            }).map(function (t) {
                return t.AudioPosition;
            });
            for (const n of named) {
                const r = await fetch(ApiClient.getUrl('TrackNames/Items/' + id + '/Tracks/' + n), { method: 'DELETE', headers: headers });
                if (r.status === 204) {
                    done.push(id + ':' + n);
                }
            }
        }

        return done;
    },
    // The dialog on screen: whether its header and the footer's buttons are inside the window, whether a click at
    // Save's centre reaches Save (nothing over it, not clipped), and whether the content between them scrolls.
    layout: function () {
        const d = window.__trr.dialog();
        if (!d) {
            return null;
        }

        const box = function (el) {
            const r = el.getBoundingClientRect();
            return { top: Math.round(r.top), bottom: Math.round(r.bottom), left: Math.round(r.left), right: Math.round(r.right) };
        };
        const inside = function (b) {
            return b.top >= 0 && b.left >= 0 && b.bottom <= window.innerHeight && b.right <= window.innerWidth;
        };
        const header = d.firstElementChild;
        const content = header.nextElementSibling;
        const save = d.querySelector('.jftn-rename-save');
        const cancel = d.querySelector('.jftn-rename-cancel');
        const s = box(save);
        const hit = document.elementFromPoint((s.left + s.right) / 2, (s.top + s.bottom) / 2);
        return {
            width: window.innerWidth,
            height: window.innerHeight,
            dialog: box(d),
            header: box(header),
            save: s,
            headerInside: inside(box(header)),
            saveInside: inside(s),
            cancelInside: inside(box(cancel)),
            saveHit: !!hit && save.contains(hit),
            scrolls: content.scrollHeight > content.clientHeight,
            scrollTop: content.scrollTop
        };
    },
    // The dialog's content scrolled to its end (the last track and where to save).
    scrollToEnd: function () {
        const content = window.__trr.dialog().firstElementChild.nextElementSibling;
        content.scrollTop = content.scrollHeight;
        return content.scrollTop;
    },
    // The player's audio sheet rows.
    playerAudio: function () {
        const sheet = window.__trr.sheet();
        return sheet ? Array.prototype.map.call(sheet.querySelectorAll('.actionSheetMenuItem'), function (b) {
            return b.textContent.replace(/\s+/g, ' ').trim();
        }) : null;
    }
};
