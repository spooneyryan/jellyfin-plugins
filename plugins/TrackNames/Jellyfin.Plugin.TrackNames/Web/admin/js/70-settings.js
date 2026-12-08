// The Settings tab: the plugin's settings, saved for every administrator through POST …/Admin/Settings. The Anthropic API
// key is write-only: the server says only whether one is set, the key field is always empty when the tab loads, a key
// typed there is sent once with a save and the field is emptied again, and Remove the key asks first. Every value from
// the server is written as text.
const TR_SETTINGS_SCHEDULES = [
    { value: 'Weekly', text: 'Weekly' },
    { value: 'Daily', text: 'Daily' },
    { value: 'Manual', text: 'Only when run by hand' }
];

const TR_SETTINGS_TARGETS = [
    { value: 'Jellyfin', text: 'In Jellyfin only' },
    { value: 'File', text: 'Also in the file' }
];

// A field: its label, the control (which gets the id) and the hint under it, which describes the control.
function trSettingsField(id, label, control, hint, extras) {
    control.id = id;
    const children = [
        trEl('label', { for: id, text: label }),
        trEl('div', { class: KIT_BUILD.prefix + '-field-row' }, [control].concat(extras || []))
    ];
    if (hint) {
        control.setAttribute('aria-describedby', id + 'Hint');
        children.push(trEl('p', { id: id + 'Hint', class: trClass('hint'), text: hint }));
    }

    return trEl('div', { class: KIT_BUILD.prefix + '-field' }, children);
}

// An on/off setting: a button with the switch role (a button, so the D-pad's OK and a keyboard's Enter press it, which a
// checkbox doesn't take), saying On or Off.
function trSwitch(onChange) {
    let on = false;
    const button = kit.button('Off', {
        className: trClass('switch'),
        onClick: function () {
            set(!on);
            onChange();
        }
    });
    button.setAttribute('role', 'switch');

    function set(value) {
        on = !!value;
        button.setAttribute('aria-checked', on ? 'true' : 'false');
        button.textContent = on ? 'On' : 'Off';
    }

    set(false);
    return { element: button, get: function () { return on; }, set: set };
}

// A select's options and its saved value, which keeps an option of its own when this version doesn't know it: a save
// never changes a value the administrator didn't change.
function trSettingsOptions(select, choices, value) {
    kit.clear(select);
    choices.forEach(function (choice) {
        select.append(trEl('option', { value: choice.value, text: choice.text }));
    });
    const known = choices.some(function (choice) {
        return choice.value === value;
    });
    if (value && !known) {
        select.append(trEl('option', { value: value, text: value + ' (set by a newer version)' }));
    }

    select.value = value || choices[0].value;
}

function trLines(text) {
    return String(text || '').split(/\r?\n/).map(function (line) {
        return line.trim();
    }).filter(function (line) {
        return line.length > 0;
    });
}

function trSettingsTab() {
    let saved = null;
    let savedValues = null;
    let loading = null;
    let busy = false;

    const message = trEl('div', { id: 'TrackNamesSettingsMessage' });
    const contextMenu = trSwitch(changed);
    const namePattern = kit.input({ maxlength: '120', spellcheck: 'false', autocomplete: 'off' });
    const commentaryFlag = trSwitch(changed);
    const words = kit.textarea({ rows: '6', spellcheck: 'false', autocomplete: 'off' });
    const schedule = kit.select({}, []);
    const mkvToolNix = kit.input({ spellcheck: 'false', autocomplete: 'off', placeholder: 'Empty: where MKVToolNix installs itself' });
    const keyStatus = trEl('p', { id: 'TrackNamesSettingsKeyStatus', class: trClass('key-status') });
    // A password field, so the key isn't shown while it is typed; new-password, so the browser offers no saved login.
    const key = kit.input({ type: 'password', autocomplete: 'new-password', spellcheck: 'false', placeholder: 'Paste a new key to set or replace it' });
    const removeKey = kit.button('Remove the key', { onClick: onRemoveKey });
    removeKey.id = 'TrackNamesSettingsKeyRemove';
    const model = kit.input({ maxlength: '100', spellcheck: 'false', autocomplete: 'off' });
    const searches = kit.input({ type: 'number', min: '1', max: '20', step: '1', inputmode: 'numeric', class: trClass('number') });
    const cap = kit.input({ type: 'number', min: '0', max: '1000', step: '0.01', inputmode: 'decimal', class: trClass('number') });
    const autoApply = trSwitch(changed);
    const autoTarget = kit.select({}, []);
    const confidence = kit.input({ type: 'number', min: '0.5', max: '1', step: '0.01', inputmode: 'decimal', class: trClass('number') });
    const webUi = trSwitch(changed);
    const anchorReports = trSwitch(changed);
    const save = kit.button('Save', { variant: 'primary', onClick: onSave });
    save.id = 'TrackNamesSettingsSave';
    const discard = kit.button('Discard changes', {
        onClick: function () {
            if (!busy && saved && discard.getAttribute('aria-disabled') !== 'true') {
                fill(saved);
                kit.clear(message);
            }
        }
    });
    discard.id = 'TrackNamesSettingsDiscard';
    [schedule, autoTarget].forEach(function (select) {
        select.addEventListener('change', changed);
    });
    [namePattern, words, mkvToolNix, key, model, searches, cap, confidence].forEach(function (field) {
        field.addEventListener('input', changed);
    });

    const form = trEl('div', { id: 'TrackNamesSettingsForm', hidden: true }, [
        trEl('h4', { class: trClass('heading'), text: 'Renaming' }),
        trSettingsField('TrackNamesSettingsContextMenu', 'Rename audio tracks in the item menu', contextMenu.element,
            'The "Rename audio tracks…" entry on an item\'s menu and details page, for administrators.'),
        trSettingsField('TrackNamesSettingsNamePattern', 'Name for a commentary track', namePattern,
            '{people} stands for the people on the track; with none known the name is "Commentary".'),
        trSettingsField('TrackNamesSettingsWords', 'Words of a generic track name', words,
            'One word per line, compared ignoring case. A track whose name is only these words, such as "ENG - DOLBY", looks unnamed.'),
        trSettingsField('TrackNamesSettingsSchedule', 'Look for unnamed commentary tracks', schedule,
            'How often the library is checked for tracks that look like unnamed commentaries. The check reads Jellyfin\'s database only.'),
        trEl('h4', { class: trClass('heading'), text: 'Writing names into files' }),
        trSettingsField('TrackNamesSettingsCommentaryFlag', 'Set the commentary flag', commentaryFlag.element,
            'A name written into a file also marks the track as a commentary, which Plex, Kodi and mpv read.'),
        trSettingsField('TrackNamesSettingsMkvToolNix', 'MKVToolNix folder', mkvToolNix,
            'The folder that holds mkvpropedit (mkvpropedit.exe on Windows). Empty: it is looked for where MKVToolNix installs itself: in Program Files on Windows, in /usr/bin and /usr/local/bin on Linux.'),
        trEl('h4', { class: trClass('heading'), text: 'AI research' }),
        trEl('p', { id: 'TrackNamesSettingsAiLater', class: trClass('hint'), text: 'The AI research comes in a later version: nothing in this version uses these settings yet.' }),
        trSettingsField('TrackNamesSettingsKey', 'Anthropic API key', key,
            'Your own key from the Anthropic Console, ideally one with its own spending limit. It is kept on the server and never shown again, here or anywhere else.',
            [removeKey]),
        keyStatus,
        trSettingsField('TrackNamesSettingsModel', 'Claude model', model, 'The model id, such as claude-opus-5-5.'),
        trSettingsField('TrackNamesSettingsSearches', 'Web searches per movie', searches, 'At most this many searches for one movie: 1 to 20.'),
        trSettingsField('TrackNamesSettingsCap', 'Monthly spending cap (US dollars)', cap, 'The research stops for the month before it would spend more: 0 to 1000.'),
        trSettingsField('TrackNamesSettingsAutoApply', 'Apply confident proposals without review', autoApply.element,
            'Off: every proposal waits on the Review tab.'),
        trSettingsField('TrackNamesSettingsAutoTarget', 'Where an automatic rename goes', autoTarget, null),
        trSettingsField('TrackNamesSettingsConfidence', 'Lowest confidence to apply without review', confidence, 'From 0.5 to 1, such as 0.85.'),
        trEl('h4', { class: trClass('heading'), text: 'Web client' }),
        trSettingsField('TrackNamesSettingsWebUi', 'Add Track Names to the web client', webUi.element,
            'Its script in every page of the web client, which brings the "Rename audio tracks…" entry and its dialog. Off: no script; this page and the API still work. A browser takes a change when it next loads the web client.'),
        trSettingsField('TrackNamesSettingsAnchorReports', 'Report missing web client elements', anchorReports.element,
            'A browser tells the server when a part of the web client the script needs is missing; Diagnostics lists them, and the log has one warning for each. Off: browsers still warn in their console.'),
        trEl('div', { class: trClass('actions') }, [save, discard])
    ]);

    const element = trEl('div', { class: trClass('section') }, [
        trEl('h3', { class: trClass('heading'), text: 'Settings' }),
        trEl('p', { class: trClass('hint'), text: 'These settings are the server\'s, for every administrator.' }),
        message,
        form
    ]);

    function say(kind, text, action) {
        kit.clear(message);
        message.append(kit.notice({ kind: kind, text: text, action: action }));
    }

    function setBusy(value) {
        busy = value;
        save.setAttribute('aria-disabled', busy || !saved ? 'true' : 'false');
        removeKey.setAttribute('aria-disabled', busy || !saved ? 'true' : 'false');
        discard.setAttribute('aria-disabled', busy || !isDirty() ? 'true' : 'false');
    }

    // One request of the tab's at a time; a failure is said in the message area.
    function run(work) {
        if (busy) {
            return Promise.resolve();
        }

        setBusy(true);
        return Promise.resolve().then(work).then(null, function (error) {
            say('error', trErrorText(error));
        }).then(function () {
            setBusy(false);
        });
    }

    function load() {
        if (loading) {
            return loading;
        }

        if (!saved) {
            say('info', 'Loading…');
        }

        loading = kit.settle(trGet('Admin/Settings')).then(function (result) {
            loading = null;
            if (result.ok) {
                fill(result.value || {});
                if (message.textContent === 'Loading…') {
                    kit.clear(message);
                }
            } else {
                say('error', trErrorText(result.error), { label: 'Retry', onClick: load });
            }

            if (saved) {
                form.removeAttribute('hidden');
            }

            setBusy(busy);
        });
        return loading;
    }

    // The fields from the saved settings; the key field is always emptied.
    function fill(settings) {
        saved = settings;
        contextMenu.set(settings.EnableContextMenu !== false);
        namePattern.value = String(settings.NamePattern || '');
        words.value = (settings.GenericNameWords || []).map(String).join('\n');
        trSettingsOptions(schedule, TR_SETTINGS_SCHEDULES, settings.CandidateScanSchedule);
        commentaryFlag.set(settings.SetCommentaryFlag !== false);
        mkvToolNix.value = String(settings.MkvToolNixFolder || '');
        key.value = '';
        keyStatus.textContent = settings.AnthropicApiKeySet === true
            ? 'A key is set. Paste a new one above to replace it.'
            : 'No key is set: the AI research is off until you add one.';
        kit.setHidden(removeKey, settings.AnthropicApiKeySet !== true);
        model.value = String(settings.Model || '');
        searches.value = String(typeof settings.MaxSearchesPerItem === 'number' ? settings.MaxSearchesPerItem : 8);
        cap.value = String(typeof settings.MonthlyCapUsd === 'number' ? settings.MonthlyCapUsd : 10);
        autoApply.set(settings.AutoApply === true);
        trSettingsOptions(autoTarget, TR_SETTINGS_TARGETS, settings.AutoApplyTarget);
        confidence.value = String(typeof settings.AutoApplyMinConfidence === 'number' ? settings.AutoApplyMinConfidence : 0.85);
        webUi.set(settings.EnableWebUi !== false);
        anchorReports.set(settings.ReportWebAnchorProblems !== false);
        savedValues = JSON.stringify(values());
        changed();
    }

    // The fields' values as the API takes them, the numbers as typed; the key only when one was typed.
    function values() {
        const body = {
            EnableContextMenu: contextMenu.get(),
            NamePattern: namePattern.value,
            GenericNameWords: trLines(words.value),
            CandidateScanSchedule: schedule.value,
            SetCommentaryFlag: commentaryFlag.get(),
            MkvToolNixFolder: mkvToolNix.value,
            Model: model.value,
            MaxSearchesPerItem: String(searches.value).trim(),
            MonthlyCapUsd: String(cap.value).trim(),
            AutoApply: autoApply.get(),
            AutoApplyTarget: autoTarget.value,
            AutoApplyMinConfidence: String(confidence.value).trim(),
            EnableWebUi: webUi.get(),
            ReportWebAnchorProblems: anchorReports.get()
        };
        if (key.value.trim()) {
            body.AnthropicApiKey = key.value.trim();
        }

        return body;
    }

    function isDirty() {
        return !!saved && savedValues !== null && JSON.stringify(values()) !== savedValues;
    }

    function changed() {
        discard.setAttribute('aria-disabled', busy || !isDirty() ? 'true' : 'false');
    }

    // The numbers, checked here so a typo never leaves the page; the server checks every value again.
    function numbers(body) {
        const checks = [
            { field: 'MaxSearchesPerItem', control: searches, ok: /^\d{1,2}$/.test(body.MaxSearchesPerItem) && Number(body.MaxSearchesPerItem) >= 1 && Number(body.MaxSearchesPerItem) <= 20, text: 'Web searches per movie must be a whole number from 1 to 20.' },
            { field: 'MonthlyCapUsd', control: cap, ok: /^\d{1,4}(\.\d{1,2})?$/.test(body.MonthlyCapUsd) && Number(body.MonthlyCapUsd) <= 1000, text: 'The monthly spending cap must be an amount from 0 to 1000, in dollars and cents.' },
            { field: 'AutoApplyMinConfidence', control: confidence, ok: /^(\d+(\.\d+)?|\.\d+)$/.test(body.AutoApplyMinConfidence) && Number(body.AutoApplyMinConfidence) >= 0.5 && Number(body.AutoApplyMinConfidence) <= 1, text: 'The lowest confidence must be a number from 0.5 to 1, such as 0.85.' }
        ];
        for (let i = 0; i < checks.length; i++) {
            if (!checks[i].ok) {
                say('error', checks[i].text);
                checks[i].control.focus();
                return false;
            }

            body[checks[i].field] = Number(body[checks[i].field]);
        }

        return true;
    }

    function onSave() {
        if (busy || !saved || save.getAttribute('aria-disabled') === 'true') {
            return;
        }

        const body = values();
        if (!numbers(body)) {
            return;
        }

        const keySent = Object.prototype.hasOwnProperty.call(body, 'AnthropicApiKey');
        run(function () {
            return trPost('Admin/Settings', body).then(function (settings) {
                fill(settings || {});
                say('info', keySent ? 'Saved. The new API key is set.' : 'Saved.');
            });
        });
    }

    function onRemoveKey() {
        if (busy || !saved || removeKey.getAttribute('aria-disabled') === 'true') {
            return;
        }

        kit.confirm({
            title: 'Remove the API key?',
            message: 'The AI research stops until a key is set again.',
            confirmLabel: 'Remove the key',
            danger: true,
            returnFocus: key
        }).then(function (yes) {
            if (!yes) {
                return;
            }

            run(function () {
                return trPost('Admin/Settings', { ClearAnthropicApiKey: true }).then(function (settings) {
                    // Only the key changed on the server: the other fields keep what was typed.
                    const typed = values();
                    saved = settings || {};
                    fill(saved);
                    say('info', 'The API key is removed.');
                    restore(typed);
                });
            });
        });
    }

    // Puts back fields typed but not saved, after a fill from the server (the key's removal).
    function restore(typed) {
        namePattern.value = typed.NamePattern;
        words.value = typed.GenericNameWords.join('\n');
        mkvToolNix.value = typed.MkvToolNixFolder;
        model.value = typed.Model;
        searches.value = typed.MaxSearchesPerItem;
        cap.value = typed.MonthlyCapUsd;
        confidence.value = typed.AutoApplyMinConfidence;
        contextMenu.set(typed.EnableContextMenu);
        commentaryFlag.set(typed.SetCommentaryFlag);
        autoApply.set(typed.AutoApply);
        webUi.set(typed.EnableWebUi);
        anchorReports.set(typed.ReportWebAnchorProblems);
        schedule.value = typed.CandidateScanSchedule;
        autoTarget.value = typed.AutoApplyTarget;
        changed();
    }

    return {
        element: element,
        update: function () {},
        load: load,
        // The settings as last read or saved (null before the first answer), for the other tabs' words.
        current: function () {
            return saved;
        },
        // A view jellyfin-web kept and shows again: the settings again, unless the form has changes.
        reload: function () {
            if (!isDirty()) {
                load();
            }
        }
    };
}
