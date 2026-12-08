#!/usr/bin/env node
// Docker smoke test: every plugin built for Jellyfin 12 (build.12.yaml), installed in Jellyfin's official Docker image,
// and each one confirmed to load. CI's docker-smoke job runs it on Linux; it also runs by hand against a local Docker
// (Linux, macOS, or Windows with Docker Desktop).
//
//   node scripts/docker-smoke.mjs [--image jellyfin/jellyfin:12.4] [--port 8296] [--work <folder>] [--timeout <s>]
//                                 [--no-build] [--prepare-only] [--keep]
//
// 1. Builds each plugin with `dotnet publish -c Release -p:JellyfinTarget=12` and lays it out the way Jellyfin installs
//    a plugin: <work>/config/plugins/<Name>_<version>/ with build.12.yaml's DLLs, image.png and a meta.json built from
//    build.12.yaml (the fields Deploy-Plugin.ps1 and Package-Release.ps1 write).
//    --prepare-only stops here, so the folder can be looked at or mounted by hand.
// 2. Starts the image with <work>/config mounted as /config (the image's data folder) and <work>/cache as /cache, on
//    127.0.0.1:<port>, as the current user off Windows (so the files it writes stay removable), and waits until
//    GET /System/Info/Public answers. That says only that the process is up: while Jellyfin starts (database, migrations,
//    plugins), its start-up server answers that route and 503 to every other one.
// 3. Checks each plugin: its anonymous script route answers 200 with JavaScript (the route prefix is read from the
//    plugin's *Kit.cs; asked again until it does, the container stops or --timeout, counted from the container's start,
//    runs out), the container log says it was loaded, no error entry in the log names it, and the meta.json Jellyfin
//    keeps for it says Active. The script route is the one the plugin's controllers declare (scriptRoute): GET
//    /<RoutePrefix>/ClientScript, the web client's script (every plugin has one now, Track Names' since 0.12.8), or for
//    a plugin without one (a Dashboard page only) GET /<RoutePrefix>/AdminScript, its Dashboard page's module.
// 4. Prints one line per check (a failed request with its last answer), the log lines that matter when one fails, and
//    exits 1 when any check failed. The container is removed at the end unless --keep.
//
// It only talks to the container it starts, on loopback. At the start it deletes <work>/config, <work>/cache and, unless
// --no-build, <work>/build/<Plugin>. The work folder must be inside this checkout and be the default one, a new or empty
// folder, or one this script used before (it leaves a .docker-smoke-work file in each), so it never deletes inside
// another folder of the checkout.
import { spawnSync } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const repoRoot = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const PRODUCTION_PORT = 8096;
const DEFAULT_WORK = path.join(repoRoot, 'artifacts', 'docker-smoke');
// The file that marks a folder as this script's work folder.
export const WORK_MARKER = '.docker-smoke-work';

function usage() {
    return 'usage: node scripts/docker-smoke.mjs [--image <image>] [--port <port>] [--work <folder>] [--timeout <seconds>] [--no-build] [--prepare-only] [--keep]';
}

export function parseArgs(argv) {
    const opts = { image: 'jellyfin/jellyfin:12.4', port: 8296, work: DEFAULT_WORK, build: true, prepareOnly: false, keep: false, timeout: 300 };
    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        const value = () => {
            if (i + 1 >= argv.length) throw new Error(`${arg} needs a value. ${usage()}`);
            return argv[++i];
        };
        if (arg === '--image') opts.image = value();
        else if (arg === '--port') opts.port = Number(value());
        else if (arg === '--work') opts.work = path.resolve(value());
        else if (arg === '--timeout') opts.timeout = Number(value());
        else if (arg === '--no-build') opts.build = false;
        else if (arg === '--prepare-only') opts.prepareOnly = true;
        else if (arg === '--keep') opts.keep = true;
        else if (arg === '--help' || arg === '-h') { console.log(usage()); process.exit(0); }
        else throw new Error(`Unknown argument ${arg}. ${usage()}`);
    }
    if (!Number.isInteger(opts.port) || opts.port < 1024 || opts.port > 65535) throw new Error(`--port ${opts.port} isn't a port from 1024 to 65535.`);
    // The port a Jellyfin server normally listens on: never this test's.
    if (opts.port === PRODUCTION_PORT) throw new Error(`--port ${PRODUCTION_PORT} is the port of an installed Jellyfin; pick another.`);
    checkWorkFolder(opts.work);
    if (!Number.isFinite(opts.timeout) || opts.timeout <= 0) throw new Error('--timeout takes seconds.');
    return opts;
}

// The work folder is emptied in part (install()), so it must be inside the checkout and be the default folder, a folder
// that isn't there yet or is empty, or one with this script's marker: never .git, a plugin's or another folder that holds
// something else.
export function checkWorkFolder(work, { root = repoRoot, defaultWork = DEFAULT_WORK } = {}) {
    const relative = path.relative(root, work);
    if (!relative || relative.startsWith('..') || path.isAbsolute(relative)) throw new Error(`--work ${work} must be a folder inside ${root}.`);
    if (path.resolve(work) === path.resolve(defaultWork) || !fs.existsSync(work)) return;
    if (!fs.statSync(work).isDirectory()) throw new Error(`--work ${work} is a file, not a folder.`);
    if (fs.existsSync(path.join(work, WORK_MARKER)) || fs.readdirSync(work).length === 0) return;
    throw new Error(`--work ${work} holds files and isn't a work folder of this script (it has no ${WORK_MARKER}); pick a new or empty folder.`);
}

// The top-level scalar and list fields of a build file (the files are flat YAML, written by hand).
function readBuildFile(file) {
    const text = fs.readFileSync(file, 'utf8').replace(/\r\n/g, '\n');
    const scalar = (key) => {
        const match = text.match(new RegExp(`^${key}:\\s*"?([^"\\n]*)"?\\s*$`, 'm'));
        return match ? match[1].trim() : null;
    };
    const block = (key) => {
        const match = text.match(new RegExp(`^${key}:\\s*[>|]-?\\s*\\n((?:[ \\t]+.*\\n?|\\n)*)`, 'm'));
        if (!match) return scalar(key);
        const lines = match[1].replace(/\n+$/, '').split('\n');
        const indent = Math.min(...lines.filter((l) => l.trim()).map((l) => l.match(/^\s*/)[0].length));
        return lines.map((l) => l.slice(indent)).join('\n');
    };
    const list = (key) => {
        const match = text.match(new RegExp(`^${key}:\\s*\\n((?:-\\s.*\\n?)+)`, 'm'));
        return match ? match[1].trim().split('\n').map((l) => l.replace(/^-\s*"?|"?\s*$/g, '')) : [];
    };
    return {
        name: scalar('name'), guid: scalar('guid'), version: scalar('version'), targetAbi: scalar('targetAbi'),
        overview: scalar('overview'), description: block('description'), category: scalar('category'), owner: scalar('owner'),
        changelog: block('changelog'), artifacts: list('artifacts'),
    };
}

// The anonymous script route a plugin's controllers declare ([HttpGet("ClientScript")] or [HttpGet("AdminScript")] in
// its Api/*.cs): ClientScript when it has one, else AdminScript, else null (nothing to ask).
export function scriptRoute(controllerSources) {
    const declares = (route) => controllerSources.some((source) => source.includes(`[HttpGet("${route}")]`));
    if (declares('ClientScript')) return 'ClientScript';
    if (declares('AdminScript')) return 'AdminScript';
    return null;
}

function controllerSources(projectFolder) {
    const api = path.join(projectFolder, 'Api');
    if (!fs.existsSync(api)) return [];
    return fs.readdirSync(api, { withFileTypes: true })
        .filter((f) => f.isFile() && f.name.endsWith('.cs'))
        .map((f) => fs.readFileSync(path.join(api, f.name), 'utf8'));
}

// Every plugin built for Jellyfin 12 (a build.12.yaml), with its project, route prefix, script route and build file.
export function findPlugins(root = path.join(repoRoot, 'plugins')) {
    return fs.readdirSync(root, { withFileTypes: true })
        .filter((d) => d.isDirectory() && fs.existsSync(path.join(root, d.name, 'build.12.yaml')))
        .map((d) => {
            const folder = path.join(root, d.name);
            const project = path.join(folder, `Jellyfin.Plugin.${d.name}`, `Jellyfin.Plugin.${d.name}.csproj`);
            const kitFile = path.join(folder, `Jellyfin.Plugin.${d.name}`, `${d.name}Kit.cs`);
            const kit = fs.existsSync(kitFile) ? fs.readFileSync(kitFile, 'utf8') : '';
            const prefix = (kit.match(/RoutePrefix\s*=\s*"([A-Za-z0-9]+)"/) || [])[1] || null;
            const script = scriptRoute(controllerSources(path.dirname(project)));
            return { folder: d.name, project, prefix, script, build: readBuildFile(path.join(folder, 'build.12.yaml')), image: path.join(folder, 'image.png') };
        })
        .sort((a, b) => a.folder.localeCompare(b.folder));
}

function run(command, args, { quiet = false, allowFailure = false } = {}) {
    const result = spawnSync(command, args, { cwd: repoRoot, encoding: 'utf8', maxBuffer: 64 * 1024 * 1024 });
    if (result.error) throw new Error(`${command} could not be started: ${result.error.message}`);
    if (!quiet && result.stdout) process.stdout.write(result.stdout);
    if (result.status !== 0 && !allowFailure) {
        throw new Error(`${command} ${args.join(' ')} failed (exit ${result.status}):\n${(result.stderr || result.stdout || '').trim()}`);
    }
    return result;
}

function install(plugins, opts) {
    const pluginsDir = path.join(opts.work, 'config', 'plugins');
    fs.mkdirSync(opts.work, { recursive: true });
    fs.writeFileSync(path.join(opts.work, WORK_MARKER), 'The work folder of scripts/docker-smoke.mjs, which deletes its config, cache and build folders when it runs.\n');
    fs.rmSync(path.join(opts.work, 'config'), { recursive: true, force: true });
    fs.rmSync(path.join(opts.work, 'cache'), { recursive: true, force: true });
    fs.mkdirSync(path.join(opts.work, 'cache'), { recursive: true });
    fs.mkdirSync(pluginsDir, { recursive: true });
    for (const plugin of plugins) {
        const output = path.join(opts.work, 'build', plugin.folder);
        if (opts.build) {
            fs.rmSync(output, { recursive: true, force: true });
            console.log(`Building ${plugin.build.name} ${plugin.build.version} for Jellyfin 12`);
            run('dotnet', ['publish', plugin.project, '-c', 'Release', '-o', output, '--nologo', '-v', 'quiet', '-p:JellyfinTarget=12'], { quiet: true });
        }
        // As Deploy-Plugin.ps1 does: nothing but build.12.yaml's DLLs may ship.
        const extra = fs.existsSync(output) ? fs.readdirSync(output, { recursive: true }).map(String).filter((f) => /\.dll$/i.test(f) && !plugin.build.artifacts.includes(f)) : [];
        if (extra.length > 0) throw new Error(`The ${plugin.folder} build has DLLs build.12.yaml doesn't list: ${extra.join(', ')}.`);
        const target = path.join(pluginsDir, `${plugin.build.name}_${plugin.build.version}`);
        fs.mkdirSync(target, { recursive: true });
        for (const dll of plugin.build.artifacts) {
            const source = path.join(output, dll);
            if (!fs.existsSync(source)) throw new Error(`build.12.yaml lists ${dll}, but ${output} has no such file${opts.build ? '' : ' (run without --no-build)'}.`);
            fs.copyFileSync(source, path.join(target, dll));
            const pdb = source.replace(/\.dll$/i, '.pdb');
            if (fs.existsSync(pdb)) fs.copyFileSync(pdb, path.join(target, path.basename(pdb)));
        }
        const meta = {
            category: plugin.build.category,
            changelog: (plugin.build.changelog || '').trimEnd(),
            description: (plugin.build.description || '').trimEnd(),
            guid: plugin.build.guid,
            name: plugin.build.name,
            overview: (plugin.build.overview || '').trimEnd(),
            owner: plugin.build.owner,
            targetAbi: plugin.build.targetAbi,
            timestamp: new Date().toISOString().replace(/\.\d+Z$/, 'Z'),
            version: plugin.build.version,
            status: 'Active',
            autoUpdate: false,
            assemblies: plugin.build.artifacts,
        };
        if (fs.existsSync(plugin.image)) {
            fs.copyFileSync(plugin.image, path.join(target, 'image.png'));
            meta.imagePath = 'image.png';
        }
        fs.writeFileSync(path.join(target, 'meta.json'), JSON.stringify(meta, null, 2) + '\n');
        plugin.installed = target;
    }
    return pluginsDir;
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

// Asks until the answer is ready, the deadline has passed or the container has stopped, at least once; returns the last
// answer.
export async function waitFor(ask, isReady, { deadline, stopped = () => false, pauseMs = 2000, now = Date.now, pause = sleep }) {
    for (;;) {
        const answer = await ask();
        if (isReady(answer) || now() >= deadline || stopped()) return answer;
        await pause(pauseMs);
    }
}

async function get(url) {
    try {
        const response = await fetch(url, { redirect: 'manual', signal: AbortSignal.timeout(10000) });
        return { status: response.status, type: response.headers.get('content-type') || '', text: await response.text() };
    } catch (error) {
        return { status: 0, type: '', text: String(error && error.message ? error.message : error) };
    }
}

// Jellyfin's console log: "[HH:mm:ss] [LVL] [thread] Source: message", an exception's lines after it.
function logEntries(log) {
    const entries = [];
    for (const line of log.replace(/\r\n/g, '\n').split('\n')) {
        const head = line.match(/^\[[^\]]*\] \[([A-Z]{3})\]/);
        if (head || entries.length === 0) entries.push({ level: head ? head[1] : '', lines: [line] });
        else entries[entries.length - 1].lines.push(line);
    }
    return entries;
}

async function main() {
    const opts = parseArgs(process.argv.slice(2));
    const plugins = findPlugins();
    if (plugins.length === 0) throw new Error('No plugins/*/build.12.yaml found.');
    for (const plugin of plugins) {
        if (!plugin.prefix) throw new Error(`No RoutePrefix in plugins/${plugin.folder}/Jellyfin.Plugin.${plugin.folder}/${plugin.folder}Kit.cs.`);
        if (!plugin.script) throw new Error(`No [HttpGet("ClientScript")] or [HttpGet("AdminScript")] in plugins/${plugin.folder}/Jellyfin.Plugin.${plugin.folder}/Api/*.cs: nothing to ask whether it loaded.`);
    }

    const pluginsDir = install(plugins, opts);
    if (opts.prepareOnly) {
        for (const plugin of plugins) console.log(`Laid out ${path.relative(repoRoot, plugin.installed)}; its check: GET /${plugin.prefix}/${plugin.script}`);
        return;
    }
    const container = `jfp-docker-smoke-${opts.port}`;
    const checks = [];
    const check = (name, pass, detail = '') => {
        checks.push({ name, pass, detail });
        console.log(`${pass ? 'ok  ' : 'FAIL'} ${name}${detail && !pass ? ` :: ${detail}` : ''}`);
        return pass;
    };

    run('docker', ['rm', '-f', container], { quiet: true, allowFailure: true });
    console.log(`Starting ${opts.image} as ${container} on 127.0.0.1:${opts.port}`);
    const user = process.platform !== 'win32' && typeof process.getuid === 'function' ? ['--user', `${process.getuid()}:${process.getgid()}`] : [];
    run('docker', ['run', '-d', '--name', container, ...user, '-p', `127.0.0.1:${opts.port}:8096`,
        '-v', `${path.join(opts.work, 'config')}:/config`, '-v', `${path.join(opts.work, 'cache')}:/cache`, opts.image], { quiet: true });

    let log = '';
    try {
        const base = `http://127.0.0.1:${opts.port}`;
        // One deadline for the whole start-up: the server's first answer and every plugin's.
        const started = Date.now();
        const deadline = started + opts.timeout * 1000;
        let stoppedEarly = false;
        const stopped = () => {
            const state = run('docker', ['inspect', '-f', '{{.State.Running}}', container], { quiet: true, allowFailure: true });
            stoppedEarly = state.stdout.trim() !== 'true';
            return stoppedEarly;
        };
        const after = () => `after ${Math.round((Date.now() - started) / 1000)} s${stoppedEarly ? ', the container stopped' : ''}`;
        const info = await waitFor(() => get(`${base}/System/Info/Public`), (r) => r.status === 200, { deadline, stopped });
        let version = '';
        try { version = info.status === 200 ? JSON.parse(info.text).Version : ''; } catch { version = ''; }
        if (!check('the server answers', info.status === 200, `GET ${base}/System/Info/Public: last answer HTTP ${info.status}, ${after()}`)) throw new Error('stop');
        console.log(`Jellyfin ${version} answers; waiting for each plugin's route`);

        // The start-up server answers 503 until Jellyfin and its plugins are up: each route is asked again until then.
        const isScript = (r) => r.status === 200 && /javascript/i.test(r.type) && r.text.length > 0;
        for (const plugin of plugins) {
            const response = await waitFor(() => get(`${base}/${plugin.prefix}/${plugin.script}`), isScript, { deadline, stopped });
            const body = response.status === 200 ? '' : `: ${response.text.replace(/\s+/g, ' ').slice(0, 200)}`;
            check(`${plugin.build.name}: GET /${plugin.prefix}/${plugin.script} answers 200 with JavaScript`, isScript(response),
                `last answer HTTP ${response.status}, ${response.type || 'no content type'}, ${response.text.length} characters, ${after()}${body}`);
        }

        log = run('docker', ['logs', container], { quiet: true, allowFailure: true });
        log = `${log.stdout || ''}${log.stderr || ''}`;
        const entries = logEntries(log);
        for (const plugin of plugins) {
            const names = [plugin.build.name, `Jellyfin.Plugin.${plugin.folder}`];
            const loaded = entries.filter((e) => /Loaded plugin/i.test(e.lines[0]) && e.lines[0].includes(plugin.build.name));
            check(`${plugin.build.name}: the log says it was loaded`, loaded.length > 0, `no "Loaded plugin" line naming ${plugin.build.name}`);
            const errors = entries.filter((e) => (e.level === 'ERR' || e.level === 'FTL') && names.some((n) => e.lines.join('\n').includes(n)));
            check(`${plugin.build.name}: no error in the log names it`, errors.length === 0,
                errors.map((e) => e.lines.slice(0, 6).join('\n')).join('\n---\n'));
            plugin.logLines = entries.filter((e) => names.some((n) => e.lines.join('\n').includes(n))).map((e) => e.lines.join('\n'));

            let status = '(no meta.json)';
            const metaFile = path.join(pluginsDir, path.basename(plugin.installed), 'meta.json');
            try { status = JSON.parse(fs.readFileSync(metaFile, 'utf8').replace(/^﻿/, '')).status; } catch (error) { status = `(unreadable: ${error.message})`; }
            check(`${plugin.build.name}: Jellyfin keeps it Active`, status === 'Active', `meta.json status ${status}`);
        }
    } catch (error) {
        if (error.message !== 'stop') check('the smoke test ran to the end', false, error.message);
    } finally {
        if (!log) {
            const logs = run('docker', ['logs', container], { quiet: true, allowFailure: true });
            log = `${logs.stdout || ''}${logs.stderr || ''}`;
        }
        fs.mkdirSync(opts.work, { recursive: true });
        fs.writeFileSync(path.join(opts.work, 'jellyfin.log'), log);
        if (!opts.keep) run('docker', ['rm', '-f', container], { quiet: true, allowFailure: true });
    }

    const failed = checks.filter((c) => !c.pass);
    if (failed.length > 0) {
        console.log('\nLog lines that name a plugin:');
        for (const plugin of plugins) {
            for (const line of plugin.logLines || []) console.log(line);
        }
        if (!plugins.some((p) => (p.logLines || []).length > 0)) {
            console.log('(none; the last 60 lines of the log follow)');
            console.log(log.replace(/\r\n/g, '\n').split('\n').slice(-60).join('\n'));
        }
    }
    console.log(`\n${checks.length - failed.length} of ${checks.length} checks passed${failed.length ? `; failed: ${failed.map((c) => c.name).join('; ')}` : ''}.`);
    console.log(`The container's log is in ${path.join(opts.work, 'jellyfin.log')}.`);
    process.exit(failed.length ? 1 : 0);
}

// Run as a script; imported (by its tests), it only exports.
const invoked = process.argv[1] ? path.resolve(process.argv[1]) : '';
if (invoked && invoked.toLowerCase() === fileURLToPath(import.meta.url).toLowerCase()) {
    main().catch((error) => {
        console.error(error.message);
        process.exit(1);
    });
}
