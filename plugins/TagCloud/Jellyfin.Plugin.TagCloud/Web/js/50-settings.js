// The settings panel: every choice of the cloud's look, applied live while the panel is open. Lists are
// selects and numbers are sliders with their value beside them, so each works with a mouse, a finger and a TV remote.

function tcRange(label, value, min, max, step, format, onInput) {
    const output = h('span', { class: 'jftc-range-value', text: format(value) });
    const input = h('input', { type: 'range', class: 'jftc-range', min: String(min), max: String(max), step: String(step), value: String(value), 'aria-label': label });
    input.addEventListener('input', function () {
        const n = Number(input.value);
        output.textContent = format(n);
        onInput(n);
    });
    return kit.field(label, input, [output]);
}

function tcSelectField(label, list, value, onChange) {
    const select = kit.select({ 'aria-label': label }, list.map(function (choice) {
        return { value: choice.value, text: choice.text };
    }));
    select.value = value;
    select.addEventListener('change', function () {
        onChange(select.value);
    });
    return kit.field(label, select);
}

// A slider over a number of the look, across its range (TC_LOOK_RANGES), shown as scale times the value.
function tcLookRange(label, look, name, step, scale, format, onInput) {
    const range = TC_LOOK_RANGES[name];
    return tcRange(label, look[name] * scale, range.min * scale, range.max * scale, step, format, function (n) {
        onInput(name, n / scale);
    });
}

function tcSection(title, children) {
    return h('section', { class: 'jftc-settings-section' }, [h('h4', { class: 'jftc-settings-title', text: title })].concat(children));
}

// Opens the panel over the page. getLook() reads the look shown; onChange(look) is called with each new look.
function openTcSettings(getLook, onChange, maxWordsLimit) {
    const dialog = kit.dialog({ title: 'Cloud settings', scopedKeys: true });
    const content = h('div', { class: 'jftc-settings' });
    const apply = function (patch) {
        onChange(tcNormalizeLook(Object.assign({}, getLook(), patch), maxWordsLimit));
    };
    const change = function (patch) {
        apply(patch);
        render();
    };
    // A slider applies as it moves, without drawing the panel again under the finger.
    const slide = function (name, value) {
        const patch = {};
        patch[name] = value;
        apply(patch);
    };
    const pct = function (n) {
        return Math.round(n) + ' %';
    };
    const em = function (n) {
        return (Math.round(n * 100) / 100) + ' em';
    };
    const rem = function (n) {
        return (Math.round(n * 100) / 100) + ' rem';
    };

    function render() {
        const look = getLook();
        const packed = look.Arrangement === 'Packed';
        const focused = document.activeElement && content.contains(document.activeElement) ? document.activeElement.getAttribute('aria-label') : null;
        content.textContent = '';
        kit.append(content,
            tcSection('Layout', [
                tcSelectField('Arrangement', TC_ARRANGEMENTS, look.Arrangement, function (v) {
                    change({ Arrangement: v });
                }),
                packed ? tcSelectField('Shape', TC_SHAPES, look.Shape, function (v) {
                    change({ Shape: v });
                }) : tcSelectField('Order', TC_ORDERS, look.Order, function (v) {
                    change({ Order: v });
                }),
                packed ? tcLookRange('Mix sizes', look, 'SizeMixing', 10, 100, pct, slide) : null
            ]),
            tcSection('Spacing', [
                tcLookRange('Word spacing', look, 'WordSpacing', 0.05, 1, em, slide),
                tcLookRange('Line spacing', look, 'LineSpacing', 0.05, 1, em, slide)
            ]),
            tcSection('Text', [
                tcSelectField('Letter case', TC_TEXT_CASES, look.TextCase, function (v) {
                    change({ TextCase: v });
                }),
                tcSelectField('Font', TC_FONTS, look.Font, function (v) {
                    change({ Font: v });
                })
            ]),
            tcSection('Size', [
                tcLookRange('Largest word', look, 'MaxFontSize', 0.25, 1, rem, slide),
                tcLookRange('Smallest word', look, 'MinFontSize', 0.05, 1, rem, slide),
                tcSelectField('Scale', TC_SCALES, look.Scale, function (v) {
                    change({ Scale: v });
                })
            ]),
            tcSection('Colours', [
                tcSelectField('Palette', TC_PALETTES, look.Palette, function (v) {
                    change({ Palette: v });
                }),
                tcSelectField('Colour by', TC_COLOR_BYS, look.ColorBy, function (v) {
                    change({ ColorBy: v });
                }),
                tcSelectField('Background', TC_BACKGROUNDS, look.Background, function (v) {
                    change({ Background: v });
                })
            ]),
            h('div', { class: 'jftc-settings-actions' }, [
                // The defaults, keeping the word count the viewer chose.
                kit.button('Reset to defaults', {
                    onClick: function () {
                        change(Object.assign({}, TC_LOOK_DEFAULTS, { MaxWords: getLook().MaxWords, Seed: getLook().Seed }));
                    }
                }),
                kit.button('Done', { variant: 'primary', onClick: dialog.close })
            ]));
        if (focused) {
            const again = content.querySelector('[aria-label="' + focused.replace(/"/g, '') + '"]');
            if (again) {
                again.focus();
            }
        }
    }

    dialog.body.append(content);
    render();
    return dialog;
}
