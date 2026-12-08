// The entry in the item "⋮" menu: "Rename audio tracks…" after "Refresh metadata", through kit.actionSheet.addItem. The
// kit adds it only to the item menu of an administrator (the menu's admin-only commands and kit.user.isAdmin()), records
// the card, row, right-click or details page it was opened from, and runs onSelect after the sheet's own close event.
// Here, when(ctx) decides synchronously from what is already known:
//   - the settings (EnableContextMenu), loaded when the user is known and again on a viewshow at most once a minute;
//     until they are known the entry is off;
//   - never the TV layout (as Library Maintenance's Move: typing names with a remote is for another screen), never the
//     bulk menu (one item at a time), one item;
//   - the item: a Movie, Episode, MusicVideo or Video that isn't a folder on cards and rows (the kit reads data-type and
//     data-isfolder); on the details page, where the kit knows no type, a sheet with "Media info";
//   - the server's answer when it is known (GET /Items/Menu?ids=, batched and kept for 5 minutes): an item with no file of
//     its own, a .strm or no audio track has no entry. An item it hasn't said anything about is asked about then, in the
//     next batch, so the menu is right from the next time on; the dialog answers for it the first time.
// A details page asks about its item on each viewshow. Cards are never asked about one by one, nor a whole page of them.

const TR_MENU_TEXT = 'Rename audio tracks…';
const TR_MENU_ICON = trIconName();
const TR_ITEM_KINDS = Object.freeze(['Movie', 'Episode', 'MusicVideo', 'Video']);

const trMenu = { iconChecked: false };

function trMenuWanted(ctx) {
    if (ctx.isBulk || ctx.itemIds.length !== 1 || kit.layout.isTv()) {
        return false;
    }

    // Stale settings still answer now; the next viewshow or menu asks again.
    trLoadMenu(false).then(null, function () {});
    if (!trMenuOn()) {
        return false;
    }

    const id = ctx.itemIds[0];
    const known = trEligibilityOf(id);
    if (ctx.surface === 'details') {
        if (known) {
            return known.eligible;
        }

        trLookupEligibility([id]);
        return trSheetHasMediaInfo(ctx.commands);
    }

    if (TR_ITEM_KINDS.indexOf(ctx.itemType) < 0 || ctx.isFolder === true) {
        return false;
    }

    if (!known) {
        trLookupEligibility([id]);
        return true;
    }

    return known.eligible;
}

// Once a page load, after the first row is in a sheet: whether jellyfin-web still has the row's glyph (renameIcon).
function trCheckIcon(sheet) {
    if (trMenu.iconChecked) {
        return;
    }

    setTimeout(function () {
        if (trMenu.iconChecked || !sheet.isConnected || !kit.anchors.find('renameIcon', sheet)) {
            return;
        }

        trMenu.iconChecked = true;
        if (!trIconHasGlyph(sheet)) {
            kit.health.note('renameIcon', 'jellyfin-web has no glyph for the icon of the Rename audio tracks entry (' + TR_MENU_ICON + '); the entry shows its text only');
        }
    }, 0);
}

kit.actionSheet.addItem({
    id: 'rename-tracks',
    icon: TR_MENU_ICON,
    text: TR_MENU_TEXT,
    when: function (ctx) {
        const wanted = trMenuWanted(ctx);
        if (wanted) {
            trCheckIcon(ctx.sheet);
        }

        return wanted;
    },
    onSelect: function (ctx) {
        trOpenRenameDialog({ itemId: ctx.itemIds[0], trigger: ctx.trigger || null });
    }
});

// The user: another user's or none's settings and answers are forgotten at once, and the new user's asked for (with the
// details page's item, when the page loaded on one).
kit.user.onChange(function (id) {
    trForgetUser();
    if (id) {
        trOnViewShow();
    }
});

// On each viewshow: the settings again when a minute old; on a details page, its item's answer and the More button's
// presence, for an administrator with the entry on.
function trOnViewShow() {
    if (!kit.user.id() || kit.layout.isTv()) {
        return;
    }

    trLoadMenu(false).then(function () {
        const id = kit.route.detailsItemId();
        if (!id || !trMenuOn()) {
            return;
        }

        trLookupEligibility([id]);
        trCheckDetailsAnchors();
    }, function () {});
}

kit.onView(trOnViewShow);
