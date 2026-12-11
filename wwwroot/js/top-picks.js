// Today's Top Picks — Unified Buy Conviction Rankings Controller

let unifiedPicksResponse = null;
let picksPollTimer = null;

async function loadUnifiedTopPicks(forceRefresh = false) {
  if (picksPollTimer) {
    clearTimeout(picksPollTimer);
    picksPollTimer = null;
  }

  const refreshBtn = document.getElementById('picks-refresh-btn');
  if (refreshBtn && forceRefresh) {
    refreshBtn.disabled = true;
    refreshBtn.textContent = 'Refreshing...';
  }

  const cfg = typeof getRiskSettings === 'function'
    ? getRiskSettings()
    : { capital: 500000, riskPerTradePercent: 1.0 };

  try {
    const url = `/api/recommendations/today?regime=${encodeURIComponent(currentMarketRegime)}&capital=${cfg.capital}&riskPct=${cfg.riskPerTradePercent}&refresh=${forceRefresh ? 'true' : 'false'}&_t=${Date.now()}`;
    const res = await fetch(url, { cache: 'no-store' });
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
      const updatedStr = new Date().toLocaleTimeString('en-IN', { hour: '2-digit', minute: '2-digit', second: '2-digit' });
      const wReg = Number(window.currentRegimeWReg ?? 1.0);
      elBanner.textContent = `${data.regimeDisplayName || data.marketRegime} · Sizing w_reg=${wReg.toFixed(2)} (${Math.round(wReg * 100)}% risk) · ${data.totalScannedStocks} stocks scored · ${data.evolutionSummary || ''} · Refreshed ${updatedStr}`;
    }

    renderUnifiedTopPicks();

    if (data.isScanning) {
      picksPollTimer = setTimeout(() => loadUnifiedTopPicks(false), 3500);
    }
  } catch (err) {
    console.error('Unified Top Picks error:', err);
  } finally {
    if (refreshBtn) {
      refreshBtn.disabled = false;
      refreshBtn.textContent = 'Refresh Rankings';
    }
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
    if (filter === 'early-sm' && !(r.isEarlySmartMoneyEntry || ((r.smartMoneyPhase === 'Initial Buying' || r.smartMoneyPhase === 'Active Accumulation' || r.smartMoneyPhase === 'Breakout After Accumulation') && r.smartMoneyDistributionRisk === 'Low'))) return false;
    if (filter === 'macd-sustained' && !(r.macdCrossoverState === 'Bullish Crossover' && r.macdSustainabilityVerdict === 'Likely to Sustain')) return false;
    if (filter === 'safe-no-trap' && (r.isTrapFlagged || (r.actionVerdict !== '🔥 TOP BUY TODAY' && r.actionVerdict !== '✅ STRONG CANDIDATE'))) return false;
    if (filter === 'evo-approved' && !r.backtestedAlgoApproved) return false;
    if (filter === 'good-news' && r.newsSentimentRating !== 'Good News' && r.newsSentimentRating !== 'Extremely Good News') return false;
    if (filter === 'strong-fin' && r.financialsRating !== 'Excellent' && r.financialsRating !== 'Good') return false;
    if (filter === 'wait' && r.actionVerdict !== '👀 WAIT PULLBACK') return false;
    if (query) {
      const hay = `${r.symbol} ${r.companyName} ${r.sector}`.toUpperCase();
      if (!hay.includes(query)) return false;
    }
    return true;
  });

  if (rows.length === 0) {
    tbody.innerHTML = '<tr><td colspan="14" class="portfolio-empty">No stocks match this filter right now. Try switching the filter to "All 501 Ranked Stocks" or "Wait Pullback Only".</td></tr>';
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
    const newsRating = r.newsSentimentRating || 'Not Scanned';
    const newsClass = typeof getNewsBadgeClass === 'function' ? getNewsBadgeClass(newsRating) : 'hold';
    const finRating = r.financialsRating || 'Not Scanned';
    const finClass = typeof getFinancialsBadgeClass === 'function' ? getFinancialsBadgeClass(finRating) : 'hold';
    const gemOverall = r.geminiOverallRating || '';
    const gemClass = typeof getGeminiVerdictBadgeClass === 'function' ? getGeminiVerdictBadgeClass(gemOverall) : 'hold';
    const isPos = Number(r.changePercent) >= 0;

    const bestEntry = Number(r.suggestedBestEntry || r.idealEntry || r.currentPrice || 0);
    const ltp = Number(r.currentPrice || 0);
    const entryDiffPct = bestEntry > 0 && ltp > 0 ? ((bestEntry - ltp) / ltp) * 100 : 0;
    const entryDiffLabel = Math.abs(entryDiffPct) < 0.35
      ? 'In Buy Zone'
      : entryDiffPct < 0
        ? `${entryDiffPct.toFixed(1)}% Pullback`
        : `+${entryDiffPct.toFixed(1)}% Reclaim`;
    const entryDiffColor = Math.abs(entryDiffPct) < 0.35
      ? 'var(--bullish)'
      : entryDiffPct < 0
        ? '#38bdf8'
        : 'var(--accent-amber)';

    const macdState = r.macdCrossoverState || '';
    const macdVerdict = r.macdSustainabilityVerdict || '';
    let macdMini = '';
    if (macdState === 'Bullish Crossover') {
      const mColor = macdVerdict === 'Likely to Sustain' ? 'var(--bullish)' : macdVerdict === 'Likely Temporary' ? 'var(--bearish)' : 'var(--accent-amber)';
      macdMini = `<span style="color:${mColor}; font-weight:700;">MACD ▲ ${macdVerdict === 'Likely to Sustain' ? 'Sustain' : macdVerdict === 'Likely Temporary' ? 'Temp' : 'Confirm'} (${r.macdSustainabilityScore || 0}%)</span>`;
    } else if (macdState === 'Bearish Crossover') {
      macdMini = `<span style="color:var(--bearish); font-weight:700;">MACD ▼ Bearish</span>`;
    }

    const trapRisk = r.trapRisk || 'Safe Entry Zone';
    const trapColor = r.isTrapFlagged ? 'var(--bearish)' : trapRisk === 'Safe Entry Zone' ? 'var(--bullish)' : 'var(--accent-amber)';
    const adxText = r.adx14 != null ? `ADX ${Number(r.adx14).toFixed(0)}` : '';
    const obvText = r.obvTrend && r.obvTrend !== 'Neutral' ? r.obvTrend : '';
    const smPhase = r.smartMoneyPhase || 'Neutral';
    const smColor = r.smartMoneyDistributionRisk === 'High' || smPhase === 'Distribution'
      ? 'var(--bearish)'
      : r.isEarlySmartMoneyEntry || smPhase === 'Initial Buying' || smPhase === 'Active Accumulation' || smPhase === 'Breakout After Accumulation'
        ? '#38bdf8'
        : 'var(--text-dim)';
    const smLine = smPhase !== 'Neutral'
      ? `<div style="font-size:0.65rem; margin-top:2px; color:${smColor}; font-weight:700;">🏦 ${r.isEarlySmartMoneyEntry ? 'Early ' : ''}${smPhase}${r.smartMoneyRemainingDays > 0 ? ` · Day ${r.smartMoneyAgeDays} (~${Number(r.smartMoneyRemainingDays).toFixed(1)}d left)` : ''} · ${r.smartMoneySustainedTrendProbPct || 0}% Sust</div>`
      : '';

    return `
      <tr onclick="loadStock('${r.symbol}'); switchDashboardTab('analysis');">
        <td><b>#${r.rank}</b></td>
        <td>
          <div class="tbl-symbol">${r.displayName} <span class="badge-mini">${r.category}</span></div>
          <div class="tbl-name">${r.companyName} · ${r.sector} (${r.sectorRating})</div>
          <div style="font-size:0.7rem; color:${isPos ? 'var(--bullish)' : 'var(--bearish)'};">LTP ₹${ltp.toLocaleString('en-IN', { minimumFractionDigits: 2 })} (${isPos ? '+' : ''}${Number(r.changePercent).toFixed(2)}%)</div>
        </td>
        <td>
          <span class="tbl-badge ${verdictClass}">${r.actionVerdict}</span>
          ${(() => {
            const cap = window.overCapPortfolioSectors?.get(String(r.sector || '').toLowerCase());
            return cap ? `<div style="margin-top:3px;"><span class="badge-mini" style="border-color:#ef4444; color:#f87171;">🚫 SECTOR CAP (${cap.sector} ${cap.pct}%)</span></div>` : '';
          })()}
        </td>
        <td>
          <div style="font-size:1rem; font-weight:800; color:${r.unifiedScore >= 70 ? 'var(--bullish)' : r.unifiedScore >= 56 ? '#38bdf8' : 'var(--text-muted)'};">${r.unifiedScore}</div>
          <div style="font-size:0.65rem; color:var(--text-dim);">/ 100</div>
          <div style="font-size:0.66rem; font-family:monospace; color:#38bdf8; font-weight:700;">E[R] ${(() => { const p = Math.min(0.75, Math.max(0.30, Number(r.unseenProbabilityPct || 52) / 100)); const rr = Math.min(3.0, Math.max(1.0, Number(r.riskRewardRatio || 1.5))); const ev = (p * rr - (1 - p) - 0.08) * Number(window.currentRegimeWReg ?? 1.0); return `${ev >= 0 ? '+' : ''}${ev.toFixed(2)}R`; })()}</div>
        </td>
        <td>
          <div><b>${r.recommendedMode}</b> · ${r.technicalQualityScore}/100</div>
          <div style="font-size:0.68rem; color:var(--text-muted);">MTF ${r.mtfAlignedCount}/${r.mtfTotalCount}${adxText ? ` · ${adxText}` : ''}${obvText ? ` · ${obvText}` : ''}</div>
          <div style="font-size:0.66rem; margin-top:2px; color:${trapColor}; font-weight:700;">${r.isTrapFlagged ? '⚠ ' : '🛡 '}${trapRisk}${macdMini ? ' · ' + macdMini : ''}</div>
          ${smLine}
        </td>
        <td title="${typeof escapeHtmlAttr === 'function' ? escapeHtmlAttr(r.bestEntryReason || '') : ''}">
          <div><b style="color:#38bdf8;">Best: ₹${bestEntry.toFixed(1)}</b> <span style="font-size:0.66rem; font-weight:700; color:${entryDiffColor};">(${entryDiffLabel})</span></div>
          <div style="font-size:0.66rem; color:var(--text-dim);">Zone ₹${Number(r.entryRangeMin).toFixed(1)}–${Number(r.entryRangeMax).toFixed(1)}</div>
          <div style="font-size:0.66rem; color:${r.isExtendedAboveNoChase ? 'var(--bearish)' : '#fbbf24'};">No-Chase: ₹${Number(r.noChasePrice).toFixed(1)}${r.isExtendedAboveNoChase ? ' (EXTENDED)' : ''}</div>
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
        <td title="${typeof escapeHtmlAttr === 'function' ? escapeHtmlAttr(r.newsHeadlineSnippet || '') : ''}">
          <span class="tbl-badge ${newsClass}">${newsRating}</span>
          ${r.isNewsTrending ? '<div style="font-size:0.65rem; color:#fbbf24; font-weight:700; margin-top:2px;">🔥 Trending</div>' : ''}
          ${newsRating !== 'Not Scanned' ? `<div style="font-size:0.64rem; color:var(--text-dim); margin-top:2px;">Score ${r.newsSentimentScore >= 0 ? '+' : ''}${r.newsSentimentScore}</div>` : ''}
        </td>
        <td title="${typeof escapeHtmlAttr === 'function' ? escapeHtmlAttr(r.financialsSummary || '') : ''}">
          <span class="tbl-badge ${finClass}">${finRating}</span>
          ${finRating !== 'Not Scanned' && finRating !== 'Unavailable' ? `<div style="font-size:0.64rem; color:var(--text-dim); margin-top:2px;">${r.financialsScore}/100</div>` : ''}
        </td>
        <td title="${typeof escapeHtmlAttr === 'function' ? escapeHtmlAttr(r.geminiSummary || 'Click Gemini Analysis to run an on-demand Gemini AI evaluation') : ''}">
          ${gemOverall
            ? `<span class="tbl-badge ${gemClass}">✨ ${gemOverall}</span><div style="font-size:0.64rem; color:var(--text-dim); margin-top:2px;">Sw: ${r.geminiSwingRating || '--'} · Pos: ${r.geminiPositionalRating || '--'}</div>`
            : `<button type="button" class="btn-table-action" style="white-space:nowrap;" onclick="event.stopPropagation(); runExplicitGeminiAnalysisForSymbol('${r.symbol}', this)">✨ Gemini Analysis</button>`}
        </td>
        <td style="font-size:0.71rem; color:#cbd5e1; max-width:250px;">${r.whyRankedHere}</td>
        <td>
          <div style="display:flex; flex-direction:column; gap:0.25rem;">
            <button type="button" class="btn-table-action" onclick="event.stopPropagation(); loadStock('${r.symbol}'); switchDashboardTab('analysis');">Analyze</button>
            <button type="button" class="btn-table-action" style="color:#34d399; border-color:rgba(16,185,129,0.45);" onclick="event.stopPropagation(); if (typeof openZerodhaBuyFromTopPick === 'function') openZerodhaBuyFromTopPick('${r.symbol}');">🟢 Buy (Kite)</button>
            ${typeof renderQuickAddPositionButton === 'function' ? renderQuickAddPositionButton(r.symbol, r.currentPrice, r.companyName || r.displayName, r.sector) : ''}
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
