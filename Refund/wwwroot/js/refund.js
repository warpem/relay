window.downloadFile = function (url, fileName) {
    return fetch(url)
        .then(response => response.blob())
        .then(blob => {
            const link = document.createElement('a');
            link.href = URL.createObjectURL(blob);
            link.download = fileName;
            document.body.appendChild(link);
            link.click();
            document.body.removeChild(link);
        })
        .catch(error => console.error('Download failed:', error));
};

window.parseDotNetFloat = function (num) {
    if (num === null) {
        return null;
    } else if (num === "null") {
        return null;
    } else if (num === "Infinity") {
        return Infinity;
    } else if (num === "-Infinity") {
        return -Infinity;
    } else if (num === "NaN") {
        return NaN;
    } else if (typeof num === "string") {
        return parseFloat(num);
    }
}

// Thumbnail animation system
window.thumbnailAnimations = (function() {
    // Store animation timers by element ID
    const animationTimers = new Map();
    
    return {
        // Start animation on a thumbnail
        startAnimation: function(animationElement, imageUrls, fps) {
            if (!animationElement || !imageUrls || imageUrls.length === 0) return;
            
            // Generate a unique ID for this animation if needed
            const elementId = animationElement.id || `thumbnail-${Date.now()}-${Math.random().toString(36).substr(2, 9)}`;
            animationElement.id = elementId;
            
            // Stop any existing animation on this element
            this.stopAnimation(animationElement);
            
            // Make the animation element visible
            animationElement.style.display = 'block';
            
            // Calculate frame delay based on FPS
            const frameDelay = 1000 / fps;
            let currentFrame = 0;
            
            // Set initial frame
            if (imageUrls.length > 0) {
                animationElement.src = imageUrls[0];
            }
            
            // Create and store the animation timer
            const timerId = setInterval(() => {
                animationElement.src = imageUrls[currentFrame];
                currentFrame = (currentFrame + 1) % imageUrls.length;
            }, frameDelay);
            
            // Store the timer ID with the element's ID
            animationTimers.set(elementId, timerId);
        },
        
        // Stop animation on a thumbnail
        stopAnimation: function(animationElement) {
            if (!animationElement) return;
            
            // Find and clear the animation timer
            const elementId = animationElement.id;
            if (elementId && animationTimers.has(elementId)) {
                clearInterval(animationTimers.get(elementId));
                animationTimers.delete(elementId);
            }
            
            // Hide the animation element
            animationElement.style.display = 'none';
        }
    };
})();

// Shorthand methods for easier calling from Blazor
window.startThumbnailAnimation = function(animationElement, imageUrls, fps) {
    window.thumbnailAnimations.startAnimation(animationElement, imageUrls, fps);
};

window.stopThumbnailAnimation = function(animationElement) {
    window.thumbnailAnimations.stopAnimation(animationElement);
};

/**
 * Global scatter plot synchronization system
 * Keeps highlight index, zoom level, and scroll position synchronized across all scatter plots
 */
window.scatterHighlightSync = (function() {
    // Storage for registered scatter plots
    const scatterPlots = new Map();
    
    // Synchronized state
    const state = {
        highlightIndex: -1,
        zoom: 1.0,
        scrollPosition: 0
    };
    
    /**
     * Updates all registered plots with a specific property value
     * @param {string} property - The property to update ('highlightIndex', 'zoom', 'scrollPosition')
     * @param {any} value - The new value
     * @param {string|null} senderId - Optional ID of sender to exclude from update
     */
    function updateAllPlots(property, value, senderId = null) {
        const methodMap = {
            'highlightIndex': 'updateHighlight',
            'zoom': 'updateZoom',
            'scrollPosition': 'updateScrollPosition'
        };
        
        const method = methodMap[property];
        if (!method) return;
        
        scatterPlots.forEach((instance, id) => {
            // For highlight, always update all plots to ensure consistent state
            // For zoom and scroll, skip the sender to avoid feedback loops
            if (property === 'highlightIndex' || id !== senderId) {
                instance[method](value);
            }
        });
    }
    
    return {
        // Register a scatter plot with the sync system
        registerScatterPlot: function(scatterId, instance) {
            scatterPlots.set(scatterId, instance);
            
            // Apply current state to the new plot
            if (state.highlightIndex >= 0) {
                instance.updateHighlight(state.highlightIndex);
            }
            
            if (state.zoom > 1.0) {
                instance.updateZoom(state.zoom);
            }
            
            if (state.zoom > 1.0 && state.scrollPosition > 0) {
                instance.updateScrollPosition(state.scrollPosition);
            }
        },
        
        // Remove a scatter plot from the sync system
        unregisterScatterPlot: function(scatterId) {
            scatterPlots.delete(scatterId);
        },
        
        // Set highlight across all scatter plots
        setHighlight: function(senderId, pointIndex) {
            state.highlightIndex = pointIndex;
            updateAllPlots('highlightIndex', pointIndex);
        },
        
        // Set zoom level across all scatter plots
        setZoom: function(senderId, zoomLevel) {
            state.zoom = zoomLevel;
            updateAllPlots('zoom', zoomLevel, senderId);
        },
        
        // Set scroll position across all scatter plots
        setScrollPosition: function(senderId, scrollPos) {
            // Only sync scroll when zoomed in
            if (state.zoom <= 1.0) return;
            
            state.scrollPosition = scrollPos;
            updateAllPlots('scrollPosition', scrollPos, senderId);
        }
    };
})();
// Fluent's number mask strips trailing zeros; padding keeps a field at its step precision ("15.0"), the same
// before and after an edit. Called by RelayNumberInput each time Fluent (re)creates the mask.
window.relayPadNumberMask = function (id) {
    const host = document.getElementById(id), mask = host?.shadowRoot?.querySelector('input')?.mask;
    if (!mask || mask.masked?.padFractionalZeros) return;
    mask.updateOptions({ padFractionalZeros: true });
    // Re-resolving commits, which pads the loaded value now. A field being typed in pads when it blurs.
    if (!host.matches(':focus-within')) mask.value = mask.value;
};

// Copies text to the clipboard and resolves to whether it worked. navigator.clipboard only exists in secure contexts
// (HTTPS or localhost), and Relay is often reached over plain HTTP on a cluster host, so fall back to execCommand.
window.relayCopyText = async function (text) {
    try {
        if (navigator.clipboard && window.isSecureContext) {
            await navigator.clipboard.writeText(text);
            return true;
        }
    } catch (e) {
        // Fall through to the legacy path, e.g. when clipboard permission is denied.
    }

    const area = document.createElement('textarea');
    area.value = text;
    area.setAttribute('readonly', '');
    area.style.position = 'fixed';
    area.style.top = '-1000px';
    area.style.opacity = '0';
    document.body.appendChild(area);
    try {
        area.select();
        return document.execCommand('copy');
    } catch (e) {
        return false;
    } finally {
        document.body.removeChild(area);
    }
};

// Resolves to the clipboard's text, or null where the browser doesn't allow reading it (plain HTTP, denied permission).
window.relayReadText = async function () {
    try {
        if (navigator.clipboard?.readText && window.isSecureContext)
            return await navigator.clipboard.readText();
    } catch (e) {
        // The caller asks the user to paste instead.
    }
    return null;
};

// Ctrl/Cmd+C copies markup for the selected jobs and pasting job markup opens From markup, unless the user is
// working with text. Paste events carry the clipboard's text without the clipboard permission readText needs.
window.relayJobClipboard = {
    _listeners: null,

    // The owner id keeps a disposed screen's late unregister from removing its successor's listeners.
    register(dotNetRef, owner) {
        this.unregister(this._listeners?.owner);
        const isText = el => el instanceof Element &&
            (el.isContentEditable || el.closest('input, textarea, select, [contenteditable="true"], [contenteditable=""]'));
        const onKeyDown = e => {
            if (!(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey || e.key.toLowerCase() !== 'c') return;
            if (isText(e.target) || !window.getSelection().isCollapsed) return;
            dotNetRef.invokeMethodAsync('CopySelectedJobsMarkup');
        };
        const onPaste = e => {
            if (isText(e.target)) return;
            const text = e.clipboardData?.getData('text/plain');
            if (!text || !text.includes('"relay-job-graph"')) return;
            e.preventDefault();
            dotNetRef.invokeMethodAsync('OpenJobMarkup', text);
        };
        document.addEventListener('keydown', onKeyDown);
        document.addEventListener('paste', onPaste);
        this._listeners = { onKeyDown, onPaste, owner };
    },

    unregister(owner) {
        if (!this._listeners || this._listeners.owner !== owner) return;
        document.removeEventListener('keydown', this._listeners.onKeyDown);
        document.removeEventListener('paste', this._listeners.onPaste);
        this._listeners = null;
    }
};
