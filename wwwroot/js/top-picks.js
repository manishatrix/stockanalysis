// Today's Top Picks — Unified Buy Conviction Rankings Controller

let unifiedPicksResponse = null;
let picksPollTimer = null;

document.addEventListener('DOMContentLoaded', () => {
  setTimeout(() => loadUnifiedTopPicks(), 1500);
});

async function loadUnifiedTopPicks() {
  if (picksPollTimer) {
    clearTimeout(picksPollTimer);
    picksPollTimer = null;
  }

  const cfg = typeof getRiskSettings === 'function'
    ? getRiskSettings()
    : { capital: 500000, riskPerTradePercent: 1.0 };

  try {
    const res = await fetch(`/api/recommendations/today?regime=${encodeURIComponent(currentMarketRegime)}&capital=${cfg.capital}&riskPct=${cfg.riskPerTradePercent}`);
    if (!res.ok) throw new Error(`Failed loading unified rankings (${res.status}).`);
    const data = await res.json();
    unifiedPicksResponse = data;

    const badge = document.getElementById('picks-count');
    if (badge) badge.textContent = String((data.topBuyTodayCount || 0) + (data.strongCandidateCount || 0));

    const recs = data.recommendations || [];
    const top1 = recs[0];
    const elTop1 = document.getElementById('picks-kpi-top1');
    const elTopBuy = document.getElementById('picks-kpi-topbuy');
    const elStrong = document.getElementById('picks-kpi-strong');
    const elWait = document.getElementById('picks-kpi-wait');
    const elBanner = document.getElementById('picks-regime-banner');

    if (elTop1) elTop1.textContent = top1 ? `${top1.displayName} (${top1.unifiedScore}/100)` : '--';
    if (elTopBuy) elTopBuy.textContent = String(data.topBuyTodayCount || 0);
    if (elStrong) elStrong.textContent = String(data.strongCandidateCount || 0);
    if (elWait) elWait.textContent = String(data.waitPullbackCount || 0);
    if (elBanner) {
      elBanner.textContent = `${data.regimeDisplayName || data.marketRegime} · ${data.totalScannedStocks} stocks scored · ${data.evolutionSummary || ''}`;
    }

    renderUnifiedTopPicks();

    if (data.isScanning) {
      picksPollTimer = setTimeout(() => loadUnifiedTopPicks(), 3500);
    }
  } catch (err) {
    console.error('Unified Top Picks error:', err);
  }
}

function renderUnifiedTopPicks() {
  const tbody = document.getElementById('picks-tbody');
  if (!tbody || !unifiedPicksResponse) return;

  const filter = document.getElementById('picks-verdict-filter')?.value || 'actionable';
  const query = (document.getElementById('picks-search')?.value || '').trim().toUpperCase();

  let rows = (unifiedPicksResponse.recommendations || []).filter(r => {
    if (filter === 'actionable' && r.actionVerdict !== '🔥 TOP BUY TODAY' && r.actionVerdict !== '✅ STRONG CANDIDATE') return false;
    if (filter === 'top-buy' && r.actionVerdict !== '🔥 TOP BUY TODAY') return false;
    if (filter === 'evo-approved' && !r.backtestedAlgoApproved) return false;
    if (filter === 'wait' && r.actionVerdict !== '👀 WAIT PULLBACK') return false;
    if (query) {
      const hay = `${r.symbol} ${r.companyName} ${r.sector}`.toUpperCase();
      if (!hay.includes(query)) return false;
    }
    return true;
  });

  if (rows.length === 0) {
    tbody.innerHTML = '<tr><td colspan="11" class="portfolio-empty">No stocks match this filter right now. Try switching the filter to "All 501 Ranked Stocks" or "Wait Pullback Only".</td></tr>';
    return;
  }

  tbody.innerHTML = rows.slice(0, 200).map(r => {
    const verdictClass = r.actionVerdict.includes('TOP BUY')
      ? 'strong-buy'
      : r.actionVerdict.includes('STRONG')
        ? 'buy'
        : r.actionVerdict.includes('WAIT')
          ? 'hold'
          : 'sell';

    const evoBadgeClass = r.backtestedAlgoApproved ? 'strong-buy' : (r.evolutionStatus === 'REJECTED' ? 'sell' : 'hold');
    const isPos = Number(r.changePercent) >= 0;

    return `
      <tr onclick="loadStock('${r.symbol}'); switchDashboardTab('analysis');">
        <td><b>#${r.rank}</b></td>
        <td>
          <div class="tbl-symbol">${r.displayName} <span class="badge-mini">${r.category}</span></div>
          <div class="tbl-name">${r.companyName} · ${r.sector} (${r.sectorRating})</div>
          <div style="font-size:0.7rem; color:${isPos ? 'var(--bullish)' : 'var(--bearish)'};">₹${Number(r.currentPrice).toLocaleString('en-IN', { minimumFractionDigits: 2 })} (${isPos ? '+' : ''}${Number(r.changePercent).toFixed(2)}%)</div>
        </td>
        <td><span class="tbl-badge ${verdictClass}">${r.actionVerdict}</span></td>
        <td>
          <div style="font-size:1rem; font-weight:800; color:${r.unifiedScore >= 70 ? 'var(--bullish)' : r.unifiedScore >= 56 ? '#38bdf8' : 'var(--text-muted)'};">${r.unifiedScore}</div>
          <div style="font-size:0.65rem; color:var(--text-dim);">/ 100</div>
        </td>
        <td>
          <div><b>${r.recommendedMode}</b> · ${r.technicalQualityScore}/100</div>
          <div style="font-size:0.68rem; color:var(--text-muted);">MTF ${r.mtfAlignedCount}/${r.mtfTotalCount} · ${r.recommendedMode === 'Swing' ? r.swingAction : r.positionalAction}</div>
        </td>
        <td>
          <div><b>₹${Number(r.idealEntry).toFixed(1)}</b> <span style="font-size:0.68rem; color:var(--text-dim);">(₹${Number(r.entryRangeMin).toFixed(1)}–${Number(r.entryRangeMax).toFixed(1)})</span></div>
          <div style="font-size:0.68rem; color:${r.isExtendedAboveNoChase ? 'var(--bearish)' : '#fbbf24'};">No-Chase: ₹${Number(r.noChasePrice).toFixed(1)}${r.isExtendedAboveNoChase ? ' (EXTENDED)' : ''}</div>
        </td>
        <td>
          <div style="color:var(--bearish);">SL: ₹${Number(r.stopLoss).toFixed(1)} (-${Number(r.stopLossPercent).toFixed(1)}%)</div>
          <div style="color:var(--bullish);">T1: ₹${Number(r.target1).toFixed(1)} · T2: ₹${Number(r.target2).toFixed(1)} (1:${Number(r.riskRewardRatio).toFixed(1)})</div>
        </td>
        <td>
          <div><b>${r.recommendedShares} sh</b> (₹${Number(r.positionValueInr).toLocaleString('en-IN')})</div>
          <div style="font-size:0.68rem; color:var(--text-dim);">Risk: ₹${Number(r.riskAmountInr).toLocaleString('en-IN')}</div>
        </td>
        <td>
          <span class="tbl-badge ${evoBadgeClass}">${r.evolutionStatus}</span>
          <div style="font-size:0.66rem; color:var(--text-muted); margin-top:2px;">${r.unseenProbabilityPct}% Prob (n=${r.unseenSampleSize}) · HO ${Number(r.holdoutReturnPct).toFixed(1)}%</div>
        </td>
        <td style="font-size:0.71rem; color:#cbd5e1; max-width:250px;">${r.whyRankedHere}</td>
        <td>
          <div style="display:flex; flex-direction:column; gap:0.25rem;">
            <button type="button" class="btn-table-action" onclick="event.stopPropagation(); loadStock('${r.symbol}'); switchDashboardTab('analysis');">Analyze</button>
            <button type="button" class="btn-table-action" onclick="event.stopPropagation(); paperTradeFromUnifiedPick('${r.symbol}');">Paper Trade</button>
          </div>
        </td>
      </tr>
    `;
  }).join('');
}

function paperTradeFromUnifiedPick(symbol) {
  const rec = (unifiedPicksResponse?.recommendations || []).find(r => r.symbol === symbol);
  if (!rec || typeof paperTrades === 'undefined') return;
  paperTrades.push({
    id: `pt-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
    symbol: rec.symbol,
    style: rec.recommendedMode.toLowerCase(),
    entryPrice: Number(rec.currentPrice),
    currentPrice: Number(rec.currentPrice),
    stopLoss: Number(rec.stopLoss),
    target1: Number(rec.target1),
    quantity: Math.max(1, Number(rec.recommendedShares || 1)),
    notes: `Top Picks #${rec.rank} (${rec.actionVerdict}, Score ${rec.unifiedScore}/100)`,
    openedAt: new Date().toISOString().split('T')[0]
  });
  saveJsonArray(PAPER_TRADES_KEY, paperTrades);
  renderPaperAndJournal();
  switchDashboardTab('paper');
}
