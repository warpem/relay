// Run against `scripts/warp-dev.py --tomo` only; this starts and stops processing, rates, excludes and redoes a series.
// On a session never started, it first checks the Overview's grey map.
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
// The header's lanes each keep their name on screen.
const lanesFit = async label => {
    for (const lane of ['Live', 'Heavy', 'Denoiser']) {
        const control = page.locator(`.lanes [aria-label="${lane} workers"]`);
        const box = await control.boundingBox();
        assert.ok(box && box.x >= 0 && box.x + box.width <= 400.5, `${label}: the ${lane} lane spans ${box?.x}–${box && box.x + box.width} px`);
        const name = control.locator('.lane-name');
        assert.ok(await name.isVisible() && (await name.innerText()).trim() === lane, `${label}: the ${lane} lane lost its name`);
    }
};
// Setup while processing runs: the input folder is refused; the template card shows the file and read-only score
// bounds; an odd export box is an error and a slow one a hint; the box's draft shows in the bar with what applying does
// and is applied; a TS CTF draft redoes series and is reverted; Re-estimate says what it does; the applied change is in
// the history; lane shapes are locked; at 400 px, light and dark, nothing scrolls sideways.
const setting = path => page.locator(`.setting-row[data-setting="${path}"]`);
const rail = name => page.locator(`#rail-${name}`).click();
const barText = () => page.locator('#changes-impact').innerText();
const editNumber = async (path, value) => {
    const input = setting(path).locator('input');
    await input.fill(String(value));
    await input.press('Tab');
};
const waitText = (selector, pattern, timeout = 15000) => page.waitForFunction(([s, p, f]) =>
    new RegExp(p, f).test(document.querySelector(s)?.textContent.trim() ?? ''), [selector, pattern.source, pattern.flags], { timeout });
async function setupWhileRunning() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Setup');
    await page.locator('.tomo-setup').waitFor();
    await waitText('#changes-clean', /^All settings applied/);
    const historyBefore = await page.evaluate(() => document.querySelector('#rail-History .entry-summary')?.textContent.match(/^(\d+) change/)?.[1] ?? '0').then(Number);

    await rail('Input');
    assert.equal(await setting('Input.MovieFolder').locator('.setting-note.locked').innerText(), 'Stop processing to change where the tilt movies are found.');
    await shot('setup-input-running');
    console.log('PASS: the movie folder is refused while running, with the reason');

    // The template card: the launcher's map file, prepared from its header, and score bounds only Inspect picking sets.
    await rail('TemplateMatching');
    const card = page.locator('.template-card');
    await page.waitForFunction(() => /Ready/.test(document.querySelector('.template-card .template-status')?.textContent ?? ''), null, { timeout: 120000 });
    assert.match(await card.locator('.template-name').innerText(), /blob\.mrc/);
    assert.match(await card.innerText(), /4 Å\/px \(map header\) · 16 × 16 × 16 px/);
    const bounds = card.locator('.bounds');
    assert.match(await bounds.locator('header').innerText(), /Score bounds\s*read-only/);
    assert.match(await bounds.locator('p').innerText(), /^(None · particle export waits until they are applied|Applied · |Kept, not applied · )/);
    assert.equal(await bounds.locator('input, fluent-number-field, fluent-text-input').count(), 0, 'The score bounds are editable in Setup');
    await shot('setup-template');
    console.log(`PASS: the template card reads "${(await card.locator('.template-name').innerText()).replace(/\s+/g, ' ')}", bounds "${await bounds.locator('p').innerText()}"`);

    // The export box: an odd box is an error that blocks Apply and a slow even box a note.
    await rail('ParticleExport');
    assert.equal(await page.locator('#rail-ParticleExport .off-word').count(), 0, 'Particle export is off in the mock session');
    const box = setting('ParticleExport.BoxPx');
    const target = await box.locator('input').inputValue() === '242' ? 244 : 242;
    await editNumber('ParticleExport.BoxPx', 241);
    await waitText('#changes-count', /^1 unapplied change$/);
    await waitText('#changes-impact', /^The box must be an even number of pixels; 241 is not\.$/);
    assert.equal(await page.locator('.changes-bar.danger').count(), 1, 'An invalid draft does not mark the bar');
    assert.notEqual(await page.locator('#setup-apply').getAttribute('disabled'), null, 'Apply is enabled for an odd box');
    assert.match(await box.locator('.setting-note.issue-error').innerText(), /must be an even number/);
    await shot('setup-export-odd');
    await editNumber('ParticleExport.BoxPx', target);
    await waitText('.setting-row[data-setting="ParticleExport.BoxPx"] .setting-note', new RegExp(`^A box of ${target} px is slow to Fourier transform; \\d+ px is not`));
    await waitText('#changes-count', /^1 unapplied change$/);
    assert.equal((await page.locator('#setup-apply').innerText()).trim(), 'Apply');
    assert.match(await page.locator('.changes-bar .item[data-setting="ParticleExport.BoxPx"]').innerText(), new RegExp(`Particle export · Box size[\\s\\S]*→ ${target} px`));
    console.log(`PASS: the export box draft reads: ${await barText()}`);
    await shot('setup-export-draft');
    await page.locator('#setup-apply').click();
    await waitText('#changes-clean', /^All settings applied · last change just now/);
    assert.equal(await box.locator('input').inputValue(), String(target));
    console.log(`PASS: export box ${target} px applied while running; 241 was refused`);

    // A TS CTF limit redoes the series with a CTF: the bar names them, its details list the steps; Apply asks first,
    // listing them; then Cancel and Revert.
    await rail('SeriesCtf');
    const limit = setting('SeriesCtf.HighResolutionAngstrom').locator('input');
    const limitBefore = await limit.inputValue();
    await editNumber('SeriesCtf.HighResolutionAngstrom', Number(limitBefore) + 0.5);
    await waitText('#changes-impact', /redoes \d+ series from TS CTF/i);
    assert.equal((await page.locator('#setup-apply').innerText()).trim(), 'Apply');
    assert.ok(await page.locator('#rail-SeriesCtf .redo-count').count() === 1, 'The rail does not count what TS CTF redoes');
    await button(page.locator('.changes-bar'), 'Details').click();
    assert.match(await page.locator('.changes-bar .details').innerText(), /TS CTF/);
    await shot('setup-tsctf-draft');
    await page.locator('#setup-apply').click();
    await page.locator('#setup-confirm').waitFor();
    assert.match((await page.locator('#setup-confirm').innerText()).trim(), /^Apply and redo \d+ series$/);
    await shot('setup-tsctf-confirm');
    console.log(`PASS: a TS CTF draft asks "${(await page.locator('#setup-confirm').innerText()).trim()}": ${await barText()}`);
    await button(page.locator('.changes-bar .details'), 'Cancel').click();
    await page.locator('#setup-confirm').waitFor({ state: 'detached' });
    await button(page.locator('.changes-bar'), 'Revert').click();
    await waitText('#changes-clean', /^All settings applied/);
    assert.equal(await limit.inputValue(), limitBefore);
    console.log('PASS: Revert dropped the draft');

    await page.locator('.changes-bar .link', { hasText: 'Applied changes' }).click();
    const latest = page.locator('.history > li').first();
    await latest.waitFor();
    assert.equal(await page.locator('.history > li').count(), historyBefore + 1);
    assert.match(await latest.innerText(), new RegExp(`Box size[\\s\\S]*${target} px`));
    await shot('setup-history');
    console.log('PASS: the applied export box leads the history');

    // Re-estimate says what it does, from the session, before it does it.
    await rail('Checkpoint');
    const reestimate = button(page.locator('.setup-page-header'), 'Re-estimate');
    await reestimate.waitFor({ timeout: 120000 });
    await reestimate.click();
    const confirm = page.locator('#reestimate-confirm');
    await confirm.waitFor();
    assert.match(await confirm.innerText(), /(estimated anew|estimated again)/);
    assert.match(await confirm.innerText(), /\d+ series/);
    await shot('setup-reestimate-confirm');
    console.log(`PASS: Re-estimate asks: ${(await confirm.locator('span').first().innerText()).trim()}`);
    await button(confirm, 'Cancel').click();
    await confirm.waitFor({ state: 'detached' });
    assert.match(await page.locator('#checkpoint-phase').innerText(), /^(collecting \d+ of \d+|estimating|settled|defocus handedness re-estimating|known from the settings)$/);

    await rail('Lanes');
    await page.locator('.lanes-table').waitFor();
    assert.match(await page.locator('.setup-now.locked').innerText(), /^Stop processing to change a lane's queue or worker shape/);
    assert.ok(await page.locator('.lanes-table [aria-label="Heavy GPU memory (GB)"]').evaluate(e => e.matches(':disabled')), 'A lane shape is editable while running');
    assert.deepEqual(await page.locator('.lanes-table thead th:not(:first-child)').allInnerTexts().then(t => t.map(x => x.trim()).filter(Boolean)), ['Live', 'Heavy', 'Denoiser']);
    await shot('setup-lanes-running');

    // About 400 px, light and dark, with a draft in the bar.
    const narrowSetup = async mode => {
        await page.setViewportSize({ width: 400, height: 900 });
        await rail('ParticleExport');
        await editNumber('ParticleExport.BoxPx', target === 242 ? 256 : 240);
        await page.locator('#changes-count').waitFor();
        await page.waitForTimeout(400);
        await fitsNarrow(`setup ${mode}`, ['.setup-rail', '.setup-page-header', '#changes-count', '#setup-apply', '.lanes']);
        await lanesFit(`setup ${mode}`);
        await shot(`setup-400${mode ? '-' + mode : ''}`);
        await button(page.locator('.changes-bar'), 'Revert').click();
        await waitText('#changes-clean', /^All settings applied/);
        await rail('Lanes');
        await page.waitForTimeout(300);
        await fitsNarrow(`setup lanes ${mode}`, ['.setup-page-header', '.lanes-table-wrap']);
        await shot(`setup-lanes-400${mode ? '-' + mode : ''}`);
        await page.setViewportSize({ width: 1440, height: 900 });
    };
    const rightPanel = title => page.locator(`fluent-button[title="${title} right panel"]`);
    if (await rightPanel('Collapse').count()) await rightPanel('Collapse').click();
    await narrowSetup('');
    await page.locator('#Theme').click();
    await page.waitForTimeout(400);
    await narrowSetup('dark');
    await page.locator('#Theme').click();
    console.log('PASS: Setup fits 400 px in light and dark');
    assert.equal(await page.locator('.action-error').count(), 0, 'A Setup command failed');
}

// Nothing in the Overview is cut off or off screen: no element clips its own text, and none leaves the window.
const overviewCut = () => page.evaluate(() => {
    const bad = [];
    for (const el of document.querySelectorAll('.overview *')) {
        if (el.closest('svg')) continue;
        const s = getComputedStyle(el), r = el.getBoundingClientRect();
        if (s.display === 'none' || s.visibility === 'hidden' || r.width === 0 && r.height === 0) continue;
        const name = `${el.tagName.toLowerCase()}.${[...el.classList].join('.')} "${el.textContent.trim().slice(0, 40)}"`;
        if ((s.overflowX !== 'visible' || s.textOverflow === 'ellipsis') && el.scrollWidth > el.clientWidth + 1) bad.push(`${name} clips ${el.scrollWidth - el.clientWidth} px`);
        if (r.right > window.innerWidth + 0.5 || r.left < -0.5) bad.push(`${name} spans ${Math.round(r.left)}–${Math.round(r.right)} px`);
    }
    return bad;
});
// The Overview while processing: the map's counts are the Series tab's, the lanes panel reads as the header, the timeline
// has a row per series and, with a failing alignment, the residual trend has a red mark and no point for it.
async function overviewRunning() {
    await page.setViewportSize({ width: 1920, height: 1000 });
    await tab('Overview');
    await page.locator('.pipeline-map:not(.not-started)').waitFor();
    // Lanes: the panel's control and workers read as the header's, in one frame.
    const lanes = await page.waitForFunction(() => {
        const out = {};
        for (const lane of ['Live', 'Heavy', 'Denoiser']) {
            const header = document.querySelector(`.session-header .lanes [aria-label="${lane} workers"] .lane-figure`)?.textContent.trim();
            const card = document.querySelector(`.lanes-panel [data-lane="${lane}"]`);
            const control = card?.querySelector('.lane-figure')?.textContent.trim();
            const workers = card?.querySelector('.lane-workers')?.textContent.trim() ?? '';
            const [running, target] = (header ?? '').split('/');
            if (!header || header !== control || !workers.startsWith(`${running} running`) || !workers.endsWith(`of ${target}`)) return null;
            out[lane] = { header, workers, pace: card.querySelector('.lane-pace')?.textContent.trim() };
        }
        return out;
    }, null, { timeout: 30000 }).then(h => h.jsonValue());
    console.log('PASS: the lanes panel reads as the header', JSON.stringify(lanes));

    // Timeline: one row per series.
    const series = await page.waitForFunction(() => {
        const n = Number(document.querySelector('.workspace-nav .tab-count')?.textContent.replace(/[^\d]/g, '') ?? -1);
        const rows = document.querySelectorAll('.session-timeline [data-series]').length;
        return n > 0 && n === rows ? n : null;
    }, null, { timeout: 30000 }).then(h => h.jsonValue());
    assert.equal(await page.locator('.session-timeline .marks .mark.start').count() >= 1, true, 'No start mark on the timeline');
    console.log(`PASS: the timeline has one row per series (${series})`);

    if (failing) {
        const residual = page.locator('.trend-track[data-metric="residual"]');
        await residual.locator('line.failed').first().waitFor({ state: 'attached', timeout: 60000 });
        const marks = await residual.locator('line.failed').evaluateAll(ls => ls.map(l => Number(l.getAttribute('data-index'))));
        const dots = await residual.locator('path.dots').evaluateAll(ps => ps.flatMap(p => [...p.getAttribute('d').matchAll(/M([\d.]+) /g)].map(m => Number(m[1]))));
        assert.equal(marks.length, 1, `${marks.length} failed marks on the residual trend`);
        assert.ok(!dots.includes(marks[0] + 0.5), 'The failed alignment has a residual point');
        assert.equal(await page.locator('.map-cell[data-step="align"] .count[data-status="Failed"]').innerText().then(t => t.trim()), '1');
        const tip = await residual.locator('rect.hit').nth(marks[0]).locator('title').textContent();
        assert.match(tip, /Alignment residual failed$/);
        console.log(`PASS: the failed alignment is a red mark at series slot ${marks[0] + 1} with no residual point (${dots.length} points); its tooltip: ${tip}`);
    }
    await shot('overview-running');

    // A map count opens the Series tab on that step and status, with as many rows.
    const count = page.locator('.map-cell[data-step="align"] .count[data-status="Done"]');
    await count.waitFor();
    const expected = Number((await count.innerText()).replace(/[^\d]/g, ''));
    await count.click();
    await page.locator('.series-table').waitFor();
    const rows = await page.waitForFunction(() => Number(document.querySelector('.match-count')?.textContent.match(/^([\d,]+) of/)?.[1].replace(/,/g, '') ?? -1), null, { timeout: 15000 }).then(h => h.jsonValue());
    const listed = await page.locator('.series-table tbody tr').count();
    assert.equal(rows, expected, `The map counts ${expected} aligned series; the Series tab lists ${rows}`);
    assert.equal(listed, expected);
    assert.equal(await page.locator('.status-chips [data-filter="stage:align:Done"][aria-pressed="true"]').count(), 1, 'The Series tab is not filtered on aligned (done)');
    console.log(`PASS: the map's ${expected} aligned (done) series are the Series tab's ${listed} rows`);
    await page.locator('.status-chips [data-filter="stage:align:Done"]').click();
    await button(page.locator('.stage-selector'), 'All').click();

    // At 400 px, light and dark, nothing in the Overview is cut off.
    const rightPanel = title => page.locator(`fluent-button[title="${title} right panel"]`);
    if (await rightPanel('Collapse').count()) await rightPanel('Collapse').click();
    for (const mode of ['', 'dark']) {
        if (mode) { await page.locator('#Theme').click(); await page.waitForTimeout(400); }
        await page.setViewportSize({ width: 1920, height: 1000 });
        await tab('Overview');
        await page.locator('.pipeline-map').waitFor();
        await page.waitForTimeout(300);
        await shot(`overview-wide${mode ? '-' + mode : ''}`);
        await page.locator('.session-timeline').screenshot({ path: join(artifacts, `overview-timeline${mode ? '-' + mode : ''}.png`) });
        await page.setViewportSize({ width: 400, height: 900 });
        await page.waitForTimeout(500);
        await fitsNarrow(`overview ${mode}`, ['.pipeline-map', '.tilt-trends', '.series-trends', '.lanes-panel', '.session-timeline']);
        const cut = await overviewCut();
        assert.deepEqual(cut, [], `overview 400 px ${mode}: ${cut.join('; ')}`);
        for (const section of ['pipeline-map', 'series-trends', 'lanes-panel', 'session-timeline'])
            await page.locator('.' + section).screenshot({ path: join(artifacts, `overview-400-${section}${mode ? '-' + mode : ''}.png`) });
        console.log(`PASS: the Overview fits 400 px ${mode || 'light'}, nothing cut off`);
    }
    await page.locator('#Theme').click();
    await page.setViewportSize({ width: 1440, height: 900 });
    assert.equal(await page.locator('.action-error').count(), 0, 'An Overview command failed');
}

// Before the first start: the session opens on Setup; the Overview's map is grey, with each step's readiness and no counts.
async function overviewBeforeStart() {
    assert.equal((await page.locator('.workspace-nav .tab.selected').innerText()).trim().replace(/\s*\d+$/, ''), 'Setup', 'A new session does not open on Setup');
    await tab('Overview');
    await page.locator('.pipeline-map.not-started').waitFor();
    assert.equal(await page.locator('.pipeline-map .count').count(), 0, 'The map counts series before the first start');
    const steps = await page.locator('.pipeline-map .node-cell').evaluateAll(cells => cells.map(c => ({
        step: c.dataset.step, readiness: c.querySelector('.readiness')?.textContent.trim(), off: c.classList.contains('off') || c.classList.contains('off')
    })));
    assert.ok(steps.length >= 8 && steps.every(s => s.readiness), 'A step has no readiness: ' + JSON.stringify(steps));
    assert.equal(await page.locator('.overview .tilt-trends, .overview .session-timeline').count(), 0);
    await page.locator('.overview .lanes-panel').waitFor();
    await shot('overview-before-start');
    const rightPanel = title => page.locator(`fluent-button[title="${title} right panel"]`);
    if (await rightPanel('Collapse').count()) await rightPanel('Collapse').click();
    await page.setViewportSize({ width: 400, height: 900 });
    await page.waitForTimeout(400);
    const cut = await overviewCut();
    assert.deepEqual(cut, [], `overview before start at 400 px: ${cut.join('; ')}`);
    await shot('overview-before-start-400');
    await page.setViewportSize({ width: 1440, height: 900 });
    console.log('PASS: before the first start the map is grey:', steps.map(s => `${s.step}: ${s.readiness}`).join(' | '));
    await tab('Setup');
}

// The Series detail's sub-tabs for the selected series: each shows its viewer; a step opens its sub-tab.
const detailPane = () => page.locator('.series-detail');
const subTab = async id => {
    await detailPane().locator(`.sub-tab[data-tab="${id}"]`).click();
    await detailPane().locator(`.sub-tab.selected[data-tab="${id}"]`).waitFor();
};
const historyRuns = () => detailPane().locator('.history-table tbody tr').evaluateAll(rows => rows.map(r => ({
    stages: r.cells[0]?.textContent.trim(), attempt: Number(r.cells[2]?.textContent.trim()), outcome: r.cells[6]?.textContent.trim().split(' ')[0], detail: r.cells[7]?.textContent.trim()
})).filter(r => r.stages));
async function seriesSubTabs(name) {
    const d = detailPane();
    const errorsBefore = errors.length;

    await subTab('tilts');
    await d.locator('.tilt-strip .tilt-tile').first().waitFor();
    assert.ok(await d.locator('.tilt-strip .tilt-tile.used').count() >= 3, 'Fewer than three used tilts');
    await d.locator('.tilt-preview .micrograph-viewer-container').waitFor({ timeout: 30000 });
    await d.locator('.tilt-spectrum canvas').first().waitFor({ timeout: 30000 });
    assert.equal(await d.locator('.tilt-plots svg').count(), 4);
    // A used tilt is a used point: the selected tile's angle is among the Motion plot's used points.
    assert.ok(await d.locator('.tilt-plots circle.used, .tilt-plots .used circle').count() > 0, 'No used points in the tilt plots');
    const tiltsHead = (await d.locator('.sub-head .sub-summary').first().innerText()).trim();
    assert.match(tiltsHead, /^\d+ of \d+ tilts used( · \d+ (dropped by the [a-zA-Z ]+ filter|deselected))*$/);
    assert.match(await d.locator('.trim-effect').innerText(), / · this series only$/);
    await d.locator('button.setup-link', { hasText: /^Every series: Maximum tilt angle ›$/ }).waitFor();
    console.log(`PASS: Tilts shows ${await d.locator('.tilt-strip .tilt-tile').count()} tiles, the micrograph, its spectrum and 4 plots: "${tiltsHead}"`);

    // The TS CTF step opens its sub-tab; the slider moves the shown tilt and the spectrum follows.
    await d.locator('.stage-step', { hasText: /^TS CTF$/ }).click();
    await d.locator('.sub-tab.selected[data-tab="tsctf"]').waitFor();
    assert.equal(await d.locator('.stage-step.current').innerText().then(t => t.trim()), 'TS CTF');
    await d.locator('.spectrum-view canvas').first().waitFor({ timeout: 30000 });
    const label = () => d.locator('.tilt-slider .tilt-label').innerText();
    const before = await label();
    const track = await d.locator('.tilt-slider fluent-slider').boundingBox();
    await page.mouse.click(track.x + track.width * 0.9, track.y + track.height / 2);
    await page.waitForFunction(b => document.querySelector('.series-detail .tilt-slider .tilt-label')?.textContent.trim() !== b.trim(), before, { timeout: 10000 });
    const after = await label();
    await d.locator('.spectrum-view canvas').first().waitFor({ timeout: 30000 });
    await button(d.locator('.spectrum-controls'), 'Tilt CTF').click();
    await d.locator('.spectrum-controls fluent-button.selected', { hasText: 'Tilt CTF' }).waitFor();
    await d.locator('.spectrum-view canvas').first().waitFor({ timeout: 30000 });
    assert.equal(await label(), after, 'Switching the fit moved the tilt');
    assert.match(after, / · tilt \d+ of \d+ used$/);
    const reading = async term => (await d.locator('dl.readings div', { has: page.locator('dt', { hasText: new RegExp(`^${term}$`) }) }).locator('dd').innerText()).trim();
    assert.match(await reading('Astigmatism'), /^(—|\d+\.\d{3} µm( at -?\d+°)?)$/);
    assert.match(await reading('Dose before'), /^\d+\.\d e⁻\/Å²$/);
    await button(d.locator('.spectrum-controls'), 'TS CTF').click();
    await shot('detail-tsctf');
    console.log(`PASS: the TS CTF slider moved from "${before}" to "${after}" and the spectrum switched to the tilt's own fit and back`);

    await subTab('alignment');
    await d.locator('.alignment-grid').waitFor();
    const points = label => page.evaluate(l => [...document.querySelectorAll('.series-detail .tilt-plot')]
        .find(p => p.querySelector('.metric-name')?.textContent.startsWith(l))?.querySelectorAll('.pt').length ?? 0, label);
    await page.waitForFunction(() => [...document.querySelectorAll('.series-detail .tilt-plot')].some(p => /^Residual per tilt/.test(p.querySelector('.metric-name')?.textContent) && p.querySelector('.pt')), null, { timeout: 30000 });
    const residuals = await points('Residual per tilt'), offsets = await points('Axis offset per tilt');
    // X and Y each have a point per kept tilt.
    assert.equal(offsets, 2 * residuals, `${offsets} axis offset points for ${residuals} residuals`);
    await shot('detail-alignment');
    console.log(`PASS: Alignment draws ${residuals} residuals per tilt and ${offsets} X/Y axis offsets`);

    await subTab('tomogram');
    const viewer = d.locator('.slab-viewer > div[id]');
    await viewer.waitFor({ timeout: 30000 });
    await d.locator('.slab-viewer canvas').first().waitFor({ timeout: 30000 });
    // Raw or denoised, once the denoiser made one.
    await page.waitForFunction(() => {
        const b = [...document.querySelectorAll('.series-detail .tomogram-grid .segmented fluent-button')].find(x => /^Denoised/.test(x.textContent.trim()));
        return b && !b.hasAttribute('disabled');
    }, null, { timeout: 300000 });
    const shown = async () => (await d.locator('.tomogram-grid .segmented fluent-button.selected').innerText()).trim();
    const firstId = await viewer.getAttribute('id');
    const first = await shown();
    await button(d.locator('.tomogram-grid .segmented'), first.startsWith('Raw') ? 'Denoised v\\d+' : 'Raw').click();
    await page.waitForFunction(id => { const v = document.querySelector('.series-detail .slab-viewer > div[id]'); return v && v.id !== id && v.querySelector('canvas'); }, firstId, { timeout: 30000 });
    const second = await shown();
    assert.notEqual(second, first);
    await page.waitForFunction(() => /^Shown at [\d.]+ Å\/px$/.test(document.querySelector('.series-detail .shown-at')?.textContent.trim() ?? ''), null, { timeout: 30000 });
    await shot('detail-tomogram');
    console.log(`PASS: the tomogram viewer switched from ${first} to ${second}`);

    await subTab('picking');
    await page.waitForFunction(() => document.querySelector('.series-detail .score-side svg, .series-detail .score-empty'), null, { timeout: 30000 });
    const waits = await d.locator('.bounds-wait').count();
    if (waits) assert.equal((await d.locator('.bounds-wait').innerText()).trim(), 'Picks wait for score bounds');
    else await d.locator('.pick-view .slab-viewer canvas').first().waitFor({ timeout: 30000 });
    await shot('detail-picking');
    console.log(`PASS: Picking shows the score histogram${waits ? ' and waits for score bounds' : ' beside the picks within the bounds'}`);

    await subTab('history');
    const runs = await historyRuns();
    assert.ok(runs.some(r => r.stages === 'Import' && r.outcome === 'done'), 'No import in the history');
    assert.ok(runs.some(r => r.stages === 'Alignment' && r.outcome === 'done'), 'No alignment in the history');
    console.log(`PASS: History lists ${runs.length} runs: ${[...new Set(runs.map(r => r.stages))].join(' | ')}`);
    assert.deepEqual(errors.slice(errorsBefore), [], 'The sub-tabs raised page errors');
    console.log('PASS: every sub-tab rendered without page errors');
}

// Alignment, Tomogram, the next series and back: the first series' Alignment shows its own residuals again.
async function evidenceRoundTrip() {
    const d = detailPane();
    const title = async () => (await d.locator('.series-title').innerText()).trim();
    const residualTips = async () => {
        await page.waitForFunction(() => [...document.querySelectorAll('.series-detail .tilt-plot')].some(p => /^Residual per tilt/.test(p.querySelector('.metric-name')?.textContent) && p.querySelector('.pt')), null, { timeout: 30000 });
        return page.evaluate(() => [...[...document.querySelectorAll('.series-detail .tilt-plot')].find(p => /^Residual per tilt/.test(p.querySelector('.metric-name')?.textContent)).querySelectorAll('.pt title')].map(t => t.textContent));
    };
    await subTab('alignment');
    const first = await title(), tips = await residualTips();
    await subTab('tomogram');
    await d.locator('fluent-button[title="Next series in the table"]').click();
    await page.waitForFunction(n => document.querySelector('.series-detail .series-title')?.textContent.trim() !== n, first, { timeout: 10000 });
    const next = await title();
    await d.locator('fluent-button[title="Previous series in the table"]').click();
    await page.waitForFunction(n => document.querySelector('.series-detail .series-title')?.textContent.trim() === n, first, { timeout: 10000 });
    await subTab('alignment');
    assert.deepEqual(await residualTips(), tips, `${first}'s residuals differ after visiting ${next}`);
    console.log(`PASS: ${first} → Tomogram → ${next} → ${first} → Alignment shows ${first}'s ${tips.length} residuals again`);
}

// A deselected tilt drafts amber, Apply confirms the redo from import, and the series is imported anew without it;
// ticked again and applied, it is used again.
async function tiltDraft(name) {
    const d = detailPane();
    await subTab('history');
    const imports = async () => (await historyRuns()).filter(r => r.stages === 'Import').length;
    const importsBefore = await imports();
    await subTab('tilts');
    const usedLine = async () => Number((await d.locator('.sub-head .sub-summary').first().innerText()).match(/^(\d+) of/)?.[1]);
    const usedBefore = await usedLine();
    // The tilt with the largest angle among the used ones.
    const tiles = d.locator('.tilt-strip .tilt-tile.used');
    const angles = await tiles.evaluateAll(t => t.map(x => Number(x.dataset.angle)));
    const angle = angles.reduce((a, b) => Math.abs(b) > Math.abs(a) ? b : a);
    const tile = () => d.locator(`.tilt-strip .tilt-tile[data-angle="${angle}"]`);
    await tile().locator('input[type=checkbox]').uncheck();
    await d.locator('.draft-actions.dirty').waitFor();
    assert.match(await tile().getAttribute('class'), /\bmanual\b.*\bchanged\b|\bchanged\b.*\bmanual\b/);
    // Never darkened: the draft and the deselection show in the frame alone.
    const look = await tile().evaluate(t => [t, t.querySelector('img')].filter(Boolean).map(e => `${getComputedStyle(e).filter}/${getComputedStyle(e).opacity}`));
    assert.ok(look.every(l => l === 'none/1'), `The deselected tile is darkened: ${look}`);
    const frames = await page.evaluate(() => Object.fromEntries(['used', 'manual.changed'].map(c =>
        [c, getComputedStyle(document.querySelector(`.series-detail .tilt-tile.${c} .tile-image`), '::after').boxShadow])));
    assert.ok(frames.used !== 'none' && frames['manual.changed'] !== 'none' && frames.used !== frames['manual.changed'], `The draft tile is framed as a used one: ${JSON.stringify(frames)}`);
    assert.equal(await d.locator('.sub-tab[data-tab="tilts"] .mark-draft').count(), 1, 'The Tilts sub-tab has no draft mark');
    assert.match(await d.locator('.draft-summary').innerText(), new RegExp(`^Deselect [+−]?${Math.abs(angle)}° → ${usedBefore - 1} of \\d+ used · redo from import$`));
    await shot('detail-tilt-draft');
    await button(d.locator('.draft-actions'), 'Apply…').click();
    const confirm = await d.locator('.draft-confirm').innerText();
    assert.match(confirm, /^Redoes 1 series from Import\b.* · current results stay until replaced/);
    console.log(`PASS: the deselected ${angle}° tilt drafts amber; Apply asks "${confirm.split('\n')[0]}"`);
    await button(d.locator('.draft-confirm'), 'Redo from import').click();
    await d.locator('.draft-actions').waitFor({ state: 'detached' });
    await page.waitForFunction(n => /^(\d+) of/.exec(document.querySelector('.series-detail .sub-head .sub-summary')?.textContent.trim() ?? '')?.[1] == n, usedBefore - 1, { timeout: 120000 });
    assert.match(await tile().getAttribute('class'), /\bmanual\b/);
    assert.doesNotMatch(await tile().getAttribute('class'), /\bchanged\b/);
    await subTab('history');
    await page.waitForFunction(n => [...document.querySelectorAll('.series-detail .history-table tbody tr')].filter(r => r.cells[0]?.textContent.trim() === 'Import').length > n, importsBefore, { timeout: 120000 });
    console.log(`PASS: ${name} was imported anew with ${usedBefore - 1} tilts`);

    await subTab('tilts');
    await tile().locator('input[type=checkbox]').check();
    assert.match(await d.locator('.draft-summary').innerText(), new RegExp(`^Use again [+−]?${Math.abs(angle)}° → ${usedBefore} of`));
    await button(d.locator('.draft-actions'), 'Apply…').click();
    await button(d.locator('.draft-confirm'), 'Redo from import').click();
    await page.waitForFunction(n => /^(\d+) of/.exec(document.querySelector('.series-detail .sub-head .sub-summary')?.textContent.trim() ?? '')?.[1] == n, usedBefore, { timeout: 120000 });
    await page.waitForFunction(() => [...document.querySelectorAll('.series-detail .stage-step')].some(s => s.title === 'Reconstruction · done'), null, { timeout: 300000 });
    console.log(`PASS: the ${angle}° tilt is used again and ${name} reconstructed`);
}

// At 400 px every sub-tab fits: nothing scrolls sideways and the sub-tab's body stays on screen.
async function subTabsNarrow(label, mode) {
    for (const id of ['tilts', 'alignment', 'tsctf', 'tomogram', 'picking', 'history']) {
        await subTab(id);
        await page.waitForTimeout(500);
        await fitsNarrow(`${label} ${id}`, ['.sub-tabs', '.sub-tab-body .sub-head']);
        const cut = await page.evaluate(() => [...document.querySelectorAll('.series-detail .sub-tab-body *')].filter(e => {
            const r = e.getBoundingClientRect();
            if (r.width === 0 || r.height === 0 || e.closest('.history-scroll, .table-scroll, .tilt-strip, .sub-tabs')) return false;
            return r.right > window.innerWidth + 0.5 || r.left < -0.5;
        }).map(e => e.className || e.tagName).slice(0, 5));
        assert.deepEqual(cut, [], `${label} ${id}: off screen`);
        // Tall for the shot, so the scrolled detail is captured whole.
        await page.setViewportSize({ width: 400, height: 2400 });
        await page.waitForTimeout(300);
        await page.locator('.series-detail').screenshot({ path: join(artifacts, `detail-400-${id}${mode}.png`) });
        await page.setViewportSize({ width: 400, height: 900 });
    }
    await subTab('tilts');
    console.log(`PASS: ${label}: every sub-tab fits 400 px`);
}

// Stopped, so nothing moves: two viewers each edit a setting and both edits stay; the draft's confirm names exactly the
// series whose results it replaces (those with a TS CTF), the details the series exported anew; Apply then applies it.
async function exactRedo() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Series');
    await page.locator('.status-chips [data-filter="all"]').click();
    await page.waitForTimeout(300);
    const withStep = title => page.locator('.series-table tbody tr').filter({ has: page.locator(`.dot[title="${title}"]`) }).count();
    const replaced = await withStep('TS CTF · done'), exported = await withStep('Particle export · done');
    assert.ok(replaced > 0, 'No series has a TS CTF');

    await tab('Setup');
    await page.locator('.tomo-setup').waitFor();
    await waitText('#changes-clean', /^All settings applied/);
    const other = await context.newPage();
    await other.goto(page.url());
    await other.locator('.workspace-nav').getByRole('button', { name: /^Setup/ }).click();
    await other.locator('.tomo-setup').waitFor();
    await other.locator('#rail-SeriesCtf').click();
    await rail('ParticleExport');
    const boxBefore = Number(await setting('ParticleExport.BoxPx').locator('input').inputValue() || 0);
    const limitInput = other.locator('.setting-row[data-setting="SeriesCtf.HighResolutionAngstrom"] input');
    const limitBefore = Number(await limitInput.inputValue());
    await Promise.all([
        editNumber('ParticleExport.BoxPx', boxBefore === 256 ? 240 : 256),
        limitInput.fill(String(limitBefore + 0.5)).then(() => limitInput.press('Tab'))
    ]);
    await waitText('#changes-count', /^2 unapplied changes$/);
    await other.waitForFunction(() => document.querySelector('#changes-count')?.textContent.trim() === '2 unapplied changes');
    await other.close();
    console.log('PASS: two viewers\' edits of different settings both stay in the draft');

    await page.locator('#setup-apply').click();
    await page.locator('#setup-confirm').waitFor();
    assert.equal((await page.locator('#setup-confirm').innerText()).trim(), `Apply and redo ${replaced} series`);
    assert.match(await barText(), new RegExp(`^Redoes ${replaced} series from TS CTF`));
    const details = page.locator('.changes-bar .details');
    if (exported > 0) assert.equal((await details.locator('#impact-reexported').innerText()).trim(), `${exported} series`);
    else assert.equal(await details.locator('#impact-reexported').count(), 0);
    await shot('setup-exact-confirm');
    console.log(`PASS: the confirm reads "Apply and redo ${replaced} series" for ${replaced} series with a TS CTF; ${exported} exported anew`);
    await page.locator('#setup-confirm').click();
    await waitText('#changes-clean', /^All settings applied · last change just now/);
    assert.equal(await page.locator('.action-error').count(), 0, 'The confirmed Apply failed');
    console.log('PASS: the confirmed draft applied');
}

try {
    const login = await context.request.post(new URL('/process-login', url).href,
        { form: { Username: config.username, Password: config.password } });
    assert.ok(login.ok(), 'Login failed');
    await page.goto(new URL(config.route ?? '/P1/S1/V1/J1', url).href);
    await page.locator('.study-page .session-header').waitFor();
    assert.deepEqual(await page.locator('.workspace-nav .tab').allInnerTexts().then(t => t.map(x => x.replace(/\s*\d[\d,]*$/, '').trim())),
        ['Setup', 'Overview', 'Series', 'Gallery', 'Inspect picking', 'Exports']);
    // Until a tomogram has template-matching scores, Inspect picking is the one disabled tab, and says why.
    if (await page.locator('.workspace-nav .tab.disabled').count()) {
        assert.equal(await page.locator('.workspace-nav .tab.disabled').innerText(), 'Inspect picking');
        await tab('Inspect picking');
        assert.match(await page.locator('.tab-popover').innerText(), /^No template/);
        await tab('Inspect picking');
    }
    for (const lane of ['Live', 'Heavy', 'Denoiser'])
        assert.equal(await page.locator(`.lanes [aria-label="${lane} workers"]`).count(), 1, `${lane} lane control missing`);
    if (await page.locator('.study-page .run-label').innerText().then(t => t.trim()) === 'Not started') await overviewBeforeStart();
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
        await subTab('history');
        const alignments = (await historyRuns()).filter(r => r.stages === 'Alignment').reverse();
        // A redo while it was failing can fail it again: the retry follows the last failure.
        const failedAt = alignments.findLastIndex(r => r.outcome === 'failed');
        assert.ok(failedAt >= 0, 'The failed alignment left the history');
        assert.ok(alignments.slice(failedAt + 1).some(r => r.outcome === 'done' && r.attempt === alignments[failedAt].attempt + 1),
            `The retry is not the next attempt: ${alignments.map(r => `${r.outcome} #${r.attempt}`).join(' → ')}`);
        assert.ok(alignments.every(r => r.detail === ''), 'A retried failure still shows its error');
        await shot('retried-history');
        console.log('PASS: History lists the alignment runs:', alignments.map(r => `${r.outcome} #${r.attempt}`).join(' → '));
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

        await overviewRunning();

        await setupWhileRunning();

        // Wide enough for the table beside the selected series' detail (narrower, the detail replaces the table).
        await page.setViewportSize({ width: 1920, height: 1000 });
        if (failing) {
            await openFailed(failing);
            assert.equal(await retryButtons().count(), 1, 'One Retry for the failed alignment');
            assert.match(await retryButtons().innerText(), /^Retry Alignment/);
            assert.ok([...await detail.locator('.stage-step').evaluateAll(s => s.map(x => x.title))].includes('Alignment · failed'));
            await shot('failed-detail');
            console.log(`PASS: ${failing}'s failed alignment offers one Retry`);
            assert.equal(await detail.locator('.sub-tab.selected').getAttribute('data-tab'), 'alignment', 'A failed alignment opens on Alignment');
            await subTab('history');
            const failedRuns = (await historyRuns()).filter(r => r.stages === 'Alignment' && r.outcome === 'failed');
            assert.ok(failedRuns.length >= 1 && failedRuns[0].detail.length > 0, 'The failed alignment is not in the history with its error');
            await shot('failed-history');
            console.log(`PASS: History lists the failed alignment, attempt ${failedRuns[0].attempt}: "${failedRuns[0].detail}"`);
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

        await seriesSubTabs('TS_01');
        await evidenceRoundTrip();
        await tiltDraft('TS_01');

        // About 400 px: no sideways page scroll; the header, tabs, lanes and the detail or table stay on screen.
        const narrow = async (label, mode) => {
            await page.setViewportSize({ width: 400, height: 900 });
            await page.waitForTimeout(400);
            if (!await detail.isVisible()) await rows.filter({ hasText: 'TS_01' }).click();
            await detail.waitFor();
            await fitsNarrow(`${label} detail`, ['.session-header', '#processing-toggle', '.lanes', '.workspace-nav', '.series-detail', '.stage-steps']);
            await shot(`series-400${mode}`);
            await subTabsNarrow(label, mode);
            await detail.locator('fluent-button[title="Close the series"]').click();
            await page.waitForTimeout(300);
            await fitsNarrow(`${label} table`, ['.stage-selector', '.status-chips', '.match-count']);
            await lanesFit(label);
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

        // With tomograms matched, Inspect picking opens.
        await page.waitForFunction(() => !document.querySelector('.workspace-nav .tab.disabled'), null, { timeout: 120000 });
        console.log('PASS: Inspect picking is enabled once tomograms have scores');

        await page.locator('#processing-toggle').click();
        await waitPaused();
        console.log('PASS: stopped through the normal Relay lifecycle');
        await exactRedo();
        assert.deepEqual(errors, []);
    }
} catch (error) {
    await shot('failure').catch(() => {});
    console.error((await page.locator('body').innerText()).slice(-4000));
    throw error;
} finally {
    await browser.close();
}
