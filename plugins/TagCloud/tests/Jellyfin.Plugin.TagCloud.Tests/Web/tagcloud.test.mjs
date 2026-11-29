// Tag Cloud's web client. ClientScriptTests runs it with the built ClientScript:
//   KIT_CLIENT_SCRIPT=<file> KIT_PREFIX=jftc node --test plugins/TagCloud/tests/Jellyfin.Plugin.TagCloud.Tests/Web/tagcloud.test.mjs
// The layout's cases pin how words are picked, sized, shaded and ordered. The packer runs over synthetic sprites, and in full through a fake
// canvas whose words are solid boxes, for the size mixing's measure. The script itself starts in
// the kit's fake page. The titles list's view and the picture card's place are pure (32-titles.js); the renderer's picture
// card runs in the fake page with the kit and the cloud's own files.
import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import vm from 'node:vm';
import { buildFromHtml, createPage, loadKit } from '../../../../../kit/web/tests/fake-dom.mjs';

const file = process.env.KIT_CLIENT_SCRIPT;
const skip = !file ? 'KIT_CLIENT_SCRIPT is not set' : false;
const source = skip ? '' : fs.readFileSync(file, 'utf8');

// The layout and the packer on their own: plain functions over plain data, evaluated without the page.
function loadPure(extra) {
    const read = (name) => fs.readFileSync(new URL('../../../Jellyfin.Plugin.TagCloud/Web/js/' + name, import.meta.url), 'utf8');
    const context = Object.assign({ performance, setTimeout, Math, WeakMap, Uint8Array, Uint32Array, Promise }, extra || {});
    vm.createContext(context);
    vm.runInContext(read('30-layout.js') + '\n' + read('32-titles.js') + '\n' + read('35-pack.js') + '\nthis.tcLayout = tcLayout; this.tcPack = tcPack; this.tcTitleView = tcTitleView;', context);
    return context;
}

const { tcLayout, tcPack, tcTitleView } = loadPure();

function word(text, weight, key) {
    return { key: key === undefined ? text : key, text: text, weight: weight };
}

function arrange(items, opts) {
    opts = opts || {};
    return tcLayout.arrange(items, opts.maxItems === undefined ? 100 : opts.maxItems, opts.min === undefined ? 1 : opts.min, opts.max === undefined ? 3 : opts.max, opts.scale || 'Linear', opts.order || 'ByWeight');
}

function find(placed, text) {
    return placed.filter((p) => p.item.text === text)[0];
}

test('the heaviest gets the largest size and the lightest the smallest', () => {
    const placed = arrange([word('a', 1), word('b', 5), word('c', 9)]);
    assert.equal(find(placed, 'c').fontSize, 3);
    assert.equal(find(placed, 'a').fontSize, 1);
    assert.equal(find(placed, 'b').fontSize, 2);
});

test('equal weights all sit at the midpoint', () => {
    const placed = arrange([word('a', 4), word('b', 4)]);
    placed.forEach((p) => {
        assert.equal(p.fontSize, 2);
        assert.equal(p.fraction, 0.5);
    });
});

test('tiers span one to five', () => {
    const placed = arrange(Array.from({ length: 11 }, (_, i) => word('w' + i, i)));
    assert.equal(Math.min(...placed.map((p) => p.tier)), 1);
    assert.equal(Math.max(...placed.map((p) => p.tier)), tcLayout.TIER_COUNT);
    assert.equal(find(placed, 'w10').tier, tcLayout.TIER_COUNT);
});

test('maxItems keeps the heaviest', () => {
    const placed = arrange([word('light', 1), word('heavy', 10), word('middle', 5)], { maxItems: 2 });
    assert.deepEqual(placed.map((p) => p.item.text), ['heavy', 'middle']);
});

test('duplicate keys keep the first, and blank text is dropped', () => {
    const placed = arrange([word('Alien', 3), word('Alien', 9), word(' ', 7), word('Ripley', 2, 'p1'), word('Ripley', 1, 'p2')]);
    assert.equal(placed.length, 3);
    assert.equal(find(placed, 'Alien').item.weight, 3);
    assert.equal(placed.filter((p) => p.item.text === 'Ripley').length, 2);
});

test('negative weights count as zero', () => {
    const placed = arrange([word('neg', -5), word('zero', 0), word('one', 1)]);
    assert.equal(find(placed, 'neg').fontSize, find(placed, 'zero').fontSize);
});

test('the square root and logarithmic scales lift the middle', () => {
    const items = [word('a', 0), word('b', 25), word('c', 100)];
    const middle = (scale) => find(arrange(items, { scale: scale }), 'b').fraction;
    assert.ok(Math.abs(middle('Linear') - 0.25) < 1e-3);
    assert.ok(Math.abs(middle('SquareRoot') - 0.5) < 1e-3);
    assert.ok(middle('Logarithmic') > middle('SquareRoot'));
});

test('centered puts the heaviest in the middle', () => {
    const placed = arrange(Array.from({ length: 9 }, (_, i) => word('w' + (i + 1), (i + 1) * (i + 1))), { order: 'Centered' });
    const heaviest = placed.findIndex((p) => p.item.text === 'w9');
    assert.ok(heaviest >= 3 && heaviest <= 5, String(heaviest));
    assert.equal(placed[0].tier, 1);
    assert.equal(placed[placed.length - 1].tier, 1);
});

test('the shuffle is stable across calls', () => {
    const items = Array.from({ length: 30 }, (_, i) => word('word' + i, i));
    const first = arrange(items, { order: 'Shuffled' }).map((p) => p.item.text);
    const second = arrange(items.slice().reverse(), { order: 'Shuffled' }).map((p) => p.item.text);
    assert.deepEqual(first, second);
    assert.notDeepEqual(first, items.map((i) => i.text));
});

test('alphabetical ignores case', () => {
    const placed = arrange([word('banana', 1), word('Apple', 2), word('cherry', 3)], { order: 'Alphabetical' });
    assert.deepEqual(placed.map((p) => p.item.text), ['Apple', 'banana', 'cherry']);
});

test('reversed font size bounds are put right', () => {
    const placed = tcLayout.arrange([word('a', 1), word('b', 2)], 10, 3, 1, 'Linear', 'ByWeight');
    assert.equal(placed[0].fontSize, 3);
    assert.equal(placed[1].fontSize, 1);
});

test('no input gives nothing', () => {
    assert.equal(tcLayout.arrange(null, 10, 1, 3, 'Linear', 'ByWeight').length, 0);
    assert.equal(arrange([]).length, 0);
    assert.equal(arrange([word('a', 1)], { maxItems: 0 }).length, 0);
});

test('the stable hash is FNV-1a over UTF-16 code units', () => {
    // 2166136261 (the offset basis) for "".
    assert.equal(tcLayout.stableHash(''), 2166136261);
    let hash = 2166136261n;
    for (const c of 'Horror') {
        hash = ((hash ^ BigInt(c.charCodeAt(0))) * 16777619n) % 4294967296n;
    }

    assert.equal(tcLayout.stableHash('Horror'), Number(hash));
});

test('colours: by word a stable pick, by weight the heaviest first, none keeps the tiers', () => {
    const placed = arrange([word('a', 1), word('b', 9)]);
    const colors = ['red', 'green', 'blue'];
    assert.equal(tcLayout.colorFor(find(placed, 'b'), colors, 'Weight'), 'red');
    assert.equal(tcLayout.colorFor(find(placed, 'a'), colors, 'Weight'), 'blue');
    assert.equal(tcLayout.colorFor(find(placed, 'a'), colors, 'Word'), colors[tcLayout.stableHash('a') % 3]);
    assert.equal(tcLayout.colorFor(find(placed, 'a'), [], 'Word'), null);
});

test('letter case', () => {
    assert.equal(tcLayout.displayText('Zombie', 'Upper'), 'ZOMBIE');
    assert.equal(tcLayout.displayText('Zombie', 'Lower'), 'zombie');
    assert.equal(tcLayout.displayText('Zombie', 'AsIs'), 'Zombie');
});

// ---- The packer -------------------------------------------------------------------------------------------------------

// A solid w x h sprite, as makeSprite builds one from a word whose ink fills its box.
function sprite(key, w, h) {
    const ww = (w + 31) >> 5;
    const bits = new Uint32Array(ww * h);
    for (let y = 0; y < h; y++) {
        for (let x = 0; x < w; x++) {
            bits[y * ww + (x >> 5)] |= 0x80000000 >>> (x & 31);
        }
    }

    return { key, w, h, ww, bits, ox: 1, oy: h - 2, gx: 0, gy: 0, gw: w, gh: h, area: w * h };
}

function overlaps(a, b) {
    return a.x < b.x + b.s.w && b.x < a.x + a.s.w && a.y < b.y + b.s.h && b.y < a.y + a.s.h;
}

test('the packer places every word without overlap, the same way for the same seed', async () => {
    const sprites = Array.from({ length: 60 }, (_, i) => sprite('w' + i, 20 + ((i * 37) % 90), 8 + ((i * 13) % 30)));
    const area = sprites.reduce((s, x) => s + x.area, 0);
    const h = Math.ceil(Math.sqrt(area * 3.2 / 2));
    const w = (Math.ceil(h * 2) + 31) & ~31;
    const ideal = { w: Math.sqrt(area / 2) * 2, h: Math.sqrt(area / 2) };
    const run = () => tcPack.place(sprites, w, h, ideal, tcPack.mulberry32(5), () => false);
    const first = await run();
    const second = await run();

    assert.equal(first.dropped, 0);
    assert.equal(first.placed.length, sprites.length);
    for (let i = 0; i < first.placed.length; i++) {
        for (let j = i + 1; j < first.placed.length; j++) {
            assert.ok(!overlaps(first.placed[i], first.placed[j]), first.placed[i].s.key + ' overlaps ' + first.placed[j].s.key);
        }
    }

    assert.deepEqual(second.placed.map((p) => [p.s.key, p.x, p.y]), first.placed.map((p) => [p.s.key, p.x, p.y]));
});

// A fake page in which a word's ink fills a box as wide as its text and as tall as its size, so the whole layout runs.
function fakeCanvasContext() {
    let font = '16px';
    let lastText = '';
    const sizeOf = () => parseFloat(/(\d+(\.\d+)?)px/.exec(font)[1]);
    return {
        set font(v) {
            font = v;
        },
        get font() {
            return font;
        },
        measureText(text) {
            lastText = text;
            const size = sizeOf();
            return { width: text.length * size * 0.6, actualBoundingBoxLeft: 0, actualBoundingBoxRight: Math.ceil(text.length * size * 0.6), actualBoundingBoxAscent: Math.ceil(size * 0.75), actualBoundingBoxDescent: Math.ceil(size * 0.2) };
        },
        clearRect() {},
        fillText() {},
        getImageData(x, y, w, h) {
            const data = new Uint8ClampedArray(w * h * 4);
            const size = sizeOf();
            const inkW = Math.ceil(lastText.length * size * 0.6);
            const inkH = Math.ceil(size * 0.95);
            for (let row = 1; row < Math.min(h - 1, inkH + 1); row++) {
                for (let col = 1; col < Math.min(w - 1, inkW + 1); col++) {
                    data[(row * w + col) * 4 + 3] = 255;
                }
            }

            return { data };
        }
    };
}

function fakeSvg(words) {
    const texts = words.map((w) => ({ size: w.size, textContent: w.text, getAttribute: (name) => (name === 'data-key' ? w.key : null) }));
    return { isConnected: true, querySelectorAll: () => texts };
}

function rankCorrelation(a, b) {
    const rank = (v) => {
        const order = v.map((x, i) => [x, i]).sort((p, q) => p[0] - q[0]);
        const r = new Array(v.length);
        order.forEach(([, i], k) => {
            r[i] = k;
        });
        return r;
    };
    const ra = rank(a);
    const rb = rank(b);
    const m = (a.length - 1) / 2;
    let num = 0;
    let da = 0;
    let db = 0;
    for (let i = 0; i < a.length; i++) {
        num += (ra[i] - m) * (rb[i] - m);
        da += (ra[i] - m) ** 2;
        db += (rb[i] - m) ** 2;
    }

    return num / Math.sqrt(da * db);
}

// Solid boxes leave gaps between big words that small ones fill anywhere, so the shapes here aren't letters: how evenly
// full mixing spreads the sizes was tuned on real glyphs (FULL_MIX; −0.82 unmixed, −0.03 mixed). What
// holds whatever the shapes: unmixed, the biggest tenth sits clearly nearer the middle than the smallest half, and
// mixing moves the biggest out.
test('size mixing: 0 keeps the heaviest in the middle, mixing moves them out', async () => {
    const pack = loadPure({
        document: { createElement: () => ({ width: 0, height: 0, getContext: () => fakeCanvasContext() }) },
        getComputedStyle: (el) => ({ fontStyle: 'normal', fontWeight: '400', fontSize: el.size + 'px', fontFamily: 'sans-serif' })
    }).tcPack;
    const words = Array.from({ length: 200 }, (_, i) => ({ key: 'k' + i, text: 'word' + (i % 9) + 'x'.repeat(i % 5), size: 8 + Math.round(60 * Math.pow((200 - i) / 200, 2)) }));
    const score = async (mix, seed) => {
        const result = await pack.layout(fakeSvg(words), { padX: 2, padY: 1, aspectRatio: 1.6, seed: seed, mix: mix });
        const cx = result.x + result.width / 2;
        const cy = result.y + result.height / 2;
        const size = {};
        words.forEach((w) => {
            size[w.key] = w.size;
        });
        const placed = result.words.map((w) => ({
            size: size[w.key],
            distance: Math.hypot((w.boxX + w.boxWidth / 2 - cx) / (result.width / 2), (w.boxY + w.boxHeight / 2 - cy) / (result.height / 2))
        })).sort((a, b) => b.size - a.size);
        const mean = (list) => list.reduce((s, p) => s + p.distance, 0) / list.length;
        return {
            placed: placed.length,
            big: mean(placed.slice(0, placed.length / 10)),
            small: mean(placed.slice(placed.length / 2)),
            rho: rankCorrelation(placed.map((p) => p.size), placed.map((p) => p.distance))
        };
    };

    for (const seed of [5, 6, 7]) {
        const none = await score(0, seed);
        const full = await score(1, seed);
        assert.equal(none.placed, words.length);
        assert.equal(full.placed, words.length);
        assert.ok(none.big < none.small - 0.15, 'seed ' + seed + ' unmixed: big ' + none.big + ', small ' + none.small);
        assert.ok(none.rho < 0, 'seed ' + seed + ' unmixed rho ' + none.rho);
        assert.ok(full.big > none.big + 0.1, 'seed ' + seed + ' mixed: big ' + full.big + ' (unmixed ' + none.big + ')');
    }
});

// Fully mixed, long names come late and find the middle full. Taking the first free spot put many out to the side on
// their own, and the cloud came out a good deal wider than its shape; they now go where they stick out of the oval least.
test('size mixing: long late words keep to the cloud\'s shape, not out to the side', async () => {
    const pack = loadPure({
        document: { createElement: () => ({ width: 0, height: 0, getContext: () => fakeCanvasContext() }) },
        getComputedStyle: (el) => ({ fontStyle: 'normal', fontWeight: '700', fontSize: el.size + 'px', fontFamily: 'sans-serif' })
    }).tcPack;
    const first = ['JOHN', 'MARY', 'GEORGE', 'LINNEA', 'CAMERON', 'DICK', 'WILLIAM', 'MICHELLE', 'ROBERT', 'KAREN'];
    const last = ['SMITH', 'MILLER', 'CARRADINE', 'QUIGLEY', 'MITCHELL', 'WILLIAMSON', 'HAUSER', 'BAUER', 'ROUNDTREE', 'KENNEDY'];
    const words = Array.from({ length: 200 }, (_, i) => ({ key: 'k' + i, text: first[(i * 7) % 10] + ' ' + last[(i * 3 + 1) % 10], size: 7 + Math.round(48 * Math.pow((200 - i) / 200, 2.2)) }));
    const ratio = 2.4;
    const shapes = [];
    for (const seed of [1, 2, 3, 4]) {
        const result = await pack.layout(fakeSvg(words), { padX: 2, padY: 1, aspectRatio: ratio, seed: seed, mix: 1 });
        assert.equal(result.words.length, words.length);
        shapes.push(result.width / result.height);
    }

    const mean = shapes.reduce((s, x) => s + x, 0) / shapes.length;
    assert.ok(mean < ratio * 1.04, 'fully mixed clouds came out ' + shapes.map((x) => x.toFixed(2)).join(', ') + ' wide for a shape of ' + ratio);
});

// ---- The script in the page -------------------------------------------------------------------------------------------

test('the client script starts in the page without errors', { skip }, async () => {
    const page = createPage();
    page.run(source, file);
    await page.advance(50);
    page.installApiClient({ userId: 'user-1', items: {} });
    await page.advance(100);
    assert.deepEqual(page.errors, []);
    assert.ok(page.context.__jfkit && page.context.__jfkit.jftc, 'window.__jfkit.jftc');
});

test('the page: when the server cannot say what it offers, Retry renders the page again', { skip }, async () => {
    const page = createPage();
    page.context.location.hash = '#/jftc-cloud';
    const island = page.element('script', { type: 'application/json', 'data-jftc-head': '', 'data-jftc-pages': '' });
    island.textContent = JSON.stringify({ pages: ['cloud'], off: [], mode: 'FallbackOnly', nav: true });
    page.document.head.append(island);
    page.context.LibraryMenu = { setTitle() {} };
    page.respond('GET', '/TagCloud/Pages/cloud', '<div class="jftc-page" data-jftc-page="cloud"></div>', 200, { contentType: 'text/html; charset=utf-8' });
    page.respond('GET', '/TagCloud/Capabilities', { title: 'Boom', detail: 'The index is not ready.', status: 503 }, 503);
    page.run(source, file);
    await page.advance(30);
    page.installApiClient({ userId: 'user-1', items: {} });
    await page.advance(60);
    const view = page.element('div', { id: 'fallbackPage', 'data-role': 'page', class: 'page', 'data-title': 'Page not found' });
    page.document.body.append(view);
    ['viewbeforeshow', 'pagebeforeshow', 'viewshow', 'pageshow'].forEach((type) => page.dispatch(view, type, { detail: { isRestored: false } }));
    await page.advance(200);
    const root = page.document.querySelector('#fallbackPage > [data-jftc-page="cloud"]');
    const notice = root.querySelector('.jftc-notice-error');
    assert.equal(notice.querySelector('.jftc-notice-text').textContent, 'The index is not ready.');
    const retry = notice.querySelector('.jftc-notice-action');
    assert.equal(retry.textContent, 'Retry');
    const asked = () => page.fetchLog.filter((r) => r.path === '/TagCloud/Capabilities').length;
    const before = asked();

    page.respond('GET', '/TagCloud/Capabilities', { Sources: [] });
    retry.click();
    await page.advance(200);

    assert.deepEqual(page.errors, []);
    assert.deepEqual(page.warnings, [], 'pressing Retry reports nothing');
    assert.equal(asked(), before + 1, 'Retry asks the server again');
    assert.equal(root.getAttribute('data-jftc-reason'), 'reload');
    assert.equal(root.querySelector('.jftc-notice-error'), null);
    assert.equal(root.querySelector('.jftc-notice-text').textContent, 'Every cloud is turned off by your server admin.');
});

// ---- The cloud page in the page -----------------------------------------------------------------------------------------
// The whole client script on the fallback route, over a scripted server: what the cloud shows, a word's titles, the states
// of a server that is counting, has failed or can't be reached, and the saved clouds.

const CAPS = { Sources: ['Tags', 'Genres'], MaxWordsLimit: 1000, WordStep: 25, TvMaxWordsDefault: 150, AllowSharedClouds: true, IsAdmin: false };
const WORDS = { Words: [{ Key: 'space', Text: 'Space', Count: 2 }, { Key: 'heist', Text: 'heist', Count: 1 }], WordCount: 2, TitleCount: 3, Narrow: [], Generation: 4 };
const SAVED = { Id: 'c1', Name: 'Heists', Shared: false, IsMine: true, OwnerName: 'me', CreatedUtc: '2026-11-01T00:00:00Z', UpdatedUtc: '2026-11-01T00:00:00Z', Source: 'Genres', Scope: 'Both', LibraryIds: [], NarrowKeys: [], Look: { Arrangement: 'Flow' } };

// The page at #/jftc-cloud with the hash parameters given, the server's answers (method, path, body, status) given first.
async function openCloud(query, answers, layout) {
    const page = createPage();
    if (layout) {
        page.document.documentElement.classList.add('layout-' + layout);
    }

    page.context.location.hash = '#/jftc-cloud' + (query ? '?' + query : '');
    // A flowing cloud: its words are plain elements, with no canvas to measure them. The fake page's style is a plain
    // object: the cloud sets its ink colour through setProperty.
    page.context.localStorage.setItem('jftc:look', JSON.stringify({ Arrangement: 'Flow' }));
    ['createElement', 'createElementNS'].filter((name) => typeof page.document[name] === 'function').forEach((name) => {
        const make = page.document[name].bind(page.document);
        page.document[name] = (...args) => {
            const node = make(...args);
            node.style.setProperty = function (property, value) {
                this[property] = value;
            };
            return node;
        };
    });
    const island = page.element('script', { type: 'application/json', 'data-jftc-head': '', 'data-jftc-pages': '' });
    island.textContent = JSON.stringify({ pages: ['cloud'], off: [], mode: 'FallbackOnly', nav: true });
    page.document.head.append(island);
    page.context.LibraryMenu = { setTitle() {} };
    page.respond('GET', '/TagCloud/Pages/cloud', '<div class="jftc-page" data-jftc-page="cloud"></div>', 200, { contentType: 'text/html; charset=utf-8' });
    page.respond('GET', '/TagCloud/Capabilities', CAPS);
    page.respond('GET', '/TagCloud/Libraries', [{ Id: 'lib-1', Name: 'Movies', TitleCount: 3 }]);
    page.respond('GET', '/TagCloud/Clouds', []);
    page.respond('GET', '/TagCloud/Words', WORDS);
    page.respond('GET', '/TagCloud/Titles', { Total: 2, Unfiltered: 2, Items: [{ Id: 'alien', Name: 'Alien', Year: 1979, Kind: 'Movie' }, { Id: 'aliens', Name: 'Aliens', Year: 1986, Kind: 'Movie' }] });
    (answers || []).forEach((a) => page.respond(a[0], a[1], a[2], a[3]));
    page.run(source, file);
    await page.advance(30);
    page.installApiClient({ userId: 'user-1', items: {} });
    await page.advance(60);
    const view = page.element('div', { id: 'fallbackPage', 'data-role': 'page', class: 'page', 'data-title': 'Page not found' });
    page.document.body.append(view);
    const history = page.context.history.length;
    ['viewbeforeshow', 'pagebeforeshow', 'viewshow', 'pageshow'].forEach((type) => page.dispatch(view, type, { detail: { isRestored: false } }));
    await page.advance(200);
    const root = page.document.querySelector('#fallbackPage > [data-jftc-page="cloud"]');
    const asked = (path) => page.fetchLog.filter((r) => r.path === '/TagCloud/' + path);
    return { page, root, history, asked, q: (selector) => root.querySelector(selector), all: (selector) => root.querySelectorAll(selector) };
}

function noticeText(node) {
    return node ? node.querySelector('.jftc-notice-text').textContent : null;
}

test('the cloud page: the words are drawn, and a click on one lists its titles', { skip }, async () => {
    const cloud = await openCloud('source=Tags&scope=Movies');

    const words = cloud.all('.jftc-flow-word');
    assert.deepEqual(Array.from(words).map((w) => w.textContent).sort(), ['Space', 'heist']);
    assert.equal(cloud.asked('Words')[0].query.source, 'Tags');
    assert.equal(cloud.q('.jftc-titles').textContent, '', 'no titles before a word is picked');

    Array.from(words).find((w) => w.textContent === 'Space').click();
    await cloud.page.advance(100);

    const titles = cloud.asked('Titles');
    assert.equal(titles.length, 1);
    assert.equal(titles[0].query.key, 'space');
    assert.equal(cloud.q('.jftc-titles-title').textContent, 'Space · 2 movies');
    assert.equal(cloud.all('.jftc-title-card').length, 2);
    assert.match(cloud.page.context.location.hash, /sel=space/);
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: the listed word\'s button adds it to the filters and takes it out again, the focus kept on it as the cloud reloads', { skip }, async () => {
    // The server narrows by what it is asked for, as GET /TagCloud/Words does.
    const narrowed = (e) => [].concat(e.query.narrow || []);
    const cloud = await openCloud('source=Tags&scope=Movies', [['GET', '/TagCloud/Words', (e) => Object.assign({}, WORDS, { Narrow: narrowed(e) })]]);
    Array.from(cloud.all('.jftc-flow-word')).find((w) => w.textContent === 'Space').click();
    await cloud.page.advance(100);

    let button = cloud.q('.jftc-titles .jftc-titles-narrow');
    assert.equal(button.tagName, 'BUTTON');
    assert.equal(button.textContent, 'Add to the filters');
    assert.equal(button.parentNode, cloud.q('.jftc-titles-title').parentNode, 'beside the heading');
    button.focus();
    button.click();
    await cloud.page.advance(100);
    assert.deepEqual(narrowed(cloud.asked('Words').at(-1)), ['space']);
    assert.deepEqual(Array.from(cloud.all('.jftc-narrowing .jftc-chip')).map((c) => c.textContent), ['Space ×']);
    button = cloud.q('.jftc-titles .jftc-titles-narrow');
    assert.equal(button.textContent, 'Remove from the filters');
    assert.equal(cloud.page.document.activeElement, button, 'the focus on the new button, not the page\'s body');

    button.click();
    await cloud.page.advance(100);
    assert.deepEqual(narrowed(cloud.asked('Words').at(-1)), []);
    assert.ok(cloud.q('.jftc-narrowing').classList.contains('hide'));
    button = cloud.q('.jftc-titles .jftc-titles-narrow');
    assert.equal(button.textContent, 'Add to the filters');
    assert.equal(cloud.page.document.activeElement, button);
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: the hint says what a word does on each device', { skip }, async () => {
    const hint = async (layout) => (await openCloud('source=Tags&scope=Movies', [], layout)).q('.jftc-summary').textContent.replace(/^.*\.\s(?=\S+ a word)/, '');
    assert.equal(await hint(null), 'Click a word to list its movies, hold it down to see them as a cloud, or right-click it to add it to the filters.');
    assert.equal(await hint('mobile'), 'Tap a word to list its movies, where you can add it to the filters, or hold it down to see them as a cloud.');
    assert.equal(await hint('tv'), 'Select a word to list its movies, where you can add it to the filters.');
});

test('the cloud page: while the index is counted it says so and asks again, less often each time', { skip }, async () => {
    const counting = { title: 'Service Unavailable', detail: 'The Tag Cloud is being counted (10 of 40 titles read). Try again in a moment.', status: 503 };
    const cloud = await openCloud('', [['GET', '/TagCloud/Words', counting, 503]]);

    assert.equal(noticeText(cloud.q('.jftc-status .jftc-notice-info')), counting.detail);
    assert.equal(cloud.q('.jftc-status .jftc-notice-action'), null, 'no Retry: it asks by itself');
    assert.equal(cloud.asked('Words').length, 1);
    await cloud.page.advance(3000);
    assert.equal(cloud.asked('Words').length, 2);
    await cloud.page.advance(3000);
    assert.equal(cloud.asked('Words').length, 2, 'the second wait is twice as long');
    await cloud.page.advance(3000);
    assert.equal(cloud.asked('Words').length, 3);

    cloud.page.respond('GET', '/TagCloud/Words', WORDS);
    await cloud.page.advance(12000);
    assert.equal(cloud.all('.jftc-flow-word').length, 2);
    assert.equal(cloud.q('.jftc-status').textContent, '');
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: a first count that failed says so, stops asking, and Retry asks again', { skip }, async () => {
    const failed = { title: 'Service Unavailable', detail: 'The Tag Cloud couldn\'t be counted. Ask your server\'s administrator.', status: 503, code: 'IndexFailed' };
    const cloud = await openCloud('', [['GET', '/TagCloud/Words', failed, 503]]);

    const notice = cloud.q('.jftc-status .jftc-notice-error');
    assert.equal(noticeText(notice), failed.detail);
    assert.doesNotMatch(cloud.root.textContent, /0 of 0/);
    await cloud.page.advance(60000);
    assert.equal(cloud.asked('Words').length, 1, 'no asking again by itself');

    cloud.page.respond('GET', '/TagCloud/Words', WORDS);
    notice.querySelector('.jftc-notice-action').click();
    await cloud.page.advance(100);
    assert.equal(cloud.asked('Words').length, 2);
    assert.equal(cloud.all('.jftc-flow-word').length, 2);
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: libraries or saved clouds that can\'t be read say so with a Retry, never "None yet"', { skip }, async () => {
    const broken = { title: 'Service Unavailable', detail: 'The data couldn\'t be read, so nothing can be changed right now. Ask your server\'s administrator.', status: 503 };
    const cloud = await openCloud('libs=lib-1', [['GET', '/TagCloud/Libraries', { title: 'Boom', status: 500 }, 500], ['GET', '/TagCloud/Clouds', broken, 503]]);

    const saved = cloud.q('.jftc-saved .jftc-notice-error');
    assert.equal(noticeText(saved), 'The saved clouds couldn\'t be read: ' + broken.detail);
    assert.equal(cloud.q('.jftc-saved-none'), null);
    const libraries = cloud.q('.jftc-toolbar .jftc-notice-error');
    assert.match(noticeText(libraries), /^The libraries couldn't be read: /);
    assert.equal(cloud.asked('Words')[0].query.libraryIds, 'lib-1', 'the library asked for is kept');

    cloud.page.respond('GET', '/TagCloud/Clouds', [SAVED]);
    cloud.page.respond('GET', '/TagCloud/Libraries', [{ Id: 'lib-1', Name: 'Movies', TitleCount: 3 }]);
    saved.querySelector('.jftc-notice-action').click();
    libraries.querySelector('.jftc-notice-action').click();
    await cloud.page.advance(100);
    assert.equal(cloud.q('.jftc-saved .jftc-notice-error'), null);
    assert.equal(cloud.q('.jftc-pill-open').textContent, 'Heists');
    assert.equal(cloud.q('.jftc-toolbar .jftc-notice-error'), null);
    assert.match(cloud.q('.jftc-toolbar').textContent, /Movies ×/);
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: with no saved clouds it says "None yet", and a link to one opens it without a history entry', { skip }, async () => {
    const none = await openCloud('');
    assert.match(none.q('.jftc-saved-none').textContent, /^None yet\./);

    const linked = await openCloud('cloud=c1', [['GET', '/TagCloud/Clouds', [SAVED]]]);
    assert.equal(linked.page.context.history.length, linked.history, 'Back leaves the page as it came');
    assert.ok(linked.q('.jftc-pill-current'), 'the cloud opened is marked');
    const asked = linked.asked('Words');
    assert.equal(asked.length, 1, 'its words are read once');
    assert.equal(asked[0].query.source, 'Genres');
    assert.equal(asked[0].query.scope, 'Both');
    assert.match(linked.page.context.location.hash, /cloud=c1/);

    linked.q('.jftc-pill-open').click();
    await linked.page.advance(100);
    assert.equal(linked.page.context.history.length, linked.history, 'opening the cloud shown changes nothing');
    assert.deepEqual(linked.page.errors, []);
});

test('the cloud page: Recount draws the cloud again once the count it asked for is done, not after a patch or a fixed wait', { skip }, async () => {
    const admin = Object.assign({}, CAPS, { IsAdmin: true });
    const cloud = await openCloud('', [['GET', '/TagCloud/Capabilities', admin], ['POST', '/TagCloud/Admin/Rebuild', { State: 'Ready', Generation: 4, BuildsStarted: 2, BuildsFinished: 2 }], ['GET', '/TagCloud/Admin/Status', { State: 'Ready', Generation: 4, BuildsStarted: 2, BuildsFinished: 2 }]]);
    const recount = Array.from(cloud.all('.jftc-card-actions button')).find((b) => b.textContent.indexOf('Recount') >= 0);
    assert.ok(recount, 'an admin has Recount');

    recount.click();
    await cloud.page.advance(3000);
    assert.equal(cloud.asked('Admin/Status').length, 1);

    // A patch publishes a newer generation before the count has started: still waiting.
    cloud.page.respond('GET', '/TagCloud/Admin/Status', { State: 'Ready', Generation: 5, BuildsStarted: 2, BuildsFinished: 2 });
    await cloud.page.advance(6000);
    assert.equal(cloud.asked('Words').length, 1, 'not after a patch');
    cloud.page.respond('GET', '/TagCloud/Admin/Status', { State: 'Building', Generation: 5, BuildsStarted: 3, BuildsFinished: 2 });
    await cloud.page.advance(12000);
    assert.equal(cloud.asked('Words').length, 1, 'not while it is counting');

    cloud.page.respond('GET', '/TagCloud/Admin/Status', { State: 'Ready', Generation: 6, BuildsStarted: 3, BuildsFinished: 3 });
    await cloud.page.advance(24000);
    assert.equal(cloud.asked('Words').length, 2, 'once the count asked for is over');
    const polls = cloud.asked('Admin/Status').length;
    await cloud.page.advance(60000);
    assert.equal(cloud.asked('Admin/Status').length, polls, 'and then no more');
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: a failed count is said once, by the cloud, not again for the libraries', { skip }, async () => {
    const failed = { title: 'Service Unavailable', detail: 'The Tag Cloud couldn\'t be counted. Ask your server\'s administrator.', status: 503, code: 'IndexFailed' };
    const cloud = await openCloud('', [['GET', '/TagCloud/Libraries', failed, 503], ['GET', '/TagCloud/Words', failed, 503]]);

    assert.equal(noticeText(cloud.q('.jftc-status .jftc-notice-error')), failed.detail);
    assert.equal(cloud.q('.jftc-toolbar .jftc-notice-error'), null, 'no second message in the toolbar');
    assert.equal(cloud.root.textContent.split(failed.detail).length, 2, 'the failure once on the page');

    // Once the words can be read, so can the libraries: they are read again without a Retry of their own.
    cloud.page.respond('GET', '/TagCloud/Words', WORDS);
    cloud.page.respond('GET', '/TagCloud/Libraries', [{ Id: 'lib-1', Name: 'Movies', TitleCount: 3 }]);
    cloud.q('.jftc-status .jftc-notice-action').click();
    await cloud.page.advance(100);
    assert.equal(cloud.asked('Libraries').length, 2);
    assert.equal(cloud.all('.jftc-flow-word').length, 2);
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: libraries that keep failing (not a 503) are asked for again only by their Retry, not at each move of the words slider', { skip }, async () => {
    const cloud = await openCloud('', [['GET', '/TagCloud/Libraries', { title: 'Boom', status: 500 }, 500]]);
    assert.match(noticeText(cloud.q('.jftc-toolbar .jftc-notice-error')), /^The libraries couldn't be read: /);
    const first = cloud.asked('Libraries').length;

    for (const value of ['25', '50', '75']) {
        const slider = cloud.q('.jftc-words');
        slider.value = value;
        cloud.page.dispatch(slider, 'input');
        await cloud.page.advance(400);
    }

    assert.equal(cloud.asked('Words').length, 4, 'each move read the words');
    assert.equal(cloud.asked('Libraries').length, first, 'and not the libraries');
    cloud.q('.jftc-toolbar .jftc-notice-action').click();
    await cloud.page.advance(100);
    assert.equal(cloud.asked('Libraries').length, first + 1, 'Retry asks again');
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: a Recount still not done after the page stops waiting says so above the cloud from before', { skip }, async () => {
    const admin = Object.assign({}, CAPS, { IsAdmin: true });
    const waiting = { State: 'Ready', Generation: 4, BuildsStarted: 2, BuildsFinished: 2 };
    const cloud = await openCloud('', [['GET', '/TagCloud/Capabilities', admin], ['POST', '/TagCloud/Admin/Rebuild', waiting], ['GET', '/TagCloud/Admin/Status', waiting]]);
    Array.from(cloud.all('.jftc-card-actions button')).find((b) => b.textContent.indexOf('Recount') >= 0).click();
    await cloud.page.advance(11 * 60 * 1000);

    assert.match(noticeText(cloud.q('.jftc-status .jftc-notice-info')), /^The library is still being counted, so this is the cloud from before\. Open this page again later/);
    assert.equal(cloud.all('.jftc-flow-word').length, 2, 'the cloud stays');
    const polls = cloud.asked('Admin/Status').length;
    await cloud.page.advance(120000);
    assert.equal(cloud.asked('Admin/Status').length, polls, 'no more asking');
    assert.deepEqual(cloud.page.errors, []);
});

test('the cloud page: Recount after a failed count stops as soon as the new count has failed too', { skip }, async () => {
    const admin = Object.assign({}, CAPS, { IsAdmin: true });
    const failed = { State: 'Failed', Generation: 4, BuildsStarted: 2, BuildsFinished: 2, LastError: 'database is locked' };
    const cloud = await openCloud('', [['GET', '/TagCloud/Capabilities', admin], ['POST', '/TagCloud/Admin/Rebuild', failed], ['GET', '/TagCloud/Admin/Status', failed]]);
    const recount = Array.from(cloud.all('.jftc-card-actions button')).find((b) => b.textContent.indexOf('Recount') >= 0);

    recount.click();
    await cloud.page.advance(3000);
    await cloud.page.advance(6000);
    assert.equal(cloud.asked('Admin/Status').length, 2, 'the old failure is not the new one');
    cloud.page.respond('GET', '/TagCloud/Admin/Status', Object.assign({}, failed, { BuildsStarted: 3, BuildsFinished: 3 }));
    await cloud.page.advance(12000);
    const polls = cloud.asked('Admin/Status').length;
    await cloud.page.advance(120000);
    assert.equal(cloud.asked('Admin/Status').length, polls, 'it stops at the new failure');
    assert.equal(cloud.asked('Words').length, 1);
    assert.deepEqual(cloud.page.errors, []);
});

// ---- A word's titles: the list's view --------------------------------------------------------------------------------

const MOVIES = { one: 'movie', many: 'movies' };

test('the titles view: a stored one is checked, unknown values go back to their defaults', () => {
    assert.deepEqual({ ...tcTitleView.normalize(null) }, { Sort: 'Name', Descending: false, MinResolution: 'Any', Unwatched: false });
    assert.deepEqual({ ...tcTitleView.normalize({ Sort: 'Rating', Descending: true, MinResolution: 'P4K', Unwatched: true }) }, { Sort: 'Rating', Descending: true, MinResolution: 'P4K', Unwatched: true });
    assert.deepEqual({ ...tcTitleView.normalize({ Sort: 'Popularity', Descending: 'yes', MinResolution: '8K', Unwatched: 1 }) }, { Sort: 'Name', Descending: false, MinResolution: 'Any', Unwatched: false });
    assert.deepEqual({ ...tcTitleView.normalize('garbage') }, { ...tcTitleView.normalize(null) });
});

test('the titles view: the request leaves the defaults out, and the resolution out but for movies', () => {
    const defaults = tcTitleView.normalize(null);
    assert.deepEqual({ ...tcTitleView.query(defaults, '  ', 'Movies') }, { sort: null, descending: null, q: null, minResolution: null, unwatched: null });
    const view = { Sort: 'DateAdded', Descending: true, MinResolution: 'P1080', Unwatched: true };
    assert.deepEqual({ ...tcTitleView.query(view, ' Amélie ', 'Movies') }, { sort: 'DateAdded', descending: 'true', q: 'Amélie', minResolution: 'P1080', unwatched: 'true' });
    assert.equal(tcTitleView.query(view, '', 'Shows').minResolution, null);
    assert.equal(tcTitleView.query(view, '', 'Both').minResolution, null);
    assert.equal(tcTitleView.query(defaults, 'x'.repeat(150), 'Movies').q.length, tcTitleView.MAX_QUERY);
});

test('the titles view: Reset shows only when something is changed', () => {
    const defaults = tcTitleView.normalize(null);
    assert.equal(tcTitleView.isDefault(defaults, '', 'Movies'), true);
    assert.equal(tcTitleView.isDefault(defaults, 'heat', 'Movies'), false);
    assert.equal(tcTitleView.isDefault({ ...defaults, Descending: true }, '', 'Movies'), false);
    assert.equal(tcTitleView.isDefault({ ...defaults, MinResolution: 'P720' }, '', 'Movies'), false);
    // The resolution doesn't apply to shows: kept for movies, it changes nothing there.
    assert.equal(tcTitleView.isDefault({ ...defaults, MinResolution: 'P720' }, '', 'Shows'), true);
});

test('the titles view: the direction says itself for the sort, and the count says how many the filters keep', () => {
    assert.deepEqual([tcTitleView.sortOf('Name').up, tcTitleView.sortOf('Name').down], ['A to Z', 'Z to A']);
    assert.deepEqual([tcTitleView.sortOf('ReleaseDate').up, tcTitleView.sortOf('ReleaseDate').down], ['Oldest first', 'Newest first']);
    assert.deepEqual([tcTitleView.sortOf('Rating').up, tcTitleView.sortOf('Rating').down], ['Lowest first', 'Highest first']);
    assert.equal(tcTitleView.sortOf('nonsense').value, 'Name');
    assert.equal(tcTitleView.countText(12, 12, MOVIES), '12 movies');
    assert.equal(tcTitleView.countText(3, 12, MOVIES), '3 of 12 movies');
    assert.equal(tcTitleView.countText(0, 1, MOVIES), '0 of 1 movie');
    assert.equal(tcTitleView.countText(1, 1, MOVIES), '1 movie');
});

test('the picture card goes right of the pointer, left of it near the edge, and stays in the window', () => {
    assert.deepEqual({ ...tcTitleView.peekPosition(100, 300, 170, 290, 1200, 800) }, { left: 118, top: 155 });
    // Too near the right edge: to the left of the pointer.
    assert.deepEqual({ ...tcTitleView.peekPosition(1100, 300, 170, 290, 1200, 800) }, { left: 912, top: 155 });
    // Near the top and the bottom: kept 8 px inside.
    assert.equal(tcTitleView.peekPosition(100, 20, 170, 290, 1200, 800).top, 8);
    assert.equal(tcTitleView.peekPosition(100, 790, 170, 290, 1200, 800).top, 800 - 290 - 8);
    // A window narrower than the card: its left edge stays in.
    assert.equal(tcTitleView.peekPosition(50, 300, 170, 290, 150, 800).left, 8);
});

// ---- The renderer's picture card, in the kit's fake page ---------------------------------------------------------------

function cloudPage() {
    const page = createPage();
    loadKit(page);
    const read = (name) => fs.readFileSync(new URL('../../../Jellyfin.Plugin.TagCloud/Web/js/' + name, import.meta.url), 'utf8');
    page.run("const kit = createKit({ prefix: 'jftc' }, '', {});\n" + ['20-api.js', '30-layout.js', '32-titles.js', '35-pack.js', '38-look.js', '40-cloud.js'].map(read).join('\n') +
        '\nglobalThis.__tc = { createTcCloud, TC_LOOK_DEFAULTS, TC_PEEK_MS, TC_HOLD_MS };', 'tagcloud-parts.js');
    // The fake page has no layout: every box is the card's size, and the window 1200 by 800.
    const proto = Object.getPrototypeOf(page.context.document.createElement('div'));
    proto.getBoundingClientRect = () => ({ left: 0, top: 0, width: 170, height: 290 });
    page.context.innerWidth = 1200;
    page.context.innerHeight = 800;
    return page;
}

function pointer(page, node, type, pointerType, x, y) {
    const event = new page.context.Event(type, { bubbles: type !== 'pointerenter' && type !== 'pointerleave' });
    event.pointerType = pointerType;
    event.clientX = x;
    event.clientY = y;
    event.button = 0;
    node.dispatchEvent(event);
}

async function drawnCloud(page, peek) {
    const { createTcCloud, TC_LOOK_DEFAULTS } = page.context.__tc;
    const view = createTcCloud({ label: 'Test' });
    // The fake page's style is a plain object: the cloud sets its ink colour through setProperty.
    view.element.style.setProperty = function (name, value) {
        this[name] = value;
    };
    page.context.document.body.append(view.element);
    const look = Object.assign({}, TC_LOOK_DEFAULTS, { Arrangement: 'Flow' });
    view.update({
        items: [{ key: 'weaver', text: 'Sigourney Weaver', weight: 2 }, { key: 'pacino', text: 'Al Pacino', weight: 1 }],
        look: look,
        title: (item) => item.text + ': ' + item.weight,
        onSelect: () => {},
        peek: peek
    });
    await page.advance(10);
    return { view, words: page.context.document.querySelectorAll('.jftc-flow-word') };
}

test('resting the mouse on a word shows its picture card, without the word\'s tooltip, until it leaves', async () => {
    const page = cloudPage();
    const asked = [];
    const { words } = await drawnCloud(page, (item) => {
        asked.push(item.key);
        return { name: item.text, detail: item.weight + ' movies', imageUrl: 'http://127.0.0.1/Items/p/Images/Primary?tag=t', icon: 'person' };
    });
    const doc = page.context.document;
    const word = Array.from(words).filter((w) => w.getAttribute('data-key') === 'weaver')[0];
    assert.equal(word.getAttribute('title'), 'Sigourney Weaver: 2');

    pointer(page, word, 'pointerenter', 'mouse', 100, 300);
    await page.advance(page.context.__tc.TC_PEEK_MS - 10);
    assert.equal(doc.querySelector('.jftc-peek'), null, 'not before the pause');
    await page.advance(20);
    const card = doc.querySelector('.jftc-peek');
    assert.ok(card, 'the card shows');
    assert.deepEqual(asked, ['weaver']);
    assert.equal(card.getAttribute('aria-hidden'), 'true');
    assert.equal(card.querySelector('.jftc-peek-name').textContent, 'Sigourney Weaver');
    assert.equal(card.querySelector('.jftc-peek-detail').textContent, '2 movies');
    assert.equal(card.querySelector('img').getAttribute('src'), 'http://127.0.0.1/Items/p/Images/Primary?tag=t');
    assert.equal(card.style.left, '118px');
    assert.equal(word.getAttribute('title'), null, 'the native tooltip is set aside');

    pointer(page, word, 'pointerleave', 'mouse', 400, 300);
    assert.equal(doc.querySelector('.jftc-peek'), null, 'gone on leave');
    assert.equal(word.getAttribute('title'), 'Sigourney Weaver: 2');

    // A scroll, or a press, puts it away too.
    pointer(page, word, 'pointerenter', 'mouse', 100, 300);
    await page.advance(400);
    assert.ok(doc.querySelector('.jftc-peek'));
    page.context.dispatchEvent(new page.context.Event('scroll'));
    assert.equal(doc.querySelector('.jftc-peek'), null, 'gone on scroll');
    pointer(page, word, 'pointerleave', 'mouse', 400, 300);
    pointer(page, word, 'pointerenter', 'mouse', 100, 300);
    await page.advance(400);
    pointer(page, word, 'pointerdown', 'mouse', 100, 300);
    assert.equal(doc.querySelector('.jftc-peek'), null, 'gone on a press');
    assert.equal(word.getAttribute('title'), 'Sigourney Weaver: 2');
    assert.deepEqual(page.errors, []);
});

test('the picture card: never for touch or pen, never without peek, and an icon without a picture', async () => {
    const page = cloudPage();
    const { words } = await drawnCloud(page, (item) => ({ name: item.text, imageUrl: null, icon: 'person' }));
    const doc = page.context.document;

    for (const kind of ['touch', 'pen']) {
        pointer(page, words[1], 'pointerenter', kind, 100, 300);
        await page.advance(500);
        assert.equal(doc.querySelector('.jftc-peek'), null, kind);
        pointer(page, words[1], 'pointerleave', kind, 100, 300);
    }

    pointer(page, words[1], 'pointerenter', 'mouse', 100, 300);
    // Moving on before the pause shows nothing.
    pointer(page, words[1], 'pointerleave', 'mouse', 100, 300);
    await page.advance(500);
    assert.equal(doc.querySelector('.jftc-peek'), null);

    pointer(page, words[1], 'pointerenter', 'mouse', 100, 300);
    await page.advance(500);
    const card = doc.querySelector('.jftc-peek');
    assert.ok(card.querySelector('.jftc-peek-icon'), 'an icon in place of the picture');
    assert.equal(card.querySelector('.jftc-peek-detail'), null);

    const plain = cloudPage();
    const drawn = await drawnCloud(plain, null);
    pointer(plain, drawn.words[0], 'pointerenter', 'mouse', 100, 300);
    await plain.advance(500);
    assert.equal(plain.context.document.querySelector('.jftc-peek'), null, 'no peek, no card');
});

test('a long press of a finger or a pen is only a hold: its contextmenu, before or after the hold, neither narrows nor stops it, and opens no menu, and its release clicks nothing; a mouse right-click and the menu key still narrow', async () => {
    const page = cloudPage();
    const { createTcCloud, TC_LOOK_DEFAULTS, TC_HOLD_MS } = page.context.__tc;
    const view = createTcCloud({ label: 'Test' });
    view.element.style.setProperty = function (name, value) {
        this[name] = value;
    };
    page.context.document.body.append(view.element);
    const calls = [];
    view.update({
        items: [{ key: 'weaver', text: 'Sigourney Weaver', weight: 2 }],
        look: Object.assign({}, TC_LOOK_DEFAULTS, { Arrangement: 'Flow' }),
        onSelect: (key) => calls.push('select ' + key),
        onHold: (item) => calls.push('hold ' + item.key),
        onNarrow: (item) => calls.push('narrow ' + item.key)
    });
    await page.advance(10);
    const word = page.context.document.querySelector('.jftc-flow-word');
    const menu = () => {
        const event = new page.context.Event('contextmenu', { bubbles: true, cancelable: true });
        word.dispatchEvent(event);
        return event.defaultPrevented;
    };

    for (const kind of ['touch', 'pen']) {
        // contextmenu before the hold's time (Android raises it at about 400 to 500 ms).
        calls.length = 0;
        pointer(page, word, 'pointerdown', kind, 100, 300);
        await page.advance(TC_HOLD_MS - 50);
        assert.equal(menu(), true, kind + ': no browser menu');
        await page.advance(100);
        pointer(page, word, 'pointerup', kind, 100, 300);
        word.click();
        assert.deepEqual(calls, ['hold weaver'], kind + ': contextmenu first, then the hold alone');

        // contextmenu after the hold.
        calls.length = 0;
        pointer(page, word, 'pointerdown', kind, 100, 300);
        await page.advance(TC_HOLD_MS + 50);
        assert.equal(menu(), true, kind + ': no browser menu');
        pointer(page, word, 'pointerup', kind, 100, 300);
        word.click();
        assert.deepEqual(calls, ['hold weaver'], kind + ': the hold, then contextmenu: nothing more');
    }

    // The release's click lands on what the hold opened under the finger (the titles' cloud): it ends the hold and
    // opens nothing; a later tap there is a click again.
    const under = page.context.document.createElement('button');
    page.context.document.body.append(under);
    let opened = 0;
    under.addEventListener('click', () => opened++);
    calls.length = 0;
    pointer(page, word, 'pointerdown', 'touch', 100, 300);
    await page.advance(TC_HOLD_MS + 50);
    pointer(page, word, 'pointerup', 'touch', 100, 300);
    under.click();
    assert.equal(opened, 0, 'the release\'s click is the hold\'s');
    assert.deepEqual(calls, ['hold weaver']);
    await page.advance(1000);
    under.click();
    assert.equal(opened, 1, 'a tap afterwards is a click');
    // Released without a click (the browser sends none after a long press): a tap after the wait is a click.
    pointer(page, word, 'pointerdown', 'touch', 100, 300);
    await page.advance(TC_HOLD_MS + 50);
    pointer(page, word, 'pointerup', 'touch', 100, 300);
    await page.advance(600);
    under.click();
    assert.equal(opened, 2);
    under.remove();

    // A tap is still a click.
    calls.length = 0;
    pointer(page, word, 'pointerdown', 'touch', 100, 300);
    await page.advance(100);
    pointer(page, word, 'pointerup', 'touch', 100, 300);
    word.click();
    assert.deepEqual(calls, ['select weaver']);

    // A mouse's right button: no hold, and contextmenu narrows.
    calls.length = 0;
    const right = new page.context.Event('pointerdown', { bubbles: true });
    right.pointerType = 'mouse';
    right.button = 2;
    word.dispatchEvent(right);
    assert.equal(menu(), true);
    await page.advance(TC_HOLD_MS + 50);
    assert.deepEqual(calls, ['narrow weaver']);

    // The keyboard's menu key, after a finger had pressed the word: its keydown narrows, and so does a contextmenu
    // that no pointer raised.
    calls.length = 0;
    pointer(page, word, 'pointerdown', 'touch', 100, 300);
    pointer(page, word, 'pointerup', 'touch', 100, 300);
    word.click();
    calls.length = 0;
    const key = new page.context.Event('keydown', { bubbles: true, cancelable: true });
    key.key = 'ContextMenu';
    word.dispatchEvent(key);
    assert.equal(key.defaultPrevented, true);
    assert.equal(menu(), true);
    assert.deepEqual(calls, ['narrow weaver', 'narrow weaver']);
    assert.deepEqual(page.errors, []);
    view.destroy();
});

// ---- The settings page ------------------------------------------------------------------------------------------------
// Configuration/configPage.html built from its real markup in the kit's fake page, with its inline script: the settings
// are read into the form before Save works, and a read or a save that fails says why in the form.

const configHtml = fs.readFileSync(new URL('../../../Jellyfin.Plugin.TagCloud/Configuration/configPage.html', import.meta.url), 'utf8');
const configScript = /<script type="text\/javascript">([\s\S]*?)<\/script>/.exec(configHtml)[1];

async function openSettings(server) {
    const page = createPage();
    const root = buildFromHtml(page, configHtml, 'TagCloudConfigPage');
    page.document.body.append(root);
    page.context.Dashboard = { showLoadingMsg() {}, hideLoadingMsg() {}, processPluginConfigurationUpdateResult() {} };
    page.context.ApiClient = {
        getUrl: (path) => 'http://127.0.0.1:8112/' + path,
        getJSON: (url) => {
            if (String(url).endsWith('/Admin/Status')) {
                server.statusReads++;
                return Promise.resolve(server.status);
            }

            return Promise.resolve(server.diagnostics);
        },
        ajax: () => (server.failures.rebuild ? Promise.reject(server.failures.rebuild) : Promise.resolve(server.rebuild)),
        // As jellyfin-web's ApiClient rejects: the Response of a refusal, or an Error when the server can't be reached.
        getPluginConfiguration: () => (server.failures.load ? Promise.reject(server.failures.load) : Promise.resolve(JSON.parse(JSON.stringify(server.config)))),
        updatePluginConfiguration: (id, updated) => {
            if (server.failures.save) {
                return Promise.reject(server.failures.save);
            }

            server.saved.push(JSON.parse(JSON.stringify(updated)));
            server.config = JSON.parse(JSON.stringify(updated));
            return Promise.resolve({});
        }
    };
    page.run(configScript, 'configPage.html');
    const q = (selector) => root.querySelector(selector);
    const settle = async () => {
        for (let i = 0; i < 4; i++) {
            await page.flush();
        }
    };
    const view = {
        page,
        q,
        settle,
        show: async () => {
            page.dispatch(root, 'pageshow');
            await settle();
        },
        submit: async () => {
            page.dispatch(q('#TagCloudConfigForm'), 'submit', { cancelable: true });
            await settle();
        },
        click: async (node) => {
            node.click();
            await settle();
        }
    };
    await view.show();
    return view;
}

function tagCloudSettings() {
    const config = {
        EnableWebUi: true, EnableTagCloudPage: true, ShowFallbackNav: true, RegisterPluginPages: true, ReportWebAnchorProblems: true, EnableTags: true, EnableGenres: true,
        EnableActors: true, EnableDirectors: true, EnableWriters: true, EnableStudios: true, AllowSharedClouds: true,
        MaxWordsLimit: 500, TvMaxWordsDefault: 100, FullRebuildAfterChanges: 200, SnapshotsToKeep: 7, PageHostMode: 'Auto', NotOnThePage: 'kept'
    };
    return {
        config,
        failures: { load: null, save: null, rebuild: null },
        saved: [],
        status: { State: 'NotBuilt' },
        statusReads: 0,
        rebuild: { State: 'Building', Done: 0, Total: 10 },
        diagnostics: {}
    };
}

test('the settings page: settings that could not be loaded say why, Save is off and writes nothing; Try again reads them, and Save works', async () => {
    const server = tagCloudSettings();
    const before = JSON.parse(JSON.stringify(server.config));
    server.failures.load = { status: 503, json: () => Promise.resolve({ title: 'Service Unavailable', detail: 'The server is <starting> up.' }) };
    const view = await openSettings(server);
    const form = view.q('#TagCloudConfigForm');
    const save = form.querySelector('button[type="submit"]');
    const problem = () => view.q('#tagCloudSettingsProblem');

    assert.equal(problem().getAttribute('role'), 'alert');
    assert.match(problem().textContent, /^The settings couldn't be loaded, so they can't be saved yet\. The server is <starting> up\. /);
    assert.equal(problem().querySelectorAll('starting').length, 0, 'the server\'s sentence is text');
    assert.equal(form.firstElementChild, problem(), 'at the top of the form');
    assert.equal(save.disabled, true);
    assert.equal(save.hasAttribute('disabled'), true);
    assert.ok(!view.q('#EnableWebUi').checked, 'the form was never filled');

    // A submit all the same (Enter in a field): nothing is written, so the blank form never switches the clouds off.
    await view.submit();
    assert.deepEqual(server.saved, []);
    assert.deepEqual(server.config, before);

    server.failures.load = new TypeError('Failed to fetch');
    await view.click(problem().querySelector('button'));
    assert.match(problem().textContent, /can't be saved yet\. The server could not be reached\. /);
    server.failures.load = { status: 500 };
    await view.click(problem().querySelector('button'));
    assert.match(problem().textContent, /can't be saved yet\. The server returned an error \(500\)\. /);
    assert.equal(save.disabled, true);

    server.failures.load = null;
    assert.equal(problem().querySelector('button').textContent, 'Try again');
    await view.click(problem().querySelector('button'));
    assert.equal(problem(), null);
    assert.equal(save.disabled, false);
    assert.equal(save.hasAttribute('disabled'), false);
    assert.equal(view.q('#EnableWebUi').checked, true);
    await view.submit();
    assert.deepEqual(server.saved, [before], 'once loaded, Save writes the settings as they are');
    assert.deepEqual(view.page.errors, []);
});

test('the settings page: shown again when the settings can no longer be loaded, Save goes off until they are read', async () => {
    const server = tagCloudSettings();
    const view = await openSettings(server);
    const save = view.q('#TagCloudConfigForm').querySelector('button[type="submit"]');
    assert.equal(save.disabled, false);

    server.failures.load = { status: 401, json: () => Promise.resolve({ title: 'Unauthorized' }) };
    await view.show();
    assert.equal(save.disabled, true);
    assert.match(view.q('#tagCloudSettingsProblem').textContent, /can't be saved yet\. Unauthorized /);
    await view.submit();
    assert.deepEqual(server.saved, []);
});

test('the settings page: a save that fails says why above Save, and a count that can\'t be started says why in the status', async () => {
    const server = tagCloudSettings();
    const view = await openSettings(server);
    const save = view.q('#TagCloudConfigForm').querySelector('button[type="submit"]');
    view.q('#EnableTags').checked = false;

    server.failures.save = { status: 400, json: () => Promise.resolve({ title: 'Bad Request', detail: 'The settings were refused.' }) };
    await view.submit();
    const problem = view.q('#tagCloudSettingsProblem');
    assert.equal(problem.getAttribute('role'), 'alert');
    assert.equal(problem.textContent, 'Nothing was saved. The settings were refused.');
    assert.equal(problem.nextElementSibling, save, 'right above Save');
    assert.deepEqual(server.saved, []);

    server.failures.save = null;
    await view.submit();
    assert.equal(server.saved.length, 1);
    assert.equal(server.saved[0].EnableTags, false);
    assert.equal(server.saved[0].NotOnThePage, 'kept');
    assert.equal(view.q('#tagCloudSettingsProblem'), null);

    server.failures.rebuild = new TypeError('Failed to fetch');
    await view.click(view.q('#tagCloudRebuild'));
    assert.equal(view.q('#tagCloudStatus').textContent, 'The count couldn\'t be started. The server could not be reached.');
    assert.deepEqual(view.page.errors, []);
});

test('the settings page: a saved-clouds store that can\'t be used says so, and Count again follows the count until it is done', async () => {
    const server = tagCloudSettings();
    const message = 'The data file couldn\'t be read. To go on, stop the server, put a readable copy of clouds.json back, and start the server again.';
    server.diagnostics = { Store: { Status: 'ReadOnlyDataUnreadable', ReadOnly: true, Message: message } };
    const ready = { State: 'Ready', Generation: 3, BuiltUtc: '2026-11-20T10:00:00Z', Titles: 5, Words: { Tags: 9 }, BuildMilliseconds: 40, PeoplePath: 'Database', PeopleMilliseconds: 5, BuildsStarted: 1, BuildsFinished: 1 };
    server.status = ready;
    const view = await openSettings(server);
    const store = view.q('#tagCloudStoreStatus');
    const status = () => view.q('#tagCloudStatus').textContent;

    assert.equal(store.hidden, false);
    assert.equal(store.getAttribute('role'), 'alert');
    assert.equal(store.textContent, 'Saved clouds: ' + message + ' Until then the saved clouds can\'t be opened or changed.');
    assert.match(status(), /^5 titles, counted /);

    // The count is asked for while the old index is still the one shown: the page waits for it, through a patch of the
    // index that comes first, then follows it.
    server.rebuild = ready;
    await view.click(view.q('#tagCloudRebuild'));
    assert.match(status(), /^Counting the library again: waiting for the count to start\. 5 titles/);
    server.status = Object.assign({}, ready, { Generation: 4, Patched: 1 });
    await view.page.advance(2000);
    assert.match(status(), /^Counting the library again: waiting for the count to start\. 5 titles/);
    server.status = { State: 'Building', Done: 0, Total: 0, Generation: 4, BuildsStarted: 2, BuildsFinished: 1 };
    await view.page.advance(2000);
    assert.equal(status(), 'Counting: reading the titles.');
    server.status = { State: 'Building', Done: 2, Total: 5, Generation: 4, BuildsStarted: 2, BuildsFinished: 1 };
    await view.page.advance(2000);
    assert.equal(status(), 'Counting: 2 of 5 titles read.');
    server.status = { State: 'Building', Done: 5, Total: 5, Generation: 4, BuildsStarted: 2, BuildsFinished: 1 };
    await view.page.advance(2000);
    assert.equal(status(), 'Counting: 5 titles read, now their credits.');

    server.diagnostics = { Store: { Status: 'Ok', ReadOnly: false, Message: null } };
    server.status = Object.assign({}, ready, { Generation: 5, BuildsStarted: 2, BuildsFinished: 2 });
    await view.page.advance(2000);
    assert.match(status(), /^5 titles, counted /);
    assert.equal(store.hidden, true, 'the store is read again once the count is done');
    const reads = server.statusReads;
    await view.page.advance(20000);
    assert.equal(server.statusReads, reads, 'and the status no longer');
    assert.deepEqual(view.page.errors, []);
});

test('the settings page: a saved-clouds entry Diagnostics couldn\'t describe says it couldn\'t be read, never "undefined"', async () => {
    const server = tagCloudSettings();
    server.diagnostics = { Store: { FailedEntry: true, Error: 'The data file is locked.' } };
    server.status = { State: 'Ready', Generation: 3, BuiltUtc: '2026-11-20T10:00:00Z', Titles: 5, Words: { Tags: 9 }, BuildMilliseconds: 40, PeoplePath: 'Database', PeopleMilliseconds: 5, BuildsStarted: 1, BuildsFinished: 1 };
    const view = await openSettings(server);
    const store = view.q('#tagCloudStoreStatus');

    assert.equal(store.hidden, false);
    assert.equal(store.textContent, 'Saved clouds: their state couldn\'t be read (The data file is locked.). Reload the page; if it stays like this, the server log has the details.');
    assert.doesNotMatch(store.textContent, /undefined/);

    server.diagnostics = { Store: { FailedEntry: true } };
    await view.click(view.q('#tagCloudRebuild'));
    server.status = Object.assign({}, server.status, { BuildsStarted: 2, BuildsFinished: 2, Generation: 4 });
    await view.page.advance(2000);
    assert.equal(store.textContent, 'Saved clouds: their state couldn\'t be read. Reload the page; if it stays like this, the server log has the details.');
    assert.deepEqual(view.page.errors, []);
});

test('the settings page: Count again after a failed count stops at the new failure, even one it never saw running', async () => {
    const server = tagCloudSettings();
    const failed = { State: 'Failed', LastError: 'database is locked', BuildsStarted: 2, BuildsFinished: 2 };
    server.status = failed;
    const view = await openSettings(server);
    const status = () => view.q('#tagCloudStatus').textContent;

    server.rebuild = failed;
    await view.click(view.q('#tagCloudRebuild'));
    assert.equal(status(), 'Counting the library again: waiting for the count to start.');
    server.status = Object.assign({}, failed, { LastError: 'database is still locked', BuildsStarted: 3, BuildsFinished: 3 });
    await view.page.advance(2000);
    assert.equal(status(), 'The last count failed: database is still locked.');
    const reads = server.statusReads;
    await view.page.advance(20000);
    assert.equal(server.statusReads, reads, 'and the status is read no more');
    assert.deepEqual(view.page.errors, []);
});

test('the settings page: Count again still not started when the page stops waiting says so, until a status shows it over', async () => {
    const server = tagCloudSettings();
    const ready = { State: 'Ready', Generation: 3, BuiltUtc: '2026-11-20T10:00:00Z', Titles: 5, Words: { Tags: 9 }, BuildMilliseconds: 40, BuildsStarted: 1, BuildsFinished: 1 };
    server.status = ready;
    server.rebuild = ready;
    const view = await openSettings(server);
    const status = () => view.q('#tagCloudStatus').textContent;

    await view.click(view.q('#tagCloudRebuild'));
    await view.page.advance(11 * 60 * 1000);
    assert.match(status(), /^The count asked for hasn't started or finished yet; it goes on in the background\. Open this page again later to see its result\. 5 titles/);
    const reads = server.statusReads;
    await view.page.advance(60000);
    assert.equal(server.statusReads, reads, 'the status is read no more');

    server.status = Object.assign({}, ready, { Generation: 4, BuildsStarted: 2, BuildsFinished: 2 });
    await view.show();
    assert.match(status(), /^5 titles, counted /, 'shown again once the count is over: no message');
    assert.deepEqual(view.page.errors, []);
});

test('the settings page: an error in its own script is told apart from a server that can\'t be reached', async () => {
    const server = tagCloudSettings();
    const view = await openSettings(server);
    const problem = () => view.q('#tagCloudSettingsProblem');
    const save = view.q('#TagCloudConfigForm').querySelector('button[type="submit"]');

    // The settings were read, and the page fails to show them.
    const field = view.q('#SnapshotsToKeep');
    const parent = field.parentNode;
    parent.removeChild(field);
    await view.show();
    assert.match(problem().textContent, /^The settings were read, but this page couldn't show them, so they can't be saved yet\. The page's script failed: /);
    assert.doesNotMatch(problem().textContent, /could not be reached/);
    assert.equal(save.disabled, true);
    parent.appendChild(field);
    await view.click(problem().querySelector('button'));
    assert.equal(problem(), null);
    assert.equal(save.disabled, false);

    // The settings were saved, and the page fails to say so.
    view.page.context.Dashboard.processPluginConfigurationUpdateResult = () => {
        throw new Error('no toast');
    };
    await view.submit();
    assert.equal(server.saved.length, 1);
    assert.equal(problem().textContent, 'The settings were saved, but this page couldn\'t finish. The page\'s script failed: no toast.');

    // The count was asked for, and the page fails to show its progress.
    server.rebuild = { State: 'Ready', BuiltUtc: '2026-11-20T10:00:00Z', BuildsStarted: 1, BuildsFinished: 1 };
    await view.click(view.q('#tagCloudRebuild'));
    assert.match(view.q('#tagCloudStatus').textContent, /^The count was asked for, but this page couldn't show its progress\. The page's script failed: /);
});

test('the settings page: a load that a newer one replaced changes nothing when it fails late', async () => {
    const server = tagCloudSettings();
    const view = await openSettings(server);
    const save = view.q('#TagCloudConfigForm').querySelector('button[type="submit"]');
    const api = view.page.context.ApiClient;
    const answer = api.getPluginConfiguration;
    let fail;
    api.getPluginConfiguration = () => new Promise((resolve, reject) => {
        fail = reject;
    });
    await view.show();
    assert.equal(save.disabled, true);

    // Shown again (Back, then Forward): the newer load answers first.
    api.getPluginConfiguration = answer;
    await view.show();
    assert.equal(save.disabled, false);
    fail({ status: 503 });
    await view.settle();
    assert.equal(view.q('#tagCloudSettingsProblem'), null);
    assert.equal(save.disabled, false);
    assert.deepEqual(view.page.errors, []);
});
