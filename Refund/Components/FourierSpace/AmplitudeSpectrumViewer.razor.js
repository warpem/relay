/**
 * @fileoverview JavaScript module for the AmplitudeSpectrumViewer component.
 * Handles chart creation, interaction, and destruction using Chart.js.
 */

import * as annotationPlugin from 'https://cdn.jsdelivr.net/npm/chartjs-plugin-annotation/dist/chartjs-plugin-annotation.min.js';

Chart.register(annotationPlugin);

// Colors for different data series in the chart
const COLORS = {
    experimental: 'rgb(0, 191, 255)',    // Cyan for experimental data
    simulated: 'rgb(255, 20, 147)',      // Pink for simulated/fitted data
    quality: 'rgb(211, 211, 211)',       // Light gray for fit quality
    annotation: 'rgba(192, 192, 192, 0.1)' // Semi-transparent gray for annotations
};

/**
 * Sets up the Chart.js visualization with CTF fitting data.
 * 
 * Creates a multi-dataset line chart with up to three series:
 * 1. Experimental data from the power spectrum
 * 2. Fitted/simulated CTF model
 * 3. Saved fit quality, when available
 * 
 * Also highlights the fitting range with a box annotation.
 * 
 * @param {HTMLCanvasElement} canvas - The canvas element to render the chart on
 * @param {Object} config - Configuration object with data series and display parameters
 */
export function setupChart(canvas, config) {
    const tooltip = canvas.parentNode.querySelector('.custom-tooltip');
    tooltip.hidden = true;
    const chartData = {
        labels: Array.from({ length: config.experimentalValues.length }, (_, i) => i),
        datasets: [
            createDataset('Experimental', config.experimentalValues, 'yExperimental', COLORS.experimental),
            createDataset('Fitted', config.simulatedValues, 'ySimulated', COLORS.simulated)
        ]
    };

    if (config.qualityValues?.length) {
        chartData.datasets.push({
            ...createDataset('Quality', config.qualityValues, 'yQuality', COLORS.quality),
            spanGaps: false,
            tension: 0
        });
    }

    // Create the chart with specific options for CTF visualization
    return new Chart(canvas, {
        type: 'line',
        data: chartData,
        options: {
            responsive: true,
            maintainAspectRatio: false,
            animation: { duration: 0 },             // Disable animations for performance
            interaction: {
                axis: 'x',
                includeInvisible: true,             // Peaks can exceed the fitted band’s y limits.
                intersect: false,
                mode: 'index'                       // Show all values at same x-position
            },
            elements: {
                point: { radius: 0 },               // Don't show individual points
                line: { tension: 0.4 }              // Slight curve for visual appeal
            },
            layout: {
                autoPadding: false,
                padding: 0
            },
            scales: {
                x: {
                    type: 'linear',
                    display: false,
                    min: 0,
                    max: config.nyquistBins
                },
                yExperimental: {
                    type: 'linear',
                    display: false,                 // Hide y-axis for cleaner look
                    position: 'left',
                    min: config.minNormalized,
                    max: config.maxNormalized,
                    ticks: { stepSize: 100 }
                },
                ySimulated: {
                    type: 'linear',
                    display: false,
                    position: 'left',
                    min: config.minNormalized,
                    max: config.maxNormalized,
                    ticks: { stepSize: 10 }
                },
                yQuality: {
                    type: 'linear',
                    display: false,
                    position: 'right',
                    min: -1,
                    max: 1
                }
            },
            plugins: {
                legend: { display: false },         // Hide legend since space is limited
                annotation: {
                    annotations: {
                        box: {
                            type: 'box',
                            xMin: config.minRange,
                            xMax: config.maxRange,
                            yMin: config.minNormalized,
                            yMax: config.maxNormalized,
                            backgroundColor: COLORS.annotation,
                            borderWidth: 0
                        }
                    }
                },
                tooltip: {
                    enabled: false,                 // Use custom tooltip
                    external: context => handleTooltip(context, tooltip, config.binnedPixelSize, config.nyquistBins)
                }
            }
        }
    });
}

/**
 * Helper function to create a dataset configuration for Chart.js.
 * 
 * @param {string} label - Name of the dataset
 * @param {Array<number>} data - Array of data points
 * @param {string} yAxisID - ID of the y-axis to use for this dataset
 * @param {string} color - CSS color string for the line
 * @returns {Object} Dataset configuration object
 */
function createDataset(label, data, yAxisID, color) {
    return {
        label,
        yAxisID,
        data,
        borderColor: color,
        borderWidth: 1
    };
}

function handleTooltip({ chart, tooltip }, element, pixelSize, nyquistBins) {
    element.hidden = !tooltip.opacity || !tooltip.dataPoints.length;
    if (element.hidden) return;

    const index = tooltip.dataPoints[0].dataIndex;
    const [measured, fitted, quality] = chart.data.datasets;
    const resolution = 2 * nyquistBins * pixelSize / index;
    element.querySelector('.tooltip-title').textContent = index === 0 ? 'DC' : `${resolution.toFixed(1)} Å`;

    // Only format for display. Chart.js defaults to three decimal places, which hides weak peaks.
    const format = value => Number.isFinite(value) ? value.toPrecision(4) : '—';
    element.querySelector('.experimental-value').textContent = format(measured.data[index]);
    element.querySelector('.fitted-value').textContent = format(fitted.data[index]);
    const correlation = quality?.data[index];
    element.querySelector('.quality-row').hidden = !Number.isFinite(correlation);
    element.querySelector('.quality-value').textContent = Number.isFinite(correlation) ? correlation.toFixed(3) : '';

    const x = chart.scales.x.getPixelForValue(index);
    const width = element.offsetWidth;
    const left = x + width + 10 <= chart.width ? x + 10 : x - width - 10;
    element.style.left = Math.max(0, left) + 'px';
}

// Spectrum drawing lives in a plain module so it can be tested without Chart.js.
export { renderSpectrum } from '../../js/amplitude-spectrum.js';
