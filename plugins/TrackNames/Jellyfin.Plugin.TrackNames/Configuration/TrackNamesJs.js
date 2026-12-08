// Track Names' dashboard page script: jellyfin-web calls `new` on its default export with the view and the route's
// parameters. It imports the AdminScript module (the kit and Web/admin/js) and mounts it; a script that doesn't load, or
// a mount that throws, says so on the page and in the console, with no unhandled rejection.
export default function TrackNamesPage(view, params) {
    var note = view.querySelector('#TrackNamesScriptNote');
    import(ApiClient.getUrl('TrackNames/AdminScript')).then(function (module) {
        try {
            module.mount(view, params || {});
        } catch (e) {
            console.error('[Track Names]', e); // no kit.report here: the kit isn't loaded yet
            if (note) {
                note.textContent = 'The Track Names page could not start. Reload the page; if it stays like this, the browser\'s console has the details.';
                note.removeAttribute('hidden');
                note.setAttribute('role', 'alert');
            }
        }
    }, function (error) {
        console.error('[Track Names]', error);
        if (note) {
            note.textContent = 'The Track Names page could not load its script. Reload the page; if it stays like this, the server log has the details.';
            note.setAttribute('role', 'alert');
        }
    });
}
