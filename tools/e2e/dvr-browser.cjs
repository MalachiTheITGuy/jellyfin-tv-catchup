const assert = require('node:assert/strict');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright-core');

const base = (process.env.JELLYFIN_URL || 'http://127.0.0.1:18113').replace(/\/+$/, '');
const admin = process.env.JELLYFIN_ADMIN || 'catchup-admin';
const password = process.env.JELLYFIN_TEST_PASSWORD;
const archiveCell = '.programCell[data-catchup="true"]';

async function main() {
    assert(password, 'Set JELLYFIN_TEST_PASSWORD');
    const browser = await chromium.launch({ executablePath: process.env.BROWSER_EXECUTABLE });
    try {
        const context = await browser.newContext({
            serviceWorkers: 'block',
            timezoneId: 'UTC',
            viewport: { width: 1440, height: 900 }
        });
        await context.route('**/eureka/clank/**', route => route.abort());
        const page = await context.newPage();
        const web = new URL('web/', base + '/');
        await page.goto(web.href, { waitUntil: 'domcontentloaded' });
        await page.locator('#txtManualName').fill(admin);
        await page.locator('#txtManualPassword').fill(password);
        const loginResponse = page.waitForResponse(response =>
            new URL(response.url()).pathname.toLowerCase().endsWith('/users/authenticatebyname') && response.request().method() === 'POST');
        await page.locator('button[type=submit]').click();
        const authentication = await loginResponse;
        assert.equal(authentication.status(), 200);
        const { AccessToken } = await authentication.json();
        await page.waitForURL(/home/);
        await page.getByText('My Media', { exact: true }).first().waitFor();

        const server = await (await page.request.get(base + '/System/Info/Public')).json();
        await page.goto(web.href + '#/livetv?tab=1&serverId=' + server.Id, { waitUntil: 'domcontentloaded' });
        const today = new Date();
        today.setUTCHours(0, 0, 0, 0);
        const yesterday = today.getTime() - 86400000;
        await page.locator(`.guide-date-tab-button[data-date="${yesterday}"]`).click();
        await page.waitForFunction(({ selector, from, to }) =>
            [...document.querySelectorAll(selector)].some(element => {
                const start = Date.parse(element.dataset.startdate);
                return start >= from && start < to;
            }),
        { selector: archiveCell, from: yesterday, to: today.getTime() });

        const cells = await page.locator(archiveCell).evaluateAll((elements, { from, to }) =>
            elements.map(element => ({
                id: element.dataset.id, start: Date.parse(element.dataset.startdate)
            })).filter(item => item.id && item.start >= from && item.start < to), {
            from: yesterday, to: today.getTime()
        });
        const headers = {
            Authorization: `MediaBrowser Client="CatchupDvrTest", Device="Browser", DeviceId="catchup-dvr-browser", Version="1", Token="${AccessToken}"`
        };
        let programme;
        for (const cell of cells.reverse()) {
            const status = await page.request.get(`${base}/Catchup/Recordings/${cell.id}`, { headers });
            if (status.status() === 404) {
                programme = cell;
                break;
            }
            assert.equal(status.status(), 200, 'The browser user needs permission to manage DVR');
        }
        assert(programme, 'Expected a previous-day programme not recorded yet');

        await page.locator(`${archiveCell}[data-id="${programme.id}"]`).click();
        const dialog = page.locator('.catchupDialog');
        await dialog.waitFor();
        const title = await dialog.getAttribute('aria-label');
        const recordingResponse = page.waitForResponse(response =>
            response.request().method() === 'POST' && response.url().includes('/Catchup/Recordings/'));
        await dialog.getByRole('button', { name: 'Record from archive' }).click();
        assert.equal((await recordingResponse).status(), 202);
        await dialog.getByText('Saved to Recordings', { exact: true }).waitFor();

        let recording;
        const deadline = Date.now() + 30000;
        while (!recording && Date.now() < deadline) {
            const response = await page.request.get(base + '/LiveTv/Recordings', { headers });
            assert.equal(response.status(), 200);
            recording = (await response.json()).Items.find(item => item.Name === title);
            if (!recording) {
                await new Promise(resolve => setTimeout(resolve, 500));
            }
        }
        assert(recording, 'Expected programme in native DVR Recordings');
        assert(recording.RunTimeTicks >= 580000000 && recording.RunTimeTicks <= 620000000);
        await dialog.getByRole('button', { name: 'Close', exact: true }).click();
        console.log('Browser recorded a prior-day programme and found the saved item in native DVR Recordings.');
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error.stack);
    process.exitCode = 1;
});
