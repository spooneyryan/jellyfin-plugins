// The full-screen view of the Tag Cloud page (show=1 in its hash): just the cloud, over the whole window, opened by
// 60-page-cloud.js.

const TC_SHOW_IDLE_MS = 2500;

// The page's own background for the Theme backdrop: the first opaque one of the body and the document, as the theme
// painted it (the kit never reads the theme's background variables); a dark grey without one.
function tcPageBackground() {
    const nodes = [document.body, document.documentElement];
    for (let i = 0; i < nodes.length; i++) {
        const color = nodes[i] ? getComputedStyle(nodes[i]).backgroundColor : '';
        if (color && color !== 'transparent' && !/rgba\([^)]*,\s*0\)$/.test(color)) {
            return color;
        }
    }

    return '#101010';
}

// Just the cloud, over the whole window (and, when the browser allows, the whole screen): no toolbar, settings, saved
// clouds or selection, only tooltips. Esc, Back, the exit button (which shows while the pointer moves) and leaving full
// screen close it. onClosed(byUser) runs once it has closed: byUser is false when the page went away or another view
// replaced it.
function createTcShowView(look, fromClick, onClosed, context) {
    const backdrop = tcChoice(TC_BACKGROUNDS, look.Background);
    const view = createTcCloud({ label: 'Tag Cloud', arrangingText: 'Arranging…' });
    // Until the words are in; the cloud's first drawing replaces it.
    view.element.append(h('div', { class: 'jftc-cloud-note', role: 'status', text: 'Loading…' }));
    const exit = kit.button('Exit full screen', { icon: 'fullscreen_exit', className: 'jftc-show-exit', onClick: function () { close(true); } });
    const goFull = kit.button('Go full screen', { icon: 'fullscreen', className: 'jftc-show-full', onClick: requestFull });
    const overlay = h('div', { class: 'jftc-show', role: 'region', 'aria-label': 'Tag Cloud, full screen', tabindex: '-1' }, [view.element, exit, goFull]);
    overlay.style.backgroundColor = backdrop.color || tcPageBackground();
    overlay.style.color = backdrop.ink || '';
    let idleTimer = null;
    let closed = false;
    let wasFull = false;

    function requestFull() {
        const element = document.documentElement;
        if (element.requestFullscreen && !document.fullscreenElement) {
            element.requestFullscreen().then(function () {
                wasFull = true;
                kit.setHidden(goFull, true);
            }, function () {
                // Refused (no gesture, or not allowed): the overlay alone fills the window.
            });
        }
    }

    function wake() {
        overlay.classList.remove('jftc-show-idle');
        clearTimeout(idleTimer);
        idleTimer = setTimeout(function () {
            overlay.classList.add('jftc-show-idle');
        }, TC_SHOW_IDLE_MS);
    }

    function onKey(event) {
        if (event.key === 'Escape' || kit.shortcuts.isBackKey(event)) {
            event.preventDefault();
            event.stopPropagation();
            close(true);
        }
    }

    function onFullscreenChange() {
        if (wasFull && !document.fullscreenElement) {
            close(true);
        }
    }

    function onNavigate() {
        if (!context.isCurrent()) {
            close(false);
        }
    }

    function close(byUser) {
        if (closed) {
            return;
        }

        closed = true;
        clearTimeout(idleTimer);
        document.removeEventListener('keydown', onKey, true);
        document.removeEventListener('fullscreenchange', onFullscreenChange);
        window.removeEventListener('hashchange', onNavigate);
        window.removeEventListener('popstate', onNavigate);
        if (document.fullscreenElement && document.exitFullscreen) {
            document.exitFullscreen().catch(function () {
                // Already left.
            });
        }

        view.destroy();
        overlay.remove();
        document.documentElement.classList.remove('jftc-showing');
        onClosed(!!byUser);
    }

    overlay.addEventListener('pointermove', wake);
    document.addEventListener('keydown', onKey, true);
    document.addEventListener('fullscreenchange', onFullscreenChange);
    window.addEventListener('hashchange', onNavigate);
    window.addEventListener('popstate', onNavigate);
    document.documentElement.classList.add('jftc-showing');
    document.body.append(overlay);
    kit.setHidden(goFull, fromClick || !document.documentElement.requestFullscreen);
    if (fromClick) {
        requestFull();
    }

    overlay.focus();
    wake();

    return {
        update: function (items, nextLook, title) {
            view.update({ items: items, look: nextLook, title: title });
        },
        close: close
    };
}
