// Dedicated Strict Classical Wyckoff Screener UI (Best Buy -> Least Ready, Zero Loosened Gates)

let wyckoffLatestReport = null;
let wyckoffActiveTierFilter = 'ALL';

function escWyk(v) {
  if (v === null || v === undefined) return '';
  return String(v).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

function fmtWykPct(v, d = 2) {
  const n = Number(v ?? 0);
  return `${n >= 0 ? '+' : ''}${n.toFixed(d)}%`;
}

async function loadWyckoffScreener(forceRefresh = false) {
  const st = document.getElementById('wyk-status-msg');
  const btn = document.getElementById('wyk-scan-btn');
  if (btn) btn.disabled = true;
  if (st && forceRefresh) {
    st.textContent = '⏳ Running strict Wyckoff scan across Nifty 500 (zero loosened pullback or breakout gates)...';
    st.style.color = '#38bdf8';
  }
  try {
    const res = await fetch(`/api/wyckoff/screener?refresh=${forceRefresh ? 'true' : 'false'}`, { cache: 'no-store' });
    if (!res.ok) return;
    wyckoffLatestReport = await res.json();
    renderWyckoffScreener(wyckoffLatestReport);
  } catch (err) {
    console.debug('Wyckoff screener load error:', err);
  } finally {
    if (btn) btn.disabled = false;
  }
}

function setWyckoffTierFilter(tier, btnEl) {
  wyckoffActiveTierFilter = tier;
  document.querySelectorAll('#wyk-tier-filters .f-pill').forEach(b => b.classList.remove('active'));
  if (btnEl) btnEl.classList.add('active');
  if (wyckoffLatestReport) renderWyckoffScreener(wyckoffLatestReport);
}

function openWyckoffStockChart(symbol) {
  if (typeof switchDashboardTab === 'function') switchDashboardTab('analysis');
  if (typeof loadStock === 'function') loadStock(symbol);
}

function renderWyckoffScreener(r) {
  if (!r) return;
  const stats = r.stats || {};
  const buys = r.strictBuyPicks || [];
  const watches = r.coilingWatchlist || [];
  const sells = r.strictSellWarnings || [];

  const navBadge = document.getElementById('wyckoff-count');
  if (navBadge) {
    navBadge.textContent = String(buys.length);
    navBadge.style.background = buys.length > 0 ? '#10b981' : '#475569';
  }

  const st = document.getElementById('wyk-status-msg');
  if (st) {
    const barBadge = r.isLiveOverlayActive
      ? `⚡ LIVE BAR ${r.activeBarDateIst || ''} (${r.liveBarsSynthesizedCount || 0} stocks synthesized real-time)`
      : `📊 EOD BAR ${r.activeBarDateIst || ''}`;
    st.textContent = `${r.statusMessage || 'Ready'} · ${barBadge} · Updated: ${r.generatedAtIst || '--'} (auto-refreshes every 60s)`;
    st.style.color = buys.length > 0 ? '#34d399' : '#fbbf24';
  }

  // Rejection Transparency Strip (proves zero screws were loosened!)
  const rejBox = document.getElementById('wyk-strict-stats-box');
  if (rejBox) {
    rejBox.innerHTML = `
      <div class="bt-kpi-grid" style="grid-template-columns:repeat(auto-fit, minmax(150px, 1fr));">
        <article class="portfolio-summary-card"><span>🏆 Tier 1: LPS Pullbacks</span><strong style="color:#34d399;">${stats.passedLpsCount ?? 0}</strong></article>
        <article class="portfolio-summary-card"><span>🌱 Tier 2: True Springs</span><strong style="color:#34d399;">${stats.passedSpringCount ?? 0}</strong></article>
        <article class="portfolio-summary-card"><span>🚀 Tier 3: Fresh SOS (≤2.5%)</span><strong style="color:#38bdf8;">${stats.passedFreshSosCount ?? 0}</strong></article>
        <article class="portfolio-summary-card"><span>👀 Tier 4: Tight Base Coils</span><strong style="color:#fbbf24;">${stats.passedBaseWatchCount ?? 0}</strong></article>
        <article class="portfolio-summary-card"><span>🔴 Strict Sell Points</span><strong style="color:#f87171;">${stats.strictSellWarningsCount ?? 0}</strong></article>
        <article class="portfolio-summary-card"><span>🚫 Rejected Extended/Chased</span><strong style="color:#94a3b8;">${stats.rejectedExtendedChased ?? 0}</strong></article>
        <article class="portfolio-summary-card"><span>🚫 Rejected Heavy-Vol PB</span><strong style="color:#94a3b8;">${stats.rejectedPullbackTooHeavyVol ?? 0}</strong></article>
        <article class="portfolio-summary-card"><span>🚫 Rejected Non-Stage-2</span><strong style="color:#94a3b8;">${stats.rejectedBelowStage2 ?? 0}</strong></article>
      </div>
    `;
  }

  // Primary Buy Table (Strict Best Buy -> Least Ready)
  const buyBody = document.getElementById('wyk-buy-tbody');
  if (buyBody) {
    let rows = [];
    if (wyckoffActiveTierFilter === 'ALL') rows = [...buys, ...watches];
    else if (wyckoffActiveTierFilter === 'BUYS_ONLY') rows = [...buys];
    else if (wyckoffActiveTierFilter === 'LPS_PULLBACK') rows = buys.filter(x => x.wyckoffTier === 'LPS_PULLBACK');
    else if (wyckoffActiveTierFilter === 'SPRING') rows = buys.filter(x => x.wyckoffTier === 'SPRING');
    else if (wyckoffActiveTierFilter === 'FRESH_SOS') rows = buys.filter(x => x.wyckoffTier === 'FRESH_SOS');
    else if (wyckoffActiveTierFilter === 'TIGHT_BASE_WATCH') rows = [...watches];

    if (rows.length === 0) {
      buyBody.innerHTML = `<tr><td colspan="7" class="portfolio-empty" style="padding:1.4rem;">
        <b>0 stocks pass this strict Wyckoff gate today.</b><br>
        <span style="font-size:0.76rem; color:#94a3b8;">Strict institutional discipline: we never loosen pullback volume contraction (≤0.85x), Spring reclaim (CLV ≥0.65), or Fresh SOS no-chase (≤+2.5%) rules just to populate rows. Cash is a position!</span>
      </td></tr>`;
    } else {
      buyBody.innerHTML = rows.map((p, idx) => {
        const isBuy = p.tierPriority <= 3;
        const badgeCls = p.tierPriority === 1 ? 'strong-buy' : (isBuy ? 'buy' : 'hold');
        const rowStyle = p.tierPriority === 1
          ? 'background:rgba(16,185,129,0.12); box-shadow:inset 3px 0 0 #10b981;'
          : isBuy
            ? 'background:rgba(56,189,248,0.08); box-shadow:inset 3px 0 0 #38bdf8;'
            : '';
        const checklist = (p.strictRulesPassed || []).map(c => `<div style="font-size:0.69rem; color:${isBuy ? '#6ee7b7' : '#cbd5e1'};">✔ ${escWyk(c)}</div>`).join('');
        return `
          <tr style="${rowStyle}">
            <td style="font-family:monospace; font-weight:800;">
              #${idx + 1}
              <div style="font-size:0.68rem; color:#94a3b8;">Tier ${p.tierPriority}</div>
            </td>
            <td>
              <span class="tbl-badge ${badgeCls}" style="font-weight:800;">${escWyk(p.actionVerdict)}</span>
              <div style="font-size:0.86rem; font-weight:800; margin-top:3px;">${escWyk(p.symbol.replace('.NS', ''))} <span class="badge-mini">${Number(p.wyckoffScore).toFixed(0)}/100</span></div>
              <div style="font-size:0.69rem; color:#94a3b8;">${escWyk(p.companyName)} · ${escWyk(p.sector)} · ₹${Number(p.avgDailyTurnoverCr).toFixed(0)}Cr/d</div>
              <div style="font-size:0.7rem; color:${isBuy ? '#34d399' : '#fbbf24'}; font-weight:700; margin-top:2px;">${escWyk(p.wyckoffStageLabel)}</div>
            </td>
            <td style="font-family:monospace;">
              <div style="font-size:0.9rem; font-weight:800;">₹${Number(p.currentPrice).toFixed(2)}</div>
              <div class="${Number(p.dailyChangePct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}" style="font-size:0.72rem;">${fmtWykPct(p.dailyChangePct)} · ${escWyk(p.priceSource)}</div>
              <div style="font-size:0.68rem; color:#94a3b8;">20-DMA ${fmtWykPct(p.extFromSma20Pct, 1)} · RSI ${Number(p.rsi14).toFixed(0)}</div>
            </td>
            <td style="font-family:monospace; font-size:0.74rem;">
              <div>Base: ₹${Number(p.baseFloorPrice).toFixed(1)}–₹${Number(p.baseCeilingPrice).toFixed(1)}</div>
              <div style="color:#94a3b8;">Width ${Number(p.baseWidthPct).toFixed(1)}% · Ceil ${fmtWykPct(p.distFromCeilingPct, 1)}</div>
              ${p.pullbackFromSosHighPct < 0 ? `<div style="color:#34d399;">LPS Pullback: <b>${Number(p.pullbackFromSosHighPct).toFixed(1)}%</b></div>` : `<div style="color:#94a3b8;">ATR5/20: ${Number(p.atrCompressionRatio).toFixed(2)}x</div>`}
            </td>
            <td style="font-family:monospace; font-size:0.73rem;">
              <div>Today Vol: <b>${Number(p.todayRelVol).toFixed(2)}x</b></div>
              <div>SOS/Absorb: ${Number(p.breakoutMaxRelVol).toFixed(2)}x · CLV <b>${Number(p.clv).toFixed(2)}</b></div>
              <div>Up/Dn: ${Number(p.upDownVolRatio20d).toFixed(2)}x${p.deliveryPct != null ? ` · Deliv <b>${Number(p.deliveryPct).toFixed(0)}%</b>` : ''}</div>
            </td>
            <td style="font-family:monospace; font-size:0.74rem;">
              <div>SL: <b style="color:#f87171;">₹${Number(p.structuralStopLoss).toFixed(2)}</b> (-${Number(p.stopRiskPct).toFixed(1)}%)</div>
              <div>T1: <b style="color:#34d399;">₹${Number(p.target1Price).toFixed(2)}</b> (${Number(p.riskRewardRatio).toFixed(1)}R)</div>
              <button type="button" class="btn-table-action" style="margin-top:4px; font-size:0.7rem; padding:0.2rem 0.5rem;" onclick="openWyckoffStockChart('${escWyk(p.symbol)}')">Chart →</button>
            </td>
            <td>${checklist}</td>
          </tr>
        `;
      }).join('');
    }
  }

  // Strict Distribution Sell Points Table (UTAD / SOW / LPSY)
  const sellBody = document.getElementById('wyk-sell-tbody');
  if (sellBody) {
    if (sells.length === 0) {
      sellBody.innerHTML = '<tr><td colspan="6" class="portfolio-empty">0 stocks trigger strict Wyckoff UTAD / SOW / LPSY selling rules today.</td></tr>';
    } else {
      sellBody.innerHTML = sells.map(s => `
        <tr style="background:rgba(239,68,68,0.09); box-shadow:inset 3px 0 0 #ef4444;">
          <td style="font-family:monospace; font-weight:800;">#${s.rank}</td>
          <td>
            <span class="tbl-badge extreme-bad" style="font-weight:800;">${escWyk(s.actionVerdict)}</span>
            <div style="font-weight:800; font-size:0.84rem; margin-top:2px;">${escWyk(s.symbol.replace('.NS', ''))} <span class="badge-mini">${escWyk(s.sector)}</span></div>
            <div style="font-size:0.7rem; color:#f87171; font-weight:700;">${escWyk(s.wyckoffStageLabel)}</div>
          </td>
          <td style="font-family:monospace;">
            <b>₹${Number(s.currentPrice).toFixed(2)}</b>
            <div class="${Number(s.dailyChangePct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}" style="font-size:0.72rem;">${fmtWykPct(s.dailyChangePct)}</div>
          </td>
          <td style="font-family:monospace; font-size:0.73rem;">
            <div>Range: ₹${Number(s.baseFloorPrice).toFixed(1)}–₹${Number(s.baseCeilingPrice).toFixed(1)}</div>
            <div>Vol: <b>${Number(s.todayRelVol).toFixed(2)}x</b> · CLV <b>${Number(s.clv).toFixed(2)}</b> · Up/Dn ${Number(s.upDownVolRatio20d).toFixed(2)}x</div>
          </td>
          <td>${(s.strictRulesPassed || []).map(c => `<div style="font-size:0.69rem; color:#fca5a5;">⚠ ${escWyk(c)}</div>`).join('')}</td>
          <td><button type="button" class="btn-table-action" style="font-size:0.7rem; padding:0.22rem 0.5rem;" onclick="openWyckoffStockChart('${escWyk(s.symbol)}')">Chart →</button></td>
        </tr>
      `).join('');
    }
  }
}

let wyckoffAutoPollTimer = null;

document.addEventListener('DOMContentLoaded', () => {
  loadWyckoffScreener(false);
  if (!wyckoffAutoPollTimer) {
    wyckoffAutoPollTimer = setInterval(() => {
      const panel = document.getElementById('wyckoff-panel');
      if (panel && !panel.hidden) loadWyckoffScreener(false);
    }, 60000);
  }
});
