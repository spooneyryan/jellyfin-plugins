// node --test scripts/tests/plugin-build.test.mjs (run by tests/Repo.Tests ScriptsTests).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { buildFileFor, buildFileOfLine, sandboxLine } from '../plugin-build.mjs';

function sandbox(webVersion) {
    const root = fs.mkdtempSync(path.join(os.tmpdir(), 'plugin-build-'));
    if (webVersion !== null) fs.writeFileSync(path.join(root, 'web.version'), webVersion);
    return root;
}

test('a sandbox on Jellyfin 12 reads build.12.yaml, one on 10.11 build.yaml', () => {
    for (const [text, line] of [['12.4.0.0|abc', '12'], ['\uFEFF12.4.0.0|abc\n', '12'], ['13.0.0.0|x', '12'], ['10.11.5.0|abc', '10.11']]) {
        const root = sandbox(text);
        try {
            assert.equal(sandboxLine(root), line, text);
            assert.equal(buildFileFor(root), line === '12' ? 'build.12.yaml' : 'build.yaml', text);
        } finally {
            fs.rmSync(root, { recursive: true, force: true });
        }
    }
});

test('a sandbox that never started, or an unreadable web.version, is the default 10.11 line', () => {
    for (const text of [null, '', 'garbage']) {
        const root = sandbox(text);
        try {
            assert.equal(sandboxLine(root), '10.11', String(text));
        } finally {
            fs.rmSync(root, { recursive: true, force: true });
        }
    }
});

test('the two lines and nothing else', () => {
    assert.equal(buildFileOfLine('12'), 'build.12.yaml');
    assert.equal(buildFileOfLine('10.11'), 'build.yaml');
    assert.throws(() => buildFileOfLine('11'), /unknown Jellyfin line/);
});
