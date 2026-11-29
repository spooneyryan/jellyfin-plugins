// Library Maintenance's dashboard page script: jellyfin-web calls `new` on its default export with the view and the
// route's parameters. It imports the AdminScript module (the kit and Web/admin/js) and mounts it; a script that doesn't
// load, or a mount that throws, says so on the page and in the console, with no unhandled rejection.
export default function LibraryMaintenancePage(view, params) {
    var note = view.querySelector('#LibraryMaintenanceScriptNote');
    import(ApiClient.getUrl('LibraryMaintenance/AdminScript')).then(function (module) {
        try {
            module.mount(view, params || {});
        } catch (e) {
            console.error('[Library Maintenance]', e); // no kit.report here: the kit isn't loaded yet
            if (note) {
                note.textContent = 'The Library Maintenance page could not start. Reload the page; if it stays like this, the browser\'s console has the details.';
                note.removeAttribute('hidden');
                note.setAttribute('role', 'alert');
            }
        }
    }, function (error) {
        console.error('[Library Maintenance]', error);
        if (note) {
            note.textContent = 'The Library Maintenance page could not load its script. Reload the page; if it stays like this, the server log has the details.';
            note.setAttribute('role', 'alert');
        }
    });
}
