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

        const link = page.locator('a[href="../Catchup/Archive"]:visible').first();
        const popup = page.waitForEvent('popup');
        await link.click();
        const archive = await popup;
        await archive.waitForURL(base + '/Catchup/Archive');
        await archive.getByLabel('Jellyfin username').fill(username);
        await archive.getByLabel('Password').fill(password);
        const authenticated = archive.waitForResponse(response =>
            response.url().endsWith('/Users/AuthenticateByName') && response.status() === 200);
        await archive.getByRole('button', { name: 'Sign in' }).click();
        const session = await (await authenticated).json();

        const previousDay = new Date(Date.now() - 86_400_000).toISOString().slice(0, 10);
        await archive.getByLabel('Date').fill(previousDay);
        await archive.getByLabel('Date').dispatchEvent('change');
        const previous = archive.locator(`#programmes li:has(time[datetime^="${previousDay}"])`).last();
        const title = await previous.locator('strong').textContent();
        await previous.getByRole('button', { name: 'Record', exact: true }).click();
        await previous.getByText('Saved to Recordings').waitFor();

        const authorization = `MediaBrowser Client="Stock Archive Test", Device="Browser", DeviceId="stock-archive-test", Version="1", Token="${session.AccessToken}"`;
        const limit = Date.now() + 30_000;
        let recording;
        while (!recording && Date.now() < limit) {
            const response = await archive.request.get(base + '/LiveTv/Recordings', {
                headers: { Authorization: authorization }
            });
            assert.equal(response.status(), 200);
            const matches = (await response.json()).Items.filter(item => item.Name === title);
            assert(matches.length <= 1, 'Expected a single recording for the programme');
            [recording] = matches;
            if (!recording) {
                await new Promise(resolve => setTimeout(resolve, 500));
            }
        }
        assert(recording, 'Expected the archive recording in native Recordings');
        assert(recording.RunTimeTicks >= 580000000 && recording.RunTimeTicks <= 620000000);
        console.log('Stock Web menu, ordinary account, previous-day guide, and native Recordings passed.');
    } finally {
        await browser.close();
    }
}

main().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
