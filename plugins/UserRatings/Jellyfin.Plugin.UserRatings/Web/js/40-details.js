/*
 * The details page's "Member ratings & reviews" section (40-details.js, its constants and pure functions, then 41- to
 * 46-details*.js, one scope in the ClientScript): the
 * summary (the average to one decimal with exact star fill, the counts, the ten-bucket histogram), the "Also
 * rated on another copy" hint, the member's own rating (30-stars.js's slider, alone in its row: on the TV layout Left and
 * Right are always the slider's, so nothing focusable may sit beside it), Clear and "Write a review" on the row
 * below, the own review card with Edit and Delete, the review form, and the other members' rows with their order and
 * "Load more"; spoilers (a row's text out of the page until asked for, a blur in its place; the form's
 * "Contains spoilers"), the 409 (the newer review shown read-only; Reload: it in the form, every text of the member's kept
 * beside it; Overwrite: the member's text over the review shown), drafts (the member's unsaved text, kept in the browser's
 * storage per member and item until saved or discarded, removed at sign-out and when the session expires, gone after 30
 * days), and the read-only states Can.Reason names (NotARater read-only stars; NeedsPlay, ReadOnly and an unknown reason
 * the disabled slider, each with its note). A review write sends the review's own precondition
 * (IfReviewUpdatedUtc, or IfNoReview for a first review), so the page's rating saves never make it a 409.
 *
 * One section at a time, with its chip and Rate button (50-chip.js: they follow its renders and its going):
 * the scanner (kit.observe) mounts it on the shown details page for the item in the hash, before the cast
 * (10-selectors.js, sectionPlace); another item, another view, a sign-out or a restored view (viewshow with isRestored)
 * unmounts it: the slider's destroy() hands a change still waiting for its save on, so it is saved
 * once, and the section is removed. Nothing is shown for an item the server answers 404 (not
 * visible, not rateable) or 403 (ratings off) for.
 *
 * Every write of a section goes through one queue, so the server gets them in the order they were made and a review's
 * IfUpdatedUtc is the member's row as the last write left it. What each answer means is detailsFailure's:
 * a write answered 403 or 404 was saved or refused in a way the next read decides, and the section goes when that read is a
 * 403 or 404, with no "couldn't save"; IsPartial shows Mine as written and leaves the summary, the copies and the list as
 * they were until the next view; 503 and no answer keep everything and offer Retry.
 *
 * Every member's words (review texts, user names) and every library name sits in its own element with dir="auto" and
 * unicode-bidi: isolate, set as text only.
 */

// A review longer than this shows its start and "Show more": characters (code points) and lines.
const DETAILS_PREVIEW_CHARS = 420;
const DETAILS_PREVIEW_LINES = 6;
// The orders of the other members' rows, the first the server's default.
const DETAILS_SORTS = Object.freeze(['Newest', 'Oldest', 'Highest', 'Lowest']);
// The reasons (Can.Reason) that leave a member's own clear and delete allowed: WhoCanRate and the played rule
// limit creating and editing only. ReadOnly refuses every write, and a reason this page doesn't know is
// taken to refuse them too, so the page never offers a write the server refuses.
const DETAILS_OWN_WRITE_REASONS = Object.freeze(['NotARater', 'NeedsPlay']);

// keptChip (50-chip.js): the chip a restored view's left section had, kept while its item is read
// again.
const detailsState = { entry: null, count: 0, keptChip: null };
// A draft is saved this long after the last input, and at once when the form closes or the page is left.
const DETAILS_DRAFT_MS = 400;
// How long a draft is kept: one saved longer ago than this goes at the next start.
const DETAILS_DRAFT_MAX_AGE_MS = 30 * 24 * 60 * 60 * 1000;
// The reasons a member may stop having once they come back to the page: they played the item
// elsewhere, or an admin let them rate; the item is read again when the page is shown again.
const DETAILS_RECHECK_REASONS = Object.freeze(['NeedsPlay', 'NotARater']);
// A spoiler's blur shows this many bars whatever the text's length (its length is part of the spoiler).
const DETAILS_SPOILER_BARS = 3;

// ------------------------------------------------------------------------------------------- pure functions

// What the page offers the member, from the item's Can: rate (the slider), review (the form, Edit),
// own (Clear and Delete of their own row), the reason the slider is disabled (null when it isn't; 'Unknown' when the
// server gave none), and reviewsOff (Can.Review is false while Can.Rate is true: only reviews being off does that).
function detailsOffers(can) {
    const c = can || {};
    const rate = c.Rate === true;
    const reason = rate ? null : (c.Reason ? String(c.Reason) : 'Unknown');
    return {
        rate: rate,
        review: rate && c.Review === true,
        own: rate || DETAILS_OWN_WRITE_REASONS.indexOf(reason) >= 0,
        reason: reason,
        reviewsOff: rate && c.Review !== true
    };
}

// What an answer that isn't a success means for an operation: 'read' (GET Items), 'more' (GET Reviews:
// Load more, an order), 'rating', 'clear', 'review' or 'delete' (the writes). { kind, status, message }:
//   gone        a 404, or a read's 403 (ratings off): nothing is shown; after a write the change may have been saved
//               and either way the section goes, with no "couldn't save"
//   reviewsOff  a 403 of GET Reviews: "Reviews are turned off on this server.", no error and no Retry
//   recheck     a write's 403: refused (who may rate, the played rule, reviews or ratings turned off since the page read the
//               item) or saved and refused on the read after it; the page reads the item again, which decides
//   conflict    a 409: the review changed in another window; the form keeps the text and offers Reload and Overwrite
//   invalid     a 400 or 413: the server's sentence, the form kept
//   retry       a 503 (busy, read-only), no answer (status 0), anything else: the sentence and Retry, nothing lost
function detailsFailure(error, op) {
    const status = error && typeof error.status === 'number' ? error.status : 0;
    const message = error && error.message ? String(error.message) : '';
    let kind = 'retry';
    if (status === 404) {
        kind = 'gone';
    } else if (status === 403) {
        kind = op === 'read' ? 'gone' : (op === 'more' ? 'reviewsOff' : 'recheck');
    } else if (status === 409) {
        kind = 'conflict';
    } else if (status === 400 || status === 413) {
        kind = 'invalid';
    }

    return { kind: kind, status: status, message: message };
}

// "7 ratings · 3 reviews" (the reviews left out while there are none, or while reviews are off).
function detailsCounts(count, reviews, reviewsOff) {
    const parts = [count === 1 ? kit.t('details.ratingsOne') : kit.t('details.ratings', { count: count })];
    if (reviews > 0 && !reviewsOff) {
        parts.push(reviews === 1 ? kit.t('details.reviewsOne') : kit.t('details.reviews', { count: reviews }));
    }

    return parts.join(kit.t('details.separator'));
}

// The summary line, or null without a summary (a write's partial answer: the one shown stays):
//   kind 'average'   value (to one decimal, which the stars fill exactly), average ('4.2'), label ("Member average 4.2 out
//                    of 5, 7 ratings"), counts;
//   kind 'few'       fewer than MinRatingsForAverage: "Not enough ratings yet", counts;
//   kind 'none'      no ratings: "No member ratings yet. Be the first." (or without "Be the first." when the member can't
//                    rate), counts only for text-only reviews;
//   kind 'noneHere'  none here, but another copy the member can open has some: "No member ratings on this copy yet."
function detailsSummary(summary, display, copies, canRate, reviewsOff) {
    if (!summary) {
        return null;
    }

    const count = Math.max(0, Math.floor(Number(summary.Count) || 0));
    const reviews = Math.max(0, Math.floor(Number(summary.ReviewCount) || 0));
    const min = Math.max(1, Math.floor(Number(display && display.MinRatingsForAverage) || 1));
    const average = Number(summary.Average);
    if (count === 0) {
        const elsewhere = Array.isArray(copies) && copies.length > 0;
        return {
            kind: elsewhere ? 'noneHere' : 'none',
            text: elsewhere ? kit.t('details.noneHere') : (canRate ? kit.t('details.noneFirst') : kit.t('details.none')),
            counts: reviews > 0 && !reviewsOff ? (reviews === 1 ? kit.t('details.reviewsOne') : kit.t('details.reviews', { count: reviews })) : '',
            count: 0,
            reviews: reviews
        };
    }

    const counts = detailsCounts(count, reviews, reviewsOff);
    if (count < min || !isFinite(average) || average <= 0) {
        return { kind: 'few', text: kit.t('details.few'), counts: counts, count: count, reviews: reviews };
    }

    const shown = formatStars(average, 1);
    return {
        kind: 'average',
        value: Number(shown),
        average: shown,
        label: count === 1 ? kit.t('details.averageLabelOne', { average: shown }) : kit.t('details.averageLabel', { average: shown, count: count }),
        counts: counts,
        count: count,
        reviews: reviews
    };
}

// The ten-bucket histogram (Distribution[0] is 0.5 stars, [9] 5 stars): each bar's stars, count and height in
// percent of the tallest, and the sentence a screen reader hears ("How members rated: 2 at 4 stars, 1 at 5 stars").
function detailsHistogram(distribution) {
    const counts = [];
    for (let i = 0; i < 10; i++) {
        const n = Array.isArray(distribution) ? Number(distribution[i]) : 0;
        counts.push(isFinite(n) && n > 0 ? Math.floor(n) : 0);
    }

    const max = Math.max.apply(null, counts);
    const bars = counts.map(function (count, i) {
        return { stars: (i + 1) / 2, count: count, percent: max > 0 ? Math.round((count / max) * 100) : 0 };
    });
    const parts = bars.filter(function (b) {
        return b.count > 0;
    }).reverse().map(function (b) {
        return b.stars === 1 ? kit.t('details.histogramOne', { count: b.count }) : kit.t('details.histogramItem', { count: b.count, stars: formatStars(b.stars) });
    });
    return { bars: bars, max: max, label: kit.t('details.histogramLabel', { list: parts.join(', ') }) };
}

// The other copies worth a hint: ones with a counted rating or the member's own. The server lists only
// copies the member can open, parents included; nothing here widens that.
function detailsCopies(otherCopies) {
    return (Array.isArray(otherCopies) ? otherCopies : []).filter(function (c) {
        return !!c && !!c.ItemId && ((Number(c.Count) || 0) > 0 || (Number(c.MyStars) || 0) > 0);
    });
}

// A copy's hint as a strings-table key and its values; {library} is left for the page to fill with the isolated name.
function detailsCopyText(copy, display) {
    const count = Math.max(0, Math.floor(Number(copy.Count) || 0));
    const min = Math.max(1, Math.floor(Number(display && display.MinRatingsForAverage) || 1));
    const average = Number(copy.Average);
    const named = !!copy.LibraryName;
    const vars = { count: count };
    let key;
    if (count >= min && isFinite(average) && average > 0) {
        key = named ? 'details.copy' : 'details.copyUnnamed';
        vars.average = formatStars(average, 1);
    } else {
        key = named ? 'details.copyCount' : 'details.copyCountUnnamed';
        vars.ratings = count === 1 ? kit.t('details.ratingsOne') : kit.t('details.ratings', { count: count });
    }

    const mine = Number(copy.MyStars);
    return { key: key, vars: vars, mine: isFinite(mine) && mine > 0 ? kit.t('details.copyYours', { stars: formatStars(mine) }) : '' };
}

// The start of a long review ("Show more"): at most maxLines lines and maxChars characters (code points, so a
// pair of surrogates is never cut), with "…"; truncated says whether anything was left out.
function reviewPreview(text, maxChars, maxLines) {
    const full = String(text === undefined || text === null ? '' : text);
    let cut = full;
    let truncated = false;
    const lines = full.split('\n');
    if (lines.length > maxLines) {
        cut = lines.slice(0, maxLines).join('\n');
        truncated = true;
    }

    const chars = Array.from(cut);
    if (chars.length > maxChars) {
        cut = chars.slice(0, maxChars).join('');
        truncated = true;
    }

    return { text: truncated ? cut.replace(/\s+$/, '') + '…' : full, truncated: truncated };
}

// The rows of a page added to those shown, each row once (the list can shift while a member pages: a new review
// moves the rest down by one).
function mergeReviews(rows, more) {
    const seen = {};
    const out = [];
    (rows || []).concat(more || []).forEach(function (row) {
        const id = row ? kit.id(row.Id) : '';
        if (id && !seen[id]) {
            seen[id] = true;
            out.push(row);
        }
    });
    return out;
}

// The starting point of the review form: the member's row as the form found it, its UpdatedUtc (sent
// as IfUpdatedUtc) and its review part (the text, the flag, the review's own time); null without a row.
function reviewBase(mine) {
    if (!mine) {
        return null;
    }

    return {
        UpdatedUtc: mine.UpdatedUtc ? String(mine.UpdatedUtc) : null,
        Text: mine.Text ? String(mine.Text) : null,
        IsSpoiler: !!(mine.Text && mine.IsSpoiler),
        ReviewUpdatedUtc: mine.ReviewUpdatedUtc ? String(mine.ReviewUpdatedUtc) : null
    };
}

function sameUtc(a, b) {
    if (!a || !b) {
        return !a && !b;
    }

    const x = Date.parse(a);
    const y = Date.parse(b);
    return isFinite(x) && isFinite(y) ? x === y : String(a) === String(b);
}

// Whether the review part of the member's row (its text, its flag, its own time) is no longer what the form started from:
// another window saved or deleted the review meanwhile. The stars and UpdatedUtc may differ: the page's own rating
// saves change them.
function reviewChangedSince(base, mine) {
    const now = reviewBase(mine);
    const text = function (b) {
        return b && b.Text ? b.Text : null;
    };
    return text(base) !== text(now)
        || !!(base && base.IsSpoiler) !== !!(now && now.IsSpoiler)
        || !sameUtc(base && base.ReviewUpdatedUtc, now && now.ReviewUpdatedUtc);
}

// The review's PUT body: the text, the form's "Contains spoilers" (an edit starts from the row's
// flag; false where the server has the flag off, AllowSpoilerFlag) and the review's own precondition from the form's
// starting point: IfReviewUpdatedUtc, the review's time as the form found it, or IfNoReview for a
// form opened on no review (no row, or stars alone), so a rating saved meanwhile (here or elsewhere) never makes it a 409,
// and a first review written in two windows is a 409 in the second instead of an overwrite. A review without its own time
// (none on record) falls back to the row's IfUpdatedUtc. Overwrite passes the row the 409 showed.
function reviewBody(text, spoiler, base) {
    const body = { Text: String(text), IsSpoiler: !!spoiler };
    if (base && base.Text) {
        if (base.ReviewUpdatedUtc) {
            body.IfReviewUpdatedUtc = base.ReviewUpdatedUtc;
        } else if (base.UpdatedUtc) {
            body.IfUpdatedUtc = base.UpdatedUtc;
        }
    } else {
        body.IfNoReview = true;
    }

    return body;
}

// The name of a member's draft of a review of an item in the kit's storage (localStorage
// "jfur:draft:<userId>:<itemId>"), and the start of every draft of a member.
function draftName(userId, itemId) {
    return 'draft:' + kit.id(userId) + ':' + (itemId === undefined ? '' : kit.id(itemId));
}

// Whether what the form holds is a change to keep as a draft: text or a flag other than the starting point's, or other
// texts kept beside it after a Reload.
function draftDiffers(text, spoiler, kept, base) {
    return (Array.isArray(kept) ? kept.length > 0 : !!kept) || String(text || '') !== String((base && base.Text) || '') || !!spoiler !== !!(base && base.IsSpoiler);
}

// A stored draft as the page reads it back, or null when it isn't one (the storage is the browser's: anything may be in
// it): { text, spoiler, base, kept: [{ text, mine }], savedUtc }. An older draft's one "aside" text is its kept list.
function readDraft(value) {
    if (!value || typeof value !== 'object' || typeof value.text !== 'string') {
        return null;
    }

    const base = value.base && typeof value.base === 'object' ? reviewBase({ UpdatedUtc: value.base.UpdatedUtc, Text: value.base.Text, IsSpoiler: value.base.IsSpoiler, ReviewUpdatedUtc: value.base.ReviewUpdatedUtc }) : null;
    const list = Array.isArray(value.kept) ? value.kept : (value.aside ? [value.aside] : []);
    const kept = list.filter(function (k) {
        return !!k && typeof k === 'object' && typeof k.text === 'string' && k.text !== '';
    }).map(function (k) {
        return { text: k.text, mine: k.mine === true };
    });
    const saved = typeof value.savedUtc === 'string' && isFinite(Date.parse(value.savedUtc)) ? value.savedUtc : null;
    return { text: value.text, spoiler: value.spoiler === true, base: base && base.UpdatedUtc ? base : null, kept: kept, savedUtc: saved };
}

// Whether a draft as read back is too old to keep: saved more than DETAILS_DRAFT_MAX_AGE_MS before now. One
// with no time of its own (written before drafts had one) is kept, never thrown away for want of a date;
// the start dates it (purgeExpiredDrafts), so it goes 30 days later. What isn't a draft at all is "expired".
function draftExpired(draft, now) {
    if (!draft) {
        return true;
    }

    if (!draft.savedUtc) {
        return false;
    }

    return (now === undefined ? Date.now() : now) - Date.parse(draft.savedUtc) > DETAILS_DRAFT_MAX_AGE_MS;
}

// A text kept beside the form: added to the list unless it is empty or already in it (the
// member's own words make an entry that was "theirs" theirs no longer: it is the member's now too).
function keepText(kept, text, mine) {
    const value = String(text === undefined || text === null ? '' : text);
    if (value.trim() === '') {
        return kept;
    }

    for (let i = 0; i < kept.length; i++) {
        if (kept[i].text === value) {
            kept[i].mine = kept[i].mine || !!mine;
            return kept;
        }
    }

    kept.push({ text: value, mine: !!mine });
    return kept;
}

// The note a disabled or read-only rating shows for Can.Reason, as a strings-table key.
function readOnlyNoteKey(reason) {
    switch (reason) {
        case 'NotARater':
            return 'details.noteNotARater';
        case 'NeedsPlay':
            return 'details.noteNeedsPlay';
        case 'ReadOnly':
            return 'details.noteReadOnly';
        default:
            return 'details.noteUnknown';
    }
}
