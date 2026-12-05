// The Gallery's grid, which scrolls on its own down to the window's bottom: reports its size (for the column count) and its layout, and, while
// following, keeps the newest end of the order in view. A scroll the user makes away from that end turns following off;
// the grid's own scrolls never do. Space on a focused card image opens it without scrolling the grid.
const galleries = new Map();
const NEAR_END = 48;
const INTENT_MS = 900;

/** The grid's content width and the height it can show, the gap between its cards and a row's height beyond its card's
 *  square slot (null before a row). */
export function measure(id) {
    const grid = document.getElementById(id);
    if (!grid) return null;
    const style = getComputedStyle(grid);
    const gap = parseFloat(style.getPropertyValue('--card-gap')) || 0;
    const width = grid.clientWidth - parseFloat(style.paddingLeft) - parseFloat(style.paddingRight);
    const height = Math.max(parseFloat(style.maxHeight) || 0, parseFloat(style.minHeight) || 0) - parseFloat(style.paddingTop) - parseFloat(style.paddingBottom);
    const row = grid.querySelector('.gallery-row'), slot = row?.firstElementChild;
    const extra = slot ? row.getBoundingClientRect().height - slot.getBoundingClientRect().width : null;
    return { width: Math.round(width), height: Math.round(height), gap, extra };
}

// The grid's top within the page, whatever its scrollers' positions, which bounds its height to the window's bottom.
function fit(grid) {
    let top = grid.getBoundingClientRect().top;
    for (let e = grid.parentElement; e; e = e.parentElement) top += e.scrollTop;
    grid.style.setProperty('--grid-top', `${Math.round(top)}px`);
}

export function observe(id, dotnet) {
    dispose(id);
    const grid = document.getElementById(id);
    if (!grid) return null;
    const state = { follow: false, end: 'bottom', intent: 0, autoscroll: false, size: '', settle: 0 };
    const atEnd = () => state.end === 'top' ? grid.scrollTop <= NEAR_END : grid.scrollHeight - grid.scrollTop - grid.clientHeight <= NEAR_END;
    state.toEnd = () => { grid.scrollTop = state.end === 'top' ? 0 : grid.scrollHeight; };
    // Refits the grid to the window and reports a new size.
    state.refit = () => {
        fit(grid);
        const { width, height } = measure(id), size = `${width}x${height}`;
        if (size === state.size) return;
        state.size = size;
        dotnet.invokeMethodAsync('SizeChanged', width, height).catch(() => {});
    };
    state.resize = new ResizeObserver(() => state.refit());
    state.resize.observe(grid);
    const intent = e => {
        if (e.type === 'pointerdown') {
            // A middle click starts autoscroll, which scrolls until the next click; any other press counts on the scrollbar only.
            state.autoscroll = e.button === 1;
            if (e.button !== 1 && e.target !== grid) return;
        }
        state.intent = performance.now();
    };
    const scrolled = e => {
        if (e.target !== grid || !state.follow || (!state.autoscroll && performance.now() - state.intent > INTENT_MS) || atEnd()) return;
        state.follow = false;
        cancelAnimationFrame(state.settle);
        dotnet.invokeMethodAsync('FollowLeft').catch(() => {});
    };
    const space = e => { if (e.key === ' ' && e.target.classList?.contains('card-image')) e.preventDefault(); };
    state.listeners = [['wheel', intent, true], ['touchmove', intent, true], ['keydown', intent, true], ['pointerdown', intent, true], ['scroll', scrolled, true], ['keydown', space, false]];
    for (const [type, handler, passive] of state.listeners) grid.addEventListener(type, handler, { passive });
    window.addEventListener('resize', state.refit);
    fit(grid);
    state.grid = grid;
    galleries.set(id, state);
    const layout = measure(id);
    state.size = `${layout.width}x${layout.height}`;
    return layout;
}

export function follow(id, on, end) {
    const state = galleries.get(id);
    if (!state) return;
    state.follow = on; state.end = end;
    cancelAnimationFrame(state.settle);
    if (!on) return;
    // Following starts now: a scroll the user made before it is no reason to stop. Banners above may have come or gone.
    state.intent = 0; state.autoscroll = false;
    state.refit();
    // The rows near the end render after the scroll and can change the grid's height: keep at the end while they settle.
    const until = performance.now() + 700;
    const step = () => {
        if (!state.follow) return;
        state.toEnd();
        if (performance.now() < until) state.settle = requestAnimationFrame(step);
    };
    step();
}

export function dispose(id) {
    const state = galleries.get(id);
    if (!state) return;
    state.resize.disconnect();
    window.removeEventListener('resize', state.refit);
    cancelAnimationFrame(state.settle);
    for (const [type, handler] of state.listeners) state.grid.removeEventListener(type, handler);
    galleries.delete(id);
}
