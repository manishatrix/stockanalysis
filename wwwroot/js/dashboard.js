// BharatStock AI Dashboard State
let currentStockData = null;
let currentTradingMode = 'swing'; // 'swing' or 'positional'
let currentMarketRegime = 'strong_bullish'; // 'strong_bullish', 'weak_bullish', 'sideways', 'bearish'
let detectedMarketRegime = 'strong_bullish';
let currentMarketRegimeInfo = null;
let isManualRegimeOverride = false;
let currentRange = '1y';
let currentSymbol = 'RELIANCE.NS';
let watchlistData = [];
let activeCategoryFilter = 'all';
let scannerPage = 1;
let scannerPageSize = 10;
let scannerSignalFilters = {
  swingAction: 'all',
  positionalAction: 'all'
};
let algoApprovalFilter = 'all';
let scannerVolumeSortDirection = 'none';
let scannerIsComplete = false;
let scannerPollTimer = null;
let stockRequestId = 0;
let watchlistRequestId = 0;
const portfolioStorageKey = 'bharatstock-portfolio-v1';
let portfolioPositions = [];
let portfolioQuotes = new Map();
let portfolioErrors = new Map();
let portfolioSymbolSearchTimer = null;
let portfolioRefreshInProgress = false;

// Lightweight Charts instances
let chart = null;
let candleSeries = null;
let volumeSeries = null;
let ema20Series = null;
let ema50Series = null;
let ema200Series = null;
let priceLines = [];

document.addEventListener('DOMContentLoaded', async () => {
  if (typeof initWorkbenchState === 'function') {
    initWorkbenchState();
  }
  loadPortfolioPositions();
  renderPortfolio();
  document.getElementById('portfolio-symbol')?.addEventListener('input', searchPortfolioSymbols);
  initChart();
  loadMarketStatus();
  await loadMarketRegime();
  loadStock(currentSymbol);
  loadWatchlist();

  setInterval(loadMarketStatus, 60000);
  setInterval(loadMarketRegime, 180000);
});

function switchDashboardTab(tab) {
  const tabs = ['analysis', 'picks', 'evolution', 'backtest', 'paper', 'portfolio', 'sectors'];
  tabs.forEach(name => {
    const panel = document.getElementById(`${name}-panel`);
    const btn = document.getElementById(`tab-${name}`);
    const active = name === tab;
    if (panel) panel.hidden = !active;
    if (btn) {
      btn.classList.toggle('active', active);
      btn.setAttribute('aria-selected', String(active));
    }
  });

  const quickBar = document.getElementById('quick-pills-bar');
  if (quickBar) quickBar.hidden = tab !== 'analysis';

  if (tab === 'portfolio') refreshPortfolio();
  if (tab === 'picks' && typeof loadUnifiedTopPicks === 'function') loadUnifiedTopPicks();
  if (tab === 'sectors' && typeof loadSectorStrength === 'function') loadSectorStrength();
  if (tab === 'paper' && typeof renderPaperAndJournal === 'function') renderPaperAndJournal();
  if (tab === 'evolution' && typeof refreshEvolutionLab === 'function') refreshEvolutionLab();
}

function loadPortfolioPositions() {
  try {
    const saved = localStorage.getItem(portfolioStorageKey);
    if (!saved) return;

    const parsed = JSON.parse(saved);
    if (!Array.isArray(parsed)) throw new Error('Saved portfolio data has an invalid format.');
    portfolioPositions = parsed.filter(position =>
      position &&
      typeof position.id === 'string' &&
      typeof position.symbol === 'string' &&
      Number.isFinite(Number(position.buyPrice)) &&
      Number(position.buyPrice) > 0 &&
      Number.isFinite(Number(position.quantity)) &&
      Number(position.quantity) > 0
    );
    if (portfolioPositions.length !== parsed.length) {
      document.getElementById('portfolio-notice').textContent = 'Some saved positions were invalid and were not loaded.';
    }
  } catch (error) {
    console.error('Could not load saved portfolio:', error);
    document.getElementById('portfolio-notice').textContent = 'Could not load saved positions from this browser.';
  }
}

function savePortfolioPositions() {
  try {
    localStorage.setItem(portfolioStorageKey, JSON.stringify(portfolioPositions));
    return true;
  } catch (error) {
    console.error('Could not save portfolio:', error);
    document.getElementById('portfolio-notice').textContent = 'Could not save positions. Browser storage may be full or disabled.';
    return false;
  }
}

function searchPortfolioSymbols(event) {
  const input = event.target;
  clearTimeout(portfolioSymbolSearchTimer);
  const query = input.value.trim();
  if (query.length < 2) return;

  portfolioSymbolSearchTimer = setTimeout(async () => {
    try {
      const response = await fetch(`/api/search?q=${encodeURIComponent(query)}`);
      if (!response.ok) throw new Error(`Stock search failed (${response.status}).`);
      const results = await response.json();
      if (input.value.trim() !== query) return;
      const options = document.getElementById('portfolio-symbol-options');
      options.replaceChildren();
      results.forEach(stock => {
        const option = document.createElement('option');
        option.value = stock.symbol || stock.Symbol || '';
        option.label = stock.name || stock.Name || option.value;
        options.appendChild(option);
      });
    } catch (error) {
      console.error('Could not search portfolio stocks:', error);
    }
  }, 250);
}

async function addPortfolioPosition(event) {
  event.preventDefault();
  const symbolInput = document.getElementById('portfolio-symbol');
  const buyPrice = Number(document.getElementById('portfolio-buy-price').value);
  const quantity = Number(document.getElementById('portfolio-quantity').value);
  const query = symbolInput.value.trim();
  const addButton = document.getElementById('portfolio-add');
  const notice = document.getElementById('portfolio-notice');

  if (!query || !Number.isFinite(buyPrice) || buyPrice <= 0 || !Number.isFinite(quantity) || quantity <= 0) {
    notice.textContent = 'Enter a stock name or ticker, a buy price above zero, and a quantity above zero.';
    return;
  }

  addButton.disabled = true;
  notice.textContent = 'Checking the stock name...';
  try {
    const response = await fetch(`/api/search?q=${encodeURIComponent(query)}`);
    if (!response.ok) throw new Error(`Stock search failed (${response.status}).`);
    const results = await response.json();
    const normalizedQuery = query.toUpperCase();
    const match = results.find(stock =>
      [stock.symbol || stock.Symbol, stock.name || stock.Name]
        .some(value => String(value || '').trim().toUpperCase() === normalizedQuery)
    );
    const isTicker = /^[A-Z0-9&_-]+(?:\.(?:NS|BO))?$/i.test(query);
    if (!match && !isTicker) {
      notice.textContent = 'Stock not found. Choose a ticker from the suggestions or enter its NSE/BSE ticker.';
      return;
    }

    const symbol = match ? (match.symbol || match.Symbol) : (query.includes('.') ? query.toUpperCase() : `${query.toUpperCase()}.NS`);
    const name = match ? (match.name || match.Name || symbol) : symbol;
    const sector = match ? (match.sector || match.Sector || 'Indian Equity') : 'Indian Equity';
    portfolioPositions.push({
      id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
      symbol,
      name,
      sector,
      buyPrice,
      quantity
    });
    const added = portfolioPositions[portfolioPositions.length - 1];
    portfolioQuotes.delete(added.id);
    portfolioErrors.delete(added.id);
    savePortfolioPositions();
    document.getElementById('portfolio-form').reset();
    document.getElementById('portfolio-quantity').value = '1';
    renderPortfolio();
    notice.textContent = 'Position added. Refreshing its current price and trade plan...';
    await refreshPortfolio();
  } catch (error) {
    console.error('Could not add portfolio position:', error);
    notice.textContent = `Could not add position: ${error.message}`;
  } finally {
    addButton.disabled = false;
  }
}

async function refreshPortfolio() {
  if (portfolioRefreshInProgress || portfolioPositions.length === 0) {
    if (portfolioPositions.length === 0) {
      document.getElementById('portfolio-notice').textContent = 'Add a position above to start tracking it. Positions are saved only in this browser on this device.';
    }
    return;
  }

  portfolioRefreshInProgress = true;
  const refreshButton = document.getElementById('portfolio-refresh');
  const notice = document.getElementById('portfolio-notice');
  refreshButton.disabled = true;
  notice.textContent = `Fetching latest source prices and ${currentTradingMode} trade plans (bypassing the app cache)...`;
  try {
    await Promise.all(portfolioPositions.map(async position => {
      try {
        const response = await fetch(`/api/stocks/${encodeURIComponent(position.symbol)}?range=3mo&regime=${currentMarketRegime}&refreshFromSource=true`);
        if (!response.ok) throw new Error(`Analysis failed (${response.status}).`);
        const analysis = await response.json();
        portfolioQuotes.set(position.id, analysis);
        portfolioErrors.delete(position.id);
        const companyName = analysis.companyName || analysis.displayName;
        const sectorName = analysis.sector;
        let changed = false;
        if (companyName && position.name !== companyName) { position.name = companyName; changed = true; }
        if (sectorName && position.sector !== sectorName) { position.sector = sectorName; changed = true; }
        if (changed) savePortfolioPositions();
        if (typeof evaluateAlertsOnAnalysis === 'function') evaluateAlertsOnAnalysis(analysis);
      } catch (error) {
        console.error(`Could not refresh portfolio position ${position.symbol}:`, error);
        portfolioErrors.set(position.id, error.message);
      }
    }));

    const pricedCount = portfolioPositions.filter(position => portfolioQuotes.has(position.id)).length;
    const updatedAt = new Date().toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit' });
    notice.textContent = pricedCount === portfolioPositions.length
      ? `Prices and plans updated at ${updatedAt}. ${pricedCount} position${pricedCount === 1 ? '' : 's'} tracked.`
      : `Updated ${pricedCount} of ${portfolioPositions.length} positions at ${updatedAt}; unavailable quotes are marked below.`;
  } finally {
    portfolioRefreshInProgress = false;
    refreshButton.disabled = false;
    renderPortfolio();
    if (typeof updatePositionSizingForCurrentSignal === 'function') {
      updatePositionSizingForCurrentSignal();
    }
  }
}

function removePortfolioPosition(id) {
  portfolioPositions = portfolioPositions.filter(position => position.id !== id);
  portfolioQuotes.delete(id);
  portfolioErrors.delete(id);
  savePortfolioPositions();
  renderPortfolio();
  if (typeof updatePositionSizingForCurrentSignal === 'function') {
    updatePositionSizingForCurrentSignal();
  }
}

function formatPortfolioCurrency(value) {
  return `₹${Number(value).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
}

function renderPortfolio() {
  const tbody = document.getElementById('portfolio-tbody');
  if (!tbody) return;

  const riskCfg = typeof getRiskSettings === 'function'
    ? getRiskSettings()
    : { capital: 500000, riskPerTradePercent: 1, maxPortfolioExposurePercent: 80, maxSectorExposurePercent: 25, maxConcurrentPositions: 10 };

  document.getElementById('portfolio-count').textContent = String(portfolioPositions.length);
  const invested = portfolioPositions.reduce((sum, position) => sum + Number(position.buyPrice) * Number(position.quantity), 0);
  let currentValue = 0;
  let unrealizedPnl = 0;
  let openStopRisk = 0;
  const sectorTotals = new Map();

  tbody.replaceChildren();
  if (portfolioPositions.length === 0) {
    const row = document.createElement('tr');
    const cell = document.createElement('td');
    cell.colSpan = 10;
    cell.className = 'portfolio-empty';
    cell.textContent = 'No positions yet. Add a stock, your buy price, and quantity above.';
    row.appendChild(cell);
    tbody.appendChild(row);
  }

  portfolioPositions.forEach(position => {
    const analysis = portfolioQuotes.get(position.id);
    const price = analysis ? Number(analysis.currentPrice || 0) : null;
    const signal = analysis
      ? (currentTradingMode === 'swing' ? analysis.swingSignal : analysis.positionalSignal)
      : null;
    const stopLoss = signal ? Number(signal.stopLoss ?? 0) : 0;
    const target1 = signal ? Number(signal.target1 ?? 0) : 0;
    const target2 = signal ? Number(signal.target2 ?? 0) : 0;
    const action = signal ? (signal.action || 'Unavailable') : 'Unavailable';
    const dq = analysis?.dataQuality || {};
    const freshness = dq.freshnessStatus || (analysis?.isLiveSource ? 'Live' : 'EndOfDay');

    const qty = Number(position.quantity);
    const buyPrice = Number(position.buyPrice);
    const posValue = (price ?? buyPrice) * qty;
    const sector = analysis?.sector || position.sector || 'Other';
    sectorTotals.set(sector, (sectorTotals.get(sector) || 0) + posValue);

    if (stopLoss > 0) {
      const refPrice = price ?? buyPrice;
      openStopRisk += Math.max(0, (refPrice - stopLoss) * qty);
    }

    const pnl = price === null ? null : (price - buyPrice) * qty;
    const pnlPercent = price === null ? null : ((price - buyPrice) / buyPrice) * 100;
    if (price !== null) {
      currentValue += posValue;
      unrealizedPnl += pnl;
    }

    const row = document.createElement('tr');
    const addCell = (text, className = '') => {
      const cell = document.createElement('td');
      cell.textContent = text;
      if (className) cell.className = className;
      row.appendChild(cell);
      return cell;
    };

    const stockCell = addCell('');
    const symbolText = document.createElement('strong');
    symbolText.textContent = position.symbol;
    const nameText = document.createElement('span');
    nameText.textContent = `${position.name || position.symbol} · ${sector}`;
    stockCell.append(symbolText, nameText);
    addCell(qty.toLocaleString('en-IN', { maximumFractionDigits: 4 }));
    addCell(formatPortfolioCurrency(buyPrice));
    addCell(price === null
      ? (portfolioErrors.has(position.id) ? 'Unavailable' : 'Not refreshed')
      : `${formatPortfolioCurrency(price)}${portfolioErrors.has(position.id) ? ' (stale)' : ''}`);
    addCell(pnl === null ? '--' : `${formatPortfolioCurrency(pnl)} (${pnlPercent >= 0 ? '+' : ''}${pnlPercent.toFixed(2)}%)`, pnl === null ? '' : pnl >= 0 ? 'portfolio-positive' : 'portfolio-negative');
    addCell(formatPortfolioCurrency(buyPrice), 'portfolio-break-even');
    addCell(stopLoss > 0 ? formatPortfolioCurrency(stopLoss) : '--', 'portfolio-model-stop');
    addCell(target1 > 0 || target2 > 0 ? `${target1 > 0 ? formatPortfolioCurrency(target1) : '--'} / ${target2 > 0 ? formatPortfolioCurrency(target2) : '--'}` : '--');

    const statusCell = addCell('');
    if (portfolioErrors.has(position.id)) {
      statusCell.textContent = `${price === null ? 'Quote unavailable' : 'Refresh failed; showing last quote'}: ${portfolioErrors.get(position.id)}`;
      statusCell.classList.add('portfolio-status-error');
    } else if (price === null) {
      statusCell.textContent = 'Awaiting refresh';
    } else {
      const status = price < buyPrice
        ? 'Below break-even'
        : stopLoss > 0 && price <= stopLoss
          ? 'At/below model stop'
          : target1 > 0 && price >= target1
            ? 'Target 1 reached'
            : 'Above break-even';
      statusCell.textContent = `${action} · ${status} · ${freshness}${dq.isCached ? ' (Cached)' : ''}`;
      if (price < buyPrice) statusCell.classList.add('portfolio-status-warning');
    }

    const actionCell = addCell('');
    const analyzeButton = document.createElement('button');
    analyzeButton.type = 'button';
    analyzeButton.className = 'portfolio-action-button';
    analyzeButton.textContent = 'Analyze';
    analyzeButton.addEventListener('click', () => {
      document.getElementById('symbol-search').value = position.symbol;
      switchDashboardTab('analysis');
      loadStock(position.symbol);
    });
    const removeButton = document.createElement('button');
    removeButton.type = 'button';
    removeButton.className = 'portfolio-action-button remove';
    removeButton.textContent = 'Remove';
    removeButton.addEventListener('click', () => removePortfolioPosition(position.id));
    actionCell.append(analyzeButton, removeButton);
    tbody.appendChild(row);
  });

  document.getElementById('portfolio-invested').textContent = formatPortfolioCurrency(invested);
  const pricedCount = portfolioPositions.filter(position => portfolioQuotes.has(position.id)).length;
  document.getElementById('portfolio-current-value').textContent = pricedCount ? formatPortfolioCurrency(currentValue) : '--';
  const pnlElement = document.getElementById('portfolio-pnl');
  pnlElement.textContent = pricedCount ? formatPortfolioCurrency(unrealizedPnl) : '--';
  pnlElement.classList.toggle('portfolio-positive', pricedCount > 0 && unrealizedPnl >= 0);
  pnlElement.classList.toggle('portfolio-negative', pricedCount > 0 && unrealizedPnl < 0);

  // Portfolio Risk Exposure & Sector Exposure summary
  const totalExpValue = pricedCount > 0 ? currentValue : invested;
  const expPct = riskCfg.capital > 0 ? (totalExpValue / riskCfg.capital) * 100 : 0;
  const openRiskPct = riskCfg.capital > 0 ? (openStopRisk / riskCfg.capital) * 100 : 0;
  const expEl = document.getElementById('portfolio-exposure-pct');
  const riskEl = document.getElementById('portfolio-open-risk');
  if (expEl) {
    expEl.textContent = `${expPct.toFixed(1)}% (${portfolioPositions.length}/${riskCfg.maxConcurrentPositions})`;
    expEl.className = expPct > riskCfg.maxPortfolioExposurePercent || portfolioPositions.length > riskCfg.maxConcurrentPositions ? 'portfolio-negative' : '';
  }
  if (riskEl) {
    riskEl.textContent = `${formatPortfolioCurrency(openStopRisk)} (${openRiskPct.toFixed(2)}%)`;
  }

  const sectorBar = document.getElementById('portfolio-sector-exposure');
  if (sectorBar) {
    if (sectorTotals.size === 0) {
      sectorBar.innerHTML = '';
    } else {
      sectorBar.innerHTML = Array.from(sectorTotals.entries()).map(([sector, val]) => {
        const pct = riskCfg.capital > 0 ? (val / riskCfg.capital) * 100 : 0;
        const over = pct > riskCfg.maxSectorExposurePercent;
        return `<span class="sector-exp-pill ${over ? 'over-limit' : ''}">${sector}: ${pct.toFixed(1)}%${over ? ` (Exceeds ${riskCfg.maxSectorExposurePercent}% cap)` : ''}</span>`;
      }).join('');
    }
  }
}

// 1. Initialize Lightweight Chart or Fallback Canvas
function initChart() {
  const container = document.getElementById('candlestick-chart-container');
  if (!container) return;

  container.innerHTML = '';
  if (typeof LightweightCharts === 'undefined') {
    console.warn('LightweightCharts CDN not detected. Initializing Canvas Chart engine.');
    return;
  }

  try {
    chart = LightweightCharts.createChart(container, {
      width: container.clientWidth || 800,
      height: 480,
      layout: {
        background: { color: '#121721' },
        textColor: '#94a3b8',
        fontSize: 12,
        fontFamily: '-apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif'
      },
      grid: {
        vertLines: { color: 'rgba(36, 47, 64, 0.4)' },
        horzLines: { color: 'rgba(36, 47, 64, 0.4)' }
      },
      crosshair: {
        mode: LightweightCharts.CrosshairMode.Normal,
        vertLine: { color: '#38bdf8', width: 1, style: LightweightCharts.LineStyle.Dotted, labelBackgroundColor: '#0284c7' },
        horzLine: { color: '#38bdf8', width: 1, style: LightweightCharts.LineStyle.Dotted, labelBackgroundColor: '#0284c7' }
      },
      rightPriceScale: { borderColor: '#242f40', scaleMargins: { top: 0.1, bottom: 0.25 } },
      timeScale: { borderColor: '#242f40', timeVisible: true, secondsVisible: false }
    });

    candleSeries = chart.addCandlestickSeries({
      upColor: '#10b981',
      downColor: '#ef4444',
      borderVisible: false,
      wickUpColor: '#10b981',
      wickDownColor: '#ef4444'
    });

    volumeSeries = chart.addHistogramSeries({
      priceFormat: { type: 'volume' },
      priceScaleId: '',
      scaleMargins: { top: 0.8, bottom: 0 }
    });

    ema20Series = chart.addLineSeries({ color: '#06b6d4', lineWidth: 2, title: 'EMA 20' });
    ema50Series = chart.addLineSeries({ color: '#f59e0b', lineWidth: 2, title: 'EMA 50' });
    ema200Series = chart.addLineSeries({ color: '#a855f7', lineWidth: 1.5, title: 'EMA 200' });

    window.addEventListener('resize', () => {
      if (chart && container) {
        chart.applyOptions({ width: container.clientWidth });
      }
    });
  } catch (e) {
    console.error('Error creating LightweightChart:', e);
  }
}

// 2. Fetch and render stock
async function loadStock(symbol) {
  currentSymbol = symbol;
  const requestId = ++stockRequestId;
  const regime = currentMarketRegime;
  highlightQuickPill(symbol);

  const priceEl = document.getElementById('stock-price');
  if (priceEl) priceEl.style.opacity = '0.5';
  const verdictEl = document.getElementById('signal-verdict');
  const setupEl = document.getElementById('signal-setup');
  if (verdictEl) verdictEl.textContent = 'ANALYZING...';
  if (setupEl) setupEl.textContent = `Refreshing analysis for ${regime.replace('_', ' ')} market conditions...`;

  try {
    const res = await fetch(`/api/stocks/${encodeURIComponent(symbol)}?range=${currentRange}&regime=${regime}`);
    if (!res.ok) throw new Error('Failed to load stock data');
    const data = await res.json();
    if (requestId !== stockRequestId) return;
    currentStockData = data;
    renderStockData(data);
    if (typeof evaluateAlertsOnAnalysis === 'function') {
      evaluateAlertsOnAnalysis(data);
    }
  } catch (err) {
    if (requestId === stockRequestId) {
      console.error('Error loading stock:', err);
      if (verdictEl) verdictEl.textContent = 'DATA UNAVAILABLE';
      if (setupEl) setupEl.textContent = `Could not refresh analysis: ${err.message}`;
    }
  } finally {
    if (requestId === stockRequestId && priceEl) priceEl.style.opacity = '1';
  }
}

async function loadMarketRegime() {
  try {
    const res = await fetch('/api/market-regime');
    if (!res.ok) return;
    const info = await res.json();
    currentMarketRegimeInfo = info;
    detectedMarketRegime = info.detectedRegime || 'strong_bullish';

    const nameEl = document.getElementById('radar-regime-name');
    const metricsEl = document.getElementById('radar-regime-metrics');
    const descEl = document.getElementById('radar-regime-desc');

    if (nameEl) {
      nameEl.textContent = `${info.displayName} [NIFTY 50: ${info.currentPrice?.toLocaleString('en-IN')} ${info.changePercent >= 0 ? '▲ +' : '▼ '}${info.changePercent?.toFixed(2)}%]`;
      nameEl.style.color = detectedMarketRegime === 'bearish'
        ? 'var(--bearish)'
        : detectedMarketRegime === 'sideways'
          ? 'var(--accent-amber)'
          : 'var(--bullish)';
    }

    if (metricsEl) {
      const vixTxt = info.indiaVix != null ? `India VIX: ${Number(info.indiaVix).toFixed(2)}` : 'India VIX: --';
      const breadthTxt = info.nifty500BreadthPct != null ? `Nifty 500 Breadth: ${Number(info.nifty500BreadthPct).toFixed(0)}%` : 'Breadth: Scanning...';
      const adTxt = info.advanceDeclineRatio != null ? `A/D: ${Number(info.advanceDeclineRatio).toFixed(2)} (${info.advanceCount}↑/${info.declineCount}↓)` : 'A/D: --';
      const scoreTxt = `Regime Score: ${info.regimeScore ?? '--'}/100`;
      metricsEl.textContent = `${vixTxt} · ${breadthTxt} · ${adTxt} · ${scoreTxt}`;
    }

    if (descEl) descEl.textContent = info.summary || '';

    if (!isManualRegimeOverride) {
      currentMarketRegime = detectedMarketRegime;
      highlightRegimeButton(currentMarketRegime);
    }
  } catch (e) {
    console.error('Error fetching market regime:', e);
  }
}

function highlightRegimeButton(regime) {
  document.querySelectorAll('.regime-btn').forEach(btn => btn.classList.remove('active'));
  const map = {
    strong_bullish: 'btn-regime-strong-bull',
    weak_bullish: 'btn-regime-weak-bull',
    sideways: 'btn-regime-sideways',
    bearish: 'btn-regime-bear'
  };
  const targetBtn = document.getElementById(map[regime] || 'btn-regime-strong-bull');
  if (targetBtn) targetBtn.classList.add('active');
}

function switchMarketRegime(regime) {
  isManualRegimeOverride = true;
  currentMarketRegime = regime;
  highlightRegimeButton(regime);
  const pill = document.getElementById('radar-status-pill');
  if (pill) {
    pill.textContent = 'Manual Override Active';
    pill.style.color = '#f59e0b';
    pill.style.borderColor = '#f59e0b';
  }
  loadStock(currentSymbol);
  loadWatchlist();
}

function resetToAutoRegime() {
  isManualRegimeOverride = false;
  currentMarketRegime = detectedMarketRegime;
  highlightRegimeButton(currentMarketRegime);
  const pill = document.getElementById('radar-status-pill');
  if (pill) {
    pill.textContent = 'Auto Applied';
    pill.style.color = '#38bdf8';
    pill.style.borderColor = 'rgba(56,189,248,0.25)';
  }
  loadStock(currentSymbol);
  loadWatchlist();
}

function searchStock() {
  const input = document.getElementById('symbol-search');
  if (input && input.value.trim()) {
    loadStock(input.value.trim());
  }
}

function changeRange(range) {
  currentRange = range;
  document.querySelectorAll('.tf-btn').forEach(btn => {
    btn.classList.toggle('active', btn.textContent.toLowerCase() === range.replace('mo', 'm').toLowerCase());
  });
  loadStock(currentSymbol);
}

// 3. Render stock details and signals
function renderStockData(data) {
  if (!data) return;
  const ind = data.indicators || {};
  const dq = data.dataQuality || {};

  // Hero Section
  document.getElementById('stock-symbol').innerHTML = `${data.displayName} <span class="ticker-tag">${data.exchange || 'NSE'}</span> <span class="cat-pill">${data.marketCategory || 'EQUITY'}</span>`;
  document.getElementById('stock-company-name').textContent = data.companyName || data.displayName;
  document.getElementById('stock-price').textContent = `₹ ${(data.currentPrice || 0).toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;

  const changeEl = document.getElementById('stock-change');
  const isPos = (data.change || 0) >= 0;
  changeEl.className = `price-change ${isPos ? 'positive' : 'negative'}`;
  changeEl.innerHTML = `<span>${isPos ? '▲ +' : '▼ '}${(data.change || 0).toFixed(2)} (${isPos ? '+' : ''}${(data.changePercent || 0).toFixed(2)}%)</span>`;

  // Quote Freshness Badge (explicitly distinguishes Live, Delayed, EndOfDay, SyntheticFallback; never displays cached as Live!)
  const freshness = dq.freshnessStatus || (data.isLiveSource ? 'Live' : 'EndOfDay');
  const freshBadge = document.getElementById('quote-freshness-badge');
  if (freshBadge) {
    freshBadge.textContent = dq.isCached ? `${freshness.toUpperCase()} · CACHED` : freshness.toUpperCase();
    freshBadge.className = `freshness-badge ${freshness === 'Live' && !dq.isCached ? 'live' : freshness === 'Delayed' ? 'delayed' : freshness === 'SyntheticFallback' ? 'fallback' : 'eod'}`;
  }

  const corpBadge = document.getElementById('corp-action-badge');
  if (corpBadge) {
    corpBadge.hidden = !dq.corporateActionsAdjusted;
    if (dq.corporateActionsAdjusted) {
      corpBadge.textContent = `Split/Div Adjusted (${dq.detectedSplitsCount || 0}S/${dq.detectedDividendsCount || 0}D)`;
    }
  }

  const sectorPill = document.getElementById('stock-sector-pill');
  if (sectorPill) sectorPill.textContent = data.sector || 'Equity';

  document.getElementById('range-52w-low').textContent = `₹${(data.fiftyTwoWeekLow || 0).toLocaleString('en-IN')}`;
  document.getElementById('range-52w-high').textContent = `₹${(data.fiftyTwoWeekHigh || 0).toLocaleString('en-IN')}`;
  document.getElementById('day-low').textContent = `₹${(data.dayLow || data.currentPrice || 0).toLocaleString('en-IN')}`;
  document.getElementById('day-high').textContent = `₹${(data.dayHigh || data.currentPrice || 0).toLocaleString('en-IN')}`;

  const total52Range = (data.fiftyTwoWeekHigh || 0) - (data.fiftyTwoWeekLow || 0);
  let progressPct = 50;
  if (total52Range > 0) {
    progressPct = Math.min(100, Math.max(0, (((data.currentPrice || 0) - (data.fiftyTwoWeekLow || 0)) / total52Range) * 100));
  }
  document.getElementById('range-52w-fill').style.width = `${progressPct}%`;
  document.getElementById('range-52w-marker').style.left = `${progressPct}%`;

  const volM = ((data.volume || 0) / 1000000).toFixed(2);
  document.getElementById('stock-volume').textContent = `${volM} M`;

  const volRatio = ind.volumeRatio ?? 1.0;
  const volBadge = document.getElementById('vol-ratio-badge');
  volBadge.textContent = `${volRatio.toFixed(1)}x 20D Avg`;
  volBadge.className = volRatio >= 1.35 ? 'vol-ratio-badge vol-surge' : 'vol-ratio-badge vol-normal';

  document.getElementById('data-source-badge').textContent = `Feed: ${data.dataSourceName || 'Yahoo Finance'}`;
  document.getElementById('last-updated-time').textContent = `Updated: ${new Date().toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit', second: '2-digit' })}`;

  // Indicators Strip
  const rsiVal = ind.rsi14;
  document.getElementById('ind-rsi').textContent = rsiVal != null ? rsiVal.toFixed(1) : '--';

  const macdLine = ind.macdLine;
  const macdHist = ind.macdHistogram;
  document.getElementById('ind-macd').textContent = macdHist != null
    ? `${macdLine?.toFixed(1)} / ${macdHist?.toFixed(1)}`
    : '--';

  document.getElementById('ind-ema20').textContent = ind.ema20 != null ? `₹${ind.ema20.toFixed(1)}` : '--';
  document.getElementById('ind-ema50').textContent = ind.ema50 != null ? `₹${ind.ema50.toFixed(1)}` : '--';
  document.getElementById('ind-atr').textContent = ind.atr14 != null ? `₹${ind.atr14.toFixed(1)}` : '--';

  const trendStr = ind.overallTrend || 'Neutral';
  const trendEl = document.getElementById('ind-trend');
  trendEl.textContent = trendStr;
  trendEl.style.color = (trendStr.includes('Advancing') || trendStr.includes('Markup'))
    ? 'var(--bullish)'
    : (trendStr.includes('Decline') || trendStr.includes('Capitulation'))
      ? 'var(--bearish)'
      : 'var(--accent-amber)';

  // Corporate Events list
  renderCorporateEvents(data.corporateEvents || []);

  try { renderChartData(data); } catch (chartErr) { console.error('Chart rendering error:', chartErr); }
  try { renderTradeSignal(); } catch (signalErr) { console.error('Signal rendering error:', signalErr); }
}

function renderCorporateEvents(events) {
  const container = document.getElementById('corporate-events-list');
  if (!container) return;
  if (!events || events.length === 0) {
    container.innerHTML = '<div class="event-empty">No split or dividend events recorded in this timeframe.</div>';
    return;
  }

  container.innerHTML = events.slice(0, 5).map(ev => {
    const dt = new Date(ev.date).toLocaleDateString('en-IN', { day: '2-digit', month: 'short', year: 'numeric' });
    return `
      <div class="event-row">
        <div><strong>${ev.title}</strong><div style="color:var(--text-dim); font-size:0.68rem;">${ev.details || ''}</div></div>
        <span class="badge-mini">${dt}</span>
      </div>
    `;
  }).join('');
}

// 4. Render Active Trade Signal Card
function renderTradeSignal() {
  if (!currentStockData) return;

  const isSwing = currentTradingMode === 'swing';
  const signal = isSwing ? currentStockData.swingSignal : currentStockData.positionalSignal;
  if (!signal) return;

  const regimeLabels = {
    strong_bullish: '🚀 STRONG BULLISH',
    weak_bullish: '🐂 WEAK BULLISH',
    sideways: '🦀 SIDEWAYS RANGE',
    bearish: '🐻 BEARISH DEFENSIVE'
  };
  document.getElementById('signal-style-label').textContent = `${regimeLabels[currentMarketRegime] || 'MARKET'} | ${isSwing ? 'SWING (3-15D)' : 'POSITIONAL (3-8W)'}`;

  const banner = document.getElementById('signal-banner');
  const verdictEl = document.getElementById('signal-verdict');
  const actionText = signal.action || 'HOLD / NEUTRAL';
  verdictEl.textContent = actionText;
  document.getElementById('signal-setup').textContent = signal.regimeStrategyApplied
    ? `${signal.regimeStrategyApplied}: ${signal.setupType || ''}`
    : (signal.setupType || '');

  banner.className = 'signal-banner';
  if (actionText.includes('STRONG BUY')) banner.classList.add('strong-buy');
  else if (actionText.includes('BUY') || actionText.includes('ACCUMULATE')) banner.classList.add('buy');
  else if (actionText.includes('HOLD') || actionText.includes('NEUTRAL')) banner.classList.add('hold');
  else banner.classList.add('sell');

  const winProb = signal.winProbabilityPercent || 50;
  const evVal = signal.expectedValue ?? 0;
  document.getElementById('win-prob-val').textContent = `${winProb}% Win Est.`;
  document.getElementById('ev-metric').textContent = `${evVal >= 0 ? '+' : ''}${evVal.toFixed(2)}% EV`;
  document.getElementById('risk-grade-badge').textContent = `Grade ${signal.riskGrade || 'B'}`;
  document.getElementById('inst-vol-badge').textContent = signal.institutionalVolumeStatus || 'Normal';

  const algoBadge = document.getElementById('signal-algo-badge');
  if (algoBadge) {
    const ac = currentStockData.algoConfirmation;
    if (ac) {
      algoBadge.hidden = false;
      algoBadge.className = `stat-pill algo-pill ${ac.backtestedAlgoApproved ? 'approved' : 'rejected'}`;
      algoBadge.textContent = ac.backtestedAlgoApproved
        ? `🧬 Algo Approved (${ac.confirmationProbability}% Prob)`
        : `🧬 Algo Unapproved (${ac.confirmationProbability}% Prob)`;
      algoBadge.title = ac.rationale || '';
    } else {
      algoBadge.hidden = true;
    }
  }

  // 100-Point Trade Quality Score
  const qs = signal.qualityScore || {};
  const totalScore = qs.totalScore ?? signal.confidenceScore ?? 50;
  document.getElementById('qs-total').innerHTML = `${totalScore}<span>/100</span>`;
  document.getElementById('qs-rating-label').textContent = qs.ratingLabel || 'Moderate setup';
  document.getElementById('qs-total-bar').style.width = `${totalScore}%`;
  const breakdownEl = document.getElementById('qs-breakdown');
  if (breakdownEl && Array.isArray(qs.breakdown)) {
    breakdownEl.innerHTML = qs.breakdown.map(c => {
      const pct = c.maxScore > 0 ? Math.round((c.score / c.maxScore) * 100) : 0;
      return `
        <div class="qs-comp" title="${c.detail || ''}">
          <div class="qs-comp-top"><span>${c.name}</span><b>${c.score}/${c.maxScore}</b></div>
          <div class="qs-comp-bar"><div class="qs-comp-fill" style="width:${pct}%"></div></div>
        </div>
      `;
    }).join('');
  }

  // Structural Stop Warning
  const warnEl = document.getElementById('structural-risk-warning');
  if (warnEl) {
    warnEl.hidden = !signal.exceedsMaxRiskLimit;
    warnEl.textContent = signal.riskWarning || '';
  }

  // Entry-Zone & No-Chase Matrix
  const ez = signal.entryZone || {};
  document.getElementById('ez-ideal').textContent = `₹${Number(ez.idealEntry ?? signal.suggestedEntry ?? 0).toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
  document.getElementById('ez-range').textContent = `₹${Number(ez.acceptableRangeMin ?? 0).toFixed(1)}–₹${Number(ez.acceptableRangeMax ?? 0).toFixed(1)}`;
  document.getElementById('ez-breakout').textContent = `₹${Number(ez.breakoutEntry ?? 0).toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
  document.getElementById('ez-pullback').textContent = `₹${Number(ez.pullbackEntry ?? 0).toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
  document.getElementById('ez-nochase').textContent = `₹${Number(ez.noChasePrice ?? 0).toLocaleString('en-IN', { minimumFractionDigits: 2 })}${ez.isExtendedAboveNoChase ? ' (EXTENDED!)' : ''}`;
  const ezStatusBadge = document.getElementById('ez-status-badge');
  if (ezStatusBadge) {
    ezStatusBadge.textContent = ez.entryStatus || 'In Zone';
    ezStatusBadge.style.color = ez.isExtendedAboveNoChase ? '#f87171' : '#38bdf8';
  }

  // Stop Loss & Targets
  const slVal = signal.stopLoss || 0;
  const slPct = signal.stopLossPercent || 0;
  const t1Val = signal.target1 || 0;
  const t1Pct = signal.target1Percent || 0;
  const t2Val = signal.target2 || 0;
  const t2Pct = signal.target2Percent || 0;
  const rrr = signal.riskRewardRatio || 1.5;

  document.getElementById('plan-sl').textContent = `₹ ${slVal.toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
  document.getElementById('plan-sl-pct').textContent = `-${slPct.toFixed(2)}% Structural Risk`;
  document.getElementById('plan-t1').textContent = `₹ ${t1Val.toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
  document.getElementById('plan-t1-pct').textContent = `+${t1Pct.toFixed(2)}% Upside`;
  document.getElementById('plan-t2').textContent = `₹ ${t2Val.toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
  document.getElementById('plan-t2-pct').textContent = `+${t2Pct.toFixed(2)}% Upside`;
  document.getElementById('plan-rrr').textContent = `1 : ${rrr.toFixed(1)}`;

  // Multi-Timeframe Confirmation
  const mtf = signal.multiTimeframe;
  const mtfBadge = document.getElementById('mtf-overall-badge');
  const mtfList = document.getElementById('mtf-list');
  if (mtf && mtfList) {
    if (mtfBadge) mtfBadge.textContent = `${mtf.overallAlignment} (${mtf.alignedCount}/${mtf.totalCount})`;
    mtfList.innerHTML = (mtf.timeframes || []).map(tf => {
      const cls = tf.trend === 'Bullish' ? 'mtf-trend-bull' : tf.trend === 'Bearish' ? 'mtf-trend-bear' : 'mtf-trend-side';
      return `
        <div class="mtf-row">
          <div><b>${tf.timeframe}</b> <span style="color:var(--text-dim);">(${tf.role})</span><div style="font-size:0.68rem; color:var(--text-dim);">${tf.summary}</div></div>
          <span class="${cls}">${tf.isAligned ? '✓' : '•'} ${tf.trend}</span>
        </div>
      `;
    }).join('');
  }

  // Checklist
  const checklistContainer = document.getElementById('checklist-items');
  checklistContainer.innerHTML = '';
  for (const [key, passed] of Object.entries(signal.checklist || {})) {
    const item = document.createElement('div');
    item.className = 'check-item';
    item.innerHTML = `<span class="check-icon ${passed ? 'pass' : 'fail'}">${passed ? '✓' : '✗'}</span><span style="color:${passed ? '#f1f5f9' : '#94a3b8'}">${key}</span>`;
    checklistContainer.appendChild(item);
  }

  // Rationales
  const rationaleContainer = document.getElementById('rationale-items');
  rationaleContainer.innerHTML = '';
  (signal.rationales || []).forEach(r => {
    const li = document.createElement('li');
    li.textContent = r;
    rationaleContainer.appendChild(li);
  });

  // Trailing rules
  document.getElementById('trailing-rule-text').innerHTML = `
    <div><b>Exit Management:</b> ${signal.trailingStopGuideline || ''} ${signal.executionAdvice || ''}</div>
    <div style="margin-top:0.3rem; color:#fcd34d;"><b>Guideline:</b> ${signal.positionSizingGuideline || ''}</div>
  `;

  // Update Position Sizing & 5-Question Decision Summary
  if (typeof updatePositionSizingForCurrentSignal === 'function') {
    updatePositionSizingForCurrentSignal();
  }

  updateChartPriceLines(signal);
}

// 5. Update Candlestick Chart
function renderChartData(data) {
  const container = document.getElementById('candlestick-chart-container');
  if (!container) return;

  const rawQuotes = data.quotes || [];
  if (rawQuotes.length === 0) return;

  const seenDates = new Set();
  const cleanQuotes = [];

  rawQuotes.forEach(q => {
    if (!q || !q.date) return;
    const dateStr = q.date.split('T')[0];
    if (seenDates.has(dateStr)) return;
    seenDates.add(dateStr);

    cleanQuotes.push({
      dateStr,
      timeVal: new Date(q.date).getTime(),
      open: parseFloat(q.open || q.close),
      high: parseFloat(q.high || q.close),
      low: parseFloat(q.low || q.close),
      close: parseFloat(q.close),
      volume: parseInt(q.volume || 0)
    });
  });

  cleanQuotes.sort((a, b) => a.timeVal - b.timeVal);

  if (typeof LightweightCharts !== 'undefined' && chart && candleSeries) {
    const candleData = [];
    const volumeData = [];
    const closes = [];

    cleanQuotes.forEach(q => {
      candleData.push({ time: q.dateStr, open: q.open, high: q.high, low: q.low, close: q.close });
      const isUp = q.close >= q.open;
      volumeData.push({ time: q.dateStr, value: q.volume, color: isUp ? 'rgba(16, 185, 129, 0.45)' : 'rgba(239, 68, 68, 0.45)' });
      closes.push({ time: q.dateStr, close: q.close });
    });

    try {
      candleSeries.setData(candleData);
      volumeSeries.setData(volumeData);
      if (ema20Series) ema20Series.setData(computeEmaSeries(closes, 20));
      if (ema50Series) ema50Series.setData(computeEmaSeries(closes, 50));
      if (ema200Series) ema200Series.setData(computeEmaSeries(closes, 200));
      chart.timeScale().fitContent();
      return;
    } catch (e) {
      console.warn('LightweightCharts setData error, falling back to Canvas:', e);
    }
  }

  renderCanvasChart(container, cleanQuotes);
}

function renderCanvasChart(container, quotes) {
  container.innerHTML = '';
  const canvas = document.createElement('canvas');
  canvas.width = container.clientWidth || 800;
  canvas.height = 480;
  container.appendChild(canvas);

  const ctx = canvas.getContext('2d');
  const w = canvas.width;
  const h = canvas.height;
  ctx.fillStyle = '#121721';
  ctx.fillRect(0, 0, w, h);
  if (quotes.length < 2) return;

  const minPrice = Math.min(...quotes.map(q => q.low)) * 0.98;
  const maxPrice = Math.max(...quotes.map(q => q.high)) * 1.02;
  const priceRange = maxPrice - minPrice;
  const chartBottom = h - 60;
  const chartTop = 30;
  const chartHeight = chartBottom - chartTop;
  const barWidth = Math.max(3, (w - 80) / quotes.length);

  ctx.strokeStyle = 'rgba(36, 47, 64, 0.5)';
  ctx.lineWidth = 1;
  for (let i = 1; i <= 5; i++) {
    const y = chartTop + (chartHeight * i) / 5;
    ctx.beginPath();
    ctx.moveTo(40, y);
    ctx.lineTo(w - 20, y);
    ctx.stroke();

    const priceLabel = (maxPrice - (priceRange * i) / 5).toFixed(1);
    ctx.fillStyle = '#64748b';
    ctx.font = '10px monospace';
    ctx.fillText(`₹${priceLabel}`, w - 65, y - 4);
  }

  quotes.forEach((q, idx) => {
    const x = 50 + idx * barWidth;
    const yOpen = chartTop + chartHeight * (1 - (q.open - minPrice) / priceRange);
    const yClose = chartTop + chartHeight * (1 - (q.close - minPrice) / priceRange);
    const yHigh = chartTop + chartHeight * (1 - (q.high - minPrice) / priceRange);
    const yLow = chartTop + chartHeight * (1 - (q.low - minPrice) / priceRange);
    const isBull = q.close >= q.open;
    ctx.strokeStyle = isBull ? '#10b981' : '#ef4444';
    ctx.fillStyle = isBull ? '#10b981' : '#ef4444';
    ctx.beginPath();
    ctx.moveTo(x + barWidth / 2, yHigh);
    ctx.lineTo(x + barWidth / 2, yLow);
    ctx.stroke();
    ctx.fillRect(x + 1, Math.min(yOpen, yClose), barWidth - 2, Math.max(2, Math.abs(yClose - yOpen)));
  });
}

function computeEmaSeries(closes, period) {
  if (closes.length < period) return [];
  const k = 2 / (period + 1);
  let ema = 0;
  for (let i = 0; i < period; i++) ema += closes[i].close;
  ema /= period;

  const result = [{ time: closes[period - 1].time, value: parseFloat(ema.toFixed(2)) }];
  for (let i = period; i < closes.length; i++) {
    ema = (closes[i].close - ema) * k + ema;
    result.push({ time: closes[i].time, value: parseFloat(ema.toFixed(2)) });
  }
  return result;
}

function updateChartPriceLines(signal) {
  if (!candleSeries) return;

  priceLines.forEach(line => {
    try { candleSeries.removePriceLine(line); } catch (e) {}
  });
  priceLines = [];

  const entry = signal.suggestedEntry || 0;
  const noChase = signal.entryZone?.noChasePrice || 0;
  const sl = signal.stopLoss || 0;
  const t1 = signal.target1 || 0;
  const t2 = signal.target2 || 0;

  if (entry > 0) {
    priceLines.push(candleSeries.createPriceLine({ price: entry, color: '#3b82f6', lineWidth: 2, lineStyle: LightweightCharts.LineStyle.Dotted, axisLabelVisible: true, title: 'IDEAL ENTRY' }));
  }
  if (noChase > 0 && noChase !== entry) {
    priceLines.push(candleSeries.createPriceLine({ price: noChase, color: '#38bdf8', lineWidth: 1, lineStyle: LightweightCharts.LineStyle.SparseDotted, axisLabelVisible: true, title: 'NO CHASE' }));
  }
  if (sl > 0) {
    priceLines.push(candleSeries.createPriceLine({ price: sl, color: '#ef4444', lineWidth: 2, lineStyle: LightweightCharts.LineStyle.Dashed, axisLabelVisible: true, title: 'STOP LOSS' }));
  }
  if (t1 > 0) {
    priceLines.push(candleSeries.createPriceLine({ price: t1, color: '#10b981', lineWidth: 2, lineStyle: LightweightCharts.LineStyle.Solid, axisLabelVisible: true, title: 'TARGET 1' }));
  }
  if (t2 > 0) {
    priceLines.push(candleSeries.createPriceLine({ price: t2, color: '#f59e0b', lineWidth: 1.5, lineStyle: LightweightCharts.LineStyle.Solid, axisLabelVisible: true, title: 'TARGET 2' }));
  }
}

function switchTradingMode(mode) {
  currentTradingMode = mode;
  document.getElementById('btn-mode-swing').classList.toggle('active', mode === 'swing');
  document.getElementById('btn-mode-positional').classList.toggle('active', mode === 'positional');
  renderTradeSignal();
}

// 8. Watchlist Scanner Table
async function loadWatchlist() {
  if (scannerPollTimer !== null) {
    clearTimeout(scannerPollTimer);
    scannerPollTimer = null;
  }
  const requestId = ++watchlistRequestId;
  const regime = currentMarketRegime;

  try {
    const res = await fetch(`/api/watchlist?regime=${regime}`);
    if (!res.ok) throw new Error('Watchlist load error');
    const list = await res.json();
    if (requestId !== watchlistRequestId) return;
    const statusRes = await fetch(`/api/watchlist/status?regime=${regime}`);
    if (!statusRes.ok) throw new Error('Watchlist scan status load error');
    const status = await statusRes.json();
    if (requestId !== watchlistRequestId) return;

    watchlistData = list;
    scannerIsComplete = status.isComplete;
    const scopeNote = document.getElementById('scanner-scope-note');
    if (scopeNote) {
      scopeNote.textContent = status.isScanning
        ? `Nifty 500 scan: ${status.processedSymbols} of ${status.totalSymbols} processed (${status.analyzedSymbols} analyzed).`
        : `Nifty 500 scan complete: ${status.analyzedSymbols} analyzed${status.failedSymbols ? `, ${status.failedSymbols} unavailable` : ''}.`;
    }
    applyScannerFilter();

    if (status.isScanning) {
      scannerPollTimer = setTimeout(() => loadWatchlist(), 2500);
    } else {
      loadMarketRegime(); // Update breadth & sector leaders once scan completes
      if (typeof loadUniverseAlgoOptimization === 'function') {
        loadUniverseAlgoOptimization();
      }
    }
  } catch (err) {
    if (requestId === watchlistRequestId) {
      console.error('Error loading watchlist:', err);
      const scopeNote = document.getElementById('scanner-scope-note');
      if (scopeNote) scopeNote.textContent = `Scanner unavailable: ${err.message}`;
    }
  }
}

function renderScannerTable(items) {
  const tbody = document.getElementById('scanner-tbody');
  if (!tbody) return;

  if (!items || items.length === 0) {
    tbody.innerHTML = '<tr><td colspan="13" style="text-align:center; padding:1.5rem; color:#94a3b8;">No stocks matching the selected quantitative criteria.</td></tr>';
    return;
  }

  tbody.innerHTML = items.map(s => {
    const price = s.price || 0;
    const chgPct = s.changePercent || 0;
    const isPos = chgPct >= 0;
    const volRatio = getScannerVolumeRatio(s);
    const volSurge = volRatio >= 1.35;
    const isAnalyzed = typeof s.isAnalyzed === 'boolean' ? s.isAnalyzed : true;
    const swingAction = isAnalyzed ? (s.swingAction || 'HOLD') : (scannerIsComplete ? 'UNAVAILABLE' : 'SCANNING');
    const posAction = isAnalyzed ? (s.positionalAction || 'HOLD') : (scannerIsComplete ? 'UNAVAILABLE' : 'SCANNING');
    const swingBadgeClass = getBadgeClass(swingAction);
    const posBadgeClass = getBadgeClass(posAction);
    const rsi = s.rsi || 50;
    const qScore = s.tradeQualityScore || 0;
    const qLabel = s.qualityLabel || '';
    const category = s.category || 'EQUITY';
    const algoStatus = s.algoApprovalStatus || 'PENDING';
    const algoApproved = Boolean(s.backtestedAlgoApproved);
    const algoProb = Number(s.algoConfirmationProbability || 0);
    const algoRet = Number(s.algoBacktestReturnPct || 0);
    const algoBadgeClass = algoApproved ? 'strong-buy' : (algoStatus === 'PENDING' ? 'hold' : 'sell');
    const algoLabel = algoApproved ? '✓ APPROVED' : (algoStatus === 'PENDING' ? 'PENDING' : '✗ NOT APPROVED');

    return `
      <tr onclick="loadStock('${s.symbol}')">
        <td>
          <div class="tbl-symbol">${s.displayName} <span class="badge-mini">${category}</span></div>
          <div class="tbl-name">${s.name}</div>
        </td>
        <td><span style="color:#94a3b8; font-size:0.75rem;">${s.sector}</span></td>
        <td style="font-weight:700;">${isAnalyzed ? `₹${price.toLocaleString('en-IN', { minimumFractionDigits: 2 })}` : '--'}</td>
        <td style="font-weight:700; color:${isPos ? 'var(--bullish)' : 'var(--bearish)'};">${isAnalyzed ? `${isPos ? '+' : ''}${chgPct.toFixed(2)}%` : '--'}</td>
        <td>
          <span style="font-weight:700; color:${volSurge ? 'var(--bullish)' : 'inherit'};">${isAnalyzed ? `${volRatio.toFixed(1)}x` : '--'}</span>
          ${isAnalyzed && volSurge ? '<span style="font-size:0.68rem; margin-left:3px;">🔥</span>' : ''}
        </td>
        <td style="font-weight:600; color:${rsi >= 68 ? 'var(--accent-amber)' : rsi <= 36 ? '#38bdf8' : 'inherit'};">${isAnalyzed ? rsi.toFixed(1) : '--'}</td>
        <td>
          <div style="font-weight:800; color:${qScore >= 75 ? 'var(--bullish)' : (qScore >= 60 ? '#38bdf8' : 'var(--bearish)')};">${isAnalyzed ? `${qScore}/100` : '--'}</div>
          <div style="font-size:0.65rem; color:#64748b;">${isAnalyzed ? qLabel : ''}</div>
        </td>
        <td><span class="tbl-badge ${swingBadgeClass}">${swingAction}</span></td>
        <td><span class="tbl-badge ${posBadgeClass}">${posAction}</span></td>
        <td>
          <span class="tbl-badge ${algoBadgeClass}">${algoLabel}</span>
          ${algoStatus !== 'PENDING' ? `<div style="font-size:0.65rem; color:#94a3b8; margin-top:2px;">${algoProb}% Prob · ${algoRet >= 0 ? '+' : ''}${algoRet.toFixed(1)}% BT${s.algoEntryTriggeredNow ? ' · Active' : ''}</div>` : ''}
        </td>
        <td style="color:var(--bullish); font-weight:700;">${isAnalyzed ? `₹${(s.target1 || 0).toFixed(1)}` : '--'}</td>
        <td style="color:var(--bearish); font-weight:600;">${isAnalyzed ? `₹${(s.stopLoss || 0).toFixed(1)}` : '--'}</td>
        <td><button class="btn-table-action" onclick="event.stopPropagation(); loadStock('${s.symbol}')">Analyze</button></td>
      </tr>
    `;
  }).join('');
}

function getBadgeClass(action) {
  if (!action) return 'hold';
  if (action.includes('STRONG BUY')) return 'strong-buy';
  if (action.includes('BUY')) return 'buy';
  if (action.includes('ACCUMULATE')) return 'accumulate';
  if (action.includes('SELL') || action.includes('AVOID') || action.includes('CASH')) return 'sell';
  return 'hold';
}

function setScannerFilter(filterType, element) {
  activeCategoryFilter = filterType;
  scannerPage = 1;
  document.querySelectorAll('.f-pill').forEach(p => p.classList.remove('active'));
  if (element) element.classList.add('active');
  applyScannerFilter();
}

function applyScannerFilter() {
  let filtered = [...(watchlistData || [])];

  if (activeCategoryFilter === 'nifty50') {
    filtered = filtered.filter(s => s.category === 'NIFTY 50');
  } else if (activeCategoryFilter === 'midcap') {
    filtered = filtered.filter(s => s.category === 'MID CAP');
  } else if (activeCategoryFilter === 'penny') {
    filtered = filtered.filter(s => s.category === 'PENNY / SMALL');
  } else if (activeCategoryFilter === 'algo') {
    filtered = filtered.filter(s => Boolean(s.backtestedAlgoApproved));
  } else if (activeCategoryFilter === 'quality75') {
    filtered = filtered.filter(s => (s.tradeQualityScore || 0) >= 75);
  } else if (activeCategoryFilter === 'highprob') {
    filtered = filtered.filter(s => (s.winProbability || 0) >= 68);
  } else if (activeCategoryFilter === 'volume') {
    filtered = filtered.filter(s => (s.volumeRatio || 0) >= 1.3);
  }

  filtered = filtered.filter(stock =>
    ['swingAction', 'positionalAction'].every(key =>
      scannerSignalFilters[key] === 'all' ||
      getScannerSignalCategory(stock, key) === scannerSignalFilters[key]));

  if (algoApprovalFilter !== 'all') {
    filtered = filtered.filter(stock => {
      const status = (stock.algoApprovalStatus || 'PENDING').toUpperCase();
      if (algoApprovalFilter === 'approved') return Boolean(stock.backtestedAlgoApproved);
      if (algoApprovalFilter === 'not-approved') return !stock.backtestedAlgoApproved && status !== 'PENDING';
      if (algoApprovalFilter === 'pending') return status === 'PENDING';
      return true;
    });
  }

  if (scannerVolumeSortDirection !== 'none') {
    const direction = scannerVolumeSortDirection === 'asc' ? 1 : -1;
    filtered.sort((left, right) => {
      const leftAnalyzed = typeof left.isAnalyzed === 'boolean' ? left.isAnalyzed : true;
      const rightAnalyzed = typeof right.isAnalyzed === 'boolean' ? right.isAnalyzed : true;
      if (leftAnalyzed !== rightAnalyzed) return leftAnalyzed ? -1 : 1;
      const ratioDifference = getScannerVolumeRatio(left) - getScannerVolumeRatio(right);
      if (ratioDifference !== 0) return ratioDifference * direction;
      return String(left.symbol || '').localeCompare(String(right.symbol || ''));
    });
  }

  const pageCount = Math.max(1, Math.ceil(filtered.length / scannerPageSize));
  scannerPage = Math.min(scannerPage, pageCount);
  const startIndex = (scannerPage - 1) * scannerPageSize;
  renderScannerTable(filtered.slice(startIndex, startIndex + scannerPageSize));
  updateScannerPagination(filtered.length);
}

function getScannerVolumeRatio(stock) {
  const ratio = stock.volumeRatio ?? stock.VolumeRatio;
  return Number.isFinite(Number(ratio)) ? Number(ratio) : 0;
}

function toggleVolumeMultiplierSort() {
  scannerVolumeSortDirection = scannerVolumeSortDirection === 'desc' ? 'asc' : 'desc';
  const header = document.getElementById('volume-multiplier-header');
  const button = document.getElementById('volume-multiplier-sort');
  const indicator = document.getElementById('volume-multiplier-sort-indicator');
  const isAscending = scannerVolumeSortDirection === 'asc';
  header.setAttribute('aria-sort', isAscending ? 'ascending' : 'descending');
  button.setAttribute('aria-label', `Sort by volume multiplier, currently ${scannerVolumeSortDirection === 'asc' ? 'ascending' : 'descending'}`);
  indicator.textContent = isAscending ? '↑' : '↓';
  scannerPage = 1;
  applyScannerFilter();
}

function getScannerSignalCategory(stock, key) {
  const isAnalyzed = typeof stock.isAnalyzed === 'boolean' ? stock.isAnalyzed : true;
  if (!isAnalyzed) return scannerIsComplete ? 'unavailable' : 'scanning';

  const action = String(stock[key] || '').toUpperCase();
  if (action.includes('STRONG BUY')) return 'strong-buy';
  if (action.includes('BUY')) return 'buy';
  if (action.includes('ACCUMULATE')) return 'accumulate';
  if (action.includes('SELL') || action.includes('AVOID') || action.includes('CASH')) return 'sell';
  return 'hold';
}

function setScannerSignalFilter(key, value) {
  const validFilters = ['all', 'strong-buy', 'buy', 'accumulate', 'hold', 'sell', 'scanning', 'unavailable'];
  if (!Object.prototype.hasOwnProperty.call(scannerSignalFilters, key) || !validFilters.includes(value)) return;
  scannerSignalFilters[key] = value;
  scannerPage = 1;
  applyScannerFilter();
}

function setAlgoApprovalFilter(value) {
  const valid = ['all', 'approved', 'not-approved', 'pending'];
  if (!valid.includes(value)) return;
  algoApprovalFilter = value;
  scannerPage = 1;
  applyScannerFilter();
}

function updateScannerPagination(totalItems) {
  const summary = document.getElementById('scanner-results-summary');
  const pageStatus = document.getElementById('scanner-page-status');
  const previousButton = document.getElementById('scanner-previous-page');
  const nextButton = document.getElementById('scanner-next-page');
  const pageCount = Math.max(1, Math.ceil(totalItems / scannerPageSize));
  const firstItem = totalItems === 0 ? 0 : (scannerPage - 1) * scannerPageSize + 1;
  const lastItem = Math.min(scannerPage * scannerPageSize, totalItems);

  if (summary) summary.textContent = `Showing ${firstItem}-${lastItem} of ${totalItems} matching stocks`;
  if (pageStatus) pageStatus.textContent = `Page ${scannerPage} of ${pageCount}`;
  if (previousButton) previousButton.disabled = scannerPage <= 1;
  if (nextButton) nextButton.disabled = scannerPage >= pageCount;
}

function setScannerPageSize(value) {
  const pageSize = Number(value);
  if (![10, 25, 50, 100].includes(pageSize)) return;
  scannerPageSize = pageSize;
  scannerPage = 1;
  applyScannerFilter();
}

function changeScannerPage(offset) {
  scannerPage += offset;
  applyScannerFilter();
}

function highlightQuickPill(symbol) {
  const clean = symbol.replace('.NS', '').replace('.BO', '');
  document.querySelectorAll('.quick-pill').forEach(pill => {
    pill.classList.toggle('active', pill.textContent.trim().toUpperCase().includes(clean.toUpperCase()));
  });
}

async function loadMarketStatus() {
  try {
    const res = await fetch('/api/market-status');
    if (!res.ok) return;
    const status = await res.json();

    const dot = document.getElementById('market-status-dot');
    const text = document.getElementById('market-status-text');
    const sub = document.getElementById('market-status-sub');

    if (dot && text && sub) {
      if (status.isOpen) {
        dot.className = 'status-dot';
        text.textContent = 'NSE LIVE (MARKET OPEN)';
        sub.textContent = `${status.currentIstTime} IST`;
      } else {
        dot.className = 'status-dot closed';
        text.textContent = 'NSE CLOSED';
        sub.textContent = `${status.currentIstTime} IST`;
      }
    }
  } catch (err) {
    console.error('Error fetching market status:', err);
  }
}
