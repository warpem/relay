// Run against `scripts/warp-dev.py --tomo` only; this starts and stops processing, rates, excludes and redoes a series.
// On a session never started, it first checks the Overview's grey map.
// With WARP_TOMO_FAILING=<series>, the launcher runs with `--mock-fail-command TomoEtomoPatchTrack --mock-fail-path <series>`:
// the check finds that series' failed alignment through the header. With WARP_TOMO_RETRY=<series>, the launcher was
// restarted without the failure: the check retries the alignment and sees the series recover. WARP_TOMO_SERIES is the
// launcher's --series (8 by default); start the check right after the launcher, so that series still arrive.
// Stopped, the check restarts Relay through the launcher and finds the session unchanged. With
// WARP_TOMO_RESTART_SNAPSHOT=<file>, it only saves what that comparison reads to the file, or, once the file exists,
// compares the session with it: Relay can then be restarted in between by hand, on another build.
import assert from 'node:assert/strict';
import { readFile, mkdir, readdir, stat, open, writeFile, access } from 'node:fs/promises';
import { createHash } from 'node:crypto';
import { connect } from 'node:net';
import { resolve, join, dirname, basename } from 'node:path';
import { tmpdir } from 'node:os';
const state = process.argv[2] ?? process.env.WARP_DEV_STATE;
if (!state) throw new Error('Usage: node warp-tomo-mock.mjs <local dev state directory>');
const config = JSON.parse(await readFile(join(resolve(state), 'dev-session.json'), 'utf8'));
const url = new URL(config.url);
assert.equal(url.hostname, '127.0.0.1', 'Only the isolated local mock launcher is supported.');
assert.equal(config.tomo, true, 'Refusing to mutate a session the launcher did not make with --tomo.');
const tomograms = Number(process.env.WARP_TOMO_TOMOGRAMS ?? 2), seriesTotal = Number(process.env.WARP_TOMO_SERIES ?? 8);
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
// The job toasts the export cards raise stay until closed; they would cover a narrow screenshot.
const dismissToasts = () => page.evaluate(() => {
    for (const text of [...document.querySelectorAll('body *')].filter(e => e.childElementCount === 0 && /^(Queued|Finished) Job /.test(e.textContent.trim()))) {
        let box = text;
        while (box && !box.querySelector('button, fluent-button')) box = box.parentElement;
        box?.querySelector('button, fluent-button')?.click();
    }
});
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
    console.log(`PASS: Re-estimate asks: ${(await confirm.locator('.impact').innerText()).trim()}`);
    await button(confirm, 'Cancel').click();
    await confirm.waitFor({ state: 'detached' });
    assert.match(await page.locator('#checkpoint-phase').innerText(), /^((tilt axis|defocus handedness): \d+ of \d+ aligned|estimating|settled|defocus handedness re-estimating|known from the settings)$/);

    await rail('Lanes');
    await page.locator('.lanes-table').waitFor();
    assert.match(await page.locator('.setup-now.locked').innerText(), /^Stop processing to change a cluster queue or worker shape/);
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

// Nothing under root is cut off or off screen: no element clips its own text, and none leaves the window.
// Elements under skip scroll or draw on their own, by design.
const cutIn = (root, skip = null) => page.evaluate(([root, skip]) => {
    const bad = [];
    for (const el of document.querySelectorAll(`${root} *`)) {
        if (skip && el.closest(skip)) continue;
        if (el.closest('svg')) continue;
        const s = getComputedStyle(el), r = el.getBoundingClientRect();
        if (s.display === 'none' || s.visibility === 'hidden' || r.width === 0 && r.height === 0) continue;
        const name = `${el.tagName.toLowerCase()}.${[...el.classList].join('.')} "${el.textContent.trim().slice(0, 40)}"`;
        if ((s.overflowX !== 'visible' || s.textOverflow === 'ellipsis') && el.scrollWidth > el.clientWidth + 1) bad.push(`${name} clips ${el.scrollWidth - el.clientWidth} px`);
        if (r.right > window.innerWidth + 0.5 || r.left < -0.5) bad.push(`${name} spans ${Math.round(r.left)}–${Math.round(r.right)} px`);
    }
    return bad;
}, [root, skip]);
const overviewCut = () => cutIn('.overview');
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
    // Motion & CTF counts series; the line under it counts the movies the header does.
    const movies = await page.locator('.map-cell[data-step="tilts"] .movies').innerText();
    const header = await page.locator('#tilt-count').innerText();
    assert.match(movies, /^[\d,]+ of [\d,]+ movies/);
    assert.equal(movies.match(/of ([\d,]+) movies/)[1], header.match(/^([\d,]+) movies/)[1], `"${movies}" counts other movies than the header's "${header}"`);
    console.log(`PASS: Motion & CTF shows "${movies}" beside its series`);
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
    stages: r.cells[0]?.textContent.trim(), attempt: Number(r.cells[2]?.textContent.trim()), outcome: r.cells[6]?.textContent.trim().split(' ')[0], detail: r.querySelector('.detail-col')?.textContent.trim() ?? ''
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
    assert.equal(await d.locator('.spectrum-controls').count(), 0, 'The spectrum still offers the tilt CTF');
    assert.match(after, / · tilt \d+ of \d+ used$/);
    const reading = async term => (await d.locator('dl.readings div', { has: page.locator('dt', { hasText: new RegExp(`^${term}$`) }) }).locator('dd').innerText()).trim();
    assert.match(await reading('Astigmatism'), /^(—|\d+\.\d{3} µm( at -?\d+°)?)$/);
    assert.match(await reading('Dose before'), /^\d+\.\d e⁻\/Å²$/);
    await shot('detail-tsctf');
    console.log(`PASS: the TS CTF slider moved from "${before}" to "${after}" and the series fit's spectrum followed`);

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

    // The tilts as aligned: one thumbnail per kept tilt, one shown, rotated by its axis angle, with the tilt axis drawn
    // on the vertical through the images' centre. The axis per tilt sits beside the mdoc's.
    // The axis is drawn once the viewer has read the thumbnails' size.
    await d.locator('.tilt-stack svg line.tilt-axis').waitFor({ state: 'attached', timeout: 30000 });
    const tiltView = () => page.evaluate(() => {
        const images = [...document.querySelectorAll('.series-detail .tilt-stack svg image')];
        const shown = images.filter(i => i.style.display !== 'none');
        const axis = document.querySelector('.series-detail .tilt-stack svg line.tilt-axis');
        const plot = [...document.querySelectorAll('.series-detail .tilt-plot')].find(p => /^Tilt axis per tilt/.test(p.querySelector('.metric-name')?.textContent));
        return { images: images.length, shown: shown.length, transform: shown[0]?.getAttribute('transform') ?? '', width: Number(images[0]?.getAttribute('width')),
            axis: axis && [axis.getAttribute('x1'), axis.getAttribute('x2')].map(Number), caption: document.querySelector('.series-detail .tilt-caption')?.textContent.trim() ?? '',
            aligned: plot?.querySelectorAll('.pt.used').length ?? 0, mdoc: plot?.querySelectorAll('.pt.ref').length ?? 0,
            readings: [...document.querySelectorAll('.series-detail .tilt-plot .selected-reading')].map(r => r.textContent.trim()) };
    });
    const opened = await tiltView();
    assert.equal(opened.images, residuals, `${opened.images} tilt images for ${residuals} kept tilts`);
    assert.equal(opened.shown, 1);
    assert.deepEqual([opened.aligned, opened.mdoc], [residuals, residuals], 'The axis plot lacks an aligned or mdoc point per kept tilt');
    assert.match(opened.transform, /^rotate\(-?[\d.]+, [\d.]+, [\d.]+\) translate\(/);
    assert.deepEqual(opened.axis, [opened.width / 2, opened.width / 2], 'The tilt axis is not the vertical through the centre');
    assert.match(await reading('Mdoc axis'), /^−?\d+\.\d\d°$/);
    assert.match(opened.caption, new RegExp(`^([+−]\\d+|0)° · tilt \\d+ of ${residuals} kept`));
    // Until a tilt is picked, the plots read the tilt the viewer opens on.
    assert.ok(opened.readings[0]?.startsWith(opened.caption.split(' ')[0]), `The residual plot reads "${opened.readings[0]}" for the shown "${opened.caption}"`);
    // A point picked in a plot moves the viewer to its tilt; the viewer's slider moves the plots' selection.
    const pickPoint = d.locator('.align-plots .tilt-plot').first().locator('.pt').last();
    const pointAngle = (await pickPoint.locator('title').textContent()).split(' ')[0];
    await pickPoint.click();
    await page.waitForFunction(a => document.querySelector('.series-detail .tilt-caption')?.textContent.trim().startsWith(a + ' '), pointAngle, { timeout: 10000 });
    const pickedView = await tiltView();
    assert.notEqual(pickedView.transform, opened.transform, 'The viewer still shows the tilt it opened on');
    // The slider's first tilt, or its last when the picked point is the first.
    const toLast = pickedView.caption.includes('· tilt 1 of ');
    await d.locator('.tilt-stack fluent-slider').focus();
    await page.keyboard.press(toLast ? 'End' : 'Home');
    await page.waitForFunction(c => document.querySelector('.series-detail .tilt-caption')?.textContent.trim() !== c, pickedView.caption, { timeout: 10000 });
    const slidView = await tiltView();
    assert.match(slidView.caption, toLast ? new RegExp(`· tilt ${residuals} of `) : /· tilt 1 of /);
    assert.ok(slidView.readings[0]?.startsWith(slidView.caption.split(' ')[0]), `The residual plot reads "${slidView.readings[0]}" after the slider showed "${slidView.caption}"`);
    console.log(`PASS: Alignment shows ${opened.images} tilts as aligned with the tilt axis; a plot point showed ${pointAngle}, the slider ${slidView.caption.split(' ')[0]}`);

    await subTab('tomogram');
    const viewer = d.locator('.slab-viewer > div[id]');
    await viewer.waitFor({ timeout: 30000 });
    await d.locator('.slab-viewer canvas').first().waitFor({ timeout: 30000 });
    // Raw or denoised, once the denoiser made one.
    await page.waitForFunction(() => {
        const b = [...document.querySelectorAll('.series-detail .slab .segmented fluent-button')].find(x => /^Denoised/.test(x.textContent.trim()));
        return b && !b.hasAttribute('disabled');
    }, null, { timeout: 300000 });
    const shown = async () => (await d.locator('.slab .segmented fluent-button.selected').innerText()).trim();
    const firstId = await viewer.getAttribute('id');
    const first = await shown();
    await button(d.locator('.slab .segmented'), first.startsWith('Raw') ? 'Denoised v\\d+' : 'Raw').click();
    await page.waitForFunction(id => { const v = document.querySelector('.series-detail .slab-viewer > div[id]'); return v && v.id !== id && v.querySelector('canvas'); }, firstId, { timeout: 30000 });
    const second = await shown();
    assert.notEqual(second, first);
    await page.waitForFunction(() => /^Shown at [\d.]+ Å\/px$/.test(document.querySelector('.series-detail .shown-at')?.textContent.trim() ?? ''), null, { timeout: 30000 });
    await shot('detail-tomogram');
    console.log(`PASS: the tomogram viewer switched from ${first} to ${second}`);

    await subTab('picking');
    await page.waitForFunction(() => document.querySelector('.series-detail .score svg, .series-detail .score-empty'), null, { timeout: 30000 });
    const waits = await d.locator('.bounds-wait').count();
    if (waits) assert.equal((await d.locator('.bounds-wait').innerText()).trim(), 'Picks wait for score bounds');
    else await d.locator('.pick-view .slab-viewer canvas').first().waitFor({ timeout: 30000 });
    await shot('detail-picking');
    console.log(`PASS: Picking shows the score histogram${waits ? ' and waits for score bounds' : ' and the picks within the bounds'}`);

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
    // Particle exports were made under the applied score bounds (see pickingRunning).
    assert.ok(exported > 0, 'No series has a particle export');
    assert.equal((await details.locator('#impact-reexported').innerText()).trim(), `${exported} series`);
    await shot('setup-exact-confirm');
    console.log(`PASS: the confirm reads "Apply and redo ${replaced} series" for ${replaced} series with a TS CTF; ${exported} exported anew`);
    await page.locator('#setup-confirm').click();
    await waitText('#changes-clean', /^All settings applied · last change just now/);
    assert.equal(await page.locator('.action-error').count(), 0, 'The confirmed Apply failed');
    console.log('PASS: the confirmed draft applied');
}

// Inspect picking while processing runs. With TS_04 excluded and TS_02 rated 3: the tab counts the picks; a draft
// changes the counts and the picks drawn; Apply writes the bounds, the header's particles are the within total without
// TS_04, whose own picks stay drawn; a tomogram's own minimum redoes its export alone; a template-matching change keeps
// the bounds, with a notice naming it, until they are applied as they are.
const digits = text => Number(String(text).replace(/[^\d]/g, '') || 0);
const textOf = selector => page.locator(selector).first().innerText().then(t => t.trim());
// "41,463 picks → 8,459 particles (applied: 7,701)" → [41463, 8459]; the second is null before any bounds.
const countsOf = async selector => {
    const m = (await textOf(selector)).match(/^([\d,]+) picks?(?: · no score bounds yet| → ([\d,]+))/);
    assert.ok(m, `${selector} reads "${await textOf(selector)}"`);
    return [digits(m[1]), m[2] === undefined ? null : digits(m[2])];
};
const metricCell = (metric, column) => page.locator(`.metrics-grid .cell[data-metric="${metric}"]`).nth(column);
const setLimit = async (metric, column, which, value) => {
    const input = metricCell(metric, column).locator('.histogram-range-inputs input').nth(which);
    await input.fill(String(value));
    await input.press('Tab');
};
// The picks drawn: those within the draft and the bounds in effect, and those only the draft keeps.
const drawn = () => page.locator('.viewer-key > span').allInnerTexts().then(t => t.map(digits));
const viewerDraws = n => page.waitForFunction(n => {
    const spans = [...document.querySelectorAll('.viewer-key > span')];
    return document.querySelector('.viewer canvas') && spans.reduce((a, s) => a + Number(s.textContent.replace(/[^\d]/g, '') || 0), 0) === n;
}, n, { timeout: 60000 });
const headerParticles = () => textOf('#particle-count');
const particleLine = () => textOf('.stat[title^="Picks within"] .stat-rate');
const thumbnail = name => page.locator('.thumbnail').filter({ has: page.locator(`img[alt="${name}"]`) });
// Each tomogram's count in the strip, by series: "2,842 picks" before any bounds, then within the draft; once every
// thumbnail shows its series and count.
const stripCounts = () => page.waitForFunction(() => {
    const ts = [...document.querySelectorAll('.thumbnail')];
    return ts.length > 0 && ts.every(t => t.querySelector('img')?.alt && t.querySelector('.label1')?.textContent.trim());
}, null, { timeout: 30000 }).then(() => page.locator('.thumbnail').evaluateAll(ts => Object.fromEntries(ts.map(t => [t.querySelector('img')?.alt, t.querySelector('.label1')?.textContent.trim() ?? ''])
    .filter(([name]) => name))));
const shown = name => page.waitForFunction(n => document.querySelectorAll('.metrics-grid .col-head b')[1]?.getAttribute('title') === n, name);
const shownTomogram = () => page.locator('.metrics-grid .col-head b').nth(1).getAttribute('title');
const applyBounds = async () => {
    await button(page.locator('.bounds-bar'), 'Apply').click();
    await waitText('.bounds-bar .bar-impact', /^All score bounds applied$/, 30000);
};
// The tomogram pickingRunning gives its own minimum score of 0.8.
let ownSeries;
async function pickingRunning() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Series');
    const detail = page.locator('.series-detail'), rows = page.locator('.series-table tbody tr');
    await page.locator('.status-chips [data-filter="all"]').click();
    if (await detail.isVisible()) await detail.locator('fluent-button[title="Close the series"]').click();
    await rows.filter({ hasText: 'TS_04' }).click();
    await page.waitForFunction(() => document.querySelector('.series-detail .series-title')?.textContent.trim() === 'TS_04');
    await button(detail, 'Exclude series').click();
    await button(detail, 'Include series').waitFor();
    // With a series open, the table is hidden.
    await detail.locator('fluent-button[title="Close the series"]').click();
    await rows.filter({ hasText: 'TS_02' }).click();
    await page.waitForFunction(() => document.querySelector('.series-detail .series-title')?.textContent.trim() === 'TS_02' &&
        document.querySelector('.series-detail .star-rating')?.getAttribute('aria-readonly') !== 'true', null, { timeout: 120000 });
    await detail.locator('.star-rating button[title="3 stars"]').click();
    await page.waitForFunction(() => document.querySelector('.series-detail .star-rating')?.getAttribute('aria-valuenow') === '3');

    await tab('Inspect picking');
    await page.locator('div.picking').waitFor();
    await waitText('.match-line', /1 excluded, not counted/, 300000);
    await waitText('#picking-total', /^[\d,]+ picks? · no score bounds yet$/, 60000);
    assert.equal(await headerParticles(), '—');
    assert.equal(await particleLine(), 'waiting for score bounds');
    assert.equal(await textOf('#bounds-reference'), 'No score bounds applied');
    assert.match(await textOf('#bounds-impact'), /^(Start particle export for [\d,]+ series|Particle export starts as series are matched)/);
    const [picks] = await countsOf('#picking-total');
    const [tomogramPicks] = await countsOf('#picking-tomogram');
    await viewerDraws(tomogramPicks);
    const open = await stripCounts();
    await shot('picking-open');
    console.log(`PASS: Inspect picking counts ${picks} picks with no bounds; ${await shownTomogram()} draws all ${tomogramPicks}`);

    // The draft: counts and picks drawn follow it; nothing is applied.
    await setLimit('Score', 0, 0, 0.5);
    await waitText('#bounds-draft', /^score ≥ 0\.5$/);
    await waitText('#picking-total', /→/);
    const [, within] = await countsOf('#picking-total');
    assert.ok(within > 0 && within < picks, `${within} of ${picks} within the draft`);
    // A tomogram whose picks the draft drops draws only those it keeps.
    await page.waitForFunction(() => [...document.querySelectorAll('.thumbnail .label1')].every(l => !/picks?$/.test(l.textContent.trim())));
    const drafted = await stripCounts();
    const dropping = Object.keys(drafted).find(name => digits(drafted[name]) < digits(open[name]));
    assert.ok(dropping, `the draft drops no tomogram's picks: ${JSON.stringify(open)} → ${JSON.stringify(drafted)}`);
    await thumbnail(dropping).click();
    await shown(dropping);
    const [draftPicks, tomogramWithin] = await countsOf('#picking-tomogram');
    assert.deepEqual([draftPicks, tomogramWithin], [digits(open[dropping]), digits(drafted[dropping])]);
    await viewerDraws(tomogramWithin);
    assert.match(await textOf('#bounds-impact'), /^(Start particle export for [\d,]+ series|Particle export starts as series are matched)/);
    assert.equal(await headerParticles(), '—');
    await shot('picking-draft');
    console.log(`PASS: the draft score ≥ 0.5 keeps ${within} of ${picks} picks; ${dropping} draws ${tomogramWithin} of its ${draftPicks}; "${await textOf('#bounds-impact')}"`);

    // TS_04, excluded, is drawn with its own picks and left out of the totals.
    await thumbnail('TS_04').click();
    await shown('TS_04');
    assert.match(await textOf('#picking-tomogram'), /· excluded, not counted$/);
    const [, excludedWithin] = await countsOf('#picking-tomogram');
    await viewerDraws(excludedWithin);
    assert.equal((await thumbnail('TS_04').locator('.label2').innerText()).trim(), 'excluded');
    console.log(`PASS: excluded TS_04 draws its ${excludedWithin} picks within the draft and is not counted`);

    await applyBounds();
    await waitText('#bounds-reference', /^score ≥ 0\.5$/);
    await page.waitForFunction(() => {
        const m = document.querySelector('#picking-total')?.textContent.match(/→ ([\d,]+) particles/);
        return m && document.querySelector('#particle-count')?.textContent.trim() === m[1];
    }, null, { timeout: 60000 });
    assert.equal(await headerParticles(), within.toLocaleString('en-US'));
    assert.equal(await particleLine(), 'score ≥ 0.5');
    await shot('picking-applied');
    console.log(`PASS: applied; the header's particles read ${await headerParticles()}, the within total without TS_04`);
    // The Overview's score bounds are set and particle export waits for none.
    await tab('Overview');
    await page.locator('.cell-bounds .diamond.set').waitFor({ timeout: 30000 });
    await page.waitForFunction(() => !document.querySelector('.overview .bounds-wait'), null, { timeout: 60000 });
    console.log(`PASS: the Overview's score bounds read "${(await textOf('.cell-bounds .diamond-button')).replace(/\s+/g, ' ')}" with no export waiting for them`);
    await tab('Inspect picking');
    await page.locator('div.picking').waitFor();

    // A tomogram's own minimum: stricter, it draws fewer picks, takes them off the total, and redoes its export alone.
    const applied = await stripCounts();
    const own = Object.keys(applied).find(name => name !== 'TS_04' && digits(applied[name]) > 0);
    ownSeries = own;
    await thumbnail(own).click();
    await shown(own);
    const [, ownBefore] = await countsOf('#picking-tomogram');
    await waitText('.match-line', /^\d+ of \d+ matched/);
    await page.locator('.metrics-grid .lock span svg').first().click();
    await waitText('.metrics-grid .own-mark', /^own ≥ 0\.5$/);
    await setLimit('Score', 1, 0, 0.8);
    await waitText('.metrics-grid .own-mark', /^own ≥ 0\.8$/);
    await waitText('#bounds-draft', /own minimum score for 1 tomogram/);
    await waitText('#picking-tomogram', /\(applied: /);
    const [, ownWithin] = await countsOf('#picking-tomogram');
    assert.ok(ownWithin < ownBefore, `own ≥ 0.8 keeps ${ownWithin} of ${ownBefore}`);
    await viewerDraws(ownWithin);
    assert.equal((await drawn()).length, 1, 'A stricter own bound draws no newly kept picks');
    assert.equal((await countsOf('#picking-total'))[1], within - (ownBefore - ownWithin));
    await waitText('#bounds-impact', /^Redo particle export for 1 series$/, 300000);
    assert.match(await thumbnail(own).locator('.label1').innerText(), new RegExp(`^${ownBefore.toLocaleString('en-US')} → ${ownWithin.toLocaleString('en-US')}$`));
    await shot('picking-own');
    await applyBounds();
    await page.waitForFunction(n => document.querySelector('#particle-count')?.textContent.trim() === n, (within - (ownBefore - ownWithin)).toLocaleString('en-US'), { timeout: 60000 });
    assert.equal((await thumbnail(own).locator('.label2').innerText()).trim(), 'own ≥ 0.8');
    console.log(`PASS: ${own}'s own minimum 0.8 keeps ${ownWithin} of ${ownBefore}; Apply redid 1 export; the header reads ${await headerParticles()}`);

    assert.deepEqual(errors, []);
}

// A template-matching change keeps the bounds: the notice names it, the header has no particles, export waits; once
// matched anew, Apply as they are counts particles again.
async function boundsKept() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Setup');
    await page.locator('.tomo-setup').waitFor();
    await rail('TemplateMatching');
    const diameter = Number(await setting('TemplateMatching.DiameterAngstrom').locator('input').inputValue());
    await editNumber('TemplateMatching.DiameterAngstrom', diameter + 10);
    await waitText('#changes-count', /^1 unapplied change$/);
    await page.locator('#setup-apply').click();
    if (await page.locator('#setup-confirm').waitFor({ timeout: 3000 }).then(() => true, () => false)) await page.locator('#setup-confirm').click();
    await waitText('#changes-clean', /^All settings applied/);
    assert.equal(await headerParticles(), '—');
    assert.equal(await particleLine(), 'waiting for score bounds');
    await tab('Overview');
    await page.locator('.cell-bounds .diamond.waiting').waitFor({ timeout: 30000 });
    // Inspect picking opens again once a tomogram is matched anew.
    await page.waitForFunction(() => !document.querySelector('.workspace-nav .tab.disabled'), null, { timeout: 300000 });
    await tab('Inspect picking');
    await page.locator('div.picking').waitFor();
    await page.locator('.kept-notice').waitFor();
    const notice = (await textOf('#kept-cause')).replace(/\s+/g, ' ');
    assert.match(notice, new RegExp(`^score ≥ 0\\.5 · own minimum score for 1 tomogram · Template matching made anew by Template diameter ${diameter} Å → ${diameter + 10} Å \\(\\d\\d:\\d\\d\\)$`));
    assert.match(await textOf('.bounds-bar'), /Kept, not applied/);
    await shot('picking-kept');
    console.log(`PASS: the matching change keeps the bounds: "${notice}"; the header reads — and waiting for score bounds`);
    // Matched anew, the kept bounds are applied as they are and particles are counted again.
    await page.waitForFunction(() => /^[1-9][\d,]* picks? → [\d,]+ within the kept bounds$/.test(document.querySelector('#picking-total')?.textContent.trim() ?? ''), null, { timeout: 300000 });
    // The bar says what applying them as they are does to particle export, as Apply does it.
    const keptImpact = await textOf('#bounds-impact');
    assert.match(keptImpact, /^(Redo particle export for [\d,]+ series|Start particle export for [\d,]+ series|Particle export stays as it is)/);
    console.log(`PASS: the kept bounds' bar reads "${keptImpact}"`);
    await button(page.locator('.kept-notice'), 'Apply as they are').click();
    await page.locator('.kept-notice').waitFor({ state: 'detached' });
    await waitText('.bounds-bar .bar-impact', /^All score bounds applied$/);
    await page.waitForFunction(() => {
        const m = document.querySelector('#picking-total')?.textContent.match(/→ ([\d,]+) particles/);
        return m && document.querySelector('#particle-count')?.textContent.trim() === m[1];
    }, null, { timeout: 120000 });
    console.log(`PASS: applied as they are; the header's particles read ${await headerParticles()} again`);

    // Particle export catches up with every counted tomogram before processing stops.
    await tab('Exports');
    await page.locator('.exports-workspace').waitFor();
    await page.waitForFunction(() => !document.querySelector('#export-particles-waiting') && Number(document.querySelector('#export-particle-series')?.textContent.replace(/[^\d]/g, '') || 0) > 0,
        null, { timeout: 300000 });
    assert.deepEqual(errors, []);
}

// Inspect picking with processing stopped: another tomogram shows its own counts, histograms and picks; Raw or Denoised
// shows the other volume.
async function pickingStopped() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Inspect picking');
    await page.locator('div.picking').waitFor();
    const histogram = () => metricCell('Score', 1).locator('svg.histogram-svg').innerHTML();
    const volume = () => page.locator('div.picking .viewer').getAttribute('data-volume');
    const counts = await stripCounts(), from = await shownTomogram();
    // Another tomogram with another count, the most particles first.
    const to = Object.keys(counts).filter(name => name !== from && name !== 'TS_04' && counts[name] !== counts[from])
        .sort((a, b) => digits(counts[b]) - digits(counts[a]))[0];
    assert.ok(to, `no tomogram counts other than ${from}: ${JSON.stringify(counts)}`);
    const before = { total: await textOf('#picking-tomogram'), histogram: await histogram(), drawn: await drawn() };
    await thumbnail(to).click();
    await shown(to);
    await page.waitForFunction(old => document.querySelectorAll('.metrics-grid .cell[data-metric="Score"]')[1]?.querySelector('svg.histogram-svg')?.innerHTML !== old, before.histogram, { timeout: 30000 });
    const [, within] = await countsOf('#picking-tomogram');
    assert.equal(within, digits(counts[to]));
    assert.notEqual(await textOf('#picking-tomogram'), before.total);
    await viewerDraws(within);
    assert.notDeepEqual(await drawn(), before.drawn);
    console.log(`PASS: stopped, ${to} replaces ${from}: "${await textOf('#picking-tomogram')}", its histogram and ${within} picks drawn`);

    const tomogramSwitch = page.locator('div.picking .segmented[aria-label="Tomogram"]');
    const first = await volume(), selected = (await tomogramSwitch.locator('fluent-button.selected').innerText()).trim();
    assert.ok(selected.startsWith('Denoised'), `${to} shows "${selected}": it has no denoised tomogram`);
    await button(tomogramSwitch, 'Raw').click();
    await page.waitForFunction(old => { const v = document.querySelector('div.picking .viewer'); return v && v.dataset.volume !== old && v.querySelector('canvas'); }, first, { timeout: 30000 });
    await viewerDraws(within);
    await page.waitForFunction(() => !/Loading volume/.test(document.querySelector('div.picking .viewer')?.innerText ?? ''), null, { timeout: 30000 });
    console.log(`PASS: Raw shows ${await volume()} in place of ${first}, with the same ${within} picks`);
    await shot('picking-stopped');
    assert.deepEqual(errors, []);
}

// What the export jobs wrote, read back from disk. A STAR file reads as { block: { values, columns, rows } }, a row as
// { column: value }; data_ alone is the block ''.
const readStar = async path => {
    const blocks = {};
    let block = null, inLoop = false;
    for (const raw of (await readFile(path, 'utf8')).split('\n')) {
        const line = raw.trim();
        if (!line || line.startsWith('#')) continue;
        if (line.startsWith('data_')) { block = blocks[line.slice(5)] = { values: {}, columns: [], rows: [] }; inLoop = false; continue; }
        if (line === 'loop_') { inLoop = true; continue; }
        if (line.startsWith('_')) {
            const [name, ...rest] = line.slice(1).split(/\s+/);
            if (inLoop && block.rows.length === 0 && (rest.length === 0 || rest[0].startsWith('#'))) block.columns.push(name);
            else { inLoop = false; block.values[name] = rest.join(' '); }
            continue;
        }
        assert.ok(inLoop, `${path}: a row outside a loop: ${line}`);
        const row = line.split(/\s+/);
        assert.equal(row.length, block.columns.length, `${path}: a row of ${row.length} values under ${block.columns.length} columns`);
        block.rows.push(Object.fromEntries(block.columns.map((c, i) => [c, row[i]])));
    }
    return blocks;
};
const modeBytes = { 0: 1, 1: 2, 2: 4, 6: 2, 12: 2 };
// An MRC file's dimensions, once its header and size agree.
const readMrc = async path => {
    const file = await open(path, 'r');
    try {
        const { buffer } = await file.read(Buffer.alloc(1024), 0, 1024, 0);
        const [nx, ny, nz, mode] = [0, 4, 8, 12].map(o => buffer.readInt32LE(o));
        assert.equal(buffer.toString('latin1', 208, 212), 'MAP ', `${path} is not an MRC file`);
        assert.ok(nx > 0 && ny > 0 && nz > 0 && modeBytes[mode], `${path}: ${nx}×${ny}×${nz}, mode ${mode}`);
        assert.equal((await stat(path)).size, 1024 + buffer.readInt32LE(92) + nx * ny * nz * modeBytes[mode], `${path}'s size disagrees with its header`);
        return { nx, ny, nz };
    } finally { await file.close(); }
};
const isPng = async path => (await readFile(path)).subarray(0, 8).equals(Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
const sha256 = async path => createHash('sha256').update(await readFile(path)).digest('hex');
const exists = path => access(path).then(() => true, () => false);
const spaceRoot = join(resolve(state), 'space'), sessionRoot = join(spaceRoot, String(config.jobId ?? 1));
// Relay replaces these files whole; a read that meets a half-written one tries again.
const readJson = async path => {
    for (let attempt = 0; ; attempt++) {
        try { return JSON.parse(await readFile(path, 'utf8')); }
        catch (error) { if (attempt === 20) throw error; await page.waitForTimeout(250); }
    }
};
// Stage keys and fingerprints are 64-bit: they read as strings, so that no two compare equal by rounding.
const sessionState = async () => {
    for (let attempt = 0; ; attempt++) {
        try { return JSON.parse((await readFile(join(sessionRoot, 'warp-tomo.json'), 'utf8')).replace(/([:\[,]\s*)(-?\d{16,})(?=\s*[,\]}])/g, '$1"$2"')); }
        catch (error) { if (attempt === 20) throw error; await page.waitForTimeout(250); }
    }
};
const spaceJobs = async () => (await readJson(join(spaceRoot, 'space.relay'))).Jobs.map(j => ({ type: j.Type, ...j.Job }));
// The export job of a kind newer than job `after`, once Relay saved it finished with its manifest.
const exportJob = async (kind, after) => {
    for (let attempt = 0; attempt < 120; attempt++) {
        const job = (await spaceJobs()).filter(j => j.type.endsWith(`Warp Tomo ${kind}`) && j.Id > after).sort((a, b) => b.Id - a.Id)[0];
        if (job?.Status === 'Finished' && job.Manifest) return { id: job.Id, dir: join(spaceRoot, job.DirectoryName || String(job.Id)), manifest: job.Manifest };
        await page.waitForTimeout(500);
    }
    throw new Error(`No ${kind} export job after job ${after} finished`);
};

// A tilt-series export holds, for the manifest's series and no others, each .tomostar with the series' imported tilts,
// whose movies have their metadata and averages, the series' Warp metadata, and processed_items.json.
async function checkSeriesFiles(e, session) {
    const names = [...e.manifest.Series].sort(), files = await readdir(e.dir);
    assert.deepEqual(files.filter(f => f.endsWith('.tomostar')).sort(), names.map(n => n + '.tomostar'), `job ${e.id}'s tables`);
    assert.deepEqual(files.filter(f => f.endsWith('.xml')).sort(), names.map(n => n + '.xml'), `job ${e.id}'s metadata`);
    const items = JSON.parse(await readFile(join(e.dir, 'processed_items.json'), 'utf8'));
    assert.deepEqual(items.map(i => i.Path).sort(), names.map(n => n + '.tomostar'), `job ${e.id}'s processed_items.json`);
    let tilts = 0;
    for (const name of names) {
        const used = session.Series.find(s => s.Name === name).ImportedTilts.filter(t => !t.Excluded).length;
        const rows = (await readStar(join(e.dir, name + '.tomostar')))[''].rows;
        assert.equal(rows.length, used, `${name}.tomostar lists ${rows.length} of its ${used} tilts`);
        assert.equal(items.find(i => i.Path === name + '.tomostar').Tilts.length, used);
        for (const row of rows) {
            const movie = resolve(e.dir, row.wrpMovieName);
            assert.ok(await exists(movie.replace(/\.mrc$/, '.xml')), `${name}: no metadata for ${row.wrpMovieName}`);
            await readMrc(join(dirname(movie), 'average', basename(movie)));
        }
        const xml = await readFile(join(e.dir, name + '.xml'), 'utf8');
        assert.match(xml, /<TiltSeries [^>]*DataDirectory="/, `${name}.xml`);
        assert.match(xml.trimEnd(), /<\/TiltSeries>$/, `${name}.xml is cut off`);
        tilts += used;
    }
    return { names, tilts };
}
// A tomogram export also links each series' tomogram, sized as its metadata says, and its slab; denoised, the denoised
// tomogram beside it.
async function checkTomogramFiles(e, session, denoised) {
    const { names } = await checkSeriesFiles(e, session);
    const pixel = e.manifest.Settings.Reconstruction.PixelSizeAngstrom, stem = name => `${name}_${pixel.toFixed(2)}Apx`;
    assert.equal(e.manifest.Selection.Denoised, denoised);
    for (const name of names) {
        const volume = (await readFile(join(e.dir, name + '.xml'), 'utf8')).match(/VolumeDimensionsAngstrom="([\d.]+), ([\d.]+), ([\d.]+)"/).slice(1).map(Number);
        const raw = await readMrc(join(e.dir, 'reconstruction', stem(name) + '.mrc'));
        assert.deepEqual([raw.nx, raw.ny, raw.nz], volume.map(v => Math.round(v / pixel)), `${name}'s tomogram against its ${volume.join(' × ')} Å volume`);
        assert.ok(await isPng(join(e.dir, 'reconstruction', stem(name) + '_slab.png')), `${name}'s slab`);
        const denoisedPath = join(e.dir, 'denoised', stem(name) + '.mrc');
        if (denoised) assert.deepEqual(await readMrc(denoisedPath), raw, `${name}'s denoised tomogram`);
        else assert.ok(!await exists(denoisedPath), `a raw export holds ${name}'s denoised tomogram`);
    }
    return names;
}
// A particle export holds every pick within the bounds the tour applied (score ≥ 0.5, ownSeries ≥ 0.8), counted from
// the match tables, of the series not excluded: one particles.star row each, at the pick's position and pose, with its
// stack of visible tilts; and the tomogram set, optimisation set and Beam metadata that go with them.
async function checkParticleFiles(e, session) {
    const m = e.manifest;
    assert.equal(resolve(spaceRoot, m.ParticlesStarPath), join(e.dir, 'particles.star'));
    const star = await readStar(join(e.dir, 'particles.star')), particles = star.particles.rows;
    assert.equal(particles.length, m.ParticleCount, 'particles.star against the manifest');
    const expected = {};
    for (const s of session.Series.filter(s => !s.Excluded && s.MatchTablePath)) {
        const bound = s.Name === ownSeries ? 0.8 : 0.5;
        const within = (await readStar(join(sessionRoot, s.MatchTablePath)))[''].rows.filter(r => Number(r.rlnAutopickFigureOfMerit) >= bound);
        if (within.length) expected[s.Name] = within;
    }
    const names = Object.keys(expected).sort(), bySeries = Object.groupBy(particles, p => p.rlnTomoName.replace(/\.tomostar$/, ''));
    assert.deepEqual(Object.keys(bySeries).sort(), names, 'the series with particles against the match tables');
    assert.deepEqual([...m.Series].sort(), names);
    const box = m.Settings.ParticleExport.BoxPx;
    assert.ok(star.optics.rows.every(r => Number(r.rlnImageSize) === box), `optics groups against box ${box}`);
    const tomogramSet = await readStar(join(e.dir, 'particles_tomograms.star'));
    const global = Object.fromEntries(tomogramSet.global.rows.map(r => [r.rlnTomoName.replace(/\.tomostar$/, ''), r]));
    assert.deepEqual(Object.keys(global).sort(), names, 'particles_tomograms.star');
    for (const name of names) {
        const rows = bySeries[name], picks = expected[name], g = global[name], frames = Number(g.rlnTomoFrameCount);
        assert.equal(rows.length, picks.length, `${name}: ${rows.length} particles of ${picks.length} picks within the bounds`);
        const entry = m.Particles.find(p => p.Series === name);
        assert.deepEqual([entry.Particles, entry.DroppedByMissingTilts], [picks.length, 0], `${name}'s manifest entry`);
        assert.equal(tomogramSet[name + '.tomostar'].rows.length, frames, `${name}'s projections`);
        const size = ['X', 'Y', 'Z'].map(a => Number(g['rlnTomoSize' + a]));
        for (const p of rows) {
            const pick = picks.find(t => ['Rot', 'Tilt', 'Psi'].every(a => Math.abs(Number(t['rlnAngle' + a]) - Number(p['rlnAngle' + a])) < 1e-3));
            assert.ok(pick, `${name}: particle ${p.rlnTomoParticleId}'s pose is no pick's`);
            const at = ['X', 'Y', 'Z'].map((a, i) => [Number(pick['rlnCoordinate' + a]) * size[i], Number(p['rlnCoordinate' + a])]);
            assert.ok(at.every(([want, got]) => Math.abs(want - got) <= 1), `${name}: particle ${p.rlnTomoParticleId} at ${at.map(c => c[1])}, its pick at ${at.map(c => c[0])}`);
            const visible = JSON.parse(p.rlnTomoVisibleFrames);
            assert.equal(visible.length, frames);
            const stack = await readMrc(join(spaceRoot, p.rlnImageName));
            assert.deepEqual([stack.nx, stack.ny, stack.nz], [box, box, visible.filter(v => v === 1).length], `${p.rlnImageName}'s stack`);
        }
    }
    const set = (await readStar(join(e.dir, 'particles_optimisation_set.star')))[''].values;
    assert.equal(resolve(spaceRoot, set.rlnTomoParticlesFile), join(e.dir, 'particles.star'));
    assert.equal(resolve(spaceRoot, set.rlnTomoTomogramsFile), join(e.dir, 'particles_tomograms.star'));
    const beam = JSON.parse(await readFile(join(e.dir, 'particles.beam.json'), 'utf8'));
    assert.equal(beam.star_sha256, await sha256(join(e.dir, 'particles.star')), 'particles.beam.json against particles.star');
    assert.equal(beam.box_size, box);
    assert.deepEqual(Object.keys(beam.series).sort(), names.map(n => n + '.tomostar'));
    for (const s of Object.values(beam.series)) assert.equal(await sha256(join(e.dir, s.xml)), s.xml_sha256, s.xml);
    await readMrc(join(e.dir, 'dummy_tiltseries.mrc'));
    return Object.fromEntries(names.map(n => [n, bySeries[n].length]));
}

// Exports with processing stopped, so the counts hold: each card's job writes what the card counted; the rating filter
// narrows them; TS_04, excluded, is in none. At 400 px, light and dark, Inspect picking and Exports keep everything on screen.
async function exportsStopped() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Exports');
    await page.locator('.export-history, .export-empty').first().waitFor();
    await waitText('.exports-filter', /1 excluded series not exported/);
    const entries = page.locator('.export-entry');
    const exportCard = async (action, kind, expected) => {
        const before = await entries.count(), after = Math.max(...(await spaceJobs()).map(j => j.Id));
        await button(page.locator('.export-option'), action).click();
        await page.waitForFunction(n => document.querySelectorAll('.export-entry').length === n, before + 1);
        // The newest entry, once its job wrote the export.
        await page.waitForFunction(() => document.querySelector('.export-entry')?.querySelector('.export-rows'), null, { timeout: 120000 });
        const rows = (await entries.first().locator('.export-rows').innerText()).trim();
        assert.equal(rows, expected, `${action} wrote ${rows}`);
        return { provenance: (await entries.first().locator('.export-provenance').innerText().catch(() => '')).trim(), job: await exportJob(kind, after) };
    };
    const tilt = digits(await textOf('#export-tilt-series')), tomograms = digits(await textOf('#export-tomograms'));
    const particles = digits(await textOf('#export-particles')), particleSeries = digits(await textOf('#export-particle-series'));
    assert.ok(tilt > 0 && tomograms > 0 && particles > 0, `cards read ${tilt}, ${tomograms}, ${particles}`);
    // The tilt-series job holds every counted series, and not excluded TS_04.
    const session = await sessionState();
    const series = await checkSeriesFiles((await exportCard('Export tilt series', 'tilt series', `${tilt.toLocaleString('en-US')} series`)).job, session);
    assert.equal(series.names.length, tilt);
    assert.ok(!series.names.includes('TS_04'), 'The tilt-series export holds excluded TS_04');
    console.log(`PASS: the Tilt series job wrote ${series.names.join(', ')}: ${series.tilts} tilts in their .tomostar tables, with metadata, averages and processed_items.json`);
    const tomogramExport = async (option, label) => {
        await button(page.locator('.export-option'), option).click();
        await page.locator('.export-option fluent-button.selected', { hasText: option }).waitFor();
        const count = digits(await textOf('#export-tomograms'));
        assert.ok(count > 0, `no tomograms to export ${label}`);
        const { provenance, job } = await exportCard('Export tomograms', 'tomograms', `${count.toLocaleString('en-US')} series`);
        assert.match(provenance, new RegExp(`, ${label}$`));
        const names = await checkTomogramFiles(job, session, label !== 'raw');
        assert.equal(names.length, count);
        console.log(`PASS: the Tomograms job (${label}) linked ${count} tomograms, sized as their metadata says, with their slabs`);
    };
    await tomogramExport('Raw only', 'raw');
    await tomogramExport('Denoised and raw', 'denoised and raw');
    const { provenance, job } = await exportCard('Export particles', 'particles', `${particles.toLocaleString('en-US')} particles`);
    assert.match(provenance, new RegExp(`^${particleSeries} series · template [^·]+ · within score ≥ 0\\.5 (· [\\d,]+ tomograms? with (its|their) own minimum score )?· `));
    const perSeries = await checkParticleFiles(job, session);
    assert.equal(Object.values(perSeries).reduce((a, b) => a + b, 0), particles);
    assert.equal(digits(await headerParticles()), particles, 'The header\'s particles against the export');
    assert.equal(Object.keys(perSeries).length, particleSeries);
    console.log(`PASS: the Particles job wrote ${particles} particles, ${JSON.stringify(perSeries)}, the picks within score ≥ 0.5 (${ownSeries} ≥ 0.8) ` +
        `the match tables hold, at their positions and poses, with their stacks, tomogram set, optimisation set and Beam metadata; "${provenance}"`);
    // Rated 3 or more: TS_02 alone.
    await button(page.locator('.exports-filter'), '≥ 3 ★').click();
    await waitText('#export-tilt-series', /^1$/);
    const rated = await exportCard('Export tilt series', 'tilt series', '1 series');
    assert.match(rated.provenance, /rated ≥ 3$/);
    assert.deepEqual((await checkSeriesFiles(rated.job, session)).names, ['TS_02']);
    assert.equal(digits(await textOf('#export-particle-series')), 1);
    await button(page.locator('.exports-filter'), 'Any').click();
    await waitText('#export-tilt-series', new RegExp(`^${tilt}$`));
    console.log(`PASS: ≥ 3 stars narrows every card to TS_02; its job wrote TS_02 alone (${rated.provenance})`);
    await shot('exports');
    console.log(`PASS: the previous exports list ${await entries.count()} jobs, newest first: ${(await entries.locator('.export-kind').allInnerTexts()).join(', ')}`);

    const collapse = page.locator('fluent-button[title="Collapse right panel"]');
    if (await collapse.count()) await collapse.click();
    for (const mode of ['', '-dark']) {
        if (mode) { await page.locator('#Theme').click(); await page.waitForTimeout(400); }
        await page.setViewportSize({ width: 400, height: 900 });
        await page.waitForTimeout(400);
        for (const [name, root, keep] of [['Inspect picking', 'div.picking', ['.bounds-bar', '.metrics-area', '.viewer-area']], ['Exports', '.exports-workspace', ['.export-options', '.export-history']]]) {
            await tab(name);
            await page.locator(root).waitFor();
            await page.waitForTimeout(500);
            await fitsNarrow(`${name} 400 px${mode}`, keep);
            const cut = await cutIn(root, '.thumbnail-panel, .viewer, .histogram-chart');
            assert.deepEqual(cut, [], `${name} at 400 px${mode} cuts off: ${cut.join('; ')}`);
            // The whole tab, on a window tall enough to show it.
            await dismissToasts();
            await page.setViewportSize({ width: 400, height: 2400 });
            await page.waitForTimeout(400);
            await page.locator(root).screenshot({ path: join(artifacts, `${name === 'Exports' ? 'exports' : 'picking'}-400${mode}.png`) });
            await page.setViewportSize({ width: 400, height: 900 });
        }
        await page.setViewportSize({ width: 1440, height: 900 });
        await tab('Inspect picking');
        await page.locator('div.picking').waitFor();
        await page.waitForTimeout(500);
        await shot(`picking-wide${mode}`);
        if (mode) { await page.locator('#Theme').click(); await page.waitForTimeout(400); }
        console.log(`PASS: Inspect picking and Exports fit 400 px ${mode ? 'dark' : 'light'}, nothing cut off`);
    }
}

// Relay restarted on the same state, as an upgrade does, finds the session as it left it. Compared before and after:
// the header but the last tilt's age, every series' row with its steps, rating and exclusion, the filter chips,
// Inspect picking's bounds and counts, the exports listed and the run state; on disk, each series' completed stage keys,
// runs, rating, exclusion and exported particles, the denoiser model, the score bounds, and the lanes' queued tasks.
const ageFree = text => text.replace(/\d+ (min|s) ago/g, '… ago').replace(/[\d,]+ \/ h/g, '… / h').replace(/\s+/g, ' ').trim();
const queuedTasks = async () => {
    const counts = {};
    for (const lane of await readdir(join(sessionRoot, 'tasks'))) {
        const root = join(sessionRoot, 'tasks', lane);
        let running = 0;
        // A worker's folder under running/ holds its tasks' .json files beside its heartbeats.
        for (const worker of await readdir(join(root, 'running'))) running += (await readdir(join(root, 'running', worker))).filter(f => f.endsWith('.json')).length;
        counts[lane] = { pending: (await readdir(join(root, 'pending'))).length, running, failed: (await readdir(join(root, 'failed'))).length };
    }
    return counts;
};
async function sessionSnapshot() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Series');
    const detail = page.locator('.series-detail');
    if (await detail.isVisible()) await detail.locator('fluent-button[title="Close the series"]').click();
    await page.locator('.status-chips [data-filter="all"]').click();
    await page.waitForFunction(() => document.querySelectorAll('.series-table tbody tr .dot').length > 0);
    const header = await page.locator('.session-header .stat').evaluateAll(stats =>
        stats.filter(s => s.querySelector('dt')?.textContent.trim() !== 'Last tilt').map(s => s.innerText));
    const series = await page.locator('.series-table tbody tr').evaluateAll(rows => rows.map(r => ({
        cells: [...r.querySelectorAll('td')].map(td => td.innerText),
        steps: [...r.querySelectorAll('.dot')].map(d => d.title),
        rating: r.querySelector('.star-rating')?.getAttribute('aria-valuenow') ?? null,
        excluded: r.classList.contains('excluded-row') })));
    const chips = await page.locator('.status-chips [data-filter]').allInnerTexts();
    // Inspect picking is disabled while no tomogram has current scores.
    let picking = null;
    if (await page.locator('.workspace-nav .tab.disabled').count() === 0) {
        await tab('Inspect picking');
        await page.locator('div.picking').waitFor();
        await stripCounts();
        // Under bounds, a tomogram's label counts its picks until their values are read, then those within.
        if (!/^No score bounds/.test(await textOf('#bounds-reference')))
            await page.waitForFunction(() => [...document.querySelectorAll('.thumbnail .label1')].every(l => !/picks?$/.test(l.textContent.trim())), null, { timeout: 30000 }).catch(() => {});
        picking = { reference: await textOf('#bounds-reference'), total: await textOf('#picking-total'),
            strip: await page.locator('.thumbnail').evaluateAll(ts => ts.map(t => [t.querySelector('img')?.alt ?? null, t.querySelector('.label1')?.textContent.trim() ?? null, t.querySelector('.label2')?.textContent.trim() ?? null])) };
    }
    await tab('Exports');
    await page.locator('.export-history, .export-empty').first().waitFor();
    const exports = await page.locator('.export-entry').allInnerTexts();
    const saved = await sessionState();
    return {
        run: await textOf('.run-label'), header: header.map(ageFree), chips: chips.map(ageFree), picking, exports: exports.map(ageFree),
        series: series.map(s => ({ ...s, cells: s.cells.map(ageFree) })),
        saved: {
            denoiser: [saved.Model, saved.ModelKey, saved.ModelPath], picking: [saved.Picking.Applied, saved.Picking.Kept, saved.Picking.Draft],
            series: saved.Series.map(s => ({ name: s.Name, completed: s.Completed, runs: s.Runs.length, rating: s.Rating, excluded: s.Excluded, particles: s.ExportedParticles }))
        },
        tasks: await queuedTasks()
    };
}
const launcher = operation => new Promise((answer, reject) => {
    const socket = connect(config.socketPath);
    let reply = '';
    socket.setEncoding('utf8');
    socket.on('connect', () => socket.write(JSON.stringify({ operation }) + '\n'));
    socket.on('data', data => { reply += data; });
    socket.on('end', () => { try { const r = JSON.parse(reply); if ('error' in r) reject(new Error(r.error)); else answer(r.result); } catch (error) { reject(error); } });
    socket.on('error', reject);
});
const unchanged = (after, before) => {
    try { assert.deepEqual(after, before); }
    catch (error) { throw new Error(`Relay restarted on the same state changed the session:\n${error.message}`); }
};
// Stopped and current, the session goes through the launcher's restart; it settles for a while, so that anything queued
// anew would show.
async function restartCheck() {
    const before = await sessionSnapshot();
    assert.equal(before.run, 'Paused');
    const unsettled = before.series.flatMap(s => s.steps.filter(t => /· (outdated|queued|running)$/.test(t)));
    assert.deepEqual(unsettled, [], 'The session is not settled before the restart');
    assert.ok(Object.values(before.tasks).every(t => t.pending === 0 && t.running === 0), `Tasks queued before the restart: ${JSON.stringify(before.tasks)}`);
    await page.goto('about:blank');
    console.log(`PASS: the launcher answers: ${await launcher('restart')}`);
    await openSession();
    await page.waitForTimeout(10000);
    const after = await sessionSnapshot();
    unchanged(after, before);
    assert.deepEqual(errors, []);
    console.log(`PASS: after Relay's restart, the session reads as before: ${before.header.join(' | ')}; ${before.exports.length} exports listed; ` +
        `${before.saved.series.filter(s => s.excluded).length} excluded, ${before.saved.series.filter(s => s.rating).length} rated; "${before.picking?.reference}"; no task queued`);
}

// The Gallery. A card is located by its series; its image's title says what it shows and reads its TS CTF and particles.
const galleryCard = name => page.locator(`.gallery-card[data-series="${name}"]`);
const galleryNames = () => page.locator('.gallery-card').evaluateAll(cs => cs.map(c => c.dataset.series));
const following = () => page.locator('.gallery-toolbar .follow fluent-switch').evaluate(s => s.checked === true);
const unratedChip = () => page.evaluate(() => Number(document.querySelector('.status-chips [data-filter="unrated"] b')?.textContent.replace(/,/g, '') ?? 0));
// The launcher's tilt angles in acquisition order: 0, then ±10° steps alternating from the positive side.
const mdocAngles = n => Array.from({ length: n }, (_, k) => k === 0 ? 0 : Math.ceil(k / 2) * 10 * (k % 2 ? 1 : -1));
// The angles the tomogram uses, which the glyph draws: the launcher's settings invert them, with no zeroing offset.
const tomogramAngles = n => mdocAngles(n).map(a => 0 - a).sort((a, b) => a - b);
// The card's position against the scroller that holds the Gallery: fully in view or not.
const cardInView = name => page.evaluate(n => {
    const card = document.querySelector(`.gallery-card[data-series="${n}"]`);
    if (!card) return false;
    let scroller = card.parentElement;
    while (scroller && scroller !== document.body && !/(auto|scroll)/.test(getComputedStyle(scroller).overflowY)) scroller = scroller.parentElement;
    const box = card.getBoundingClientRect(), view = scroller.getBoundingClientRect();
    return box.top >= view.top - 1 && box.bottom <= Math.min(view.bottom, window.innerHeight) + 1;
}, name);
// A wheel turn over the visible part of the grid.
const wheelGrid = async dy => {
    const box = await page.locator('.gallery-grid').boundingBox(), height = page.viewportSize().height;
    await page.mouse.move(box.x + box.width / 2, (Math.max(box.y, 0) + Math.min(box.y + box.height, height)) / 2);
    await page.mouse.wheel(0, dy);
};
// The grid is its own scroller.
const galleryScrollTop = () => page.locator('.gallery-grid').evaluate(grid => grid.scrollTop);
// Following, the grid is at its end (scrolled there when it overflows, or with `scrolled` always) and the session header
// is still at the top of the page.
const followedToEnd = scrolled => page.waitForFunction(scrolled => {
    const grid = document.querySelector('.gallery-grid'), header = document.querySelector('.session-header');
    const overflows = grid && grid.scrollHeight > grid.clientHeight + 8;
    return grid && header && (overflows || !scrolled) && grid.scrollHeight - grid.scrollTop - grid.clientHeight <= 2 && header.getBoundingClientRect().top >= 0;
}, scrolled, { timeout: 10000 });
const setCardSize = async name => {
    const slider = page.locator('.gallery-toolbar .size fluent-slider');
    await slider.focus();
    await page.keyboard.press('Home');
    for (let i = 0; i < ['XS', 'S', 'M', 'L', 'XL'].indexOf(name); i++) await page.keyboard.press('ArrowRight');
    await waitText('.gallery-toolbar .size-name', new RegExp(`^${name}$`));
};
const sortLabels = { acquisition: 'Acquisition', newest: 'Newest first', rating: 'Rating', particles: 'Particles', ctf: 'TS CTF resolution' };
const sortCombobox = () => page.locator('.gallery-toolbar .sort [role=combobox]');
const sortGallery = async id => {
    await sortCombobox().click();
    await page.locator(`fluent-option[value="${id}"]`).click();
    await page.waitForFunction(l => document.querySelector('.gallery-toolbar .sort [role=combobox]')?.textContent.trim() === l, sortLabels[id]);
    await page.waitForTimeout(300);
};

// From the start of processing, with Follow newest on as it starts: each series has a card from its discovery, before
// its import, its glyph a line at each of the mdoc's tilt angles under the tilt count; then the raw slab, then the
// denoised one. Each new card is scrolled into view; a scroll away turns following off, and a card arriving then leaves
// the view where it is; turning it on again shows the newest.
async function galleryArrivals(total) {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Gallery');
    await page.locator('.gallery-card').first().waitFor({ timeout: 120000 });
    await page.evaluate(() => {
        window.__cards = {};
        const record = () => {
            for (const card of document.querySelectorAll('.gallery-card[data-series]')) {
                const image = card.querySelector('.card-image img'), lines = [...card.querySelectorAll('.glyph line')];
                const state = image ? image.className : `glyph ${lines.length} ${card.querySelector('.tilt-line')?.textContent.trim().replace(/\s+/g, ' ')}`;
                const seen = window.__cards[card.dataset.series] ??= { states: [], angles: null };
                if (seen.states.at(-1) !== state) seen.states.push(state);
                if (!image && !seen.angles && lines.length) {
                    seen.angles = lines.map(l => Number(l.dataset.angle)).sort((a, b) => a - b);
                    const latest = card.querySelector('.glyph line.latest');
                    seen.latest = latest ? Number(latest.dataset.angle) : null;
                }
            }
        };
        record();
        new MutationObserver(record).observe(document.querySelector('.workspace'), { subtree: true, childList: true, attributes: true, characterData: true });
    });
    await shot('gallery-glyphs');
    assert.ok(await following(), 'Follow newest is off at the start');
    await setCardSize('XL');

    // Series arrive in the Series tab's count; the card the Gallery follows is marked newest.
    const seriesCount = () => page.evaluate(() => Number(document.querySelector('.workspace-nav .tab-count')?.textContent.replace(/[^\d]/g, '') ?? 0));
    let count = await seriesCount();
    const arrival = async () => {
        await page.waitForFunction(n => Number(document.querySelector('.workspace-nav .tab-count')?.textContent.replace(/[^\d]/g, '') ?? 0) > n, count, { timeout: 120000 });
        count = await seriesCount();
    };
    const newestInView = () => page.waitForFunction(() => {
        const c = document.querySelector('.gallery-card.newest');
        return c && c.getBoundingClientRect().bottom <= window.innerHeight + 1 ? c.dataset.series : null;
    }, null, { timeout: 10000 }).then(h => h.jsonValue());
    assert.ok(count < total, `All ${total} series were found before the Gallery opened; no arrival is left to follow`);
    await arrival();
    const followed = await newestInView();
    assert.ok(await cardInView(followed), `Following, the new ${followed} is out of view`);
    await followedToEnd();
    assert.equal(followed, (await galleryNames()).at(-1), 'The newest card is not the last in acquisition order');
    await shot('gallery-follow');
    console.log(`PASS: following, the new card ${followed} (${count} of ${total}) is scrolled into view`);

    await wheelGrid(-900);
    await page.waitForFunction(() => document.querySelector('.gallery-toolbar .follow fluent-switch')?.checked === false, null, { timeout: 5000 });
    assert.equal(await page.locator('.gallery-card.newest').count(), 0, 'Not following, a card is still marked newest');
    const top = await galleryScrollTop();
    if (count < total) {
        await arrival();
        await page.waitForTimeout(1500);
        assert.ok(Math.abs(await galleryScrollTop() - top) <= 1, `Not following, series ${count}'s arrival moved the view`);
        console.log(`PASS: scrolled away, following is off and series ${count}'s arrival leaves the view where it was`);
    } else console.log('PASS: scrolled away, following is off');
    await page.locator('.gallery-toolbar .follow fluent-switch').click();
    const newest = await newestInView();
    assert.ok(await cardInView(newest), `Following again, ${newest} is out of view`);
    console.log(`PASS: following again shows the newest card, ${newest}`);
    await setCardSize('M');

    // A card goes from the glyph to the raw slab to the denoised one.
    const slabbed = await page.waitForFunction(() => Object.entries(window.__cards).find(([, c]) => {
        const raw = c.states.indexOf('raw');
        return c.states[0].startsWith('glyph') && raw > 0 && c.states.indexOf('denoised') > raw;
    })?.[0], null, { timeout: 300000, polling: 500 }).then(h => h.jsonValue());
    const cards = await page.evaluate(() => window.__cards);
    for (const [name, c] of Object.entries(cards)) {
        const first = c.states[0].match(/^glyph (\d+) (\d+) tilts( · \d+ missing)?$/);
        assert.ok(first, `${name} first showed "${c.states[0]}", not its glyph before import`);
        assert.equal(Number(first[1]), Number(first[2]), `${name}'s glyph has ${first[1]} lines for ${first[2]} tilts`);
        assert.deepEqual(c.angles, tomogramAngles(Number(first[2])), `${name}'s glyph angles are not its mdoc's, inverted`);
        // While acquiring, the newest tilt is marked: the last acquired, inverted.
        if (c.latest != null) assert.equal(c.latest, 0 - mdocAngles(Number(first[2])).at(-1), `${name}'s newest tilt is drawn at ${c.latest}°`);
    }
    assert.ok(Object.values(cards).some(c => c.angles.length !== cards[slabbed].angles.length), 'No series with fewer tilts to tell the glyphs apart');
    await shot('gallery-slabs');
    console.log(`PASS: ${Object.keys(cards).length} cards started as glyphs before import (${Object.entries(cards).map(([n, c]) => `${n} ${c.angles[0]}…${c.angles.at(-1)}°`).join(', ')}); ${slabbed}: ${cards[slabbed].states.join(' → ')}`);
}

// Sorted, the cards follow their readings: rating and particles highest first, TS CTF best first, a series without the
// reading last, ties in acquisition order; newest first reverses acquisition. A sort other than those two turns
// following off, and turning it on goes back to acquisition order.
async function gallerySorts(label) {
    await tab('Gallery');
    await page.locator('.gallery-card').first().waitFor();
    const readings = () => page.locator('.gallery-card').evaluateAll(cs => cs.map(c => {
        const title = c.querySelector('.card-image').title;
        return {
            name: c.dataset.series, number: Number(c.querySelector('.card-title b').textContent.replace('#', '')),
            rating: Number(c.querySelector('.star-rating')?.getAttribute('aria-valuenow') ?? 0) || null,
            ctf: Number(title.match(/TS CTF ([\d.]+) Å/)?.[1] ?? NaN) || null,
            particles: title.match(/([\d,]+) particles/) ? Number(title.match(/([\d,]+) particles/)[1].replace(/,/g, '')) : null,
        };
    }));
    const expected = (cards, key, lowest) => [...cards].sort((a, b) => {
        if (key == null) return a.number - b.number;
        if ((a[key] == null) !== (b[key] == null)) return a[key] == null ? 1 : -1;
        return (a[key] == null || a[key] === b[key] ? 0 : lowest ? a[key] - b[key] : b[key] - a[key]) || a.number - b.number;
    }).map(c => c.name);
    const orders = { acquisition: [null], rating: ['rating'], particles: ['particles'], ctf: ['ctf', true] };
    const summary = [];
    for (const id of ['acquisition', 'newest', 'rating', 'particles', 'ctf']) {
        await sortGallery(id);
        const cards = await readings();
        const want = id === 'newest' ? expected(cards, null).reverse() : expected(cards, ...orders[id]);
        const key = { rating: 'rating', particles: 'particles', ctf: 'ctf' }[id];
        // The card shows TS CTF to 0.1 Å: series equal there may differ in the reading, so only its order is checked.
        if (id === 'ctf') {
            const values = cards.map(c => c.ctf), known = values.filter(v => v != null);
            assert.ok(known.every((v, i) => i === 0 || known[i - 1] <= v) && values.slice(known.length).every(v => v == null), `${label}: sorted by ctf: ${values}`);
        } else assert.deepEqual(cards.map(c => c.name), want, `${label}: sorted by ${id}`);
        summary.push(`${id}: ${cards.map(c => c.name + (key ? `(${c[key] ?? '—'})` : '')).join(' ')}`);
        if (id === 'rating') assert.equal(await following(), false, 'Sorting by rating left Follow newest on');
    }
    await page.locator('.gallery-toolbar .follow fluent-switch').click();
    await page.waitForFunction(() => document.querySelector('.gallery-toolbar .follow fluent-switch')?.checked === true &&
        document.querySelector('.gallery-toolbar .sort [role=combobox]')?.textContent.trim() === 'Acquisition', null, { timeout: 5000 });
    assert.deepEqual(await galleryNames(), expected(await readings(), null));
    console.log(`PASS: ${label} sorts\n    ${summary.join('\n    ')}`);
}

// While running: keys on a focused image rate it, in the card, the Series tab and its Unrated count; the image opens
// the series. At 400 px, light and dark, nothing in the Gallery is cut off.
async function galleryRating() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Gallery');
    await page.locator('.gallery-card').first().waitFor();
    const rateable = await page.locator('.gallery-card').evaluateAll(cs => cs.filter(c => {
        const stars = c.querySelector('.star-rating');
        return stars.getAttribute('aria-readonly') !== 'true' && stars.getAttribute('aria-valuenow') === '0';
    }).map(c => c.dataset.series));
    assert.ok(rateable.length >= 2, `Only ${rateable.length} unrated series have a tomogram`);
    const [a, b] = rateable.slice(-2);
    const unrated = await unratedChip();
    const rate = async (name, key) => {
        await galleryCard(name).locator('.card-image').focus();
        await page.keyboard.press(key);
        await page.waitForFunction(([n, v]) => document.querySelector(`.gallery-card[data-series="${n}"] .star-rating`)?.getAttribute('aria-valuenow') === v, [name, key]);
    };
    await rate(a, '5');
    await rate(b, '3');
    await page.waitForFunction(n => Number(document.querySelector('.status-chips [data-filter="unrated"] b')?.textContent ?? 0) === n, unrated - 2);
    await shot('gallery-rated');
    await gallerySorts('running, rated');
    await tab('Series');
    await page.locator('.series-table').waitFor();
    const rowRating = name => page.locator('.series-table tbody tr').filter({ hasText: name }).locator('.star-rating').getAttribute('aria-valuenow');
    await page.waitForFunction(() => document.querySelectorAll('.series-table tbody tr .star-rating').length > 0);
    assert.deepEqual([await rowRating(a), await rowRating(b)], ['5', '3']);
    assert.equal(await unratedChip(), unrated - 2);
    console.log(`PASS: keys 5 and 3 on the focused images rate ${a} and ${b}, in the Series tab too; Unrated ${unrated} → ${unrated - 2}`);
    await tab('Gallery');
    await rate(a, '0');
    await rate(b, '0');
    await page.waitForFunction(n => Number(document.querySelector('.status-chips [data-filter="unrated"] b')?.textContent ?? 0) === n, unrated);
    console.log(`PASS: key 0 clears both; Unrated ${unrated} again`);

    await galleryCard(b).locator('.card-image').click();
    await page.waitForFunction(n => document.querySelector('.series-detail .series-title')?.textContent.trim() === n, b);
    assert.match(await page.locator('.workspace-nav .tab.selected').innerText(), /^Series/);
    console.log(`PASS: ${b}'s image opens it in the Series tab`);
    await page.locator('.series-detail fluent-button[title="Close the series"]').click();

    const rightPanel = title => page.locator(`fluent-button[title="${title} right panel"]`);
    if (await rightPanel('Collapse').count()) await rightPanel('Collapse').click();
    for (const mode of ['', 'dark']) {
        if (mode) { await page.locator('#Theme').click(); await page.waitForTimeout(400); }
        await page.setViewportSize({ width: 1440, height: 900 });
        await tab('Gallery');
        await page.locator('.gallery-card').first().waitFor();
        await shot(`gallery-wide${mode ? '-' + mode : ''}`);
        await page.setViewportSize({ width: 400, height: 900 });
        await page.waitForTimeout(500);
        await fitsNarrow(`gallery ${mode}`, ['.gallery-toolbar .sort', '.gallery-toolbar .status-chips', '.gallery-toolbar .follow', '.gallery-card']);
        const cut = await cutIn('.gallery-tab');
        assert.deepEqual(cut, [], `gallery 400 px ${mode}: ${cut.join('; ')}`);
        const bannersCut = await cutIn('.session-banner');
        assert.deepEqual(bannersCut, [], `banners 400 px ${mode}: ${bannersCut.join('; ')}`);
        // Paused, a failed series leaves Follow newest off: turned on, it shows the newest end.
        if (!await following()) {
            await page.locator('.gallery-toolbar .follow fluent-switch').click();
            await page.waitForFunction(() => document.querySelector('.gallery-toolbar .follow fluent-switch')?.checked === true);
        }
        await followedToEnd(true);
        // The header is taller than the window: the page scrolls down to the Gallery, which leaves following on.
        await page.locator('.gallery-toolbar').evaluate(t => t.scrollIntoView({ block: 'start' }));
        await page.waitForTimeout(300);
        assert.ok(await following(), 'Scrolling the page to the Gallery turned following off');
        assert.ok(await page.locator('.gallery-grid').evaluate(g => g.scrollHeight > g.clientHeight + 8 && g.scrollHeight - g.scrollTop - g.clientHeight <= 2
            && g.getBoundingClientRect().bottom <= window.innerHeight + 1), 'At 400 px the grid is not scrolled to its end within the window');
        await page.screenshot({ path: join(artifacts, `gallery-400-end${mode ? '-' + mode : ''}.png`) });
        // Following keeps the newest end in view: the toolbar's end is shown by scrolling up, which stops following.
        await wheelGrid(-6000);
        await page.waitForFunction(() => document.querySelector('.gallery-toolbar .follow fluent-switch')?.checked === false, null, { timeout: 5000 });
        await page.waitForTimeout(300);
        await shot(`gallery-400${mode ? '-' + mode : ''}`);
        await page.locator('.gallery-toolbar .follow fluent-switch').click();
        await page.waitForFunction(() => document.querySelector('.gallery-toolbar .follow fluent-switch')?.checked === true);
        await page.locator('.session-header').evaluate(h => h.scrollIntoView({ block: 'start' }));
        console.log(`PASS: the Gallery fits 400 px ${mode || 'light'}, nothing cut off; following, its grid is at the end with the page scrolled to it`);
    }
    await page.locator('#Theme').click();
    await page.setViewportSize({ width: 1440, height: 900 });
    assert.equal(await page.locator('.action-error').count(), 0, 'A Gallery command failed');
}

// Stopped, so the totals hold: unticking a card excludes its series: a red frame, the "excluded" label and its struck
// name; the header's particles drop by its own and the Series tab counts it excluded. Ticked again, all is restored.
async function galleryExclude() {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Gallery');
    await page.locator('.gallery-card').first().waitFor();
    const candidates = await page.locator('.gallery-card:not(.excluded)').evaluateAll(cs => cs.map(c => ({
        name: c.dataset.series, particles: Number(c.querySelector('.card-image').title.match(/([\d,]+) particles/)?.[1].replace(/,/g, '') ?? 0)
    })).filter(c => c.particles > 0));
    assert.ok(candidates.length > 0, 'No included series with particles');
    const { name, particles } = candidates[0];
    const total = () => page.evaluate(() => Number(document.querySelector('#particle-count')?.textContent.replace(/[^\d]/g, '') || 0));
    const before = await total();
    const excludedCount = () => page.evaluate(() => Number(document.querySelector('.status-chips [data-filter="excluded"] b')?.textContent ?? 0));
    const excludedBefore = await excludedCount();
    await galleryCard(name).locator('.include').click();
    await page.waitForFunction(n => document.querySelector(`.gallery-card[data-series="${n}"]`)?.classList.contains('excluded'), name);
    await page.waitForFunction(n => Number(document.querySelector('#particle-count')?.textContent.replace(/[^\d]/g, '') || 0) === n, before - particles, { timeout: 15000 });
    const card = galleryCard(name);
    assert.equal((await card.locator('.badge.excluded').innerText()).trim(), 'excluded');
    assert.equal(await card.locator('.include').isChecked(), false);
    assert.equal(await card.locator('.card-title .name').evaluate(e => getComputedStyle(e).textDecorationLine), 'line-through');
    const frame = await card.locator('.card-image').evaluate(e => getComputedStyle(e).boxShadow.match(/rgba?\((\d+), (\d+), (\d+)/).slice(1).map(Number));
    assert.ok(frame[0] > 150 && frame[1] < 110 && frame[2] < 110, `The excluded frame is rgb(${frame})`);
    const included = await page.locator('.gallery-card:not(.excluded) .card-image').first().evaluate(e => getComputedStyle(e).boxShadow.match(/rgba?\((\d+), (\d+), (\d+)/).slice(1).map(Number));
    assert.ok(included[2] > included[0], `The included border is rgb(${included})`);
    assert.equal(await card.locator('.card-image img').evaluate(e => getComputedStyle(e).opacity), '1');
    assert.equal(await excludedCount(), excludedBefore + 1);
    await card.screenshot({ path: join(artifacts, 'gallery-excluded-card.png') });
    await shot('gallery-excluded');
    console.log(`PASS: unticking ${name} excludes it: red frame rgb(${frame}), label, struck name; the header's particles ${before} → ${before - particles}`);
    await card.locator('.include').click();
    await page.waitForFunction(n => !document.querySelector(`.gallery-card[data-series="${n}"]`)?.classList.contains('excluded'), name);
    await page.waitForFunction(n => Number(document.querySelector('#particle-count')?.textContent.replace(/[^\d]/g, '') || 0) === n, before, { timeout: 15000 });
    assert.equal(await excludedCount(), excludedBefore);
    console.log(`PASS: ticked again, ${name} is included and the header's particles read ${before}`);
}

// The banners under the tabs, recorded as they change from the first page: each set is in severity order (danger,
// warning, info), then pipeline order with the session as a whole first.
const recordBanners = () => page.evaluate(() => {
    window.__banners = [];
    const record = () => {
        const now = [...document.querySelectorAll('.session-banner')].map(b =>
            `${[...b.classList].find(c => c.endsWith('-banner') && c !== 'session-banner')}:${['danger', 'warning', 'info'].find(t => b.classList.contains(t))}:${b.dataset.step ?? ''}`).join(' ');
        if (window.__banners.at(-1) !== now) window.__banners.push(now);
    };
    record();
    new MutationObserver(record).observe(document.body, { subtree: true, childList: true, attributes: true, attributeFilter: ['class'] });
});
// As processing starts, the checkpoint collects: an info banner with its progress, whose action opens Setup › Checkpoint.
async function checkpointBanner() {
    const banner = page.locator('.session-banner.checkpoint-banner');
    await banner.waitFor({ timeout: 30000 });
    assert.match(await banner.locator('.banner-title').innerText(), /^(Collecting series for|Held at) the tilt axis & defocus handedness checkpoint$/);
    assert.match(await banner.locator('.banner-figure').innerText(), /^\d+ of \d+ aligned$/);
    assert.equal(await banner.getAttribute('data-step'), 'align');
    console.log(`PASS: the checkpoint banner reads: ${(await banner.innerText()).replace(/\s+/g, ' ')}`);
    await button(banner, 'Review checkpoint').click();
    await page.locator('#rail-Checkpoint.selected').waitFor();
    assert.match(await page.locator('.workspace-nav .tab.selected').innerText(), /^Setup/);
    console.log('PASS: Review checkpoint opens Setup › Checkpoint');
}
const pipeline = ['tilts', 'import', 'align', 'miss', 'ctf', 'reconstruct', 'denoise', 'match', 'export'];
async function bannersInOrder() {
    const seen = (await page.evaluate(() => window.__banners)).filter(Boolean);
    for (const set of seen) {
        const keys = set.split(' ').map(b => { const [, tone, step] = b.split(':'); return [['danger', 'warning', 'info'].indexOf(tone), step ? pipeline.indexOf(step) : -1]; });
        for (let i = 1; i < keys.length; i++)
            assert.ok(keys[i - 1][0] < keys[i][0] || keys[i - 1][0] === keys[i][0] && keys[i - 1][1] <= keys[i][1], `Banners out of order: ${set}`);
    }
    console.log(`PASS: ${seen.length} banner sets, each in order:\n    ${seen.join('\n    ')}`);
    return seen;
}

// With a failed series: its card has the failure placard with its attempts and says the later stages wait, the failed
// banner names it, its step and its attempts, in order among the banners, and its action shows the failed series in the Series tab, where the banner gives way to the filter.
async function galleryFailed(name) {
    await page.setViewportSize({ width: 1440, height: 900 });
    await tab('Gallery');
    const card = galleryCard(name);
    await card.locator('.failure').waitFor({ timeout: 60000 });
    assert.equal((await card.locator('.failure').innerText()).trim(), 'Alignment failed · 1 attempt');
    assert.ok(await card.evaluate(c => c.classList.contains('failed')));
    assert.match(await card.innerText(), /later stages wait/);
    const banner = page.locator('.session-banner.failed-banner');
    await banner.waitFor();
    assert.equal((await banner.locator('.banner-title').innerText()).trim(), '1 series failed');
    assert.match(await banner.locator('.banner-text').innerText(), new RegExp(`^#\\d+ ${name}: Alignment, .+ \\(1 attempt\\)\\.$`));
    assert.ok(await banner.evaluate(b => b.classList.contains('warning')));
    await card.screenshot({ path: join(artifacts, 'gallery-failed-card.png') });
    await shot('gallery-failed');
    await bannersInOrder();
    console.log(`PASS: ${name}'s card reads "Alignment failed · 1 attempt"; the banner: ${(await banner.innerText()).replace(/\s+/g, ' ')}`);
    await button(banner, 'Retry').waitFor();
    await page.locator('.session-header .error-link').click();
    await page.locator('.status-chips [data-filter="failed"][aria-pressed="true"]').waitFor();
    assert.match(await page.locator('.workspace-nav .tab.selected').innerText(), /^Series/);
    await banner.waitFor();
    console.log('PASS: the banner offers Retry, and the header\'s failed count opens the Series tab on the failed series');
    await page.locator('.status-chips [data-filter="all"]').click();
}

async function openSession() {
    const login = await context.request.post(new URL('/process-login', url).href,
        { form: { Username: config.username, Password: config.password } });
    assert.ok(login.ok(), 'Login failed');
    await page.goto(new URL(config.route ?? '/P1/S1/V1/J1', url).href);
    await page.locator('.study-page .session-header').waitFor();
}

const restartSnapshot = process.env.WARP_TOMO_RESTART_SNAPSHOT;
if (restartSnapshot) {
    try {
        await openSession();
        if (await exists(restartSnapshot)) {
            unchanged(await sessionSnapshot(), JSON.parse(await readFile(restartSnapshot, 'utf8')));
            console.log(`PASS: the session reads as saved in ${restartSnapshot}`);
        } else {
            await writeFile(restartSnapshot, JSON.stringify(await sessionSnapshot(), null, 2));
            console.log(`PASS: saved the restart snapshot to ${restartSnapshot}`);
        }
        assert.deepEqual(errors, []);
    } finally {
        await browser.close();
    }
    process.exit(0);
}

try {
    await openSession();
    await recordBanners();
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
        await checkpointBanner();
        await galleryArrivals(seriesTotal);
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
            await galleryFailed(failing);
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

        await galleryRating();

        // With tomograms matched, Inspect picking opens.
        await page.waitForFunction(() => !document.querySelector('.workspace-nav .tab.disabled'), null, { timeout: 120000 });
        console.log('PASS: Inspect picking is enabled once tomograms have scores');

        await pickingRunning();
        await boundsKept();

        await page.locator('#processing-toggle').click();
        await waitPaused();
        console.log('PASS: stopped through the normal Relay lifecycle');
        await gallerySorts('stopped');
        await galleryExclude();
        await exportsStopped();
        await pickingStopped();
        // The banners were recorded on this page; the restart reloads it.
        await bannersInOrder();
        await restartCheck();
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
