const integrations = new WeakMap();
const dialogActions = new WeakMap();
const dateTabs = new WeakMap();
const locale = () => document.documentElement.lang || navigator.language;
const labelsForPage = () => locale().toLowerCase().startsWith('pl') ? {
    play: 'Odtwórz z archiwum', record: 'Nagraj z archiwum',
    cancel: 'Anuluj nagranie', close: 'Zamknij', saved: 'Zapisano w nagraniach',
    queued: 'Nagranie w kolejce', cancelled: 'Nagranie anulowane', progress: value => `Nagrywanie: ${value}%`, failed: 'Operacja nie powiodła się'
} : {
    play: 'Play from archive', record: 'Record from archive',
    cancel: 'Cancel recording', close: 'Close', saved: 'Saved to Recordings',
    queued: 'Recording queued', cancelled: 'Recording cancelled', progress: value => `Recording ${value}%`, failed: 'The operation failed'
};

const css = document.createElement('link');
css.rel = 'stylesheet';
css.href = new URL('style.css', import.meta.url).href;
document.head.append(css);

function currentGuide() {
    if (!location.hash.startsWith('#/livetv')) {
        return null;
    }

    return [...document.querySelectorAll('.guideDateTabs')].find(tabs => tabs.getClientRects().length);
}

const normalize = id => id?.replace(/-/g, '').toLowerCase();
const programmeKey = programme => `${normalize(programme.ChannelId)}:${Date.parse(programme.StartDate)}`;
const apiGet = (client, route, params) => client.getJSON(client.getUrl(route, params));
const apiSend = (client, route, method) =>
    client.ajax({ url: client.getUrl(route), type: method, dataType: method === 'POST' ? 'json' : undefined });

function install(client) {
    if (integrations.has(client)) {
        return integrations.get(client);
    }

    const state = { programmes: new Map(), archives: new Set() };
    integrations.set(client, state);
    const getLiveTvPrograms = client.getLiveTvPrograms.bind(client);
    client.getLiveTvPrograms = async function (query) {
        if (!currentGuide() || !query?.channelIds || !query.MinEndDate || !query.MaxStartDate
            || query.EnableTotalRecordCount !== false || Date.parse(query.MinEndDate) >= Date.now()) {
            return getLiveTvPrograms(query);
        }

        const ids = String(query.channelIds).split(',');
        const channels = new Map(ids.map(id => [normalize(id), id]));
        const requests = [];
        for (let i = 0; i < ids.length; i += 40) {
            requests.push(apiGet(client, 'Catchup/Guide', {
                channelIds: ids.slice(i, i + 40).join(','),
                start: query.MinEndDate,
                end: query.MaxStartDate
            }).then(result => result.Items));
        }

        const [live, archive] = await Promise.all([
            getLiveTvPrograms(query),
            Promise.all(requests).then(items => items.flat()).catch(() => [])
        ]);
        const remaining = new Map(archive.map(programme => [programmeKey(programme), programme]));
        const items = [...live.Items];
        const matched = new Map();
        const synthetic = new Set();
        for (const programme of items) {
            const key = programmeKey(programme);
            if (remaining.has(key)) {
                matched.set(normalize(programme.Id), remaining.get(key));
                remaining.delete(key);
            }
        }

        for (const programme of remaining.values()) {
            const channel = channels.get(normalize(programme.ChannelId));
            if (!channel) {
                continue;
            }

            matched.set(normalize(programme.Id), programme);
            synthetic.add(normalize(programme.Id));
            items.push({ ...programme, ChannelId: channel, ServerId: client.serverId() });
        }

        state.programmes = matched;
        state.archives = synthetic;
        return { ...live, Items: items };
    };
    return state;
}

function addArchiveTabs(tabs, client) {
    let state = dateTabs.get(tabs);
    if (!state || state.client !== client) {
        state = { client };
        dateTabs.set(tabs, state);
        apiGet(client, 'Catchup/Window').then(({ StartDate }) => {
            if (StartDate && dateTabs.get(tabs) === state) {
                state.start = new Date(StartDate);
                state.start.setHours(0, 0, 0, 0);
                scheduleRefresh();
            }
        }).catch(() => {
            // Keep the standard guide when archive data is unavailable.
        });
    }

    const slider = tabs.querySelector('.emby-tabs-slider');
    const first = slider?.querySelector('.guide-date-tab-button');
    if (!state.start || !first || first.classList.contains('tvArchiveDay')) {
        return;
    }

    const limit = new Date(Number(first.dataset.date));
    limit.setHours(0, 0, 0, 0);
    if (state.start >= limit) {
        return;
    }

    const weekday = new Intl.DateTimeFormat(locale(), { weekday: 'short' });
    const fullDate = new Intl.DateTimeFormat(locale(), { dateStyle: 'full' });
    const fragment = document.createDocumentFragment();
    for (const day = new Date(state.start); day < limit; day.setDate(day.getDate() + 1)) {
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'emby-button emby-tab-button guide-date-tab-button tvArchiveDay';
        button.dataset.date = day.getTime();
        button.setAttribute('aria-label', fullDate.format(day));
        const text = document.createElement('div');
        text.className = 'emby-button-foreground';
        text.append(weekday.format(day), document.createElement('br'), String(day.getDate()));
        button.append(text);
        fragment.append(button);
    }

    slider.prepend(fragment);
    slider.querySelectorAll('.guide-date-tab-button').forEach((button, index) => {
        button.dataset.index = index;
    });
    const selected = slider.querySelector('.emby-tab-button-active');
    if (selected) {
        tabs.selectedTabIndex = Number(selected.dataset.index);
    }

    tabs.refresh?.();
    if (selected) {
        tabs.scroller?.toCenter(selected, false);
    }
}

function button(label) {
    const element = document.createElement('button');
    element.type = 'button';
    element.className = 'raised emby-button tvArchiveButton';
    element.textContent = label;
    return element;
}

// The bundled lightweight player is hls.js 1.6.16. See hls.LICENSE.
let loadHls;
function hlsLibrary() {
    loadHls ??= new Promise((resolve, reject) => {
        const script = document.createElement('script');
        script.src = new URL('hls.light.min.js', import.meta.url).href;
        script.onload = () => resolve(window.Hls);
        script.onerror = reject;
        document.head.append(script);
    }).catch(error => {
        loadHls = undefined;
        throw error;
    });
    return loadHls;
}

function attachActions(dialog, programme, client) {
    if (dialogActions.has(dialog)) {
        return;
    }

    const fields = dialog.querySelector('.recordingFields');
    const content = dialog.querySelector('.formDialogContent');
    if (!fields || !content) {
        return;
    }

    dialogActions.set(dialog, true);
    dialog.classList.add('tvArchiveActions');
    const labels = labelsForPage();
    const controls = document.createElement('div');
    const status = document.createElement('span');
    const progress = document.createElement('progress');
    const player = document.createElement('video');
    const record = button(labels.record);
    const cancel = button(labels.cancel);
    const play = button(labels.play);
    const footer = document.createElement('div');
    controls.className = 'tvArchiveControls';
    footer.className = 'tvArchiveFooter';
    status.setAttribute('role', 'status');
    progress.max = 100;
    progress.hidden = true;
    player.controls = true;
    player.hidden = true;
    record.hidden = !programme.CanRecordFromArchive;
    cancel.hidden = true;
    play.hidden = !programme.CanCatchup;
    controls.append(record, cancel, progress, status);
    footer.append(play, player);
    fields.after(controls);
    content.append(footer);

    const recording = `Catchup/Recordings/${encodeURIComponent(programme.Id)}`;
    let activeJob;
    let poll;
    let hls;
    let grant;
    let cleaned = false;
    const release = token => apiSend(client, `Catchup/Playback/${token}`, 'DELETE').catch(() => {});
    function dispose() {
        if (cleaned) {
            return;
        }

        cleaned = true;
        clearTimeout(poll);
        hls?.destroy();
        if (grant) {
            release(grant);
        }
    }

    dialog.addEventListener('closing', dispose, { once: true });
    dialog.addEventListener('close', dispose, { once: true });

    function showJob(job) {
        if (cleaned || !dialog.isConnected) {
            return;
        }

        activeJob = job;
        const running = job.State === 'New' || job.State === 'InProgress';
        record.disabled = running || job.State === 'Completed';
        cancel.hidden = !running;
        progress.hidden = !running;
        progress.value = job.Progress ?? 0;
        const messages = {
            Completed: labels.saved, Error: labels.failed, New: labels.queued,
            InProgress: labels.progress(job.Progress ?? 0), Cancelled: labels.cancelled
        };
        status.textContent = messages[job.State] ?? '';
        if (running) {
            clearTimeout(poll);
            poll = setTimeout(async () => {
                try {
                    showJob(await apiGet(client, recording));
                } catch {
                    if (!cleaned) {
                        status.textContent = labels.failed;
                        record.disabled = false;
                    }
                }
            }, 1250);
        }
    }

    record.addEventListener('click', async () => {
        record.disabled = true;
        try {
            showJob(await apiSend(client, recording, 'POST'));
        } catch {
            status.textContent = labels.failed;
            record.disabled = false;
        }
    });

    cancel.addEventListener('click', async () => {
        clearTimeout(poll);
        try {
            const route = activeJob?.TimerId
                ? `LiveTv/Timers/${encodeURIComponent(activeJob.TimerId)}` : recording;
            await apiSend(client, route, 'DELETE');
            showJob({ State: 'Cancelled' });
        } catch {
            status.textContent = labels.failed;
        }
    });

    function playbackFailed() {
        hls?.destroy();
        hls = undefined;
        if (grant) {
            release(grant);
            grant = undefined;
        }

        status.textContent = labels.failed;
        play.disabled = false;
    }

    player.addEventListener('error', () => {
        if (grant && !hls) {
            playbackFailed();
        }
    });

    play.addEventListener('click', async () => {
        play.disabled = true;
        status.textContent = "";
        try {
            const result = await apiSend(client, `Catchup/Playback/${encodeURIComponent(programme.Id)}`, 'POST');
            if (!/^[a-f0-9]{64}$/i.test(result.Token) || result.Url !== `Catchup/Media/${result.Token}/index.m3u8`) {
                throw new Error('Invalid media path');
            }

            if (cleaned || !dialog.isConnected) {
                release(result.Token);
                return;
            }

            grant = result.Token;
            const url = new URL(client.getUrl(result.Url), location.href);
            const Hls = await hlsLibrary();
            if (cleaned) {
                return;
            }

            if (Hls?.isSupported()) {
                const mediaPath = new URL('.', url);
                hls = new Hls({
                    startPosition: 0,
                    xhrSetup(xhr, requestUrl) {
                        const request = new URL(requestUrl, url);
                        if (request.origin === mediaPath.origin && request.pathname.startsWith(mediaPath.pathname)) {
                            xhr.setRequestHeader('Authorization', `MediaBrowser Token="${client.accessToken()}"`);
                        }
                    }
                });
                hls.on(Hls.Events.ERROR, (_, error) => {
                    if (error.fatal && !cleaned) {
                        playbackFailed();
                    }
                });
                hls.attachMedia(player);
                hls.loadSource(url.href);
            } else if (player.canPlayType('application/vnd.apple.mpegurl')) {
                player.src = client.getUrl(result.Url, { ApiKey: client.accessToken() });
                player.addEventListener('loadedmetadata', () => { player.currentTime = 0; }, { once: true });
            } else {
                throw new Error('HLS is unavailable');
            }

            player.hidden = false;
            await player.play().catch(() => {});
        } catch {
            playbackFailed();
        }
    });
}

function showArchiveDialog(programme, client) {
    const dialog = document.createElement('dialog');
    dialog.className = 'recordingDialog tvArchiveDialog';
    dialog.innerHTML = '<button type="button" class="tvArchiveBack"></button><div class="formDialogContent"><h2></h2><p class="tvArchiveTimes"></p><div class="recordingFields"></div><p class="tvArchiveOverview"></p></div>';
    dialog.querySelector('.tvArchiveBack').textContent = labelsForPage().close;
    dialog.querySelector('.tvArchiveBack').addEventListener('click', () => dialog.close());
    dialog.querySelector('h2').textContent = programme.Name;
    const format = new Intl.DateTimeFormat(locale(), { dateStyle: 'medium', timeStyle: 'short' });
    dialog.querySelector('.tvArchiveTimes').textContent = format.formatRange(new Date(programme.StartDate), new Date(programme.EndDate));
    dialog.querySelector('.tvArchiveOverview').textContent = programme.Overview ?? '';
    dialog.addEventListener('close', () => dialog.remove(), { once: true });
    document.body.append(dialog);
    attachActions(dialog, programme, client);
    dialog.showModal();
}

let pending;
document.addEventListener('click', event => {
    const cell = event.target.closest?.('.programCell[data-id]');
    const client = window.ApiClient;
    if (!cell || !client || !currentGuide()) {
        return;
    }

    pending = undefined;
    const state = install(client);
    const id = normalize(cell.dataset.id);
    const programme = state.programmes.get(id);
    if (!programme) {
        return;
    }

    if (state.archives.has(id)) {
        event.preventDefault();
        event.stopImmediatePropagation();
        showArchiveDialog(programme, client);
        return;
    }

    pending = {
        programme, client, expires: Date.now() + 2000,
        dialogs: new Set(document.querySelectorAll('.recordingDialog'))
    };
}, true);

function refresh() {
    const tabs = currentGuide();
    const client = window.ApiClient;
    if (tabs && client) {
        install(client);
        addArchiveTabs(tabs, client);
    }

    if (pending) {
        const dialog = [...document.querySelectorAll('.recordingDialog')].find(item => !pending.dialogs.has(item));
        if (dialog && Date.now() <= pending.expires) {
            attachActions(dialog, pending.programme, pending.client);
            pending = undefined;
        } else if (Date.now() > pending.expires) {
            pending = undefined;
        }
    }
}

let scheduled = false;
function scheduleRefresh() {
    if (!scheduled) {
        scheduled = true;
        requestAnimationFrame(() => {
            scheduled = false;
            refresh();
        });
    }
}

new MutationObserver(scheduleRefresh).observe(document.body, { childList: true, subtree: true });
window.addEventListener('hashchange', scheduleRefresh);
scheduleRefresh();
