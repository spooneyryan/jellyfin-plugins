/*
 * Track Names' web client, on the shared kit. The kit's EmbeddedScript concatenates kit.js and the files of this
 * folder in name order into one IIFE, served by GET /TrackNames/ClientScript and added to index.html by the kit's
 * middleware while EnableWebUi is on. It adds:
 *   - "Rename audio tracks…" to the item "⋮" menu of administrators: cards, list rows, right-click and the details
 *     page's More (40-menu.js, through kit.actionSheet; never on the TV layout), for a video with audio tracks in a file
 *     of its own, while EnableContextMenu is on;
 *   - the rename dialog (50-dialog.js, 55-dialog-save.js): one row per audio track with a name, the Commentary
 *     quick-fill, a kind, Reset, the stale state, where to save, and a preview before the save.
 * It only talks to the plugin's REST API (/TrackNames, RequiresElevation) and reads the item as jellyfin-web does
 * (GET /Items/{id}), for what Jellyfin shows now; what the client shows or hides is cosmetic.
 *
 * This file: the jellyfin-web anchors Track Names' code relies on beyond the kit's. The item menu itself (the sheet,
 * its rows, the triggers, the details page's version select) is the kit's (kit.actionSheet). The selectors are declared
 * once in Web/anchors.json, which the kit embeds in this script and the server checks health reports against; the code
 * finds them by name through the helpers below. No file of this folder, this one included, writes a jellyfin-web
 * selector (the kit's coupling checks refuse any CSS selector here).
 */

// The health view of the item menu's anchors (anchors.json "views"; the kit reports its own sheet anchors there too).
const TR_MENU_VIEW = 'menus';

// The item menu's command for "Media info", in ctx.commands: an item with media sources.
const TR_MEDIA_INFO_COMMAND = 'moremediainfo';

// Whether the menu's commands include "Media info".
function trSheetHasMediaInfo(commands) {
    return (commands || []).indexOf(TR_MEDIA_INFO_COMMAND) >= 0;
}

// The details page's More button (the kit's anchor): checked on each viewshow of a details page while the entry is on;
// missing, the details entry can't be reached, and the kit's health report says so once per visit.
function trCheckDetailsAnchors() {
    return kit.health.expect(['kit.detailsMoreButton'], TR_MENU_VIEW);
}

// The entry's icon: the glyph class of anchors.json "renameIcon" (the last class of its selector), so the name is
// written once, where Test-WebAnchors.ps1 checks it; jellyfin-web's edit without the declaration.
function trIconName() {
    const declared = kit.anchors.get('renameIcon');
    const match = declared ? /[A-Za-z0-9_-]+$/.exec(declared.css[0]) : null;
    return match ? match[0] : 'edit';
}

// Whether the entry's icon in a sheet has its glyph (anchors.json "renameIcon"): true when it has, or when this browser
// can't tell; false when jellyfin-web's stylesheet has no rule for it (the row then shows its text only).
function trIconHasGlyph(sheet) {
    const icon = kit.anchors.find('renameIcon', sheet);
    if (!icon) {
        return false;
    }

    try {
        const content = window.getComputedStyle(icon, '::before').content;
        return !(content === 'none' || content === 'normal' || content === '');
    } catch (e) {
        return true;
    }
}
