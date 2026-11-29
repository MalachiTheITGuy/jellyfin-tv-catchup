const assert = require('node:assert/strict');
const { chromium, firefox } = require(process.env.PLAYWRIGHT_MODULE || 'playwright-core');

const base = (process.env.JELLYFIN_URL || 'http://127.0.0.1:18096').replace(/\/+$/, '');
const web = new URL('web/', base + '/');
const admin = process.env.JELLYFIN_ADMIN || 'catchup-admin';
const password = process.env.JELLYFIN_TEST_PASSWORD;
const archiveCell = '.programCell[data-catchup="true"]';
const dayTab = '.guide-date-tab-button[data-date]';

async function signIn(page) {
    await page.goto(web.href, { waitUntil: 'domcontentloaded' });
    await page.locator('#txtManualName').fill(admin);
    await page.locator('#txtManualPassword').fill(password);
    await page.locator('button[type=submit]').click();
    await page.waitForURL(/home/);
    await page.getByText('My Media', { exact: true }).first().waitFor();
}

async function openGuide(page) {
    const server = await (await page.request.get(new URL('System/Info/Public', base + '/').href)).json();
    const guide = web.href + '#/livetv?tab=1&serverId=' + server.Id;
    if (page.url() === guide) {
        await page.reload({ waitUntil: 'domcontentloaded' });
    } else {
        await page.goto(guide, { waitUntil: 'domcontentloaded' });
    }
    await page.locator(dayTab).first().waitFor();
}

async function openArchive(page, cell, expectedColor) {
    await cell.click();
    const dialog = page.locator('.catchupDialog');
    await dialog.waitFor();
    assert.match(await dialog.getAttribute('aria-label'), new RegExp('^' + expectedColor, 'i'));
    const manifestResponse = page.waitForResponse(response =>
        response.ok() && response.url().includes('/Catchup/Media/') && response.url().endsWith('/index.m3u8'));
    await dialog.locator('.catchupPlay').click();
    const manifest = await manifestResponse;
    const video = dialog.locator('.catchupVideo');
    await video.waitFor();
    // Headless browser autoplay policies can wait for an explicit event.
    await video.evaluate(element => element.play().catch(() => {}));
    await page.waitForFunction(() => {
        const video = document.querySelector('.catchupVideo');
        return video && video.currentTime > 0.1 && video.readyState >= 2;
    });
    const firstTime = await video.evaluate(element => element.currentTime);
    assert(firstTime < 8, 'Playback must start near the start of the programme');
    const presented = await video.evaluate(element => {
        const canvas = document.createElement('canvas');
        canvas.width = canvas.height = 1;
        const context = canvas.getContext('2d');
        context.drawImage(element, 0, 0, 1, 1);
        const pixels = Array.from(context.getImageData(0, 0, 1, 1).data).slice(0, 3);
        return ['red', 'green', 'blue'][pixels.indexOf(Math.max(...pixels))];
    });
    assert.equal(presented, expectedColor);
    await page.waitForFunction(() => {
        const video = document.querySelector('.catchupVideo');
        return video && Number.isFinite(video.duration) && video.duration >= 58 && video.duration <= 62;
    });
    await video.evaluate(element => { element.currentTime = 30; });
    await page.waitForFunction(() => {
        const video = document.querySelector('.catchupVideo');
        return video && !video.seeking && video.currentTime > 30.2;
    });
    await video.evaluate(element => { element.currentTime = element.duration - 1; });
    await page.waitForFunction(() => document.querySelector('.catchupVideo')?.ended);
    const [deletion] = await Promise.all([
        page.waitForResponse(response =>
            response.request().method() === 'DELETE' && response.url().includes('/Catchup/Playback/')),
        dialog.locator('.catchupClose').click({ timeout: 10000 }),
    ]);
    assert.equal(deletion.status(), 204);
    assert.equal((await page.request.get(manifest.url())).status(), 404);
}

async function main() {
    const engine = process.env.BROWSER_ENGINE || 'chromium';
    assert(password, 'Set JELLYFIN_TEST_PASSWORD');
    assert(['chromium', 'firefox'].includes(engine));
    const browser = await (engine === 'firefox' ? firefox : chromium).launch({
        executablePath: process.env.BROWSER_EXECUTABLE,
    });
    try {
        const context = await browser.newContext({ serviceWorkers: 'block', timezoneId: 'UTC', viewport: { width: 1440, height: 900 } });
        await context.route('**/eureka/clank/**', route => route.abort());
        const page = await context.newPage();
        await signIn(page);
        await openGuide(page);

        const today = new Date();
        today.setUTCHours(0, 0, 0, 0);
        const yesterday = today.getTime() - 86400000;
        await page.locator(dayTab + '[data-date="' + yesterday + '"]').click();
        const cells = page.locator(archiveCell);
        await page.waitForFunction(({ selector, from, to }) =>
            [...document.querySelectorAll(selector)].filter(element => {
                const start = Date.parse(element.dataset.startdate);
                return start >= from && start < to;
            }).length >= 2,
        { selector: archiveCell, from: yesterday, to: today.getTime() });
        const archives = await cells.evaluateAll(elements => elements
            .map(element => ({
                id: element.dataset.id,
                start: Date.parse(element.dataset.startdate),
                color: element.getAttribute('aria-label')?.split(' ')[0].toLowerCase(),
            }))
            .filter(item => item.id && ['red', 'green', 'blue'].includes(item.color)));
        const previousDay = archives.filter(item => item.start >= yesterday && item.start < today.getTime());
        assert(previousDay.length >= 2, 'Expected two archives from the previous UTC day');
        const first = previousDay[Math.floor(previousDay.length / 2)];
        const second = previousDay.find(item => item.start > first.start && item.color !== first.color)
            || previousDay.find(item => item.color !== first.color);
        assert(second, 'Expected two different colours');
        for (const item of [first, second]) {
            await openArchive(page, page.locator(archiveCell + '[data-id="' + item.id + '"]'), item.color);
        }
        await page.route('**/Catchup/**', route => route.fulfill({ status: 404, body: '' }));
        await openGuide(page);
        await page.locator('.programCell-active').first().waitFor();
        assert.equal(await page.locator(dayTab + '[data-date="' + yesterday + '"]').count(), 0);
        assert.equal(await page.locator(archiveCell).count(), 0);
        await page.locator('.programCell-active').first().click();
        await page.locator('.programDialog-itemName').waitFor();
        console.log(engine + ' guide, archive playback, seek, end, cleanup, and fallback checks passed.');
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error.stack);
    process.exitCode = 1;
});
