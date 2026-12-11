// Real-Time Dynamic Ticker & Live Candlestick Bar Streaming Engine (Kite Live / Kite Holdings + Real-Time 1m SSE)

(function () {
  let sseSource = null;
  let subscribedKey = '';
  let liveStreamEnabled = true;
  let reconnectTimer = null;
  let refreshSubTimer = null;
  let lastTickPrices = new Map(); // sym -> last price (for green/red flash detection)
  let liveTickCount = 0;
  let lastFeedMode = '';
  let is1mIntradayMode = false;
  let last1mBar = null; // { time, open, high, low, close, volume }

  function normSym(s) {
    return String(s || '').trim().toUpperCase();
  }

  function baseSym(s) {
    return normSym(s).replace(/\.(NS|BO)$/i, '');
  }

  function flashEl(el, direction) {
    if (!el || !direction) return;
    const bg = direction > 0 ? 'rgba(16, 185, 129, 0.28)' : 'rgba(239, 68, 68, 0.28)';
    el.style.transition = 'background-color 0.12s ease';
    el.style.backgroundColor = bg;
    el.style.borderRadius = '4px';
    clearTimeout(el._flashTimer);
    el._flashTimer = setTimeout(() => {
      el.style.transition = 'background-color 0.55s ease';
      el.style.backgroundColor = 'transparent';
    }, 320);
  }

  function fmtInrSigned(v, dec = 2) {
    const n = Number(v || 0);
    const abs = Math.abs(n).toLocaleString('en-IN', { minimumFractionDigits: dec, maximumFractionDigits: dec });
    return n < 0 ? `-₹${abs}` : `₹${abs}`;
  }

  function collectActiveSymbols() {
    const set = new Set(['^NSEI', '^INDIAVIX']);
    if (typeof currentSymbol === 'string' && currentSymbol.trim()) {
      set.add(normSym(currentSymbol));
    }

    // Check which dashboard panel is currently visible
    const isVisible = id => {
      const el = document.getElementById(id);
      return el && !el.hidden;
    };

    if (isVisible('portfolio-panel') && typeof portfolioPositions !== 'undefined' && Array.isArray(portfolioPositions)) {
      portfolioPositions.slice(0, 45).forEach(p => { if (p?.symbol) set.add(normSym(p.symbol)); });
    } else if (isVisible('breakouts-panel') && typeof bsLatestReport !== 'undefined' && bsLatestReport?.breakoutMomentumPicks) {
      bsLatestReport.breakoutMomentumPicks.slice(0, 22).forEach(p => { if (p?.symbol) set.add(normSym(p.symbol)); });
    } else if (isVisible('support-panel') && typeof bsLatestReport !== 'undefined' && bsLatestReport?.supportCoilPicks) {
      bsLatestReport.supportCoilPicks.slice(0, 20).forEach(p => { if (p?.symbol) set.add(normSym(p.symbol)); });
    } else if (isVisible('autotrade-panel')) {
      document.querySelectorAll('#at-open-tbody tr[data-live-sym]').forEach(tr => {
        const sym = tr.getAttribute('data-live-sym');
        if (sym) set.add(normSym(sym));
      });
    } else if (isVisible('picks-panel') && typeof unifiedPicksResponse !== 'undefined' && unifiedPicksResponse?.recommendations) {
      unifiedPicksResponse.recommendations.slice(0, 15).forEach(r => { if (r?.symbol) set.add(normSym(r.symbol)); });
    }

    return Array.from(set).slice(0, 55);
  }

  function updateHeaderFeedBadge(batch, streaming) {
    const badge = document.getElementById('global-feed-badge');
    if (!badge) return;
    badge.style.cursor = 'pointer';
    badge.onclick = toggleLiveStream;

    if (!liveStreamEnabled) {
      badge.innerHTML = '⏸ Feed: Paused (Click to Resume)';
      badge.style.borderColor = 'rgba(148,163,184,0.45)';
      badge.style.color = '#94a3b8';
      return;
    }

    const mode = batch?.feedMode || lastFeedMode || 'Live Stream';
    const ts = batch?.serverTimeIst || new Date().toLocaleTimeString('en-IN', { hour12: false });
    const kiteOn = Boolean(batch?.kiteConnected || (typeof zerodhaStatus !== 'undefined' && zerodhaStatus?.connected));
    const isRealTime = kiteOn || mode.toLowerCase().includes('live') || mode.toLowerCase().includes('real-time');

    if (streaming && isRealTime) {
      badge.innerHTML = `<span style="display:inline-block;width:7px;height:7px;border-radius:50%;background:#10b981;margin-right:5px;box-shadow:0 0 6px #10b981;"></span>LIVE · ${mode} (${ts})`;
      badge.style.borderColor = 'rgba(16,185,129,0.65)';
      badge.style.color = '#34d399';
      badge.title = `Real-time dynamic tickers & bars active (${liveTickCount} ticks received). Click to pause.`;
    } else {
      badge.innerHTML = `Feed: ${mode} (${ts})`;
      badge.style.borderColor = 'rgba(245,158,11,0.55)';
      badge.style.color = '#fbbf24';
      badge.title = 'Click to toggle live real-time ticker stream.';
    }

    // Update Kite Order Ticket latency notice dynamically!
    const latWarn = document.getElementById('zo-feed-latency-warn');
    if (latWarn) {
      if (kiteOn && streaming) {
        latWarn.style.background = 'rgba(16,185,129,0.12)';
        latWarn.style.borderColor = 'rgba(16,185,129,0.45)';
        latWarn.style.color = '#6ee7b7';
        latWarn.innerHTML = `🟢 <b>Live Dynamic Stream Active (${mode}):</b> Prices &amp; bars are streaming live as of <b>${ts} IST</b>.`;
      } else {
        latWarn.style.background = 'rgba(245,158,11,0.14)';
        latWarn.style.borderColor = 'rgba(245,158,11,0.45)';
        latWarn.style.color = '#fcd34d';
        latWarn.innerHTML = `⚠️ <b>Feed Latency Guard:</b> Quotes use Yahoo Finance when Kite is disconnected. Always use <b>LIMIT</b> orders or verify live LTP inside Kite.`;
      }
    }
  }

  function applyTickBatch(batch) {
    if (!batch || !Array.isArray(batch.ticks)) return;
    liveTickCount++;
    lastFeedMode = batch.feedMode || lastFeedMode;
    updateHeaderFeedBadge(batch, true);

    const tickBySym = new Map();
    const tickByBase = new Map();
    batch.ticks.forEach(t => {
      const s = normSym(t.symbol);
      tickBySym.set(s, t);
      tickByBase.set(baseSym(s), t);
    });

    // 1. Macro Regime Radar (NIFTY 50 & India VIX)
    const niftyTick = tickBySym.get('^NSEI');
    const vixTick = tickBySym.get('^INDIAVIX');
    if (niftyTick && niftyTick.price > 0) {
      const nameEl = document.getElementById('radar-regime-name');
      if (nameEl) {
        const prev = lastTickPrices.get('^NSEI');
        const dir = prev != null && niftyTick.price !== prev ? (niftyTick.price > prev ? 1 : -1) : 0;
        const prefix = (nameEl.textContent || '').split('[NIFTY 50:')[0].trim() || 'NIFTY 50';
        const up = Number(niftyTick.changePercent) >= 0;
        nameEl.textContent = `${prefix} [NIFTY 50: ${Number(niftyTick.price).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })} ${up ? '▲ +' : '▼ '}${Number(niftyTick.changePercent).toFixed(2)}%]`;
        if (dir !== 0) flashEl(nameEl, dir);
      }
    }
    if (vixTick && vixTick.price > 0) {
      const metricsEl = document.getElementById('radar-regime-metrics');
      if (metricsEl && metricsEl.textContent.includes('India VIX:')) {
        metricsEl.textContent = metricsEl.textContent.replace(/India VIX:\s*[0-9.\-]+/, `India VIX: ${Number(vixTick.price).toFixed(2)}`);
      }
    }

    // 2. Active Stock Hero + Live Candlestick & Volume Bar (Market Analysis)
    if (typeof currentSymbol === 'string' && currentSymbol) {
      const curTick = tickBySym.get(normSym(currentSymbol)) || tickByBase.get(baseSym(currentSymbol));
      if (curTick && curTick.price > 0) {
        const prev = lastTickPrices.get(normSym(currentSymbol));
        const dir = prev != null && curTick.price !== prev ? (curTick.price > prev ? 1 : -1) : 0;

        const priceEl = document.getElementById('stock-price');
        if (priceEl) {
          priceEl.textContent = `₹ ${Number(curTick.price).toLocaleString('en-IN', { minimumFractionDigits: 2, maximumFractionDigits: 2 })}`;
          if (dir !== 0) flashEl(priceEl, dir);
        }
        const chgEl = document.getElementById('stock-change');
        if (chgEl) {
          const isUp = Number(curTick.change) >= 0;
          chgEl.textContent = `${isUp ? '▲ +' : '▼ '}${Number(curTick.change).toFixed(2)} (${isUp ? '+' : ''}${Number(curTick.changePercent).toFixed(2)}%)`;
          chgEl.className = `stock-change ${isUp ? 'pos' : 'neg'}`;
        }

        // Update Lightweight Charts live candlestick & volume bar in real time!
        updateLiveChartBar(curTick);
      }
    }

    // 3. My Portfolio & Risk Live Prices + Dynamic Unrealized P&L Recalculation
    if (typeof portfolioPositions !== 'undefined' && Array.isArray(portfolioPositions) && portfolioPositions.length > 0) {
      const portPanel = document.getElementById('portfolio-panel');
      let anyPortUpdate = false;
      let totalCurrentVal = 0;
      let totalUnrealPnl = 0;
      let pricedCnt = 0;

      portfolioPositions.forEach(pos => {
        const t = tickBySym.get(normSym(pos.symbol)) || tickByBase.get(baseSym(pos.symbol));
        const q = typeof portfolioQuotes !== 'undefined' ? portfolioQuotes.get(pos.id) : null;
        const adv = typeof portfolioAdviceMap !== 'undefined' ? portfolioAdviceMap.get(pos.id) : null;

        let livePx = null;
        if (t && t.price > 0) {
          livePx = Number(t.price);
          anyPortUpdate = true;
          if (q) { q.currentPrice = livePx; q.dayHigh = Math.max(Number(q.dayHigh || 0), Number(t.high || livePx)); }
          if (adv && adv.dataAvailable) adv.currentPrice = livePx;
          if (livePx > Number(pos.highestPriceSeen || 0)) pos.highestPriceSeen = livePx;

          // Patch DOM cells cleanly without rebuilding the whole table!
          if (portPanel && !portPanel.hidden) {
            const pxCell = document.querySelector(`#portfolio-tbody [data-live-port-price="${CSS.escape(pos.id)}"]`);
            const pnlCell = document.querySelector(`#portfolio-tbody [data-live-port-pnl="${CSS.escape(pos.id)}"]`);
            const srcCell = document.querySelector(`#portfolio-tbody [data-live-port-src="${CSS.escape(pos.id)}"]`);
            const prev = lastTickPrices.get(normSym(pos.symbol));
            const dir = prev != null && livePx !== prev ? (livePx > prev ? 1 : -1) : 0;

            if (pxCell) {
              pxCell.textContent = fmtInrSigned(livePx, 2);
              if (dir !== 0) flashEl(pxCell, dir);
            }
            if (srcCell && t.source) {
              srcCell.textContent = `High: ${fmtInrSigned(Math.max(Number(pos.highestPriceSeen || 0), livePx), 2)} · ${t.source} (${t.timestampIst})`;
            }
            if (pnlCell) {
              const pnl = (livePx - Number(pos.buyPrice)) * Number(pos.quantity);
              const pct = Number(pos.buyPrice) > 0 ? ((livePx - Number(pos.buyPrice)) / Number(pos.buyPrice)) * 100 : 0;
              pnlCell.textContent = `${pnl >= 0 ? '+' : ''}${fmtInrSigned(pnl, 2)} (${pct >= 0 ? '+' : ''}${pct.toFixed(2)}%)`;
              pnlCell.className = pnl >= 0 ? 'portfolio-positive' : 'portfolio-negative';
              if (dir !== 0) flashEl(pnlCell, dir);
            }
          }
        } else if (q && Number(q.currentPrice) > 0) {
          livePx = Number(q.currentPrice);
        } else if (adv && adv.dataAvailable && Number(adv.currentPrice) > 0) {
          livePx = Number(adv.currentPrice);
        }

        if (livePx !== null) {
          pricedCnt++;
          totalCurrentVal += livePx * Number(pos.quantity);
          totalUnrealPnl += (livePx - Number(pos.buyPrice)) * Number(pos.quantity);
        }
      });

      if (anyPortUpdate && pricedCnt > 0 && portPanel && !portPanel.hidden) {
        const curEl = document.getElementById('portfolio-current-value');
        const pnlEl = document.getElementById('portfolio-pnl');
        if (curEl) curEl.textContent = fmtInrSigned(totalCurrentVal, 2);
        if (pnlEl) {
          pnlEl.textContent = fmtInrSigned(totalUnrealPnl, 2);
          pnlEl.classList.toggle('portfolio-positive', totalUnrealPnl >= 0);
          pnlEl.classList.toggle('portfolio-negative', totalUnrealPnl < 0);
        }
      }
    }

    // 4. Breakout Momentum & Support Zone Coils Live Row Patching
    ['bo-screener-tbody', 'sup-screener-tbody'].forEach(tbodyId => {
      const tb = document.getElementById(tbodyId);
      if (!tb) return;
      tb.querySelectorAll('tr[data-live-sym]').forEach(tr => {
        const sym = normSym(tr.getAttribute('data-live-sym'));
        const t = tickBySym.get(sym) || tickByBase.get(baseSym(sym));
        if (!t || !(t.price > 0)) return;
        const prev = lastTickPrices.get(sym);
        const dir = prev != null && t.price !== prev ? (t.price > prev ? 1 : -1) : 0;

        const pxEl = tr.querySelector('[data-live-px]');
        const chgEl = tr.querySelector('[data-live-chg]');
        const srcEl = tr.querySelector('[data-live-src]');
        if (pxEl) {
          pxEl.textContent = `₹${Number(t.price).toFixed(2)}`;
          if (dir !== 0) flashEl(pxEl, dir);
        }
        if (chgEl) {
          const pct = Number(t.changePercent || 0);
          chgEl.textContent = `${pct >= 0 ? '+' : ''}${pct.toFixed(2)}% today`;
          chgEl.className = pct >= 0 ? 'portfolio-positive' : 'portfolio-negative';
        }
        if (srcEl) {
          srcEl.textContent = `[${t.source}]`;
        }
      });
    });

    // 5. AutoTrade Open Positions Live Row Patching
    const atBody = document.getElementById('at-open-tbody');
    if (atBody) {
      atBody.querySelectorAll('tr[data-live-sym]').forEach(tr => {
        const sym = normSym(tr.getAttribute('data-live-sym'));
        const t = tickBySym.get(sym) || tickByBase.get(baseSym(sym));
        if (!t || !(t.price > 0)) return;
        const entry = Number(tr.getAttribute('data-entry-px') || 0);
        const qty = Number(tr.getAttribute('data-qty') || 0);
        const prev = lastTickPrices.get(sym);
        const dir = prev != null && t.price !== prev ? (t.price > prev ? 1 : -1) : 0;

        const pxEl = tr.querySelector('[data-live-px]');
        const retEl = tr.querySelector('[data-live-ret]');
        const pnlEl = tr.querySelector('[data-live-pnl]');
        if (pxEl) { pxEl.textContent = `₹${Number(t.price).toFixed(2)}`; if (dir !== 0) flashEl(pxEl, dir); }
        if (entry > 0 && qty > 0) {
          const gross = ((t.price - entry) / entry) * 100;
          const net = gross - 0.38;
          const netPnl = (entry * qty) * (net / 100);
          if (retEl) {
            retEl.textContent = `${net >= 0 ? '+' : ''}${net.toFixed(2)}%`;
            retEl.parentElement.className = net >= 0 ? 'portfolio-positive' : 'portfolio-negative';
          }
          if (pnlEl) {
            pnlEl.textContent = fmtInrSigned(netPnl, 0);
            pnlEl.parentElement.className = netPnl >= 0 ? 'portfolio-positive' : 'portfolio-negative';
          }
        }
      });
    }

    // Record latest prices for next flash diff
    batch.ticks.forEach(t => {
      if (t.price > 0) lastTickPrices.set(normSym(t.symbol), Number(t.price));
    });
  }

  function updateLiveChartBar(tick) {
    if (typeof candleSeries === 'undefined' || !candleSeries) return;
    const px = Number(tick.price || 0);
    if (!(px > 0)) return;

    try {
      if (is1mIntradayMode && last1mBar) {
        // Real-time 1-minute bar update (rolls cleanly to a new minute bar every 60s!)
        const istOffsetSec = 19800;
        const minuteBucket = Math.floor((Number(tick.unixTimeSeconds || Math.floor(Date.now() / 1000)) + istOffsetSec) / 60) * 60;
        if (minuteBucket > last1mBar.time) {
          last1mBar = { time: minuteBucket, open: px, high: px, low: px, close: px, volume: 0 };
        } else {
          last1mBar.close = px;
          last1mBar.high = Math.max(last1mBar.high, px);
          last1mBar.low = Math.min(last1mBar.low, px);
        }
        candleSeries.update({
          time: last1mBar.time,
          open: last1mBar.open,
          high: last1mBar.high,
          low: last1mBar.low,
          close: last1mBar.close
        });
        if (typeof volumeSeries !== 'undefined' && volumeSeries) {
          volumeSeries.update({
            time: last1mBar.time,
            value: last1mBar.volume || 1,
            color: last1mBar.close >= last1mBar.open ? 'rgba(16, 185, 129, 0.55)' : 'rgba(239, 68, 68, 0.55)'
          });
        }
        return;
      }

      // Daily chart (3M / 6M / 1Y / 2Y): live-update today's rightmost daily candlestick & volume bar!
      const prevBar = window.liveLastCandle;
      const barDate = tick.barDate || (prevBar ? prevBar.time : null);
      if (!barDate) return;
      // Never pass an older bar date than the last plotted candle (Lightweight Charts requires time >= lastTime)
      if (prevBar && prevBar.time && barDate < prevBar.time) return;

      const sameDay = prevBar && prevBar.time === barDate;
      const openPx = sameDay ? Number(prevBar.open) : Number(tick.open || px);
      const highPx = sameDay ? Math.max(Number(prevBar.high), Number(tick.high || px), px) : Math.max(openPx, Number(tick.high || px), px);
      const lowPx = sameDay ? Math.min(Number(prevBar.low), Number(tick.low || px), px) : Math.min(openPx, Number(tick.low || px), px);
      const vol = Math.max(sameDay ? Number(prevBar.volume || 0) : 0, Number(tick.volume || 0));

      const updated = { time: barDate, open: openPx, high: highPx, low: lowPx, close: px };
      window.liveLastCandle = { ...updated, volume: vol };
      candleSeries.update(updated);
      if (typeof volumeSeries !== 'undefined' && volumeSeries && vol > 0) {
        volumeSeries.update({
          time: barDate,
          value: vol,
          color: px >= openPx ? 'rgba(16, 185, 129, 0.55)' : 'rgba(239, 68, 68, 0.55)'
        });
      }
    } catch (err) {
      console.debug('Live chart bar update note:', err);
    }
  }

  async function loadLive1mIntradayChart(btnEl) {
    if (typeof currentSymbol !== 'string' || !currentSymbol) return;
    is1mIntradayMode = true;
    document.querySelectorAll('.tf-btn').forEach(b => b.classList.remove('active'));
    if (btnEl) btnEl.classList.add('active');

    const titleEl = document.getElementById('chart-title-text');
    if (titleEl) titleEl.textContent = `⚡ Live 1-Minute Real-Time Candlestick & Volume (${currentSymbol})`;

    try {
      const res = await fetch(`/api/live/intraday/${encodeURIComponent(currentSymbol)}`, { cache: 'no-store' });
      if (!res.ok) return;
      const data = await res.json();
      const bars = data.bars || [];
      if (bars.length === 0 || typeof candleSeries === 'undefined' || !candleSeries) return;

      if (typeof chart !== 'undefined' && chart) {
        chart.applyOptions({ timeScale: { timeVisible: true, secondsVisible: false } });
      }
      const cData = bars.map(b => ({ time: b.time, open: Number(b.open), high: Number(b.high), low: Number(b.low), close: Number(b.close) }));
      const vData = bars.map(b => ({
        time: b.time,
        value: Number(b.volume || 0),
        color: Number(b.close) >= Number(b.open) ? 'rgba(16, 185, 129, 0.5)' : 'rgba(239, 68, 68, 0.5)'
      }));
      candleSeries.setData(cData);
      if (typeof volumeSeries !== 'undefined' && volumeSeries) volumeSeries.setData(vData);
      if (typeof ema20Series !== 'undefined' && ema20Series) ema20Series.setData([]);
      if (typeof ema50Series !== 'undefined' && ema50Series) ema50Series.setData([]);
      if (typeof ema200Series !== 'undefined' && ema200Series) ema200Series.setData([]);
      if (typeof vwap20Series !== 'undefined' && vwap20Series) vwap20Series.setData([]);
      if (typeof chart !== 'undefined' && chart) chart.timeScale().fitContent();

      last1mBar = { ...cData[cData.length - 1], volume: vData[vData.length - 1].value };
      syncLiveSubscription(true);
    } catch (err) {
      console.debug('1m live intraday chart error:', err);
    }
  }

  function exit1mIntradayMode() {
    if (!is1mIntradayMode) return;
    is1mIntradayMode = false;
    last1mBar = null;
    if (typeof chart !== 'undefined' && chart) {
      chart.applyOptions({ timeScale: { timeVisible: false } });
    }
    const titleEl = document.getElementById('chart-title-text');
    if (titleEl) titleEl.textContent = 'Daily Candlestick & Volume Chart';
  }

  function stopStream() {
    if (sseSource) {
      try { sseSource.close(); } catch {}
      sseSource = null;
    }
    subscribedKey = '';
    clearTimeout(reconnectTimer);
  }

  function syncLiveSubscription(forceReconnect = false) {
    if (!liveStreamEnabled) {
      stopStream();
      updateHeaderFeedBadge(null, false);
      return;
    }

    const syms = collectActiveSymbols();
    const nextKey = syms.join(',');
    if (!forceReconnect && sseSource && nextKey === subscribedKey && sseSource.readyState !== 2) {
      return;
    }

    stopStream();
    subscribedKey = nextKey;
    if (!nextKey) return;

    const url = `/api/live/stream?symbols=${encodeURIComponent(nextKey)}`;
    const es = new EventSource(url);
    sseSource = es;

    es.addEventListener('tick', evt => {
      try {
        const batch = JSON.parse(evt.data);
        applyTickBatch(batch);
      } catch (err) {
        console.debug('Live tick parse error:', err);
      }
    });

    es.onerror = () => {
      if (sseSource !== es) return;
      stopStream();
      if (liveStreamEnabled) {
        reconnectTimer = setTimeout(() => syncLiveSubscription(true), 4000);
      }
    };
  }

  function scheduleSubSync() {
    clearTimeout(refreshSubTimer);
    refreshSubTimer = setTimeout(() => syncLiveSubscription(false), 450);
  }

  function toggleLiveStream() {
    liveStreamEnabled = !liveStreamEnabled;
    if (liveStreamEnabled) {
      syncLiveSubscription(true);
    } else {
      stopStream();
      updateHeaderFeedBadge(null, false);
    }
  }

  // Expose clean hooks globally
  window.syncLiveMarketStream = scheduleSubSync;
  window.toggleLiveMarketStream = toggleLiveStream;
  window.loadLive1mIntradayChart = loadLive1mIntradayChart;
  window.exit1mIntradayMode = exit1mIntradayMode;

  // Auto-start when DOM loads (runs automatically when Kite is connected OR during live market hours!)
  document.addEventListener('DOMContentLoaded', () => {
    setTimeout(() => syncLiveSubscription(true), 1200);
  });

  // Immediately boost/reconnect live stream when Kite OAuth completes!
  window.addEventListener('message', evt => {
    if (evt?.data?.type === 'zerodha-connected') {
      liveStreamEnabled = true;
      setTimeout(() => syncLiveSubscription(true), 600);
    }
  });
})();
