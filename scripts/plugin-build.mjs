// Which of a plugin's two build files describes the build a sandbox runs. Every plugin has build.yaml (Jellyfin 10.11,
// 1.x) and build.12.yaml (Jellyfin 12, 2.x); dev-server.ps1 deploys the line of the Jellyfin it runs, and records that
// Jellyfin's file version in the sandbox's web.version ("12.4.0.0|<sha>"), as Deploy-Plugin.ps1 and Package-Release.ps1
// pick build.12.yaml for -JellyfinTarget 12. A probe that compares what the server reports with a build file (a version)
// reads the one this returns. Node 22 built-ins only; it only reads.
import fs from 'node:fs';
import path from 'node:path';

// The Jellyfin line of a sandbox folder (.sandbox/<name>): '12' when its web.version names Jellyfin 12 or later,
// otherwise '10.11', the line a plain build makes (also for a sandbox that has never started).
export function sandboxLine(sandboxRoot) {
    let text = '';
    try {
        text = fs.readFileSync(path.join(sandboxRoot, 'web.version'), 'utf8');
    } catch {
        return '10.11';
    }
    const major = Number.parseInt(text.replace(/^\uFEFF/, '').trim().split('.')[0], 10);
    return Number.isFinite(major) && major >= 12 ? '12' : '10.11';
}

// The build file's name for a line: build.12.yaml for '12', build.yaml for '10.11'.
export function buildFileOfLine(line) {
    if (line === '12') return 'build.12.yaml';
    if (line === '10.11') return 'build.yaml';
    throw new Error(`unknown Jellyfin line ${line} (10.11 or 12)`);
}

// The build file of the line a sandbox runs.
export function buildFileFor(sandboxRoot) {
    return buildFileOfLine(sandboxLine(sandboxRoot));
}
