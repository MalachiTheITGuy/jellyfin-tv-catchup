const assert = require('node:assert/strict');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright-core');

const base = (process.env.JELLYFIN_URL || 'http://127.0.0.1:18096').replace(/\/+$/, '');
const web = new URL('web/', base + '/');
const admin = process.env.JELLYFIN_ADMIN || 'catchup-admin';
const password = process.env.JELLYFIN_TEST_PASSWORD;
const dayTab = '.guide-date-tab-button[data-date]';
const archiveCell = '.programCell[data-catchup="true"]';

async function openGuide(page) {
    await page.locator('a[href*="livetv?tab=1"]:visible').last().click();
    await page.locator(dayTab).first().waitFor();
}

async function checkLive(page) {
    const live = page.locator('.programCell-active').first();
    await live.waitFor();
    assert.equal(await live.getAttribute('data-catchup'), null);
    const channelId = await live.getAttribute('data-channelid');
    const playback = page.waitForResponse(response => response.url().includes('/Items/' + channelId + '/PlaybackInfo'));
    await live.press('Enter');
    assert.equal((await playback).status(), 200);
    await page.waitForFunction(() => {
        const video = document.querySelector('video.htmlvideoplayer');
        return video?.readyState >= 2 && video.currentTime > 0;
    });
    assert.equal(await page.locator('.catchupDialog').count(), 0);
    console.log('TV layout: Enter on the active program plays the live channel.');
}

async function checkArchive(page) {
    const yesterday = new Date();
    yesterday.setUTCHours(0, 0, 0, 0);
    yesterday.setUTCDate(yesterday.getUTCDate() - 1);
    await page.locator(dayTab + '[data-date="' + yesterday.getTime() + '"]').press('Enter');
    const day = yesterday.toISOString().slice(0, 10);
    const cell = page.locator(archiveCell + '[data-startdate^="' + day + '"]').nth(5);
    await cell.waitFor();
    await cell.focus();
    // Jellyfin maps a remote Play key to this command event.
    const prevented = await cell.evaluate(element => !element.dispatchEvent(new CustomEvent('command', {
        detail: { command: 'play' }, bubbles: true, cancelable: true
    })));
    assert.equal(prevented, true);

    const dialog = page.locator('.catchupDialog.dialog-fullscreen');
    await dialog.waitFor();
    const grant = page.waitForResponse(response => response.request().method() === 'POST'
        && response.url().includes('/Catchup/Playback/'));
    await dialog.locator('.catchupPlay').press('Enter');
    assert.equal((await grant).status(), 200);
    await page.waitForFunction(() => {
        const video = document.querySelector('.catchupVideo');
        return video?.readyState >= 2 && video.currentTime > 0;
    });

    const release = page.waitForResponse(response => response.request().method() === 'DELETE'
        && response.url().includes('/Catchup/Playback/'));
    await page.keyboard.press('Escape');
    assert.equal((await release).status(), 204);
    await dialog.waitFor({ state: 'hidden' });
    assert.equal(await cell.evaluate(element => element === document.activeElement), true);
    console.log('TV layout: Play opens the archive player. Escape closes it, releases access and restores focus.');
}

async function main() {
    assert(password, 'Set JELLYFIN_TEST_PASSWORD');
    const browser = await chromium.launch({ executablePath: process.env.BROWSER_EXECUTABLE });
    try {
        const context = await browser.newContext({
            serviceWorkers: 'block', timezoneId: 'UTC', viewport: { width: 1440, height: 900 }
        });
        await context.route('**/eureka/clank/**', route => route.abort());
        await context.addInitScript(() => {
            if (location.protocol === 'http:' || location.protocol === 'https:') {
                localStorage.setItem('layout', 'tv');
            }
        });
        const page = await context.newPage();
        page.setDefaultTimeout(55000);
        await page.goto(web.href, { waitUntil: 'domcontentloaded' });
        await page.locator('#txtManualName').fill(admin);
        await page.locator('#txtManualPassword').fill(password);
        await page.locator('button[type=submit]').click();
        await page.waitForURL(/home/);
        await page.locator('html.layout-tv').waitFor();
        await openGuide(page);
        await checkLive(page);

        // Start a fresh Web session with the same login to stop the live player.
        await page.goto('about:blank');
        await page.goto(web.href, { waitUntil: 'domcontentloaded' });
        await page.waitForURL(/home/);
        await openGuide(page);
        await checkArchive(page);
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error.message);
    process.exitCode = 1;
});
