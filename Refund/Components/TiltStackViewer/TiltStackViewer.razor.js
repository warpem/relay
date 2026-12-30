/**
 * JavaScript interop functions for the TiltStackViewer component
 */

// Observer state by element id, for cleanup
let resizeObservers = {};

/**
 * Initializes a ResizeObserver for the tilt stack viewer element.
 * The observer will call the provided .NET callback when the element's size changes.
 *
 * @param {HTMLElement} element The element to observe for resize events
 * @param {DotNet.DotNetObject} dotNetRef The .NET object reference for callbacks
 * @param {number} debounceMs The debounce time in milliseconds
 */
export function observeResize(element, dotNetRef, debounceMs = 100) {
    // Clean up any existing observer for this element
    disposeResizeObserver(element);

    const state = { observer: null, timeout: null, disposed: false };
    state.observer = new ResizeObserver(entries => {
        // Debounce the resize event to avoid overwhelming the server
        clearTimeout(state.timeout);
        state.timeout = setTimeout(() => {
            if (state.disposed)
                return;
            for (const entry of entries) {
                const width = Math.round(entry.contentRect.width);
                const height = Math.round(entry.contentRect.height);

                // The component can be disposed while the call is under way; its reference is then gone.
                dotNetRef.invokeMethodAsync('OnResized', width, height).catch(() => {});
            }
        }, debounceMs);
    });

    state.observer.observe(element);
    resizeObservers[element.id] = state;
}

/**
 * Disposes a ResizeObserver for the given element, dropping a pending debounced call
 *
 * @param {HTMLElement} element The element to stop observing
 */
export function disposeResizeObserver(element) {
    const state = element && element.id && resizeObservers[element.id];
    if (!state)
        return;

    state.disposed = true;
    clearTimeout(state.timeout);
    state.observer.disconnect();
    delete resizeObservers[element.id];
}
