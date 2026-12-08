// The dialog's words: the kinds, why a kept name is set aside, the facts of a track, the Commentary name, and the
// server's errors in plain words (never a bare status code).

const TR_KINDS = Object.freeze([
    { value: '', text: 'No kind' },
    { value: 'commentary', text: 'Commentary' },
    { value: 'audio-description', text: 'Audio description' },
    { value: 'isolated-score', text: 'Isolated score' }
]);

function trKindText(kind) {
    const match = TR_KINDS.filter(function (k) {
        return k.value === kind;
    })[0];
    return match ? match.text : String(kind || '');
}

// Why a kept name isn't shown (the server's StaleReason), each with what to do.
const TR_STALE_TEXTS = Object.freeze({
    TrackChanged: 'The file changed and this track isn\'t the one that was renamed.',
    Ambiguous: 'The file changed and another track looks the same, so Track Names can\'t tell which one was renamed.',
    FileNamed: 'The file now gives this track a name of its own.'
});

function trStaleText(reason) {
    return TR_STALE_TEXTS[reason] || 'The file changed since the track was renamed.';
}

// The codec as the dialog's facts write it: short and familiar (AC3, TrueHD, DTS-HD MA).
const TR_CODECS = Object.freeze({
    ac3: 'AC3', eac3: 'EAC3', truehd: 'TrueHD', dts: 'DTS', aac: 'AAC', mp3: 'MP3', mp2: 'MP2', flac: 'FLAC', opus: 'Opus',
    vorbis: 'Vorbis', alac: 'ALAC', pcm_s16le: 'PCM', pcm_s24le: 'PCM', pcm_s16be: 'PCM', pcm_s24be: 'PCM', pcm_bluray: 'PCM',
    pcm_dvd: 'PCM', mlp: 'MLP', wmapro: 'WMA Pro', wmav2: 'WMA'
});

function trCodecText(codec, profile) {
    const key = String(codec || '').toLowerCase();
    const name = TR_CODECS[key] || (key ? key.toUpperCase() : '');
    // DTS's profiles say more than the codec: "DTS-HD MA", "DTS-HD HRA", "DTS-ES".
    if (key === 'dts' && profile && /^DTS/i.test(profile)) {
        return String(profile);
    }

    return name;
}

// The channels as people say them: 1.0, 2.0, 5.1, 7.1; else "N ch".
function trChannelsText(channels) {
    const n = Number(channels);
    if (!n) {
        return '';
    }

    return ({ 1: '1.0', 2: '2.0', 3: '2.1', 6: '5.1', 7: '6.1', 8: '7.1' })[n] || (n + ' ch');
}

// A language code's name in the browser's language (Intl.DisplayNames where it is), else the code; none for und, mis
// and zxx, as Jellyfin.
function trLanguageText(code, localized) {
    const value = String(code || '').trim();
    if (!value || /^(und|mis|zxx)$/i.test(value)) {
        return '';
    }

    if (localized) {
        return String(localized);
    }

    try {
        if (typeof Intl !== 'undefined' && Intl.DisplayNames) {
            const names = new Intl.DisplayNames([(typeof navigator !== 'undefined' && navigator.language) || 'en'], { type: 'language' });
            const name = names.of(trTwoLetter(value));
            if (name && name.toLowerCase() !== value.toLowerCase()) {
                return name.charAt(0).toUpperCase() + name.slice(1);
            }
        }
    } catch (e) {
        // an unknown code: the code itself
    }

    return value;
}

// ISO 639-2 codes Intl knows only in their two-letter form.
const TR_TWO_LETTER = Object.freeze({
    eng: 'en', fre: 'fr', fra: 'fr', ger: 'de', deu: 'de', spa: 'es', ita: 'it', jpn: 'ja', chi: 'zh', zho: 'zh', kor: 'ko',
    rus: 'ru', por: 'pt', dut: 'nl', nld: 'nl', swe: 'sv', nor: 'no', dan: 'da', fin: 'fi', pol: 'pl', cze: 'cs', ces: 'cs',
    hun: 'hu', gre: 'el', ell: 'el', tur: 'tr', heb: 'he', ara: 'ar', hin: 'hi', tha: 'th', ukr: 'uk'
});

function trTwoLetter(code) {
    return TR_TWO_LETTER[code.toLowerCase()] || code;
}

// "English · AC3 · 2.0": the facts of a track, the parts it has.
function trFactsText(track, native) {
    return [
        trLanguageText(track.Language, native && native.LocalizedLanguage),
        trCodecText(track.Codec, track.Profile),
        trChannelsText(track.Channels)
    ].filter(Boolean).join(' · ');
}

// What Jellyfin shows for a track when the item's own streams can't be read: its title, then each of language, codec,
// channels and "Default" that the title doesn't hold already (MediaStream.DisplayTitle's rule).
function trDisplayTitle(track) {
    const parts = [trLanguageText(track.Language), trCodecText(track.Codec, track.Profile), trChannelsText(track.Channels), track.IsDefault ? 'Default' : '']
        .filter(Boolean);
    const title = String(track.Title || '');
    if (!title) {
        return parts.join(' - ');
    }

    return [title].concat(parts.filter(function (part) {
        return title.toLowerCase().indexOf(part.toLowerCase()) < 0;
    })).join(' - ');
}

// The words a pattern may have before {people} that join it to the names ("Commentary with {people}"), dropped when no
// one is known: "Commentary with {people}" is "Commentary", "Audiokommentar mit {people}" is "Audiokommentar".
const TR_JOINING_WORDS = Object.freeze(['with', 'by', 'from', 'featuring', 'feat', 'feat.', 'ft', 'ft.', 'w/', 'and', 'mit', 'von', 'avec',
    'par', 'de', 'con', 'met', 'door', 'di', 'med', 'z']);

// People as a list in words: "A", "A and B", "A, B and C".
function trPeopleText(people) {
    const names = (people || []).map(function (p) {
        return String(p || '').trim();
    }).filter(Boolean);
    if (names.length <= 1) {
        return names.join('');
    }

    return names.slice(0, -1).join(', ') + ' and ' + names[names.length - 1];
}

// The name the Commentary button gives: the pattern with {people} filled in; with no one known, the pattern without
// {people} and its joining word, or "Commentary" when nothing is left. The people come with the AI research
// (1.1); in this version none is known.
function trCommentaryName(pattern, people) {
    const text = String(pattern || '').trim() || TR_DEFAULT_PATTERN;
    const token = '{people}';
    if (text.indexOf(token) < 0) {
        return text;
    }

    const names = trPeopleText(people);
    if (names) {
        return text.split(token).join(names).replace(/\s+/g, ' ').trim();
    }

    const at = text.indexOf(token);
    let before = text.substring(0, at).replace(/\s+$/, '');
    const after = text.substring(at + token.length).split(token).join('').trim();
    const words = before.split(/\s+/);
    if (words.length > 1 && TR_JOINING_WORDS.indexOf(words[words.length - 1].toLowerCase()) >= 0) {
        before = words.slice(0, -1).join(' ');
    }

    const strip = function (value) {
        return value.replace(/^[\s:;,.–—-]+|[\s:;,–—-]+$/g, '');
    };
    const left = strip(before);
    const right = strip(after);
    const result = left && right ? left + ' ' + right : (left || right);
    return result || 'Commentary';
}

// A server error in plain words: { title, detail }. The server's own sentence is kept where it says what to do; the
// status code is never shown.
function trErrorInfo(error) {
    const status = error && typeof error.status === 'number' ? error.status : -1;
    const detail = error && (error.detail || error.title || (status <= 0 ? error.message : '')) || '';
    switch (status) {
        case 0:
            return { title: 'The server can\'t be reached', detail: detail || 'Check the connection and try again.', retry: true };
        case 400:
            return { title: 'That can\'t be saved', detail: detail || 'One of the names can\'t be used.', retry: false };
        case 401:
            return { title: 'You\'re signed out', detail: 'Sign in again to rename tracks.', retry: false };
        case 403:
            return { title: 'Only administrators can rename tracks', detail: '', retry: false };
        case 404:
            return { title: 'This item isn\'t in the library any more', detail: detail, retry: false };
        case 409:
            return { title: 'The tracks changed meanwhile', detail: detail || 'Look at them again and try once more.', retry: true };
        case 503:
            return { title: 'Track Names can\'t save names right now', detail: detail || 'The server\'s log says why.', retry: true };
        default:
            return { title: 'Something went wrong', detail: detail && detail.indexOf('The server returned an error') !== 0 ? detail : 'The server\'s log says why.', retry: true };
    }
}

// The track a 400's sentence names ("Track 2: ..." or "... no audio track 2 ..."), or 0.
function trErrorTrack(error) {
    const text = String(error && (error.detail || error.message) || '');
    const named = /^Track (\d+):/.exec(text) || /no audio track (\d+)/.exec(text);
    return named ? Number(named[1]) : 0;
}

// The sentence of a 400 without its "Track N: " (the row says which track).
function trErrorSentence(error) {
    const text = String(error && (error.detail || error.message) || '');
    const rest = text.replace(/^Track \d+:\s*/, '');
    return rest ? rest.charAt(0).toUpperCase() + rest.slice(1) : text;
}
