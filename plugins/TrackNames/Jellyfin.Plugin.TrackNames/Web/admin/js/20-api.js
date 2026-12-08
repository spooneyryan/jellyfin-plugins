// The plugin's API: every call goes through kit.api (the token header, a 30 s timeout, ProblemDetails turned into
// errors with the server's own sentence).
const TR_ROUTE = 'TrackNames/';

function trGet(path, opts) {
    return kit.api('GET', TR_ROUTE + path, opts);
}

function trPost(path, body, opts) {
    return kit.api('POST', TR_ROUTE + path, Object.assign({}, opts || {}, body === undefined ? {} : { body: body }));
}

function trDelete(path, opts) {
    return kit.api('DELETE', TR_ROUTE + path, opts);
}

// The scan's scheduled task, through Jellyfin's own API (administrators): found by its key, started with
// POST /ScheduledTasks/Running/{id}, and read with GET /ScheduledTasks/{id} for its state and progress.
const TR_SCAN_TASK_KEY = 'TrackNamesFindCandidates';

function trScanTask() {
    return kit.api('GET', 'ScheduledTasks').then(function (tasks) {
        return (Array.isArray(tasks) ? tasks : []).filter(function (task) {
            return task && task.Key === TR_SCAN_TASK_KEY;
        })[0] || null;
    });
}

function trTaskInfo(id) {
    return kit.api('GET', 'ScheduledTasks/' + encodeURIComponent(id));
}

function trStartTask(id) {
    return kit.api('POST', 'ScheduledTasks/Running/' + encodeURIComponent(id));
}
