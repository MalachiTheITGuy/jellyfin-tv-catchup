const polish = navigator.language.toLowerCase().startsWith('pl');
const labels = polish ? {
    title: 'Archiwum TV', username: 'Nazwa użytkownika Jellyfin', password: 'Hasło',
    signIn: 'Zaloguj się', signOut: 'Wyloguj się', channel: 'Kanał', date: 'Data',
    record: 'Nagraj z archiwum', cancel: 'Anuluj nagranie', queued: 'Nagranie w kolejce',
    progress: value => `Nagrywanie: ${value}%`, saved: 'Zapisano w nagraniach',
    cancelled: 'Nagranie anulowane', failed: 'Nagrywanie nie powiodło się',
    loading: 'Wczytywanie audycji…', empty: 'Brak audycji dla tego kanału i tej daty.',
    expired: 'Zaloguj się na swoje konto Jellyfin.', denied: 'To konto nie ma dostępu do telewizji na żywo.',
    unavailable: 'Archiwum TV jest niedostępne dla tego konta.',
    requestFailed: code => code ? `Błąd połączenia z Jellyfin (HTTP ${code}).` : 'Nie udało się połączyć z Jellyfin.'
} : {
    record: 'Record', cancel: 'Cancel recording', queued: 'Recording queued',
    progress: value => `Recording ${value}%`, saved: 'Saved to Recordings',
    cancelled: 'Recording cancelled', failed: 'Recording failed',
    loading: 'Loading programmes…', empty: 'No archived programmes for this channel and date.',
    expired: 'Sign in with your Jellyfin account.', denied: 'This account does not have access to Live TV.',
    unavailable: 'No TV archive is available for this account.',
    requestFailed: code => code ? `Jellyfin request failed (HTTP ${code}).` : 'Could not connect to Jellyfin.'
};

if (polish) {
    document.documentElement.lang = 'pl';
    document.title = labels.title;
    for (const element of document.querySelectorAll('[data-label]')) {
        element.textContent = labels[element.dataset.label];
    }
}

const login = document.querySelector('#login');
const guide = document.querySelector('#guide');
const date = document.querySelector('#date');
const channel = document.querySelector('#channel');
const status = document.querySelector('#status');
const programmes = document.querySelector('#programmes');
const server = new URL('../', location.href);
const storageKey = `iptv-catchup-session:${server.pathname}`;
const deviceKey = `${storageKey}:device`;
let device = sessionStorage.getItem(deviceKey);
if (!device) {
    device = Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('');
    sessionStorage.setItem(deviceKey, device);
}
let token = sessionStorage.getItem(storageKey);
let guideRequest;

async function request(path, { method = 'GET', body, signal } = {}) {
    const header = `MediaBrowser Client="TV Archive", Device="Web Browser", DeviceId="${device}", Version="1"`;
    const headers = { Authorization: token ? `${header}, Token="${token}"` : header };
    if (body) {
        headers['Content-Type'] = 'application/json';
    }
    const response = await fetch(new URL(path, server), {
        method, headers, body: body ? JSON.stringify(body) : undefined, signal
    });
    if (!response.ok) {
        throw new RequestError(response.status);
    }
    return response.status === 204 ? undefined : response.json();
}

class RequestError extends Error {
    constructor(statusCode) {
        super(`Request failed (${statusCode})`);
        this.statusCode = statusCode;
    }
}

function localDate(value) {
    const year = value.getFullYear();
    const month = String(value.getMonth() + 1).padStart(2, '0');
    const day = String(value.getDate()).padStart(2, '0');
    return `${year}-${month}-${day}`;
}

function signOut() {
    guideRequest?.abort();
    token = null;
    sessionStorage.removeItem(storageKey);
    guide.hidden = true;
    login.hidden = false;
    programmes.replaceChildren();
}

function recordingControls(programme) {
    const controls = document.createElement('div');
    const start = document.createElement('button');
    const cancel = document.createElement('button');
    const state = document.createElement('span');
    const route = `Catchup/Recordings/${encodeURIComponent(programme.Id)}`;
    start.textContent = labels.record;
    cancel.textContent = labels.cancel;
    cancel.hidden = true;
    state.setAttribute('role', 'status');
    let poll;
    let current;
    let version = 0;

    function render(job, revision) {
        if (!controls.isConnected || revision !== version) {
            return;
        }
        current = job;
        const running = job.State === 'New' || job.State === 'InProgress';
        const messages = {
            New: labels.queued, InProgress: labels.progress(job.Progress ?? 0),
            Completed: labels.saved, Cancelled: labels.cancelled, Error: labels.failed
        };
        start.disabled = running || job.State === 'Completed';
        cancel.hidden = !running;
        state.textContent = messages[job.State] ?? '';
        if (running) {
            clearTimeout(poll);
            poll = setTimeout(async () => {
                if (!controls.isConnected) {
                    return;
                }
                try {
                    render(await request(route), revision);
                } catch (error) {
                    if (revision === version) {
                        state.textContent = labels.requestFailed(error.statusCode);
                        start.disabled = false;
                    }
                }
            }, 1250);
        }
    }

    start.addEventListener('click', async () => {
        const revision = ++version;
        start.disabled = true;
        try {
            render(await request(route, { method: 'POST' }), revision);
        } catch (error) {
            state.textContent = labels.requestFailed(error.statusCode);
            start.disabled = false;
        }
    });

    cancel.addEventListener('click', async () => {
        const revision = ++version;
        clearTimeout(poll);
        try {
            const cancelRoute = current?.TimerId
                ? `LiveTv/Timers/${encodeURIComponent(current.TimerId)}`
                : route;
            await request(cancelRoute, { method: 'DELETE' });
            render({ State: 'Cancelled' }, revision);
        } catch (error) {
            state.textContent = labels.requestFailed(error.statusCode);
            if (current) {
                render(current, revision);
            }
        }
    });

    controls.className = 'recording-controls';
    controls.append(start, cancel, state);
    return controls;
}

async function loadGuide() {
    guideRequest?.abort();
    const controller = new AbortController();
    guideRequest = controller;
    programmes.replaceChildren();
    if (!channel.value || !date.value) {
        return;
    }

    status.textContent = labels.loading;
    const [year, month, day] = date.value.split('-').map(Number);
    const from = new Date(year, month - 1, day);
    const to = new Date(year, month - 1, day + 1);
    const query = new URLSearchParams({ channelIds: channel.value, start: from.toISOString(), end: to.toISOString() });
    try {
        const { Items } = await request(`Catchup/Guide?${query}`, { signal: controller.signal });
        if (controller.signal.aborted) {
            return;
        }

        status.textContent = Items.length ? '' : labels.empty;
        for (const programme of Items) {
            const item = document.createElement('li');
            const title = document.createElement('strong');
            const time = document.createElement('time');
            title.textContent = programme.Name;
            time.dateTime = programme.StartDate;
            time.textContent = new Date(programme.StartDate).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
            item.append(time, title);
            if (programme.Overview) {
                const overview = document.createElement('p');
                overview.textContent = programme.Overview;
                item.append(overview);
            }
            if (programme.CanRecordFromArchive) {
                item.append(recordingControls(programme));
            }
            programmes.append(item);
        }
    } catch (error) {
        if (!controller.signal.aborted) {
            showRequestError(error);
        }
    }
}

function showRequestError(error) {
    if (error.statusCode === 401) {
        signOut();
        status.textContent = labels.expired;
    } else if (error.statusCode === 403) {
        status.textContent = labels.denied;
    } else {
        status.textContent = labels.requestFailed(error.statusCode);
    }
}

async function loadChannels() {
    const items = [];
    const limit = 100;
    for (let start = 0; ; start += limit) {
        const page = await request(`LiveTv/Channels?startIndex=${start}&limit=${limit}&addCurrentProgram=false`);
        items.push(...page.Items);
        if (page.Items.length < limit || items.length >= page.TotalRecordCount) {
            return items;
        }
    }
}

async function openGuide() {
    const [window, channels] = await Promise.all([request('Catchup/Window'), loadChannels()]);
    login.hidden = true;
    guide.hidden = false;
    const today = localDate(new Date());
    date.max = today;
    date.min = window.StartDate ? localDate(new Date(window.StartDate)) : '';
    date.value = today;
    channel.replaceChildren(...channels.map(item => new Option(item.Name, item.Id)));
    if (!window.StartDate || !channels.length) {
        status.textContent = labels.unavailable;
        return;
    }
    await loadGuide();
}

login.addEventListener('submit', async event => {
    event.preventDefault();
    const form = new FormData(login);
    login.elements.password.value = '';
    try {
        const session = await request('Users/AuthenticateByName', {
            method: 'POST', body: { Username: form.get('username'), Pw: form.get('password') }
        });
        token = session.AccessToken;
        sessionStorage.setItem(storageKey, token);
        await openGuide();
    } catch (error) {
        showRequestError(error);
    }
});

document.querySelector('#logout').addEventListener('click', async () => {
    try {
        await request('Sessions/Logout', { method: 'POST' });
    } catch (error) {
        console.warn('Jellyfin did not confirm logout', error);
    } finally {
        signOut();
        status.textContent = '';
    }
});
date.addEventListener('change', loadGuide);
channel.addEventListener('change', loadGuide);
if (token) {
    openGuide().catch(showRequestError);
}
