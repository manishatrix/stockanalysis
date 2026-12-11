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
let portfolioAdviceMap = new Map();
let portfolioAdviceReport = null;
let portfolioAdviceFilter = 'ALL'; // ALL, SELL, TRIM, WATCH, HOLD
let portfolioBucketFilter = 'ALL'; // ALL, trading, core
let portfolioHideDust = false;
let portfolioSortByUrgency = true;
window.currentRegimeWReg = 1.0;
window.currentRegimeBreadthPct = null;
let portfolioAdviceInProgress = false;
let portfolioSymbolSearchTimer = null;
let portfolioRefreshInProgress = false;

// Lightweight Charts instances
let chart = null;
let candleSeries = null;
let volumeSeries = null;
let ema20Series = null;
let ema50Series = null;
let ema200Series = null;
let vwap20Series = null;
let priceLines = [];

// Synchronized MACD Sub-Chart instances
let macdChart = null;
let macdLineSeries = null;
let macdSignalSeries = null;
let macdHistSeries = null;
let isSyncingChartRange = false;

let startupEvoSkipped = false;
let startupEvoCompleted = false;
let startupEvoElapsedTimer = null;
let dashboardTimersStarted = false;
let startupEvolutionPromise = null;
let activeUserProfile = null;
let activeUserSaveChain = Promise.resolve();

function syncBodyModalLock() {
  const welcomeOpen = !document.getElementById('user-welcome-overlay')?.hidden;
  const evoOpen = !document.getElementById('startup-evolution-overlay')?.hidden;
  const geminiOpen = !document.getElementById('gemini-settings-overlay')?.hidden;
  const editPosOpen = !document.getElementById('edit-position-overlay')?.hidden;
  const zerodhaOpen = !document.getElementById('zerodha-settings-overlay')?.hidden;
  const zerodhaOrderOpen = !document.getElementById('zerodha-order-overlay')?.hidden;
  document.body.classList.toggle('modal-open', welcomeOpen || evoOpen || geminiOpen || editPosOpen || zerodhaOpen || zerodhaOrderOpen);
}

function resizeCandlestickChart() {
  const container = document.getElementById('candlestick-chart-container');
  if (chart && container && container.clientWidth > 0) {
    chart.applyOptions({ width: container.clientWidth });
  }
  const macdContainer = document.getElementById('macd-chart-container');
  if (macdChart && macdContainer && macdContainer.clientWidth > 0) {
    macdChart.applyOptions({ width: macdContainer.clientWidth });
  }
}

document.addEventListener('DOMContentLoaded', async () => {
  const welcomeOverlay = document.getElementById('user-welcome-overlay');
  const evoOverlay = document.getElementById('startup-evolution-overlay');
  if (welcomeOverlay) welcomeOverlay.hidden = false;
  if (evoOverlay) evoOverlay.hidden = true;
  syncBodyModalLock();

  if (typeof initWorkbenchState === 'function') {
    initWorkbenchState();
  }
  document.getElementById('portfolio-symbol')?.addEventListener('input', searchPortfolioSymbols);
  initChart();
  loadMarketStatus();
  loadAiSettingsStatus();

  // Hands-free Trader Login: NEVER block login with evolution popups or trigger evolution on every login.
  // All Daily EOD re-scoring, Weekly walk-forward checks & Monthly (20-trading-day) full re-evolutions
  // run automatically on the server's off-market Quant Auto-Pilot schedule.
  startupEvoCompleted = true;
  const bgStatus = document.getElementById('welcome-evo-bg-status');
  if (bgStatus) {
    bgStatus.textContent = '🤖 Quant Auto-Pilot Active (Daily EOD · Weekly Walk-Forward · Monthly 20D Full Re-Evolution) — Instant Trader Login';
    bgStatus.style.color = '#34d399';
  }
  fetch('/api/historical/reconciliation/status', { cache: 'no-store' })
    .then(r => r.ok ? r.json() : null)
    .then(s => { if (s?.autoPilotSummary && bgStatus) bgStatus.textContent = s.autoPilotSummary; })
    .catch(() => {});

  // Load live dashboard data immediately in parallel with profile picker
  reloadDashboardFreshAfterEvolution();
  await loadExistingUserProfilesForWelcome();
});

async function loadExistingUserProfilesForWelcome() {
  const section = document.getElementById('welcome-existing-section');
  const listEl = document.getElementById('welcome-existing-users');
  if (!section || !listEl) return;

  try {
    const res = await fetch('/api/users', { cache: 'no-store' });
    if (!res.ok) return;
    const users = await res.json();
    if (!Array.isArray(users) || users.length === 0) {
      section.hidden = true;
      return;
    }

    section.hidden = false;
    listEl.replaceChildren();
    users.forEach(u => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'welcome-profile-chip';
      const nameSpan = document.createElement('span');
      nameSpan.textContent = `👤 ${u.displayName || u.userId}`;
      const meta = document.createElement('small');
      meta.textContent = `${u.positionCount || 0} pos`;
      btn.append(nameSpan, meta);
      btn.addEventListener('click', () => selectActiveUserByName(u.displayName || u.userId));
      listEl.appendChild(btn);
    });
  } catch (err) {
    console.debug('Could not load saved user profiles:', err);
  }
}

async function submitWelcomeUser(event) {
  event.preventDefault();
  const input = document.getElementById('welcome-user-name');
  const name = (input?.value || '').trim();
  await selectActiveUserByName(name);
}

async function selectActiveUserByName(name) {
  const errEl = document.getElementById('welcome-error-msg');
  const continueBtn = document.getElementById('welcome-continue-btn');
  if (errEl) {
    errEl.hidden = true;
    errEl.textContent = '';
  }
  if (!name || !name.trim()) {
    if (errEl) {
      errEl.textContent = 'Please enter your name to continue.';
      errEl.hidden = false;
    }
    return;
  }

  if (continueBtn) {
    continueBtn.disabled = true;
    continueBtn.textContent = 'Loading...';
  }

  try {
    const res = await fetch('/api/users/select', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ name: name.trim() })
    });
    if (!res.ok) {
      const errBody = await res.json().catch(() => ({}));
      throw new Error(errBody.error || `Failed loading profile (${res.status}).`);
    }

    const profile = await res.json();
    const hadLegacyLocalMigration = await migrateLegacyLocalStorageIfProfileEmpty(profile);
    applyUserProfileToDashboard(profile);

    if (hadLegacyLocalMigration) {
      await persistActiveUserProfileToServer();
    }

    const welcomeOverlay = document.getElementById('user-welcome-overlay');
    if (welcomeOverlay) welcomeOverlay.hidden = true;
    const evoOverlay = document.getElementById('startup-evolution-overlay');
    if (evoOverlay) evoOverlay.hidden = true;

    // Instant Trader Entry — never block the user with developer evolution modals
    syncBodyModalLock();
    resizeCandlestickChart();
    if (portfolioPositions.length > 0) {
      refreshPortfolio();
    }
  } catch (err) {
    console.error('User selection failed:', err);
    if (errEl) {
      errEl.textContent = err.message || 'Could not load profile.';
      errEl.hidden = false;
    }
  } finally {
    if (continueBtn) {
      continueBtn.disabled = false;
      continueBtn.textContent = 'Continue →';
    }
  }
}

async function migrateLegacyLocalStorageIfProfileEmpty(profile) {
  // One-time seamless import if this browser previously had positions in localStorage and the new server profile is empty
  if ((profile.portfolioPositions || []).length > 0) return false;
  try {
    const raw = localStorage.getItem(portfolioStorageKey);
    if (!raw) return false;
    const parsed = JSON.parse(raw);
    if (!Array.isArray(parsed) || parsed.length === 0) return false;
    const valid = parsed.filter(p =>
      p && typeof p.id === 'string' && typeof p.symbol === 'string' &&
      Number.isFinite(Number(p.buyPrice)) && Number(p.buyPrice) > 0 &&
      Number.isFinite(Number(p.quantity)) && Number(p.quantity) > 0
    );
    if (valid.length === 0) return false;
    profile.portfolioPositions = valid;
    localStorage.removeItem(portfolioStorageKey);
    return true;
  } catch {
    return false;
  }
}

function normalizePortfolioPositionRecord(p) {
  const buyPrice = Number(p.buyPrice || 0);
  const style = String(p.style || 'swing').toLowerCase() === 'positional' ? 'positional' : 'swing';
  const initSl = Math.max(0, Number(p.initialStopLoss || 0));
  const rawTrail = Math.max(0, Number(p.trailingStopLoss || 0));
  const trailSl = initSl > 0 ? Math.max(initSl, rawTrail) : rawTrail;
  const t1 = Math.max(0, Number(p.target1 || 0));
  const t2 = Math.max(0, Number(p.target2 || 0));
  const high = Math.max(buyPrice, Number(p.highestPriceSeen || 0));
  const maxHoldDays = Number(p.maxHoldDays || 0) > 0 ? Math.round(Number(p.maxHoldDays)) : (style === 'positional' ? 45 : 15);
  return {
    id: String(p.id || `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`),
    symbol: String(p.symbol || ''),
    name: String(p.name || p.symbol || ''),
    sector: String(p.sector || 'Indian Equity'),
    buyPrice,
    quantity: Number(p.quantity || 0),
    style,
    openedAt: String(p.openedAt || ''),
    maxHoldDays,
    initialStopLoss: initSl,
    trailingStopLoss: trailSl,
    target1: t1,
    target2: t2,
    highestPriceSeen: high,
    target1Booked: Boolean(p.target1Booked),
    realizedPartialPnl: Number(p.realizedPartialPnl || 0),
    planLocked: Boolean(p.planLocked || (initSl > 0 && t1 > 0)),
    zerodhaGttId: Number(p.zerodhaGttId || 0) > 0 ? Math.round(Number(p.zerodhaGttId)) : null,
    bucket: String(p.bucket || ''),
    strategyTag: String(p.strategyTag || ''),
    structuralFloor: Math.max(0, Number(p.structuralFloor || 0)),
    entryTimestampUtc: p.entryTimestampUtc || null,
    notes: String(p.notes || '')
  };
}

function deduplicatePortfolioPositionsByBaseSymbol(list) {
  if (!Array.isArray(list) || list.length <= 1) return list || [];
  const baseOf = s => String(s || '').trim().toUpperCase().replace(/\.(NS|BO)$/i, '');
  const byBase = new Map();
  list.forEach(p => {
    const key = baseOf(p.symbol);
    if (!key) return;
    const prev = byBase.get(key);
    if (!prev) {
      byBase.set(key, p);
      return;
    }
    // Prefer locked plan; otherwise prefer .NS; preserve highestPriceSeen & non-generic sector across merged pair!
    const pickCur = (!prev.planLocked && p.planLocked)
      || (prev.planLocked === p.planLocked && /\.NS$/i.test(p.symbol) && !/\.NS$/i.test(prev.symbol));
    const winner = pickCur ? { ...p } : { ...prev };
    const loser = pickCur ? prev : p;
    winner.highestPriceSeen = Math.max(Number(winner.highestPriceSeen || 0), Number(loser.highestPriceSeen || 0));
    if ((!winner.sector || winner.sector === 'Indian Equity' || winner.sector === 'Other') && loser.sector && loser.sector !== 'Indian Equity' && loser.sector !== 'Other') {
      winner.sector = loser.sector;
    }
    if (!winner.zerodhaGttId && loser.zerodhaGttId) winner.zerodhaGttId = loser.zerodhaGttId;
    byBase.set(key, winner);
  });
  return Array.from(byBase.values());
}

function applyUserProfileToDashboard(profile) {
  activeUserProfile = profile;
  portfolioQuotes.clear();
  portfolioErrors.clear();
  portfolioAdviceMap.clear();
  portfolioAdviceReport = null;
  portfolioAdviceFilter = 'ALL';

  const rawList = Array.isArray(profile.portfolioPositions)
    ? profile.portfolioPositions
        .filter(p =>
          p && typeof p.id === 'string' && typeof p.symbol === 'string' &&
          Number.isFinite(Number(p.buyPrice)) && Number(p.buyPrice) > 0 &&
          Number.isFinite(Number(p.quantity)) && Number(p.quantity) > 0
        )
        .map(normalizePortfolioPositionRecord)
    : [];
  const deduped = deduplicatePortfolioPositionsByBaseSymbol(rawList);
  portfolioPositions = deduped;
  if (deduped.length < rawList.length) {
    setTimeout(() => persistActiveUserProfileToServer(), 300);
  }

  if (typeof applyWorkbenchProfileData === 'function') {
    applyWorkbenchProfileData(profile);
  }

  const userBox = document.getElementById('active-user-box');
  const userNameEl = document.getElementById('active-user-name');
  const ownerBadge = document.getElementById('portfolio-owner-badge');
  if (userBox) userBox.hidden = false;
  if (userNameEl) userNameEl.textContent = `👤 ${profile.displayName || profile.userId}`;
  if (ownerBadge) ownerBadge.textContent = `Profile: ${profile.displayName || profile.userId}`;

  renderPortfolio();
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = portfolioPositions.length === 0
      ? `Signed in as ${profile.displayName}. Add a position above — it will be saved on the server and synced across your devices.`
      : `Loaded ${portfolioPositions.length} saved position${portfolioPositions.length === 1 ? '' : 's'} for ${profile.displayName}.`;
  }
}

function openUserSwitcher() {
  const welcomeOverlay = document.getElementById('user-welcome-overlay');
  const input = document.getElementById('welcome-user-name');
  const errEl = document.getElementById('welcome-error-msg');
  if (errEl) errEl.hidden = true;
  if (input) {
    input.value = '';
    setTimeout(() => input.focus(), 50);
  }
  if (welcomeOverlay) welcomeOverlay.hidden = false;
  syncBodyModalLock();
  loadExistingUserProfilesForWelcome();
}

function persistActiveUserProfileToServer() {
  if (!activeUserProfile || !activeUserProfile.userId) return Promise.resolve();

  const riskCfg = typeof getRiskSettings === 'function'
    ? getRiskSettings()
    : { capital: 500000, riskPerTradePercent: 1.0, maxPortfolioExposurePercent: 80, maxSectorExposurePercent: 25, maxConcurrentPositions: 10 };

  const payload = {
    userId: activeUserProfile.userId,
    displayName: activeUserProfile.displayName,
    portfolioPositions: (portfolioPositions || []).map(p => {
      const n = normalizePortfolioPositionRecord(p);
      return {
        id: n.id,
        symbol: n.symbol,
        name: n.name,
        sector: n.sector,
        buyPrice: n.buyPrice,
        quantity: n.quantity,
        style: n.style,
        openedAt: n.openedAt,
        maxHoldDays: n.maxHoldDays,
        initialStopLoss: n.initialStopLoss,
        trailingStopLoss: n.trailingStopLoss,
        target1: n.target1,
        target2: n.target2,
        highestPriceSeen: n.highestPriceSeen,
        target1Booked: n.target1Booked,
        realizedPartialPnl: n.realizedPartialPnl,
        planLocked: n.planLocked,
        zerodhaGttId: n.zerodhaGttId,
        bucket: n.bucket,
        strategyTag: n.strategyTag,
        structuralFloor: n.structuralFloor,
        entryTimestampUtc: n.entryTimestampUtc,
        notes: n.notes
      };
    }),
    riskSettings: {
      capital: Number(riskCfg.capital || 500000),
      riskPerTradePercent: Number(riskCfg.riskPerTradePercent || 1.0),
      maxPortfolioExposurePercent: Number(riskCfg.maxPortfolioExposurePercent || 80),
      maxSectorExposurePercent: Number(riskCfg.maxSectorExposurePercent || 25),
      maxConcurrentPositions: Number(riskCfg.maxConcurrentPositions || 10)
    },
    paperTrades: typeof paperTrades !== 'undefined' && Array.isArray(paperTrades) ? paperTrades : [],
    journalEntries: typeof journalEntries !== 'undefined' && Array.isArray(journalEntries) ? journalEntries : [],
    alerts: typeof alertRules !== 'undefined' && Array.isArray(alertRules) ? alertRules : []
  };

  const userId = activeUserProfile.userId;
  activeUserSaveChain = activeUserSaveChain
    .catch(() => {})
    .then(async () => {
      const res = await fetch(`/api/users/${encodeURIComponent(userId)}`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(payload)
      });
      if (!res.ok) {
        throw new Error(`Could not save profile to server (${res.status}).`);
      }
    })
    .catch(err => {
      console.error('Server profile save error:', err);
      const notice = document.getElementById('portfolio-notice');
      if (notice) notice.textContent = `Warning: Could not sync changes to server (${err.message}).`;
    });

  return activeUserSaveChain;
}

function formatElapsedTime(ms) {
  const totalSec = Math.max(0, Math.floor(ms / 1000));
  const mins = String(Math.floor(totalSec / 60)).padStart(2, '0');
  const secs = String(totalSec % 60).padStart(2, '0');
  return `${mins}:${secs}`;
}

function updateStartupEvolutionOverlay(data) {
  const titleEl = document.getElementById('startup-evo-title');
  const badge = document.getElementById('startup-evo-badge');
  const msg = document.getElementById('startup-evo-msg');
  const fill = document.getElementById('startup-evo-progress-fill');
  const pctEl = document.getElementById('startup-evo-pct');
  const genEl = document.getElementById('startup-evo-gen');
  const stocksEl = document.getElementById('startup-evo-stocks');
  const fitEl = document.getElementById('startup-evo-fit');

  if (!data || !data.hasExperiment) return;

  const isFast = Boolean(data.isEliteRefresh);
  if (titleEl) {
    titleEl.textContent = isFast
      ? '⚡ Fast Daily Elite Refresh (Saved Champions on Today\'s Data)'
      : '🧬 Running Full Nifty 500 Evolution (Warm-Start)';
  }

  const state = data.lifecycleState || 'RESEARCHING';
  const curGen = Number(data.currentGeneration || 0);
  const totGen = Math.max(1, Number(data.totalGenerations || (isFast ? 1 : 120)));
  const hist = data.generationHistory || [];
  const latest = hist.length > 0 ? hist[hist.length - 1] : null;
  const dr = data.dataReadinessSummary;

  let pct = 5;
  if (!data.isRunning) {
    pct = 100;
  } else if (state.includes('HOLDOUT')) {
    pct = 96;
  } else if (state.includes('WALK-FORWARD')) {
    pct = 92;
  } else if (curGen > 0) {
    pct = isFast ? 68 : Math.min(90, Math.max(8, Math.round(8 + (curGen / totGen) * 82)));
  }

  if (badge) {
    badge.textContent = isFast && data.isRunning ? `FAST REFRESH · ${state}` : state;
    badge.className = `tbl-badge ${state.includes('APPROVED') ? 'strong-buy' : state.includes('REJECTED') ? 'sell' : state.includes('TRAINING') ? 'buy' : 'hold'}`;
  }
  if (msg) msg.textContent = data.statusMessage || (isFast ? 'Evaluating saved elites on today\'s data...' : 'Running evolution...');
  if (fill) fill.style.width = `${pct}%`;
  if (pctEl) pctEl.textContent = `${pct}%`;
  if (genEl) genEl.textContent = isFast ? `Elite Pass (${curGen}/${totGen})` : `${curGen} / ${totGen}`;
  if (stocksEl) stocksEl.textContent = dr ? `${dr.swingEligibleCount} / ${dr.totalConstituents}` : '-- / 501';
  if (fitEl) fitEl.textContent = latest ? `${latest.historicalBestFitness}/100` : '--';
}

function hideStartupEvolutionOverlay() {
  if (startupEvoElapsedTimer) {
    clearInterval(startupEvoElapsedTimer);
    startupEvoElapsedTimer = null;
  }
  const overlay = document.getElementById('startup-evolution-overlay');
  if (overlay) overlay.hidden = true;
  syncBodyModalLock();
  setTimeout(resizeCandlestickChart, 60);
}

async function reloadDashboardFreshAfterEvolution() {
  try {
    await fetch('/api/dashboard/refresh-cache', { method: 'POST' });
  } catch (err) {
    console.debug('Cache refresh warning:', err);
  }

  await loadMarketRegime();
  await Promise.all([
    loadStock(currentSymbol),
    loadWatchlist(),
    typeof loadUnifiedTopPicks === 'function' ? loadUnifiedTopPicks(true) : Promise.resolve(),
    typeof refreshEvolutionLab === 'function' ? refreshEvolutionLab(true) : Promise.resolve()
  ]);

  if (!dashboardTimersStarted) {
    dashboardTimersStarted = true;
    setInterval(loadMarketStatus, 60000);
    setInterval(loadMarketRegime, 180000);
  }
}

async function skipStartupEvolutionGate() {
  if (startupEvoSkipped || startupEvoCompleted) return;
  startupEvoSkipped = true;
  const skipBtn = document.getElementById('startup-evo-skip-btn');
  if (skipBtn) {
    skipBtn.disabled = true;
    skipBtn.textContent = 'Loading Dashboard...';
  }
  await reloadDashboardFreshAfterEvolution();
  hideStartupEvolutionOverlay();
}

async function startAndWaitStartupEvolutionBackground() {
  const bgStatus = document.getElementById('welcome-evo-bg-status');
  const startedAt = Date.now();
  const elapsedEl = document.getElementById('startup-evo-elapsed');
  if (startupEvoElapsedTimer) clearInterval(startupEvoElapsedTimer);
  startupEvoElapsedTimer = setInterval(() => {
    if (elapsedEl) elapsedEl.textContent = `Elapsed: ${formatElapsedTime(Date.now() - startedAt)}`;
  }, 500);

  try {
    const payload = typeof buildEvolutionPayload === 'function'
      ? buildEvolutionPayload()
      : {
          mode: 2,
          targetMarketRegime: 'all',
          populationSize: 64,
          generations: 30,
          randomSeeds: [20261128, 133742, 424242, 777333],
          historicalRange: '5y',
          walkForwardFolds: 4,
          holdoutFraction: 0.20,
          initialCapital: 1000000
        };

    const seedsEl = document.getElementById('evo-seeds');
    if (seedsEl && typeof evoLastRunSeedsRaw !== 'undefined') {
      evoLastRunSeedsRaw = (seedsEl.value || '').trim();
    }

    // Startup uses Fast Daily Elite Refresh (re-evaluates saved elites on today's bars in seconds; auto-falls back to full warm-start evolution if elites >7d old)
    const startRes = await fetch('/api/evolution/refresh-elites?ifNotRunning=true&maxAgeDays=7', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      cache: 'no-store',
      body: JSON.stringify(payload)
    });
    if (!startRes.ok) {
      throw new Error(`Startup elite refresh failed to launch (${startRes.status}).`);
    }
    const startData = await startRes.json().catch(() => ({}));
    const startedExperimentId = startData?.experimentId || null;

    let mismatchRetries = 0;
    while (!startupEvoSkipped) {
      const curRes = await fetch(`/api/evolution/current?_t=${Date.now()}`, { cache: 'no-store' });
      if (curRes.ok) {
        const cur = await curRes.json();
        if (startedExperimentId && cur.experimentId && cur.experimentId !== startedExperimentId && mismatchRetries < 5) {
          mismatchRetries++;
          await new Promise(resolve => setTimeout(resolve, 600));
          continue;
        }
        updateStartupEvolutionOverlay(cur);
        if (bgStatus) {
          bgStatus.textContent = cur.isRunning
            ? (cur.isEliteRefresh
                ? `⚡ Fast Daily Refresh: re-scoring saved elites on today's data...`
                : `🧬 Evolution running in background: Gen ${cur.currentGeneration || 0}/${cur.totalGenerations || 120}...`)
            : `✅ Fresh elite signals ready for dashboard!`;
        }
        if (!cur.hasExperiment || !cur.isRunning) {
          break;
        }
      }
      await new Promise(resolve => setTimeout(resolve, 1000));
    }

    if (!startupEvoSkipped) {
      startupEvoCompleted = true;
      const msg = document.getElementById('startup-evo-msg');
      if (msg) msg.textContent = 'Evolution complete! Clearing cache and loading fresh live dashboard data...';
      await reloadDashboardFreshAfterEvolution();
      hideStartupEvolutionOverlay();
      if (activeUserProfile && portfolioPositions.length > 0) {
        refreshPortfolio();
      }
    }
  } catch (err) {
    console.error('Startup evolution error:', err);
    const msg = document.getElementById('startup-evo-msg');
    if (msg) msg.textContent = `Startup evolution notice: ${err.message}. Loading live dashboard...`;
    if (!startupEvoSkipped) {
      startupEvoCompleted = true;
      await reloadDashboardFreshAfterEvolution();
      hideStartupEvolutionOverlay();
    }
  }
}

function switchDashboardTab(tab) {
  const tabs = ['analysis', 'algotrade', 'wyckoff', 'movers', 'picks', 'breakouts', 'support', 'autotrade', 'evolution', 'backtest', 'paper', 'portfolio', 'sectors'];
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

  if (tab === 'analysis') setTimeout(resizeCandlestickChart, 40);
  if (tab === 'algotrade' && typeof loadAlgoTradeDashboard === 'function') loadAlgoTradeDashboard(true);
  if (tab === 'wyckoff' && typeof loadWyckoffScreener === 'function') loadWyckoffScreener(false);
  if (tab === 'movers' && typeof loadDailyMoversDashboard === 'function') loadDailyMoversDashboard(false);
  if (tab === 'portfolio') {
    runPortfolioHoldSellAudit(false);
    refreshPortfolio();
  }
  if (tab === 'picks' && typeof loadUnifiedTopPicks === 'function') loadUnifiedTopPicks();
  if (tab === 'sectors' && typeof loadSectorStrength === 'function') loadSectorStrength();
  if (tab === 'paper' && typeof renderPaperAndJournal === 'function') renderPaperAndJournal();
  if (tab === 'evolution' && typeof refreshEvolutionLab === 'function') refreshEvolutionLab();
  if ((tab === 'breakouts' || tab === 'support') && typeof ensureBreakoutSupportLoaded === 'function') ensureBreakoutSupportLoaded(true);
  if (tab === 'autotrade' && typeof loadAutoTradeReport === 'function') loadAutoTradeReport();
  if (typeof window.syncLiveMarketStream === 'function') window.syncLiveMarketStream();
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
  if (activeUserProfile && activeUserProfile.userId) {
    persistActiveUserProfileToServer();
    return true;
  }
  try {
    localStorage.setItem(portfolioStorageKey, JSON.stringify(portfolioPositions));
    return true;
  } catch (error) {
    console.error('Could not save portfolio:', error);
    document.getElementById('portfolio-notice').textContent = 'Could not save positions.';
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

function getTodayIsoDate() {
  return new Date().toISOString().split('T')[0];
}

function getDaysHeld(openedAt) {
  if (!openedAt) return null;
  const start = new Date(`${openedAt}T00:00:00`);
  if (Number.isNaN(start.getTime())) return null;
  const diffMs = Date.now() - start.getTime();
  return Math.max(0, Math.floor(diffMs / 86400000));
}

function roundPrice2(val) {
  return Math.round(Number(val || 0) * 100) / 100;
}

function deriveLockedPlanFromAnalysis(buyPrice, style, analysis, customSl = 0, customT1 = 0, customT2 = 0) {
  const cleanStyle = String(style || 'swing').toLowerCase() === 'positional' ? 'positional' : 'swing';
  const sig = analysis ? (cleanStyle === 'positional' ? analysis.positionalSignal : analysis.swingSignal) : null;
  const atr = Number(analysis?.indicators?.atr14 || 0);

  let initSl = Number(customSl || 0);
  if (!(initSl > 0)) {
    const modelSl = Number(sig?.stopLoss || 0);
    if (modelSl > 0 && modelSl < buyPrice * 0.995) {
      initSl = modelSl;
    } else if (atr > 0 && buyPrice - atr * (cleanStyle === 'positional' ? 2.2 : 1.5) > 0) {
      initSl = buyPrice - atr * (cleanStyle === 'positional' ? 2.2 : 1.5);
    } else {
      initSl = buyPrice * (cleanStyle === 'positional' ? 0.91 : 0.95);
    }
  }
  initSl = roundPrice2(initSl);

  const oneR = Math.max(buyPrice * 0.02, buyPrice - initSl);

  let t1 = Number(customT1 || 0);
  if (!(t1 > 0)) {
    const modelT1 = Number(sig?.target1 || 0);
    t1 = (modelT1 > buyPrice * 1.005) ? modelT1 : (buyPrice + oneR * (cleanStyle === 'positional' ? 2.0 : 1.7));
  }
  t1 = roundPrice2(t1);

  let t2 = Number(customT2 || 0);
  if (!(t2 > 0)) {
    const modelT2 = Number(sig?.target2 || 0);
    t2 = (modelT2 > t1 * 1.005) ? modelT2 : (buyPrice + oneR * (cleanStyle === 'positional' ? 3.5 : 2.8));
  }
  t2 = roundPrice2(t2);

  return {
    style: cleanStyle,
    maxHoldDays: cleanStyle === 'positional' ? 45 : 15,
    initialStopLoss: initSl,
    trailingStopLoss: initSl,
    target1: t1,
    target2: t2,
    planLocked: initSl > 0 && t1 > 0
  };
}

function computeSuggestedTrailingStop(position, analysis) {
  if (!position || !position.planLocked || !analysis) return null;
  const currentPrice = Number(analysis.currentPrice || 0);
  if (!(currentPrice > 0)) return null;

  const buyPrice = Number(position.buyPrice || 0);
  const initSl = Number(position.initialStopLoss || 0);
  const activeStop = Math.max(initSl, Number(position.trailingStopLoss || 0));
  const highest = Math.max(buyPrice, Number(position.highestPriceSeen || 0), currentPrice, Number(analysis.dayHigh || 0));
  const maxSafeStop = roundPrice2(currentPrice * 0.992);
  if (!(maxSafeStop > activeStop + 0.05)) return null;

  // Module 9 Fix: NEVER fire "Trail ready" on Day 0 or red P&L! Require P&L >= +0.5R (or >= +4% if 1R undefined)
  const oneR = initSl > 0 && buyPrice > initSl ? (buyPrice - initSl) : (buyPrice * 0.06);
  const rMult = oneR > 0 ? (currentPrice - buyPrice) / oneR : 0;
  if (rMult < 0.5) return null;

  const candidates = [];
  const bePlusTax = roundPrice2(buyPrice + 0.15 * oneR);

  // 1. Asymmetric Exit Ladder +1.0R: Lock Stop-Loss to Breakeven (+0.15R to cover Indian STT/slippage)
  if ((rMult >= 1.0 || position.target1Booked || (position.target1 > 0 && highest >= position.target1))
      && bePlusTax > activeStop + 0.05 && bePlusTax <= maxSafeStop) {
    candidates.push({ price: bePlusTax, reason: '+1R Breakeven Lock (+0.15R STT Buffer)' });
  }

  // 2. Asymmetric Exit Ladder +2.0R: 22D Chandelier Exit (2.5x ATR)
  const atr = Number(analysis.indicators?.atr14 || 0);
  if (atr > 0 && rMult >= 1.5) {
    const mult = rMult >= 2.0 ? 2.5 : (position.style === 'positional' ? 2.2 : 1.8);
    const chandelier = roundPrice2(highest - atr * mult);
    if (chandelier > activeStop + 0.05 && chandelier <= maxSafeStop) {
      candidates.push({ price: chandelier, reason: `Chandelier Trail (${mult}×ATR from ₹${highest.toFixed(1)})` });
    }
  }

  if (candidates.length === 0) return null;
  candidates.sort((a, b) => b.price - a.price);
  return candidates[0];
}

async function addPortfolioPosition(event) {
  event.preventDefault();
  const symbolInput = document.getElementById('portfolio-symbol');
  const buyPrice = Number(document.getElementById('portfolio-buy-price').value);
  const quantity = Number(document.getElementById('portfolio-quantity').value);
  const style = document.getElementById('portfolio-style')?.value || currentTradingMode || 'swing';
  const customSl = Number(document.getElementById('portfolio-init-sl')?.value || 0);
  const customT1 = Number(document.getElementById('portfolio-t1')?.value || 0);
  const customT2 = Number(document.getElementById('portfolio-t2')?.value || 0);
  const query = symbolInput.value.trim();
  const addButton = document.getElementById('portfolio-add');
  const notice = document.getElementById('portfolio-notice');

  if (!query || !Number.isFinite(buyPrice) || buyPrice <= 0 || !Number.isFinite(quantity) || quantity <= 0) {
    notice.textContent = 'Enter a stock name or ticker, a buy price above zero, and a quantity above zero.';
    return;
  }

  addButton.disabled = true;
  notice.textContent = 'Validating ticker & freezing entry trade plan...';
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
    let name = match ? (match.name || match.Name || symbol) : symbol;
    let sector = match ? (match.sector || match.Sector || 'Indian Equity') : 'Indian Equity';

    // Fetch live model analysis once at entry so we can freeze Initial SL, Target 1, and Target 2
    let entryAnalysis = null;
    try {
      const aRes = await fetch(`/api/stocks/${encodeURIComponent(symbol)}?range=3mo&regime=${currentMarketRegime}`);
      if (aRes.ok) {
        entryAnalysis = await aRes.json();
        if (entryAnalysis.companyName) name = entryAnalysis.companyName;
        if (entryAnalysis.sector) sector = entryAnalysis.sector;
      }
    } catch (e) {
      console.debug('Could not prefetch model levels for new position:', e);
    }

    const plan = deriveLockedPlanFromAnalysis(buyPrice, style, entryAnalysis, customSl, customT1, customT2);
    const added = normalizePortfolioPositionRecord({
      id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
      symbol,
      name,
      sector,
      buyPrice: roundPrice2(buyPrice),
      quantity,
      style: plan.style,
      openedAt: getTodayIsoDate(),
      maxHoldDays: plan.maxHoldDays,
      initialStopLoss: plan.initialStopLoss,
      trailingStopLoss: plan.trailingStopLoss,
      target1: plan.target1,
      target2: plan.target2,
      highestPriceSeen: Math.max(buyPrice, Number(entryAnalysis?.currentPrice || 0)),
      target1Booked: false,
      realizedPartialPnl: 0,
      planLocked: true,
      notes: ''
    });

    portfolioPositions.push(added);
    if (entryAnalysis) {
      portfolioQuotes.set(added.id, entryAnalysis);
    } else {
      portfolioQuotes.delete(added.id);
    }
    portfolioErrors.delete(added.id);
    savePortfolioPositions();
    document.getElementById('portfolio-form').reset();
    document.getElementById('portfolio-quantity').value = '1';
    const styleEl = document.getElementById('portfolio-style');
    if (styleEl) styleEl.value = currentTradingMode || 'swing';
    renderPortfolio();
    notice.textContent = `🔒 Locked ${added.symbol} (${added.style.toUpperCase()}): Entry ₹${added.buyPrice.toFixed(2)} · SL ₹${added.initialStopLoss.toFixed(2)} · T1 ₹${added.target1.toFixed(2)} · T2 ₹${added.target2.toFixed(2)}.`;
    if (!entryAnalysis) {
      await refreshPortfolio();
    }
  } catch (error) {
    console.error('Could not add portfolio position:', error);
    notice.textContent = `Could not add position: ${error.message}`;
  } finally {
    addButton.disabled = false;
  }
}

function escapeHtmlAttr(value) {
  return String(value ?? '')
    .replace(/&/g, '&amp;')
    .replace(/"/g, '&quot;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;');
}

function renderQuickAddPositionButton(symbol, price = 0, name = '', sector = '') {
  return `<button type="button" class="btn-table-action" data-symbol="${escapeHtmlAttr(symbol)}" data-price="${Number(price || 0)}" data-name="${escapeHtmlAttr(name || symbol)}" data-sector="${escapeHtmlAttr(sector || 'Indian Equity')}" onclick="event.stopPropagation(); quickAddPortfolioPositionFromButton(this);">+ Add Position</button>`;
}

function quickAddPortfolioPositionFromButton(buttonEl) {
  if (!buttonEl) return;
  return quickAddPortfolioPosition({
    symbol: buttonEl.dataset.symbol || '',
    price: Number(buttonEl.dataset.price || 0),
    name: buttonEl.dataset.name || '',
    sector: buttonEl.dataset.sector || '',
    buttonEl
  });
}

function addSearchedStockToPortfolio(buttonEl) {
  const input = document.getElementById('symbol-search');
  const query = (input && input.value.trim()) ? input.value.trim() : currentSymbol;
  return quickAddPortfolioPosition({ symbol: query, buttonEl });
}

function addCurrentStockToPortfolio(buttonEl) {
  if (!currentStockData || !currentStockData.symbol) {
    return addSearchedStockToPortfolio(buttonEl);
  }
  return quickAddPortfolioPosition({
    symbol: currentStockData.symbol,
    price: Number(currentStockData.currentPrice || 0),
    name: currentStockData.companyName || currentStockData.displayName || currentStockData.symbol,
    sector: currentStockData.sector || 'Indian Equity',
    analysis: currentStockData,
    buttonEl
  });
}

async function quickAddPortfolioPosition({ symbol, price = 0, name = '', sector = '', analysis = null, buttonEl = null } = {}) {
  const rawQuery = String(symbol || '').trim();
  if (!rawQuery) return;

  const origText = buttonEl ? buttonEl.textContent : '+ Add Position';
  const notice = document.getElementById('portfolio-notice');
  if (buttonEl) {
    buttonEl.disabled = true;
    buttonEl.textContent = 'Adding...';
  }

  try {
    const upperQuery = rawQuery.toUpperCase();
    const watchlistMatch = (watchlistData || []).find(w =>
      String(w.symbol || '').toUpperCase() === upperQuery ||
      String(w.displayName || '').toUpperCase() === upperQuery ||
      String(w.name || '').toUpperCase() === upperQuery
    );

    let resolvedSymbol = watchlistMatch?.symbol || (rawQuery.includes('.') ? upperQuery : '');
    let resolvedName = name || watchlistMatch?.name || watchlistMatch?.displayName || '';
    let resolvedSector = sector || watchlistMatch?.sector || '';
    let resolvedPrice = Number(price || 0);
    let resolvedAnalysis = analysis;

    if (!resolvedSymbol && currentStockData &&
      (String(currentStockData.symbol || '').toUpperCase() === upperQuery ||
       String(currentStockData.displayName || '').toUpperCase() === upperQuery)) {
      resolvedSymbol = currentStockData.symbol;
    }

    if (!resolvedSymbol) {
      try {
        const searchRes = await fetch(`/api/search?q=${encodeURIComponent(rawQuery)}`);
        if (searchRes.ok) {
          const matches = await searchRes.json();
          const exact = matches.find(m =>
            String(m.symbol || m.Symbol || '').toUpperCase() === upperQuery ||
            String(m.name || m.Name || '').toUpperCase() === upperQuery
          ) || matches[0];
          if (exact) {
            resolvedSymbol = exact.symbol || exact.Symbol || '';
            if (!resolvedName) resolvedName = exact.name || exact.Name || '';
            if (!resolvedSector) resolvedSector = exact.sector || exact.Sector || '';
          }
        }
      } catch (err) {
        console.debug('Quick-add search fallback failed:', err);
      }
      if (!resolvedSymbol) {
        resolvedSymbol = upperQuery.includes('.') ? upperQuery : `${upperQuery}.NS`;
      }
    }

    if (!(resolvedPrice > 0) && currentStockData && String(currentStockData.symbol || '').toUpperCase() === resolvedSymbol.toUpperCase()) {
      resolvedPrice = Number(currentStockData.currentPrice || 0);
      resolvedAnalysis = resolvedAnalysis || currentStockData;
      if (!resolvedName) resolvedName = currentStockData.companyName || currentStockData.displayName || '';
      if (!resolvedSector) resolvedSector = currentStockData.sector || '';
    }

    if (!(resolvedPrice > 0)) {
      const wl = watchlistMatch || (watchlistData || []).find(w => String(w.symbol || '').toUpperCase() === resolvedSymbol.toUpperCase());
      if (wl && Number(wl.price || 0) > 0) {
        resolvedPrice = Number(wl.price);
        if (!resolvedName) resolvedName = wl.name || wl.displayName || '';
        if (!resolvedSector) resolvedSector = wl.sector || '';
      }
    }

    if (!(resolvedPrice > 0) || !resolvedAnalysis) {
      const stockRes = await fetch(`/api/stocks/${encodeURIComponent(resolvedSymbol)}?range=3mo&regime=${currentMarketRegime}`);
      if (!stockRes.ok) throw new Error(`Failed to fetch current price for ${resolvedSymbol}`);
      const fetched = await stockRes.json();
      if (!(resolvedPrice > 0)) resolvedPrice = Number(fetched.currentPrice || 0);
      resolvedAnalysis = fetched;
      resolvedSymbol = fetched.symbol || resolvedSymbol;
      if (!resolvedName) resolvedName = fetched.companyName || fetched.displayName || '';
      if (!resolvedSector) resolvedSector = fetched.sector || '';
    }

    if (!(resolvedPrice > 0)) {
      throw new Error(`Current price unavailable for ${resolvedSymbol}`);
    }

    const entryBuy = roundPrice2(resolvedPrice);
    const plan = deriveLockedPlanFromAnalysis(entryBuy, currentTradingMode || 'swing', resolvedAnalysis);
    const addedPosition = normalizePortfolioPositionRecord({
      id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
      symbol: resolvedSymbol,
      name: resolvedName || resolvedSymbol,
      sector: resolvedSector || 'Indian Equity',
      buyPrice: entryBuy,
      quantity: 1,
      style: plan.style,
      openedAt: getTodayIsoDate(),
      maxHoldDays: plan.maxHoldDays,
      initialStopLoss: plan.initialStopLoss,
      trailingStopLoss: plan.trailingStopLoss,
      target1: plan.target1,
      target2: plan.target2,
      highestPriceSeen: Math.max(entryBuy, Number(resolvedAnalysis?.currentPrice || 0)),
      target1Booked: false,
      realizedPartialPnl: 0,
      planLocked: true,
      notes: ''
    });

    portfolioPositions.push(addedPosition);
    if (resolvedAnalysis) {
      portfolioQuotes.set(addedPosition.id, resolvedAnalysis);
    }
    portfolioErrors.delete(addedPosition.id);
    savePortfolioPositions();
    renderPortfolio();
    if (typeof updatePositionSizingForCurrentSignal === 'function') {
      updatePositionSizingForCurrentSignal();
    }
    if (notice) {
      notice.textContent = `🔒 Added & locked ${addedPosition.symbol} (1 sh @ ₹${addedPosition.buyPrice.toFixed(2)} · SL ₹${addedPosition.initialStopLoss.toFixed(2)} · T1 ₹${addedPosition.target1.toFixed(2)} · T2 ₹${addedPosition.target2.toFixed(2)}).`;
    }

    if (buttonEl) {
      buttonEl.textContent = '✓ Locked (1)';
      setTimeout(() => {
        buttonEl.textContent = origText;
        buttonEl.disabled = false;
      }, 1500);
    }
  } catch (error) {
    console.error('Quick add position error:', error);
    if (notice) notice.textContent = `Could not add ${rawQuery}: ${error.message}`;
    if (buttonEl) {
      buttonEl.textContent = origText;
      buttonEl.disabled = false;
    }
  }
}

async function refreshPortfolio() {
  if (portfolioRefreshInProgress || portfolioPositions.length === 0) {
    if (portfolioPositions.length === 0) {
      const ownerLabel = activeUserProfile?.displayName ? ` for ${activeUserProfile.displayName}` : '';
      document.getElementById('portfolio-notice').textContent = `Add a position above to start tracking it${ownerLabel}. Positions are stored on this server and sync across all your devices.`;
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
        const livePrice = Number(analysis.currentPrice || 0);
        const dayHigh = Number(analysis.dayHigh || livePrice);
        let changed = false;
        if (companyName && position.name !== companyName) { position.name = companyName; changed = true; }
        if (sectorName && position.sector !== sectorName) { position.sector = sectorName; changed = true; }
        // Track highest price watermark since entry (never overwrites frozen SL / T1 / T2!)
        const newHigh = Math.max(Number(position.highestPriceSeen || 0), Number(position.buyPrice || 0), livePrice, dayHigh);
        if (newHigh > Number(position.highestPriceSeen || 0) + 0.01) {
          position.highestPriceSeen = roundPrice2(newHigh);
          changed = true;
        }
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
    // Re-run Hold vs Sell audit with fresh live prices so directives stay 100% synced!
    runPortfolioHoldSellAudit(true);
  }
}

async function runPortfolioHoldSellAudit(force = false) {
  if (portfolioAdviceInProgress) return;
  if (portfolioPositions.length === 0) {
    portfolioAdviceMap.clear();
    portfolioAdviceReport = null;
    renderPortfolioAdvisorTriage();
    return;
  }
  if (!force && portfolioAdviceMap.size > 0) {
    renderPortfolioAdvisorTriage();
    return;
  }

  portfolioAdviceInProgress = true;
  const btn = document.getElementById('portfolio-audit-btn');
  const sub = document.getElementById('portfolio-advisor-sub');
  if (btn) { btn.disabled = true; btn.textContent = '⏳ Auditing...'; }
  if (sub) sub.textContent = `Auditing ${portfolioPositions.length} holdings (1Y Stage 1–4, 200-DMA, Peak Giveback %, Breakeven Math, NSE Delivery & Smart Money)...`;

  try {
    const payload = {
      positions: portfolioPositions.map(p => {
        const q = portfolioQuotes.get(p.id);
        return {
          id: p.id,
          symbol: p.symbol,
          name: p.name || '',
          sector: p.sector || '',
          buyPrice: Number(p.buyPrice || 0),
          quantity: Number(p.quantity || 0),
          style: p.style || 'swing',
          openedAt: p.openedAt || null,
          maxHoldDays: Number(p.maxHoldDays || 15),
          initialStopLoss: Number(p.initialStopLoss || 0),
          trailingStopLoss: Number(p.trailingStopLoss || 0),
          target1: Number(p.target1 || 0),
          target2: Number(p.target2 || 0),
          highestPriceSeen: Number(p.highestPriceSeen || 0),
          target1Booked: !!p.target1Booked,
          planLocked: !!p.planLocked,
          bucket: p.bucket || '',
          strategyTag: p.strategyTag || '',
          structuralFloor: Number(p.structuralFloor || 0),
          entryTimestampUtc: p.entryTimestampUtc || null,
          notes: p.notes || '',
          livePriceOverride: q && Number(q.currentPrice) > 0 ? Number(q.currentPrice) : null,
          dayHighOverride: q && Number(q.dayHigh) > 0 ? Number(q.dayHigh) : null
        };
      })
    };

    const res = await fetch('/api/portfolio/advise', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    if (!res.ok) throw new Error(`Audit failed (${res.status})`);
    const rep = await res.json();
    portfolioAdviceReport = rep;
    portfolioAdviceMap.clear();
    let highUpdated = false;
    (rep.items || []).forEach(item => {
      portfolioAdviceMap.set(item.positionId, item);
      const pos = portfolioPositions.find(p => p.id === item.positionId);
      if (pos && item.dataAvailable) {
        if (Number(item.peakPrice) > Number(pos.highestPriceSeen || 0) + 0.01) {
          pos.highestPriceSeen = roundPrice2(Number(item.peakPrice));
          highUpdated = true;
        }
        // Replace generic "Indian Equity" / "Other" with canonical NSE sector (fixes .BO holdings!)
        if (item.resolvedSector && (!pos.sector || pos.sector === 'Indian Equity' || pos.sector === 'Other')) {
          pos.sector = item.resolvedSector;
          highUpdated = true;
        }
      }
    });
    if (highUpdated) savePortfolioPositions();
    if (sub) {
      const tStr = new Date().toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit' });
      sub.textContent = `Audited ${rep.totalEvaluated} holdings at ${tStr} — click any category card below to filter.`;
    }
    renderPortfolioAdvisorTriage();
    renderPortfolio();
  } catch (err) {
    console.error('Hold/Sell audit error:', err);
    if (sub) sub.textContent = `Could not complete Hold/Sell audit: ${err.message}`;
  } finally {
    portfolioAdviceInProgress = false;
    if (btn) { btn.disabled = false; btn.textContent = '🧠 Audit Hold vs Sell'; }
  }
}

function setPortfolioAdviceFilter(cat) {
  portfolioAdviceFilter = (portfolioAdviceFilter === cat && cat !== 'ALL') ? 'ALL' : cat;
  renderPortfolioAdvisorTriage();
  renderPortfolio();
}

function setPortfolioBucketFilter(bucket) {
  portfolioBucketFilter = bucket || 'ALL';
  renderPortfolio();
}

function togglePortfolioHideDust(checkbox) {
  portfolioHideDust = !!checkbox?.checked;
  renderPortfolioAdvisorTriage();
  renderPortfolio();
}

function lockAllAdvisorStops() {
  if (portfolioAdviceMap.size === 0) {
    runPortfolioHoldSellAudit(true);
    return;
  }
  let updated = 0;
  portfolioPositions.forEach(pos => {
    const adv = portfolioAdviceMap.get(pos.id);
    if (!adv || !adv.dataAvailable || !(Number(adv.recommendedStopLoss) > 0)) return;
    const recSl = roundPrice2(Number(adv.recommendedStopLoss));
    const curActive = pos.planLocked ? Math.max(Number(pos.initialStopLoss || 0), Number(pos.trailingStopLoss || 0)) : 0;
    if (!pos.planLocked || recSl > curActive + 0.5) {
      if (!pos.planLocked || !(Number(pos.initialStopLoss) > 0)) {
        pos.initialStopLoss = recSl;
        pos.trailingStopLoss = recSl;
        pos.openedAt = pos.openedAt || getTodayIsoDate();
        const curPx = Number(adv.currentPrice || pos.buyPrice);
        if (!(Number(pos.target1) > 0)) pos.target1 = roundPrice2(Math.max(pos.buyPrice, curPx) * 1.12);
        if (!(Number(pos.target2) > 0)) pos.target2 = roundPrice2(Math.max(pos.buyPrice, curPx) * 1.25);
        pos.planLocked = true;
      } else {
        pos.trailingStopLoss = recSl;
      }
      updated++;
    }
  });
  if (updated > 0) {
    savePortfolioPositions();
    renderPortfolio();
  }
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = updated > 0
      ? `🛡️ Bulk-locked/trailed Advisor Stop-Loss on ${updated} position${updated === 1 ? '' : 's'} and saved to your profile.`
      : 'All audited positions already have equal or tighter Stop-Losses locked.';
  }
}

function togglePositionBucket(id) {
  const pos = portfolioPositions.find(p => p.id === id);
  if (!pos) return;
  const adv = portfolioAdviceMap.get(id);
  const currentBucket = pos.bucket || adv?.resolvedBucket || (pos.planLocked ? 'trading' : 'core');
  pos.bucket = currentBucket === 'core' ? 'trading' : 'core';
  savePortfolioPositions();
  runPortfolioHoldSellAudit(true);
}

function togglePortfolioUrgencySort(checkbox) {
  portfolioSortByUrgency = !!checkbox?.checked;
  renderPortfolio();
}

function applyAdvisorRecommendedStop(id) {
  const pos = portfolioPositions.find(p => p.id === id);
  const adv = portfolioAdviceMap.get(id);
  if (!pos || !adv || !(Number(adv.recommendedStopLoss) > 0)) return;

  const recSl = roundPrice2(Number(adv.recommendedStopLoss));
  const curPx = Number(adv.currentPrice || pos.buyPrice);
  const currentActive = pos.planLocked ? Math.max(Number(pos.initialStopLoss || 0), Number(pos.trailingStopLoss || 0)) : 0;

  if (!pos.planLocked || !(Number(pos.initialStopLoss) > 0)) {
    pos.initialStopLoss = recSl;
    pos.trailingStopLoss = recSl;
    pos.openedAt = pos.openedAt || getTodayIsoDate();
    if (!(Number(pos.target1) > 0)) pos.target1 = roundPrice2(Math.max(pos.buyPrice, curPx) * 1.12);
    if (!(Number(pos.target2) > 0)) pos.target2 = roundPrice2(Math.max(pos.buyPrice, curPx) * 1.25);
    pos.planLocked = true;
  } else if (recSl > currentActive) {
    pos.trailingStopLoss = recSl;
  } else {
    // Allow tightening when user explicitly applies advisor stop
    pos.trailingStopLoss = recSl;
    if (pos.initialStopLoss > recSl) pos.initialStopLoss = recSl;
  }

  savePortfolioPositions();
  renderPortfolio();
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = `🛡️ Locked Advisor Stop-Loss for ${pos.symbol} at ₹${recSl.toFixed(2)} (${adv.recommendedStopReason || 'Advisor Floor'}).`;
  }
  if (pos.zerodhaGttId && typeof placeOrUpdateZerodhaGttForPosition === 'function') {
    placeOrUpdateZerodhaGttForPosition(pos.id);
  }
}

function renderPortfolioAdvisorTriage() {
  const box = document.getElementById('portfolio-advisor-triage');
  const rotEl = document.getElementById('portfolio-advisor-rotation');
  if (!box) return;
  const rep = portfolioAdviceReport;
  if (!rep || !rep.totalEvaluated) {
    box.innerHTML = '<div style="font-size:0.78rem; color:#94a3b8;">Click <b>🧠 Audit Hold vs Sell</b> to get clear Sell / Trim / Hold directions for every holding.</div>';
    if (rotEl) rotEl.hidden = true;
    return;
  }

  const fmtLakhs = v => {
    const n = Number(v || 0);
    return `${n < 0 ? '-' : ''}₹${Math.abs(n).toLocaleString('en-IN', { maximumFractionDigits: 0 })}`;
  };
  const items = (rep.items || []).filter(x => !(portfolioHideDust && x.isMicroDust));
  const sumBucket = cat => {
    const sub = items.filter(x => x.verdictCategory === cat);
    return { cnt: sub.length, val: sub.reduce((s, x) => s + Number(x.positionValueInr || 0), 0) };
  };
  const sSell = sumBucket('SELL'), sTrim = sumBucket('TRIM'), sWatch = sumBucket('WATCH'), sHold = sumBucket('HOLD');
  const cards = [
    { key: 'SELL', title: '🔴 SELL NOW', sub: 'Cut Loss / Lock Profit', cnt: sSell.cnt, val: sSell.val, border: 'rgba(239,68,68,0.65)', bg: 'rgba(239,68,68,0.12)', txt: '#f87171' },
    { key: 'TRIM', title: '🟠 BOOK 50% / ROTATE', sub: 'Trim Gain / Exit Dead Money', cnt: sTrim.cnt, val: sTrim.val, border: 'rgba(245,158,11,0.65)', bg: 'rgba(245,158,11,0.12)', txt: '#fbbf24' },
    { key: 'WATCH', title: '🟡 HOLD · TIGHT STOP', sub: 'Respect Line in the Sand', cnt: sWatch.cnt, val: sWatch.val, border: 'rgba(56,189,248,0.55)', bg: 'rgba(56,189,248,0.10)', txt: '#38bdf8' },
    { key: 'HOLD', title: '🟢 STRONG HOLD', sub: 'Ride Stage-2 Winners', cnt: sHold.cnt, val: sHold.val, border: 'rgba(16,185,129,0.6)', bg: 'rgba(16,185,129,0.12)', txt: '#34d399' }
  ];

  box.innerHTML = cards.map(c => {
    const active = portfolioAdviceFilter === c.key;
    return `
      <div onclick="setPortfolioAdviceFilter('${c.key}')" style="cursor:pointer; padding:0.6rem 0.75rem; border-radius:8px; background:${active ? c.bg : 'rgba(15,23,42,0.72)'}; border:${active ? '2px' : '1px'} solid ${c.border}; transition:all 0.15s;">
        <div style="display:flex; justify-content:space-between; align-items:center;">
          <span style="font-size:0.75rem; font-weight:800; color:${c.txt};">${c.title}</span>
          <span style="font-size:1.05rem; font-weight:800; font-family:monospace; color:#f8fafc;">${c.cnt}</span>
        </div>
        <div style="font-size:0.72rem; color:#cbd5e1; margin-top:2px; font-family:monospace;">Value: <b>${fmtLakhs(c.val)}</b></div>
        <div style="font-size:0.68rem; color:#94a3b8; margin-top:1px;">${c.sub}${active ? ' · (Filtered)' : ''}</div>
      </div>
    `;
  }).join('');

  if (rotEl) {
    const ideas = rep.topRotationCandidates || [];
    if (ideas.length > 0 && (rep.sellNowCount > 0 || rep.trimOrRotateCount > 0)) {
      rotEl.hidden = false;
      rotEl.innerHTML = `🔄 <b>Capital Rotation Ideas (Today's Validated Evo + Early SM Leaders):</b> ${ideas.map(x => `<span style="display:inline-block; margin:2px 4px; padding:1px 6px; border-radius:4px; background:rgba(16,185,129,0.16); border:1px solid rgba(52,211,153,0.45); color:#6ee7b7; font-size:0.72rem;">${escapeHtmlAttr(x)}</span>`).join('')}`;
    } else {
      rotEl.hidden = true;
    }
  }
}

function removePortfolioPosition(id) {
  portfolioPositions = portfolioPositions.filter(position => position.id !== id);
  portfolioQuotes.delete(id);
  portfolioErrors.delete(id);
  portfolioAdviceMap.delete(id);
  savePortfolioPositions();
  renderPortfolio();
  if (typeof updatePositionSizingForCurrentSignal === 'function') {
    updatePositionSizingForCurrentSignal();
  }
}

function formatPortfolioCurrency(value) {
  const n = Number(value || 0);
  const absStr = Math.abs(n).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 });
  return n < 0 ? `-₹${absStr}` : `₹${absStr}`;
}

function lockPortfolioPlanFromModel(id) {
  const pos = portfolioPositions.find(p => p.id === id);
  if (!pos) return;
  const analysis = portfolioQuotes.get(pos.id);
  const plan = deriveLockedPlanFromAnalysis(pos.buyPrice, pos.style || currentTradingMode || 'swing', analysis);
  pos.style = plan.style;
  pos.openedAt = pos.openedAt || getTodayIsoDate();
  pos.maxHoldDays = plan.maxHoldDays;
  pos.initialStopLoss = plan.initialStopLoss;
  pos.trailingStopLoss = plan.trailingStopLoss;
  pos.target1 = plan.target1;
  pos.target2 = plan.target2;
  pos.highestPriceSeen = Math.max(pos.buyPrice, Number(pos.highestPriceSeen || 0), Number(analysis?.currentPrice || 0));
  pos.planLocked = true;
  savePortfolioPositions();
  renderPortfolio();
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = `🔒 Locked trade plan for ${pos.symbol}: SL ₹${pos.initialStopLoss.toFixed(2)} · T1 ₹${pos.target1.toFixed(2)} · T2 ₹${pos.target2.toFixed(2)} (saved to profile).`;
  }
}

function ratchetPortfolioTrailingStop(id, newStop, reason = '') {
  const pos = portfolioPositions.find(p => p.id === id);
  if (!pos) return;
  const targetStop = roundPrice2(newStop);
  const currentActive = Math.max(Number(pos.initialStopLoss || 0), Number(pos.trailingStopLoss || 0));
  if (!(targetStop > currentActive)) return; // Ratchet-only invariant: NEVER move SL down!
  pos.trailingStopLoss = targetStop;
  pos.planLocked = true;
  savePortfolioPositions();
  renderPortfolio();
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = `↑ Ratcheted Active Stop-Loss for ${pos.symbol} from ₹${currentActive.toFixed(2)} → ₹${targetStop.toFixed(2)}${reason ? ` (${reason})` : ''}.`;
  }
  // If linked to a Zerodha OCO GTT, sync the trailed SL to Zerodha automatically!
  if (pos.zerodhaGttId && typeof placeOrUpdateZerodhaGttForPosition === 'function') {
    placeOrUpdateZerodhaGttForPosition(pos.id);
  }
}

function bookPartialTarget1(id) {
  const pos = portfolioPositions.find(p => p.id === id);
  if (!pos) return;
  const analysis = portfolioQuotes.get(pos.id);
  const exitPrice = roundPrice2(Number(analysis?.currentPrice || pos.target1 || pos.buyPrice));
  const totalQty = Number(pos.quantity || 0);
  if (!(totalQty > 0)) return;

  // Book 50% (integer floor when qty >= 2, else 0.5 of fractional/single share)
  const bookQty = totalQty >= 2 ? Math.floor(totalQty / 2) : roundPrice2(totalQty / 2);
  const remainQty = roundPrice2(totalQty - bookQty);
  const realized = roundPrice2((exitPrice - pos.buyPrice) * bookQty);
  const oneR = pos.initialStopLoss > 0 && pos.buyPrice > pos.initialStopLoss ? (pos.buyPrice - pos.initialStopLoss) : 0;
  const rMult = oneR > 0 ? roundPrice2((exitPrice - pos.buyPrice) / oneR) : 0;

  if (typeof journalEntries !== 'undefined' && Array.isArray(journalEntries)) {
    journalEntries.unshift({
      id: `jr-${Date.now()}-${Math.random().toString(36).slice(2, 5)}`,
      closedDate: getTodayIsoDate(),
      symbol: pos.symbol,
      style: pos.style || 'swing',
      quantity: bookQty,
      entryPrice: pos.buyPrice,
      exitPrice,
      netPnl: realized,
      rMultiple: rMult,
      notes: `Partial T1 Scale-Out (50% @ ₹${exitPrice.toFixed(2)}, SL locked to Break-Even ₹${pos.buyPrice.toFixed(2)})`
    });
    if (typeof renderPaperAndJournal === 'function') renderPaperAndJournal();
  }

  pos.quantity = Math.max(0.0001, remainQty);
  pos.target1Booked = true;
  pos.realizedPartialPnl = roundPrice2(Number(pos.realizedPartialPnl || 0) + realized);
  // Pro rule: automatically ratchet Active SL to Break-Even (Entry Price) on T1 booking!
  if (pos.buyPrice > Math.max(Number(pos.initialStopLoss || 0), Number(pos.trailingStopLoss || 0))) {
    pos.trailingStopLoss = roundPrice2(pos.buyPrice);
  }

  savePortfolioPositions();
  renderPortfolio();
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = `🎯 Booked ${bookQty} sh of ${pos.symbol} @ ₹${exitPrice.toFixed(2)} (P&L ${realized >= 0 ? '+' : ''}₹${realized.toFixed(2)}, logged to Trade Journal). Active SL locked at Break-Even ₹${pos.trailingStopLoss.toFixed(2)} for remaining ${pos.quantity} sh.`;
  }
}

function closePortfolioPositionToJournal(id) {
  const idx = portfolioPositions.findIndex(p => p.id === id);
  if (idx === -1) return;
  const pos = portfolioPositions[idx];
  const analysis = portfolioQuotes.get(pos.id);
  const exitPrice = roundPrice2(Number(analysis?.currentPrice || pos.buyPrice));
  const netPnl = roundPrice2((exitPrice - pos.buyPrice) * pos.quantity);
  const oneR = pos.initialStopLoss > 0 && pos.buyPrice > pos.initialStopLoss ? (pos.buyPrice - pos.initialStopLoss) : 0;
  const rMult = oneR > 0 ? roundPrice2((exitPrice - pos.buyPrice) / oneR) : 0;

  if (typeof journalEntries !== 'undefined' && Array.isArray(journalEntries)) {
    journalEntries.unshift({
      id: `jr-${Date.now()}-${Math.random().toString(36).slice(2, 5)}`,
      closedDate: getTodayIsoDate(),
      symbol: pos.symbol,
      style: pos.style || 'swing',
      quantity: pos.quantity,
      entryPrice: pos.buyPrice,
      exitPrice,
      netPnl,
      rMultiple: rMult,
      notes: pos.notes ? `Portfolio Close · ${pos.notes}` : `Portfolio Exit (${pos.target1Booked ? 'Runner Balance' : 'Full Position'})`
    });
    if (typeof renderPaperAndJournal === 'function') renderPaperAndJournal();
  }

  portfolioPositions.splice(idx, 1);
  portfolioQuotes.delete(id);
  portfolioErrors.delete(id);
  savePortfolioPositions();
  renderPortfolio();
  if (typeof updatePositionSizingForCurrentSignal === 'function') {
    updatePositionSizingForCurrentSignal();
  }
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = `✓ Closed ${pos.symbol} @ ₹${exitPrice.toFixed(2)} (Net P&L ${netPnl >= 0 ? '+' : ''}₹${netPnl.toFixed(2)}, ${rMult >= 0 ? '+' : ''}${rMult}R) and logged to Trade Journal.`;
  }
}

function openEditPositionModal(id) {
  const pos = portfolioPositions.find(p => p.id === id);
  if (!pos) return;
  const modal = document.getElementById('edit-position-overlay');
  if (!modal) return;

  const analysis = portfolioQuotes.get(pos.id);
  const fallbackPlan = (!pos.planLocked || !(pos.initialStopLoss > 0))
    ? deriveLockedPlanFromAnalysis(pos.buyPrice, pos.style || currentTradingMode || 'swing', analysis)
    : null;

  const initSl = pos.initialStopLoss > 0 ? pos.initialStopLoss : (fallbackPlan?.initialStopLoss || roundPrice2(pos.buyPrice * 0.94));
  const trailSl = pos.trailingStopLoss > 0 ? Math.max(initSl, pos.trailingStopLoss) : initSl;
  const t1 = pos.target1 > 0 ? pos.target1 : (fallbackPlan?.target1 || roundPrice2(pos.buyPrice * 1.1));
  const t2 = pos.target2 > 0 ? pos.target2 : (fallbackPlan?.target2 || roundPrice2(pos.buyPrice * 1.18));

  document.getElementById('edit-pos-title').textContent = `🔒 Locked Trade Plan — ${pos.symbol}`;
  document.getElementById('edit-pos-subtitle').textContent = `${pos.name || pos.symbol} · Saved to your profile (${activeUserProfile?.displayName || 'local'}) so tomorrow's price never shifts your targets.`;
  document.getElementById('ep-id').value = pos.id;
  document.getElementById('ep-buy').value = pos.buyPrice;
  document.getElementById('ep-qty').value = pos.quantity;
  document.getElementById('ep-style').value = pos.style || 'swing';
  document.getElementById('ep-opened').value = pos.openedAt || getTodayIsoDate();
  document.getElementById('ep-max-days').value = pos.maxHoldDays || (pos.style === 'positional' ? 45 : 15);
  document.getElementById('ep-init-sl').value = initSl;
  document.getElementById('ep-trail-sl').value = trailSl;
  document.getElementById('ep-t1').value = t1;
  document.getElementById('ep-t2').value = t2;
  document.getElementById('ep-notes').value = pos.notes || '';

  modal.hidden = false;
  syncBodyModalLock();
}

function closeEditPositionModal() {
  const modal = document.getElementById('edit-position-overlay');
  if (modal) modal.hidden = true;
  syncBodyModalLock();
}

async function fillEditPositionFromLiveModel() {
  const id = document.getElementById('ep-id')?.value;
  const pos = portfolioPositions.find(p => p.id === id);
  if (!pos) return;
  const buy = Number(document.getElementById('ep-buy')?.value || pos.buyPrice);
  const style = document.getElementById('ep-style')?.value || 'swing';

  let analysis = portfolioQuotes.get(pos.id);
  if (!analysis) {
    try {
      const res = await fetch(`/api/stocks/${encodeURIComponent(pos.symbol)}?range=3mo&regime=${currentMarketRegime}`);
      if (res.ok) {
        analysis = await res.json();
        portfolioQuotes.set(pos.id, analysis);
      }
    } catch {}
  }

  const plan = deriveLockedPlanFromAnalysis(buy, style, analysis);
  document.getElementById('ep-max-days').value = plan.maxHoldDays;
  document.getElementById('ep-init-sl').value = plan.initialStopLoss;
  document.getElementById('ep-trail-sl').value = Math.max(plan.initialStopLoss, Number(pos.trailingStopLoss || 0));
  document.getElementById('ep-t1').value = plan.target1;
  document.getElementById('ep-t2').value = plan.target2;
}

function saveEditedPortfolioPosition(event) {
  event.preventDefault();
  const id = document.getElementById('ep-id')?.value;
  const pos = portfolioPositions.find(p => p.id === id);
  if (!pos) return;

  const buyPrice = roundPrice2(Number(document.getElementById('ep-buy').value));
  const quantity = Number(document.getElementById('ep-qty').value);
  const style = document.getElementById('ep-style').value === 'positional' ? 'positional' : 'swing';
  const openedAt = document.getElementById('ep-opened').value || getTodayIsoDate();
  const maxHoldDays = Math.max(3, Math.round(Number(document.getElementById('ep-max-days').value) || (style === 'positional' ? 45 : 15)));
  const initSl = roundPrice2(Number(document.getElementById('ep-init-sl').value));
  const rawTrail = roundPrice2(Number(document.getElementById('ep-trail-sl').value));
  const trailSl = Math.max(initSl, rawTrail); // Ratchet invariant: Active SL >= Initial SL
  const t1 = roundPrice2(Number(document.getElementById('ep-t1').value));
  const t2 = roundPrice2(Number(document.getElementById('ep-t2').value || 0));
  const notes = (document.getElementById('ep-notes').value || '').trim();

  if (!(buyPrice > 0) || !(quantity > 0) || !(initSl > 0) || !(t1 > 0)) return;

  pos.buyPrice = buyPrice;
  pos.quantity = quantity;
  pos.style = style;
  pos.openedAt = openedAt;
  pos.maxHoldDays = maxHoldDays;
  pos.initialStopLoss = initSl;
  pos.trailingStopLoss = trailSl;
  pos.target1 = t1;
  pos.target2 = t2;
  pos.highestPriceSeen = Math.max(buyPrice, Number(pos.highestPriceSeen || 0));
  pos.planLocked = true;
  pos.notes = notes;

  savePortfolioPositions();
  closeEditPositionModal();
  renderPortfolio();
  const notice = document.getElementById('portfolio-notice');
  if (notice) {
    notice.textContent = `🔒 Saved locked plan for ${pos.symbol} to profile: Active SL ₹${pos.trailingStopLoss.toFixed(2)} · T1 ₹${pos.target1.toFixed(2)} · T2 ₹${pos.target2.toFixed(2)}.`;
  }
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
    cell.colSpan = 8;
    cell.className = 'portfolio-empty';
    cell.textContent = 'No open positions yet. Add a stock above to freeze its entry Stop-Loss (1R), Target 1, and Target 2 in your profile.';
    row.appendChild(cell);
    tbody.appendChild(row);
  }

  const displayPositions = [...portfolioPositions].filter(position => {
    const adv = portfolioAdviceMap.get(position.id);
    if (portfolioHideDust && adv?.isMicroDust) return false;
    if (portfolioBucketFilter !== 'ALL') {
      const b = position.bucket || adv?.resolvedBucket || (position.planLocked ? 'trading' : 'core');
      if (b !== portfolioBucketFilter) return false;
    }
    if (portfolioAdviceFilter === 'ALL') return true;
    if (!adv) return false;
    return adv.verdictCategory === portfolioAdviceFilter;
  });

  if (portfolioSortByUrgency && portfolioAdviceMap.size > 0) {
    displayPositions.sort((a, b) => {
      const aa = portfolioAdviceMap.get(a.id);
      const ab = portfolioAdviceMap.get(b.id);
      const ua = aa ? Number(aa.urgencyRank ?? 9) : 9;
      const ub = ab ? Number(ab.urgencyRank ?? 9) : 9;
      if (ua !== ub) return ua - ub;
      return (Number(ab?.positionValueInr ?? 0)) - (Number(aa?.positionValueInr ?? 0));
    });
  }

  // First accumulate portfolio-wide summary totals across ALL holdings (separating Active Trading vs Core Demat!)
  let pricedAllCount = 0;
  let tradingCount = 0;
  let coreCount = 0;
  let tradingExpValue = 0;
  portfolioPositions.forEach(position => {
    const analysis = portfolioQuotes.get(position.id);
    const adv = portfolioAdviceMap.get(position.id);
    const price = analysis && Number(analysis.currentPrice) > 0
      ? Number(analysis.currentPrice)
      : (adv && adv.dataAvailable && Number(adv.currentPrice) > 0 ? Number(adv.currentPrice) : null);
    const qty = Number(position.quantity);
    const buyPrice = Number(position.buyPrice);
    const posValue = (price ?? buyPrice) * qty;
    const rawSec = analysis?.sector || position.sector || 'Other';
    const sector = (adv?.resolvedSector && (!rawSec || rawSec === 'Indian Equity' || rawSec === 'Other')) ? adv.resolvedSector : rawSec;
    const b = position.bucket || adv?.resolvedBucket || (position.planLocked ? 'trading' : 'core');
    if (b === 'core') coreCount++;
    else {
      tradingCount++;
      tradingExpValue += posValue;
      sectorTotals.set(sector, (sectorTotals.get(sector) || 0) + posValue);
    }

    const isLocked = Boolean(position.planLocked && position.initialStopLoss > 0);
    const activeSl = isLocked
      ? Math.max(Number(position.initialStopLoss || 0), Number(position.trailingStopLoss || 0))
      : Number(adv?.recommendedStopLoss ?? 0);
    if (activeSl > 0 && b !== 'core') {
      const refPrice = price ?? buyPrice;
      openStopRisk += Math.max(0, (refPrice - activeSl) * qty);
    }
    if (price !== null) {
      pricedAllCount++;
      currentValue += posValue;
      unrealizedPnl += (price - buyPrice) * qty;
    }
  });

  if (portfolioPositions.length > 0 && displayPositions.length === 0) {
    const row = document.createElement('tr');
    const cell = document.createElement('td');
    cell.colSpan = 8;
    cell.className = 'portfolio-empty';
    cell.textContent = `No holdings currently fall into the "${portfolioAdviceFilter}" bucket. Click Show All above to view all ${portfolioPositions.length} holdings.`;
    row.appendChild(cell);
    tbody.appendChild(row);
  }

  displayPositions.forEach(position => {
    const analysis = portfolioQuotes.get(position.id);
    const adv = portfolioAdviceMap.get(position.id);
    const price = analysis && Number(analysis.currentPrice) > 0
      ? Number(analysis.currentPrice)
      : (adv && adv.dataAvailable && Number(adv.currentPrice) > 0 ? Number(adv.currentPrice) : null);
    const posStyle = position.style === 'positional' ? 'positional' : 'swing';
    const liveSignal = analysis
      ? (posStyle === 'positional' ? analysis.positionalSignal : analysis.swingSignal)
      : null;
    const liveAction = liveSignal ? (liveSignal.action || 'Unavailable') : 'Unavailable';
    const dq = analysis?.dataQuality || {};
    const freshness = analysis ? (dq.freshnessStatus || (analysis?.isLiveSource ? 'Live' : 'EndOfDay')) : (adv?.dataAvailable ? 'Audit 1Y' : 'Pending');

    const qty = Number(position.quantity);
    const buyPrice = Number(position.buyPrice);
    const sector = analysis?.sector || position.sector || 'Other';

    const isLocked = Boolean(position.planLocked && position.initialStopLoss > 0);
    const initSl = isLocked ? Number(position.initialStopLoss) : Number(adv?.recommendedStopLoss || liveSignal?.stopLoss || 0);
    const activeSl = isLocked
      ? Math.max(Number(position.initialStopLoss || 0), Number(position.trailingStopLoss || 0))
      : Number(adv?.recommendedStopLoss || liveSignal?.stopLoss || 0);
    const target1 = isLocked ? Number(position.target1 || 0) : Number(liveSignal?.target1 ?? 0);
    const target2 = isLocked ? Number(position.target2 || 0) : Number(liveSignal?.target2 ?? 0);
    const highest = Math.max(buyPrice, Number(position.highestPriceSeen || 0), Number(adv?.peakPrice || 0), price ?? 0);
    const daysHeld = getDaysHeld(position.openedAt);
    const maxDays = Number(position.maxHoldDays || (posStyle === 'positional' ? 45 : 15));

    const pnl = price === null ? null : (price - buyPrice) * qty;
    const pnlPercent = price === null ? null : ((price - buyPrice) / buyPrice) * 100;
    // P0 Fix: Guard tiny 1R denominator (min 1.5% stop width) so tight stops like ABBOTINDIA (0.63%) don't distort to +7.15R!
    const rawOneR = isLocked && initSl > 0 && buyPrice > initSl ? (buyPrice - initSl) : 0;
    const oneR = rawOneR > 0 ? Math.max(rawOneR, buyPrice * 0.015) : 0;
    const rMultiple = (price !== null && oneR > 0) ? (price - buyPrice) / oneR : null;

    const suggestedTrail = isLocked ? computeSuggestedTrailingStop(position, analysis) : null;
    const row = document.createElement('tr');
    if (adv?.verdictCategory === 'SELL') row.style.background = 'rgba(239,68,68,0.06)';
    else if (adv?.verdictCategory === 'TRIM') row.style.background = 'rgba(245,158,11,0.05)';
    else if (adv?.verdictCategory === 'HOLD') row.style.background = 'rgba(16,185,129,0.04)';

    // Col 1: Stock & Plan
    const tdStock = document.createElement('td');
    const resolvedBucket = position.bucket || adv?.resolvedBucket || (isLocked ? 'trading' : 'core');
    const isCore = resolvedBucket === 'core';
    const styleBadge = isCore ? '' : (posStyle === 'positional' ? '<span class="badge-mini">🎯 POS</span> ' : '<span class="badge-mini">⚡ SWING</span> ');
    const lockTag = isLocked
      ? `<span class="badge-mini" style="border-color:#10b981; color:#34d399;">🔒 LOCKED</span>`
      : `<span class="badge-mini" style="border-color:#f59e0b; color:#fbbf24;">🔓 UNLOCKED</span>`;
    const holdTxt = isCore
      ? `Long-Term Demat${position.openedAt ? ` · Synced ${position.openedAt}` : ''}`
      : (daysHeld !== null
          ? `Held ${daysHeld}d / ${maxDays}d${position.openedAt ? ` · Since ${position.openedAt}` : ''}`
          : `Max hold ${maxDays}d · Click Lock Plan to set date`);
    const gttTag = position.zerodhaGttId
      ? `<span class="badge-mini" style="border-color:#f97316; color:#fb923c;">🟠 GTT #${position.zerodhaGttId}</span>`
      : '';
    const bucketBadge = isCore
      ? `<span class="badge-mini" style="border-color:#a855f7; color:#c084fc;">🏛️ CORE</span>`
      : `<span class="badge-mini" style="border-color:#38bdf8; color:#38bdf8;">⚡ TRADING</span>`;
    const dustBadge = adv?.isMicroDust
      ? `<span class="badge-mini" style="border-color:#64748b; color:#94a3b8;">🪙 DUST</span>`
      : '';
    const corpBadge = adv?.corporateActionWarning
      ? `<div class="pos-meta-line" style="color:#fbbf24; font-weight:700;">⚠️ ${escapeHtmlAttr(adv.corporateActionWarning)}</div>`
      : '';
    const dispSector = (adv?.resolvedSector && (!sector || sector === 'Indian Equity' || sector === 'Other')) ? adv.resolvedSector : sector;
    tdStock.innerHTML = `
      <strong>${escapeHtmlAttr(position.symbol)} ${bucketBadge} ${styleBadge}${lockTag} ${gttTag} ${dustBadge}</strong>
      <span>${escapeHtmlAttr(position.name || position.symbol)} · ${escapeHtmlAttr(dispSector)}</span>
      <div class="pos-meta-line">${escapeHtmlAttr(holdTxt)}${position.notes ? ` · ${escapeHtmlAttr(position.notes)}` : ''}</div>
      ${corpBadge}
    `;
    row.appendChild(tdStock);

    // Col 2: Qty & Entry
    const tdEntry = document.createElement('td');
    tdEntry.innerHTML = `
      <div><b>${qty.toLocaleString('en-IN', { maximumFractionDigits: 4 })} sh</b> @ ${formatPortfolioCurrency(buyPrice)}</div>
      <div class="pos-meta-line">Break-even: <span class="portfolio-break-even">${formatPortfolioCurrency(buyPrice)}</span>${oneR > 0 ? ` · 1R = ₹${oneR.toFixed(1)}` : ''}</div>
    `;
    row.appendChild(tdEntry);

    // Col 3: Current & High Watermark
    const tdPrice = document.createElement('td');
    if (price === null) {
      tdPrice.innerHTML = `<div>${portfolioErrors.has(position.id) ? 'Unavailable' : 'Not refreshed'}</div>`;
    } else {
      tdPrice.innerHTML = `
        <div><b data-live-port-price="${escapeHtmlAttr(position.id)}">${formatPortfolioCurrency(price)}</b>${portfolioErrors.has(position.id) ? ' <span class="portfolio-status-warning">(stale)</span>' : ''}</div>
        <div class="pos-meta-line" data-live-port-src="${escapeHtmlAttr(position.id)}">High: ${formatPortfolioCurrency(highest)} · ${escapeHtmlAttr(freshness)}${dq.isCached ? ' (Cached)' : ''}</div>
      `;
    }
    row.appendChild(tdPrice);

    // Col 4: Unrealized P&L + R-Multiple + Partial Booked
    const tdPnl = document.createElement('td');
    if (pnl === null) {
      tdPnl.textContent = '--';
    } else {
      const pnlCls = pnl >= 0 ? 'portfolio-positive' : 'portfolio-negative';
      const rHtml = rMultiple !== null
        ? `<div><span class="pos-r-pill ${rMultiple >= 0 ? 'pos' : 'neg'}">${rMultiple >= 0 ? '+' : ''}${rMultiple.toFixed(2)}R</span></div>`
        : '';
      const partialHtml = Number(position.realizedPartialPnl || 0) !== 0
        ? `<div class="pos-meta-line">Booked T1: <b class="${position.realizedPartialPnl >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${position.realizedPartialPnl >= 0 ? '+' : ''}${formatPortfolioCurrency(position.realizedPartialPnl)}</b></div>`
        : '';
      tdPnl.innerHTML = `
        <div class="${pnlCls}" style="font-weight:700;" data-live-port-pnl="${escapeHtmlAttr(position.id)}">${pnl >= 0 ? '+' : ''}${formatPortfolioCurrency(pnl)} (${pnlPercent >= 0 ? '+' : ''}${pnlPercent.toFixed(2)}%)</div>
        ${rHtml}${partialHtml}
      `;
    }
    row.appendChild(tdPnl);

    // Col 5: Active Stop-Loss (Ratchet ↑ Only)
    const tdSl = document.createElement('td');
    const isBreakEvenProtected = isLocked && activeSl >= buyPrice;
    const slDeltaFromInit = isLocked && initSl > 0 && activeSl > initSl + 0.05;
    tdSl.innerHTML = `
      <div class="${isBreakEvenProtected ? 'portfolio-positive' : 'portfolio-model-stop'}" style="font-weight:700;">
        ${activeSl > 0 ? formatPortfolioCurrency(activeSl) : '--'}
        ${isBreakEvenProtected ? ' <span class="badge-mini" style="border-color:#10b981; color:#34d399;">🛡️ RISK-FREE</span>' : ''}
      </div>
      <div class="pos-meta-line">
        ${isLocked
          ? (slDeltaFromInit ? `Initial SL: ${formatPortfolioCurrency(initSl)} (Trailed ↑)` : 'Frozen Initial SL (Ratchet ↑ only)')
          : 'Live model ref (click Lock Plan)'}
      </div>
      ${suggestedTrail ? `<div class="pos-meta-line" style="color:#34d399; font-weight:700;">↑ Trail ready: ${formatPortfolioCurrency(suggestedTrail.price)} (${escapeHtmlAttr(suggestedTrail.reason)})</div>` : ''}
    `;
    row.appendChild(tdSl);

    // Col 6: Locked Targets (T1 / T2)
    const tdTargets = document.createElement('td');
    tdTargets.innerHTML = `
      <div>
        T1: <b style="color:var(--bullish);">${target1 > 0 ? formatPortfolioCurrency(target1) : '--'}</b>
        ${position.target1Booked ? '<span class="badge-mini" style="border-color:#10b981; color:#34d399;">✓ 50% BOOKED</span>' : ''}
      </div>
      <div class="pos-meta-line">
        T2: <b>${target2 > 0 ? formatPortfolioCurrency(target2) : '--'}</b>
        ${isLocked ? ' · Fixed to Entry' : ' · Live ref'}
      </div>
    `;
    row.appendChild(tdTargets);

    // Col 7: Emotion-Proof Hold / Sell Direction & Bias Guard
    const tdStatus = document.createElement('td');
    if (adv && adv.dataAvailable) {
      const badgeCls = adv.verdictCategory === 'SELL' ? 'extreme-bad'
        : adv.verdictCategory === 'TRIM' ? 'hold'
        : adv.verdictCategory === 'HOLD' ? 'strong-buy'
        : 'buy';
      const fcColor = adv.wouldBuyFreshToday === 'YES' ? '#34d399' : (adv.wouldBuyFreshToday === 'WAIT' ? '#fbbf24' : '#f87171');
      const mathTag = Number(adv.pnlPct) < 0
        ? `Needs <b>+${Number(adv.breakevenClimbNeededPct).toFixed(0)}%</b> to break even`
        : (Number(adv.drawdownFromPeakPct) >= 2 ? `Off peak <b>-${Number(adv.drawdownFromPeakPct).toFixed(1)}%</b> (${Number(adv.profitGivebackPct).toFixed(0)}% gain back)` : `Near peak`);
      const extraBits = [
        `<span style="color:${fcColor};">Fresh-Cash: <b>${adv.freshCashScore}/100 (${escapeHtmlAttr(adv.wouldBuyFreshToday)})</b></span>`,
        `<span>${escapeHtmlAttr(adv.marketStage)}</span>`,
        `<span>60D RS <b>${Number(adv.rs60dVsNiftyPct) >= 0 ? '+' : ''}${Number(adv.rs60dVsNiftyPct).toFixed(1)}%</b></span>`,
        adv.deliveryPct != null ? `<span>Deliv <b>${Number(adv.deliveryPct).toFixed(0)}%</b></span>` : null,
        Number(adv.distributionScore) >= 55 ? `<span style="color:#f87171;">⚠️ Dist ${adv.distributionScore}</span>` : null,
        adv.isEvoEarlySmartMoney ? `<span style="color:#34d399;">🔥 Evo+EarlySM</span>` : null
      ].filter(Boolean).join(' · ');

      tdStatus.innerHTML = `
        <div style="display:flex; align-items:center; gap:0.35rem; flex-wrap:wrap;">
          <span class="tbl-badge ${badgeCls}" style="font-weight:800;">${escapeHtmlAttr(adv.verdictLabel)}</span>
          <span class="badge-mini" style="border-color:rgba(148,163,184,0.45); color:#e2e8f0;">${escapeHtmlAttr(adv.biasGuardTag)}</span>
        </div>
        <div style="font-size:0.75rem; color:#f1f5f9; margin-top:3px; line-height:1.35;">${escapeHtmlAttr(adv.headlineAction)}</div>
        <div class="pos-meta-line" style="margin-top:3px;">${mathTag} · Floor: <b style="color:#38bdf8;">${formatPortfolioCurrency(adv.recommendedStopLoss)}</b> (${escapeHtmlAttr(adv.recommendedStopReason)})</div>
        <div class="pos-meta-line" style="margin-top:2px;">${extraBits}</div>
      `;
    } else if (portfolioErrors.has(position.id)) {
      tdStatus.innerHTML = `<span class="portfolio-status-error">${escapeHtmlAttr(price === null ? 'Quote unavailable' : 'Refresh failed')}: ${escapeHtmlAttr(portfolioErrors.get(position.id))}</span>`;
    } else if (price === null) {
      tdStatus.innerHTML = `<span class="pos-meta-line">Click <b>🧠 Audit Hold vs Sell</b> or wait for refresh...</span>`;
    } else {
      let badgeCls = 'buy';
      let exitHeadline = '✓ ACTIVE IN PLAN';
      let exitDetail = isLocked ? 'Holding within locked SL & target rails.' : 'Click 🧠 Audit Hold vs Sell for direction.';

      if (activeSl > 0 && price <= activeSl) {
        badgeCls = 'extreme-bad';
        exitHeadline = '🛑 STOP LOSS HIT';
        exitDetail = `Price ${formatPortfolioCurrency(price)} breached Active SL ${formatPortfolioCurrency(activeSl)} — execute exit.`;
      } else if (target2 > 0 && price >= target2) {
        badgeCls = 'extreme-good';
        exitHeadline = '🏆 TARGET 2 HIT';
        exitDetail = `Extended runner target ${formatPortfolioCurrency(target2)} achieved — book remaining or trail tightly.`;
      } else if (target1 > 0 && !position.target1Booked && price >= target1) {
        badgeCls = 'strong-buy';
        exitHeadline = '🎯 TARGET 1 HIT';
        exitDetail = `Reached frozen T1 ${formatPortfolioCurrency(target1)} — Book 50% & lock SL to Break-Even.`;
      } else if (isLocked && daysHeld !== null && daysHeld >= maxDays && !position.target1Booked) {
        badgeCls = 'hold';
        exitHeadline = `⏱️ TIME STOP (${daysHeld}d/${maxDays}d)`;
        exitDetail = `Capital tied up ${daysHeld} days without hitting T1 — review exit/rotation.`;
      } else if (position.target1Booked) {
        badgeCls = 'strong-buy';
        exitHeadline = '🛡️ RUNNER (T1 BOOKED)';
        exitDetail = `Trailing remaining ${qty} sh toward T2 ${target2 > 0 ? formatPortfolioCurrency(target2) : '--'}.`;
      }

      const thesisBroken = /SELL|AVOID|CASH/i.test(liveAction);
      const thesisHtml = `<div class="pos-meta-line" style="color:${thesisBroken ? '#f87171' : '#94a3b8'};">Live Thesis: <b>${escapeHtmlAttr(liveAction)}</b>${thesisBroken ? ' ⚠️ (Early Exit Review)' : ''}</div>`;

      tdStatus.innerHTML = `
        <span class="tbl-badge ${badgeCls}">${exitHeadline}</span>
        <div class="pos-meta-line">${exitDetail}</div>
        ${thesisHtml}
      `;
    }
    row.appendChild(tdStatus);

    // Col 8: Actions
    const tdActions = document.createElement('td');
    const wrap = document.createElement('div');
    wrap.className = 'pos-actions-wrap';

    const makeBtn = (label, cls, handler, title = '') => {
      const b = document.createElement('button');
      b.type = 'button';
      b.className = `portfolio-action-button ${cls}`.trim();
      b.textContent = label;
      if (title) b.title = title;
      b.addEventListener('click', handler);
      return b;
    };

    if (adv && adv.dataAvailable && Number(adv.recommendedStopLoss) > 0 && (!isLocked || Number(adv.recommendedStopLoss) > activeSl + 0.5)) {
      wrap.appendChild(makeBtn(
        `🛡️ Lock Advisor SL ₹${Number(adv.recommendedStopLoss).toFixed(1)}`,
        'trail',
        () => applyAdvisorRecommendedStop(position.id),
        `Lock/trail your Stop-Loss to ₹${Number(adv.recommendedStopLoss).toFixed(2)} (${adv.recommendedStopReason})`
      ));
    } else if (!isLocked) {
      wrap.appendChild(makeBtn('🔒 Lock Plan', 'trail', () => lockPortfolioPlanFromModel(position.id), 'Freeze current model SL, Target 1, and Target 2 into your profile'));
    }

    if (adv?.verdictCode === 'TRIM_BOOK_PROFIT' || (isLocked && !position.target1Booked && price !== null && target1 > 0 && price >= target1 * 0.995)) {
      wrap.appendChild(makeBtn('🎯 Book 50%', 'book', () => bookPartialTarget1(position.id), 'Book 50% profit to Trade Journal and lock Stop-Loss at Break-Even'));
    }

    if (suggestedTrail) {
      wrap.appendChild(makeBtn(`↑ Trail SL ₹${suggestedTrail.price.toFixed(1)}`, 'trail', () => ratchetPortfolioTrailingStop(position.id, suggestedTrail.price, suggestedTrail.reason), suggestedTrail.reason));
    }

    if (typeof openZerodhaOrderTicket === 'function') {
      wrap.appendChild(makeBtn('🔴 Sell (Kite)', 'remove', () => openZerodhaOrderTicket({
        symbol: position.symbol,
        side: 'SELL',
        quantity: Math.max(1, Math.round(qty)),
        price: price ?? buyPrice,
        style: posStyle,
        portfolioPositionId: position.id
      }), 'Open confirmed Zerodha Kite SELL ticket for this holding'));
    }

    if (isLocked && typeof placeOrUpdateZerodhaGttForPosition === 'function') {
      wrap.appendChild(makeBtn(position.zerodhaGttId ? '🟠 Sync GTT' : '🟠 Set GTT', '', () => placeOrUpdateZerodhaGttForPosition(position.id), 'Place or update 2-leg OCO GTT (SL + Target) on Zerodha Kite'));
    }

    wrap.appendChild(makeBtn(resolvedBucket === 'core' ? '⚡ Move→Trading' : '🏛️ Move→Core', '', () => togglePositionBucket(position.id), 'Toggle between Active Trading (counted in 10-slot risk cap) and Core Long-Term Demat'));
    wrap.appendChild(makeBtn('✏️ Edit Plan', '', () => openEditPositionModal(position.id), 'Edit frozen Entry, SL, Trailing SL, Target 1, Target 2, and Max Hold Days'));
    wrap.appendChild(makeBtn('✓ Close → Journal', '', () => closePortfolioPositionToJournal(position.id), 'Close remaining shares at current price and log P&L + R-multiple to Trade Journal'));
    wrap.appendChild(makeBtn('Analyze', '', () => {
      document.getElementById('symbol-search').value = position.symbol;
      switchDashboardTab('analysis');
      loadStock(position.symbol);
    }));
    wrap.appendChild(makeBtn('Remove', 'remove', () => removePortfolioPosition(position.id)));

    tdActions.appendChild(wrap);
    row.appendChild(tdActions);
    tbody.appendChild(row);
  });

  document.getElementById('portfolio-invested').textContent = formatPortfolioCurrency(invested);
  const pricedCount = pricedAllCount;
  document.getElementById('portfolio-current-value').textContent = pricedCount ? formatPortfolioCurrency(currentValue) : '--';
  const pnlElement = document.getElementById('portfolio-pnl');
  pnlElement.textContent = pricedCount ? formatPortfolioCurrency(unrealizedPnl) : '--';
  pnlElement.classList.toggle('portfolio-positive', pricedCount > 0 && unrealizedPnl >= 0);
  pnlElement.classList.toggle('portfolio-negative', pricedCount > 0 && unrealizedPnl < 0);

  // Portfolio Risk Exposure & Sector Exposure summary (strictly separates Active Trading vs Core Demat!)
  const expPct = riskCfg.capital > 0 ? (tradingExpValue / riskCfg.capital) * 100 : 0;
  const openRiskPct = riskCfg.capital > 0 ? (openStopRisk / riskCfg.capital) * 100 : 0;
  const expEl = document.getElementById('portfolio-exposure-pct');
  const riskEl = document.getElementById('portfolio-open-risk');
  if (expEl) {
    const coreSuffix = coreCount > 0 ? ` · ${coreCount} Core` : '';
    expEl.textContent = `${expPct.toFixed(1)}% (${tradingCount}/${riskCfg.maxConcurrentPositions} Trading${coreSuffix})`;
    expEl.className = expPct > riskCfg.maxPortfolioExposurePercent || tradingCount > riskCfg.maxConcurrentPositions ? 'portfolio-negative' : '';
  }
  if (riskEl) {
    riskEl.textContent = `${formatPortfolioCurrency(openStopRisk)} (${openRiskPct.toFixed(2)}%)`;
  }

  const sectorBar = document.getElementById('portfolio-sector-exposure');
  window.overCapPortfolioSectors = new Map();
  if (sectorBar) {
    if (sectorTotals.size === 0) {
      sectorBar.innerHTML = '';
    } else {
      sectorBar.innerHTML = Array.from(sectorTotals.entries()).map(([sector, val]) => {
        const pct = riskCfg.capital > 0 ? (val / riskCfg.capital) * 100 : 0;
        const over = pct > riskCfg.maxSectorExposurePercent;
        if (over) window.overCapPortfolioSectors.set(String(sector).toLowerCase(), { sector, pct: pct.toFixed(1), cap: riskCfg.maxSectorExposurePercent });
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
      height: 450,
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
    vwap20Series = chart.addLineSeries({
      color: '#ec4899',
      lineWidth: 1.5,
      lineStyle: LightweightCharts.LineStyle.Dotted,
      title: '20D VWAP'
    });

    // Synchronized MACD (12, 26, 9) Sub-Chart
    const macdContainer = document.getElementById('macd-chart-container');
    if (macdContainer) {
      macdContainer.innerHTML = '';
      macdChart = LightweightCharts.createChart(macdContainer, {
        width: macdContainer.clientWidth || container.clientWidth || 800,
        height: 165,
        layout: {
          background: { color: '#10151f' },
          textColor: '#94a3b8',
          fontSize: 11,
          fontFamily: '-apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif'
        },
        grid: {
          vertLines: { color: 'rgba(36, 47, 64, 0.35)' },
          horzLines: { color: 'rgba(36, 47, 64, 0.35)' }
        },
        crosshair: {
          mode: LightweightCharts.CrosshairMode.Normal,
          vertLine: { color: '#38bdf8', width: 1, style: LightweightCharts.LineStyle.Dotted, labelBackgroundColor: '#0284c7' },
          horzLine: { color: '#64748b', width: 1, style: LightweightCharts.LineStyle.Dotted, labelBackgroundColor: '#334155' }
        },
        rightPriceScale: { borderColor: '#242f40', scaleMargins: { top: 0.14, bottom: 0.14 } },
        timeScale: { borderColor: '#242f40', timeVisible: true, secondsVisible: false }
      });

      macdHistSeries = macdChart.addHistogramSeries({
        priceFormat: { type: 'price', precision: 2, minMove: 0.01 },
        title: 'Hist'
      });
      macdLineSeries = macdChart.addLineSeries({
        color: '#38bdf8',
        lineWidth: 2,
        title: 'MACD'
      });
      macdSignalSeries = macdChart.addLineSeries({
        color: '#f59e0b',
        lineWidth: 1.5,
        title: 'Signal'
      });
      macdLineSeries.createPriceLine({
        price: 0,
        color: 'rgba(148, 163, 184, 0.45)',
        lineWidth: 1,
        lineStyle: LightweightCharts.LineStyle.Dashed,
        axisLabelVisible: false,
        title: '0'
      });

      // Bidirectional time-scale sync between Price chart and MACD chart
      chart.timeScale().subscribeVisibleLogicalRangeChange(range => {
        if (isSyncingChartRange || !range || !macdChart) return;
        isSyncingChartRange = true;
        try { macdChart.timeScale().setVisibleLogicalRange(range); } catch (e) {}
        isSyncingChartRange = false;
      });
      macdChart.timeScale().subscribeVisibleLogicalRangeChange(range => {
        if (isSyncingChartRange || !range || !chart) return;
        isSyncingChartRange = true;
        try { chart.timeScale().setVisibleLogicalRange(range); } catch (e) {}
        isSyncingChartRange = false;
      });
    }

    window.addEventListener('resize', resizeCandlestickChart);
    if (typeof ResizeObserver !== 'undefined') {
      const ro = new ResizeObserver(() => resizeCandlestickChart());
      ro.observe(container);
    }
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
      const wRegNum = Number(info.regimeExposureMultiplier ?? 1.0);
      window.currentRegimeWReg = wRegNum;
      window.currentRegimeBreadthPct = info.nifty500BreadthPct != null ? Number(info.nifty500BreadthPct) : null;
      const wRegTxt = `Sizing w_reg: ${wRegNum.toFixed(2)} (${Math.round(wRegNum * 100)}%${wRegNum <= 0.5 ? ' Throttled' : ''})`;
      const horTxt = `Rec: ${info.recommendedHorizonMode || 'Positional (3–8W)'}`;
      metricsEl.textContent = `${vixTxt} · ${breadthTxt} · ${adTxt} · ${wRegTxt} · ${horTxt}`;
      if (typeof renderBothScreenerTabs === 'function' && typeof bsLatestReport !== 'undefined' && bsLatestReport) {
        renderBothScreenerTabs(bsLatestReport);
      }
    }

    const feedBadge = document.getElementById('global-feed-badge');
    if (feedBadge && info.feedSourceLabel) {
      feedBadge.textContent = `Feed: ${info.feedSourceLabel}`;
      const isLive = String(info.feedSourceLabel).toLowerCase().includes('live');
      feedBadge.style.borderColor = isLive ? 'rgba(16,185,129,0.55)' : 'rgba(245,158,11,0.55)';
      feedBadge.style.color = isLive ? '#34d399' : '#fbbf24';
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
  if (typeof loadUnifiedTopPicks === 'function') loadUnifiedTopPicks(false);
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
  if (typeof loadUnifiedTopPicks === 'function') loadUnifiedTopPicks(false);
}

async function searchStock() {
  const input = document.getElementById('symbol-search');
  const raw = input ? input.value.trim() : '';
  if (!raw) return;

  let target = raw;
  // Resolve shorthand / merged symbols / company names (e.g. "hdfc" -> "HDFCBANK.NS") via ranked search API
  if (!raw.startsWith('^') && !/\.(NS|BO)$/i.test(raw)) {
    try {
      const res = await fetch(`/api/stocks/search?q=${encodeURIComponent(raw)}`);
      if (res.ok) {
        const matches = await res.json();
        if (Array.isArray(matches) && matches.length > 0 && matches[0].symbol) {
          target = matches[0].symbol;
          if (input) input.value = target;
        }
      }
    } catch { /* backend ResolveSymbol also resolves aliases */ }
  }

  loadStock(target);
}

function changeRange(range) {
  if (typeof window.exit1mIntradayMode === 'function') window.exit1mIntradayMode();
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

  const macdStatusEl = document.getElementById('ind-macd-status');
  const mc = ind.macdCrossover || null;
  if (macdStatusEl) {
    if (mc && mc.state && mc.state !== 'Neutral') {
      const tooltipParts = [];
      if (mc.summary) tooltipParts.push(mc.summary);
      if (Array.isArray(mc.supportingFactors) && mc.supportingFactors.length > 0) {
        tooltipParts.push('✔ ' + mc.supportingFactors.join(' | '));
      }
      if (Array.isArray(mc.warningFactors) && mc.warningFactors.length > 0) {
        tooltipParts.push('⚠ ' + mc.warningFactors.join(' | '));
      }
      macdStatusEl.title = tooltipParts.join('\n');

      if (mc.isBullishCrossover) {
        const ageTxt = mc.barsSinceCrossover === 0 ? 'Today' : `${mc.barsSinceCrossover}D`;
        if (mc.isLikelyToSustain) {
          macdStatusEl.className = 'ind-sub macd-sustain';
          macdStatusEl.textContent = `▲ CROSS (${ageTxt}) · SUSTAIN ${mc.sustainabilityScore}%`;
        } else if (mc.isLikelyTemporary) {
          macdStatusEl.className = 'ind-sub macd-temp';
          macdStatusEl.textContent = `⚠ CROSS (${ageTxt}) · TEMPORARY ${mc.sustainabilityScore}%`;
        } else {
          macdStatusEl.className = 'ind-sub macd-confirm';
          macdStatusEl.textContent = `⏳ CROSS (${ageTxt}) · CONFIRM ${mc.sustainabilityScore}%`;
        }
      } else if (mc.state === 'Bullish Continuation') {
        if (mc.isLikelyToSustain) {
          macdStatusEl.className = 'ind-sub macd-sustain';
          macdStatusEl.textContent = `▲ BULLISH · SUSTAIN ${mc.sustainabilityScore}%`;
        } else if (mc.isLikelyTemporary) {
          macdStatusEl.className = 'ind-sub macd-temp';
          macdStatusEl.textContent = `⚠ FADING · TEMP RISK ${mc.sustainabilityScore}%`;
        } else {
          macdStatusEl.className = 'ind-sub macd-confirm';
          macdStatusEl.textContent = `▲ BULLISH · WATCH ${mc.sustainabilityScore}%`;
        }
      } else if (mc.isBearishCrossover) {
        macdStatusEl.className = 'ind-sub macd-bear';
        macdStatusEl.textContent = '▼ BEARISH CROSS';
      } else {
        macdStatusEl.className = 'ind-sub macd-bear';
        macdStatusEl.textContent = '▼ BEARISH';
      }
    } else {
      macdStatusEl.className = 'ind-sub macd-neutral';
      macdStatusEl.textContent = '';
      macdStatusEl.title = '';
    }
  }

  // Mirror MACD verdict pill on the MACD sub-chart header
  const macdChartBadge = document.getElementById('macd-chart-verdict-badge');
  if (macdChartBadge && macdStatusEl) {
    macdChartBadge.className = macdStatusEl.className;
    macdChartBadge.textContent = macdStatusEl.textContent || 'MACD NEUTRAL';
    macdChartBadge.title = macdStatusEl.title || '';
  }

  // ADX (14) & DI+ / DI-
  const adxEl = document.getElementById('ind-adx');
  const adxSubEl = document.getElementById('ind-adx-sub');
  if (adxEl) {
    adxEl.textContent = ind.adx14 != null ? `${Number(ind.adx14).toFixed(1)}` : '--';
  }
  if (adxSubEl) {
    if (ind.adx14 != null && ind.plusDi14 != null && ind.minusDi14 != null) {
      const buyers = ind.plusDi14 >= ind.minusDi14;
      const strong = ind.adx14 >= 20;
      adxSubEl.className = `ind-sub ${strong ? (buyers ? 'macd-sustain' : 'macd-temp') : 'macd-confirm'}`;
      adxSubEl.textContent = `+DI ${Number(ind.plusDi14).toFixed(0)} / -DI ${Number(ind.minusDi14).toFixed(0)}`;
      adxSubEl.title = `ADX ${Number(ind.adx14).toFixed(1)} (${strong ? 'Trending' : 'Weak/Choppy'}) · Buyers +DI ${Number(ind.plusDi14).toFixed(1)} vs Sellers -DI ${Number(ind.minusDi14).toFixed(1)}`;
    } else {
      adxSubEl.textContent = '';
    }
  }

  // 20D VWAP & Extension
  const vwapEl = document.getElementById('ind-vwap');
  const vwapSubEl = document.getElementById('ind-vwap-sub');
  if (vwapEl) vwapEl.textContent = ind.vwap20 != null ? `₹${Number(ind.vwap20).toFixed(1)}` : '--';
  if (vwapSubEl) {
    const extV = ind.entryTrap?.extensionFromVwap20Pct;
    if (extV != null) {
      vwapSubEl.className = `ind-sub ${extV > 5 ? 'macd-temp' : extV < -3 ? 'macd-bear' : 'macd-sustain'}`;
      vwapSubEl.textContent = `${extV >= 0 ? '+' : ''}${Number(extV).toFixed(1)}% vs VWAP`;
      vwapSubEl.title = `Distance from 20D institutional VWAP: ${extV >= 0 ? '+' : ''}${Number(extV).toFixed(2)}%`;
    } else {
      vwapSubEl.textContent = '';
    }
  }

  // MFI (14) & OBV Flow
  const mfiEl = document.getElementById('ind-mfi');
  const obvSubEl = document.getElementById('ind-obv-sub');
  if (mfiEl) mfiEl.textContent = ind.mfi14 != null ? `${Number(ind.mfi14).toFixed(1)}` : '--';
  if (obvSubEl) {
    const obv = ind.obvTrend || 'Neutral';
    const cls = (obv === 'Accumulation' || obv === 'Bullish Divergence')
      ? 'macd-sustain'
      : (obv === 'Bearish Divergence' || obv === 'Distribution')
        ? 'macd-temp'
        : 'macd-neutral';
    obvSubEl.className = `ind-sub ${cls}`;
    obvSubEl.textContent = `OBV: ${obv}`;
    obvSubEl.title = `Money Flow Index (14): ${ind.mfi14 ?? '--'} · On-Balance Volume: ${obv}`;
  }

  // Anti-Trap Guardrail (Top-Buying vs Falling Knife vs Safe)
  const trapEl = document.getElementById('ind-trap');
  const trapSubEl = document.getElementById('ind-trap-sub');
  const trap = ind.entryTrap || null;
  if (trapEl && trapSubEl) {
    if (trap) {
      const tRisk = trap.trapRisk || 'Safe Entry Zone';
      trapEl.textContent = trap.isTopBuyingTrap
        ? 'TOP TRAP'
        : trap.isFallingKnifeTrap
          ? 'FALLING KNIFE'
          : trap.isChoppyTrap
            ? 'CHOPPY'
            : tRisk === 'Caution'
              ? 'CAUTION'
              : 'SAFE ZONE';
      trapEl.style.color = (trap.isTopBuyingTrap || trap.isFallingKnifeTrap)
        ? 'var(--bearish)'
        : (trap.isChoppyTrap || tRisk === 'Caution')
          ? 'var(--accent-amber)'
          : 'var(--bullish)';
      trapSubEl.className = `ind-sub ${(trap.isTopBuyingTrap || trap.isFallingKnifeTrap) ? 'macd-temp' : (trap.isChoppyTrap || tRisk === 'Caution') ? 'macd-confirm' : 'macd-sustain'}`;
      trapSubEl.textContent = trap.extensionFromEma20Pct != null
        ? `${trap.extensionFromEma20Pct >= 0 ? '+' : ''}${Number(trap.extensionFromEma20Pct).toFixed(1)}% vs EMA20`
        : tRisk;
      const trapTip = [trap.summary || ''];
      if (Array.isArray(trap.trapWarnings) && trap.trapWarnings.length) trapTip.push('⚠ ' + trap.trapWarnings.join(' | '));
      if (Array.isArray(trap.safetyConfirmations) && trap.safetyConfirmations.length) trapTip.push('✔ ' + trap.safetyConfirmations.join(' | '));
      trapSubEl.title = trapTip.filter(Boolean).join('\n');
    } else {
      trapEl.textContent = '--';
      trapSubEl.textContent = '';
    }
  }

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

  // Smart Money Early Detection & Survival Analysis Panel
  renderSmartMoneyPanel(ind.smartMoney || null);

  // Corporate Events list
  renderCorporateEvents(data.corporateEvents || []);
  renderGeminiStockVerdict(data.geminiVerdict);
  renderStockIntelligence(data.newsSentiment, data.recentFinancials);

  try { renderChartData(data); } catch (chartErr) { console.error('Chart rendering error:', chartErr); }
  try { renderTradeSignal(); } catch (signalErr) { console.error('Signal rendering error:', signalErr); }
}

function getGeminiVerdictBadgeClass(rating) {
  const r = String(rating || '').toLowerCase();
  if (r === 'excellent') return 'extreme-good';
  if (r === 'good') return 'strong-buy';
  if (r === 'cautious') return 'hold';
  if (r === 'bad') return 'extreme-bad';
  return 'hold';
}

let geminiAnalysisInFlight = false;

function renderGeminiStockVerdict(v) {
  const dsEl = document.getElementById('ds-gemini');
  const overallBadge = document.getElementById('gemini-overall-badge');
  const swingBadge = document.getElementById('gemini-swing-badge');
  const posBadge = document.getElementById('gemini-pos-badge');
  const metaEl = document.getElementById('gemini-verdict-meta');
  const sumEl = document.getElementById('gemini-verdict-summary');
  const prosCons = document.getElementById('gemini-pros-cons');
  const bullList = document.getElementById('gemini-bullish-list');
  const riskList = document.getElementById('gemini-risks-list');
  const runBtn = document.getElementById('btn-run-gemini-analysis');
  const inlineSetupBtn = document.getElementById('gemini-setup-inline-btn');
  const sigBadge = document.getElementById('signal-gemini-badge');

  if (!v) {
    if (dsEl) dsEl.innerHTML = `<button type="button" class="btn-table-action" style="padding:0.16rem 0.5rem; font-size:0.7rem;" onclick="runExplicitGeminiAnalysis()">✨ Gemini Analysis</button>`;
    if (overallBadge) { overallBadge.textContent = 'ON DEMAND'; overallBadge.className = 'tbl-badge hold'; }
    if (runBtn) { runBtn.hidden = false; runBtn.disabled = false; runBtn.textContent = '✨ Gemini Analysis'; }
    if (prosCons) prosCons.hidden = true;
    if (sigBadge) sigBadge.hidden = true;
    return;
  }

  const overall = v.overallRating || 'On Demand';
  const swing = v.swingEntryRating || '--';
  const pos = v.positionalEntryRating || '--';
  const isAi = Boolean(v.analyzedByGemini);
  const isNotConfigured = overall.toLowerCase() === 'not configured';
  const cls = getGeminiVerdictBadgeClass(overall);

  if (overallBadge) {
    overallBadge.textContent = isAi ? `${overall.toUpperCase()} (${v.confidenceScore || 0}%)` : overall.toUpperCase();
    overallBadge.className = `tbl-badge ${cls}`;
  }
  if (swingBadge) swingBadge.textContent = isAi ? `⚡ Swing: ${swing}` : '⚡ Swing: --';
  if (posBadge) posBadge.textContent = isAi ? `🎯 Positional: ${pos}` : '🎯 Positional: --';
  if (metaEl) {
    metaEl.textContent = isAi
      ? `${v.modelUsed || 'Gemini AI'} · Best Fit: ${v.preferredStyle || 'None'}`
      : 'On-Demand · Technicals + News + Financials';
  }
  if (sumEl) sumEl.textContent = v.summary || '';
  if (inlineSetupBtn) inlineSetupBtn.hidden = !isNotConfigured;
  if (runBtn) {
    runBtn.hidden = isNotConfigured;
    runBtn.disabled = geminiAnalysisInFlight;
    runBtn.textContent = geminiAnalysisInFlight
      ? '⏳ Analyzing...'
      : (isAi ? '✨ Re-run Gemini Analysis' : '✨ Gemini Analysis');
  }

  if (dsEl) {
    if (isAi) {
      dsEl.textContent = `${overall} (Sw: ${swing} · Pos: ${pos})`;
    } else if (isNotConfigured) {
      dsEl.innerHTML = `<button type="button" class="btn-table-action" style="padding:0.16rem 0.5rem; font-size:0.7rem;" onclick="openGeminiSettingsModal()">✨ Setup Gemini Key</button>`;
    } else {
      dsEl.innerHTML = `<button type="button" class="btn-table-action" style="padding:0.16rem 0.5rem; font-size:0.7rem;" onclick="runExplicitGeminiAnalysis()">✨ Gemini Analysis</button>`;
    }
  }

  if (prosCons && bullList && riskList) {
    const bulls = Array.isArray(v.bullishPoints) ? v.bullishPoints : [];
    const risks = Array.isArray(v.riskFactors) ? v.riskFactors : [];
    if (isAi && (bulls.length > 0 || risks.length > 0)) {
      prosCons.hidden = false;
      bullList.innerHTML = bulls.length > 0 ? bulls.map(b => `<li>${escapeHtmlAttr(b)}</li>`).join('') : '<li>No major bullish drivers noted.</li>';
      riskList.innerHTML = risks.length > 0 ? risks.map(r => `<li>${escapeHtmlAttr(r)}</li>`).join('') : '<li>No major risk flags noted.</li>';
    } else {
      prosCons.hidden = true;
    }
  }

  if (sigBadge) {
    if (isAi) {
      sigBadge.hidden = false;
      sigBadge.className = `stat-pill algo-pill ${(overall === 'Excellent' || overall === 'Good') ? 'approved' : overall === 'Bad' ? 'rejected' : ''}`;
      sigBadge.textContent = `✨ Gemini: ${overall} (${v.preferredStyle || 'Mix'})`;
      sigBadge.title = v.summary || '';
    } else {
      sigBadge.hidden = true;
    }
  }
}

function applyGeminiVerdictToCachedTables(symbol, verdict) {
  if (!symbol || !verdict || !verdict.analyzedByGemini) return;
  const upper = String(symbol).toUpperCase();
  if (Array.isArray(watchlistData)) {
    let changed = false;
    watchlistData.forEach(item => {
      if (String(item.symbol || '').toUpperCase() === upper) {
        item.geminiOverallRating = verdict.overallRating || '';
        item.geminiSwingRating = verdict.swingEntryRating || '';
        item.geminiPositionalRating = verdict.positionalEntryRating || '';
        changed = true;
      }
    });
    if (changed) applyScannerFilter();
  }
  if (typeof unifiedPicksResponse !== 'undefined' && unifiedPicksResponse && Array.isArray(unifiedPicksResponse.recommendations)) {
    let changed = false;
    unifiedPicksResponse.recommendations.forEach(r => {
      if (String(r.symbol || '').toUpperCase() === upper) {
        r.geminiOverallRating = verdict.overallRating || '';
        r.geminiSwingRating = verdict.swingEntryRating || '';
        r.geminiPositionalRating = verdict.positionalEntryRating || '';
        r.geminiSummary = verdict.summary || '';
        changed = true;
      }
    });
    if (changed && typeof renderUnifiedTopPicks === 'function') renderUnifiedTopPicks();
  }
}

async function runExplicitGeminiAnalysis(forceRefresh) {
  const symbol = currentStockData?.symbol || currentSymbol;
  if (!symbol || geminiAnalysisInFlight) return;

  const alreadyAnalyzed = Boolean(currentStockData?.geminiVerdict?.analyzedByGemini);
  const shouldForce = typeof forceRefresh === 'boolean' ? forceRefresh : alreadyAnalyzed;

  geminiAnalysisInFlight = true;
  const runBtn = document.getElementById('btn-run-gemini-analysis');
  const overallBadge = document.getElementById('gemini-overall-badge');
  const sumEl = document.getElementById('gemini-verdict-summary');
  if (runBtn) { runBtn.disabled = true; runBtn.textContent = '⏳ Analyzing...'; }
  if (overallBadge) { overallBadge.textContent = 'ANALYZING...'; overallBadge.className = 'tbl-badge buy'; }
  if (sumEl) sumEl.textContent = `Running explicit Gemini AI analysis for ${symbol}...`;

  try {
    const url = `/api/stocks/${encodeURIComponent(symbol)}/gemini-analysis?range=${encodeURIComponent(currentRange)}&regime=${encodeURIComponent(currentMarketRegime)}&refresh=${shouldForce ? 'true' : 'false'}`;
    const res = await fetch(url, { method: 'POST', cache: 'no-store' });
    if (!res.ok) throw new Error(`Gemini analysis failed (HTTP ${res.status}).`);
    const verdict = await res.json();
    if (currentStockData && String(currentStockData.symbol || '').toUpperCase() === String(symbol).toUpperCase()) {
      currentStockData.geminiVerdict = verdict;
    }
    geminiAnalysisInFlight = false;
    renderGeminiStockVerdict(verdict);
    applyGeminiVerdictToCachedTables(symbol, verdict);
  } catch (err) {
    console.error('Explicit Gemini analysis error:', err);
    geminiAnalysisInFlight = false;
    if (overallBadge) { overallBadge.textContent = 'UNAVAILABLE'; overallBadge.className = 'tbl-badge hold'; }
    if (sumEl) sumEl.textContent = err.message || 'Could not reach Gemini AI right now. Please try again shortly.';
    if (runBtn) { runBtn.disabled = false; runBtn.textContent = '✨ Gemini Analysis'; }
  }
}

async function runExplicitGeminiAnalysisForSymbol(symbol, buttonEl) {
  if (!symbol) return;
  const origText = buttonEl ? buttonEl.textContent : '✨ Gemini Analysis';
  if (buttonEl) {
    buttonEl.disabled = true;
    buttonEl.textContent = '⏳ Analyzing...';
  }
  try {
    const url = `/api/stocks/${encodeURIComponent(symbol)}/gemini-analysis?range=${encodeURIComponent(currentRange)}&regime=${encodeURIComponent(currentMarketRegime)}&refresh=false`;
    const res = await fetch(url, { method: 'POST', cache: 'no-store' });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const verdict = await res.json();
    if (verdict.analyzedByGemini) {
      applyGeminiVerdictToCachedTables(symbol, verdict);
      if (currentStockData && String(currentStockData.symbol || '').toUpperCase() === String(symbol).toUpperCase()) {
        currentStockData.geminiVerdict = verdict;
        renderGeminiStockVerdict(verdict);
      }
    } else if (buttonEl) {
      buttonEl.disabled = false;
      buttonEl.textContent = verdict.overallRating === 'Not Configured' ? '✨ Setup Key' : origText;
      buttonEl.title = verdict.summary || '';
    }
  } catch (err) {
    console.error(`Explicit Gemini analysis error for ${symbol}:`, err);
    if (buttonEl) {
      buttonEl.disabled = false;
      buttonEl.textContent = origText;
    }
  }
}

function getNewsBadgeClass(rating) {
  const r = String(rating || '').toLowerCase();
  if (r.includes('extremely good')) return 'extreme-good';
  if (r.includes('good')) return 'strong-buy';
  if (r.includes('extremely bad')) return 'extreme-bad';
  if (r.includes('bad')) return 'sell';
  return 'hold';
}

function getFinancialsBadgeClass(rating) {
  const r = String(rating || '').toLowerCase();
  if (r === 'excellent') return 'extreme-good';
  if (r === 'good') return 'buy';
  if (r === 'bad') return 'hold';
  if (r === 'pathetic') return 'extreme-bad';
  return 'hold';
}

async function loadAiSettingsStatus() {
  try {
    const res = await fetch('/api/settings/ai', { cache: 'no-store' });
    if (!res.ok) return;
    const data = await res.json();
    const btn = document.getElementById('btn-gemini-ai-settings');
    const statusMsg = document.getElementById('gemini-status-msg');
    const modelSel = document.getElementById('gemini-model-select');
    if (btn) {
      btn.textContent = data.configured ? '✨ Gemini AI: ON' : '✨ Setup Gemini AI';
      btn.style.borderColor = data.configured ? '#10b981' : '#f59e0b';
      btn.style.color = data.configured ? '#34d399' : '#fbbf24';
    }
    if (statusMsg) {
      statusMsg.textContent = data.configured
        ? `Active (${data.model} · Source: ${data.source}). On-demand mode: Gemini runs only when you click '✨ Gemini Analysis'.`
        : 'Not configured yet. Paste your Google AI Studio Gemini API key above to enable on-demand Gemini AI analysis.';
    }
    if (modelSel && data.model) {
      modelSel.value = data.model;
    }
  } catch (err) {
    console.debug('Could not load AI settings status:', err);
  }
}

function openGeminiSettingsModal() {
  const modal = document.getElementById('gemini-settings-overlay');
  if (modal) modal.hidden = false;
  syncBodyModalLock();
  loadAiSettingsStatus();
  setTimeout(() => document.getElementById('gemini-api-key-input')?.focus(), 50);
}

function closeGeminiSettingsModal() {
  const modal = document.getElementById('gemini-settings-overlay');
  if (modal) modal.hidden = true;
  syncBodyModalLock();
}

async function saveGeminiSettings(event) {
  event.preventDefault();
  const keyInput = document.getElementById('gemini-api-key-input');
  const modelSel = document.getElementById('gemini-model-select');
  const saveBtn = document.getElementById('gemini-save-btn');
  const statusMsg = document.getElementById('gemini-status-msg');
  const apiKey = (keyInput?.value || '').trim();
  const model = modelSel?.value || 'gemini-3-flash-preview';

  if (!apiKey) {
    if (statusMsg) statusMsg.textContent = 'Please paste a valid Gemini API key.';
    return;
  }

  if (saveBtn) { saveBtn.disabled = true; saveBtn.textContent = 'Saving...'; }
  try {
    const res = await fetch('/api/settings/ai', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ apiKey, model })
    });
    if (!res.ok) throw new Error(`Failed saving Gemini settings (${res.status}).`);
    if (keyInput) keyInput.value = '';
    await loadAiSettingsStatus();
    closeGeminiSettingsModal();
    // Do NOT auto-call Gemini API; just update the verdict card to show the explicit '✨ Gemini Analysis' button
    if (currentStockData) {
      if (!currentStockData.geminiVerdict || !currentStockData.geminiVerdict.analyzedByGemini) {
        currentStockData.geminiVerdict = {
          overallRating: 'On Demand',
          swingEntryRating: '--',
          positionalEntryRating: '--',
          analyzedByGemini: false,
          summary: "Gemini AI key saved! Click '✨ Gemini Analysis' when you want to analyze this stock."
        };
      }
      renderGeminiStockVerdict(currentStockData.geminiVerdict);
    }
  } catch (err) {
    if (statusMsg) statusMsg.textContent = `Error: ${err.message}`;
  } finally {
    if (saveBtn) { saveBtn.disabled = false; saveBtn.textContent = 'Save Settings'; }
  }
}

async function clearGeminiKey() {
  try {
    await fetch('/api/settings/ai', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ apiKey: '', model: 'gemini-3-flash-preview' })
    });
    await loadAiSettingsStatus();
  } catch (err) {
    console.error('Could not clear Gemini key:', err);
  }
}

function formatRelativeNewsAge(isoStr) {
  if (!isoStr) return '';
  const dt = new Date(isoStr);
  if (Number.isNaN(dt.getTime())) return '';
  const diffHrs = Math.max(0, Math.round((Date.now() - dt.getTime()) / 3600000));
  if (diffHrs < 1) return 'Just now';
  if (diffHrs < 24) return `${diffHrs}h ago`;
  const days = Math.round(diffHrs / 24);
  if (days <= 14) return `${days}d ago`;
  return dt.toLocaleDateString('en-IN', { day: '2-digit', month: 'short' });
}

function renderStockIntelligence(news, fin) {
  // 1. Live Internet News Trend (Fresh <= 14d + Gemini AI)
  const newsBadge = document.getElementById('intel-news-badge');
  const newsAiBadge = document.getElementById('intel-news-ai-badge');
  const newsTrending = document.getElementById('intel-news-trending');
  const newsSummary = document.getElementById('intel-news-summary');
  const newsList = document.getElementById('intel-news-headlines');
  const sigNews = document.getElementById('signal-news-badge');

  if (news) {
    const nRating = news.rating || 'Neutral';
    const nClass = getNewsBadgeClass(nRating);
    const nScore = Number(news.sentimentScore || 0);
    if (newsBadge) {
      newsBadge.textContent = `${nRating.toUpperCase()} (${nScore >= 0 ? '+' : ''}${nScore})`;
      newsBadge.className = `tbl-badge ${nClass}`;
    }
    if (newsAiBadge) {
      newsAiBadge.textContent = news.analyzedByAi ? '✨ Gemini AI' : '⚡ Local Scorer';
      newsAiBadge.style.color = news.analyzedByAi ? '#34d399' : '#94a3b8';
      newsAiBadge.title = news.analyzedByAi
        ? (news.dataSource || 'Analyzed by Gemini AI')
        : "Fast local news scorer (0 Gemini quota). Click '✨ Gemini Analysis' above for full AI review.";
    }
    if (newsTrending) {
      newsTrending.hidden = !news.isTrending;
      if (news.isTrending) newsTrending.textContent = `🔥 TRENDING (${news.recentHeadlines7d || 0} in 7d)`;
    }
    if (newsSummary) newsSummary.textContent = news.summary || 'No fresh news headlines in the last 14 days.';
    if (newsList) {
      const items = news.headlines || [];
      if (items.length === 0) {
        newsList.innerHTML = '<div class="event-empty">No fresh stock-specific news in the last 21 days (older stale news filtered out).</div>';
      } else {
        newsList.innerHTML = items.map(h => {
          const age = formatRelativeNewsAge(h.publishedAtUtc);
          const hCls = h.sentimentLabel === 'Positive' ? 'strong-buy' : h.sentimentLabel === 'Negative' ? 'sell' : 'hold';
          const safeUrl = h.url && /^https?:\/\//i.test(h.url) ? escapeHtmlAttr(h.url) : '#';
          return `
            <div class="news-headline-item">
              <div>
                <a href="${safeUrl}" target="_blank" rel="noopener noreferrer">${escapeHtmlAttr(h.title || '')}</a>
                <div class="news-headline-meta">${escapeHtmlAttr(h.source || 'News')}${age ? ` · ${age}` : ''}</div>
              </div>
              <span class="tbl-badge ${hCls}" style="white-space:nowrap;">${h.sentimentLabel || 'Neutral'}</span>
            </div>
          `;
        }).join('');
      }
    }
    if (sigNews) {
      sigNews.hidden = false;
      sigNews.className = `stat-pill algo-pill ${nRating.includes('Good') ? 'approved' : nRating.includes('Bad') ? 'rejected' : ''}`;
      sigNews.textContent = `${news.analyzedByAi ? '✨ ' : (news.isTrending ? '🔥 ' : '🌐 ')}${nRating}`;
      sigNews.title = news.summary || '';
    }
  } else {
    if (newsBadge) { newsBadge.textContent = 'UNAVAILABLE'; newsBadge.className = 'tbl-badge hold'; }
    if (newsTrending) newsTrending.hidden = true;
    if (newsSummary) newsSummary.textContent = 'News intelligence unavailable.';
    if (newsList) newsList.innerHTML = '';
    if (sigNews) sigNews.hidden = true;
  }

  // 2. Recent Financials Health (Multi-Source: Screener.in + Yahoo Finance)
  const finBadge = document.getElementById('intel-fin-badge');
  const finPeriod = document.getElementById('intel-fin-period');
  const finSource = document.getElementById('intel-fin-source');
  const finSummary = document.getElementById('intel-fin-summary');
  const finMetrics = document.getElementById('intel-fin-metrics');
  const finHighlights = document.getElementById('intel-fin-highlights');
  const sigFin = document.getElementById('signal-fin-badge');

  if (fin) {
    const fRating = fin.rating || 'Unavailable';
    const fClass = getFinancialsBadgeClass(fRating);
    if (finBadge) {
      finBadge.textContent = fRating === 'Unavailable' ? 'UNAVAILABLE' : `${fRating.toUpperCase()} (${fin.financialScore}/100)`;
      finBadge.className = `tbl-badge ${fClass}`;
    }
    if (finSource) finSource.textContent = fin.dataSource || 'Multi-Source';
    if (finPeriod) finPeriod.textContent = fin.latestPeriod ? `Period: ${fin.latestPeriod}` : 'Fundamentals';
    if (finSummary) finSummary.textContent = fin.summary || 'Financial statement data unavailable.';
    if (finMetrics) {
      const fmtPct = v => v != null ? `${Number(v) >= 0 ? '+' : ''}${Number(v).toFixed(1)}%` : '--';
      const fmtNum = v => v != null ? Number(v).toFixed(2) : '--';
      const fmtCr = v => v != null ? `₹${Number(v).toLocaleString('en-IN', { maximumFractionDigits: 1 })} Cr` : '--';
      const cells = [
        ['Rev YoY', fmtPct(fin.revenueGrowthYoYPct), fin.revenueGrowthYoYPct],
        ['Profit YoY', fmtPct(fin.profitGrowthYoYPct), fin.profitGrowthYoYPct],
        ['Net Margin', fin.netProfitMarginPct != null ? `${Number(fin.netProfitMarginPct).toFixed(1)}%` : '--', fin.netProfitMarginPct],
        ['Qtr Revenue', fmtCr(fin.latestQuarterlyRevenueCr), null],
        ['Qtr Profit', fmtCr(fin.latestQuarterlyNetIncomeCr), fin.latestQuarterlyNetIncomeCr],
        ['ROCE · D/E · P/E', `${fin.rocePct != null ? `${Number(fin.rocePct).toFixed(0)}%` : '--'} · ${fmtNum(fin.debtToEquity)} · ${fin.trailingPe != null ? Number(fin.trailingPe).toFixed(1) : '--'}`, null]
      ];
      finMetrics.innerHTML = cells.map(([lbl, val, num]) => {
        const cls = num == null ? '' : (Number(num) > 0 ? 'portfolio-positive' : Number(num) < 0 ? 'portfolio-negative' : '');
        return `<div class="fin-metric-cell"><span>${lbl}</span><strong class="${cls}">${val}</strong></div>`;
      }).join('');
    }
    if (finHighlights) {
      const hl = fin.highlights || [];
      finHighlights.innerHTML = hl.length > 0
        ? hl.map(h => `<li>${escapeHtmlAttr(h)}</li>`).join('')
        : '<li>Recent financial statements evaluated from latest Indian filings.</li>';
    }
    if (sigFin) {
      sigFin.hidden = fRating === 'Unavailable';
      sigFin.className = `stat-pill algo-pill ${(fRating === 'Excellent' || fRating === 'Good') ? 'approved' : (fRating === 'Bad' || fRating === 'Pathetic') ? 'rejected' : ''}`;
      sigFin.textContent = `📊 Financials: ${fRating}`;
      sigFin.title = fin.summary || '';
    }
  } else {
    if (finBadge) { finBadge.textContent = 'UNAVAILABLE'; finBadge.className = 'tbl-badge hold'; }
    if (finMetrics) finMetrics.innerHTML = '';
    if (finHighlights) finHighlights.innerHTML = '';
    if (sigFin) sigFin.hidden = true;
  }
}

function renderSmartMoneyPanel(sm) {
  const panel = document.getElementById('smart-money-panel');
  if (!panel) return;
  const set = (id, txt) => { const el = document.getElementById(id); if (el) el.textContent = txt; };

  if (!sm) {
    set('sm-phase-badge', 'UNAVAILABLE');
    set('sm-summary-text', 'Smart Money analysis unavailable for this timeframe.');
    return;
  }

  const phase = sm.currentPhase || 'Neutral';
  const distRisk = sm.distributionRisk || 'Low';
  const phaseBadge = document.getElementById('sm-phase-badge');
  const distBadge = document.getElementById('sm-dist-badge');
  const earlyPill = document.getElementById('sm-early-pill');

  if (earlyPill) earlyPill.hidden = !sm.isEarlyEntryOpportunity;

  if (phaseBadge) {
    phaseBadge.textContent = (sm.headlineLabel || phase).toUpperCase();
    phaseBadge.className = `tbl-badge ${
      phase === 'Distribution' || phase === 'Speculative / Intraday Churn' ? 'sell'
      : (phase === 'Initial Buying' || phase === 'Breakout After Accumulation') ? 'strong-buy'
      : phase === 'Active Accumulation' ? 'buy'
      : 'hold'
    }`;
  }

  if (distBadge) {
    distBadge.textContent = sm.isIntradayChurnFlagged
      ? `⚡ ChurnRatio ${Number(sm.churnRatio ?? 0) >= 0 ? '+' : ''}${Number(sm.churnRatio ?? 0).toFixed(1)} · Low Delivery`
      : `Dist Risk: ${distRisk} (${sm.distributionScore ?? 0}) · Bayesian Dist ${sm.bayesianDistributingPct ?? 0}%`;
    distBadge.style.color = (distRisk === 'High' || sm.isIntradayChurnFlagged) ? '#f87171' : distRisk === 'Moderate' ? '#fbbf24' : '#34d399';
    distBadge.style.borderColor = (distRisk === 'High' || sm.isIntradayChurnFlagged) ? 'rgba(239,68,68,0.45)' : distRisk === 'Moderate' ? 'rgba(245,158,11,0.4)' : 'rgba(16,185,129,0.4)';
  }

  const delivMeta = sm.deliveryPct != null
    ? `NSE Delivery: ${Number(sm.deliveryPct).toFixed(1)}%${sm.deliveryPctZScore != null ? ` (z=${Number(sm.deliveryPctZScore) >= 0 ? '+' : ''}${Number(sm.deliveryPctZScore).toFixed(1)})` : ''}${sm.deliveryQtySurgeRatio != null ? ` · DelivQty ${Number(sm.deliveryQtySurgeRatio).toFixed(2)}x` : ''} · EffInstVol ${Number(sm.effectiveInstVol ?? sm.relativeVolume ?? 0).toFixed(2)}x${sm.hasRecentBulkBlockBuy ? ' · Bulk/Block BUY' : ''}`
    : (sm.deliveryProxyNote || 'OHLCV Absorption Proxy');
  set('sm-proxy-note', `${delivMeta} · ${sm.liquidityBucket || 'Mid Liquidity'}`);

  const scoreEl = document.getElementById('sm-accum-score');
  if (scoreEl) {
    scoreEl.textContent = `${sm.bayesianAccumulatingPct ?? sm.accumulationScore ?? 0}% Bayes`;
    scoreEl.title = `Accumulation Score: ${sm.accumulationScore ?? 0}/100 · 3-State Bayesian: Accum ${sm.bayesianAccumulatingPct ?? 0}% / None ${sm.bayesianNonePct ?? 0}% / Dist ${sm.bayesianDistributingPct ?? 0}% (±${sm.bayesianUncertaintyWidthPct ?? 25}% uncertainty)`;
    scoreEl.style.color = (sm.bayesianAccumulatingPct ?? 0) >= 45 ? 'var(--bullish)' : (sm.distributionScore ?? 0) >= 62 ? 'var(--bearish)' : '#f8fafc';
  }
  set('sm-next-phase', `Accum ${sm.accumulationScore ?? 0}/100 · ±${sm.bayesianUncertaintyWidthPct ?? 25}% unc.`);

  const hasStart = Boolean(sm.accumulationStartDate);
  set('sm-age-rem', hasStart ? `Day ${sm.accumulationAgeDays ?? 0} · ~${Number(sm.expectedRemainingDays ?? 0).toFixed(1)}d left` : 'No Active Run');
  const day0Str = hasStart ? String(sm.accumulationStartDate).split('T')[0] : '--';
  const chgDay0 = Number(sm.priceChangeSinceDay0Pct ?? 0);
  set('sm-day0-date', hasStart ? `Day 0: ${day0Str} (${chgDay0 >= 0 ? '+' : ''}${chgDay0.toFixed(1)}%)` : 'Awaiting Day 0 footprint');

  const sustEl = document.getElementById('sm-sustained-prob');
  if (sustEl) {
    const ciTxt = sm.probCiLowPct && sm.probCiHighPct
      ? `${sm.continuationProb5dPct ?? 0}% [${sm.probCiLowPct}–${sm.probCiHighPct}%]`
      : `${sm.sustainedTrendProbPct ?? 0}%`;
    sustEl.textContent = ciTxt;
    sustEl.style.color = (sm.continuationProb5dPct ?? 0) >= 58 ? 'var(--bullish)' : (sm.continuationProb5dPct ?? 0) < 42 ? 'var(--bearish)' : '#fbbf24';
  }
  set('sm-hist-ep', `n=${sm.probSampleSize ?? sm.historicalEpisodesAnalyzed ?? 0} similar setups (${Number(sm.historicalPositiveFollowThroughPct ?? 0).toFixed(0)}% follow-thru)`);

  set('sm-absorption', `CMF ${Number(sm.cmf20 ?? 0) >= 0 ? '+' : ''}${Number(sm.cmf20 ?? 0).toFixed(2)}`);
  set('sm-sessions-10', `Amihud z=${Number(sm.amihudImpactZScore ?? 0).toFixed(1)} · Down-RS ${Number(sm.downDayRsPct ?? 0) >= 0 ? '+' : ''}${Number(sm.downDayRsPct ?? 0).toFixed(1)}%`);

  const setBar = (barId, valId, pct) => {
    const p = Math.max(0, Math.min(100, Number(pct ?? 0)));
    const b = document.getElementById(barId);
    if (b) {
      b.style.width = `${p}%`;
      b.style.background = p >= 65 ? 'linear-gradient(90deg, #0ea5e9, #10b981)'
        : p >= 45 ? 'linear-gradient(90deg, #f59e0b, #38bdf8)'
        : 'linear-gradient(90deg, #ef4444, #f59e0b)';
    }
    set(valId, `${p}%`);
  };
  setBar('sm-p1-bar', 'sm-p1-val', sm.continuationProb1dPct);
  setBar('sm-p3-bar', 'sm-p3-val', sm.continuationProb3dPct);
  setBar('sm-p5-bar', 'sm-p5-val', sm.continuationProb5dPct);
  setBar('sm-p10-bar', 'sm-p10-val', sm.continuationProb10dPct);

  set('sm-fp-relvol', `${Number(sm.relativeVolume ?? 0).toFixed(2)}x`);
  set('sm-fp-clv', Number(sm.closeLocationValue ?? 0).toFixed(2));
  set('sm-fp-wick', `${Math.round(Number(sm.lowerWickRecoveryRatio ?? 0) * 100)}%`);
  set('sm-fp-updn', `${Number(sm.upDownVolumeRatio10d ?? 0).toFixed(2)}x`);
  const obvS = Number(sm.obvSlope10d ?? 0);
  set('sm-fp-obv', `${obvS >= 0 ? '+' : ''}${obvS.toFixed(2)}`);
  const rs = Number(sm.relativeStrength10dPct ?? 0);
  const rsEl = document.getElementById('sm-fp-rs');
  if (rsEl) {
    rsEl.textContent = `${rs >= 0 ? '+' : ''}${rs.toFixed(1)}%`;
    rsEl.style.color = rs >= 1.5 ? 'var(--bullish)' : rs <= -1.5 ? 'var(--bearish)' : '#e2e8f0';
  }

  set('sm-summary-text', sm.summary || '');

  const tlEl = document.getElementById('sm-timeline-list');
  if (tlEl) {
    const tl = Array.isArray(sm.recentTimeline) ? sm.recentTimeline : [];
    if (tl.length === 0) {
      tlEl.innerHTML = '<div class="event-empty">No active Day 0 → Today accumulation sequence.</div>';
    } else {
      tlEl.innerHTML = tl.map(t => {
        const chg = Number(t.dailyChangePct ?? 0);
        return `
          <div class="sm-tl-row">
            <span class="sm-tl-day">Day ${t.dayIndex}</span>
            <span style="color:var(--text-dim);">${escapeHtmlAttr(t.date || '')}</span>
            <span style="color:${chg >= 0 ? 'var(--bullish)' : 'var(--bearish)'}; font-weight:700;">${chg >= 0 ? '+' : ''}${chg.toFixed(1)}%</span>
            <span style="color:#cbd5e1;" title="Vol ${Number(t.relativeVolume ?? 0).toFixed(2)}x · CLV ${Number(t.closeLocationValue ?? 0).toFixed(2)}">${escapeHtmlAttr(t.evidenceLabel || '')} <small style="color:var(--text-dim);">(${Number(t.relativeVolume ?? 0).toFixed(1)}x)</small></span>
          </div>
        `;
      }).join('');
    }
  }

  const evEl = document.getElementById('sm-evidence-list');
  if (evEl) {
    const evs = Array.isArray(sm.evidencePoints) ? sm.evidencePoints : [];
    const warns = Array.isArray(sm.warningPoints) ? sm.warningPoints : [];
    const items = [
      ...warns.map(w => `<li style="color:#fca5a5;">⚠ ${escapeHtmlAttr(w)}</li>`),
      ...evs.map(e => `<li style="color:#a7f3d0;">✔ ${escapeHtmlAttr(e)}</li>`)
    ];
    evEl.innerHTML = items.length > 0
      ? items.join('')
      : '<li style="color:var(--text-dim);">Normal background institutional activity — awaiting volume + CLV cluster.</li>';
  }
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
  const tbN = Number(signal.empiricalSetupSampleSize || 0);
  const evVal = signal.expectedValue ?? 0;
  document.getElementById('win-prob-val').textContent = tbN >= 4
    ? `${winProb}% Win Est. (TB n=${tbN})`
    : `${winProb}% Win Est.`;
  document.getElementById('ev-metric').textContent = `${evVal >= 0 ? '+' : ''}${evVal.toFixed(2)}% EV`;
  document.getElementById('risk-grade-badge').textContent = `Grade ${signal.riskGrade || 'B'}`;
  document.getElementById('inst-vol-badge').textContent = signal.institutionalVolumeStatus || 'Normal';

  const trapBadge = document.getElementById('signal-trap-badge');
  if (trapBadge) {
    const trap = currentStockData.indicators?.entryTrap;
    if (trap) {
      trapBadge.hidden = false;
      trapBadge.title = trap.summary || '';
      if (trap.isFallingKnifeTrap) {
        trapBadge.className = 'stat-pill algo-pill rejected';
        trapBadge.textContent = '🔪 Falling Knife Blocked';
      } else if (trap.isTopBuyingTrap) {
        trapBadge.className = 'stat-pill algo-pill rejected';
        trapBadge.textContent = '🛑 Top-Buying Trap — Wait';
      } else if (trap.isChoppyTrap) {
        trapBadge.className = 'stat-pill algo-pill';
        trapBadge.textContent = '⏳ Choppy Range (Low ADX)';
      } else {
        trapBadge.className = 'stat-pill algo-pill approved';
        trapBadge.textContent = '🛡️ Safe Entry Structure';
      }
    } else {
      trapBadge.hidden = true;
    }
  }

  const smBadge = document.getElementById('signal-sm-badge');
  if (smBadge) {
    const sm = currentStockData.indicators?.smartMoney;
    if (sm && sm.currentPhase) {
      smBadge.hidden = false;
      smBadge.title = sm.summary || '';
      if (sm.currentPhase === 'Distribution' || sm.distributionRisk === 'High') {
        smBadge.className = 'stat-pill algo-pill rejected';
        smBadge.textContent = `⚠️ SM Distribution (${sm.distributionScore}%)`;
      } else if (sm.isEarlyEntryOpportunity) {
        smBadge.className = 'stat-pill algo-pill approved';
        smBadge.textContent = `🏦 Early SM: Day ${sm.accumulationAgeDays} (~${Number(sm.expectedRemainingDays || 0).toFixed(1)}d left · ${sm.sustainedTrendProbPct}%)`;
      } else if (sm.currentPhase === 'Active Accumulation' || sm.currentPhase === 'Breakout After Accumulation' || sm.currentPhase === 'Initial Buying') {
        smBadge.className = 'stat-pill algo-pill approved';
        smBadge.textContent = `🏦 SM ${sm.currentPhase} (${sm.sustainedTrendProbPct}% Sust)`;
      } else {
        smBadge.className = 'stat-pill algo-pill';
        smBadge.textContent = `🏦 SM: ${sm.currentPhase} (${sm.accumulationScore}/100)`;
      }
    } else {
      smBadge.hidden = true;
    }
  }

  const macdBadge = document.getElementById('signal-macd-badge');
  if (macdBadge) {
    const mc = currentStockData.indicators?.macdCrossover;
    if (mc && (mc.isBullishCrossover || mc.isBearishCrossover || mc.state === 'Bullish Continuation')) {
      macdBadge.hidden = false;
      const tipParts = [];
      if (mc.summary) tipParts.push(mc.summary);
      if (Array.isArray(mc.supportingFactors) && mc.supportingFactors.length > 0) tipParts.push('✔ ' + mc.supportingFactors.join(' | '));
      if (Array.isArray(mc.warningFactors) && mc.warningFactors.length > 0) tipParts.push('⚠ ' + mc.warningFactors.join(' | '));
      macdBadge.title = tipParts.join('\n');

      if (mc.isBullishCrossover) {
        if (mc.isLikelyToSustain) {
          macdBadge.className = 'stat-pill algo-pill approved';
          macdBadge.textContent = `📈 MACD Cross: Likely to Sustain (${mc.sustainabilityScore}%)`;
        } else if (mc.isLikelyTemporary) {
          macdBadge.className = 'stat-pill algo-pill rejected';
          macdBadge.textContent = `⚠️ MACD Cross: Likely Temporary (${mc.sustainabilityScore}%)`;
        } else {
          macdBadge.className = 'stat-pill algo-pill';
          macdBadge.textContent = `⏳ MACD Cross: Needs Confirm (${mc.sustainabilityScore}%)`;
        }
      } else if (mc.state === 'Bullish Continuation') {
        macdBadge.className = `stat-pill algo-pill ${mc.isLikelyToSustain ? 'approved' : mc.isLikelyTemporary ? 'rejected' : ''}`;
        macdBadge.textContent = mc.isLikelyToSustain
          ? `📈 MACD Bullish: Sustaining (${mc.sustainabilityScore}%)`
          : mc.isLikelyTemporary
            ? `⚠️ MACD Fading: Temporary Risk (${mc.sustainabilityScore}%)`
            : `📈 MACD Bullish (${mc.sustainabilityScore}%)`;
      } else {
        macdBadge.className = 'stat-pill algo-pill rejected';
        macdBadge.textContent = '📉 MACD Bearish Crossover';
      }
    } else {
      macdBadge.hidden = true;
    }
  }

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
  const bestEntryVal = Number(ez.bestEntryPrice ?? ez.idealEntry ?? signal.suggestedEntry ?? 0);
  const curLtp = Number(currentStockData.currentPrice || 0);
  document.getElementById('ez-ideal').textContent = `₹${bestEntryVal.toLocaleString('en-IN', { minimumFractionDigits: 2 })}`;
  const diffEl = document.getElementById('ez-best-diff');
  if (diffEl && bestEntryVal > 0 && curLtp > 0) {
    const diffPct = ((bestEntryVal - curLtp) / curLtp) * 100;
    if (Math.abs(diffPct) < 0.35) {
      diffEl.textContent = 'At Current Price (In Zone)';
      diffEl.style.color = 'var(--bullish)';
    } else if (diffPct < 0) {
      diffEl.textContent = `${diffPct.toFixed(1)}% below LTP (Pullback)`;
      diffEl.style.color = '#38bdf8';
    } else {
      diffEl.textContent = `+${diffPct.toFixed(1)}% above LTP (Reclaim)`;
      diffEl.style.color = 'var(--accent-amber)';
    }
  }
  const reasonEl = document.getElementById('ez-best-reason');
  if (reasonEl) {
    reasonEl.textContent = ez.bestEntryReason ? `💡 Suggested Best Entry: ${ez.bestEntryReason}` : '';
  }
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
      if (typeof window.exit1mIntradayMode === 'function') window.exit1mIntradayMode();
      candleSeries.setData(candleData);
      volumeSeries.setData(volumeData);
      window.liveLastCandle = candleData.length > 0
        ? { ...candleData[candleData.length - 1], volume: volumeData[volumeData.length - 1]?.value || 0 }
        : null;
      if (typeof window.syncLiveMarketStream === 'function') window.syncLiveMarketStream();
      if (ema20Series) ema20Series.setData(computeEmaSeries(closes, 20));
      if (ema50Series) ema50Series.setData(computeEmaSeries(closes, 50));
      if (ema200Series) ema200Series.setData(computeEmaSeries(closes, 200));
      if (vwap20Series) vwap20Series.setData(computeRollingVwapSeries(cleanQuotes, 20));

      // Compute & plot synchronized MACD (12, 26, 9) sub-chart + crossover markers on both charts
      const macdSeriesData = computeMacdSeries(closes);
      const mcInfo = data.indicators?.macdCrossover || null;
      const candleMarkers = [];
      const macdMarkers = [];

      if (macdSeriesData.crossovers.length > 0) {
        const recentCrosses = macdSeriesData.crossovers.slice(-8);
        recentCrosses.forEach((cx, idx) => {
          const isLatest = idx === recentCrosses.length - 1;
          if (cx.type === 'bullish') {
            let label = 'MACD ▲';
            let color = '#10b981';
            if (isLatest && mcInfo && mcInfo.isBullishCrossover) {
              if (mcInfo.isLikelyToSustain) {
                label = `MACD SUSTAIN (${mcInfo.sustainabilityScore}%)`;
                color = '#10b981';
              } else if (mcInfo.isLikelyTemporary) {
                label = `MACD TEMP (${mcInfo.sustainabilityScore}%)`;
                color = '#f87171';
              } else {
                label = `MACD CONFIRM (${mcInfo.sustainabilityScore}%)`;
                color = '#f59e0b';
              }
            }
            candleMarkers.push({ time: cx.time, position: 'belowBar', color, shape: 'arrowUp', text: label });
            macdMarkers.push({ time: cx.time, position: 'belowBar', color, shape: 'arrowUp', text: label });
          } else {
            candleMarkers.push({ time: cx.time, position: 'aboveBar', color: '#ef4444', shape: 'arrowDown', text: 'MACD ▼' });
            macdMarkers.push({ time: cx.time, position: 'aboveBar', color: '#ef4444', shape: 'arrowDown', text: 'MACD ▼' });
          }
        });
      }

      const smInfo = data.indicators?.smartMoney || null;
      if (smInfo && smInfo.accumulationStartDate) {
        const day0Time = String(smInfo.accumulationStartDate).split('T')[0];
        if (cleanQuotes.some(q => q.dateStr === day0Time)) {
          candleMarkers.push({
            time: day0Time,
            position: 'belowBar',
            color: '#38bdf8',
            shape: 'circle',
            text: `🏦 SM Day 0 (${smInfo.sustainedTrendProbPct || 0}% Sust)`
          });
        }
      }
      if (smInfo && smInfo.currentPhase === 'Distribution' && cleanQuotes.length > 0) {
        candleMarkers.push({
          time: cleanQuotes[cleanQuotes.length - 1].dateStr,
          position: 'aboveBar',
          color: '#f87171',
          shape: 'arrowDown',
          text: `⚠️ SM DIST (${smInfo.distributionScore || 0})`
        });
      }
      candleMarkers.sort((a, b) => String(a.time).localeCompare(String(b.time)));

      if (typeof candleSeries.setMarkers === 'function') {
        candleSeries.setMarkers(candleMarkers);
      }

      if (macdChart && macdLineSeries && macdSignalSeries && macdHistSeries) {
        macdHistSeries.setData(macdSeriesData.histogram);
        macdLineSeries.setData(macdSeriesData.macd);
        macdSignalSeries.setData(macdSeriesData.signal);
        if (typeof macdLineSeries.setMarkers === 'function') {
          macdLineSeries.setMarkers(macdMarkers);
        }
        macdChart.timeScale().fitContent();
      }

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

function computeRollingVwapSeries(quotes, period = 20) {
  if (!quotes || quotes.length < period) return [];
  const result = [];
  for (let i = period - 1; i < quotes.length; i++) {
    let pv = 0;
    let vol = 0;
    for (let j = i - period + 1; j <= i; j++) {
      const q = quotes[j];
      const tp = (q.high + q.low + q.close) / 3;
      const v = q.volume > 0 ? q.volume : 1;
      pv += tp * v;
      vol += v;
    }
    if (vol > 0) {
      result.push({ time: quotes[i].dateStr, value: parseFloat((pv / vol).toFixed(2)) });
    }
  }
  return result;
}

function computeMacdSeries(closes) {
  const empty = { macd: [], signal: [], histogram: [], crossovers: [] };
  if (!closes || closes.length < 35) return empty;

  const kFast = 2 / 13;
  const kSlow = 2 / 27;
  const kSig = 2 / 10;

  let fast = 0;
  for (let i = 0; i < 12; i++) fast += closes[i].close;
  fast /= 12;
  for (let i = 12; i < 26; i++) fast = (closes[i].close - fast) * kFast + fast;

  let slow = 0;
  for (let i = 0; i < 26; i++) slow += closes[i].close;
  slow /= 26;

  const rawMacd = [];
  for (let i = 26; i < closes.length; i++) {
    fast = (closes[i].close - fast) * kFast + fast;
    slow = (closes[i].close - slow) * kSlow + slow;
    rawMacd.push({ time: closes[i].time, value: fast - slow });
  }
  if (rawMacd.length < 9) return empty;

  let sig = 0;
  for (let i = 0; i < 9; i++) sig += rawMacd[i].value;
  sig /= 9;

  const macdOut = [];
  const sigOut = [];
  const histOut = [];
  const crossovers = [];

  let prevM = rawMacd[8].value;
  let prevS = sig;
  let prevH = prevM - prevS;

  macdOut.push({ time: rawMacd[8].time, value: parseFloat(prevM.toFixed(2)) });
  sigOut.push({ time: rawMacd[8].time, value: parseFloat(prevS.toFixed(2)) });
  histOut.push({ time: rawMacd[8].time, value: parseFloat(prevH.toFixed(2)), color: prevH >= 0 ? 'rgba(16, 185, 129, 0.75)' : 'rgba(239, 68, 68, 0.75)' });

  for (let i = 9; i < rawMacd.length; i++) {
    const m = rawMacd[i].value;
    sig = (m - sig) * kSig + sig;
    const h = m - sig;
    const t = rawMacd[i].time;

    macdOut.push({ time: t, value: parseFloat(m.toFixed(2)) });
    sigOut.push({ time: t, value: parseFloat(sig.toFixed(2)) });

    let histColor;
    if (h >= 0) {
      histColor = h >= prevH ? 'rgba(16, 185, 129, 0.90)' : 'rgba(16, 185, 129, 0.42)';
    } else {
      histColor = h <= prevH ? 'rgba(239, 68, 68, 0.90)' : 'rgba(239, 68, 68, 0.42)';
    }
    histOut.push({ time: t, value: parseFloat(h.toFixed(2)), color: histColor });

    if (m > sig && prevM <= prevS) {
      crossovers.push({ time: t, type: 'bullish', macd: m, signal: sig, hist: h });
    } else if (m < sig && prevM >= prevS) {
      crossovers.push({ time: t, type: 'bearish', macd: m, signal: sig, hist: h });
    }

    prevM = m;
    prevS = sig;
    prevH = h;
  }

  return { macd: macdOut, signal: sigOut, histogram: histOut, crossovers };
}

function updateChartPriceLines(signal) {
  if (!candleSeries) return;

  priceLines.forEach(line => {
    try { candleSeries.removePriceLine(line); } catch (e) {}
  });
  priceLines = [];

  const entry = signal.entryZone?.bestEntryPrice || signal.entryZone?.idealEntry || signal.suggestedEntry || 0;
  const pullback = signal.entryZone?.pullbackEntry || 0;
  const noChase = signal.entryZone?.noChasePrice || 0;
  const sl = signal.stopLoss || 0;
  const t1 = signal.target1 || 0;
  const t2 = signal.target2 || 0;

  if (entry > 0) {
    priceLines.push(candleSeries.createPriceLine({
      price: entry,
      color: '#38bdf8',
      lineWidth: 2,
      lineStyle: LightweightCharts.LineStyle.Dashed,
      axisLabelVisible: true,
      title: 'BEST ENTRY'
    }));
  }
  if (pullback > 0 && Math.abs(pullback - entry) / Math.max(1, entry) > 0.008) {
    priceLines.push(candleSeries.createPriceLine({
      price: pullback,
      color: '#60a5fa',
      lineWidth: 1,
      lineStyle: LightweightCharts.LineStyle.Dotted,
      axisLabelVisible: true,
      title: 'PULLBACK'
    }));
  }
  if (noChase > 0 && Math.abs(noChase - entry) / Math.max(1, entry) > 0.005) {
    priceLines.push(candleSeries.createPriceLine({
      price: noChase,
      color: '#fb923c',
      lineWidth: 1,
      lineStyle: LightweightCharts.LineStyle.SparseDotted,
      axisLabelVisible: true,
      title: 'NO CHASE'
    }));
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
    tbody.innerHTML = '<tr><td colspan="14" style="text-align:center; padding:1.5rem; color:#94a3b8;">No stocks matching the selected quantitative criteria.</td></tr>';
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
    const gemOverall = s.geminiOverallRating || '';
    const gemCls = getGeminiVerdictBadgeClass(gemOverall);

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
        <td>
          ${gemOverall
            ? `<span class="tbl-badge ${gemCls}">✨ ${gemOverall}</span><div style="font-size:0.64rem; color:#94a3b8; margin-top:2px;">Sw: ${s.geminiSwingRating || '--'} · Pos: ${s.geminiPositionalRating || '--'}</div>`
            : `<button type="button" class="btn-table-action" style="white-space:nowrap;" onclick="event.stopPropagation(); runExplicitGeminiAnalysisForSymbol('${s.symbol}', this)">✨ Gemini Analysis</button>`}
        </td>
        <td style="color:var(--bullish); font-weight:700;">${isAnalyzed ? `₹${(s.target1 || 0).toFixed(1)}` : '--'}</td>
        <td style="color:var(--bearish); font-weight:600;">${isAnalyzed ? `₹${(s.stopLoss || 0).toFixed(1)}` : '--'}</td>
        <td>
          <div style="display:flex; flex-direction:column; gap:0.25rem;">
            <button class="btn-table-action" onclick="event.stopPropagation(); loadStock('${s.symbol}')">Analyze</button>
            ${renderQuickAddPositionButton(s.symbol, isAnalyzed ? price : 0, s.name || s.displayName, s.sector)}
          </div>
        </td>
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

let scannerSearchQuery = '';

function onScannerSearchInput(value) {
  scannerSearchQuery = String(value || '').trim().toUpperCase();
  const clearBtn = document.getElementById('scanner-search-clear');
  if (clearBtn) clearBtn.hidden = scannerSearchQuery.length === 0;
  scannerPage = 1;
  applyScannerFilter();
}

function clearScannerSearch() {
  const input = document.getElementById('scanner-stock-search');
  if (input) input.value = '';
  onScannerSearchInput('');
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

  if (scannerSearchQuery) {
    filtered = filtered.filter(s => {
      const hay = `${s.symbol || ''} ${s.displayName || ''} ${s.name || ''} ${s.sector || ''} ${s.category || ''}`.toUpperCase();
      return hay.includes(scannerSearchQuery);
    });
  }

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
