const histograms = new Map();

const STYLESHEET = new URL('../../css/histogram.css', import.meta.url).href;

/** Links the shared stylesheet once (Relay's page links it too; hosts outside Relay rely on this). */
function ensureStylesheet() {
    if (typeof document === 'undefined') return;
    for (const link of document.querySelectorAll('link[rel="stylesheet"]'))
        if (link.href === STYLESHEET) return;
    const link = document.createElement('link');
    link.rel = 'stylesheet';
    link.href = STYLESHEET;
    document.head.appendChild(link);
}

/** Debounce helper with cancel support */
function debounce(fn, wait) {
    let t;
    function debounced(...args) {
        clearTimeout(t);
        t = setTimeout(() => fn.apply(this, args), wait);
    }
    
    // Add cancel method
    debounced.cancel = function() {
        clearTimeout(t);
    };
    
    return debounced;
}

class Histogram {
    /**
     * elements: { svg, rangeSelection, rangeStartHandle, rangeEndHandle }; listener: invokeMethodAsync('OnRangeChanged',
     * start, end) on release (Blazor's DotNetObjectReference, or any object with that method).
     */
    constructor({ svg, rangeSelection, rangeStartHandle, rangeEndHandle }, listener) {
        // DOM references
        this.svg = svg;
        this.rangeSelection = rangeSelection;
        this.rangeStartHandle = rangeStartHandle;
        this.rangeEndHandle = rangeEndHandle;
        this.dotNetRef = listener;

        // Config
        this.binSizes = [];
        this.secondaryBinSizes = [];
        this.minRange = 0;
        this.maxRange = 1;
        this.color = '#0078D4';
        this.secondaryColor = '#8A2BE2';
        this.rangeSelectionEnabled = false;
        this.selectedRangeStart = 0;
        this.selectedRangeEnd = 1;
        this.stepSize = 0.1;
        this.minGap = 1;
        this.disabled = false;
        
        // Debounced method for notifying range changes
        this._debouncedNotifyRangeChanged = debounce(() => {
            this.notifyRangeChanged();
        }, 50);

        // State
        this.isDraggingStart = false;
        this.isDraggingEnd = false;
        this.svgRect = null;
        this.barWidth = 0;

        // Bind event handlers
        this.handleMouseMove = this.handleMouseMove.bind(this);
        this.handleMouseUp = this.handleMouseUp.bind(this);
        this.handleMouseLeave = this.handleMouseLeave.bind(this);
        this.handleResize = debounce(this.handleResize.bind(this), 100);
        
        // Set up event listeners for range handles
        if (this.rangeStartHandle) {
            this.rangeStartHandle.addEventListener('mousedown', (e) => {
                if (this.disabled) return;
                this.isDraggingStart = true;
                this.rangeStartHandle.classList.add('dragging');
                e.preventDefault();
            });
        }
        
        if (this.rangeEndHandle) {
            this.rangeEndHandle.addEventListener('mousedown', (e) => {
                if (this.disabled) return;
                this.isDraggingEnd = true;
                this.rangeEndHandle.classList.add('dragging');
                e.preventDefault();
            });
        }
        
        // Global mouse events
        document.addEventListener('mousemove', this.handleMouseMove);
        document.addEventListener('mouseup', this.handleMouseUp);
        
        // Mouse leave event on the entire histogram container (parent of SVG)
        if (this.svg && this.svg.parentElement) {
            this.svg.parentElement.addEventListener('mouseleave', this.handleMouseLeave);
        }
        
        // Resize observer
        setTimeout(() => {
            this.resizeObserver = new ResizeObserver(() => {
                this.handleResize();
            });
            if (this.svg.parentElement) {
                this.resizeObserver.observe(this.svg.parentElement);
            }
        }, 30);
    }

    update(config) {
        if (!config) return;
        
        // Update configuration
        this.binSizes = config.binSizes || [];
        this.logarithmicY = config.logarithmicY ?? false;
        this.minBinWidth = config.minBinWidth ?? 2;
        this.secondaryBinSizes = config.secondaryBinSizes || [];
        this.minRange = config.minRange;
        this.maxRange = config.maxRange;
        this.color = config.color || '#0078D4';
        this.secondaryColor = config.secondaryColor || '#8A2BE2';
        this.rangeSelectionEnabled = config.rangeSelectionEnabled || false;
        this.selectedRangeStart = config.selectedRangeStart;
        this.selectedRangeEnd = config.selectedRangeEnd;
        this.stepSize = config.stepSize || 0.1;
        this.minGap = config.minGap || 1;
        this.disabled = config.disabled || false;
        
        // Render histogram and range selection
        this.renderHistogram();
        this.updateRangeSelection();
    }

    renderHistogram() {
        // Clear existing content
        while (this.svg.firstChild) {
            this.svg.removeChild(this.svg.firstChild);
        }
        
        // Get SVG dimensions
        this.svgRect = this.svg.getBoundingClientRect();
        const width = this.svgRect.width;
        const height = this.svgRect.height;
        
        // Skip if dimensions are too small or no data
        if (width < 10 || height < 10 || this.binSizes.length === 0) return;
        
        // Calculate bar width (no gaps)
        this.barWidth = width / this.binSizes.length;
        
        // Aggregate original bins on every render so resizing preserves all counts.
        const groupSize = Math.max(1, Math.ceil(this.minBinWidth / this.barWidth));
        const groupCount = Math.max(1, Math.floor(this.binSizes.length / groupSize));
        const bins = [];
        let maxBinSize = 0;
        for (let i = 0; i < groupCount; i++) {
            const start = i * groupSize;
            // Include the remainder in the last group, avoiding a narrow final bar.
            const end = i === groupCount - 1 ? this.binSizes.length : start + groupSize;
            let primary = 0;
            let secondary = 0;
            for (let j = start; j < end; j++) {
                primary += this.binSizes[j];
                secondary += this.secondaryBinSizes[j] || 0;
            }
            bins.push({ start, end, primary, secondary });
            maxBinSize = Math.max(maxBinSize, primary, secondary);
        }
        
        // log1p keeps empty bins at zero and single-count bins visible.
        const scale = this.logarithmicY ? Math.log1p : value => value;
        // Default to 1 if all bins are empty to avoid division by zero.
        const normFactor = maxBinSize > 0 ? scale(maxBinSize) : 1;
        
        // Create a group for primary bars
        const primaryGroup = document.createElementNS('http://www.w3.org/2000/svg', 'g');
        primaryGroup.setAttribute('class', 'histogram-bars-primary');
        this.svg.appendChild(primaryGroup);
        
        // Create primary bars
        for (let i = 0; i < bins.length; i++) {
            const bin = bins[i];
            const barHeight = scale(bin.primary) / normFactor * height;
            const x = bin.start * this.barWidth;
            const y = height - barHeight;
            
            const rect = document.createElementNS('http://www.w3.org/2000/svg', 'rect');
            rect.setAttribute('class', 'histogram-bar primary');
            rect.setAttribute('x', x);
            rect.setAttribute('y', y);
            rect.setAttribute('width', (bin.end - bin.start) * this.barWidth);
            rect.setAttribute('height', barHeight);
            rect.setAttribute('fill', this.color);
            rect.setAttribute('fill-opacity', '0.5'); // Make semi-transparent for overlapping
            rect.setAttribute('data-index', i);
            
            // Add tooltip for bar value range
            const binStart = this.getBinValue(bin.start);
            const binEnd = this.getBinValue(bin.end);
            rect.setAttribute('title', `Primary: ${binStart} - ${binEnd}`);
            
            primaryGroup.appendChild(rect);
        }
        
        // Create secondary bars if they exist
        if (this.secondaryBinSizes.length > 0) {
            // Create a group for secondary bars
            const secondaryGroup = document.createElementNS('http://www.w3.org/2000/svg', 'g');
            secondaryGroup.setAttribute('class', 'histogram-bars-secondary');
            this.svg.appendChild(secondaryGroup);
            
            // Create secondary bars
            for (let i = 0; i < bins.length; i++) {
                const bin = bins[i];
                const barHeight = scale(bin.secondary) / normFactor * height;
                const x = bin.start * this.barWidth;
                const y = height - barHeight;
                
                const rect = document.createElementNS('http://www.w3.org/2000/svg', 'rect');
                rect.setAttribute('class', 'histogram-bar secondary');
                rect.setAttribute('x', x);
                rect.setAttribute('y', y);
                rect.setAttribute('width', (bin.end - bin.start) * this.barWidth);
                rect.setAttribute('height', barHeight);
                rect.setAttribute('fill', this.secondaryColor);
                rect.setAttribute('fill-opacity', '0.5'); // Make semi-transparent for overlapping
                rect.setAttribute('data-index', i);
                
                // Add tooltip for bar value range
                const binStart = this.getBinValue(bin.start);
                const binEnd = this.getBinValue(bin.end);
                rect.setAttribute('title', `Secondary: ${binStart} - ${binEnd}`);
                
                secondaryGroup.appendChild(rect);
            }
        }
    }
    
    getBinValue(index) {
        if (this.binSizes.length === 0) return 0;
        
        // Calculate the value at the given bin index
        const range = this.maxRange - this.minRange;
        const binWidth = range / this.binSizes.length;
        return this.minRange + (binWidth * index);
    }
    
    // Get the bin width
    getBinWidth() {
        if (this.binSizes.length <= 1) return 1;
        
        const range = this.maxRange - this.minRange;
        return range / this.binSizes.length;
    }
    
    // Get effective step size, using bin width if step size is 0 or negative
    getEffectiveStepSize() {
        if (this.stepSize <= 0) {
            return this.getBinWidth();
        }
        return this.stepSize;
    }
    
    updateRangeSelection() {
        if (!this.rangeSelectionEnabled || !this.rangeSelection) return;
        
        // Get the range selection area dimensions
        const range = this.maxRange - this.minRange;
        if (range <= 0) return;
        
        // Calculate positions as percentages
        const startPct = (this.selectedRangeStart - this.minRange) / range;
        const endPct = (this.selectedRangeEnd - this.minRange) / range;
        
        // Apply to range background
        this.rangeSelection.style.display = 'block';
        this.rangeSelection.style.left = `${startPct * 100}%`;
        this.rangeSelection.style.width = `${(endPct - startPct) * 100}%`;
        
        // Update handle positions
        if (this.rangeStartHandle) {
            this.rangeStartHandle.style.left = `${startPct * 100}%`;
        }
        
        if (this.rangeEndHandle) {
            this.rangeEndHandle.style.right = `${(1 - endPct) * 100}%`;
        }
    }
    
    handleMouseMove(e) {
        if (this.disabled || (!this.isDraggingStart && !this.isDraggingEnd)) return;
        if (!this.svgRect) this.svgRect = this.svg.getBoundingClientRect();
        
        // Get mouse position relative to SVG
        const relX = (e.clientX - this.svgRect.left) / this.svgRect.width;
        const clampedX = Math.max(0, Math.min(1, relX));
        
        // Convert to value space
        const range = this.maxRange - this.minRange;
        let newValue = this.minRange + (clampedX * range);
        
        // Apply step size (snap to grid)
        const effectiveStepSize = this.getEffectiveStepSize();
        newValue = Math.round(newValue / effectiveStepSize) * effectiveStepSize;
        
        // Handle dragging of different edges
        if (this.isDraggingStart) {
            // Ensure start doesn't exceed end - minGap
            const minGapValue = this.minGap * this.getEffectiveStepSize();
            const maxStart = this.selectedRangeEnd - minGapValue;
            newValue = Math.min(newValue, maxStart);
            
            if (newValue !== this.selectedRangeStart) {
                this.selectedRangeStart = newValue;
                this.updateRangeSelection();
                // Don't notify during drag - only on mouse up or mouse leave
            }
        } else if (this.isDraggingEnd) {
            // Ensure end doesn't go below start + minGap
            const minGapValue = this.minGap * this.getEffectiveStepSize();
            const minEnd = this.selectedRangeStart + minGapValue;
            newValue = Math.max(newValue, minEnd);
            
            if (newValue !== this.selectedRangeEnd) {
                this.selectedRangeEnd = newValue;
                this.updateRangeSelection();
                // Don't notify during drag - only on mouse up or mouse leave
            }
        }
    }
    
    handleMouseUp() {
        let wasDragging = this.isDraggingStart || this.isDraggingEnd;
        
        if (this.isDraggingStart) {
            this.isDraggingStart = false;
            if (this.rangeStartHandle) {
                this.rangeStartHandle.classList.remove('dragging');
            }
        }
        
        if (this.isDraggingEnd) {
            this.isDraggingEnd = false;
            if (this.rangeEndHandle) {
                this.rangeEndHandle.classList.remove('dragging');
            }
        }
        
        // If we were dragging, send a final non-debounced update
        if (wasDragging) {
            // Cancel any pending debounced updates
            if (this._debouncedNotifyRangeChanged.cancel) {
                this._debouncedNotifyRangeChanged.cancel();
            }
            
            // Send the final update immediately
            this.notifyRangeChanged();
        }
    }
    
    handleMouseLeave() {
        // Stop dragging when mouse leaves the histogram component
        let wasDragging = this.isDraggingStart || this.isDraggingEnd;
        
        if (this.isDraggingStart) {
            this.isDraggingStart = false;
            if (this.rangeStartHandle) {
                this.rangeStartHandle.classList.remove('dragging');
            }
        }
        
        if (this.isDraggingEnd) {
            this.isDraggingEnd = false;
            if (this.rangeEndHandle) {
                this.rangeEndHandle.classList.remove('dragging');
            }
        }
        
        // If we were dragging, send a final update
        if (wasDragging) {
            // Cancel any pending debounced updates
            if (this._debouncedNotifyRangeChanged.cancel) {
                this._debouncedNotifyRangeChanged.cancel();
            }
            
            // Send the final update immediately
            this.notifyRangeChanged();
        }
    }
    
    handleResize() {
        this.svgRect = null; // Force recalculation of dimensions
        this.renderHistogram();
        this.updateRangeSelection();
    }
    
    notifyRangeChanged() {
        if (this.dotNetRef) {
            this.dotNetRef.invokeMethodAsync('OnRangeChanged', 
                this.selectedRangeStart, 
                this.selectedRangeEnd);
        }
    }
    
    dispose() {
        // Remove event listeners
        document.removeEventListener('mousemove', this.handleMouseMove);
        document.removeEventListener('mouseup', this.handleMouseUp);
        
        // Remove mouse leave event listener
        if (this.svg && this.svg.parentElement) {
            this.svg.parentElement.removeEventListener('mouseleave', this.handleMouseLeave);
        }
        
        // Disconnect resize observer
        if (this.resizeObserver) {
            this.resizeObserver.disconnect();
        }
    }
}

/** Blazor export: initialize a new histogram */
export function initializeHistogram(
    histogramId,
    rangeId,
    rangeStartHandleId,
    rangeEndHandleId,
    dotNetRef,
    config
) {
    ensureStylesheet();
    const histogram = new Histogram({
        svg: document.getElementById(histogramId),
        rangeSelection: document.getElementById(rangeId),
        rangeStartHandle: document.getElementById(rangeStartHandleId),
        rangeEndHandle: document.getElementById(rangeEndHandleId)
    }, dotNetRef);
    histograms.set(histogramId, histogram);
    histogram.update(config);
}

/** Blazor export: update an existing histogram */
export function updateHistogram(histogramId, config) {
    const histogram = histograms.get(histogramId);
    if (histogram) histogram.update(config);
}

/** Blazor export: dispose a histogram */
export function disposeHistogram(histogramId) {
    const histogram = histograms.get(histogramId);
    if (histogram) {
        histogram.dispose();
        histograms.delete(histogramId);
    }
}

/** Range ends as Histogram.razor shows them: fewer decimals for larger magnitudes. */
function formatEnd(value) {
    const a = Math.abs(value);
    const digits = a < 0.01 ? 4 : a < 1 ? 2 : a < 10 ? 1 : 0;
    return String(Number(value.toFixed(digits)));
}

/**
 * The range histogram of Histogram.razor for a page built in JavaScript: the same chart, lin/log toggle, range handles
 * and end labels, appended to parent. Its range inputs are the caller's. onRangeChanged(start, end) fires on release.
 * Returns { element, update(config), dispose() }; config takes Histogram.razor's parameters in camelCase (binSizes,
 * minRange, maxRange, selectedRangeStart, selectedRangeEnd, rangeSelectionEnabled, stepSize, minGap, logarithmicY,
 * color, disabled).
 */
export function createRangeHistogram(parent, { onRangeChanged } = {}) {
    ensureStylesheet();
    const make = (tag, cls) => {
        const node = document.createElement(tag);
        if (cls) node.className = cls;
        return node;
    };
    const container = make('div', 'histogram-container');
    const chart = make('div', 'histogram-chart');
    const scale = make('div', 'histogram-scale');
    scale.setAttribute('role', 'group');
    scale.setAttribute('aria-label', 'Vertical axis scale');
    const option = (text, title, log) => {
        const b = make('button', 'histogram-scale-option');
        b.type = 'button';
        b.title = title;
        b.textContent = text;
        b.addEventListener('click', () => {
            if (config.disabled || config.logarithmicY === log) return;
            config = { ...config, logarithmicY: log };
            apply();
        });
        return b;
    };
    const lin = option('lin', 'Linear vertical scale', false), log = option('log', 'Logarithmic vertical scale', true);
    const bar = make('span');
    bar.setAttribute('aria-hidden', 'true');
    bar.textContent = '|';
    scale.append(lin, bar, log);
    const rangeSelection = make('div', 'histogram-range-selection');
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('class', 'histogram-svg');
    const handles = make('div', 'histogram-range-handles');
    const rangeStartHandle = make('div', 'histogram-range-handle left');
    const rangeEndHandle = make('div', 'histogram-range-handle right');
    handles.append(rangeStartHandle, rangeEndHandle);
    chart.append(scale, rangeSelection, svg, handles);
    const labels = make('div', 'histogram-labels');
    const minLabel = make('div', 'histogram-label min-label'), maxLabel = make('div', 'histogram-label max-label');
    labels.append(minLabel, maxLabel);
    container.append(chart, labels);
    parent.appendChild(container);

    const histogram = new Histogram({ svg, rangeSelection, rangeStartHandle, rangeEndHandle }, {
        invokeMethodAsync: (_, start, end) => { onRangeChanged?.(start, end); return Promise.resolve(); }
    });
    let config = { rangeSelectionEnabled: true, minRange: 0, maxRange: 1, selectedRangeStart: 0, selectedRangeEnd: 1 };
    function apply() {
        lin.setAttribute('aria-pressed', String(!config.logarithmicY));
        log.setAttribute('aria-pressed', String(!!config.logarithmicY));
        lin.disabled = log.disabled = !!config.disabled;
        for (const handle of [rangeStartHandle, rangeEndHandle]) handle.classList.toggle('disabled', !!config.disabled);
        minLabel.textContent = formatEnd(config.minRange);
        maxLabel.textContent = formatEnd(config.maxRange);
        histogram.update(config);
    }
    return {
        element: container,
        update(next) {
            config = { ...config, ...next };
            apply();
        },
        dispose() {
            histogram.dispose();
            container.remove();
        }
    };
}
