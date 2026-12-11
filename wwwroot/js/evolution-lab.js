// Evolution Lab Controller — connects UI to /api/evolution/* endpoints

let evoPollTimer = null;
let evoStockReportsCache = [];
let evoWasRunning = false;
let evoLastRunSeedsRaw = '';

function randomizeEvolutionSeeds() {
  const input = document.getElementById('evo-seeds');
  if (!input) return;
  const seeds = Array.from({ length: 4 }, () => Math.floor(100000 + Math.random() * 899999));
  input.value = seeds.join(', ');
}

function buildEvolutionPayload() {
  const seedsRaw = (document.getElementById('evo-seeds')?.value || '20261128,133742,424242,777333')
    .split(',')
    .map(s => parseInt(s.trim(), 10))
    .filter(n => Number.isFinite(n));

  return {
    mode: parseInt(document.getElementById('evo-mode')?.value || '2', 10),
    targetMarketRegime: document.getElementById('evo-target-regime')?.value || 'all',
    populationSize: parseInt(document.getElementById('evo-pop')?.value || '64', 10),
    generations: parseInt(document.getElementById('evo-gens')?.value || '30', 10),
    randomSeeds: seedsRaw.length > 0 ? seedsRaw : [20261128, 133742, 424242, 777333],
    historicalRange: document.getElementById('evo-range')?.value || '5y',
    walkForwardFolds: parseInt(document.getElementById('evo-folds')?.value || '4', 10),
    holdoutFraction: (parseFloat(document.getElementById('evo-holdout')?.value || '20') / 100),
    initialCapital: parseFloat(document.getElementById('evo-capital')?.value || '1000000')
  };
}

async function refreshEvolutionLab(includeLists = true) {
  if (includeLists) {
    loadHistoricalWarehouseStatus();
    loadNifty500RuleGaStatus();
    loadSmartMoneyGaStatus();
  }
  try {
    const curRes = await fetch('/api/evolution/current');
    let cur = null;
    if (curRes.ok) {
      cur = await curRes.json();
      const justFinished = evoWasRunning && !(cur.hasExperiment && cur.isRunning);
      evoWasRunning = Boolean(cur.hasExperiment && cur.isRunning);

      await renderCurrentEvolution(cur);
      if (cur.hasExperiment && cur.isRunning) {
        scheduleEvoPoll();
      } else {
        clearEvoPoll();
      }

      if (justFinished) {
        includeLists = true;
        if (typeof reloadDashboardFreshAfterEvolution === 'function') {
          reloadDashboardFreshAfterEvolution();
        }
      }
    }

    if (includeLists) {
      const [expRes, regRes] = await Promise.all([
        fetch('/api/evolution/experiments'),
        fetch('/api/evolution/approved')
      ]);
      if (expRes.ok) {
        renderExperimentsList(await expRes.json());
      }
      if (regRes.ok) {
        renderApprovedRegistry(await regRes.json());
      }
    }
  } catch (e) {
    console.debug('Evolution Lab refresh error:', e);
  }
}

function scheduleEvoPoll() {
  if (evoPollTimer) return;
  evoPollTimer = setTimeout(async () => {
    evoPollTimer = null;
    await refreshEvolutionLab(false);
  }, 2000);
}

function clearEvoPoll() {
  if (evoPollTimer) {
    clearTimeout(evoPollTimer);
    evoPollTimer = null;
  }
}

async function refreshSavedElitesToday() {
  const payload = buildEvolutionPayload();
  const msgEl = document.getElementById('evo-status-msg');
  try {
    const res = await fetch('/api/evolution/refresh-elites?ifNotRunning=false&maxAgeDays=365', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    if (!res.ok) {
      throw new Error(`Failed to start fast elite refresh (${res.status}).`);
    }
    evoWasRunning = true;
    await refreshEvolutionLab(true);
  } catch (err) {
    console.error('Fast elite refresh failed:', err);
    if (msgEl) msgEl.textContent = `Could not run fast elite refresh: ${err.message}`;
  }
}

async function startEvolutionExperiment() {
  const seedsInput = document.getElementById('evo-seeds');
  const currentSeedsRaw = (seedsInput?.value || '').trim();
  // Automatically advance seeds when re-running with the same previous seeds so evolution explores fresh strategies
  if (seedsInput && evoLastRunSeedsRaw && currentSeedsRaw === evoLastRunSeedsRaw) {
    randomizeEvolutionSeeds();
  }
  evoLastRunSeedsRaw = (seedsInput?.value || '').trim();

  const payload = buildEvolutionPayload();
  const msgEl = document.getElementById('evo-status-msg');
  try {
    const res = await fetch('/api/evolution/start', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    if (!res.ok) {
      throw new Error(`Failed to start evolution (${res.status}).`);
    }
    evoWasRunning = true;
    await refreshEvolutionLab(true);
  } catch (err) {
    console.error('Start evolution failed:', err);
    if (msgEl) msgEl.textContent = `Could not start evolution: ${err.message}`;
  }
}

async function pauseEvolutionExperiment() {
  await fetch('/api/evolution/pause', { method: 'POST' });
  await refreshEvolutionLab(true);
}

async function resumeEvolutionExperiment() {
  await fetch('/api/evolution/resume', { method: 'POST' });
  evoWasRunning = true;
  await refreshEvolutionLab(true);
}

async function cancelEvolutionExperiment() {
  await fetch('/api/evolution/cancel', { method: 'POST' });
  await refreshEvolutionLab(true);
}

async function renderCurrentEvolution(data) {
  const pill = document.getElementById('evo-status-pill');
  const badge = document.getElementById('evo-lifecycle-badge');
  const msg = document.getElementById('evo-status-msg');
  const prog = document.getElementById('evo-progress-text');

  if (!data || !data.hasExperiment) {
    if (pill) pill.textContent = 'IDLE';
    return;
  }

  let state = data.lifecycleState || 'RESEARCHING';
  const holdoutSharpe = Number(data.walkForwardReport?.finalHoldoutMetrics?.portfolioSharpeRatio ?? 0);
  // P1 Fix: Hard-gate "APPROVED" display against statistical significance (Holdout Sharpe >= 0.75) so noisy/low-DSR models show INCUBATION!
  const lowStatConfidence = state.includes('APPROVED') && holdoutSharpe < 0.75;
  if (lowStatConfidence) {
    state = `⚠️ INCUBATION (Sharpe ${holdoutSharpe.toFixed(2)} < 0.75)`;
  }
  if (pill) pill.textContent = data.isRunning ? `${data.currentGeneration}/${data.totalGenerations}` : (lowStatConfidence ? 'INCUBATION' : state.split(' ')[0]);
  if (badge) {
    badge.textContent = state;
    badge.className = `tbl-badge ${lowStatConfidence ? 'hold' : state.includes('APPROVED') ? 'strong-buy' : state.includes('REJECTED') ? 'sell' : state.includes('TRAINING') ? 'buy' : 'hold'}`;
  }
  if (msg) msg.textContent = data.statusMessage || '';
  if (prog) prog.textContent = `Seed ${data.currentSeedIndex || 0} · Gen ${data.currentGeneration || 0} / ${data.totalGenerations || 0}`;

  const hist = data.generationHistory || [];
  const latest = hist.length > 0 ? hist[hist.length - 1] : null;
  const dr = data.dataReadinessSummary;

  document.getElementById('evo-kpi-gen').textContent = `${data.currentGeneration} / ${data.totalGenerations} (Pop ${data.config?.populationSize || 60})`;
  document.getElementById('evo-kpi-stocks').textContent = dr ? `${dr.swingEligibleCount} Swing / ${dr.positionalEligibleCount} Pos (${dr.totalConstituents} total)` : '--';
  document.getElementById('evo-kpi-best-fit').textContent = latest ? `${latest.historicalBestFitness}/100` : '--';
  document.getElementById('evo-kpi-med-worst').textContent = latest ? `${latest.medianFitness} / ${latest.worstFitness}` : '--';
  document.getElementById('evo-kpi-diversity').textContent = latest ? `${latest.populationDiversity}%` : '--%';
  document.getElementById('evo-kpi-ops').textContent = latest ? `${latest.mutationCount} / ${latest.crossoverCount} / ${latest.explorationCount}` : '--';

  const wf = data.walkForwardReport;
  if (wf && wf.aggregateWalkForward) {
    document.getElementById('evo-kpi-wf').textContent = `${wf.aggregateWalkForward.portfolioCagrPercent}% CAGR (PF ${wf.aggregateWalkForward.profitFactor})`;
    document.getElementById('evo-kpi-holdout').textContent = `${wf.finalHoldoutMetrics.portfolioCagrPercent}% CAGR (Sharpe ${wf.finalHoldoutMetrics.portfolioSharpeRatio})`;
  } else {
    document.getElementById('evo-kpi-wf').textContent = data.isRunning ? 'Pending...' : '--';
    document.getElementById('evo-kpi-holdout').textContent = data.isRunning ? 'Untouched' : '--';
  }

  const bestBox = document.getElementById('evo-best-genome-box');
  if (bestBox) {
    const g = data.bestOverallGenome;
    bestBox.innerHTML = g
      ? `<strong>Best Genome:</strong> ${g.summary} · <strong>Verdict:</strong> ${data.approvalReason || data.lifecycleState}`
      : `<strong>Status:</strong> ${data.statusMessage || 'Searching...'}`;
  }

  if (dr) {
    document.getElementById('evo-readiness-summary').textContent =
      `Available: ${dr.availableStocks}/${dr.totalConstituents} · Swing Eligible: ${dr.swingEligibleCount} · Positional Eligible: ${dr.positionalEligibleCount} · Split/Adj Normalized: ${dr.corporateActionsAdjustedCount} · ${dr.survivorshipBiasLimitation}`;
  }

  renderEvolutionFitnessChart(hist);
  renderEvolutionWalkForward(wf);
  renderEvolutionComparison(data.comparisonVsOriginal);
  renderEvolutionFamilies(data.strategyFamilyRankings || []);
  renderEvolutionSectors(data.sectorReports || []);
  renderEvolutionHistoryTable(hist);

  if (!data.isRunning && data.stockReportSummary && data.stockReportSummary.total > 0) {
    const stRes = await fetch('/api/evolution/stocks');
    if (stRes.ok) {
      evoStockReportsCache = await stRes.json();
      renderEvolutionStockReports();
    }
  }
}

function renderEvolutionFitnessChart(hist) {
  const canvas = document.getElementById('evo-fitness-canvas');
  if (!canvas) return;
  canvas.width = canvas.parentElement?.clientWidth ? canvas.parentElement.clientWidth - 32 : 580;
  const ctx = canvas.getContext('2d');
  const w = canvas.width, h = canvas.height;
  ctx.fillStyle = '#0f1522';
  ctx.fillRect(0, 0, w, h);

  if (!hist || hist.length < 2) {
    ctx.fillStyle = '#64748b';
    ctx.font = '12px sans-serif';
    ctx.fillText('Fitness progression renders after Generation 2...', 20, h / 2);
    return;
  }

  const padL = 42, padR = 14, padT = 18, padB = 24;
  const plotW = w - padL - padR, plotH = h - padT - padB;
  const maxFit = 100, minFit = 0;

  const drawSeries = (getter, color, width) => {
    ctx.strokeStyle = color;
    ctx.lineWidth = width;
    ctx.beginPath();
    hist.forEach((pt, idx) => {
      const x = padL + (plotW * idx) / (hist.length - 1);
      const y = padT + plotH * (1 - (Number(getter(pt)) - minFit) / (maxFit - minFit));
      if (idx === 0) ctx.moveTo(x, y);
      else ctx.lineTo(x, y);
    });
    ctx.stroke();
  };

  drawSeries(p => p.worstFitness, '#ef4444', 1);
  drawSeries(p => p.medianFitness, '#f59e0b', 1.5);
  drawSeries(p => p.bestFitness, '#38bdf8', 1.8);
  drawSeries(p => p.historicalBestFitness, '#10b981', 2.4);

  ctx.fillStyle = '#94a3b8';
  ctx.font = '10px monospace';
  ctx.fillText('100', 8, padT + 6);
  ctx.fillText('0', 14, h - padB);
  ctx.fillText('HistBest(Green) GenBest(Blue) Median(Amber) Worst(Red)', padL, h - 6);
}

function renderEvolutionWalkForward(wf) {
  const diag = document.getElementById('evo-wf-diagnostics');
  const tbody = document.getElementById('evo-folds-tbody');
  if (!wf) return;
  if (diag) {
    diag.textContent = `Holdout (${wf.holdoutWindow}): CAGR ${wf.finalHoldoutMetrics?.portfolioCagrPercent}% · Sharpe ${wf.finalHoldoutMetrics?.portfolioSharpeRatio} · Sortino ${wf.finalHoldoutMetrics?.portfolioSortinoRatio} · MaxDD ${wf.finalHoldoutMetrics?.portfolioMaxDrawdownPercent}% · IS→Holdout Degrad ${wf.inSampleToHoldoutDegradationPct}% · Prob Loss ${wf.probabilityOfLossPercent}% · PBO ${wf.probabilityOfBacktestOverfittingPercent}% (${wf.overfittingDiagnostic})`;
  }
  if (tbody) {
    tbody.innerHTML = (wf.folds || []).map(f => `
      <tr>
        <td>Fold ${f.foldIndex}</td>
        <td>${f.validationWindow}</td>
        <td class="${f.validationMetrics.portfolioCagrPercent >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${f.validationMetrics.portfolioCagrPercent}%</td>
        <td>${f.validationMetrics.portfolioSharpeRatio}</td>
        <td>${f.validationMetrics.portfolioMaxDrawdownPercent}%</td>
        <td>${f.degradationPercent}%</td>
      </tr>
    `).join('');
  }
}

function renderEvolutionComparison(comp) {
  const verdict = document.getElementById('evo-comparison-verdict');
  const tbody = document.getElementById('evo-comparison-tbody');
  if (!comp) return;
  if (verdict) verdict.textContent = comp.honestVerdict;
  if (tbody) {
    const rows = [
      ['Candidate Strategies Tested', comp.originalCandidateStrategiesCount, comp.newCandidateStrategiesCount],
      ['Validation Methodology', comp.originalValidationMethod, comp.newValidationMethod],
      ['Holdout Portfolio CAGR %', `${comp.originalPortfolioCagrPct}%`, `${comp.newPortfolioCagrPct}%`],
      ['Holdout Max Drawdown %', `${comp.originalMaxDrawdownPct}%`, `${comp.newMaxDrawdownPct}%`],
      ['Holdout Sharpe / Sortino', `${comp.originalSharpe} / ${comp.originalSortino}`, `${comp.newSharpe} / ${comp.newSortino}`],
      ['Walk-Forward Avg CAGR %', `${comp.originalOutOfSampleReturnPct}%`, `${comp.newOutOfSampleReturnPct}%`],
      ['Regime Stability Score', `${comp.originalStabilityScore}%`, `${comp.newStabilityScore}%`]
    ];
    tbody.innerHTML = rows.map(r => `<tr><td><b>${r[0]}</b></td><td>${r[1]}</td><td><b>${r[2]}</b></td></tr>`).join('');
  }
}

function renderEvolutionFamilies(list) {
  const tbody = document.getElementById('evo-families-tbody');
  if (!tbody) return;
  tbody.innerHTML = list.slice(0, 12).map(f => `
    <tr>
      <td>${f.category}</td>
      <td><b>${f.strategyFamily}</b></td>
      <td>${f.candidatesEvaluated}</td>
      <td><b>${f.bestFitness}</b></td>
      <td class="${f.avgWalkForwardReturnPct >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${f.avgWalkForwardReturnPct}%</td>
      <td>${f.avgSharpe}</td>
      <td>${f.avgWinRatePct}%</td>
    </tr>
  `).join('');
}

function renderEvolutionSectors(list) {
  const tbody = document.getElementById('evo-sectors-tbody');
  if (!tbody) return;
  tbody.innerHTML = list.map(s => `
    <tr>
      <td><b>${s.sectorGroup}</b></td>
      <td>${s.stockCount}</td>
      <td>${s.walkForwardMetrics.compositeFitness}</td>
      <td class="${s.walkForwardMetrics.portfolioCagrPercent >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${s.walkForwardMetrics.portfolioCagrPercent}%</td>
      <td class="${s.improvementOverGlobalFitness >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${s.improvementOverGlobalFitness >= 0 ? '+' : ''}${s.improvementOverGlobalFitness}</td>
      <td style="font-size:0.7rem; color:var(--text-muted);">${s.adaptedGenome.summary}</td>
    </tr>
  `).join('');
}

function renderEvolutionHistoryTable(hist) {
  const tbody = document.getElementById('evo-history-tbody');
  if (!tbody) return;
  tbody.innerHTML = hist.slice().reverse().slice(0, 60).map(h => `
    <tr>
      <td>#${h.seedIndex + 1}</td>
      <td><b>Gen ${h.generation}</b></td>
      <td>${h.bestFitness}</td>
      <td><b>${h.historicalBestFitness}</b></td>
      <td>${h.medianFitness}</td>
      <td>${h.populationDiversity}%</td>
      <td>${h.mutationCount}/${h.crossoverCount}/${h.explorationCount}</td>
      <td>${h.bestMetrics?.portfolioCagrPercent ?? 0}% / -${h.bestMetrics?.portfolioMaxDrawdownPercent ?? 0}%</td>
      <td style="font-size:0.72rem; color:${h.stagnationDetected ? '#fbbf24' : '#cbd5e1'};">${h.improvementReason}</td>
    </tr>
  `).join('');
}

function computeBuyPreferenceScoreClient(r) {
  if (typeof r.buyPreferenceScore === 'number' && r.buyPreferenceScore !== 0) {
    return r.buyPreferenceScore;
  }
  let score = 0;
  if (r.backtestedAlgoApproved) score += 1000;
  else if (r.approvalStatus !== 'INSUFFICIENT EVIDENCE') score += 200;
  if (r.entryTriggeredNow) score += r.backtestedAlgoApproved ? 400 : 100;
  score += Number(r.calibratedProbabilityPct || 0) * 2.5;
  score += Math.max(-30, Math.min(50, Number(r.holdoutReturnPct || 0)));
  score += Math.max(-30, Math.min(50, Number(r.outOfSampleReturnPct || 0))) * 0.8;
  score += Math.max(-20, Math.min(30, Number(r.sharpeRatio || 0) * 10));
  score += Number(r.strategyStabilityScore || 0) * 0.3;
  score += Math.max(-15, Math.min(25, Number(r.netReturnPct || 0) * 0.15));
  return score;
}

function renderEvolutionStockReports() {
  const tbody = document.getElementById('evo-stocks-tbody');
  const filter = document.getElementById('evo-stock-filter')?.value || 'all';
  const sortBy = document.getElementById('evo-stock-sort')?.value || 'preference';
  if (!tbody) return;

  let rows = evoStockReportsCache.filter(r => {
    if (filter === 'all') return true;
    if (filter === 'buy-now') return Boolean(r.backtestedAlgoApproved && r.entryTriggeredNow);
    return r.approvalStatus === filter;
  });

  rows.sort((a, b) => {
    if (sortBy === 'symbol') return String(a.symbol || '').localeCompare(String(b.symbol || ''));
    if (sortBy === 'prob') return Number(b.calibratedProbabilityPct || 0) - Number(a.calibratedProbabilityPct || 0);
    if (sortBy === 'holdout') return Number(b.holdoutReturnPct || 0) - Number(a.holdoutReturnPct || 0);
    if (sortBy === 'net') return Number(b.netReturnPct || 0) - Number(a.netReturnPct || 0);
    return computeBuyPreferenceScoreClient(b) - computeBuyPreferenceScoreClient(a);
  });

  if (rows.length === 0) {
    tbody.innerHTML = '<tr><td colspan="12" class="portfolio-empty">No stocks match the selected filter.</td></tr>';
    return;
  }

  tbody.innerHTML = rows.map((r, idx) => {
    const rank = r.buyPreferenceRank > 0 && sortBy === 'preference' && filter === 'all' ? r.buyPreferenceRank : (idx + 1);
    const isBuyNow = Boolean(r.backtestedAlgoApproved && r.entryTriggeredNow);
    const badgeClass = isBuyNow ? 'strong-buy' : (r.backtestedAlgoApproved ? 'buy' : (r.approvalStatus === 'INSUFFICIENT EVIDENCE' ? 'hold' : 'sell'));
    const signalTag = isBuyNow
      ? '<div style="font-size:0.65rem; color:#34d399; font-weight:800; margin-top:2px;">🔥 BUY CANDIDATE NOW</div>'
      : (r.backtestedAlgoApproved
        ? '<div style="font-size:0.65rem; color:#94a3b8; margin-top:2px;">⏳ Awaiting Entry Trigger</div>'
        : (r.entryTriggeredNow ? '<div style="font-size:0.65rem; color:#fbbf24; margin-top:2px;">⚡ Entry Triggered (Unapproved)</div>' : ''));

    return `
      <tr onclick="loadStock('${r.symbol}'); switchDashboardTab('analysis');">
        <td><b>#${rank}</b></td>
        <td><b>${r.symbol}</b><div class="tbl-name">${r.companyName}</div></td>
        <td>${r.sectorGroup}</td>
        <td>
          <span class="tbl-badge ${badgeClass}">${r.approvalStatus}</span>
          ${signalTag}
        </td>
        <td>${r.calibratedProbabilityPct}% (n=${r.probabilitySampleSize}, ${r.probabilityReliability})</td>
        <td class="${r.netReturnPct >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${r.netReturnPct}%</td>
        <td>${r.outOfSampleReturnPct}% / ${r.holdoutReturnPct}%</td>
        <td>${r.winRatePct}% / ${r.profitFactor}</td>
        <td>-${r.maxDrawdownPct}%</td>
        <td style="font-size:0.7rem;">${r.bestSwingStrategy}<br>${r.bestPositionalStrategy}</td>
        <td>${r.dataQualityStatus}</td>
        <td>
          <div style="display:flex; flex-direction:column; gap:0.25rem;">
            <button type="button" class="btn-table-action" onclick="event.stopPropagation(); loadStock('${r.symbol}'); switchDashboardTab('analysis');">Analyze</button>
            ${typeof renderQuickAddPositionButton === 'function' ? renderQuickAddPositionButton(r.symbol, 0, r.companyName || r.symbol, r.sector || r.sectorGroup || '') : ''}
          </div>
        </td>
      </tr>
    `;
  }).join('');
}

function formatEvoTargetRegime(r) {
  switch (String(r || 'all').toLowerCase()) {
    case 'strong_bullish': return '🚀 Strong Bull';
    case 'weak_bullish': return '🐂 Weak Bull';
    case 'sideways': return '🦀 Sideways';
    case 'bearish': return '🐻 Bearish';
    default: return '🌐 All Regimes';
  }
}

function renderExperimentsList(list) {
  const tbody = document.getElementById('evo-experiments-tbody');
  if (!tbody) return;
  tbody.innerHTML = (list || []).map(e => `
    <tr>
      <td><b>${e.experimentId}</b><div class="tbl-name">${e.mode} · ${formatEvoTargetRegime(e.targetMarketRegime)} · Pop ${e.populationSize}</div></td>
      <td>${e.lifecycleState}</td>
      <td>${e.currentGeneration}/${e.totalGenerations}</td>
      <td>${e.holdoutCagr ?? '--'}% / ${e.holdoutSharpe ?? '--'}</td>
      <td>${e.pbo ?? '--'}%</td>
      <td>${e.approvedStocks}</td>
    </tr>
  `).join('');
}

function renderApprovedRegistry(list) {
  const tbody = document.getElementById('evo-registry-tbody');
  if (!tbody) return;
  if (!list || list.length === 0) {
    tbody.innerHTML = '<tr><td colspan="6" class="portfolio-empty">No algorithms have passed strict Walk-Forward + Holdout approval yet.</td></tr>';
    return;
  }
  tbody.innerHTML = list.map(r => `
    <tr>
      <td>${new Date(r.approvedAtUtc).toLocaleDateString('en-IN')}</td>
      <td>${r.mode}</td>
      <td class="portfolio-positive">${r.holdoutCagrPct}%</td>
      <td>${r.holdoutSharpe}</td>
      <td>-${r.holdoutMaxDrawdownPct}%</td>
      <td style="font-size:0.7rem;">${r.genome?.summary || '--'}</td>
    </tr>
  `).join('');
}

// ==================== LOCAL 1999-2026 WAREHOUSE & SECTION 11-21 12-GENE RULE GA ====================

let ruleGaPollTimer = null;

async function loadHistoricalWarehouseStatus() {
  const el = document.getElementById('hist-warehouse-summary');
  if (el) {
    try {
      const res = await fetch('/api/historical/status', { cache: 'no-store' });
      if (res.ok) {
        const m = await res.json();
        const earliest = m.earliestBarDate ? String(m.earliestBarDate).slice(0, 10) : '--';
        const latest = m.latestBarDate ? String(m.latestBarDate).slice(0, 10) : '--';
        el.textContent = `📦 Local Warehouse: ${m.totalStoredSymbols || 0} symbols (${m.nifty500CoveredSymbols || 0}/501 Nifty 500) · ${Number(m.totalBarsStored || 0).toLocaleString('en-IN')} daily bars (${earliest} → ${latest}) · ${m.splitGlitchesRepaired || 0} split glitches repaired.`;
      }
    } catch (err) {
      console.debug('Historical warehouse status error:', err);
    }
  }
  loadReconciliationStatus();
}

let reconPollTimer = null;

async function loadReconciliationStatus() {
  if (reconPollTimer) { clearTimeout(reconPollTimer); reconPollTimer = null; }
  const el = document.getElementById('hist-reconciliation-summary');
  const btn = document.getElementById('btn-hist-reconcile');
  try {
    const res = await fetch('/api/historical/reconciliation/status', { cache: 'no-store' });
    if (!res.ok) return;
    const s = await res.json();
    const iw = s.intradayWarehouse || {};
    if (btn) {
      btn.disabled = Boolean(s.isRunning);
      btn.textContent = s.isRunning ? '⏳ Reconciling EOD + 5m/15m...' : '📥 Reconcile EOD + 5m/15m';
    }
    if (el) {
      const nextStr = s.nextScheduledRunIst ? String(s.nextScheduledRunIst).replace('T', ' ').slice(0, 16) + ' IST' : '16:10 IST';
      const archiveTxt = (iw.totalBars5m > 0 || iw.totalBars15m > 0)
        ? `Intraday Archive: 5m ${Number(iw.totalBars5m || 0).toLocaleString('en-IN')} bars (${iw.totalSymbols5m || 0} sym) · 15m ${Number(iw.totalBars15m || 0).toLocaleString('en-IN')} bars (${iw.totalSymbols15m || 0} sym)`
        : 'Intraday 5m/15m archive ready to seed';
      el.textContent = s.isRunning
        ? `⏳ ${s.statusMessage || 'Reconciling...'}`
        : `⏱ Auto Post-Market Reconciliation (Next: ${nextStr}) · Last: ${s.lastReconciledTradingDateIst || 'Pending'} · ${archiveTxt}`;
    }
    const apDaily = document.getElementById('autopilot-daily-val');
    const apWeekly = document.getElementById('autopilot-weekly-val');
    const apMonthly = document.getElementById('autopilot-monthly-val');
    const apSummary = document.getElementById('autopilot-schedule-summary');
    if (apDaily) {
      const nextDaily = s.nextScheduledRunIst ? String(s.nextScheduledRunIst).replace('T', ' ').slice(0, 16) + ' IST' : '16:10 IST';
      apDaily.textContent = `Last: ${s.lastReconciledTradingDateIst || '--'} · Next: ${nextDaily}`;
    }
    if (apWeekly) {
      apWeekly.textContent = `Last: ${s.lastWeeklyHealthCheckDateIst || '--'} · Next: ${s.nextWeeklyHealthCheckDateIst || '--'}`;
    }
    if (apMonthly) {
      apMonthly.textContent = `Last: ${s.lastMonthlyFullEvolutionDateIst || '--'} · Next: ${s.nextMonthlyFullEvolutionDateIst || '--'}`;
    }
    if (apSummary && s.autoPilotSummary) {
      apSummary.textContent = s.autoPilotSummary;
    }
    if (s.isRunning) {
      reconPollTimer = setTimeout(loadReconciliationStatus, 2500);
    }
  } catch (err) {
    console.debug('Reconciliation status error:', err);
  }
}

async function runPostMarketReconciliationNow() {
  const btn = document.getElementById('btn-hist-reconcile');
  const el = document.getElementById('hist-reconciliation-summary');
  if (btn) { btn.disabled = true; btn.textContent = '⏳ Reconciling EOD + 5m/15m...'; }
  try {
    const res = await fetch('/api/historical/reconciliation/run?includeIntraday=true', { method: 'POST' });
    const d = await res.json();
    if (el) el.textContent = `⏳ ${d.statusMessage || 'Started reconciliation...'}`;
    loadReconciliationStatus();
  } catch (err) {
    if (el) el.textContent = `Reconciliation error: ${err.message}`;
    if (btn) { btn.disabled = false; btn.textContent = '📥 Reconcile EOD + 5m/15m'; }
  }
}

async function syncHistoricalMissingBars() {
  const btn = document.getElementById('btn-hist-delta-sync');
  const el = document.getElementById('hist-warehouse-summary');
  if (btn) { btn.disabled = true; btn.textContent = '⏳ Syncing Missing Bars...'; }
  if (el) el.textContent = 'Syncing ONLY missing recent daily bars from Yahoo Finance into data/historical/symbols/...';
  try {
    const res = await fetch('/api/historical/sync?force=true', { method: 'POST' });
    if (!res.ok) throw new Error(`Sync failed (${res.status})`);
    const m = await res.json();
    const earliest = m.earliestBarDate ? String(m.earliestBarDate).slice(0, 10) : '--';
    const latest = m.latestBarDate ? String(m.latestBarDate).slice(0, 10) : '--';
    if (el) {
      el.textContent = `✓ Synced! ${m.totalStoredSymbols} symbols (${earliest} → ${latest}) · +${m.deltaBarsAppendedLastSync || 0} missing bars appended locally.`;
    }
  } catch (err) {
    if (el) el.textContent = `Sync error: ${err.message}`;
  } finally {
    if (btn) { btn.disabled = false; btn.textContent = '🔄 Sync Missing Bars (Delta)'; }
  }
}

async function runNifty500RuleGa() {
  const btn = document.getElementById('btn-run-rule-ga');
  const statusEl = document.getElementById('rule-ga-status-bar');
  if (btn) { btn.disabled = true; btn.textContent = '⏳ Running 12-Gene GA...'; }
  try {
    const range = document.getElementById('evo-range')?.value || 'max';
    const computeMode = document.getElementById('rga-compute-mode')?.value || 'auto';
    const preset = document.getElementById('rga-scale-preset')?.value || 'writeup';
    const popSize = preset === 'heavy' ? 400 : preset === 'writeup' ? 240 : 96;
    const maxGens = preset === 'heavy' ? 100 : preset === 'writeup' ? 80 : 45;
    const testMonths = preset === 'heavy' ? 6 : 12;

    const res = await fetch('/api/evolution/rule-ga/run', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        historicalRange: range,
        computeMode,
        populationSize: popSize,
        maxGenerations: maxGens,
        trainYears: 5,
        testMonths,
        holdoutYears: 3,
        applyStcgTax20Pct: true,
        runPermutationNullTest: true,
        nullTestRepetitions: preset === 'heavy' ? 12 : 8,
        runPlateauRobustness: true
      })
    });
    const data = await res.json();
    if (statusEl) statusEl.innerHTML = `<strong>12-Gene Rule GA:</strong> ${escapeHtmlAttr(data.statusMessage || 'Running...')}`;
    loadNifty500RuleGaStatus();
  } catch (err) {
    if (statusEl) statusEl.innerHTML = `<strong>Error:</strong> ${escapeHtmlAttr(err.message)}`;
    if (btn) { btn.disabled = false; btn.textContent = '🧬 Run 12-Gene Walk-Forward GA'; }
  }
}

async function loadNifty500RuleGaStatus() {
  if (ruleGaPollTimer) { clearTimeout(ruleGaPollTimer); ruleGaPollTimer = null; }
  const btn = document.getElementById('btn-run-rule-ga');
  const statusEl = document.getElementById('rule-ga-status-bar');
  try {
    const res = await fetch('/api/evolution/rule-ga/latest', { cache: 'no-store' });
    if (!res.ok) return;
    const data = await res.json();
    const dev = data.computeDevice;
    const devTag = dev
      ? (dev.cudaAvailable
        ? ` · <span style="color:#34d399; font-weight:700;">⚡ ${escapeHtmlAttr(dev.activeDefaultBackend)}</span>`
        : ` · <span style="color:#38bdf8;">🖥 ${escapeHtmlAttr(dev.activeDefaultBackend)}</span>`)
      : '';
    if (btn) {
      btn.disabled = Boolean(data.isRunning);
      btn.textContent = data.isRunning ? '⏳ Running 12-Gene GA...' : '🧬 Run 12-Gene Walk-Forward GA';
    }
    if (statusEl) {
      const msg = (data.statusMessage && data.statusMessage !== 'Idle') ? data.statusMessage : 'Ready to run 12-gene walk-forward validation across 1999–2026.';
      statusEl.innerHTML = `<strong>12-Gene Rule GA (${data.isRunning ? 'RUNNING' : 'READY'}):</strong> ${escapeHtmlAttr(msg)}${devTag}`;
    }
    if (data.report) {
      renderNifty500RuleGaReport(data.report);
    }
    if (data.isRunning) {
      ruleGaPollTimer = setTimeout(loadNifty500RuleGaStatus, 2500);
    }
  } catch (err) {
    console.debug('Rule GA poll error:', err);
  }
}

function renderNifty500RuleGaReport(r) {
  const wrap = document.getElementById('rule-ga-results-wrap');
  if (!wrap || !r) return;
  wrap.hidden = false;

  const oos = r.chainedOosMetrics || {};
  const ho = r.finalHoldoutMetrics || {};
  const d2 = r.doubleCostStressMetrics || {};
  const nt = r.nullTest || null;

  const set = (id, txt) => { const el = document.getElementById(id); if (el) el.textContent = txt; };
  set('rga-oos-sharpe', `${oos.netSharpeRatio ?? '--'} [${oos.bootstrapSharpeCiLow ?? '--'}, ${oos.bootstrapSharpeCiHigh ?? '--'}]`);
  set('rga-oos-cagr', `${oos.netCagrPct ?? '--'}% / ${oos.afterTaxCagrPct ?? '--'}% AT`);
  set('rga-holdout', `${ho.netCagrPct ?? '--'}% CAGR · Sh ${ho.netSharpeRatio ?? '--'} (-${ho.maxDrawdownPct ?? '--'}% DD)`);
  set('rga-dsr', `${oos.deflatedSharpeProbabilityPct ?? '--'}% (${Number(r.totalEvaluationsCount || 0).toLocaleString('en-IN')} evals)`);
  set('rga-rand-pct', `${r.gaPercentileVsRandom ?? '--'}th pct (Med ${r.randomPortfolioMedianSharpe ?? '--'})`);
  set('rga-2x-cost', `${d2.netCagrPct ?? '--'}% CAGR · Sh ${d2.netSharpeRatio ?? '--'}`);
  set('rga-null-test', nt ? `${nt.passedNullTest ? '✓ PASS' : '⚠ FAIL'} (${nt.realValidationFitness} vs P95 ${nt.nullP95Fitness})` : 'Skipped');
  set('rga-turn-dd', `${oos.annualTurnover ?? '--'}x/yr · -${oos.maxDrawdownPct ?? '--'}% DD · Gap ${r.trainToTestSharpeGap ?? '--'}`);

  const champBox = document.getElementById('rga-champion-box');
  if (champBox) {
    const g = r.championGenome || {};
    const warnHtml = (r.warnings && r.warnings.length > 0)
      ? `<div style="margin-top:0.3rem; color:#fca5a5;">⚠ ${r.warnings.map(w => escapeHtmlAttr(w)).join(' · ')}</div>`
      : '';
    champBox.innerHTML = `
      <div><b style="color:${r.passedValidationGates ? '#34d399' : '#fbbf24'};">${escapeHtmlAttr(r.honestVerdict || '')}</b></div>
      <div style="margin-top:0.25rem; color:#cbd5e1;">
        <b>Compute:</b> ${escapeHtmlAttr(r.computeBackendUsed || 'CPU AVX2')} (${r.elapsedSeconds ?? '--'}s · ${Number(r.evaluationsPerSecond || 0).toLocaleString('en-IN')} evals/sec) ·
        <b>Span:</b> ${escapeHtmlAttr(r.dataSpan || '')} (${r.totalTradingDays || 0} days, avg ${r.avgEligibleStocksPerDay || 0} eligible/day, ${r.walkForwardWindows?.length || 0} WF windows, Holdout ${escapeHtmlAttr(r.holdoutPeriod || '')}) ·
        <b>Plateau Med Fit:</b> ${r.plateauMedianFitness ?? '--'} · <b>Seed Conv Dist:</b> ${r.seedConvergenceDistance ?? '--'}
      </div>
      <div style="margin-top:0.25rem; font-family:monospace; color:#38bdf8;">
        K=${g.k}, R=${g.r}D, Stop=${g.stopAtr}ATR, Buffer=${g.rankBuffer}x, BearExp=${Math.round((g.regimeExposure || 0) * 100)}% |
        w=[M20:${g.wMom20}, M60:${g.wMom60}, RS60:${g.wRs60}, Rev5:${g.wRev5}, Trend:${g.wTrend}, LowVol:${g.wLowVol}, VolSurge:${g.wVolSurge}]
      </div>
      ${warnHtml}
    `;
  }

  const baseBody = document.getElementById('rga-baselines-tbody');
  if (baseBody) {
    const rows = [
      { name: '🧬 12-Gene Rule GA (Chained OOS)', netCagrPct: oos.netCagrPct, netSharpe: oos.netSharpeRatio, maxDrawdownPct: oos.maxDrawdownPct, annualTurnover: oos.annualTurnover, hl: true },
      ...(r.baselines || [])
    ];
    baseBody.innerHTML = rows.map(b => `
      <tr style="${b.hl ? 'background:rgba(16,185,129,0.08); font-weight:700;' : ''}">
        <td>${escapeHtmlAttr(b.name)}</td>
        <td class="${Number(b.netCagrPct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${b.netCagrPct}%</td>
        <td>${b.netSharpe}</td>
        <td>-${b.maxDrawdownPct}%</td>
        <td>${b.annualTurnover}x</td>
      </tr>
    `).join('');
  }

  const regBody = document.getElementById('rga-regimes-tbody');
  if (regBody) {
    regBody.innerHTML = (r.regimeBreakdown || []).map(rg => `
      <tr>
        <td><b>${escapeHtmlAttr(rg.regime)}</b></td>
        <td>${rg.tradingDays}</td>
        <td class="${Number(rg.annualizedReturnPct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${rg.annualizedReturnPct}%</td>
        <td>${rg.netSharpe}</td>
        <td>-${rg.maxDrawdownPct}%</td>
      </tr>
    `).join('');
  }

  const picksBody = document.getElementById('rga-today-picks-tbody');
  if (picksBody) {
    picksBody.innerHTML = (r.todayPortfolioPicks || []).map(p => `
      <tr onclick="loadStock('${p.symbol}'); switchDashboardTab('analysis');">
        <td><b>#${p.rank}</b></td>
        <td><b>${escapeHtmlAttr(p.symbol)}</b><div class="tbl-name">${escapeHtmlAttr(p.companyName || '')}</div></td>
        <td>${escapeHtmlAttr(p.sector || '')}</td>
        <td>₹${Number(p.currentPrice || 0).toLocaleString('en-IN', { minimumFractionDigits: 2 })}</td>
        <td class="portfolio-positive"><b>${p.compositeRuleScore}</b></td>
        <td>${p.suggestedWeightPct}%</td>
        <td style="color:var(--bearish);">₹${Number(p.stopLossPrice || 0).toFixed(2)}</td>
        <td style="font-size:0.7rem;">${p.mom20RankPct}% / ${p.mom60RankPct}% / ${p.rs60RankPct}% / ${p.lowVolRankPct}%</td>
      </tr>
    `).join('');
  }
}


// ============================================================
// Smart Money 4-Model Early Detection & Survival GA Controller
// ============================================================
let smartMoneyGaPollTimer = null;

async function runSmartMoneyGa() {
  const btn = document.getElementById('btn-run-smart-money-ga');
  const statusEl = document.getElementById('sm-ga-status-bar');
  if (btn) { btn.disabled = true; btn.textContent = '⏳ Running Smart Money GA...'; }
  try {
    const res = await fetch('/api/evolution/smart-money-ga/run', { method: 'POST' });
    const data = await res.json();
    if (statusEl) statusEl.innerHTML = `<strong>Smart Money 4-Model GA:</strong> ${escapeHtmlAttr(data.statusMessage || 'Running...')}`;
    loadSmartMoneyGaStatus();
  } catch (err) {
    if (statusEl) statusEl.innerHTML = `<strong>Error:</strong> ${escapeHtmlAttr(err.message)}`;
    if (btn) { btn.disabled = false; btn.textContent = '🏦 Run Smart Money 4-Model GA'; }
  }
}

async function loadSmartMoneyGaStatus() {
  if (smartMoneyGaPollTimer) { clearTimeout(smartMoneyGaPollTimer); smartMoneyGaPollTimer = null; }
  const btn = document.getElementById('btn-run-smart-money-ga');
  const statusEl = document.getElementById('sm-ga-status-bar');
  try {
    const res = await fetch('/api/evolution/smart-money-ga/latest', { cache: 'no-store' });
    if (!res.ok) return;
    const data = await res.json();
    if (btn) {
      btn.disabled = Boolean(data.isRunning);
      btn.textContent = data.isRunning ? '⏳ Running Smart Money GA...' : '🏦 Run Smart Money 4-Model GA';
    }
    if (statusEl) {
      const msg = (data.statusMessage && data.statusMessage !== 'Idle')
        ? data.statusMessage
        : 'Ready to evolve 10-gene Smart Money Early Accumulation & Survival model across Nifty 500.';
      statusEl.innerHTML = `<strong>Smart Money 4-Model GA (${data.isRunning ? 'RUNNING' : 'READY'}):</strong> ${escapeHtmlAttr(msg)}`;
    }
    if (data.report) {
      renderSmartMoneyGaReport(data.report);
    }
    if (data.isRunning) {
      smartMoneyGaPollTimer = setTimeout(loadSmartMoneyGaStatus, 2000);
    }
  } catch (err) {
    console.debug('Smart Money GA poll error:', err);
  }
}

function renderSmartMoneyGaReport(r) {
  const wrap = document.getElementById('sm-ga-results-wrap');
  if (!wrap || !r) return;
  wrap.hidden = false;

  const set = (id, txt) => { const el = document.getElementById(id); if (el) el.textContent = txt; };
  const selModel = (r.selectedModelName || '').includes('GBDT') || (r.selectedModelName || '').includes('Deep')
    ? (r.gbdtChallenger || r.logisticBaseline || {})
    : (r.logisticBaseline || {});
  set('smga-ga1-prec', selModel.liftOverBaseRate ? `${selModel.liftOverBaseRate}x lift (P@Top5: ${selModel.precisionAtTop5PerDayPct}%)` : `${r.ga1EarlyDetectionPrecisionPct ?? '--'}%`);
  set('smga-ga2-cont', `${selModel.breakout60dHitRatePct ? `BO60: ${selModel.breakout60dHitRatePct}%` : `${r.ga2OosContinuationAccuracyPct ?? '--'}%`} (Brier ${selModel.brierScore ?? '--'})`);
  set('smga-ga3-mae', `${r.oosNetVsEwNifty50060dReturnPct != null ? `${Number(r.oosNetVsEwNifty50060dReturnPct) >= 0 ? '+' : ''}${r.oosNetVsEwNifty50060dReturnPct}% vs EW500` : `${r.ga3DurationMaeDays ?? '--'}d MAE`}`);
  set('smga-ga4-dist', `${Number(r.ga4DistributionAvoidanceDropPct ?? 0) >= 0 ? '-' : '+'}${Math.abs(Number(r.ga4DistributionAvoidanceDropPct ?? 0)).toFixed(2)}% avg`);
  const netRet60 = r.oosNetCostAdj60dReturnPct ?? 0;
  const netRet10 = r.oosNetCostAdj10dReturnPct ?? r.oosAvg10dReturnAfterSignalPct ?? 0;
  set('smga-oos-ret', netRet60 !== 0
    ? `${Number(netRet60) >= 0 ? '+' : ''}${netRet60}% 60D (${Number(netRet10) >= 0 ? '+' : ''}${netRet10}% 10D)`
    : `${Number(netRet10) >= 0 ? '+' : ''}${netRet10}% net`);
  set('smga-early-ext', `+${r.ga1AvgEarlyEntryExtensionPct ?? '--'}% from Day 0`);

  const gBox = document.getElementById('sm-ga-genome-box');
  if (gBox) {
    const inst = r.institutionalData || {};
    const logM = r.logisticBaseline || {};
    const gbdtM = r.gbdtChallenger || {};
    const nc = r.nullControls || {};
    const gvr = r.gaVsRandomSearch || {};
    const stages = Array.isArray(r.pipelineStagesCompleted) ? r.pipelineStagesCompleted : [];
    const labels = Array.isArray(r.multiLabelModels) ? r.multiLabelModels : [];
    const liqSegs = Array.isArray(r.liquidityBreakdown) ? r.liquidityBreakdown : [];
    const regSegs = Array.isArray(r.regimeBreakdown) ? r.regimeBreakdown : [];
    const dd = r.deepDiscovery || null;

    const stageHtml = stages.length > 0
      ? `<div style="margin-top:0.35rem; font-size:0.78rem; color:#94a3b8;">${stages.map(s => `<div>• ${escapeHtmlAttr(s)}</div>`).join('')}</div>`
      : '';

    const ddHtml = dd && Array.isArray(dd.discoveryRounds) && dd.discoveryRounds.length > 0
      ? `<div style="margin-top:0.5rem; padding:0.5rem; border-radius:6px; background:rgba(15,23,42,0.55); border:1px solid rgba(56,189,248,0.22); font-size:0.76rem;">
          <div style="color:${dd.confidenceGatePassed ? '#34d399' : '#fbbf24'}; font-weight:700;">🔬 Iterative Deep Pattern Discovery (${dd.totalDiscoveryRoundsRun} CV Rounds · ${dd.selectedFeatureCount}/${dd.totalFeaturesEngineered} Features): ${escapeHtmlAttr(dd.confidenceGateSummary || '')}</div>
          ${Array.isArray(dd.walkForwardWindows) && dd.walkForwardWindows.length > 0
            ? `<div style="margin-top:0.3rem; color:#e2e8f0;"><b>3-Window Unseen Walk-Forward:</b> ${dd.walkForwardWindows.map(w => `WF-${w.windowIndex} (${escapeHtmlAttr(w.dateRange)}): <b>${w.liftOverBaseRate}x lift</b>, P@Top5 ${w.precisionAtTop5PerDayPct}%, 60D ${Number(w.netCostAdj60dReturnPct ?? 0) >= 0 ? '+' : ''}${w.netCostAdj60dReturnPct ?? 0}% vs N50 (${Number(w.netVsEw60dReturnPct ?? 0) >= 0 ? '+' : ''}${w.netVsEw60dReturnPct ?? 0}% vs EW500)`).join(' · ')}</div>`
            : ''}
          ${Array.isArray(dd.discoveredPatterns) && dd.discoveredPatterns.length > 0
            ? `<div style="margin-top:0.3rem; color:#cbd5e1;"><b>Discovered Institutional Patterns (Unseen OOS):</b> ${dd.discoveredPatterns.slice(0, 6).map(p => `<span style="display:inline-block; margin:2px 6px 2px 0; padding:2px 6px; border-radius:4px; background:${p.validatedOutOfSample ? 'rgba(16,185,129,0.16)' : 'rgba(100,116,139,0.18)'}; border:1px solid ${p.validatedOutOfSample ? 'rgba(16,185,129,0.4)' : 'rgba(148,163,184,0.2)'};">${p.validatedOutOfSample ? '✔ ' : ''}${escapeHtmlAttr(p.patternName)}: <b>${p.unseenLiftOverBaseRate}x</b> (${p.unseenHitRatePct}%, 60D ${Number(p.unseenNetCostAdj60dReturnPct ?? 0) >= 0 ? '+' : ''}${p.unseenNetCostAdj60dReturnPct ?? 0}% N50 / ${Number(p.unseenNetVsEw60dReturnPct ?? 0) >= 0 ? '+' : ''}${p.unseenNetVsEw60dReturnPct ?? 0}% EW500, n=${p.unseenSampleCount})</span>`).join('')}</div>`
            : ''}
          ${Array.isArray(dd.topFeatures) && dd.topFeatures.length > 0
            ? `<div style="margin-top:0.25rem; color:#94a3b8;"><b>Top Discovered Drivers:</b> ${dd.topFeatures.slice(0, 6).map(f => `${escapeHtmlAttr(f.featureName)} (${f.direction}${f.importancePct}%)`).join(' · ')}</div>`
            : ''}
         </div>`
      : '';

    const labelRowsHtml = labels.length > 0
      ? `<div style="margin-top:0.45rem; font-size:0.78rem;"><b>Multi-Label Models (Cross-Label Agreement: ${r.crossLabelAgreementPct ?? 0}%):</b> ${labels.map(l => `<span style="display:inline-block; margin:2px 6px 2px 0; padding:2px 6px; border-radius:4px; background:rgba(15,23,42,0.7); border:1px solid rgba(148,163,184,0.2);">${escapeHtmlAttr(l.labelName)}: ${l.testSamples > 0 ? `<b>${l.liftOverBaseRate}x lift</b> (base ${l.baseRatePct}%, Brier ${l.calibratedBrierScore}, n=${l.testSamples})` : escapeHtmlAttr(l.notes)}</span>`).join('')}</div>`
      : '';

    const segHtml = (liqSegs.length > 0 || regSegs.length > 0)
      ? `<div style="margin-top:0.4rem; font-size:0.76rem; color:#cbd5e1;">
          ${liqSegs.length > 0 ? `<b>Liquidity Buckets:</b> ${liqSegs.map(s => `${escapeHtmlAttr(s.segmentName)} (${s.liftOverBaseRate}x lift, 60D ${Number(s.netCostAdj60dReturnPct ?? 0) >= 0 ? '+' : ''}${s.netCostAdj60dReturnPct ?? 0}% N50 / ${Number(s.netVsEw60dReturnPct ?? 0) >= 0 ? '+' : ''}${s.netVsEw60dReturnPct ?? 0}% EW500, n=${s.sampleCount})`).join(' · ')}<br/>` : ''}
          ${regSegs.length > 0 ? `<b>Regime Breakdown:</b> ${regSegs.map(s => `${escapeHtmlAttr(s.segmentName)} (${s.liftOverBaseRate}x lift, 60D ${Number(s.netCostAdj60dReturnPct ?? 0) >= 0 ? '+' : ''}${s.netCostAdj60dReturnPct ?? 0}% N50 / ${Number(s.netVsEw60dReturnPct ?? 0) >= 0 ? '+' : ''}${s.netVsEw60dReturnPct ?? 0}% EW500, n=${s.sampleCount})`).join(' · ')}` : ''}
         </div>`
      : '';

    gBox.innerHTML = `
      <div><b style="color:${nc.passedNullControls ? '#34d399' : '#fbbf24'};">${escapeHtmlAttr(r.honestVerdict || '')}</b></div>
      <div style="margin-top:0.3rem; color:#cbd5e1; font-size:0.82rem;">
        <b>Stocks:</b> ${r.stocksScanned || 0} (${r.elapsedSeconds ?? '--'}s) ·
        <b>Train:</b> ${escapeHtmlAttr(r.trainPeriod || '--')} ·
        <b>Calibration Fold:</b> ${escapeHtmlAttr(r.calibrationPeriod || '--')} (n=${r.calibrationFoldSamples || 0}) ·
        <b>Final Test Fold:</b> ${escapeHtmlAttr(r.outOfSamplePeriod || '--')} (${r.uniqueTestDatesClustered || 0} clustered dates, t=${r.dateClusteredTStat ?? 0}, p=${r.dateClusteredPValue ?? 1})
      </div>
      <div style="margin-top:0.3rem; color:#e2e8f0; font-size:0.8rem;">
        <b>NSE & PIT Archive:</b> ${inst.bhavcopyDaysArchived || 0} Bhavcopy delivery days (${inst.symbolsWithDelivery || 0} symbols, ${escapeHtmlAttr(inst.earliestDeliveryDate || '--')}→${escapeHtmlAttr(inst.latestDeliveryDate || '--')}) ·
        <b>${inst.shareholdingQuartersArchived || 0} PIT FII/DII quarters</b> (${inst.shareholdingSymbolsArchived || 0} symbols, ${escapeHtmlAttr(inst.earliestShareholdingDate || '--')}→${escapeHtmlAttr(inst.latestShareholdingDate || '--')}) ·
        ${inst.indexMembershipIntervalsArchived || 0} PIT Nifty 500 intervals · ${inst.totalBulkBlockDealsArchived || 0} Bulk/Block deals
      </div>
      <div style="margin-top:0.3rem; color:#38bdf8; font-size:0.8rem; font-family:monospace;">
        <b>Logistic Baseline:</b> Lift ${logM.liftOverBaseRate ?? '--'}x | Brier ${logM.brierScore ?? '--'} | P@Top5 ${logM.precisionAtTop5PerDayPct ?? '--'}% | 60D ${Number(logM.netCostAdjAvg60dReturnPct ?? 0) >= 0 ? '+' : ''}${logM.netCostAdjAvg60dReturnPct ?? 0}% N50 (${Number(logM.netVsEwNifty500Avg60dReturnPct ?? 0) >= 0 ? '+' : ''}${logM.netVsEwNifty500Avg60dReturnPct ?? 0}% EW500) | BO60 ${logM.breakout60dHitRatePct ?? '--'}%<br/>
        <b>Challenger Model:</b> Lift ${gbdtM.liftOverBaseRate ?? '--'}x | Brier ${gbdtM.brierScore ?? '--'} | P@Top5 ${gbdtM.precisionAtTop5PerDayPct ?? '--'}% | 60D ${Number(gbdtM.netCostAdjAvg60dReturnPct ?? 0) >= 0 ? '+' : ''}${gbdtM.netCostAdjAvg60dReturnPct ?? 0}% N50 (${Number(gbdtM.netVsEwNifty500Avg60dReturnPct ?? 0) >= 0 ? '+' : ''}${gbdtM.netVsEwNifty500Avg60dReturnPct ?? 0}% EW500) | BO60 ${gbdtM.breakout60dHitRatePct ?? '--'}% → <b>Selected: ${escapeHtmlAttr(r.selectedModelName || 'Logistic')}</b>
      </div>
      <div style="margin-top:0.3rem; font-size:0.8rem; color:${nc.passedNullControls ? '#34d399' : '#fca5a5'};">
        <b>Null Controls:</b> ${escapeHtmlAttr(nc.summary || 'Pending')}
      </div>
      <div style="margin-top:0.25rem; font-size:0.8rem; color:#94a3b8;">
        <b>Parameters:</b> ${escapeHtmlAttr(gvr.verdict || '--')}
      </div>
      ${ddHtml}
      ${labelRowsHtml}
      ${segHtml}
      ${stageHtml}
    `;
  }

  const calBody = document.getElementById('smga-calibration-tbody');
  if (calBody) {
    calBody.innerHTML = (r.probabilityCalibration || []).map(b => `
      <tr>
        <td><b>${escapeHtmlAttr(b.predictedBand || '')}</b></td>
        <td>${b.sampleCount}</td>
        <td>${b.avgPredictedProbPct}%</td>
        <td class="${Number(b.actualContinuationRatePct) >= 48 ? 'portfolio-positive' : ''}"><b>${b.actualContinuationRatePct}%</b></td>
        <td class="${Number(b.avgForward10dReturnPct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${Number(b.avgForward10dReturnPct) >= 0 ? '+' : ''}${b.avgForward10dReturnPct}%</td>
      </tr>
    `).join('');
  }

  const oppsBody = document.getElementById('smga-opps-tbody');
  if (oppsBody) {
    const opps = r.topAccumulationOpportunities || [];
    oppsBody.innerHTML = opps.length === 0
      ? '<tr><td colspan="8" class="portfolio-empty">No qualifying setups consistent with early accumulation today.</td></tr>'
      : opps.map(o => {
        const isBuyPt = o.wyckoffActionState === 'BUY_POINT';
        const rowStyle = isBuyPt
          ? 'background:rgba(16,185,129,0.10); box-shadow:inset 3px 0 0 #10b981;'
          : '';
        const wyBadgeCls = isBuyPt ? 'strong-buy' : 'hold';
        const wyLabel = o.wyckoffActionLabel || (isBuyPt ? '🟢 BUYING POINT' : '🟡 ACCUMULATING (WATCH)');
        return `
        <tr style="${rowStyle}" onclick="loadStock('${o.symbol}'); switchDashboardTab('analysis');">
          <td><b>#${o.rank}</b></td>
          <td>
            <b>${escapeHtmlAttr(o.symbol)}</b> <span style="font-size:0.72rem; color:#cbd5e1; font-family:monospace;">₹${Number(o.currentPrice || 0).toFixed(1)}</span>
            <div class="tbl-name">${escapeHtmlAttr(o.companyName || '')} · ${escapeHtmlAttr(o.liquidityBucket || '')}</div>
            ${o.evidenceSummary ? `<div style="font-size:0.7rem; color:#94a3b8;">${escapeHtmlAttr(o.evidenceSummary)}</div>` : ''}
          </td>
          <td>
            <span class="tbl-badge ${wyBadgeCls}" style="font-weight:800;">${escapeHtmlAttr(wyLabel)}</span>
            <div style="font-size:0.71rem; font-weight:700; color:${isBuyPt ? '#34d399' : '#fbbf24'}; margin-top:2px;">${escapeHtmlAttr(o.wyckoffPhase || '')}</div>
            ${o.wyckoffRuleReason ? `<div style="font-size:0.68rem; color:#cbd5e1; max-width:240px; line-height:1.3;">${escapeHtmlAttr(o.wyckoffRuleReason)}</div>` : ''}
          </td>
          <td>
            <span class="tbl-badge ${o.currentPhase === 'Initial Buying' || o.currentPhase === 'Breakout After Accumulation' ? 'strong-buy' : 'buy'}">${escapeHtmlAttr(o.headlineLabel || o.currentPhase)}</span>
            ${o.hasRecentBulkBlockBuy ? '<div style="font-size:0.68rem; color:#34d399; font-weight:700;">★ NSE Bulk/Block BUY</div>' : ''}
          </td>
          <td><b>${o.bayesianAccumulatingPct || o.accumulationScore}%</b><div style="font-size:0.68rem; color:#94a3b8;">Score ${o.accumulationScore}</div></td>
          <td>Day ${o.accumulationAgeDays} · <b style="color:#38bdf8;">~${Number(o.expectedRemainingDays).toFixed(1)}d</b></td>
          <td class="portfolio-positive">
            <b>${o.continuationProb5dPct}%</b> ${o.probCiLowPct ? `[${o.probCiLowPct}–${o.probCiHighPct}%]` : ''}
            <div style="font-size:0.68rem; color:#94a3b8;">n=${o.probSampleSize || 0} · Cal ${o.sustainedTrendProbPct}%</div>
          </td>
          <td>${Number(o.priceChangeSinceDay0Pct) >= 0 ? '+' : ''}${Number(o.priceChangeSinceDay0Pct).toFixed(1)}%${o.deliveryPct != null ? `<div style="font-size:0.68rem; color:#38bdf8;">Deliv ${Number(o.deliveryPct).toFixed(0)}%${o.deliveryQtySurgeRatio != null ? ` (${Number(o.deliveryQtySurgeRatio).toFixed(1)}x qty)` : ''}</div>` : ''}</td>
        </tr>
      `;
      }).join('');
  }

  const distBody = document.getElementById('smga-dist-tbody');
  if (distBody) {
    const dists = r.highDistributionWarnings || [];
    distBody.innerHTML = dists.length === 0
      ? '<tr><td colspan="7" class="portfolio-empty">No high institutional distribution warnings today.</td></tr>'
      : dists.map(d => {
        const isSellPt = d.wyckoffActionState === 'SELL_POINT';
        const rowStyle = isSellPt
          ? 'background:rgba(239,68,68,0.11); box-shadow:inset 3px 0 0 #ef4444;'
          : 'background:rgba(245,158,11,0.06);';
        const wyBadgeCls = isSellPt ? 'extreme-bad' : 'sell';
        const wyLabel = d.wyckoffActionLabel || (isSellPt ? '🔴 SELLING POINT' : '🟠 DISTRIB — TIGHTEN SL');
        return `
        <tr style="${rowStyle}" onclick="loadStock('${d.symbol}'); switchDashboardTab('analysis');">
          <td><b>#${d.rank}</b></td>
          <td><b>${escapeHtmlAttr(d.symbol)}</b> <span style="font-size:0.72rem; color:#cbd5e1; font-family:monospace;">₹${Number(d.currentPrice || 0).toFixed(1)}</span><div class="tbl-name">${escapeHtmlAttr(d.companyName || '')}</div></td>
          <td>
            <span class="tbl-badge ${wyBadgeCls}" style="font-weight:800;">${escapeHtmlAttr(wyLabel)}</span>
            <div style="font-size:0.71rem; font-weight:700; color:${isSellPt ? '#f87171' : '#fbbf24'}; margin-top:2px;">${escapeHtmlAttr(d.wyckoffPhase || '')}</div>
            ${d.wyckoffRuleReason ? `<div style="font-size:0.68rem; color:#cbd5e1; max-width:220px; line-height:1.3;">${escapeHtmlAttr(d.wyckoffRuleReason)}</div>` : ''}
          </td>
          <td><span class="tbl-badge sell">${escapeHtmlAttr(d.currentPhase)}</span></td>
          <td class="portfolio-negative"><b>${d.accumulationScore}/100</b></td>
          <td>${Number(d.relativeVolume).toFixed(2)}x</td>
          <td class="${Number(d.relativeStrength10dPct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${Number(d.relativeStrength10dPct) >= 0 ? '+' : ''}${Number(d.relativeStrength10dPct).toFixed(1)}%</td>
        </tr>
      `;
      }).join('');
  }
}
