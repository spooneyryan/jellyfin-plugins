// Track Names' data for the item menu and the dialog: the entry's settings (EnableContextMenu, NamePattern), kept for
// the menu's synchronous when(ctx), and which items can be renamed, asked in batches and kept for a while; both come
// from GET /TrackNames/Items/Menu. Every route answers administrators only (RequiresElevation); a viewer's script never
// asks (kit.user.isAdmin() first), and the menu shows nothing to them.

const TR_ITEMS_ROUTE = KIT_BUILD.route + '/Items';
const TR_MENU_TTL_MS = 60 * 1000;
const TR_ELIGIBILITY_BATCH_MS = 50;
const TR_ELIGIBILITY_MAX_IDS = 100;
const TR_ELIGIBILITY_TTL_MS = 5 * 60 * 1000;

// The name pattern the Commentary button uses when the server's isn't known.
const TR_DEFAULT_PATTERN = 'Commentary with {people}';

// What a viewer, a signed-out page or a failed request leaves: the entry off.
const TR_NO_MENU = Object.freeze({ EnableContextMenu: false, NamePattern: TR_DEFAULT_PATTERN, Items: [] });

const trData = {
    user: null,
    menu: null,
    menuAt: 0,
    menuLoading: null,
    // id -> { at, eligible, code, reason }
    eligibility: {},
    // id -> [resolve], the ids waiting for the next batch or its answer
    waiting: {},
    queue: [],
    timer: null
};

// The settings known now (null until the first answer for this user).
function trMenuSettings() {
    return trData.user && trData.user === kit.user.id() ? trData.menu : null;
}

// Whether the item menu gets the entry: an administrator's, with EnableContextMenu on.
function trMenuOn() {
    const menu = trMenuSettings();
    return !!(menu && menu.EnableContextMenu);
}

// The Commentary button's pattern: the server's, else the default.
function trNamePattern() {
    const menu = trMenuSettings();
    return menu && typeof menu.NamePattern === 'string' && menu.NamePattern.trim() ? menu.NamePattern : TR_DEFAULT_PATTERN;
}

function trKeepMenu(user, menu) {
    if (kit.user.id() !== user || !menu || typeof menu !== 'object') {
        return;
    }

    trData.user = user;
    trData.menu = { EnableContextMenu: menu.EnableContextMenu === true, NamePattern: typeof menu.NamePattern === 'string' ? menu.NamePattern : TR_DEFAULT_PATTERN };
    trData.menuAt = Date.now();
}

// GET /TrackNames/Items/Menu without ids, at most once a minute unless forced; a viewer's page never asks.
function trLoadMenu(force) {
    const user = kit.user.id();
    if (!user) {
        return Promise.resolve(null);
    }

    if (!force && trData.user === user && trData.menu && Date.now() - trData.menuAt < TR_MENU_TTL_MS) {
        return Promise.resolve(trData.menu);
    }

    if (trData.menuLoading && trData.menuLoading.user === user) {
        return trData.menuLoading.promise;
    }

    const promise = kit.user.isAdmin().then(function (admin) {
        return admin ? kit.api('GET', TR_ITEMS_ROUTE + '/Menu') : TR_NO_MENU;
    }).then(function (menu) {
        return menu && typeof menu === 'object' ? menu : TR_NO_MENU;
    }, function (error) {
        // A failed request keeps what was known (the next viewshow asks again); with nothing known, the entry is off.
        // The console says why the entry is missing (kit.report writes the same failure once a minute at most).
        kit.report(error, 'Track Names menu');
        return trData.user === user && trData.menu ? trData.menu : TR_NO_MENU;
    }).then(function (menu) {
        if (trData.menuLoading && trData.menuLoading.promise === promise) {
            trData.menuLoading = null;
        }

        trKeepMenu(user, menu);
        return trMenuSettings() || TR_NO_MENU;
    });
    trData.menuLoading = { user: user, promise: promise };
    return promise;
}

// Another user (or none): nothing known is theirs.
function trForgetUser() {
    trData.user = null;
    trData.menu = null;
    trData.menuAt = 0;
    trData.menuLoading = null;
    trData.eligibility = {};
}

// The server's answer for an item while kept, else null.
function trEligibilityOf(id) {
    const known = id ? trData.eligibility[kit.id(id)] : null;
    if (!known || Date.now() - known.at > TR_ELIGIBILITY_TTL_MS) {
        return null;
    }

    return known;
}

function trRemember(dto) {
    if (!dto || !dto.ItemId) {
        return;
    }

    trData.eligibility[kit.id(dto.ItemId)] = {
        at: Date.now(),
        eligible: dto.Eligible === true,
        code: dto.Code || null,
        reason: dto.Reason || null
    };
}

// What the dialog learnt: an item whose tracks it read can be renamed when it has any; a 404 can't.
function trRememberTracks(id, tracks) {
    const inFile = (tracks && Array.isArray(tracks.Tracks) ? tracks.Tracks : []).filter(function (t) {
        return t.InFile !== false;
    });
    trRemember(inFile.length > 0 ? { ItemId: id, Eligible: true } : { ItemId: id, Eligible: false, Code: 'NoAudio' });
}

function trSettle(id, value) {
    const resolvers = trData.waiting[id] || [];
    delete trData.waiting[id];
    resolvers.forEach(function (resolve) {
        resolve(value);
    });
}

// GET /TrackNames/Items/Menu?ids=… for the queued ids: one request per 100, never one per card.
function trFlushEligibility() {
    trData.timer = null;
    const ids = trData.queue.splice(0, trData.queue.length);
    const user = kit.user.id();
    for (let start = 0; start < ids.length; start += TR_ELIGIBILITY_MAX_IDS) {
        const batch = ids.slice(start, start + TR_ELIGIBILITY_MAX_IDS);
        kit.api('GET', TR_ITEMS_ROUTE + '/Menu', { query: { ids: batch.join(',') } }).then(function (answer) {
            if (kit.user.id() !== user) {
                batch.forEach(function (id) {
                    trSettle(id, null);
                });
                return;
            }

            trKeepMenu(user, answer);
            (answer && Array.isArray(answer.Items) ? answer.Items : []).forEach(trRemember);
            batch.forEach(function (id) {
                trSettle(id, trEligibilityOf(id));
            });
        }, function (error) {
            // Not kept: the menu falls back to its synchronous rule and the dialog to the server's answer.
            kit.report(error, 'Track Names eligibility');
            batch.forEach(function (id) {
                trSettle(id, null);
            });
        });
    }
}

// The answers for these ids: kept ones at once, the others in the next batch (50 ms). Resolves { id: entry|null }.
function trLookupEligibility(ids) {
    const unique = [];
    (ids || []).forEach(function (id) {
        if (id && unique.indexOf(String(id)) < 0) {
            unique.push(String(id));
        }
    });
    return Promise.all(unique.map(function (id) {
        const known = trEligibilityOf(id);
        if (known) {
            return Promise.resolve(known);
        }

        return new Promise(function (resolve) {
            if (!trData.waiting[id]) {
                trData.waiting[id] = [];
                trData.queue.push(id);
            }

            trData.waiting[id].push(resolve);
            if (trData.timer === null) {
                trData.timer = setTimeout(trFlushEligibility, TR_ELIGIBILITY_BATCH_MS);
            }
        });
    })).then(function (values) {
        const result = {};
        unique.forEach(function (id, index) {
            result[id] = values[index];
        });
        return result;
    });
}

// The dialog's routes.
function trGetTracks(itemId) {
    return kit.api('GET', TR_ITEMS_ROUTE + '/' + encodeURIComponent(itemId) + '/Tracks');
}

function trSaveTracks(itemId, tracks) {
    return kit.api('POST', TR_ITEMS_ROUTE + '/' + encodeURIComponent(itemId) + '/Tracks', { body: { Tracks: tracks } });
}

// A file job (a write of names into the file): its state while it runs, and how it ended.
function trGetJob(jobId) {
    return kit.api('GET', KIT_BUILD.route + '/Jobs/' + encodeURIComponent(jobId));
}

function trResetTrack(itemId, audioPosition) {
    return kit.api('DELETE', TR_ITEMS_ROUTE + '/' + encodeURIComponent(itemId) + '/Tracks/' + encodeURIComponent(String(audioPosition)));
}

// The item as jellyfin-web reads it (its media streams' DisplayTitle: what every client shows now); null when it can't
// be read, and the dialog builds the line itself.
function trGetNativeItem(itemId) {
    return kit.api('GET', 'Items/' + encodeURIComponent(itemId), { query: { userId: kit.user.id() } }).then(null, function (error) {
        kit.report(error, 'Track Names item');
        return null;
    });
}
