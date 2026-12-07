import '../vendor/chart.js/chart.umd.js';

const charts = new Map();
export function dispose(canvas) {
    const entry = charts.get(canvas);
    if (!entry) return;
    entry.observer.disconnect();
    entry.chart.destroy();
    charts.delete(canvas);
}
export function render(canvas, title, unit, labels, values, percent) {
    if (!canvas.isConnected) return;
    let entry = charts.get(canvas);
    if (!entry) {
        const chart = new globalThis.Chart(canvas, {
            type: 'line',
            data: { labels, datasets: [{ label: title, data: values, borderColor: '#224c89',
                borderWidth: 2, pointRadius: 0, pointHitRadius: 10, spanGaps: false, tension: 0 }] },
            options: {
                responsive: true, maintainAspectRatio: false, animation: false,
                interaction: { mode: 'index', intersect: false },
                scales: { x: { ticks: { maxTicksLimit: 3, maxRotation: 0,
                        callback(value) { return this.getLabelForValue(value).slice(11, 19); } }, title: { display: true, text: 'UTC' } },
                    y: { beginAtZero: true, ...(percent ? { max: 100 } : {}), title: { display: true, text: unit } } },
                plugins: { legend: { display: false }, tooltip: { callbacks: {
                    title: items => items[0]?.label ?? '',
                    label: item => `${item.dataset.label}: ${item.parsed.y == null ? 'Нет данных' : item.parsed.y.toFixed(2) + ' ' + unit}`
                } } }
            }
        });
        const observer = new MutationObserver(() => { if (!canvas.isConnected) dispose(canvas); });
        observer.observe(document.body, { childList: true, subtree: true });
        entry = { chart, observer };
        charts.set(canvas, entry);
    } else {
        entry.chart.data.labels = labels;
        entry.chart.data.datasets[0].label = title;
        entry.chart.data.datasets[0].data = values;
        entry.chart.update('none');
    }
}
addEventListener('pagehide', () => { for (const canvas of charts.keys()) dispose(canvas); });
