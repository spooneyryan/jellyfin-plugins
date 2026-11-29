/*
 * The details section's DOM (one scope with 40-details.js and the other 4x-details files): a member's words in
 * their own isolated element, the review rows with their spoiler bars, avatars and Remove… buttons.
 */

// ---------------------------------------------------------------------------------------------------- the DOM

// A member's words, or a library's name, in its own element: dir="auto", unicode-bidi: isolate, as text.
function isolatedText(tag, className, text) {
    return kit.h(tag, { class: className + ' jfur-isolate', dir: 'auto', text: String(text === undefined || text === null ? '' : text) });
}

// A sentence of the strings table with one {name} given as a node (an isolated name), the rest as text.
function sentenceWith(key, vars, name, node) {
    const text = kit.t(key, vars);
    const marker = '{' + name + '}';
    const at = text.indexOf(marker);
    if (at < 0) {
        return [document.createTextNode(text)];
    }

    return [document.createTextNode(text.substring(0, at)), node, document.createTextNode(text.substring(at + marker.length))];
}

function detailsPageSize(entry) {
    const size = Number(entry.caps && entry.caps.Display && entry.caps.Display.ReviewsPageSize);
    return isFinite(size) && size >= 1 ? Math.min(200, Math.floor(size)) : 20;
}

function detailsDisplay(entry) {
    return (entry.caps && entry.caps.Display) || RATINGS_DEFAULT_CAPABILITIES.Display;
}

function announceDetails(entry, text) {
    const live = entry.els && entry.els.live;
    if (!live) {
        return;
    }

    live.textContent = '';
    setTimeout(function () {
        live.textContent = String(text || '');
    }, 50);
}

// Focuses a control unless the page hid it (the kit's hide class), and says whether it has the focus now.
function focusIfShown(node) {
    return !!node && !kit.isHidden(node) && kit.focus.to(node);
}

// A confirmation in the page's words and classes (kit.confirm: Cancel first and focused, the TV layout's D-pad between
// the buttons, Jellyfin Enhanced's keys kept out).
function detailsConfirm(opts) {
    return kit.confirm({
        title: opts.title,
        message: opts.message,
        confirmLabel: opts.confirm,
        cancelLabel: kit.t('details.cancel'),
        confirmClass: 'jfur-dialog-confirm',
        cancelClass: 'jfur-dialog-cancel'
    });
}

// A notice with an optional Retry (kit.notice: role="alert" for an error), put in its place; null empties the place.
function showNotice(place, kind, text, retry) {
    if (!place) {
        return;
    }

    if (!text) {
        kit.clear(place);
        kit.setHidden(place, true);
        return;
    }

    kit.clear(place).append(kit.notice({ kind: kind, text: text, action: retry ? { label: kit.t('details.retry'), onClick: retry } : null }));
    kit.setHidden(place, false);
}

function avatarUrl(review) {
    const client = kit.client();
    if (!client || !review.UserId || !review.UserImageTag) {
        return null;
    }

    const options = { type: 'Primary', tag: review.UserImageTag, maxHeight: 96 };
    return typeof client.getUserImageUrl === 'function'
        ? client.getUserImageUrl(kit.id(review.UserId), options)
        : client.getUrl('Users/' + kit.id(review.UserId) + '/Images/Primary', { tag: review.UserImageTag, maxHeight: 96 });
}

function reviewTime(utc, edited) {
    return kit.h('span', { class: 'jfur-review-meta' }, [
        utc ? kit.h('time', { datetime: String(utc), title: kit.format.dateTime(utc), text: kit.format.ago(utc) }) : null,
        edited ? kit.h('span', { class: 'jfur-review-edited', text: kit.t('details.edited') }) : null
    ]);
}

// A review's text: isolated, its line breaks kept, the start of a long one with "Show more". Its nodes are made
// when it is shown, so a spoiler's text is made only when the member asks.
function reviewTextNodes(text) {
    const full = String(text || '');
    const preview = reviewPreview(full, DETAILS_PREVIEW_CHARS, DETAILS_PREVIEW_LINES);
    const body = isolatedText('div', 'jfur-review-text', '');
    body.id = kit.nextId('review-text');
    const more = preview.truncated ? kit.h('button', { type: 'button', class: kit.cls('link') + ' jfur-review-more', 'aria-expanded': 'false', 'aria-controls': body.id }) : null;
    let expanded = false;
    const show = function () {
        body.textContent = expanded || !preview.truncated ? full : preview.text;
        if (more) {
            more.textContent = expanded ? kit.t('details.showLess') : kit.t('details.showMore');
            more.setAttribute('aria-expanded', expanded ? 'true' : 'false');
        }
    };
    if (more) {
        more.addEventListener('click', function () {
            expanded = !expanded;
            show();
        });
    }

    show();
    return more ? [body, more] : [body];
}

// A spoiler's place before it is shown: blurred bars and no text at all, so nothing of the spoiler is in the page: a
// blur over the real text would still be found by Ctrl+F, read by a screen reader, selected, copied and translated. Always
// DETAILS_SPOILER_BARS bars, whatever the text's length (one bar for a line and three for a page told how
// long it was). Decorative (aria-hidden).
function spoilerPlaceholder() {
    const bars = [];
    for (let i = 0; i < DETAILS_SPOILER_BARS; i++) {
        const bar = kit.h('span', { class: 'jfur-spoiler-line' });
        bar.style.width = (i === DETAILS_SPOILER_BARS - 1 ? 60 : 100) + '%';
        bars.push(bar);
    }

    return kit.h('div', { class: 'jfur-spoiler-blur', 'aria-hidden': 'true' }, bars);
}

// A review's text as a row shows it: a spoiler (the author's flag) shows "Contains spoilers · Show spoiler" and
// the blurred placeholder; Show spoiler puts the text in (the focus stays on the button, now "Hide spoiler", which takes
// the text out again).
function reviewText(text, spoiler) {
    const wrap = kit.h('div', { class: 'jfur-review-content' });
    if (!spoiler) {
        wrap.append.apply(wrap, reviewTextNodes(text));
        return wrap;
    }

    let revealed = false;
    const holder = kit.h('div', { class: 'jfur-spoiler-text', id: kit.nextId('spoiler') }, [spoilerPlaceholder()]);
    const reveal = kit.h('button', { type: 'button', class: kit.cls('link') + ' jfur-spoiler-toggle', 'aria-expanded': 'false', 'aria-controls': holder.id, text: kit.t('details.showSpoiler') });
    reveal.addEventListener('click', function () {
        revealed = !revealed;
        holder.append.apply(kit.clear(holder), revealed ? reviewTextNodes(text) : [spoilerPlaceholder()]);
        reveal.textContent = revealed ? kit.t('details.hideSpoiler') : kit.t('details.showSpoiler');
        reveal.setAttribute('aria-expanded', revealed ? 'true' : 'false');
    });
    wrap.append(kit.h('div', { class: 'jfur-spoiler' }, [kit.h('span', { class: 'jfur-spoiler-flag', text: kit.t('details.spoiler') }), reveal]), holder);
    return wrap;
}

// Another member's row: avatar, name, stars, when, "(edited)", the text; for an admin (Can.Moderate, which the
// server sets for admins only) "Remove…" at its end, never on the admin's own row.
function reviewRow(review, entry) {
    const src = avatarUrl(review);
    const avatar = src
        ? kit.h('img', { class: 'jfur-avatar', src: src, alt: '', loading: 'lazy', 'aria-hidden': 'true' })
        : kit.icon('person', 'jfur-avatar jfur-avatar-none');
    const stars = Number(review.Stars);
    const name = review.UserName || kit.t('details.formerMember');
    const head = kit.h('div', { class: 'jfur-review-head' }, [
        isolatedText('span', 'jfur-review-name', name),
        isFinite(stars) && stars > 0 ? renderStars(stars, { className: 'jfur-review-stars' }) : null,
        reviewTime(review.UpdatedUtc, review.Edited === true)
    ]);
    const remove = canModerate(entry, review)
        ? kit.h('button', { type: 'button', class: kit.cls('link') + ' jfur-review-remove', 'aria-label': kit.t('moderate.removeLabel', { name: name }), text: kit.t('moderate.remove') })
        : null;
    if (remove) {
        remove.addEventListener('click', function () {
            openModeration(entry, review, remove);
        });
    }

    return kit.h('div', { class: 'jfur-review', role: 'listitem', tabindex: '-1', 'data-jfur-review': kit.id(review.Id) }, [
        avatar,
        kit.h('div', { class: 'jfur-review-body' }, [head, review.Text ? reviewText(review.Text, review.IsSpoiler === true) : null, remove])
    ]);
}
