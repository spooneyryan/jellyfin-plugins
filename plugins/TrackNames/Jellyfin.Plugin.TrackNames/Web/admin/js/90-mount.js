// mount(view, params): the page. The tabs Candidates | Review | History | Settings (WAI-ARIA tabs: the arrow keys, Home
// and End move between them on a keyboard; on the TV layout the D-pad moves the focus as everywhere in jellyfin-web and
// OK opens a tab). mount renders at once and loads the settings at once, and the tab it opens; Candidates and History
// load when first shown, and are read again each time they are shown again. The stub calls it after the first viewshow has fired, so it listens to viewshow only for later
// shows of a view jellyfin-web kept, which read the settings (unless the form has changes) and the tabs loaded again.
function mount(view, params) {
    kit.injectStyles();
    const root = (view.querySelector && view.querySelector('#TrackNamesRoot')) || view;
    if (root.querySelector && root.querySelector('.' + trClass('app'))) {
        return;
    }

    const note = view.querySelector ? view.querySelector('#TrackNamesScriptNote') : null;
    const ctx = {
        settings: function () {
            return tabs.Settings.current();
        },
        openTab: function (name) {
            select(name, true);
        },
        // Jellyfin's users, for "who" (History, Dismissed): read again for each opening of the page.
        users: trUserDirectory()
    };
    const tabs = {
        Candidates: trCandidatesTab(ctx),
        Review: trLaterTab('Review'),
        History: trHistoryTab(ctx),
        Settings: trSettingsTab()
    };
    const buttons = {};
    const panels = {};
    const tablist = trEl('div', { class: trClass('tabs'), role: 'tablist', 'aria-label': 'Track Names' });

    TR_TABS.forEach(function (tab) {
        const button = trEl('button', {
            type: 'button',
            role: 'tab',
            id: 'TrackNamesTab' + tab.name,
            class: trClass('tab'),
            'aria-controls': 'TrackNamesPanel' + tab.name,
            'aria-selected': 'false',
            'data-tab': tab.name,
            text: tab.label,
            onclick: function () {
                select(tab.name, false);
            }
        });
        button.addEventListener('keydown', function (e) {
            if (kit.layout.isTv()) {
                return;
            }

            const at = TR_TABS.indexOf(tab);
            const next = e.key === 'ArrowRight' ? (at + 1) % TR_TABS.length
                : e.key === 'ArrowLeft' ? (at + TR_TABS.length - 1) % TR_TABS.length
                    : e.key === 'Home' ? 0
                        : e.key === 'End' ? TR_TABS.length - 1
                            : -1;
            if (next >= 0) {
                e.preventDefault();
                select(TR_TABS[next].name, true);
            }
        });
        buttons[tab.name] = button;
        tablist.appendChild(button);
        panels[tab.name] = trEl('div', {
            id: 'TrackNamesPanel' + tab.name,
            class: trClass('panel'),
            role: 'tabpanel',
            'aria-labelledby': 'TrackNamesTab' + tab.name,
            hidden: true
        }, tabs[tab.name].element);
    });

    function select(name, focus) {
        const tv = kit.layout.isTv();
        TR_TABS.forEach(function (tab) {
            const selected = tab.name === name;
            buttons[tab.name].setAttribute('aria-selected', selected ? 'true' : 'false');
            // A roving tabindex on a keyboard; every tab stays reachable with the D-pad on the TV layout.
            buttons[tab.name].setAttribute('tabindex', selected || tv ? '0' : '-1');
            if (selected) {
                panels[tab.name].removeAttribute('hidden');
            } else {
                panels[tab.name].setAttribute('hidden', '');
            }
        });
        if (focus) {
            buttons[name].focus();
        }

        if (tabs[name].show) {
            tabs[name].show();
        }
    }

    // A panel with no control of its own takes the focus itself (WAI-ARIA's tabpanel tabindex), so the D-pad's Down from
    // the tabs lands in it on the TV layout.
    TR_TABS.forEach(function (tab) {
        if (!panels[tab.name].querySelector('button, a[href], input, select, textarea')) {
            panels[tab.name].setAttribute('tabindex', '0');
            kit.makeFocusable(panels[tab.name]);
        }
    });

    // focuscontainer-down: jellyfin-web's D-pad looks for Down's target inside the page only, so it reaches the selected
    // panel from every tab and never the drawer or the header beside it.
    const app = trEl('div', { class: trClass('app') + ' focuscontainer-down' }, [tablist].concat(TR_TABS.map(function (tab) {
        return panels[tab.name];
    })));
    if (note && note.parentNode) {
        note.parentNode.removeChild(note);
    }

    root.append(app);
    tabs.Settings.load().then(function () {
        tabs.Candidates.update();
    });
    select(trTabFromParams(params), false);

    view.addEventListener('viewshow', function (e) {
        // A view jellyfin-web kept and shows again: the settings again, unless the form has changes, and the lists.
        if (e && e.detail && e.detail.isRestored) {
            tabs.Settings.reload();
            tabs.Candidates.reload();
            tabs.History.reload();
        }
    });
}
