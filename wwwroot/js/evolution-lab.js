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

  const state = data.lifecycleState || 'RESEARCHING';
  if (pill) pill.textContent = data.isRunning ? `${data.currentGeneration}/${data.totalGenerations}` : state.split(' ')[0];
  if (badge) {
    badge.textContent = state;
    badge.className = `tbl-badge ${state.includes('APPROVED') ? 'strong-buy' : state.includes('REJECTED') ? 'sell' : state.includes('TRAINING') ? 'buy' : 'hold'}`;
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
