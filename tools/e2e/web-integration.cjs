const assert = require('node:assert/strict');
const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright-core');

const base = (process.env.JELLYFIN_URL || 'http://127.0.0.1:18114').replace(/\/+$/, '');
const username = process.env.JELLYFIN_VIEWER || 'catchup-viewer';
const password = process.env.JELLYFIN_TEST_PASSWORD;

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

        const date = page.locator('.tvArchiveDate input:visible').first();
        const native = await page.evaluate(async () => {
            const client = window.ApiClient;
            const now = new Date();
            const result = await client.getLiveTvPrograms({
                UserId: client.getCurrentUserId(), MaxStartDate: now.toISOString(),
                MinEndDate: new Date(now.getTime() - 1_800_000).toISOString(), EnableTotalRecordCount: true
            });
            return result.Items.find(item => new Date(item.EndDate) < now)?.Id;
        });
        assert(native, 'Expected a recently ended programme in the stock guide');
        await date.waitFor();
        await date.dispatchEvent('change');
        const nativeCell = page.locator(`.programCell[data-id="${native}"]:visible`).first();
        await nativeCell.click();
        const nativeDialog = page.locator('.recordingDialog.tvArchiveActions:not(.tvArchiveDialog):visible').last();
        await nativeDialog.getByRole('button', { name: 'Record from archive' }).waitFor();
        await nativeDialog.locator('.btnCancel').click();

        const previous = new Date(Date.now() - 86_400_000).toISOString().slice(0, 10);
        await date.fill(previous);
        await date.dispatchEvent('change');

        const programme = page.locator(`.programCell[data-startdate^="${previous}"]:visible`).last();
        await programme.click();
        const dialog = page.locator('.recordingDialog.tvArchiveActions:visible').last();
        await dialog.waitFor();
        const play = dialog.getByRole('button', { name: 'Play from archive' });
        await play.click();
        const video = dialog.locator('video');
        await video.waitFor();
        await video.evaluate(element => element.play().catch(() => {}));
        await page.waitForFunction(() => {
            const video = document.querySelector('.tvArchiveActions video');
            return video && video.readyState >= 2 && video.currentTime > 0.1;
        });
        await dialog.getByRole('button', { name: 'Record from archive' }).click();
        await dialog.getByText('Saved to Recordings', { exact: true }).waitFor();
        console.log('Stock Web enhanced the native dialog and opened, played, and recorded a prior-day programme.');
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
