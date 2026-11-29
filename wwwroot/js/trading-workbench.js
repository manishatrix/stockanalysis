// BharatStock AI Trading Decision-Support Workbench
// Handles: Capital & Risk Settings, Position Sizing, Historical Backtesting, Paper Trading & Journal, Sector Strength & Alerts

const RISK_SETTINGS_KEY = 'bharatstock-risk-settings-v1';
const PAPER_TRADES_KEY = 'bharatstock-paper-trades-v1';
const JOURNAL_KEY = 'bharatstock-journal-v1';
const ALERTS_KEY = 'bharatstock-alerts-v1';

let lastComputedSizing = null;
let paperTrades = [];
let journalEntries = [];
let alertRules = [];
let activeRiskSettings = {
  capital: 500000,
  riskPerTradePercent: 1.0,
  maxPortfolioExposurePercent: 80,
  maxSectorExposurePercent: 25,
  maxConcurrentPositions: 10
};

function initWorkbenchState() {
  const cfg = getRiskSettings();
  setInputVal('rs-capital', cfg.capital);
  setInputVal('rs-risk-pct', cfg.riskPerTradePercent);
  setInputVal('rs-max-port', cfg.maxPortfolioExposurePercent);
  setInputVal('rs-max-sector', cfg.maxSectorExposurePercent);
  setInputVal('rs-max-pos', cfg.maxConcurrentPositions);

  paperTrades = [];
  journalEntries = [];
  alertRules = [];

  renderPaperAndJournal();
  renderAlerts();
}

function applyWorkbenchProfileData(profile) {
  const rs = profile?.riskSettings || {};
  activeRiskSettings = {
    capital: Math.max(10000, Number(rs.capital) || 500000),
    riskPerTradePercent: Math.min(10, Math.max(0.1, Number(rs.riskPerTradePercent) || 1.0)),
    maxPortfolioExposurePercent: Math.min(100, Math.max(5, Number(rs.maxPortfolioExposurePercent) || 80)),
    maxSectorExposurePercent: Math.min(100, Math.max(5, Number(rs.maxSectorExposurePercent) || 25)),
    maxConcurrentPositions: Math.max(1, Number(rs.maxConcurrentPositions) || 10)
  };
  setInputVal('rs-capital', activeRiskSettings.capital);
  setInputVal('rs-risk-pct', activeRiskSettings.riskPerTradePercent);
  setInputVal('rs-max-port', activeRiskSettings.maxPortfolioExposurePercent);
  setInputVal('rs-max-sector', activeRiskSettings.maxSectorExposurePercent);
  setInputVal('rs-max-pos', activeRiskSettings.maxConcurrentPositions);

  paperTrades = Array.isArray(profile?.paperTrades) ? [...profile.paperTrades] : [];
  journalEntries = Array.isArray(profile?.journalEntries) ? [...profile.journalEntries] : [];
  alertRules = Array.isArray(profile?.alerts) ? [...profile.alerts] : [];

  renderPaperAndJournal();
  renderAlerts();
  if (typeof updatePositionSizingForCurrentSignal === 'function') {
    updatePositionSizingForCurrentSignal();
  }
}

function loadJsonArray(key) {
  try {
    const raw = localStorage.getItem(key);
    const parsed = raw ? JSON.parse(raw) : [];
    return Array.isArray(parsed) ? parsed : [];
  } catch {
    return [];
  }
}

function saveJsonArray(key, data) {
  if (typeof activeUserProfile !== 'undefined' && activeUserProfile && activeUserProfile.userId && typeof persistActiveUserProfileToServer === 'function') {
    persistActiveUserProfileToServer();
    return;
  }
  try {
    localStorage.setItem(key, JSON.stringify(data));
  } catch (e) {
    console.error(`Failed saving ${key}:`, e);
  }
}

function setInputVal(id, val) {
  const el = document.getElementById(id);
  if (el) el.value = String(val);
}

// ---------- 1. Capital & Risk Settings + Position Sizing ----------

function getRiskSettings() {
  return { ...activeRiskSettings };
}

function saveRiskSettings(event) {
  event.preventDefault();
  activeRiskSettings = {
    capital: Math.max(10000, Number(document.getElementById('rs-capital').value) || 500000),
    riskPerTradePercent: Math.min(10, Math.max(0.1, Number(document.getElementById('rs-risk-pct').value) || 1.0)),
    maxPortfolioExposurePercent: Math.min(100, Math.max(5, Number(document.getElementById('rs-max-port').value) || 80)),
    maxSectorExposurePercent: Math.min(100, Math.max(5, Number(document.getElementById('rs-max-sector').value) || 25)),
    maxConcurrentPositions: Math.max(1, Number(document.getElementById('rs-max-pos').value) || 10)
  };
  if (typeof persistActiveUserProfileToServer === 'function' && typeof activeUserProfile !== 'undefined' && activeUserProfile) {
    persistActiveUserProfileToServer();
  } else {
    localStorage.setItem(RISK_SETTINGS_KEY, JSON.stringify(activeRiskSettings));
  }
  renderPortfolio();
  updatePositionSizingForCurrentSignal();
  const notice = document.getElementById('portfolio-notice');
  if (notice) notice.textContent = 'Capital & risk management rules saved to server profile.';
}

async function updatePositionSizingForCurrentSignal() {
  if (!currentStockData) return;
  const signal = currentTradingMode === 'swing' ? currentStockData.swingSignal : currentStockData.positionalSignal;
  if (!signal) return;

  const cfg = getRiskSettings();
  const entryPrice = Number(signal.suggestedEntry || currentStockData.currentPrice || 0);
  const stopLossPrice = Number(signal.stopLoss || 0);

  let currentPortExp = 0;
  let currentSectorExp = 0;
  const targetSector = currentStockData.sector || '';

  (portfolioPositions || []).forEach(pos => {
    const q = portfolioQuotes.get(pos.id);
    const px = q ? Number(q.currentPrice || pos.buyPrice) : Number(pos.buyPrice);
    const val = px * Number(pos.quantity);
    currentPortExp += val;
    const posSector = q?.sector || pos.sector || '';
    if (targetSector && posSector && posSector.toLowerCase() === targetSector.toLowerCase()) {
      currentSectorExp += val;
    }
  });

  try {
    const res = await fetch('/api/position-size', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        capital: cfg.capital,
        riskPerTradePercent: cfg.riskPerTradePercent,
        maxPortfolioExposurePercent: cfg.maxPortfolioExposurePercent,
        maxSectorExposurePercent: cfg.maxSectorExposurePercent,
        maxConcurrentPositions: cfg.maxConcurrentPositions,
        entryPrice,
        stopLossPrice,
        currentPortfolioExposureValue: currentPortExp,
        currentSectorExposureValue: currentSectorExp,
        currentOpenPositions: (portfolioPositions || []).length
      })
    });
    if (!res.ok) return;
    const sizing = await res.json();
    lastComputedSizing = sizing;

    document.getElementById('ps-qty').textContent = `${sizing.recommendedQuantity} shares`;
    document.getElementById('ps-value').textContent = `₹${Number(sizing.positionValue || 0).toLocaleString('en-IN')}`;
    document.getElementById('ps-risk-amt').textContent = `₹${Number(sizing.actualRiskAmount || 0).toLocaleString('en-IN')} (${Number(sizing.actualRiskPercent || 0).toFixed(2)}%)`;
    document.getElementById('ps-alloc').textContent = `${Number(sizing.portfolioAllocationPercent || 0).toFixed(1)}%`;
    document.getElementById('ps-guidance').textContent = sizing.guidance || '';

    updateFiveQuestionDecisionStrip(currentStockData, signal, sizing);
  } catch (e) {
    console.error('Position sizing calculation failed:', e);
  }
}

function updateFiveQuestionDecisionStrip(stock, signal, sizing) {
  const qs = signal.qualityScore || {};
  const total = qs.totalScore ?? signal.confidenceScore ?? 0;
  const ez = signal.entryZone || {};
  const regimeMap = {
    strong_bullish: 'Yes — Strong Bullish',
    weak_bullish: 'Selective — Weak Bull',
    sideways: 'Range Only — Sideways',
    bearish: 'No — Bearish Caution'
  };

  const elWorth = document.getElementById('ds-worth');
  const elMarket = document.getElementById('ds-market');
  const elEntry = document.getElementById('ds-entry');
  const elCap = document.getElementById('ds-capital');
  const elExit = document.getElementById('ds-exit');

  if (elWorth) elWorth.textContent = `${signal.action} · ${total}/100 (${qs.ratingLabel || 'Setup'})`;
  if (elMarket) elMarket.textContent = regimeMap[currentMarketRegime] || currentMarketRegime;
  if (elEntry) elEntry.textContent = ez.isExtendedAboveNoChase
    ? `Wait Pullback ₹${Number(ez.pullbackEntry || 0).toFixed(1)} (Extended)`
    : `₹${Number(ez.acceptableRangeMin || 0).toFixed(1)}–₹${Number(ez.acceptableRangeMax || 0).toFixed(1)}`;
  if (elCap) elCap.textContent = `${sizing.recommendedQuantity} sh · Risk ₹${Number(sizing.actualRiskAmount || 0).toLocaleString('en-IN')}`;
  if (elExit) elExit.textContent = `SL ₹${Number(signal.stopLoss || 0).toFixed(1)} · T1 ₹${Number(signal.target1 || 0).toFixed(1)} (1:${Number(signal.riskRewardRatio || 0).toFixed(1)})`;
}

// ---------- 2. Historical Backtesting ----------

function runBacktestForCurrentStock() {
  if (!currentStockData) return;
  document.getElementById('bt-symbol').value = currentStockData.symbol;
  document.getElementById('bt-strategy').value = currentTradingMode;
  const cfg = getRiskSettings();
  document.getElementById('bt-capital').value = cfg.capital;
  document.getElementById('bt-risk').value = cfg.riskPerTradePercent;
  switchDashboardTab('backtest');
  runBacktest();
}

async function runBacktest(event) {
  if (event) event.preventDefault();
  const btn = document.getElementById('bt-run-btn');
  const banner = document.getElementById('bt-status-banner');
  const resultsWrap = document.getElementById('bt-results');

  const payload = {
    symbol: document.getElementById('bt-symbol').value.trim() || 'RELIANCE.NS',
    strategy: document.getElementById('bt-strategy').value,
    range: document.getElementById('bt-range').value,
    initialCapital: Number(document.getElementById('bt-capital').value) || 500000,
    riskPerTradePercent: Number(document.getElementById('bt-risk').value) || 1.0,
    brokerageAndTaxesPercent: Number(document.getElementById('bt-costs').value) || 0.15,
    slippagePercent: Number(document.getElementById('bt-slippage').value) || 0.10,
    minQualityScore: Number(document.getElementById('bt-min-score').value) || 60,
    useDynamicRegime: true
  };

  btn.disabled = true;
  banner.textContent = `Running walk-forward ${payload.strategy} backtest for ${payload.symbol} (${payload.range})...`;

  try {
    const res = await fetch('/api/backtest', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    if (!res.ok) throw new Error(`Backtest request failed (${res.status}).`);
    const bt = await res.json();
    renderBacktestResult(bt);
    resultsWrap.hidden = false;
    banner.textContent = `Completed ${bt.strategy.toUpperCase()} backtest for ${bt.symbol} (${bt.startDate} to ${bt.endDate}, ${bt.barsEvaluated} bars evaluated).`;
  } catch (err) {
    console.error('Backtest failed:', err);
    banner.textContent = `Backtest failed: ${err.message}`;
  } finally {
    btn.disabled = false;
  }
}

function renderBacktestResult(bt) {
  const netRetEl = document.getElementById('bt-net-return');
  netRetEl.textContent = `₹${Number(bt.totalNetPnl).toLocaleString('en-IN')} (${bt.totalReturnPercent >= 0 ? '+' : ''}${bt.totalReturnPercent}%)`;
  netRetEl.className = bt.totalNetPnl >= 0 ? 'portfolio-positive' : 'portfolio-negative';

  document.getElementById('bt-win-rate').textContent = `${bt.winRatePercent}% (${bt.winningTrades}W / ${bt.losingTrades}L)`;
  document.getElementById('bt-profit-factor').textContent = `${bt.profitFactor}`;
  document.getElementById('bt-max-dd').textContent = `-${bt.maxDrawdownPercent}% (₹${Number(bt.maxDrawdownAmount).toLocaleString('en-IN')})`;
  document.getElementById('bt-expectancy').textContent = `${bt.expectancyR >= 0 ? '+' : ''}${bt.expectancyR}R (${bt.expectancyPercent >= 0 ? '+' : ''}${bt.expectancyPercent}%)`;
  document.getElementById('bt-avg-wl').textContent = `+${bt.avgWinPercent}% / ${bt.avgLossPercent}%`;
  document.getElementById('bt-trades-count').textContent = `${bt.totalTrades} (${bt.avgHoldingDays}d avg)`;
  document.getElementById('bt-costs-total').textContent = `₹${Number(bt.totalCostsAndSlippage).toLocaleString('en-IN')}`;

  // Methodology notes
  const notesEl = document.getElementById('bt-methodology-notes');
  if (notesEl) {
    notesEl.innerHTML = `<strong>Validation &amp; Execution Assumptions:</strong> ${(bt.methodologyNotes || []).join(' • ')}`;
  }

  // R-Multiple Distribution Bars
  const rrEl = document.getElementById('bt-rr-distribution');
  if (rrEl) {
    const buckets = bt.riskRewardDistribution || [];
    const maxCount = Math.max(1, ...buckets.map(b => b.count));
    rrEl.innerHTML = buckets.map(b => {
      const pct = Math.round((b.count / maxCount) * 100);
      return `
        <div class="bt-rr-row">
          <span>${b.label}</span>
          <div class="bt-rr-track"><div class="bt-rr-fill" style="width:${pct}%"></div></div>
          <b>${b.count}</b>
        </div>
      `;
    }).join('');
  }

  // Regime Performance Table
  const regTbody = document.getElementById('bt-regime-tbody');
  if (regTbody) {
    const rows = bt.performanceByRegime || [];
    regTbody.innerHTML = rows.length === 0
      ? '<tr><td colspan="6" style="text-align:center; color:var(--text-dim);">No trades triggered under selected quality threshold.</td></tr>'
      : rows.map(r => `
        <tr>
          <td><b>${r.regime.replace('_', ' ').toUpperCase()}</b></td>
          <td>${r.tradeCount}</td>
          <td>${r.winRatePercent}%</td>
          <td class="${r.avgReturnPercent >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${r.avgReturnPercent >= 0 ? '+' : ''}${r.avgReturnPercent}%</td>
          <td>${r.expectancyR >= 0 ? '+' : ''}${r.expectancyR}R</td>
          <td class="${r.netPnl >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">₹${Number(r.netPnl).toLocaleString('en-IN')}</td>
        </tr>
      `).join('');
  }

  // Trade Log Table
  const tradesTbody = document.getElementById('bt-trades-tbody');
  if (tradesTbody) {
    const trades = bt.trades || [];
    tradesTbody.innerHTML = trades.length === 0
      ? '<tr><td colspan="13" style="text-align:center; padding:1.5rem; color:var(--text-dim);">Zero trades executed for the chosen parameters. Try lowering Min Quality Score or expanding the lookback range.</td></tr>'
      : trades.slice().reverse().map(t => `
        <tr>
          <td>${t.tradeNumber}</td>
          <td>${t.entryDate}</td>
          <td>${t.exitDate}</td>
          <td>${t.holdingDays}d</td>
          <td>₹${Number(t.entryPrice).toFixed(2)}</td>
          <td>₹${Number(t.exitPrice).toFixed(2)}</td>
          <td>₹${Number(t.stopLoss).toFixed(2)}</td>
          <td>${t.quantity}</td>
          <td>${t.exitReason}</td>
          <td>${t.marketRegime.replace('_', ' ')}</td>
          <td>${t.entryQualityScore}/100</td>
          <td class="${t.rMultiple >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${t.rMultiple >= 0 ? '+' : ''}${t.rMultiple}R</td>
          <td class="${t.netPnl >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">₹${Number(t.netPnl).toLocaleString('en-IN')} (${t.returnPercent >= 0 ? '+' : ''}${t.returnPercent}%)</td>
        </tr>
      `).join('');
  }

  renderBacktestEquityCurve(bt.equityCurve || [], bt.initialCapital);
}

function renderBacktestEquityCurve(points, initialCapital) {
  const canvas = document.getElementById('bt-equity-canvas');
  if (!canvas) return;
  canvas.width = canvas.parentElement?.clientWidth ? canvas.parentElement.clientWidth - 32 : 600;
  const ctx = canvas.getContext('2d');
  const w = canvas.width;
  const h = canvas.height;

  ctx.fillStyle = '#0f1522';
  ctx.fillRect(0, 0, w, h);

  if (!points || points.length < 2) {
    ctx.fillStyle = '#64748b';
    ctx.font = '13px sans-serif';
    ctx.fillText('Not enough data points to render equity curve.', 20, h / 2);
    return;
  }

  const values = points.map(p => Number(p.equity));
  const minVal = Math.min(...values, initialCapital) * 0.98;
  const maxVal = Math.max(...values, initialCapital) * 1.02;
  const range = Math.max(1, maxVal - minVal);

  const padL = 65, padR = 15, padT = 20, padB = 25;
  const plotW = w - padL - padR;
  const plotH = h - padT - padB;

  // Baseline initial capital line
  const baseY = padT + plotH * (1 - (initialCapital - minVal) / range);
  ctx.strokeStyle = 'rgba(148, 163, 184, 0.35)';
  ctx.setLineDash([4, 4]);
  ctx.beginPath();
  ctx.moveTo(padL, baseY);
  ctx.lineTo(w - padR, baseY);
  ctx.stroke();
  ctx.setLineDash([]);

  // Equity Curve Line
  ctx.strokeStyle = values[values.length - 1] >= initialCapital ? '#10b981' : '#ef4444';
  ctx.lineWidth = 2;
  ctx.beginPath();
  points.forEach((p, idx) => {
    const x = padL + (plotW * idx) / (points.length - 1);
    const y = padT + plotH * (1 - (Number(p.equity) - minVal) / range);
    if (idx === 0) ctx.moveTo(x, y);
    else ctx.lineTo(x, y);
  });
  ctx.stroke();

  ctx.fillStyle = '#94a3b8';
  ctx.font = '11px monospace';
  ctx.fillText(`₹${Math.round(maxVal).toLocaleString('en-IN')}`, 6, padT + 10);
  ctx.fillText(`₹${Math.round(minVal).toLocaleString('en-IN')}`, 6, h - padB);
  ctx.fillText(points[0].date, padL, h - 6);
  ctx.fillText(points[points.length - 1].date, w - 95, h - 6);
}

// ---------- 3. Paper Trading Simulator & Trade Journal ----------

function createPaperTradeFromCurrentSignal() {
  if (!currentStockData) return;
  const signal = currentTradingMode === 'swing' ? currentStockData.swingSignal : currentStockData.positionalSignal;
  if (!signal) return;

  const qty = lastComputedSizing && lastComputedSizing.recommendedQuantity > 0
    ? lastComputedSizing.recommendedQuantity
    : Math.max(1, Math.floor(25000 / Math.max(1, currentStockData.currentPrice)));

  paperTrades.push({
    id: `pt-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
    symbol: currentStockData.symbol,
    style: currentTradingMode,
    entryPrice: Number(currentStockData.currentPrice),
    currentPrice: Number(currentStockData.currentPrice),
    stopLoss: Number(signal.stopLoss),
    target1: Number(signal.target1),
    quantity: qty,
    notes: `${signal.setupType || currentTradingMode} (Score ${signal.qualityScore?.totalScore ?? '--'}/100)`,
    openedAt: new Date().toISOString().split('T')[0]
  });
  saveJsonArray(PAPER_TRADES_KEY, paperTrades);
  renderPaperAndJournal();
  switchDashboardTab('paper');
}

function addManualPaperTrade(event) {
  event.preventDefault();
  const symRaw = document.getElementById('paper-symbol').value.trim().toUpperCase();
  const symbol = symRaw.includes('.') ? symRaw : `${symRaw}.NS`;
  const entry = Number(document.getElementById('paper-entry').value);
  const sl = Number(document.getElementById('paper-sl').value);
  const t1 = Number(document.getElementById('paper-t1').value);
  const qty = Number(document.getElementById('paper-qty').value);
  const style = document.getElementById('paper-style').value;
  const notes = document.getElementById('paper-notes').value.trim();

  if (!symbol || entry <= 0 || sl <= 0 || qty <= 0) return;
  paperTrades.push({
    id: `pt-${Date.now()}`,
    symbol,
    style,
    entryPrice: entry,
    currentPrice: entry,
    stopLoss: sl,
    target1: t1,
    quantity: qty,
    notes: notes || 'Manual Paper Trade',
    openedAt: new Date().toISOString().split('T')[0]
  });
  saveJsonArray(PAPER_TRADES_KEY, paperTrades);
  document.getElementById('paper-form').reset();
  renderPaperAndJournal();
}

async function refreshPaperTrades() {
  if (paperTrades.length === 0) return;
  await Promise.all(paperTrades.map(async pt => {
    try {
      const res = await fetch(`/api/stocks/${encodeURIComponent(pt.symbol)}?range=3mo&regime=${currentMarketRegime}&refreshFromSource=true`);
      if (!res.ok) return;
      const data = await res.json();
      pt.currentPrice = Number(data.currentPrice || pt.currentPrice);
    } catch {}
  }));
  saveJsonArray(PAPER_TRADES_KEY, paperTrades);
  renderPaperAndJournal();
}

function closePaperTradeToJournal(id) {
  const idx = paperTrades.findIndex(p => p.id === id);
  if (idx === -1) return;
  const pt = paperTrades[idx];
  const exitPrice = Number(pt.currentPrice || pt.entryPrice);
  const netPnl = (exitPrice - pt.entryPrice) * pt.quantity;
  const riskPerShare = pt.entryPrice - pt.stopLoss;
  const rMult = riskPerShare > 0 ? (exitPrice - pt.entryPrice) / riskPerShare : 0;

  journalEntries.unshift({
    id: `jr-${Date.now()}`,
    closedDate: new Date().toISOString().split('T')[0],
    symbol: pt.symbol,
    style: pt.style,
    quantity: pt.quantity,
    entryPrice: pt.entryPrice,
    exitPrice,
    netPnl: Number(netPnl.toFixed(2)),
    rMultiple: Number(rMult.toFixed(2)),
    notes: pt.notes
  });
  paperTrades.splice(idx, 1);
  saveJsonArray(PAPER_TRADES_KEY, paperTrades);
  saveJsonArray(JOURNAL_KEY, journalEntries);
  renderPaperAndJournal();
}

function deleteJournalEntry(id) {
  journalEntries = journalEntries.filter(j => j.id !== id);
  saveJsonArray(JOURNAL_KEY, journalEntries);
  renderPaperAndJournal();
}

function renderPaperAndJournal() {
  const countBadge = document.getElementById('paper-count');
  if (countBadge) countBadge.textContent = String(paperTrades.length);

  const openTbody = document.getElementById('paper-open-tbody');
  let openUnrealized = 0;
  if (openTbody) {
    if (paperTrades.length === 0) {
      openTbody.innerHTML = '<tr><td colspan="9" class="portfolio-empty">No open paper positions. Click "Paper Trade" on any stock signal or add one above.</td></tr>';
    } else {
      openTbody.innerHTML = paperTrades.map(pt => {
        const cur = Number(pt.currentPrice || pt.entryPrice);
        const pnl = (cur - pt.entryPrice) * pt.quantity;
        openUnrealized += pnl;
        const trigger = cur <= pt.stopLoss ? '⚠️ Stop Loss Hit' : cur >= pt.target1 ? '🎯 Target 1 Reached' : 'Active';
        return `
          <tr>
            <td><b>${pt.symbol}</b><div class="tbl-name">${pt.style.toUpperCase()} · ${pt.openedAt}</div></td>
            <td>${pt.quantity}</td>
            <td>₹${pt.entryPrice.toFixed(2)}</td>
            <td>₹${cur.toFixed(2)}</td>
            <td style="color:var(--bearish);">₹${pt.stopLoss.toFixed(2)}</td>
            <td style="color:var(--bullish);">₹${pt.target1.toFixed(2)}</td>
            <td class="${pnl >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">₹${pnl.toLocaleString('en-IN', { minimumFractionDigits: 2 })}</td>
            <td>${trigger}</td>
            <td><button type="button" class="btn-table-action" onclick="closePaperTradeToJournal('${pt.id}')">Close to Journal</button></td>
          </tr>
        `;
      }).join('');
    }
  }

  const journalTbody = document.getElementById('journal-tbody');
  let realizedPnl = 0;
  let wins = 0;
  let sumR = 0;
  if (journalTbody) {
    if (journalEntries.length === 0) {
      journalTbody.innerHTML = '<tr><td colspan="9" class="portfolio-empty">No closed trades logged yet.</td></tr>';
    } else {
      journalTbody.innerHTML = journalEntries.map(j => {
        realizedPnl += Number(j.netPnl || 0);
        if (j.netPnl > 0) wins++;
        sumR += Number(j.rMultiple || 0);
        return `
          <tr>
            <td>${j.closedDate}</td>
            <td><b>${j.symbol}</b></td>
            <td>${(j.style || 'swing').toUpperCase()}</td>
            <td>${j.quantity}</td>
            <td>₹${Number(j.entryPrice).toFixed(2)} → ₹${Number(j.exitPrice).toFixed(2)}</td>
            <td class="${j.netPnl >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">₹${Number(j.netPnl).toLocaleString('en-IN')}</td>
            <td class="${j.rMultiple >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${j.rMultiple >= 0 ? '+' : ''}${j.rMultiple}R</td>
            <td>${j.notes || '--'}</td>
            <td><button type="button" class="portfolio-action-button remove" onclick="deleteJournalEntry('${j.id}')">Delete</button></td>
          </tr>
        `;
      }).join('');
    }
  }

  const elOpenCount = document.getElementById('paper-open-count');
  const elOpenPnl = document.getElementById('paper-unrealized-pnl');
  const elRealPnl = document.getElementById('journal-realized-pnl');
  const elWinRate = document.getElementById('journal-win-rate');
  if (elOpenCount) elOpenCount.textContent = String(paperTrades.length);
  if (elOpenPnl) {
    elOpenPnl.textContent = `₹${openUnrealized.toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
    elOpenPnl.className = openUnrealized >= 0 ? 'portfolio-positive' : 'portfolio-negative';
  }
  if (elRealPnl) {
    elRealPnl.textContent = `₹${realizedPnl.toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
    elRealPnl.className = realizedPnl >= 0 ? 'portfolio-positive' : 'portfolio-negative';
  }
  if (elWinRate) {
    const wr = journalEntries.length > 0 ? ((wins / journalEntries.length) * 100).toFixed(1) : '0.0';
    const avgR = journalEntries.length > 0 ? (sumR / journalEntries.length).toFixed(2) : '0.00';
    elWinRate.textContent = journalEntries.length > 0 ? `${wr}% (${avgR}R avg)` : '--';
  }
}

// ---------- 4. Sector Strength & Alerts ----------

async function loadSectorStrength() {
  const tbody = document.getElementById('sectors-tbody');
  if (!tbody) return;
  try {
    const res = await fetch(`/api/sectors?regime=${currentMarketRegime}`);
    if (!res.ok) throw new Error(`Sector ranking failed (${res.status}).`);
    const sectors = await res.json();
    tbody.innerHTML = sectors.map((s, idx) => `
      <tr>
        <td><b>#${idx + 1}</b></td>
        <td><b>${s.sector}</b></td>
        <td>${s.analyzedCount} / ${s.stockCount}</td>
        <td class="${s.avgChangePercent >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${s.avgChangePercent >= 0 ? '+' : ''}${Number(s.avgChangePercent).toFixed(2)}%</td>
        <td>${Number(s.avgQualityScore).toFixed(1)} / 100</td>
        <td>${Number(s.bullishBreadthPct).toFixed(1)}%</td>
        <td><b>${Number(s.strengthScore).toFixed(1)}</b></td>
        <td><span class="tbl-badge ${s.strengthRating === 'Leading' ? 'strong-buy' : s.strengthRating === 'Improving' ? 'buy' : s.strengthRating === 'Lagging' ? 'sell' : 'hold'}">${s.strengthRating}</span></td>
      </tr>
    `).join('');
  } catch (err) {
    tbody.innerHTML = `<tr><td colspan="8" class="portfolio-empty">${err.message}</td></tr>`;
  }
}

function openQuickAlertFromCurrentStock() {
  if (!currentStockData) return;
  const signal = currentTradingMode === 'swing' ? currentStockData.swingSignal : currentStockData.positionalSignal;
  document.getElementById('alert-symbol').value = currentStockData.symbol;
  document.getElementById('alert-threshold').value = signal?.entryZone?.breakoutEntry || currentStockData.currentPrice;
  document.getElementById('alert-note').value = `${currentTradingMode} breakout level`;
  switchDashboardTab('sectors');
}

function addAlertRule(event) {
  event.preventDefault();
  const rawSym = document.getElementById('alert-symbol').value.trim().toUpperCase();
  const symbol = rawSym.includes('.') ? rawSym : `${rawSym}.NS`;
  const condition = document.getElementById('alert-condition').value;
  const threshold = Number(document.getElementById('alert-threshold').value);
  const note = document.getElementById('alert-note').value.trim();

  if (!symbol || !Number.isFinite(threshold)) return;
  alertRules.push({
    id: `al-${Date.now()}`,
    symbol,
    condition,
    threshold,
    lastValue: null,
    triggered: false,
    note
  });
  saveJsonArray(ALERTS_KEY, alertRules);
  document.getElementById('alert-form').reset();
  renderAlerts();
  if (currentStockData && currentStockData.symbol === symbol) {
    evaluateAlertsOnAnalysis(currentStockData);
  }
}

function removeAlertRule(id) {
  alertRules = alertRules.filter(a => a.id !== id);
  saveJsonArray(ALERTS_KEY, alertRules);
  renderAlerts();
}

function evaluateAlertsOnAnalysis(analysis) {
  if (!analysis || alertRules.length === 0) return;
  const price = Number(analysis.currentPrice || 0);
  const rsi = Number(analysis.indicators?.rsi14 ?? 50);
  const signal = currentTradingMode === 'swing' ? analysis.swingSignal : analysis.positionalSignal;
  const qScore = Number(signal?.qualityScore?.totalScore ?? 0);

  let triggeredNames = [];
  alertRules.forEach(rule => {
    if (rule.symbol.toUpperCase() !== String(analysis.symbol || '').toUpperCase()) return;
    let val = price;
    let hit = false;
    if (rule.condition === 'price_above') { val = price; hit = price >= rule.threshold; }
    else if (rule.condition === 'price_below') { val = price; hit = price <= rule.threshold; }
    else if (rule.condition === 'rsi_below') { val = rsi; hit = rsi <= rule.threshold; }
    else if (rule.condition === 'rsi_above') { val = rsi; hit = rsi >= rule.threshold; }
    else if (rule.condition === 'quality_above') { val = qScore; hit = qScore >= rule.threshold; }
    rule.lastValue = Number(val.toFixed(2));
    rule.triggered = hit;
    if (hit) triggeredNames.push(`${rule.symbol} (${rule.condition.replace('_', ' ')} ${rule.threshold})`);
  });

  saveJsonArray(ALERTS_KEY, alertRules);
  renderAlerts();

  const toast = document.getElementById('alert-toast-bar');
  const toastText = document.getElementById('alert-toast-text');
  if (toast && toastText) {
    if (triggeredNames.length > 0) {
      toast.hidden = false;
      toastText.textContent = `🔔 Alert Triggered: ${triggeredNames.join(' · ')}`;
    } else if (!alertRules.some(a => a.triggered)) {
      toast.hidden = true;
    }
  }
}

function renderAlerts() {
  const badge = document.getElementById('alerts-count');
  const triggeredCount = alertRules.filter(a => a.triggered).length;
  if (badge) badge.textContent = String(triggeredCount || alertRules.length);

  const tbody = document.getElementById('alerts-tbody');
  if (!tbody) return;
  if (alertRules.length === 0) {
    tbody.innerHTML = '<tr><td colspan="7" class="portfolio-empty">No alerts configured. Add a price, RSI, or quality score alert above.</td></tr>';
    return;
  }

  const labelMap = {
    price_above: 'Price >=',
    price_below: 'Price <=',
    rsi_below: 'RSI (14) <=',
    rsi_above: 'RSI (14) >=',
    quality_above: 'Quality Score >='
  };

  tbody.innerHTML = alertRules.map(a => `
    <tr>
      <td><b>${a.symbol}</b></td>
      <td>${labelMap[a.condition] || a.condition}</td>
      <td>${a.threshold}</td>
      <td>${a.lastValue != null ? a.lastValue : '--'}</td>
      <td><span class="tbl-badge ${a.triggered ? 'strong-buy' : 'hold'}">${a.triggered ? 'TRIGGERED' : 'WATCHING'}</span></td>
      <td>${a.note || '--'}</td>
      <td><button type="button" class="portfolio-action-button remove" onclick="removeAlertRule('${a.id}')">Remove</button></td>
    </tr>
  `).join('');
}


// ---------- 5. 500-Stock Iterative Universe Algo Optimizer ----------

async function loadUniverseAlgoOptimization() {
  try {
    const res = await fetch('/api/algo-optimizer');
    if (!res.ok) return;
    const data = await res.json();
    if (data && data.isReady) {
      renderUniverseOptimization(data);
    }
  } catch (e) {
    console.debug('Could not fetch universe algo optimization:', e);
  }
}

async function runUniverseAlgoOptimizer() {
  const btn = document.getElementById('btn-run-universe-algo');
  const headline = document.getElementById('algo-opt-headline');
  if (btn) btn.disabled = true;
  if (headline) headline.textContent = 'Evolving & backtesting strategy across all 500 Nifty stocks (walk-forward 70% IS / 30% OOS)...';

  try {
    const res = await fetch('/api/algo-optimizer/run?iterations=8', { method: 'POST' });
    if (!res.ok) throw new Error(`Optimizer failed (${res.status}).`);
    const data = await res.json();
    renderUniverseOptimization(data);
    if (typeof loadWatchlist === 'function') await loadWatchlist();
    if (typeof loadStock === 'function' && currentSymbol) await loadStock(currentSymbol);
    if (typeof loadUnifiedTopPicks === 'function') await loadUnifiedTopPicks(true);
  } catch (err) {
    console.error('Universe algo optimization error:', err);
    if (headline) headline.textContent = `Optimization failed: ${err.message}`;
  } finally {
    if (btn) btn.disabled = false;
  }
}

function renderUniverseOptimization(data) {
  const headline = document.getElementById('algo-opt-headline');
  const paramsEl = document.getElementById('algo-opt-params');
  const summaryEl = document.getElementById('bt-universe-summary');
  const tbody = document.getElementById('bt-evolution-tbody');

  if (headline) {
    headline.textContent = `${data.positiveReturnStocksCount}/${data.stocksEvaluated} stocks profitable (${data.positiveReturnStocksPercent}% positive · ${data.outOfSamplePositivePercent}% OOS positive) · ${data.approvedStocksCount} Approved · Avg Ret ${data.universeAvgReturnPercent >= 0 ? '+' : ''}${data.universeAvgReturnPercent}% · ${data.executionMilliseconds}ms`;
  }
  if (paramsEl) {
    paramsEl.textContent = `Evolved Rule: ${data.bestParametersSummary || ''}`;
  }
  if (summaryEl) {
    summaryEl.textContent = `Evaluated ${data.stocksEvaluated} of ${data.totalUniverseStocks} stocks in ${data.executionMilliseconds}ms · Win Rate ${data.universeWinRatePercent}% · Profit Factor ${data.universeProfitFactor} · Rule: ${data.bestParametersSummary || ''}`;
  }
  if (tbody && Array.isArray(data.iterations)) {
    tbody.innerHTML = data.iterations.map(it => `
      <tr>
        <td><b>Gen #${it.iteration}</b></td>
        <td>${it.candidatesTested}</td>
        <td><b>${it.bestFitness}</b></td>
        <td class="portfolio-positive">${it.positiveStocksCount}/${it.evaluatedStocksCount} (${it.positiveStocksPercent}%)</td>
        <td class="${it.universeAvgReturnPercent >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${it.universeAvgReturnPercent >= 0 ? '+' : ''}${it.universeAvgReturnPercent}%</td>
        <td>${it.universeMedianReturnPercent >= 0 ? '+' : ''}${it.universeMedianReturnPercent}%</td>
        <td>${it.universeWinRatePercent}%</td>
        <td>${it.universeProfitFactor}</td>
        <td style="font-size:0.72rem; color:var(--text-muted);">${it.bestParametersSummary}</td>
      </tr>
    `).join('');
  }
}
