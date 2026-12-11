// Daily Top Gainers & Losers Recorder, Pattern Discovery & Tomorrow Mover Predictor UI

let dailyMoversLatestSnap = null;

function escMov(v) {
  if (v === null || v === undefined) return '';
  return String(v).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

function fmtMovPct(v, d = 2) {
  const n = Number(v ?? 0);
  return `${n >= 0 ? '+' : ''}${n.toFixed(d)}%`;
}

async function loadDailyMoversDashboard(forceRefresh = false) {
  const st = document.getElementById('movers-status-msg');
  if (st && forceRefresh) {
    st.textContent = '⏳ Recording today\'s Top Gainers & Losers (with live price overlay) & scanning Nifty 500 for tomorrow\'s pattern matches...';
    st.style.color = '#38bdf8';
  }
  try {
    const res = await fetch(`/api/movers/dashboard?refresh=${forceRefresh ? 'true' : 'false'}`, { cache: 'no-store' });
    if (!res.ok) return;
    const snap = await res.json();
    dailyMoversLatestSnap = snap;
    renderDailyMoversDashboard(snap);
  } catch (err) {
    console.debug('Daily movers load error:', err);
  }
}

async function recordMoversTodayNow(live = true) {
  const btn = document.getElementById('movers-record-btn');
  const st = document.getElementById('movers-status-msg');
  if (btn) btn.disabled = true;
  if (st) {
    st.textContent = '⏳ Recording today\'s Top Gainers & Losers into JSON, analyzing T-1 patterns & flagging tomorrow\'s stocks...';
    st.style.color = '#38bdf8';
  }
  try {
    const res = await fetch(`/api/movers/record?live=${live ? 'true' : 'false'}`, { method: 'POST' });
    if (res.ok) {
      dailyMoversLatestSnap = await res.json();
      renderDailyMoversDashboard(dailyMoversLatestSnap);
    }
  } finally {
    if (btn) btn.disabled = false;
  }
}

function inspectMoverStock(symbol) {
  if (typeof switchDashboardTab === 'function') switchDashboardTab('analysis');
  if (typeof loadStock === 'function') loadStock(symbol);
}

function renderDailyMoversDashboard(snap) {
  if (!snap) return;
  const pat = snap.patternSummary || {};
  const today = snap.todayRecord || null;
  const recDays = Number(pat.recordedDaysCount || snap.totalRecordedDays || 0);
  const minPrelim = Number(pat.minDaysForPreliminary || 5);
  const minConf = Number(pat.minDaysForConfirmed || 15);

  // Update tab badge with recorded days count (e.g. "1d")
  const navBadge = document.getElementById('movers-count');
  if (navBadge) {
    navBadge.textContent = `${recDays}d`;
    navBadge.style.background = pat.confirmationState === 'CONFIRMED_PATTERN' ? '#10b981'
      : pat.confirmationState === 'PRELIMINARY_PATTERN' ? '#f59e0b' : '#0284c7';
  }

  const stEl = document.getElementById('movers-status-msg');
  if (stEl) {
    stEl.textContent = `${snap.statusMessage || 'Ready'} · JSON Archive: ${snap.jsonArchivePath || 'data/evolution/daily_movers_history.json'} · ${snap.isLiveOverlayActive ? '⚡ Live Intraday Overlay Active' : '📊 Latest Daily Bars'}`;
    stEl.style.color = '#94a3b8';
  }

  // 1. Pattern Confirmation Banner + Recording Progress Bar
  const banner = document.getElementById('movers-pattern-banner');
  if (banner) {
    const state = pat.confirmationState || 'RECORDING_INSUFFICIENT_DATA';
    const borderCol = state === 'CONFIRMED_PATTERN' ? 'rgba(16,185,129,0.65)'
      : state === 'PRELIMINARY_PATTERN' ? 'rgba(245,158,11,0.65)' : 'rgba(56,189,248,0.55)';
    const bgCol = state === 'CONFIRMED_PATTERN' ? 'rgba(16,185,129,0.10)'
      : state === 'PRELIMINARY_PATTERN' ? 'rgba(245,158,11,0.10)' : 'rgba(14,165,233,0.10)';
    const titleCol = state === 'CONFIRMED_PATTERN' ? '#34d399'
      : state === 'PRELIMINARY_PATTERN' ? '#fbbf24' : '#38bdf8';

    const pctProgress = Math.min(100, Math.round((recDays / Math.max(1, minConf)) * 100));
    const tr = pat.trackRecord || {};
    const trackPill = Number(tr.totalGradedPicks || 0) > 0
      ? `<span class="badge-mini" style="border-color:rgba(16,185,129,0.5); color:#34d399;">Graded ${tr.totalGradedDays}d: Gainers ${Number(tr.gainerHitRatePct).toFixed(0)}% hit (${fmtMovPct(tr.gainerAvgNextDayRetPct)}) · Losers ${Number(tr.loserHitRatePct).toFixed(0)}% hit (${fmtMovPct(tr.loserAvgNextDayRetPct)})</span>`
      : `<span class="badge-mini">Next-Day Auto-Grading: Activates automatically on Day 2</span>`;

    banner.style.borderColor = borderCol;
    banner.style.background = bgCol;
    banner.innerHTML = `
      <div style="display:flex; justify-content:space-between; align-items:flex-start; flex-wrap:wrap; gap:0.6rem;">
        <div style="max-width:780px;">
          <div style="font-weight:800; font-size:0.92rem; color:${titleCol};">${escMov(pat.confirmationHeadline || 'Recording Daily Movers')}</div>
          <div style="font-size:0.76rem; color:#cbd5e1; margin-top:0.25rem; line-height:1.45;">${escMov(pat.confirmationExplanation || '')}</div>
        </div>
        <div style="display:flex; flex-direction:column; align-items:flex-end; gap:0.3rem;">
          <span class="badge-mini" style="font-weight:700; color:${titleCol};">Recorded: ${recDays} / ${minPrelim} Prelim · ${recDays} / ${minConf} Confirmed</span>
          ${trackPill}
        </div>
      </div>
      <div style="margin-top:0.55rem; height:6px; border-radius:999px; background:rgba(148,163,184,0.2); overflow:hidden;">
        <div style="width:${pctProgress}%; height:100%; background:${titleCol}; transition:width 0.3s ease;"></div>
      </div>
    `;
  }

  // 2. Tomorrow Flagged Potential Gainers & Losers
  renderTomorrowFlagsTable('movers-tomorrow-gainers-tbody', snap.flaggedTomorrowGainers || [], true);
  renderTomorrowFlagsTable('movers-tomorrow-losers-tbody', snap.flaggedTomorrowLosers || [], false);

  // 3. Today's Recorded Top 15 Gainers & Top 15 Losers
  renderTodayMoversTable('movers-today-gainers-tbody', today?.topGainers || [], true);
  renderTodayMoversTable('movers-today-losers-tbody', today?.topLosers || [], false);

  // 4. Pattern Discovery Tables (Recorded Live Days vs Historical 120D Prior) + Sector Clusters
  renderPatternEdgesTable('movers-rec-gainer-edges', pat.recordedGainerPatterns || [], recDays, true);
  renderPatternEdgesTable('movers-rec-loser-edges', pat.recordedLoserPatterns || [], recDays, false);
  renderPatternEdgesTable('movers-hist-gainer-edges', pat.historicalGainerPatterns || [], Number(pat.historicalBaselineDays || 0), true);
  renderPatternEdgesTable('movers-hist-loser-edges', pat.historicalLoserPatterns || [], Number(pat.historicalBaselineDays || 0), false);

  const histHead = document.getElementById('movers-hist-heading');
  if (histHead) {
    histHead.textContent = `📚 Strictly Causal ${pat.historicalBaselineDays || 0}-Day Historical NSE Baseline (Reference Prior Until Live Recording Reaches ${minConf} Days)`;
  }

  renderSectorClusterPills('movers-hot-sectors', pat.hotGainerSectors || [], true);
  renderSectorClusterPills('movers-weak-sectors', pat.weakLoserSectors || [], false);

  // 5. Recorded JSON Archive Timeline
  const timeBody = document.getElementById('movers-timeline-tbody');
  if (timeBody) {
    const timeline = snap.recordedDaysTimeline || [];
    if (timeline.length === 0) {
      timeBody.innerHTML = '<tr><td colspan="7" class="portfolio-empty">No daily mover snapshots archived yet. Click <b>Record Today &amp; Scan Now</b>.</td></tr>';
    } else {
      timeBody.innerHTML = timeline.map(d => `
        <tr>
          <td style="font-family:monospace; font-weight:700;">${escMov(d.date)} ${d.isFinalEod ? '<span class="badge-mini" style="color:#34d399;">EOD</span>' : '<span class="badge-mini" style="color:#38bdf8;">LIVE</span>'}</td>
          <td style="font-size:0.72rem; color:#94a3b8;">${escMov(d.recordedAtIst)}</td>
          <td style="font-family:monospace;" class="${Number(d.marketMedianChangePct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${fmtMovPct(d.marketMedianChangePct)}</td>
          <td style="font-family:monospace; color:#34d399;">${escMov(d.topGainerSummary)}</td>
          <td style="font-family:monospace; color:#f87171;">${escMov(d.topLoserSummary)}</td>
          <td style="font-size:0.74rem;">🚀 ${d.flaggedGainersCount} / 🔻 ${d.flaggedLosersCount}</td>
          <td style="font-size:0.74rem;">${d.gradedTotal > 0 ? `<b>${d.gradedHits}/${d.gradedTotal}</b> (${Math.round(d.gradedHits / d.gradedTotal * 100)}%)` : '<span style="color:#64748b;">Pending next day</span>'}</td>
        </tr>
      `).join('');
    }
  }
}

function renderTomorrowFlagsTable(tbodyId, list, isGainer) {
  const tbody = document.getElementById(tbodyId);
  if (!tbody) return;
  if (!list || list.length === 0) {
    tbody.innerHTML = `<tr><td colspan="5" class="portfolio-empty">No stocks strongly match the ${isGainer ? 'Top Gainer' : 'Top Loser'} pre-move pattern right now.</td></tr>`;
    return;
  }
  tbody.innerHTML = list.map(f => {
    const badgeCls = isGainer ? 'strong-buy' : 'extreme-bad';
    const flagText = isGainer ? '🚀 TOMORROW GAINER?' : '🔻 TOMORROW LOSER?';
    const traits = (f.matchedTraits || []).map(t => `<div style="font-size:0.69rem; color:${isGainer ? '#6ee7b7' : '#fca5a5'};">• ${escMov(t)}</div>`).join('');
    return `
      <tr>
        <td>
          <span class="tbl-badge ${badgeCls}" style="font-size:0.66rem; font-weight:800;">#${f.rank} ${flagText}</span>
          <div style="font-weight:800; font-size:0.84rem; margin-top:2px;">${escMov(f.symbol.replace('.NS', ''))} <span class="badge-mini">${escMov(f.sector)}</span></div>
          <div style="font-size:0.69rem; color:#94a3b8;">${escMov(f.companyName)}</div>
        </td>
        <td style="font-family:monospace;">
          <b>₹${Number(f.currentPrice).toFixed(2)}</b>
          <div class="${Number(f.todayChangePct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}" style="font-size:0.72rem;">${fmtMovPct(f.todayChangePct)} today</div>
        </td>
        <td style="font-family:monospace;">
          <div style="font-weight:800; font-size:0.88rem; color:${isGainer ? '#34d399' : '#f87171'};">${Number(f.matchScorePct).toFixed(1)}%</div>
          <div style="font-size:0.67rem; color:#cbd5e1;">${escMov(f.confidenceTier)}</div>
          <div style="font-size:0.64rem; color:#94a3b8;">${escMov(f.patternBasis)}</div>
        </td>
        <td>${traits}</td>
        <td>
          <button type="button" class="btn-table-action" style="font-size:0.7rem; padding:0.24rem 0.5rem;" onclick="inspectMoverStock('${escMov(f.symbol)}')">Chart →</button>
        </td>
      </tr>
    `;
  }).join('');
}

function renderTodayMoversTable(tbodyId, list, isGainer) {
  const tbody = document.getElementById(tbodyId);
  if (!tbody) return;
  if (!list || list.length === 0) {
    tbody.innerHTML = `<tr><td colspan="5" class="portfolio-empty">No ${isGainer ? 'gainers' : 'losers'} recorded yet.</td></tr>`;
    return;
  }
  tbody.innerHTML = list.map(m => {
    const pre = m.preMoveFeatures || {};
    const traits = (m.keyPreMoveTraits || []).map(t => `<span class="badge-mini" style="margin:1px 2px 1px 0; display:inline-block;">${escMov(t)}</span>`).join('');
    return `
      <tr>
        <td style="font-family:monospace; font-weight:700; color:#94a3b8;">#${m.rank}</td>
        <td>
          <a href="javascript:void(0)" onclick="inspectMoverStock('${escMov(m.symbol)}')" style="font-weight:800; color:#f8fafc; text-decoration:none;">${escMov(m.symbol.replace('.NS', ''))}</a>
          <span class="badge-mini" style="margin-left:3px;">${escMov(m.sector)}</span>
          <div style="font-size:0.69rem; color:#94a3b8;">${escMov(m.companyName)}</div>
        </td>
        <td style="font-family:monospace;">
          <b>₹${Number(m.closePrice).toFixed(2)}</b>
          <div class="${isGainer ? 'portfolio-positive' : 'portfolio-negative'}" style="font-weight:800; font-size:0.78rem;">${fmtMovPct(m.changePct)}</div>
          <div style="font-size:0.65rem; color:#94a3b8;">${escMov(m.priceSource)} · ₹${Number(m.turnoverCr).toFixed(0)}Cr</div>
        </td>
        <td style="font-family:monospace; font-size:0.73rem;">
          <div>Vol: <b>${Number(m.volRatioToday).toFixed(2)}x</b></div>
          <div style="color:#94a3b8;">T-1 RSI ${Number(pre.rsi14).toFixed(0)} · CLV ${Number(pre.clv).toFixed(2)}</div>
        </td>
        <td>${traits}</td>
      </tr>
    `;
  }).join('');
}

function renderPatternEdgesTable(tbodyId, edges, daysCount, isGainer) {
  const tbody = document.getElementById(tbodyId);
  if (!tbody) return;
  if (!edges || edges.length === 0) {
    tbody.innerHTML = '<tr><td colspan="5" class="portfolio-empty">Awaiting recorded data...</td></tr>';
    return;
  }
  tbody.innerHTML = edges.slice(0, 6).map(e => {
    const sigBadge = e.statisticallySignificant
      ? `<span class="tbl-badge ${isGainer ? 'strong-buy' : 'extreme-bad'}" style="font-size:0.66rem;">✓ Confirmed (t=${Number(e.tStat).toFixed(1)})</span>`
      : `<span class="badge-mini" style="color:#fbbf24;">⏳ Recording (${daysCount}d · t=${Number(e.tStat).toFixed(1)})</span>`;
    return `
      <tr>
        <td style="font-size:0.74rem; font-weight:600;">${escMov(e.featureLabel)}</td>
        <td style="font-family:monospace; font-weight:700; color:${isGainer ? '#34d399' : '#f87171'};">${Number(e.moverMean).toFixed(2)}</td>
        <td style="font-family:monospace; color:#94a3b8;">${Number(e.baselineMean).toFixed(2)}</td>
        <td style="font-family:monospace; font-size:0.73rem;">d=${Number(e.effectSizeD) >= 0 ? '+' : ''}${Number(e.effectSizeD).toFixed(2)}</td>
        <td>${sigBadge}</td>
      </tr>
    `;
  }).join('');
}

function renderSectorClusterPills(containerId, sectors, isGainer) {
  const el = document.getElementById(containerId);
  if (!el) return;
  if (!sectors || sectors.length === 0) {
    el.innerHTML = '<span style="font-size:0.72rem; color:#64748b;">No sector clustering recorded yet.</span>';
    return;
  }
  const color = isGainer ? '#34d399' : '#f87171';
  const border = isGainer ? 'rgba(52,211,153,0.45)' : 'rgba(248,113,113,0.45)';
  el.innerHTML = sectors.map(s => `
    <span class="badge-mini" style="border-color:${border}; color:${color}; padding:0.2rem 0.5rem; font-size:0.72rem;">
      <b>${escMov(s.sector)}</b>: ${s.moverCount} (${Number(s.sharePct).toFixed(0)}% · avg ${fmtMovPct(s.avgChangePct, 1)})
    </span>
  `).join(' ');
}

document.addEventListener('DOMContentLoaded', () => {
  loadDailyMoversDashboard(false);
});
