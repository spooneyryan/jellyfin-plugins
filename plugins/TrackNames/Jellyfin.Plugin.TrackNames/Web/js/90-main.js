// Start-up. The kit waits for window.ApiClient (polled every 25 ms) and for the signed-in user before it runs its
// scanners and its item-menu observer; 40-menu.js has added the entry, its viewshow check and its user listener
// already. Nothing here touches the page before the kit starts.

// The Dashboard page's way to the rename dialog (its Candidates tab, Web/admin): the dashboard module is a script of its
// own with its own kit, so it finds this one in window.__jfkit[prefix] (the kit's double-load guard) and opens the dialog
// through it, for administrators only, as the item menu does, and never on the TV layout. opts: { trigger } (the
// focus's place after closing) and onClose(), called once when that dialog closes, saved or not. Resolves whether it
// opened one (false for a viewer, the TV layout or a bad id); a dialog already open is the one shown.
window.__jfkit[KIT_BUILD.prefix].openRenameDialog = function (itemId, opts) {
    opts = opts || {};
    const id = kit.id(itemId);
    if (!/^[0-9a-f]{32}$/.test(id) || kit.layout.isTv()) {
        return Promise.resolve(false);
    }

    return kit.user.isAdmin().then(function (admin) {
        if (!admin) {
            return false;
        }

        const session = trOpenRenameDialog({ itemId: id, trigger: opts.trigger || null });
        if (typeof opts.onClose === 'function') {
            let called = false;
            session.dialog.onClose(function () {
                if (!called) {
                    called = true;
                    opts.onClose();
                }
            });
        }

        return true;
    });
};

kit.start();
