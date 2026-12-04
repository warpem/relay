// Run against `scripts/warp-dev.py --tomo` only; this starts and stops processing, rates, excludes and redoes a series.
// With WARP_TOMO_FAILING=<series>, the launcher runs with `--mock-fail-command TomoEtomoPatchTrack --mock-fail-path <series>`:
// the check finds that series' failed alignment through the header. With WARP_TOMO_RETRY=<series>, the launcher was
// restarted without the failure: the check retries the alignment and sees the series recover.
import assert from 'node:assert/strict';
import { readFile, mkdir } from 'node:fs/promises';
import { resolve, join } from 'node:path';
import { tmpdir } from 'node:os';
const state = process.argv[2] ?? process.env.WARP_DEV_STATE;
if (!state) throw new Error('Usage: node warp-tomo-mock.mjs <local dev state directory>');
const config = JSON.parse(await readFile(join(resolve(state), 'dev-session.json'), 'utf8'));
const url = new URL(config.url);
assert.equal(url.hostname, '127.0.0.1', 'Only the isolated local mock launcher is supported.');
assert.equal(config.tomo, true, 'Refusing to mutate a session the launcher did not make with --tomo.');
const tomograms = Number(process.env.WARP_TOMO_TOMOGRAMS ?? 2);
const failing = process.env.WARP_TOMO_FAILING, retrying = process.env.WARP_TOMO_RETRY;
const artifacts = process.env.WARP_TEST_ARTIFACTS ?? join(tmpdir(), 'warp-tomo-mock-browser');
await mkdir(artifacts, { recursive: true });
const { chromium } = await import(process.env.PLAYWRIGHT_MODULE ?? 'playwright');
const browser = await chromium.launch({ headless: true,
    ...(process.env.PLAYWRIGHT_EXECUTABLE_PATH ? { executablePath: process.env.PLAYWRIGHT_EXECUTABLE_PATH } : {}) });
const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
const page = await context.newPage();
const errors = [];
page.on('pageerror', error => errors.push(error.message));
page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
const button = (scope, text) => scope.locator('fluent-button').filter({ hasText: new RegExp('^\\s*' + text + '\\s*$') });
// force: a disabled tab is aria-disabled but still takes the click that opens its popover.
const tab = text => page.locator('.workspace-nav').getByRole('button', { name: new RegExp('^' + text) }).click({ force: true });
const number = selector => page.locator(selector).innerText().then(t => Number(t.replace(/[^\d]/g, '') || 0));
const waitPaused = () => page.waitForFunction(() =>
    document.querySelector('.run-label')?.textContent.trim() === 'Paused' &&
    !document.querySelector('#processing-toggle')?.hasAttribute('disabled'), null, { timeout: 90000 });
const shot = name => page.screenshot({ path: join(artifacts, name + '.png'), fullPage: true });
const laneFigure = lane => page.locator(`.lanes [aria-label="${lane} workers"] .lane-figure`).innerText();
// The header's count of a series filter, the filter chip's, and the table's rows under it agree, read in one frame.
const countsAgree = filter => page.waitForFunction(f => {
    const header = (() => {
        if (f === 'failed') return Number(document.querySelector('.stat.danger .error-link')?.textContent.match(/^([\d,]+) series$/)?.[1].replace(/,/g, '') ?? 0);
        const line = document.querySelector('#series-count + dd')?.textContent ?? '';
        return Number(line.match(new RegExp('([\\d,]+) ' + f))?.[1].replace(/,/g, '') ?? 0);
    })();
    const chip = Number(document.querySelector(`.status-chips [data-filter="${f}"] b`)?.textContent.replace(/,/g, '') ?? 0);
    const selected = document.querySelector(`.status-chips [data-filter="${f}"]`)?.getAttribute('aria-pressed') === 'true';
    const rows = Number(document.querySelector('.match-count')?.textContent.match(/^([\d,]+) of/)?.[1].replace(/,/g, '') ?? -1);
    return selected && header === chip && chip === rows ? { header, chip, rows } : null;
}, filter, { timeout: 30000 }).then(h => h.jsonValue());
const selectFilter = async filter => {
    const chip = page.locator(`.status-chips [data-filter="${filter}"]`);
    if (await chip.getAttribute('aria-pressed') !== 'true') await chip.click();
};
// The page does not scroll sideways, and what a narrow window must keep is on screen.
const fitsNarrow = async (label, selectors) => {
    const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    assert.ok(overflow <= 0, `${label}: the page scrolls ${overflow} px sideways`);
    for (const selector of selectors) {
        const box = await page.locator(selector).first().boundingBox();
        assert.ok(box && box.width > 0 && box.height > 0, `${label}: ${selector} not shown`);
        assert.ok(box.x >= 0 && box.x + box.width <= 400 + 0.5, `${label}: ${selector} spans ${box.x}–${box.x + box.width} px`);
    }
};
try {
    const login = await context.request.post(new URL('/process-login', url).href,
        { form: { Username: config.username, Password: config.password } });
    assert.ok(login.ok(), 'Login failed');
    await page.goto(new URL(config.route ?? '/P1/S1/V1/J1', url).href);
    await page.locator('.study-page .session-header').waitFor();
    assert.deepEqual(await page.locator('.workspace-nav .tab').allInnerTexts().then(t => t.map(x => x.replace(/\s*\d[\d,]*$/, '').trim())),
        ['Setup', 'Overview', 'Series', 'Gallery', 'Inspect picking', 'Exports']);
    // Template matching is off in the mock session: Inspect picking is the one disabled tab, and says why.
    assert.equal(await page.locator('.workspace-nav .tab.disabled').innerText(), 'Inspect picking');
    await tab('Inspect picking');
    assert.match(await page.locator('.tab-popover').innerText(), /Template matching is off/);
    await tab('Inspect picking');
    for (const lane of ['Live', 'Heavy', 'Denoiser'])
        assert.equal(await page.locator(`.lanes [aria-label="${lane} workers"]`).count(), 1, `${lane} lane control missing`);
    if ((await page.locator('#processing-toggle').innerText()).includes('Stop')) {
        await page.locator('#processing-toggle').click();
        await waitPaused();
    }
    const detail = page.locator('.series-detail');
    const retryButtons = () => detail.locator('fluent-button').filter({ hasText: /^\s*Retry/ });
    // The header's failed series lead to them: the Series tab under the Failed filter, the series selected.
    const openFailed = async name => {
        await page.locator('.stat.danger .error-link').click();
        await page.locator('.status-chips [data-filter="failed"][aria-pressed="true"]').waitFor();
        console.log('PASS: failed series agree in the header, chip and table', JSON.stringify(await countsAgree('failed')));
        const rows = page.locator('.series-table tbody tr');
        assert.equal(await rows.count(), 1);
        await rows.filter({ hasText: name }).click();
        await detail.waitFor();
    };

    if (retrying) {
        await page.setViewportSize({ width: 1920, height: 1000 });
        await page.waitForFunction(() => /^1 series$/.test(document.querySelector('.stat.danger .error-link')?.textContent.trim() ?? ''), null, { timeout: 60000 });
        await openFailed(retrying);
        assert.equal(await retryButtons().count(), 1, 'One Retry for the failed alignment');
        await retryButtons().click();
        // Paused, the retry clears the failure; the alignment runs once processing starts.
        await page.waitForFunction(() => !document.querySelector('.stat.danger'), null, { timeout: 30000 });
        assert.equal(await retryButtons().count(), 0);
        await page.locator('#processing-toggle').click();
        await page.waitForFunction(() => document.querySelector('.run-label')?.textContent.trim() === 'Processing', null, { timeout: 90000 });
        await page.waitForFunction(() => [...document.querySelectorAll('.series-detail .stage-step')].some(s => s.title === 'Reconstruction · done'), null, { timeout: 300000 });
        assert.equal(await page.locator('.stat.danger').count(), 0, 'The retried series failed again');
        console.log(`PASS: retried the alignment of ${retrying}; it is reconstructed`);
        await shot('retried');
        await page.locator('#processing-toggle').click();
        await waitPaused();
        assert.deepEqual(errors, []);
    } else {
        await page.locator('#processing-toggle').click();
        await page.waitForFunction(() => document.querySelector('.run-label')?.textContent.trim() === 'Processing', null, { timeout: 90000 });
        // Workers start per lane: the Live count reads running/target.
        await page.waitForFunction(() => Number(document.querySelector('.lanes [aria-label="Live workers"] .lane-figure b')?.textContent ?? 0) >= 1, null, { timeout: 90000 });
        await page.waitForFunction(n => Number(document.querySelector('#tomogram-count')?.textContent.replace(/[^\d]/g, '') || 0) >= n,
            tomograms, { timeout: 300000 });
        assert.match(await page.locator('#series-count').innerText(), /^\d+ imported$/);
        assert.match(await page.locator('#tilt-count').innerText(), /^\d[\d,]* movies · /);
        assert.equal(await page.locator('.action-error').count(), 0, 'A command failed');
        if (failing)
            await page.waitForFunction(() => /^1 series$/.test(document.querySelector('.stat.danger .error-link')?.textContent.trim() ?? ''), null, { timeout: 300000 });
        else
            assert.equal(await page.locator('.error-link').count(), 0, 'Series or tilt movies failed');
        console.log(`PASS: header counts live (${await number('#tomogram-count')} tomograms, ${await page.locator('#series-count').innerText()})`);
        await shot('header-running');

        // Live workers resize while running, through the lane's −/+; Heavy keeps its count.
        const live = page.locator('.lanes [aria-label="Live workers"]');
        const target = async () => Number((await live.locator('.lane-figure').innerText()).split('/').pop());
        const before = await target(), heavy = (await laneFigure('Heavy')).split('/').pop();
        await live.locator('fluent-button[title="More Live workers"]').click();
        await page.waitForFunction(n => document.querySelector('.lanes [aria-label="Live workers"] .lane-figure')?.textContent.trim().endsWith('/' + n), before + 1);
        assert.equal((await laneFigure('Heavy')).split('/').pop(), heavy, 'Resizing Live changed Heavy');
        await live.locator('fluent-button[title="Fewer Live workers"]').click();
        await page.waitForFunction(n => document.querySelector('.lanes [aria-label="Live workers"] .lane-figure')?.textContent.trim().endsWith('/' + n), before);
        assert.equal((await laneFigure('Heavy')).split('/').pop(), heavy, 'Resizing Live changed Heavy');
        console.log(`PASS: running Live lane resized up and down; Heavy stayed at ${heavy}`);

        // Wide enough for the table beside the selected series' detail (narrower, the detail replaces the table).
        await page.setViewportSize({ width: 1920, height: 1000 });
        if (failing) {
            await openFailed(failing);
            assert.equal(await retryButtons().count(), 1, 'One Retry for the failed alignment');
            assert.match(await retryButtons().innerText(), /^Retry Alignment/);
            assert.ok([...await detail.locator('.stage-step').evaluateAll(s => s.map(x => x.title))].includes('Alignment · failed'));
            await shot('failed-detail');
            console.log(`PASS: ${failing}'s failed alignment offers one Retry`);
            await detail.locator('fluent-button[title="Close the series"]').click();
            await page.locator('.status-chips [data-filter="all"]').click();
        } else await tab('Series');
        const rows = page.locator('.series-table tbody tr');
        await page.waitForFunction(() => document.querySelectorAll('.series-table tbody tr').length >= 2);
        // A series still acquiring or waiting for its missing movie reads so in the chips, while finished ones show their dots.
        await page.waitForFunction(() => Number(document.querySelector('.status-chips [data-filter="growing"] b')?.textContent ?? 0) >= 1, null, { timeout: 120000 });
        assert.ok(await rows.first().locator('.stage-dots, svg').count() > 0, 'Stage dots missing');
        // A filter that matches none has no chip; the header then counts none either.
        for (const filter of ['growing', 'held']) {
            if (await page.locator(`.status-chips [data-filter="${filter}"]`).count() === 0) {
                assert.doesNotMatch(await page.locator('#series-count + dd').innerText(), new RegExp('\\d ' + filter));
                console.log(`PASS: no ${filter} series in the header or the chips`);
                continue;
            }
            await selectFilter(filter);
            console.log(`PASS: ${filter} series agree in the header, chip and table`, JSON.stringify(await countsAgree(filter)));
        }
        await page.locator('.status-chips [data-filter="all"]').click();

        const reconstructed = rows.filter({ hasText: 'TS_01' });
        await reconstructed.click();
        await detail.waitFor();
        assert.match(await detail.locator('.series-title').innerText(), /^TS_01$/);
        await shot('series-detail');

        // Rating: 4 stars, shown in the detail and the table; then cleared, so the check repeats.
        const rating = detail.locator('.star-rating');
        await page.waitForFunction(() => document.querySelector('.series-detail .star-rating')?.getAttribute('aria-readonly') !== 'true', null, { timeout: 120000 });
        if (await rating.getAttribute('aria-valuenow') !== '0') {
            await rating.locator('button.star.on').first().click();
            await page.waitForFunction(() => document.querySelector('.series-detail .star-rating')?.getAttribute('aria-valuenow') === '0');
        }
        await rating.locator('button[title="4 stars"]').click();
        await page.waitForFunction(() => document.querySelector('.series-detail .star-rating')?.getAttribute('aria-valuenow') === '4');
        await page.waitForFunction(() => [...document.querySelectorAll('.series-table tbody tr.active-row .star-rating')].some(r => r.getAttribute('aria-valuenow') === '4'));
        assert.equal(await page.locator('.status-chips [data-filter="4stars"] b').innerText(), '1');
        console.log('PASS: rating set to 4 stars in the detail and the table');

        // Exclusion: the row is struck and counted under Excluded; Include restores it.
        const excludedChip = page.locator('.status-chips [data-filter="excluded"] b');
        const excludedBefore = await excludedChip.count() ? Number(await excludedChip.innerText()) : 0;
        await button(detail, 'Exclude series').click();
        await button(detail, 'Include series').waitFor();
        await page.locator('.series-table tbody tr.active-row.excluded-row').waitFor();
        assert.equal(Number(await page.locator('.status-chips [data-filter="excluded"] b').innerText()), excludedBefore + 1);
        await shot('series-excluded');
        await button(detail, 'Include series').click();
        await button(detail, 'Exclude series').waitFor();
        await page.locator('.series-table tbody tr.active-row:not(.excluded-row)').waitFor();
        await rating.locator('button[title="Clear the rating"]').click();
        await page.waitForFunction(() => document.querySelector('.series-detail .star-rating')?.getAttribute('aria-valuenow') === '0');
        assert.equal(await page.locator('.action-error').count(), 0, 'A series command failed');
        console.log('PASS: series excluded and included again');

        // Redo from Reconstruction: the step leaves done, runs again and is done again.
        await page.evaluate(() => {
            window.__reconstruction = [];
            const record = () => { const t = [...document.querySelectorAll('.series-detail .stage-step')].find(s => s.title.startsWith('Reconstruction · '))?.title; if (t) window.__reconstruction.push(t); };
            new MutationObserver(record).observe(document.querySelector('.series-detail'), { subtree: true, childList: true, attributes: true, attributeFilter: ['title'] });
        });
        await button(detail, 'Redo from stage…').click();
        await page.locator('.redo-popover li button', { hasText: /^Reconstruction$/ }).click();
        await button(page.locator('.redo-popover'), 'Redo from Reconstruction').click();
        await page.waitForFunction(() => window.__reconstruction.some(t => t !== 'Reconstruction · done') &&
            [...document.querySelectorAll('.series-detail .stage-step')].some(s => s.title === 'Reconstruction · done'), null, { timeout: 120000 });
        assert.equal(await page.locator('.action-error').count(), 0, 'The redo failed');
        console.log('PASS: redid TS_01 from Reconstruction:', [...new Set(await page.evaluate(() => window.__reconstruction))].join(' → '));

        // About 400 px: no sideways page scroll; the header, tabs, lanes and the detail or table stay on screen.
        const narrow = async (label, mode) => {
            await page.setViewportSize({ width: 400, height: 900 });
            await page.waitForTimeout(400);
            if (!await detail.isVisible()) await rows.filter({ hasText: 'TS_01' }).click();
            await detail.waitFor();
            await fitsNarrow(`${label} detail`, ['.session-header', '#processing-toggle', '.lanes', '.workspace-nav', '.series-detail', '.stage-steps']);
            await shot(`series-400${mode}`);
            await detail.locator('fluent-button[title="Close the series"]').click();
            await page.waitForTimeout(300);
            await fitsNarrow(`${label} table`, ['.stage-selector', '.status-chips', '.match-count']);
            const lanes = await page.locator('.lanes').boundingBox();
            assert.ok(lanes.height <= 44, `${label}: the lanes take ${lanes.height} px`);
            await tab('Inspect picking');
            const popover = await page.locator('.tab-popover').boundingBox();
            assert.ok(popover && popover.x >= 0 && popover.x + popover.width <= 400.5, `${label}: the tab popover spans ${popover?.x}–${popover && popover.x + popover.width} px`);
            await shot(`popover-400${mode}`);
            await tab('Inspect picking');
            await tab('Series');
            await shot(`table-400${mode}`);
            console.log(`PASS: ${label} fits 400 px`);
        };
        const rightPanel = title => page.locator(`fluent-button[title="${title} right panel"]`);
        if (await rightPanel('Collapse').count()) await rightPanel('Collapse').click();
        await narrow('light', '');
        await page.setViewportSize({ width: 1920, height: 1000 });
        await shot('series-wide');
        await page.locator('#Theme').click();
        await page.waitForTimeout(400);
        await shot('series-dark');
        await narrow('dark', '-dark');
        await page.setViewportSize({ width: 1920, height: 1000 });
        await page.locator('#Theme').click();

        await page.locator('#processing-toggle').click();
        await waitPaused();
        console.log('PASS: stopped through the normal Relay lifecycle');
        assert.deepEqual(errors, []);
    }
} catch (error) {
    await shot('failure').catch(() => {});
    console.error((await page.locator('body').innerText()).slice(-4000));
    throw error;
} finally {
    await browser.close();
}
