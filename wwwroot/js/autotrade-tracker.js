// AutoTrade User Profile (Top-5 Evo+EarlySM Momentum vs Top-5 Support+DownDayInst Coil) Tracking Report UI

function escAt(v) {
  if (v === null || v === undefined) return '';
  return String(v)
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;');
}

function fmtAtPct(v, d = 2) {
  const n = Number(v ?? 0);
  return `${n >= 0 ? '+' : ''}${n.toFixed(d)}%`;
}

function fmtAtInr(v, d = 0) {
  const n = Number(v ?? 0);
  const absStr = Math.abs(n).toLocaleString('en-IN', { minimumFractionDigits: d, maximumFractionDigits: d });
  return n < 0 ? `-₹${absStr}` : `₹${absStr}`;
}

function atCls(v) {
  return Number(v ?? 0) >= 0 ? 'portfolio-positive' : 'portfolio-negative';
}

let arenaLivePollTimer = null;

function ensureArenaLivePollingStarted() {
  if (arenaLivePollTimer) return;
  arenaLivePollTimer = setInterval(() => {
    const panel = document.getElementById('autotrade-panel');
    if (panel && !panel.hidden) loadStrategyArenaReport();
  }, 10000);
}

async function loadAutoTradeReport() {
  ensureArenaLivePollingStarted();
  loadStrategyArenaReport();
  loadArenaAttributionReport();
  try {
    const res = await fetch('/api/autotrade/report');
    if (!res.ok) return;
    const r = await res.json();
    renderAutoTradeReport(r);
  } catch (err) {
    console.debug('AutoTrade report load error:', err);
  }
}

async function loadStrategyArenaReport() {
  try {
    const res = await fetch('/api/arena/report', { cache: 'no-store' });
    if (!res.ok) return;
    const arena = await res.json();
    renderStrategyArenaReport(arena);
  } catch (err) {
    console.debug('Strategy Arena report load error:', err);
  }
}

async function loadArenaAttributionReport() {
  try {
    const sel = document.getElementById('arena-export-profile');
    const profileId = sel ? sel.value : '';
    const qs = profileId ? `?profileId=${encodeURIComponent(profileId)}` : '';
    const res = await fetch(`/api/arena/attribution${qs}`, { cache: 'no-store' });
    if (!res.ok) return;
    const attr = await res.json();
    renderArenaAttributionReport(attr);
  } catch (err) {
    console.debug('Arena attribution load error:', err);
  }
}

function exportArenaSquaredOffReport(format) {
  const sel = document.getElementById('arena-export-profile');
  const chk = document.getElementById('arena-export-include-open');
  const params = new URLSearchParams();
  if (sel && sel.value) params.set('profileId', sel.value);
  if (chk && chk.checked) params.set('includeOpen', 'true');
  const qs = params.toString() ? `?${params.toString()}` : '';
  if (format === 'html') {
    window.open(`/api/arena/export/html${qs}`, '_blank', 'noopener');
  } else {
    window.location.href = `/api/arena/export/csv${qs}`;
  }
}

function renderRegimeCell(b) {
  if (!b || !b.closedTrades) {
    return '<span style="color:#64748b; font-size:0.71rem;">— (0)</span>';
  }
  return `
    <div style="font-family:monospace; font-size:0.73rem;">
      <b class="${atCls(b.avgNetReturnPct)}">${fmtAtPct(b.avgNetReturnPct)}</b>
      <span style="color:#94a3b8; font-size:0.67rem;">(${b.wins}/${b.closedTrades} · ${Number(b.winRatePct).toFixed(0)}%)</span>
    </div>
    <div style="font-family:monospace; font-size:0.67rem; color:#94a3b8;">
      α <span class="${atCls(b.avgAlphaVsNiftyPct)}">${fmtAtPct(b.avgAlphaVsNiftyPct)}</span> · N50 ${fmtAtPct(b.avgNiftyReturnPct)}
    </div>
  `;
}

function renderArenaAttributionReport(attr) {
  if (!attr) return;
  const sumEl = document.getElementById('arena-attribution-summary');
  if (sumEl && attr.overallVerdictSummary) {
    sumEl.textContent = attr.overallVerdictSummary;
  }
  const tbody = document.getElementById('arena-attribution-tbody');
  if (tbody) {
    const rows = attr.profileAttribution || [];
    if (rows.length === 0) {
      tbody.innerHTML = '<tr><td colspan="7" class="portfolio-empty">No profile attribution data available.</td></tr>';
    } else {
      tbody.innerHTML = rows.map(p => {
        const isAllWeather = p.alphaVerdictCode === 'GENUINE_ALL_WEATHER_ALPHA';
        const isBetaOnly = p.alphaVerdictCode === 'BETA_DEPENDENT_UP_ONLY' || p.alphaVerdictCode === 'NEGATIVE_EDGE';
        const rowBg = isAllWeather
          ? 'background:rgba(16,185,129,0.08); box-shadow:inset 3px 0 0 #10b981;'
          : isBetaOnly
            ? 'background:rgba(245,158,11,0.06); box-shadow:inset 3px 0 0 #f59e0b;'
            : '';
        return `
          <tr style="${rowBg}">
            <td>
              <div style="font-weight:800; font-size:0.77rem;">${escAt(p.displayName)}</div>
              <div style="font-size:0.66rem; color:#94a3b8;">${escAt(p.executionWindowLabel)}</div>
            </td>
            <td>${renderRegimeCell(p.allClosed)}</td>
            <td>${renderRegimeCell(p.niftyUp)}</td>
            <td>${renderRegimeCell(p.niftySideways)}</td>
            <td>${renderRegimeCell(p.niftyDown)}</td>
            <td>${renderRegimeCell(p.niftySidewaysOrDown)}</td>
            <td>
              <div style="font-weight:700; font-size:0.74rem;">${escAt(p.alphaVerdictLabel)}</div>
              <div style="font-size:0.66rem; color:#94a3b8; max-width:250px;">${escAt(p.alphaVerdictDetail)}</div>
            </td>
          </tr>
        `;
      }).join('');
    }
  }
}

async function openArenaUserProfile(displayName) {
  if (typeof selectActiveUserByName === 'function') {
    await selectActiveUserByName(displayName);
    if (typeof switchDashboardTab === 'function') switchDashboardTab('portfolio');
  }
}

function renderStrategyArenaReport(a) {
  if (!a) return;
  const banner = document.getElementById('arena-leader-banner');
  if (banner) {
    banner.textContent = `${a.leadingProfileSummary || ''} · Live Tick Sync: ${a.generatedAtIst || '--'} (auto-refreshes every 10s)`;
  }
  const timingBanner = document.getElementById('arena-timing-banner');
  if (timingBanner) {
    timingBanner.textContent = a.timingComparisonSummary || '';
  }

  const lbBody = document.getElementById('arena-leaderboard-tbody');
  if (lbBody) {
    const rows = a.leaderboard || [];
    if (rows.length === 0) {
      lbBody.innerHTML = '<tr><td colspan="9" class="portfolio-empty">Initializing 8 strategy timing profiles...</td></tr>';
    } else {
      lbBody.innerHTML = rows.map(m => `
        <tr style="${m.leaderboardRank === 1 && (m.openCount > 0 || m.closedCount > 0) ? 'background:rgba(16,185,129,0.09); box-shadow:inset 3px 0 0 #10b981;' : ''}">
          <td style="font-family:monospace; font-weight:800;">#${m.leaderboardRank}</td>
          <td>
            <div style="font-weight:800; font-size:0.84rem;">${escAt(m.displayName)} <span class="badge-mini">${escAt(m.dashboardSource)}</span></div>
            <div style="font-size:0.69rem; color:#94a3b8;">${escAt(m.entryRuleSummary)}</div>
          </td>
          <td style="white-space:nowrap;"><span class="tbl-badge ${m.executionWindow === 'OPEN_30M' ? 'buy' : 'hold'}" style="font-size:0.69rem;">${escAt(m.executionWindowLabel || m.executionWindow)}</span></td>
          <td style="font-family:monospace; font-weight:700;">${fmtAtInr(m.currentEquityInr)}</td>
          <td style="font-family:monospace; font-weight:800;" class="${atCls(m.deployedCapitalInr > 0 ? m.deployedReturnPct : m.totalNetReturnPct)}">
            ${m.deployedCapitalInr > 0 ? `${fmtAtPct(m.deployedReturnPct)} <span style="font-size:0.64rem; color:#94a3b8; font-weight:500;">deployed</span>` : fmtAtPct(m.totalNetReturnPct)}
            <div style="font-size:0.69rem;">${fmtAtInr(m.totalNetPnlInr)} <span style="color:#94a3b8;">(${fmtAtPct(m.totalNetReturnPct)} acct)</span></div>
          </td>
          <td style="font-family:monospace; font-size:0.73rem;">
            <div>Real: <span class="${atCls(m.realizedPnlInr)}">${fmtAtInr(m.realizedPnlInr)}</span></div>
            <div>Open: <span class="${atCls(m.unrealizedPnlInr)}">${fmtAtInr(m.unrealizedPnlInr)}</span></div>
          </td>
          <td style="font-family:monospace; font-size:0.73rem;">
            ${m.closedCount > 0 ? `<b>${Number(m.winRatePct).toFixed(0)}%</b> (${m.winningClosedCount}/${m.closedCount})<div class="${atCls(m.avgClosedReturnPct)}">Avg ${fmtAtPct(m.avgClosedReturnPct)} · PF ${Number(m.profitFactor).toFixed(2)}</div>` : '<span style="color:#94a3b8;">Awaiting live 5D exits</span>'}
          </td>
          <td style="font-family:monospace; font-size:0.74rem;"><b>${m.openCount}/${m.maxOpenSlots}</b><div style="font-size:0.67rem; color:#94a3b8;">Last: ${escAt(m.lastTradeDateIst || 'Pending')}</div></td>
          <td><button type="button" class="btn-table-action" style="font-size:0.7rem; padding:0.24rem 0.5rem;" onclick="openArenaUserProfile('${escAt(m.displayName)}')">👤 View Profile</button></td>
        </tr>
      `).join('');
    }
  }

  const openBody = document.getElementById('arena-open-tbody');
  if (openBody) {
    const opens = a.allOpenPositions || [];
    if (opens.length === 0) {
      openBody.innerHTML = '<tr><td colspan="6" class="portfolio-empty">No open Arena positions yet (strictly waiting for green/OK signals).</td></tr>';
    } else {
      openBody.innerHTML = opens.map(p => `
        <tr>
          <td><span class="badge-mini" style="font-weight:700;">${escAt(p.profileLabel)}</span></td>
          <td>
            <a href="javascript:void(0)" onclick="loadStock('${escAt(p.symbol)}'); switchDashboardTab('analysis');" style="font-weight:800; color:#f8fafc; text-decoration:none;">${escAt(p.symbol.replace('.NS', ''))}</a>
            <div style="font-size:0.67rem; color:#94a3b8;">${escAt(p.signalReason)}</div>
          </td>
          <td style="font-family:monospace; font-size:0.73rem;">₹${Number(p.entryPrice).toFixed(1)}<div style="font-size:0.66rem; color:#94a3b8;">${p.quantity} sh · ${escAt(p.entryDateIst)}</div></td>
          <td style="font-family:monospace; font-size:0.74rem; font-weight:700;">₹${Number(p.lastPrice).toFixed(1)}</td>
          <td style="font-family:monospace; font-size:0.72rem;"><b>Day ${p.tradingDaysHeld}/${p.targetHoldDays}</b></td>
          <td style="font-family:monospace; font-size:0.74rem; font-weight:700;" class="${atCls(p.netReturnPct)}">${fmtAtPct(p.netReturnPct)}<div>${fmtAtInr(p.netPnlInr)}</div></td>
        </tr>
      `).join('');
    }
  }

  const closedBody = document.getElementById('arena-closed-tbody');
  if (closedBody) {
    const closed = a.recentClosedPositions || [];
    if (closed.length === 0) {
      closedBody.innerHTML = '<tr><td colspan="6" class="portfolio-empty">No 5-day square-offs completed yet — positions auto-close on Trading Day 5.</td></tr>';
    } else {
      closedBody.innerHTML = closed.map(c => {
        const reg = c.niftyRegime || 'N/A';
        const regBadge = reg === 'UP' ? 'buy' : reg === 'DOWN' ? 'sell' : 'hold';
        const nPct = c.niftyReturnPct !== null && c.niftyReturnPct !== undefined ? fmtAtPct(c.niftyReturnPct) : '--';
        const aPct = c.alphaVsNiftyPct !== null && c.alphaVsNiftyPct !== undefined ? fmtAtPct(c.alphaVsNiftyPct) : '--';
        return `
        <tr>
          <td><span class="badge-mini">${escAt(c.profileLabel)}</span></td>
          <td><b>${escAt(c.symbol.replace('.NS', ''))}</b><div style="font-size:0.65rem; color:#94a3b8;">${escAt(c.entryDateIst)} → ${escAt(c.exitDateIst || '')}</div></td>
          <td style="font-family:monospace; font-size:0.72rem;">₹${Number(c.entryPrice).toFixed(1)} → ₹${Number(c.exitPrice || c.lastPrice).toFixed(1)}</td>
          <td style="font-family:monospace; font-weight:700;" class="${atCls(c.netReturnPct)}">${fmtAtPct(c.netReturnPct)}<div style="font-size:0.67rem;">${fmtAtInr(c.netPnlInr)}</div></td>
          <td style="font-family:monospace; font-size:0.71rem;">N50 <span class="${atCls(c.niftyReturnPct)}">${nPct}</span><div>α <b class="${atCls(c.alphaVsNiftyPct)}">${aPct}</b></div></td>
          <td><span class="tbl-badge ${regBadge}" style="font-size:0.66rem;">${escAt(reg)}</span></td>
        </tr>`;
      }).join('');
    }
  }
}

async function executeAutoTradeOpenNow(force = false) {
  setAutoTradeBusy(true, 'Executing market-open buys (Top-5 Evo+EarlySM Momentum + Top-5 Support+DownDayInst Coil) at live prices...');
  try {
    const res = await fetch(`/api/autotrade/execute-open?force=${force ? 'true' : 'false'}`, { method: 'POST' });
    if (res.ok) renderAutoTradeReport(await res.json());
  } finally {
    setAutoTradeBusy(false);
  }
}

async function checkAutoTradeExitsNow() {
  setAutoTradeBusy(true, 'Fetching live prices & checking active target / max-hold exits...');
  try {
    const res = await fetch('/api/autotrade/check-exits', { method: 'POST' });
    if (res.ok) renderAutoTradeReport(await res.json());
  } finally {
    setAutoTradeBusy(false);
  }
}

async function runAutoTradeBacktestNow() {
  setAutoTradeBusy(true, 'Running 6-year simulation of active hold/target rule (Evo+EarlySM Momentum vs Support+DownDayInst vs Combined)...');
  try {
    const res = await fetch('/api/autotrade/run-backtest', { method: 'POST' });
    if (res.ok) renderAutoTradeReport(await res.json());
  } finally {
    setAutoTradeBusy(false);
  }
}

async function updateAutoTradeRulePreset(sel) {
  if (!sel || !sel.value) return;
  const parts = String(sel.value).split('|');
  const holdDays = Number(parts[0] || 30);
  const targetPct = Number(parts[1] || 0);
  const label = targetPct > 0 ? `${holdDays}D / +${targetPct}%` : `${holdDays}D Uncapped`;
  setAutoTradeBusy(true, `Updating AutoTrade exit rule to ${label} & recalculating 6-year Discovery/OOS comparison...`);
  try {
    const res = await fetch(`/api/autotrade/config?holdDays=${holdDays}&targetPct=${targetPct}`, { method: 'POST' });
    if (res.ok) renderAutoTradeReport(await res.json());
  } finally {
    setAutoTradeBusy(false);
  }
}

async function toggleAutoTradeEnabled(checkbox) {
  try {
    const res = await fetch(`/api/autotrade/toggle?enabled=${checkbox.checked ? 'true' : 'false'}`, { method: 'POST' });
    if (res.ok) renderAutoTradeReport(await res.json());
  } catch (err) {
    console.debug('AutoTrade toggle error:', err);
  }
}

async function switchToAutoTradeProfile() {
  try {
    const res = await fetch('/api/users/select', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ name: 'AutoTrade' })
    });
    if (res.ok) {
      const data = await res.json();
      if (typeof applyActiveUserProfile === 'function') {
        applyActiveUserProfile(data);
      } else {
        localStorage.setItem('bharatstock_active_user_v1', JSON.stringify({ userId: 'autotrade', displayName: 'AutoTrade' }));
        window.location.reload();
        return;
      }
      switchDashboardTab('portfolio');
    }
  } catch (err) {
    console.debug('Switch profile error:', err);
  }
}

function setAutoTradeBusy(busy, msg) {
  const st = document.getElementById('at-status-msg');
  if (st && msg) { st.textContent = `⏳ ${msg}`; st.style.color = '#38bdf8'; }
  ['at-buy-btn', 'at-exit-btn', 'at-bt-btn', 'at-rule-preset'].forEach(id => {
    const b = document.getElementById(id);
    if (b) b.disabled = !!busy;
  });
}

function renderBucketCard(title, icon, m, highlight, holdDays, targetPct) {
  const b = m || {};
  const tgtLabel = Number(targetPct) > 0 ? `+${targetPct}% Target Hits` : 'Target Hits';
  return `
    <div style="padding:0.75rem 0.9rem; border-radius:8px; background:rgba(15,23,42,0.78); border:1px solid ${highlight ? 'rgba(16,185,129,0.55)' : 'rgba(148,163,184,0.22)'};">
      <div style="display:flex; justify-content:space-between; align-items:center; margin-bottom:0.35rem;">
        <span style="font-weight:700; font-size:0.84rem; color:#f8fafc;">${icon} ${escAt(title)}</span>
        ${highlight ? '<span class="tbl-badge strong-buy" style="font-size:0.65rem;">LEADER</span>' : ''}
      </div>
      <div style="font-size:1.35rem; font-weight:800; font-family:monospace;" class="${atCls(b.totalNetProfitPct)}">
        ${fmtAtPct(b.totalNetProfitPct)} <span style="font-size:0.76rem; color:#94a3b8; font-weight:500;">(${fmtAtInr(b.totalNetPnlInr, 0)})</span>
      </div>
      <div style="margin-top:0.35rem; font-size:0.75rem; color:#cbd5e1; font-family:monospace; line-height:1.55;">
        Trades: <b>${b.totalTrades ?? 0}</b> (${b.openTrades ?? 0} open · ${b.closedTrades ?? 0} closed)<br/>
        Avg Net/Trade: <b class="${atCls(b.avgNetReturnPct)}">${fmtAtPct(b.avgNetReturnPct)}</b> · Win Rate: <b>${b.winRatePct ?? 0}%</b><br/>
        ${escAt(tgtLabel)}: <b style="color:#34d399;">${b.target5PctHits ?? 0}</b> (${b.targetHitRatePct ?? 0}%) · ${holdDays}D Exits: <b>${b.timeExit5dCount ?? 0}</b><br/>
        Realized: <b class="${atCls(b.realizedProfitPct)}">${fmtAtPct(b.realizedProfitPct)}</b> · Open MTM: <b class="${atCls(b.unrealizedProfitPct)}">${fmtAtPct(b.unrealizedProfitPct)}</b> · PF: <b>${b.profitFactor ?? 0}</b>
      </div>
    </div>
  `;
}

function renderHistRow(label, m, isWinner) {
  const b = m || {};
  return `
    <tr style="${isWinner ? 'background:rgba(16,185,129,0.08);' : ''}">
      <td><b>${escAt(label)}</b> ${isWinner ? '<span class="tbl-badge strong-buy" style="font-size:0.64rem; margin-left:4px;">BEST</span>' : ''}</td>
      <td>${b.totalTrades ?? 0}</td>
      <td><b>${b.targetHitRatePct ?? 0}%</b> (${b.target5PctHits ?? 0})</td>
      <td>${b.winRatePct ?? 0}%</td>
      <td class="${atCls(b.avgGrossReturnPct)}">${fmtAtPct(b.avgGrossReturnPct)}</td>
      <td class="${atCls(b.avgNetReturnPct)}"><b>${fmtAtPct(b.avgNetReturnPct)}</b></td>
      <td class="${atCls(b.totalNetProfitPct)}"><b>${fmtAtPct(b.totalNetProfitPct)}</b></td>
      <td><b>${b.profitFactor ?? 0}</b></td>
      <td>${b.avgHoldDays ?? 0}d</td>
    </tr>
  `;
}

function renderAutoTradeReport(r) {
  if (!r) return;
  const holdDays = Number(r.maxHoldTradingDays ?? 30);
  const targetPct = Number(r.targetUpsidePct ?? 5);
  const ruleText = targetPct > 0 ? `+${targetPct}% or ${holdDays}D` : `${holdDays}D Uncapped`;

  const countEl = document.getElementById('autotrade-count');
  if (countEl) countEl.textContent = (r.openTrades || []).length;

  const toggleEl = document.getElementById('at-auto-toggle');
  if (toggleEl) toggleEl.checked = !!r.autoEnabled;

  const presetEl = document.getElementById('at-rule-preset');
  if (presetEl) {
    const key = `${holdDays}|${Math.round(targetPct)}`;
    if ([...presetEl.options].some(o => o.value === key)) presetEl.value = key;
  }

  const btHeading = document.getElementById('at-bt-heading');
  if (btHeading) {
    btHeading.textContent = `📈 6-Year Historical Simulation of Active Rule (Buy Open → Exit ${ruleText}, Net of 0.38% NSE Costs)`;
  }
  const exitBtn = document.getElementById('at-exit-btn');
  if (exitBtn) exitBtn.textContent = `↻ Check ${ruleText} Exits`;

  const st = document.getElementById('at-status-msg');
  if (st) {
    st.textContent = `${r.statusMessage || 'Ready'} · Active Rule: ${ruleText} · Last Buy: ${r.lastBuyDateIst || 'None yet'} · Next Market Open: ${r.nextScheduledMarketOpenIst || '--'}`;
    st.style.color = '#94a3b8';
  }

  // Live Verdict & 3-Way Comparison Cards
  const liveBox = document.getElementById('at-live-comparison-box');
  if (liveBox) {
    const w = r.liveComparisonWinner || '';
    liveBox.innerHTML = `
      <div style="margin-bottom:0.65rem; font-size:0.86rem; font-weight:700; color:#38bdf8;">
        🏆 Live Tracker Verdict (${escAt(ruleText)}): <span style="color:#34d399;">${escAt(w)}</span> — <span style="color:#cbd5e1; font-weight:500;">${escAt(r.liveComparisonVerdict || '')}</span>
      </div>
      <div style="display:grid; grid-template-columns:repeat(auto-fit, minmax(260px, 1fr)); gap:0.75rem;">
        ${renderBucketCard('Evo + Early SM Momentum (Top 5/d)', '🚀', r.liveBreakout, w.includes('Breakout'), holdDays, targetPct)}
        ${renderBucketCard('Support Coil + Down-Day Inst (Top 5/d)', '🛡️', r.liveSupportCoil, w.includes('Support'), holdDays, targetPct)}
        ${renderBucketCard('Combined 50/50 Blend (All 10/d)', '⚖️', r.liveCombined, w.includes('Combined'), holdDays, targetPct)}
      </div>
    `;
  }

  // 6-Year Historical Simulation of Active Exit Rule
  const btBox = document.getElementById('at-backtest-box');
  if (btBox) {
    const oos = r.oosBacktest;
    const disc = r.discoveryBacktest;
    if (!oos && !disc) {
      btBox.innerHTML = `<div style="color:#94a3b8; font-size:0.8rem;">Click <b>🧪 Re-Run 6Y Comparison</b> to simulate this ${escAt(ruleText)} rule across 2020–2026 Nifty 500 data.</div>`;
    } else {
      const targetColHead = targetPct > 0 ? `Hit +${targetPct}% Target` : 'Target (Uncapped)';
      const renderSplitBlock = (splitObj, badge) => {
        if (!splitObj) return '';
        const win = splitObj.winnerLabel || '';
        return `
          <div style="margin-bottom:0.85rem;">
            <div style="font-size:0.82rem; font-weight:700; color:${badge === 'OOS' ? '#34d399' : '#94a3b8'}; margin-bottom:0.3rem;">
              ${badge === 'OOS' ? '🧪' : '📊'} ${escAt(splitObj.periodLabel)} — Winner: <span style="color:#f8fafc;">${escAt(win)}</span>
            </div>
            <div style="font-size:0.76rem; color:#cbd5e1; margin-bottom:0.4rem;">${escAt(splitObj.verdict || '')}</div>
            <div style="overflow-x:auto;">
              <table class="scanner-table" style="font-size:0.76rem;">
                <thead>
                  <tr>
                    <th>Strategy (Buy Open · Exit ${escAt(ruleText)})</th>
                    <th>Trades</th>
                    <th>${escAt(targetColHead)}</th>
                    <th>Win Rate</th>
                    <th>Avg Gross/Tr</th>
                    <th>Avg Net/Tr (-0.38%)</th>
                    <th>Cum Portfolio %</th>
                    <th>Profit Factor</th>
                    <th>Avg Hold</th>
                  </tr>
                </thead>
                <tbody>
                  ${renderHistRow('🚀 Evo + Early SM Momentum (Top 5/d)', splitObj.breakoutMetrics, win.includes('Breakout') || win.includes('Evo'))}
                  ${renderHistRow('🛡️ Support Coil + Down-Day Inst (Top 5/d)', splitObj.supportCoilMetrics, win.includes('Support'))}
                  ${renderHistRow('⚖️ Combined 50/50 (All 10/d)', splitObj.combinedMetrics, win.includes('Combined'))}
                </tbody>
              </table>
            </div>
          </div>
        `;
      };
      btBox.innerHTML = renderSplitBlock(oos, 'OOS') + renderSplitBlock(disc, 'DISC');
    }
  }

  // Open Trades Table
  const openBody = document.getElementById('at-open-tbody');
  if (openBody) {
    const opens = r.openTrades || [];
    openBody.innerHTML = opens.length === 0
      ? '<tr><td colspan="8" class="portfolio-empty">No open AutoTrade positions yet. Click <b>▶ Execute Today\'s Open Buy</b> to start tracking today\'s Top-5 Evo+EarlySM Momentum + Top-5 Support+DownDayInst picks.</td></tr>'
      : opens.map(t => `
        <tr data-live-sym="${escAt(t.symbol)}" data-entry-px="${Number(t.entryPrice)}" data-qty="${Math.max(1, Math.round(Number(t.quantity)))}" onclick="loadStock('${escAt(t.symbol)}'); switchDashboardTab('analysis');" style="cursor:pointer;">
          <td><span class="tbl-badge ${t.strategyBucket === 'Breakout' ? 'strong-buy' : 'buy'}">${t.strategyBucket === 'Breakout' ? '🚀 Evo+SM' : '🛡️ Sup+Inst'} #${t.screenerRank}</span></td>
          <td><b>${escAt(t.symbol)}</b><div class="tbl-name">${escAt(t.companyName || '')} · ${escAt(t.sector)}</div></td>
          <td>${escAt(t.entryDateIst)}<div style="font-size:0.7rem; color:#38bdf8;">Day ${t.tradingDaysHeld}/${holdDays}</div></td>
          <td>₹${Number(t.entryPrice).toFixed(2)}<div style="font-size:0.7rem; color:#94a3b8;">Qty ${Math.max(1, Math.round(Number(t.quantity)))} sh</div></td>
          <td><b data-live-px>₹${Number(t.lastPrice).toFixed(2)}</b><div style="font-size:0.7rem; color:#94a3b8;">High ₹${Number(t.highestPriceSeen).toFixed(2)}</div></td>
          <td style="color:#34d399; font-weight:700;">${targetPct > 0 ? `₹${Number(t.targetPrice).toFixed(2)} (+${targetPct}%)` : `Uncapped (${holdDays}D)`}</td>
          <td class="${atCls(t.netReturnPct)}"><b data-live-ret>${fmtAtPct(t.netReturnPct)}</b><div style="font-size:0.7rem; color:#94a3b8;">Gross ${fmtAtPct(t.grossReturnPct)}</div></td>
          <td class="${atCls(t.netPnlInr)}"><b data-live-pnl>${fmtAtInr(t.netPnlInr, 0)}</b></td>
        </tr>
      `).join('');
  }
  if (typeof window.syncLiveMarketStream === 'function') window.syncLiveMarketStream();

  // Closed Trades Table
  const closedBody = document.getElementById('at-closed-tbody');
  if (closedBody) {
    const closed = r.closedTrades || [];
    closedBody.innerHTML = closed.length === 0
      ? `<tr><td colspan="8" class="portfolio-empty">No closed AutoTrade positions yet — exits trigger automatically at ${escAt(ruleText)}.</td></tr>`
      : closed.map(t => `
        <tr onclick="loadStock('${escAt(t.symbol)}'); switchDashboardTab('analysis');" style="cursor:pointer;">
          <td><span class="tbl-badge ${t.strategyBucket === 'Breakout' ? 'strong-buy' : 'buy'}">${t.strategyBucket === 'Breakout' ? '🚀 Evo+SM' : '🛡️ Sup+Inst'}</span></td>
          <td><b>${escAt(t.symbol)}</b></td>
          <td>${escAt(t.entryDateIst)} → ${escAt(t.exitDateIst || '')} (${t.tradingDaysHeld}d)</td>
          <td>₹${Number(t.entryPrice).toFixed(2)}</td>
          <td>₹${Number(t.exitPrice ?? t.lastPrice).toFixed(2)}</td>
          <td><span class="tbl-badge ${String(t.exitReason || '').includes('Target') ? 'strong-buy' : 'hold'}">${escAt(t.exitReason)}</span></td>
          <td class="${atCls(t.netReturnPct)}"><b>${fmtAtPct(t.netReturnPct)}</b></td>
          <td class="${atCls(t.netPnlInr)}"><b>${fmtAtInr(t.netPnlInr, 0)}</b></td>
        </tr>
      `).join('');
  }
}

document.addEventListener('DOMContentLoaded', () => {
  loadAutoTradeReport();
});
