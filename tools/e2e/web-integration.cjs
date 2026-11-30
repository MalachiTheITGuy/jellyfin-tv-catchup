const assert = require('node:assert/strict');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright-core');

const base = (process.env.JELLYFIN_URL || 'http://127.0.0.1:18114').replace(/\/+$/, '');
const username = process.env.JELLYFIN_VIEWER || 'catchup-viewer';
const password = process.env.JELLYFIN_TEST_PASSWORD;
const playbackOnly = process.env.CATCHUP_PLAYBACK_ONLY === '1';

async function main() {
    assert(password, 'Set JELLYFIN_TEST_PASSWORD');
    const browser = await chromium.launch({ executablePath: process.env.BROWSER_EXECUTABLE });
    try {
        const context = await browser.newContext({ serviceWorkers: 'block', timezoneId: 'UTC' });
        await context.route('**/eureka/clank/**', route => route.abort());
        const page = await context.newPage();
        await page.goto(base + '/web/', { waitUntil: 'domcontentloaded' });
        await page.locator('#txtManualName').fill(username);
        await page.locator('#txtManualPassword').fill(password);
        await page.locator('button[type=submit]').click();
        await page.waitForURL(/home/);
        await page.locator('a[href*="livetv?tab=1"]:visible').first().click();

        const midnight = new Date();
        midnight.setUTCHours(0, 0, 0, 0);
        const yesterday = new Date(midnight.getTime() - 86_400_000);
        const previous = yesterday.toISOString().slice(0, 10);
        const previousTab = page.locator(`.guide-date-tab-button.tvArchiveDay[data-date="${yesterday.getTime()}"]:visible`);
        await previousTab.click();
        await page.locator(`.guide-date-tab-button.tvArchiveDay.emby-tab-button-active[data-date="${yesterday.getTime()}"]`).waitFor();
        assert.equal(await page.locator('.tvArchiveDate').count(), 0);

        const programme = page.locator(`.programCell[data-startdate^="${previous}"]:visible`).last();
        await programme.click();
        const dialog = page.locator('.recordingDialog.tvArchiveActions:visible').last();
        await dialog.waitFor();
        const play = dialog.getByRole('button', { name: 'Play from archive' });
        const mediaManifest = page.waitForResponse(response =>
            /\/Catchup\/Media\/[a-f0-9]{64}\/index\.m3u8$/.test(response.url()));
        await play.click();
        const manifestResponse = await mediaManifest;
        assert.equal(manifestResponse.status(), 200);
        const authorization = await manifestResponse.request().headerValue('Authorization');
        const jellyfinToken = /^MediaBrowser Token="([^"]+)"$/.exec(authorization || '')?.[1];
        assert(jellyfinToken, 'hls.js must send Jellyfin Authorization');
        assert.equal(new URL(manifestResponse.url()).search, '');
        assert.equal((await context.request.get(manifestResponse.url())).status(), 401);
        if (playbackOnly) {
            const manifest = await manifestResponse.text();
            assert.match(manifest, /^resource-[a-f0-9]{64}\.bin$/m);
            assert.doesNotMatch(manifest, /PROGRAM-DATE-TIME/);
            const nativeUrl = new URL(manifestResponse.url());
            nativeUrl.searchParams.set('ApiKey', jellyfinToken);
            const nativeResponse = await context.request.get(nativeUrl.href);
            assert.equal(nativeResponse.status(), 200);
            const nativeManifest = await nativeResponse.text();
            const nativeSegment = nativeManifest.split(/\r?\n/).find(line => line.startsWith('resource-'));
            assert(nativeSegment?.includes('?ApiKey='), 'Native HLS segments must carry Jellyfin authentication');
            assert.equal((await context.request.get(new URL(nativeSegment, nativeUrl).href)).status(), 200);
        }
        const video = dialog.locator('video');
        await video.waitFor();
        await video.evaluate(element => element.play().catch(() => {}));
        await page.waitForFunction(() => {
            const video = document.querySelector('.tvArchiveActions video');
            return video && video.readyState >= 2 && video.currentTime > 0.1;
        });
        if (playbackOnly) {
            const revoked = page.waitForResponse(response =>
                response.request().method() === 'DELETE' && response.url().includes('/Catchup/Playback/'));
            await dialog.getByRole('button', { name: 'Close', exact: true }).click();
            assert.equal((await revoked).status(), 204);
            assert.equal((await context.request.get(manifestResponse.url(), { headers: { Authorization: authorization } })).status(), 404);
            console.log('Stock Web played and closed a prior-day HLS programme without provider timestamps.');
            return;
        }
        await dialog.getByRole('button', { name: 'Record from archive' }).click();
        await dialog.getByText('Saved to Recordings', { exact: true }).waitFor();
        console.log('Stock Web date tabs opened, played, and recorded a prior-day programme.');
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
