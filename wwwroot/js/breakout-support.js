// Breakout Momentum (Anti-Fizzle) & Support Zone Coils (Empirically Validated) Screener UI

let bsPollTimer = null;
let bsLatestReport = null;

function escBs(v) {
  if (v === null || v === undefined) return '';
  return String(v)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function fmtSignedPct(v, decimals = 2) {
  const num = Number(v ?? 0);
  const sign = num >= 0 ? '+' : '';
  return `${sign}${num.toFixed(decimals)}%`;
}

function pctClass(v) {
  return Number(v ?? 0) >= 0 ? 'portfolio-positive' : 'portfolio-negative';
}

async function ensureBreakoutSupportLoaded(autoTriggerIfEmpty = true) {
  try {
    const res = await fetch('/api/screeners/breakout-support/latest');
    if (!res.ok) return;
    const data = await res.json();
    updateBsStatusBanner(data.isRunning, data.statusMessage);

    if (data.report) {
      bsLatestReport = data.report;
      renderBothScreenerTabs(data.report);
    } else if (autoTriggerIfEmpty && !data.isRunning) {
      await runBreakoutSupportScan();
      return;
    }

    if (data.isRunning) {
      scheduleBsPoll();
    } else if (bsPollTimer) {
      clearTimeout(bsPollTimer);
      bsPollTimer = null;
    }
  } catch (err) {
    console.debug('Breakout/Support screener poll error:', err);
  }
}

async function runBreakoutSupportScan() {
  try {
    updateBsStatusBanner(true, 'Scanning Nifty 500 fresh breakouts, long support coils & running 6-year OOS validation...');
    const res = await fetch('/api/screeners/breakout-support/run', { method: 'POST' });
    if (!res.ok) return;
    const data = await res.json();
    updateBsStatusBanner(data.isRunning, data.statusMessage);
    scheduleBsPoll();
  } catch (err) {
    updateBsStatusBanner(false, 'Could not start screener scan.');
  }
}

function scheduleBsPoll() {
  if (bsPollTimer) clearTimeout(bsPollTimer);
  bsPollTimer = setTimeout(() => ensureBreakoutSupportLoaded(false), 1800);
}

function updateBsStatusBanner(isRunning, msg) {
  const ids = ['bo-status-msg', 'sup-status-msg'];
  ids.forEach(id => {
    const el = document.getElementById(id);
    if (!el) return;
    el.textContent = isRunning ? `⏳ ${msg || 'Scanning...'}` : (msg || 'Ready');
    el.style.color = isRunning ? '#38bdf8' : '#94a3b8';
  });
  const btns = ['bo-run-btn', 'sup-run-btn'];
  btns.forEach(id => {
    const b = document.getElementById(id);
    if (b) b.disabled = !!isRunning;
  });
}

function renderValidationCards(containerId, disc, oos, verdict, failLabel, holdLabel) {
  const el = document.getElementById(containerId);
  if (!el) return;
  const d = disc || {};
  const o = oos || {};
  const oosGood = Number(o.avg60dVsEwNifty500Pct ?? 0) > 0 || Number(o.holdOrFollowThroughPct ?? 0) >= 88;

  el.innerHTML = `
    <div style="margin-bottom:0.55rem; font-size:0.84rem; font-weight:700; color:${oosGood ? '#34d399' : '#fbbf24'};">
      ${escBs(verdict || 'Validation pending...')}
    </div>
    <div style="display:grid; grid-template-columns:repeat(auto-fit, minmax(280px, 1fr)); gap:0.65rem; font-size:0.78rem;">
      <div style="padding:0.6rem 0.75rem; border-radius:8px; background:rgba(15,23,42,0.65); border:1px solid rgba(148,163,184,0.2);">
        <div style="color:#94a3b8; font-weight:700; margin-bottom:0.3rem;">📊 ${escBs(d.periodLabel || 'Discovery (2020–2025)')} · n=${d.sampleCount ?? 0} (${d.uniqueDates ?? 0}d)</div>
        <div style="display:flex; flex-wrap:wrap; gap:0.75rem; font-family:monospace;">
          <span>20D N50: <b class="${pctClass(d.avg20dVsNifty50Pct)}">${fmtSignedPct(d.avg20dVsNifty50Pct)}</b></span>
          <span>20D EW500: <b class="${pctClass(d.avg20dVsEwNifty500Pct)}">${fmtSignedPct(d.avg20dVsEwNifty500Pct)}</b></span>
          <span>60D N50: <b class="${pctClass(d.avg60dVsNifty50Pct)}">${fmtSignedPct(d.avg60dVsNifty50Pct)}</b></span>
          <span>60D EW500: <b class="${pctClass(d.avg60dVsEwNifty500Pct)}">${fmtSignedPct(d.avg60dVsEwNifty500Pct)}</b></span>
        </div>
        <div style="margin-top:0.25rem; color:#cbd5e1;">
          ${escBs(failLabel)}: <b>${d.failureRatePct ?? '--'}%</b> (raw baseline ${d.baselineFailureRatePct ?? '--'}%) ·
          ${escBs(holdLabel)}: <b>${d.holdOrFollowThroughPct ?? '--'}%</b> ·
          40D Rally (+10%/-6%): <b>${d.rally40dHitRatePct ?? '--'}%</b>
        </div>
      </div>
      <div style="padding:0.6rem 0.75rem; border-radius:8px; background:rgba(15,23,42,0.85); border:1px solid ${oosGood ? 'rgba(16,185,129,0.45)' : 'rgba(251,191,36,0.35)'};">
        <div style="color:${oosGood ? '#34d399' : '#fbbf24'}; font-weight:700; margin-bottom:0.3rem;">🧪 ${escBs(o.periodLabel || 'Unseen OOS (2025–2026)')} · n=${o.sampleCount ?? 0} (${o.uniqueDates ?? 0}d, HAC t=${o.neweyWestHacTStat60d ?? o.dateClusteredTStat60d ?? 0}, Net of ${o.frictionCostBps ?? 38} bps)</div>
        <div style="display:flex; flex-wrap:wrap; gap:0.75rem; font-family:monospace;">
          <span>20D N50: <b class="${pctClass(o.avg20dVsNifty50Pct)}">${fmtSignedPct(o.avg20dVsNifty50Pct)}</b></span>
          <span>20D EW500: <b class="${pctClass(o.avg20dVsEwNifty500Pct)}">${fmtSignedPct(o.avg20dVsEwNifty500Pct)}</b></span>
          <span>60D N50: <b class="${pctClass(o.avg60dVsNifty50Pct)}">${fmtSignedPct(o.avg60dVsNifty50Pct)}</b></span>
          <span>60D EW500: <b class="${pctClass(o.avg60dVsEwNifty500Pct)}">${fmtSignedPct(o.avg60dVsEwNifty500Pct)}</b></span>
        </div>
        <div style="margin-top:0.25rem; color:#e2e8f0;">
          ${escBs(failLabel)}: <b style="color:#34d399;">${o.failureRatePct ?? '--'}%</b> (raw baseline ${o.baselineFailureRatePct ?? '--'}%) ·
          ${escBs(holdLabel)}: <b style="color:#34d399;">${o.holdOrFollowThroughPct ?? '--'}%</b> ·
          40D Rally (+10%/-6%): <b>${o.rally40dHitRatePct ?? '--'}%</b>
        </div>
      </div>
    </div>
  `;
}

let supFilterAutoApplied = false;

function renderBothScreenerTabs(report) {
  if (!report) return;
  const boCountEl = document.getElementById('breakouts-count');
  const supCountEl = document.getElementById('support-count');
  if (boCountEl) boCountEl.textContent = (report.breakoutMomentumPicks || []).length;
  if (supCountEl) supCountEl.textContent = (report.supportCoilPicks || []).length;

  // P0 Fix: Use canonical Global Macro Radar breadth & w_reg so Support/Breakout never contradict Macro Radar!
  const canonicalBreadth = window.currentRegimeBreadthPct != null ? Number(window.currentRegimeBreadthPct) : Number(report.nifty500Breadth50DmaPct ?? 60);
  const canonicalWReg = window.currentRegimeWReg != null ? Number(window.currentRegimeWReg) : Number(report.regimeExposureMultiplier ?? 1.0);
  const canonicalHorizon = canonicalBreadth < 55 ? 'Positional (3–8W)' : (report.recommendedHorizonMode || 'Swing / Positional');

  const supModeEl = document.getElementById('sup-mode-filter');
  if (supModeEl && !supFilterAutoApplied && canonicalBreadth < 55) {
    const hasDdrs = (report.supportCoilPicks || []).some(x => x.hasDownDayInstAccum);
    if (hasDdrs) {
      supModeEl.value = 'DDRS';
      supFilterAutoApplied = true;
    }
  }

  // Update status banners with unified Canonical Breadth, w_reg & Feed Source
  const metaSuffix = ` · Global Breadth: ${canonicalBreadth.toFixed(0)}% (50D-MA: ${report.nifty500Breadth50DmaPct ?? '--'}%) · Sizing w_reg=${canonicalWReg.toFixed(2)} · Horizon: ${canonicalHorizon} · Feed: ${report.feedSourceBanner || 'Warehouse EOD'}`;
  ['bo-status-msg', 'sup-status-msg'].forEach(id => {
    const el = document.getElementById(id);
    if (el && !el.textContent.startsWith('⏳')) {
      el.textContent = `Updated (${report.stocksScanned || 0} stocks)${metaSuffix}`;
    }
  });

  renderValidationCards(
    'bo-validation-box',
    report.breakoutDiscoveryStats,
    report.breakoutOosStats,
    report.breakoutValidationVerdict,
    '5D Fizzle Rate',
    '5D Hold Rate'
  );
  renderValidationCards(
    'sup-validation-box',
    report.supportDiscoveryStats,
    report.supportOosStats,
    report.supportValidationVerdict,
    '15D Support Break',
    '15D Support Hold'
  );

  renderBreakoutTable();
  renderSupportTable();
}

function renderBreakoutTable() {
  const tbody = document.getElementById('bo-screener-tbody');
  if (!tbody || !bsLatestReport) return;

  const liqFilter = document.getElementById('bo-liq-filter')?.value || 'ALL';
  const modeFilter = document.getElementById('bo-mode-filter')?.value || 'ALL';
  const query = (document.getElementById('bo-search-input')?.value || '').trim().toUpperCase();

  const items = (bsLatestReport.breakoutMomentumPicks || []).filter(item => {
    if (liqFilter === 'LARGE' && item.liquidityBucket !== 'Large/Liquid') return false;
    if (modeFilter === 'CONFIRMED' && item.breakoutBucket !== 'Confirmed Breakout') return false;
    if (modeFilter === 'PRE_BASE' && item.breakoutBucket !== 'Pre-Breakout Base') return false;
    if (modeFilter === 'EVO_SM' && !item.isEvoEarlySmartMoney) return false;
    if (query && !item.symbol.toUpperCase().includes(query) && !(item.sector || '').toUpperCase().includes(query) && !(item.companyName || '').toUpperCase().includes(query)) return false;
    return true;
  });

  if (items.length === 0) {
    tbody.innerHTML = '<tr><td colspan="7" class="portfolio-empty">No Confirmed Breakouts or Pre-Breakout Bases match the current filter today.</td></tr>';
    return;
  }

  tbody.innerHTML = items.map((o, idx) => {
    const riskBadgeClass = o.fizzleRiskLabel === 'Low' ? 'strong-buy' : (o.fizzleRiskLabel === 'Moderate' ? 'buy' : 'hold');
    const overCapInfo = window.overCapPortfolioSectors?.get(String(o.sector || '').toLowerCase());
    const sectorCapPill = overCapInfo
      ? `<span class="badge-mini" style="border-color:#ef4444; color:#f87171; margin-right:4px;">🚫 SECTOR CAP (${escBs(overCapInfo.sector)} ${overCapInfo.pct}%)</span>`
      : '';
    const bucketPill = o.breakoutBucket === 'Confirmed Breakout'
      ? `<span class="badge-mini" style="border-color:#10b981; color:#34d399; margin-right:4px;">🚀 CONFIRMED BREAKOUT</span>`
      : o.breakoutBucket === 'Intraday Fade (Below Pivot)'
        ? `<span class="badge-mini" style="border-color:#f59e0b; color:#fbbf24; margin-right:4px;">⚠️ INTRADAY FADE (Below Pivot)</span>`
        : `<span class="badge-mini" style="border-color:#38bdf8; color:#38bdf8; margin-right:4px;">🧱 WATCHLIST (Pre-Breakout)</span>`;
    const evoBadgeHtml = o.isEvoEarlySmartMoney
      ? `<div style="margin-top:3px;">${sectorCapPill}${bucketPill}<span style="display:inline-block; padding:2px 6px; border-radius:4px; background:rgba(16,185,129,0.22); border:1px solid rgba(52,211,153,0.6); color:#6ee7b7; font-size:0.69rem; font-weight:700;">${escBs(o.earlySmTag || '🔥 Evo + Early SM')} · MomRk ${Number(o.crossSectionalMomRankPct ?? 0).toFixed(0)}%</span></div>`
      : `<div style="margin-top:3px;">${sectorCapPill}${bucketPill}<span style="font-size:0.68rem; color:#94a3b8;">60D MomRk: ${Number(o.crossSectionalMomRankPct ?? 0).toFixed(0)}%</span></div>`;
    const checksHtml = (o.passedChecks || []).slice(0, 5).map(c =>
      `<span style="display:inline-block; margin:1px 4px 1px 0; padding:1px 5px; border-radius:4px; background:rgba(16,185,129,0.14); border:1px solid rgba(16,185,129,0.35); color:#6ee7b7; font-size:0.68rem;">✔ ${escBs(c)}</span>`
    ).join('');
    const cautionsHtml = (o.cautionFlags || []).slice(0, 2).map(c =>
      `<span style="display:inline-block; margin:1px 4px 1px 0; padding:1px 5px; border-radius:4px; background:rgba(245,158,11,0.14); border:1px solid rgba(245,158,11,0.35); color:#fcd34d; font-size:0.68rem;">⚠ ${escBs(c)}</span>`
    ).join('');

    return `
      <tr data-live-sym="${escBs(o.symbol)}" onclick="loadStock('${escBs(o.symbol)}'); switchDashboardTab('analysis');" style="cursor:pointer;${o.breakoutBucket === 'Confirmed Breakout' ? ' background:rgba(16,185,129,0.06);' : ''}">
        <td><b>#${idx + 1}</b></td>
        <td>
          <b>${escBs(o.symbol)}</b>
          <div class="tbl-name">${escBs(o.companyName || '')}</div>
          <div style="font-size:0.7rem; color:#94a3b8;">${escBs(o.sector)} · ${escBs(o.liquidityBucket)}${o.cachedFinancialRating ? ` · Fin: <b>${escBs(o.cachedFinancialRating)}</b>` : ''}</div>
          ${evoBadgeHtml}
        </td>
        <td>
          <span class="tbl-badge ${riskBadgeClass}">Carry ${o.momentumCarryScore}/100 · E[R] ${Number(o.expectedValueR ?? 0) >= 0 ? '+' : ''}${Number(o.expectedValueR ?? 0).toFixed(2)}R</span>
          <div style="font-size:0.72rem; color:#e2e8f0; margin-top:2px;"><b>${escBs(o.breakoutType)}</b> (Day +${o.daysSinceBreakout})</div>
          <div style="font-size:0.7rem; color:#94a3b8;">Prior Pivot ₹${Number(o.breakoutLevel).toFixed(1)} (${fmtSignedPct(o.extensionAboveBreakoutPct, 1)}) · Base ${o.priorBaseRangePct}%</div>
        </td>
        <td>
          <b data-live-px>₹${Number(o.currentPrice).toFixed(2)}</b> <span data-live-src style="font-size:0.64rem; color:#38bdf8;">[${escBs(o.priceFeedSource || 'EOD')}]</span>
          <div data-live-chg class="${pctClass(o.dailyChangePct)}" style="font-size:0.72rem;">${fmtSignedPct(o.dailyChangePct, 2)} today</div>
          <div style="font-size:0.7rem; color:#94a3b8;">52W High: ₹${Number(o.high52wPrice || o.currentPrice).toFixed(1)} (${o.distFrom52wHighPct}% off)</div>
        </td>
        <td style="font-size:0.74rem; font-family:monospace;">
          <div>Vol <b>${Number(o.relativeVolume).toFixed(2)}x</b> · CLV <b>${Number(o.closeLocationValue).toFixed(2)}</b> · RSI <b>${o.rsi14}</b></div>
          <div>IR60 <b class="${pctClass(o.informationRatio60d)}">${Number(o.informationRatio60d ?? 0).toFixed(2)}</b> (α ${fmtSignedPct(o.residualAlpha60dPct ?? 0, 1)})</div>
          <div>IDAS15 <b>${Number(o.idas15d ?? 0).toFixed(2)}</b> · DnRS <b class="${pctClass(o.downDayRsPct)}">${fmtSignedPct(o.downDayRsPct, 1)}</b></div>
        </td>
        <td style="font-size:0.74rem;">
          ${o.deliveryPct != null ? `<div>Deliv <b>${o.deliveryPct}%</b> · 15D <b>${o.cumDeliverySurge15d}x</b></div>` : '<div style="color:#94a3b8;">Deliv N/A</div>'}
          <div style="color:#94a3b8; font-size:0.7rem;">Churn ${Number(o.churnRatio).toFixed(1)}${o.latestInstQoQDeltaPct != null ? ` · PriorQ Inst ${fmtSignedPct(o.latestInstQoQDeltaPct, 1)}` : ''}</div>
          <div style="margin-top:3px;">${checksHtml}${cautionsHtml}</div>
        </td>
        <td style="font-size:0.74rem; font-family:monospace;">
          <div>SL: <b style="color:#f87171;">₹${Number(o.stopLossPrice).toFixed(1)}</b> (-${o.riskPct}%)</div>
          <div>T1: <b style="color:#34d399;">₹${Number(o.target1Price).toFixed(1)}</b> (${o.riskRewardRatio}R)</div>
          <div>T2: <b style="color:#38bdf8;">₹${Number(o.target2Price).toFixed(1)}</b></div>
        </td>
      </tr>
    `;
  }).join('');
}

function renderSupportTable() {
  const tbody = document.getElementById('sup-screener-tbody');
  if (!tbody || !bsLatestReport) return;

  const liqFilter = document.getElementById('sup-liq-filter')?.value || 'ALL';
  const modeFilter = document.getElementById('sup-mode-filter')?.value || 'ALL';
  const query = (document.getElementById('sup-search-input')?.value || '').trim().toUpperCase();

  const items = (bsLatestReport.supportCoilPicks || []).filter(item => {
    if (liqFilter === 'LARGE' && item.liquidityBucket !== 'Large/Liquid') return false;
    if (modeFilter === 'DDRS' && !item.hasDownDayInstAccum) return false;
    if (modeFilter === 'TURNING_UP' && item.coilStage !== 'Turning Up') return false;
    if (query && !item.symbol.toUpperCase().includes(query) && !(item.sector || '').toUpperCase().includes(query) && !(item.companyName || '').toUpperCase().includes(query)) return false;
    return true;
  });

  if (items.length === 0) {
    tbody.innerHTML = '<tr><td colspan="7" class="portfolio-empty">No validated Above-200DMA support coils (Deliv &gt;= 45%, R:R &gt;= 1.8) match the current filter today.</td></tr>';
    return;
  }

  tbody.innerHTML = items.map((o, idx) => {
    const turnClass = o.coilStage === 'Turning Up' ? 'strong-buy' : 'hold';
    const overCapInfo = window.overCapPortfolioSectors?.get(String(o.sector || '').toLowerCase());
    const sectorCapPill = overCapInfo
      ? `<span class="badge-mini" style="border-color:#ef4444; color:#f87171; margin-right:4px;">🚫 SECTOR CAP (${escBs(overCapInfo.sector)} ${overCapInfo.pct}%)</span>`
      : '';
    const stagePill = o.coilStage === 'Turning Up'
      ? `<span class="badge-mini" style="border-color:#10b981; color:#34d399; margin-right:4px;">📈 TURNING UP</span>`
      : o.coilStage === 'Intraday Pullback'
        ? `<span class="badge-mini" style="border-color:#f59e0b; color:#fbbf24; margin-right:4px;">⚠️ INTRADAY PULLBACK</span>`
        : `<span class="badge-mini" style="border-color:#f59e0b; color:#fbbf24; margin-right:4px;">⏳ ${escBs(o.coilStage || 'WATCHLIST ONLY (Wait CLV >= 0.60)')}</span>`;
    const ddrsBadgeHtml = o.hasDownDayInstAccum
      ? `<div style="margin-top:3px;">${sectorCapPill}${stagePill}<span style="display:inline-block; padding:2px 6px; border-radius:4px; background:rgba(16,185,129,0.22); border:1px solid rgba(52,211,153,0.6); color:#6ee7b7; font-size:0.69rem; font-weight:700;">${escBs(o.earlySmTag || '🔥 Down-Day Inst Floor (Validated)')}</span></div>`
      : `<div style="margin-top:3px;">${sectorCapPill}${stagePill}</div>`;
    const checksHtml = (o.passedChecks || []).slice(0, 5).map(c =>
      `<span style="display:inline-block; margin:1px 4px 1px 0; padding:1px 5px; border-radius:4px; background:rgba(16,185,129,0.14); border:1px solid rgba(16,185,129,0.35); color:#6ee7b7; font-size:0.68rem;">✔ ${escBs(c)}</span>`
    ).join('');
    const cautionsHtml = (o.cautionFlags || []).slice(0, 2).map(c =>
      `<span style="display:inline-block; margin:1px 4px 1px 0; padding:1px 5px; border-radius:4px; background:rgba(245,158,11,0.14); border:1px solid rgba(245,158,11,0.35); color:#fcd34d; font-size:0.68rem;">⚠ ${escBs(c)}</span>`
    ).join('');

    return `
      <tr data-live-sym="${escBs(o.symbol)}" onclick="loadStock('${escBs(o.symbol)}'); switchDashboardTab('analysis');" style="cursor:pointer;${o.hasDownDayInstAccum ? ' background:rgba(16,185,129,0.06);' : ''}">
        <td><b>#${idx + 1}</b></td>
        <td>
          <b>${escBs(o.symbol)}</b>
          <div class="tbl-name">${escBs(o.companyName || '')}</div>
          <div style="font-size:0.7rem; color:#94a3b8;">${escBs(o.sector)} · ${escBs(o.liquidityBucket)}${o.cachedFinancialRating ? ` · Fin: <b>${escBs(o.cachedFinancialRating)}</b>` : ''}</div>
          ${ddrsBadgeHtml}
        </td>
        <td>
          <span class="tbl-badge ${turnClass}">Ready ${o.supportReadinessScore}/100 · E[R] ${Number(o.expectedValueR ?? 0) >= 0 ? '+' : ''}${Number(o.expectedValueR ?? 0).toFixed(2)}R</span>
          <div style="font-size:0.72rem; color:#e2e8f0; margin-top:2px;">Floor <b>₹${Number(o.supportFloorPrice).toFixed(1)}</b> (${o.supportTouchCount}× in ${o.baseDurationDays}D)</div>
          <div style="font-size:0.7rem; color:#94a3b8;">+${o.distAboveSupportPct}% above floor · +${o.upsideToResistancePct}% to ceiling</div>
        </td>
        <td>
          <b data-live-px>₹${Number(o.currentPrice).toFixed(2)}</b> <span data-live-src style="font-size:0.64rem; color:#38bdf8;">[${escBs(o.priceFeedSource || 'EOD')}]</span>
          <div data-live-chg class="${pctClass(o.dailyChangePct)}" style="font-size:0.72rem;">${fmtSignedPct(o.dailyChangePct, 2)} today</div>
          <div style="font-size:0.7rem; color:#34d399;">Above/Near 200-DMA ✔</div>
        </td>
        <td style="font-size:0.74rem; font-family:monospace;">
          <div>RSI <b>${o.rsi14}</b> (${fmtSignedPct(o.rsi5dChange, 1).replace('%', '')} in 5d) · CLV <b>${Number(o.closeLocationValue).toFixed(2)}</b></div>
          <div>IDAS15 <b>${Number(o.idas15d ?? 0).toFixed(2)}</b> · IR60 <b class="${pctClass(o.informationRatio60d)}">${Number(o.informationRatio60d ?? 0).toFixed(2)}</b></div>
          <div>DnRS <b class="${pctClass(o.downDayRsPct)}">${fmtSignedPct(o.downDayRsPct, 1)}</b> · ${o.higherLowFormed ? '<span style="color:#34d399;">Higher Low</span>' : 'At Floor'}</div>
        </td>
        <td style="font-size:0.74rem;">
          ${o.deliveryPct != null ? `<div>Deliv <b>${o.deliveryPct}%</b> · 15D <b>${o.cumDeliverySurge15d}x</b></div>` : '<div style="color:#94a3b8;">Deliv N/A</div>'}
          <div style="color:#94a3b8; font-size:0.7rem;">Churn ${Number(o.churnRatio).toFixed(1)}${o.latestInstQoQDeltaPct != null ? ` · PriorQ Inst ${fmtSignedPct(o.latestInstQoQDeltaPct, 1)}` : ''}</div>
          <div style="margin-top:3px;">${checksHtml}${cautionsHtml}</div>
        </td>
        <td style="font-size:0.74rem; font-family:monospace;">
          <div>SL: <b style="color:#f87171;">₹${Number(o.stopLossPrice).toFixed(1)}</b> (-${o.riskPct}%)</div>
          <div>T1: <b style="color:#34d399;">₹${Number(o.target1Price).toFixed(1)}</b> (${o.riskRewardRatio}R)</div>
          <div>Ceil: <b style="color:#38bdf8;">₹${Number(o.target2Price).toFixed(1)}</b></div>
        </td>
      </tr>
    `;
  }).join('');
}

// Preload badge counts subtly on startup if persisted report exists
document.addEventListener('DOMContentLoaded', () => {
  ensureBreakoutSupportLoaded(false);
});
