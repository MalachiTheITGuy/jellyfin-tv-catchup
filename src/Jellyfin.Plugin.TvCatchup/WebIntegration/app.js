const integrations = new WeakMap();
const dialogActions = new WeakMap();
const dateTabs = new WeakMap();
const locale = () => document.documentElement.lang || navigator.language;
const labelsForPage = () => locale().toLowerCase().startsWith('pl') ? {
    play: 'Odtwórz z archiwum', record: 'Nagraj z archiwum',
    cancel: 'Anuluj nagranie', close: 'Zamknij', saved: 'Zapisano w nagraniach',
    queued: 'Nagranie w kolejce', cancelled: 'Nagranie anulowane', progress: value => `Nagrywanie: ${value}%`, failed: 'Operacja nie powiodła się',
    hub: 'Catch-up', allChannels: 'Wszystkie kanały', search: 'Szukaj programów', loadMore: 'Pokaż więcej', empty: 'Brak ukończonych programów'
} : {
    play: 'Play from archive', record: 'Record from archive',
    cancel: 'Cancel recording', close: 'Close', saved: 'Saved to Recordings',
    queued: 'Recording queued', cancelled: 'Recording cancelled', progress: value => `Recording ${value}%`, failed: 'The operation failed',
    hub: 'Catch-up', allChannels: 'All channels', search: 'Search programs', loadMore: 'Load more', empty: 'No completed programs'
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

const hubSections = new WeakMap();

function hubStatus(labels, state) {
    return {
        Completed: labels.saved, New: labels.queued, InProgress: labels.queued,
        Cancelled: labels.cancelled, Error: labels.failed
    }[state] ?? '';
}

function renderHub(section) {
    const state = hubSections.get(section);
    if (!state) {
        return;
    }

    const labels = labelsForPage();
    const format = new Intl.DateTimeFormat(locale(), { weekday: 'short', day: 'numeric', month: 'short', hour: '2-digit', minute: '2-digit' });
    const rows = state.items.map(programme => {
        const row = document.createElement('button');
        row.type = 'button';
        row.className = 'itemAction tvArchiveHubItem';
        row.dataset.id = normalize(programme.Id);
        const time = document.createElement('span');
        time.className = 'tvArchiveHubTime';
        time.textContent = format.format(new Date(programme.StartDate));
        const channel = document.createElement('span');
        channel.className = 'tvArchiveHubChannel';
        channel.textContent = programme.ChannelName ?? '';
        const name = document.createElement('span');
        name.className = 'tvArchiveHubName';
        name.textContent = programme.Name;
        row.append(time, channel, name);
        const status = programme.RecordingState ? hubStatus(labels, programme.RecordingState) : '';
        if (status) {
            const badge = document.createElement('span');
            badge.className = 'tvArchiveHubStatus';
            badge.textContent = status;
            row.append(badge);
        }

        return row;
    });
    section.querySelector('.tvArchiveHubList').replaceChildren(...rows);
    section.querySelector('.tvArchiveHubEmpty').hidden = state.total !== 0;
    section.querySelector('.tvArchiveHubMore').hidden = state.items.length >= state.total;

    const select = section.querySelector('.tvArchiveHubChannels');
    const selected = state.channel;
    const options = [...new Map(state.items.map(item => [normalize(item.ChannelId), item])).values()];
    const all = document.createElement('option');
    all.value = '';
    all.textContent = labels.allChannels;
    select.replaceChildren(all, ...options.map(item => {
        const option = document.createElement('option');
        option.value = item.ChannelId;
        option.textContent = item.ChannelName ?? '';
        return option;
    }));
    select.value = selected;
    if (select.value !== selected) {
        state.channel = '';
    }
}

async function loadHub(section, reset) {
    const state = hubSections.get(section);
    if (!state) {
        return;
    }

    const params = { limit: 200, offset: reset ? 0 : state.items.length };
    if (state.search) {
        params.search = state.search;
    }

    if (state.channel) {
        params.channelIds = state.channel;
    }

    try {
        const page = await apiGet(state.client, 'Catchup/Hub', params);
        if (hubSections.get(section) !== state) {
            return;
        }

        state.items = reset ? page.Items : state.items.concat(page.Items);
        state.total = page.TotalCount ?? state.items.length;
        renderHub(section);
    } catch {
        // The hub stays empty when the endpoint is unavailable.
    }
}

function installHub(client) {
    const tab = document.querySelector('#recordingsTab');
    if (!tab || tab.querySelector('#tvArchiveHub')) {
        return;
    }

    const labels = labelsForPage();
    const section = document.createElement('div');
    section.id = 'tvArchiveHub';
    section.className = 'verticalSection';
    const header = document.createElement('div');
    header.className = 'sectionTitleContainer sectionTitleContainer-cards padded-left';
    const title = document.createElement('h2');
    title.className = 'sectionTitle sectionTitle-cards';
    title.textContent = labels.hub;
    header.append(title);
    const controls = document.createElement('div');
    controls.className = 'tvArchiveHubControls padded-left padded-right';
    const search = document.createElement('input');
    search.type = 'search';
    search.className = 'tvArchiveHubSearch';
    search.placeholder = labels.search;
    search.setAttribute('aria-label', labels.search);
    const channels = document.createElement('select');
    channels.className = 'tvArchiveHubChannels';
    channels.setAttribute('aria-label', labels.allChannels);
    controls.append(search, channels);
    const list = document.createElement('div');
    list.className = 'tvArchiveHubList padded-left padded-right';
    const empty = document.createElement('p');
    empty.className = 'tvArchiveHubEmpty padded-left';
    empty.textContent = labels.empty;
    empty.hidden = true;
    const more = document.createElement('button');
    more.type = 'button';
    more.className = 'raised emby-button tvArchiveHubMore padded-left';
    more.textContent = labels.loadMore;
    more.hidden = true;
    section.append(header, controls, list, empty, more);
    tab.prepend(section);

    const state = { client, items: [], total: 0, search: '', channel: '' };
    hubSections.set(section, state);
    let searchTimer;
    search.addEventListener('input', () => {
        clearTimeout(searchTimer);
        searchTimer = setTimeout(() => {
            state.search = search.value.trim();
            loadHub(section, true);
        }, 300);
    });
    channels.addEventListener('change', () => {
        state.channel = channels.value;
        loadHub(section, true);
    });
    more.addEventListener('click', () => {
        loadHub(section, false);
    });
    list.addEventListener('click', event => {
        const row = event.target.closest?.('.tvArchiveHubItem');
        const programme = row && state.items.find(item => normalize(item.Id) === row.dataset.id);
        if (programme) {
            showArchiveDialog(programme, state.client);
        }
    });
    loadHub(section, true);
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

    if (client && location.hash.startsWith('#/livetv')) {
        installHub(client);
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
