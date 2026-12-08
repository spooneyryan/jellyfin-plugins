// Track Names' Dashboard page: the AdminScript module's shared words and helpers. The module is the kit (above) and
// these files, in name order; 90-mount.js declares mount(view, params). Every value from the server is written as text,
// through kit.h's text and textContent (a name in its own <bdi>, or kit.text.isolate inside a sentence), and no file
// touches the page until mount is called.

// The tabs, in their order. Review comes with the AI research (1.1) and says so.
const TR_TABS = [
    { name: 'Candidates', label: 'Candidates' },
    { name: 'Review', label: 'Review' },
    { name: 'History', label: 'History' },
    { name: 'Settings', label: 'Settings' }
];

// The page's own classes: jftn-page-<name>.
function trClass(name) {
    return KIT_BUILD.prefix + '-page-' + name;
}

// The kit's DOM builder under the page's own name for it.
const trEl = kit.h;

function trErrorText(error) {
    return (error && error.message) || 'Something went wrong. Reload the page to try again.';
}

// A server's sentence for the page: it may quote a title or a file's name, so it is set off as one isolated run
// (kit.text.isolate), as the rename dialog does, and a right-to-left title in it never reorders the words around it.
function trServerText(error) {
    return kit.text.isolate(trErrorText(error));
}

// A name from the library (a title, a track's name, a file's) in its own <bdi>, so its direction is its own.
function trName(text, className) {
    return trEl('bdi', { dir: 'auto', class: className || null, text: kit.text.clean(text) });
}

// The last part of a path, either slash: a file's name.
function trLeaf(path) {
    const parts = String(path || '').split(/[\\/]/);
    return parts[parts.length - 1] || '';
}

// Whether a failed request is worth asking again by itself: no answer, a timeout or a server error, not a refusal.
function trIsTransient(error) {
    const status = error && typeof error.status === 'number' ? error.status : 0;
    return status === 0 || status === 408 || status === 429 || status >= 500;
}

// A row's checkbox with its label. Enter toggles it too: a TV remote's OK sends Enter, which does nothing on a checkbox
// by itself. opts: { label (the accessible name), text (the visible words, optional), onChange(checked) }.
function trCheckbox(opts) {
    const input = trEl('input', { type: 'checkbox', class: trClass('check-input') });
    if (opts.label) {
        input.setAttribute('aria-label', opts.label);
    }

    input.addEventListener('change', function () {
        opts.onChange(input.checked);
    });
    input.addEventListener('keydown', function (e) {
        if (e.key === 'Enter') {
            e.preventDefault();
            input.checked = !input.checked;
            input.dispatchEvent(new Event('change', { bubbles: true }));
        }
    });
    const element = opts.text
        ? trEl('label', { class: trClass('check') }, [input, trEl('span', { text: opts.text })])
        : input;
    return { element: element, input: input };
}

// Previous, "1–50 of 123", Next: a list's page. onPage(step) gets -1 or 1. update(start, shown, total).
function trPager(idPrefix, onPage) {
    const previous = kit.button(kit.t('page.previous'), { onClick: function () { go(-1); } });
    const next = kit.button(kit.t('page.next'), { onClick: function () { go(1); } });
    previous.id = idPrefix + 'Previous';
    next.id = idPrefix + 'Next';
    const count = trEl('span', { id: idPrefix + 'Count', class: trClass('count'), 'aria-live': 'polite' });
    const element = trEl('div', { class: trClass('pager') }, [previous, count, next]);

    function go(step) {
        const button = step < 0 ? previous : next;
        if (button.getAttribute('aria-disabled') !== 'true') {
            onPage(step);
        }
    }

    return {
        element: element,
        previous: previous,
        next: next,
        update: function (start, shown, total, size) {
            const from = shown ? start + 1 : 0;
            const to = start + shown;
            count.textContent = kit.t('page.count', { from: from.toLocaleString(), to: to.toLocaleString(), total: Number(total || 0).toLocaleString() });
            previous.setAttribute('aria-disabled', start <= 0 ? 'true' : 'false');
            next.setAttribute('aria-disabled', to >= total ? 'true' : 'false');
            kit.setHidden(element, total <= size && start === 0);
        }
    };
}

// The server's users, by id (kit.id), for "who": Jellyfin's GET /Users. One directory a mount (a page opened again
// reads them again). names(ids) reads them once and keeps them, and again when a list names an id they don't have (a
// user added since; an id still unknown after that is a deleted user, "A former user", and isn't asked about again);
// forget() drops them, so a tab shown again names renamed users anew. A failed read answers no names and is tried again
// next time.
function trUserDirectory() {
    let promise = null;
    let unknown = {};

    function read() {
        const ask = kit.api('GET', 'Users').then(function (users) {
            const names = {};
            (Array.isArray(users) ? users : []).forEach(function (user) {
                if (user && user.Id) {
                    names[kit.id(user.Id)] = String(user.Name || '');
                }
            });
            return names;
        }, function () {
            if (promise === ask) {
                promise = null;
            }

            return null;
        });
        promise = ask;
        return ask;
    }

    return {
        names: function (ids) {
            return (promise || read()).then(function (names) {
                if (!names) {
                    return {};
                }

                const missing = (ids || []).filter(function (id) {
                    return !!id && !Object.prototype.hasOwnProperty.call(names, id) && !unknown[id];
                });
                if (!missing.length) {
                    return names;
                }

                missing.forEach(function (id) {
                    unknown[id] = true;
                });
                return read().then(function (again) {
                    return again || names;
                });
            });
        },
        forget: function () {
            promise = null;
            unknown = {};
        }
    };
}

// The tab a URL names (#/configurationpage?name=TrackNames&tab=settings), read once when the page mounts; the page
// never writes the URL.
function trTabFromParams(params) {
    const wanted = String((params && params.tab) || '').toLowerCase();
    const match = TR_TABS.filter(function (tab) {
        return tab.name.toLowerCase() === wanted;
    })[0];
    return match ? match.name : TR_TABS[0].name;
}
