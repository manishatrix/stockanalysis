// Zerodha Kite Connect v3 Frontend Controller (Free Personal Tier: Orders, OCO GTT, Holdings & Margins)

let zerodhaStatus = null;
let zerodhaAccountData = null;
let zerodhaTicketContext = null;

document.addEventListener('DOMContentLoaded', () => {
  loadZerodhaStatus();
});

window.addEventListener('message', event => {
  if (event?.data?.type === 'zerodha-connected') {
    loadZerodhaStatus().then(() => {
      loadZerodhaAccountOverview();
    });
  }
});

async function loadZerodhaStatus() {
  try {
    const res = await fetch('/api/zerodha/status', { cache: 'no-store' });
    if (!res.ok) return null;
    const data = await res.json();
    zerodhaStatus = data;
    updateZerodhaHeaderAndModal(data);
    return data;
  } catch (err) {
    console.debug('Could not load Zerodha status:', err);
    return null;
  }
}

function updateZerodhaHeaderAndModal(s) {
  if (!s) return;
  const headerBtn = document.getElementById('btn-zerodha-broker');
  if (headerBtn) {
    if (s.connected) {
      headerBtn.textContent = s.dryRunMode ? '🟠 Kite: DRY-RUN' : '🟢 Kite: LIVE';
      headerBtn.style.borderColor = s.dryRunMode ? '#f59e0b' : '#10b981';
      headerBtn.style.color = s.dryRunMode ? '#fbbf24' : '#34d399';
      headerBtn.title = `Connected as ${s.userName || s.userId} (${s.sessionDateIst}) · Mode: ${s.dryRunMode ? 'Dry-Run Simulation' : 'LIVE Real Money'}`;
    } else if (s.configured) {
      headerBtn.textContent = s.sessionExpired ? '🟠 Kite: Re-Login' : '🟠 Kite: Login';
      headerBtn.style.borderColor = '#f59e0b';
      headerBtn.style.color = '#fbbf24';
      headerBtn.title = 'Click to login with Zerodha Kite for today\'s session';
    } else {
      headerBtn.textContent = '🟠 Connect Zerodha';
      headerBtn.style.borderColor = '#475569';
      headerBtn.style.color = '#cbd5e1';
      headerBtn.title = 'Connect Zerodha Kite Free Personal Tier for orders, GTTs & holdings sync';
    }
  }

  const redirectEl = document.getElementById('zerodha-redirect-url');
  if (redirectEl && s.redirectUrl) redirectEl.textContent = s.redirectUrl;

  const keyHint = document.getElementById('zerodha-key-hint');
  if (keyHint) {
    keyHint.textContent = s.configured ? `Saved key: ${s.apiKeyMasked}` : 'Not configured yet';
  }

  const maxOrderInput = document.getElementById('zerodha-max-order-input');
  if (maxOrderInput && s.maxOrderValueInr) maxOrderInput.value = String(s.maxOrderValueInr);

  const dryRunChk = document.getElementById('zerodha-dryrun-toggle');
  if (dryRunChk) dryRunChk.checked = Boolean(s.dryRunMode);

  const autoGttChk = document.getElementById('zerodha-autogtt-toggle');
  if (autoGttChk) autoGttChk.checked = Boolean(s.autoPlaceGttOnBuy);

  const statusBanner = document.getElementById('zerodha-status-msg');
  if (statusBanner) {
    if (s.connected) {
      statusBanner.textContent = `✓ Connected as ${s.userName || s.userId} (${s.sessionDateIst}) · Mode: ${s.dryRunMode ? 'DRY-RUN SIMULATION (safe)' : 'LIVE REAL MONEY'} · Max Order Cap: ₹${Number(s.maxOrderValueInr || 100000).toLocaleString('en-IN')}.`;
      statusBanner.style.color = s.dryRunMode ? '#fbbf24' : '#34d399';
    } else if (s.sessionExpired) {
      statusBanner.textContent = `Session from ${s.sessionDateIst} expired. Click "🔑 Login with Zerodha Kite" below for today's session.`;
      statusBanner.style.color = '#fbbf24';
    } else if (s.configured) {
      statusBanner.textContent = `API credentials saved (${s.apiKeyMasked}). Click "🔑 Login with Zerodha Kite" to start today's session.`;
      statusBanner.style.color = '#38bdf8';
    } else {
      statusBanner.textContent = 'Paste your free Zerodha Kite Personal Tier API Key & Secret from developers.kite.trade.';
      statusBanner.style.color = 'var(--text-muted)';
    }
  }

  const loginBtn = document.getElementById('zerodha-login-btn');
  if (loginBtn) {
    loginBtn.disabled = !s.configured || !s.loginUrl;
  }
  const disconnectBtn = document.getElementById('zerodha-disconnect-btn');
  if (disconnectBtn) {
    disconnectBtn.hidden = !s.connected && !s.sessionExpired;
  }
  const accountSec = document.getElementById('zerodha-account-section');
  if (accountSec) {
    accountSec.hidden = !s.connected;
  }
  if (s.connected && typeof window.syncLiveMarketStream === 'function') {
    window.syncLiveMarketStream();
  }
}

async function openZerodhaModal() {
  const modal = document.getElementById('zerodha-settings-overlay');
  if (modal) modal.hidden = false;
  if (typeof syncBodyModalLock === 'function') syncBodyModalLock();
  const s = await loadZerodhaStatus();
  if (s?.connected) {
    loadZerodhaAccountOverview();
  }
}

function closeZerodhaModal() {
  const modal = document.getElementById('zerodha-settings-overlay');
  if (modal) modal.hidden = true;
  if (typeof syncBodyModalLock === 'function') syncBodyModalLock();
}

function copyZerodhaRedirectUrl() {
  const txt = document.getElementById('zerodha-redirect-url')?.textContent || '';
  if (!txt) return;
  navigator.clipboard?.writeText(txt).catch(() => {});
  const btn = document.getElementById('zerodha-copy-redirect-btn');
  if (btn) {
    btn.textContent = '✓ Copied';
    setTimeout(() => { btn.textContent = 'Copy'; }, 1400);
  }
}

async function saveZerodhaSettings(event) {
  event.preventDefault();
  const apiKey = (document.getElementById('zerodha-api-key-input')?.value || '').trim();
  const apiSecret = (document.getElementById('zerodha-api-secret-input')?.value || '').trim();
  const maxOrder = Number(document.getElementById('zerodha-max-order-input')?.value || 100000);
  const dryRunMode = Boolean(document.getElementById('zerodha-dryrun-toggle')?.checked);
  const autoPlaceGttOnBuy = Boolean(document.getElementById('zerodha-autogtt-toggle')?.checked);
  const saveBtn = document.getElementById('zerodha-save-btn');
  const msgEl = document.getElementById('zerodha-status-msg');

  const payload = {
    dryRunMode,
    maxOrderValueInr: Math.max(1000, maxOrder),
    autoPlaceGttOnBuy
  };
  if (apiKey) payload.apiKey = apiKey;
  if (apiSecret) payload.apiSecret = apiSecret;

  if (saveBtn) { saveBtn.disabled = true; saveBtn.textContent = 'Saving...'; }
  try {
    const res = await fetch('/api/zerodha/config', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    const data = await res.json();
    if (!res.ok) throw new Error(data.error || `Save failed (${res.status}).`);
    zerodhaStatus = data;
    if (document.getElementById('zerodha-api-key-input')) document.getElementById('zerodha-api-key-input').value = '';
    if (document.getElementById('zerodha-api-secret-input')) document.getElementById('zerodha-api-secret-input').value = '';
    updateZerodhaHeaderAndModal(data);
    if (msgEl) {
      msgEl.textContent = `✓ Zerodha settings saved locally (${data.dryRunMode ? 'Dry-Run Mode ON' : 'LIVE Trading Mode ON'} · Max Cap ₹${Number(data.maxOrderValueInr).toLocaleString('en-IN')}).`;
    }
  } catch (err) {
    if (msgEl) { msgEl.textContent = `Error: ${err.message}`; msgEl.style.color = '#f87171'; }
  } finally {
    if (saveBtn) { saveBtn.disabled = false; saveBtn.textContent = 'Save Zerodha Settings'; }
  }
}

function launchZerodhaOAuthLogin() {
  if (!zerodhaStatus?.loginUrl) {
    alert('Save your Zerodha API Key & Secret first.');
    return;
  }
  const popup = window.open(zerodhaStatus.loginUrl, 'zerodhaKiteLogin', 'width=560,height=720');
  if (!popup) {
    window.location.href = zerodhaStatus.loginUrl;
  }
}

async function disconnectZerodhaSession() {
  try {
    const res = await fetch('/api/zerodha/disconnect', { method: 'POST' });
    if (res.ok) {
      zerodhaStatus = await res.json();
      zerodhaAccountData = null;
      updateZerodhaHeaderAndModal(zerodhaStatus);
    }
  } catch (err) {
    console.error('Zerodha disconnect failed:', err);
  }
}

async function loadZerodhaAccountOverview() {
  const cashEl = document.getElementById('zk-avail-cash');
  const holdCountEl = document.getElementById('zk-holdings-count');
  const gttCountEl = document.getElementById('zk-gtts-count');
  const ordersEl = document.getElementById('zk-recent-orders');
  const errEl = document.getElementById('zk-account-error');

  if (errEl) { errEl.hidden = true; errEl.textContent = ''; }
  try {
    const res = await fetch('/api/zerodha/account', { cache: 'no-store' });
    if (!res.ok) throw new Error(`Account fetch failed (${res.status})`);
    const data = await res.json();
    zerodhaAccountData = data;

    if (cashEl) cashEl.textContent = `₹${Number(data.margins?.cashAvailableInr || data.margins?.netAvailableInr || 0).toLocaleString('en-IN', { maximumFractionDigits: 2 })}`;
    if (holdCountEl) holdCountEl.textContent = `${(data.holdings || []).length} stocks`;
    if (gttCountEl) gttCountEl.textContent = `${(data.gtts || []).length} active`;

    if (errEl && data.errorMessage) {
      errEl.hidden = false;
      errEl.textContent = data.errorMessage;
    }

    if (ordersEl) {
      const orders = (data.orders || []).slice(0, 6);
      if (orders.length === 0) {
        ordersEl.innerHTML = '<div class="event-empty">No Zerodha orders placed today yet.</div>';
      } else {
        ordersEl.innerHTML = orders.map(o => {
          const cls = /COMPLETE/i.test(o.status) ? 'strong-buy' : /REJECT|CANCEL/i.test(o.status) ? 'sell' : 'hold';
          const px = o.averagePrice > 0 ? o.averagePrice : o.price;
          return `
            <div class="event-row">
              <div>
                <strong>${escapeHtmlAttr(o.transactionType)} ${o.quantity} ${escapeHtmlAttr(o.tradingSymbol)}</strong>
                <div class="pos-meta-line">${escapeHtmlAttr(o.product)} · ${escapeHtmlAttr(o.orderType)}${px > 0 ? ` @ ₹${Number(px).toFixed(2)}` : ''}${o.statusMessage ? ` · ${escapeHtmlAttr(o.statusMessage)}` : ''}</div>
              </div>
              <span class="tbl-badge ${cls}">${escapeHtmlAttr(o.status)}</span>
            </div>
          `;
        }).join('');
      }
    }
    return data;
  } catch (err) {
    if (errEl) { errEl.hidden = false; errEl.textContent = err.message; }
    return null;
  }
}

async function syncZerodhaHoldingsToPortfolio(buttonEl) {
  const notice = document.getElementById('portfolio-notice');
  const orig = buttonEl ? buttonEl.textContent : '';
  if (buttonEl) { buttonEl.disabled = true; buttonEl.textContent = 'Syncing...'; }

  try {
    const status = await loadZerodhaStatus();
    if (!status?.connected) {
      openZerodhaModal();
      return;
    }
    const overview = await loadZerodhaAccountOverview();
    const holdings = overview?.holdings || [];
    const activeGtts = overview?.gtts || [];
    if (holdings.length === 0) {
      if (notice) notice.textContent = 'No CNC equity holdings found in your Zerodha account.';
      return;
    }

    let addedCount = 0;
    let updatedCount = 0;
    const baseSymOf = s => String(s || '').trim().toUpperCase().replace(/\.(NS|BO)$/i, '');
    holdings.forEach(h => {
      const totalQty = Number(h.quantity || 0) + Number(h.t1Quantity || 0);
      if (!(totalQty > 0) || !(Number(h.averagePrice) > 0)) return;
      const hBase = baseSymOf(h.symbol || h.tradingSymbol);
      const matchedGtt = activeGtts.find(g => baseSymOf(g.tradingSymbol) === hBase);
      // Match by base symbol (strips .NS/.BO) so syncing never creates duplicate .NS + .BO rows!
      const existing = portfolioPositions.find(p => baseSymOf(p.symbol) === hBase);
      if (existing) {
        existing.quantity = totalQty;
        existing.buyPrice = roundPrice2(h.averagePrice);
        if (matchedGtt && !existing.zerodhaGttId) existing.zerodhaGttId = matchedGtt.triggerId;
        updatedCount++;
      } else {
        const initSl = matchedGtt?.triggerValues?.length >= 2 ? roundPrice2(matchedGtt.triggerValues[0]) : 0;
        const initT1 = matchedGtt?.triggerValues?.length >= 2 ? roundPrice2(matchedGtt.triggerValues[1]) : 0;
        portfolioPositions.push(normalizePortfolioPositionRecord({
          id: `zk-${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
          symbol: h.symbol,
          name: h.tradingSymbol,
          sector: 'Indian Equity',
          buyPrice: roundPrice2(h.averagePrice),
          quantity: totalQty,
          style: 'swing',
          bucket: initSl > 0 ? 'trading' : 'core',
          openedAt: getTodayIsoDate(),
          initialStopLoss: initSl,
          trailingStopLoss: initSl,
          target1: initT1,
          target2: initT1 > 0 ? roundPrice2(initT1 * 1.08) : 0,
          highestPriceSeen: Math.max(Number(h.averagePrice), Number(h.lastPrice || 0)),
          planLocked: initSl > 0 && initT1 > 0,
          zerodhaGttId: matchedGtt ? matchedGtt.triggerId : null,
          notes: 'Synced from Zerodha Holdings'
        }));
        addedCount++;
      }
    });

    savePortfolioPositions();
    renderPortfolio();
    if (notice) {
      notice.textContent = `✓ Synced Zerodha Holdings: ${addedCount} added, ${updatedCount} updated in your profile. Click "🔒 Lock Plan" on any unlocked holding to freeze its SL & targets.`;
    }
    refreshPortfolio();
  } catch (err) {
    if (notice) notice.textContent = `Zerodha Holdings sync failed: ${err.message}`;
  } finally {
    if (buttonEl) { buttonEl.disabled = false; buttonEl.textContent = orig || '📥 Sync Zerodha Holdings'; }
  }
}

// ==================== 2-STEP CONFIRMED BUY / SELL ORDER TICKET ====================

function isNseMarketCurrentlyOpenIst() {
  const nowUtc = new Date();
  const ist = new Date(nowUtc.getTime() + 5.5 * 3600 * 1000);
  const day = ist.getUTCDay(); // 0=Sun, 6=Sat
  if (day === 0 || day === 6) return false;
  const mins = ist.getUTCHours() * 60 + ist.getUTCMinutes();
  return mins >= (9 * 60 + 15) && mins <= (15 * 60 + 30);
}

function roundNseTick(val) {
  const n = Number(val);
  if (!Number.isFinite(n) || n <= 0) return 0;
  return Math.round(n * 20) / 20;
}

async function openZerodhaOrderTicket({
  symbol,
  side = 'BUY',
  quantity = 1,
  price = 0,
  referenceLtp = 0,
  bestEntryLabel = '',
  stopLoss = 0,
  target1 = 0,
  target2 = 0,
  style = 'swing',
  portfolioPositionId = null
} = {}) {
  const status = await loadZerodhaStatus();
  if (!status) return;
  if (!status.hasApiKey) {
    openZerodhaModal();
    return;
  }

  const cleanSym = String(symbol || currentSymbol || '').trim().toUpperCase();
  const exchange = cleanSym.endsWith('.BO') ? 'BSE' : 'NSE';
  const limitPrice = roundNseTick(Number(price || currentStockData?.currentPrice || 0));
  const refLtp = roundPrice2(Number(referenceLtp || currentStockData?.currentPrice || limitPrice || 0));

  zerodhaTicketContext = {
    symbol: cleanSym,
    exchange,
    side: side.toUpperCase() === 'SELL' ? 'SELL' : 'BUY',
    limitPrice,
    refLtp,
    bestEntryLabel,
    stopLoss: roundPrice2(stopLoss),
    target1: roundPrice2(target1),
    target2: roundPrice2(target2),
    style: style === 'positional' ? 'positional' : 'swing',
    portfolioPositionId
  };

  const modal = document.getElementById('zerodha-order-overlay');
  if (!modal) return;

  const isBuy = zerodhaTicketContext.side === 'BUY';
  document.getElementById('zo-title').textContent = `${isBuy ? '🟢 BUY' : '🔴 SELL'} via Zerodha Kite — ${cleanSym.replace(/\.(NS|BO)$/i, '')}`;
  const modeBanner = document.getElementById('zo-mode-banner');
  if (modeBanner) {
    if (status.dryRunMode) {
      modeBanner.className = 'portfolio-guidance';
      modeBanner.innerHTML = '<strong>🚀 NO STATIC IP?</strong> Click <b>Place in Zerodha Kite (No Static IP)</b> to open Zerodha\'s official pre-filled order window directly. Or use <b>🧪 Simulate API Order</b> to test locally.';
    } else if (!status.connected) {
      modeBanner.className = 'portfolio-guidance';
      modeBanner.innerHTML = '<strong>🚀 NO STATIC IP / NOT LOGGED IN:</strong> Click <b>Place in Zerodha Kite (No Static IP)</b> to execute via Zerodha\'s official popup, or log in under <b>Zerodha Settings</b> for direct API execution.';
    } else {
      modeBanner.className = 'risk-warning-banner';
      modeBanner.innerHTML = `<strong>🔴 LIVE MODE (${escapeHtmlAttr(status.userId)}):</strong> Use <b>🚀 Place in Zerodha Kite (No Static IP)</b> from any dynamic IP, or <b>Confirm LIVE API Order</b> if on a whitelisted static IP (Max Cap: ₹${Number(status.maxOrderValueInr).toLocaleString('en-IN')}).`;
    }
  }

  document.getElementById('zo-symbol').value = cleanSym;
  document.getElementById('zo-exchange').value = exchange;
  document.getElementById('zo-side').value = zerodhaTicketContext.side;
  document.getElementById('zo-product').value = 'CNC';
  document.getElementById('zo-ordertype').value = limitPrice > 0 ? 'LIMIT' : 'MARKET';
  const marketOpen = isNseMarketCurrentlyOpenIst();
  document.getElementById('zo-variety').value = marketOpen ? 'regular' : 'amo';
  document.getElementById('zo-qty').value = String(Math.max(1, Math.round(Number(quantity) || 1)));
  document.getElementById('zo-price').value = limitPrice > 0 ? limitPrice.toFixed(2) : '';
  document.getElementById('zo-trigger').value = '';

  const gttWrap = document.getElementById('zo-gtt-wrap');
  const gttChk = document.getElementById('zo-attach-gtt');
  const addPortWrap = document.getElementById('zo-add-portfolio-wrap');
  const addPortChk = document.getElementById('zo-add-portfolio');
  if (gttWrap) gttWrap.hidden = !isBuy;
  if (addPortWrap) addPortWrap.hidden = !isBuy;
  if (gttChk) gttChk.checked = isBuy && Boolean(status.autoPlaceGttOnBuy) && stopLoss > 0 && target1 > 0;
  if (addPortChk) addPortChk.checked = isBuy;
  document.getElementById('zo-gtt-sl').value = stopLoss > 0 ? roundPrice2(stopLoss).toFixed(2) : '';
  document.getElementById('zo-gtt-t1').value = target1 > 0 ? roundPrice2(target1).toFixed(2) : '';

  const resultBox = document.getElementById('zo-result-msg');
  if (resultBox) { resultBox.hidden = true; resultBox.textContent = ''; }

  const submitBtn = document.getElementById('zo-submit-btn');
  if (submitBtn) {
    submitBtn.disabled = !status.dryRunMode && !status.connected;
    submitBtn.textContent = status.dryRunMode
      ? `🧪 Simulate API ${zerodhaTicketContext.side}`
      : `Direct API ${zerodhaTicketContext.side} (Static IP)`;
    submitBtn.style.background = isBuy ? '#10b981' : '#ef4444';
  }
  const pubBtn = document.getElementById('zo-publisher-btn');
  if (pubBtn) {
    pubBtn.disabled = !status.hasApiKey;
    pubBtn.textContent = `🚀 ${zerodhaTicketContext.side} in Zerodha Kite (No Static IP)`;
    pubBtn.style.background = isBuy ? '#f97316' : '#dc2626';
  }

  onZerodhaOrderFieldChange();
  modal.hidden = false;
  if (typeof syncBodyModalLock === 'function') syncBodyModalLock();
}

function closeZerodhaOrderTicket() {
  const modal = document.getElementById('zerodha-order-overlay');
  if (modal) modal.hidden = true;
  if (typeof syncBodyModalLock === 'function') syncBodyModalLock();
}

function onZerodhaOrderFieldChange() {
  const orderType = document.getElementById('zo-ordertype')?.value || 'LIMIT';
  const priceInput = document.getElementById('zo-price');
  const trigInput = document.getElementById('zo-trigger');
  if (priceInput) priceInput.disabled = (orderType === 'MARKET' || orderType === 'SL-M');
  if (trigInput) trigInput.disabled = (orderType === 'MARKET' || orderType === 'LIMIT');

  const qty = Math.max(0, Math.round(Number(document.getElementById('zo-qty')?.value || 0)));
  const px = Number(priceInput?.value || 0) || Number(zerodhaTicketContext?.refLtp || 0);
  const est = qty * px;
  const maxCap = Number(zerodhaStatus?.maxOrderValueInr || 100000);
  const estEl = document.getElementById('zo-est-value');
  if (estEl) {
    const ltpHint = (zerodhaTicketContext?.side === 'BUY' && zerodhaTicketContext?.refLtp > 0 && px > 0)
      ? ` · Limit @ Best Entry ₹${px.toFixed(2)} (LTP ₹${Number(zerodhaTicketContext.refLtp).toFixed(2)})`
      : '';
    estEl.textContent = `Est. Order Value: ₹${est.toLocaleString('en-IN', { maximumFractionDigits: 2 })} (Cap: ₹${maxCap.toLocaleString('en-IN')})${ltpHint}`;
    estEl.style.color = est > maxCap ? '#f87171' : '#38bdf8';
  }
}

async function submitZerodhaKitePublisher() {
  const pubBtn = document.getElementById('zo-publisher-btn');
  const resultBox = document.getElementById('zo-result-msg');

  const symbol = document.getElementById('zo-symbol').value.trim();
  const exchange = document.getElementById('zo-exchange').value;
  const transactionType = document.getElementById('zo-side').value;
  const product = document.getElementById('zo-product').value;
  const orderType = document.getElementById('zo-ordertype').value;
  const variety = document.getElementById('zo-variety').value;
  const quantity = Math.max(1, Math.round(Number(document.getElementById('zo-qty').value || 0)));
  const price = Number(document.getElementById('zo-price').value || 0);
  const triggerPrice = Number(document.getElementById('zo-trigger').value || 0);
  const stopLossPrice = Number(document.getElementById('zo-gtt-sl')?.value || 0);
  const targetPrice = Number(document.getElementById('zo-gtt-t1')?.value || 0);
  const addToPortfolio = transactionType === 'BUY' && Boolean(document.getElementById('zo-add-portfolio')?.checked);

  if (pubBtn) { pubBtn.disabled = true; pubBtn.textContent = 'Opening Zerodha Kite...'; }
  if (resultBox) { resultBox.hidden = true; resultBox.textContent = ''; }

  try {
    const res = await fetch('/api/zerodha/publisher-payload', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        symbol,
        exchange,
        transactionType,
        orderType,
        product,
        variety,
        quantity,
        price,
        triggerPrice,
        referenceLtp: Number(zerodhaTicketContext?.refLtp || price || 0)
      })
    });
    const data = await res.json();
    if (!res.ok) throw new Error(data.error || `Could not build Kite Publisher basket (HTTP ${res.status}).`);

    // Submit official Zerodha Kite Publisher POST form to https://kite.zerodha.com/connect/basket in a new window
    const form = document.createElement('form');
    form.method = 'POST';
    form.action = data.actionUrl || 'https://kite.zerodha.com/connect/basket';
    form.target = '_blank';
    form.style.display = 'none';

    const keyField = document.createElement('input');
    keyField.type = 'hidden';
    keyField.name = 'api_key';
    keyField.value = data.apiKey;

    const dataField = document.createElement('input');
    dataField.type = 'hidden';
    dataField.name = 'data';
    dataField.value = data.dataJson;

    form.appendChild(keyField);
    form.appendChild(dataField);
    document.body.appendChild(form);
    form.submit();
    setTimeout(() => form.remove(), 500);

    if (addToPortfolio && typeof portfolioPositions !== 'undefined') {
      const entryBuy = roundPrice2(data.effectivePrice || price || zerodhaTicketContext?.refLtp || 0);
      const t2 = zerodhaTicketContext?.target2 > targetPrice
        ? zerodhaTicketContext.target2
        : (targetPrice > 0 ? roundPrice2(targetPrice * 1.07) : 0);
      portfolioPositions.push(normalizePortfolioPositionRecord({
        id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
        symbol: symbol.includes('.') ? symbol : `${symbol}.${exchange === 'BSE' ? 'BO' : 'NS'}`,
        name: currentStockData?.symbol === symbol ? (currentStockData.companyName || symbol) : symbol,
        sector: currentStockData?.symbol === symbol ? (currentStockData.sector || 'Indian Equity') : 'Indian Equity',
        buyPrice: entryBuy,
        quantity,
        style: zerodhaTicketContext?.style || currentTradingMode || 'swing',
        openedAt: getTodayIsoDate(),
        initialStopLoss: stopLossPrice,
        trailingStopLoss: stopLossPrice,
        target1: targetPrice,
        target2: t2,
        highestPriceSeen: entryBuy,
        planLocked: stopLossPrice > 0 && targetPrice > 0,
        notes: 'Placed via Zerodha Kite Publisher (No Static IP)'
      }));
      savePortfolioPositions();
      renderPortfolio();
    }

    if (resultBox) {
      resultBox.hidden = false;
      resultBox.style.color = '#34d399';
      const gttHint = (transactionType === 'BUY' && stopLossPrice > 0 && targetPrice > 0)
        ? ` Tip: Inside Zerodha Kite, set GTT SL ₹${stopLossPrice.toFixed(2)} & Target ₹${targetPrice.toFixed(2)} (saved & locked in My Portfolio).`
        : '';
      resultBox.textContent = `✓ Opened pre-filled ${transactionType} ${quantity} ${data.exchange}:${data.tradingSymbol} in Zerodha Kite! Review and click Place Order there.${gttHint}`;
    }
  } catch (err) {
    if (resultBox) {
      resultBox.hidden = false;
      resultBox.style.color = '#f87171';
      resultBox.textContent = `Kite Publisher Error: ${err.message}`;
    }
  } finally {
    if (pubBtn) {
      pubBtn.disabled = false;
      pubBtn.textContent = `🚀 ${transactionType} in Zerodha Kite (No Static IP)`;
    }
  }
}

async function submitZerodhaOrderTicket(event) {
  event.preventDefault();
  const submitBtn = document.getElementById('zo-submit-btn');
  const resultBox = document.getElementById('zo-result-msg');

  const symbol = document.getElementById('zo-symbol').value.trim();
  const exchange = document.getElementById('zo-exchange').value;
  const transactionType = document.getElementById('zo-side').value;
  const product = document.getElementById('zo-product').value;
  const orderType = document.getElementById('zo-ordertype').value;
  const variety = document.getElementById('zo-variety').value;
  const quantity = Math.max(1, Math.round(Number(document.getElementById('zo-qty').value || 0)));
  const price = Number(document.getElementById('zo-price').value || 0);
  const triggerPrice = Number(document.getElementById('zo-trigger').value || 0);
  const attachOcoGtt = transactionType === 'BUY' && Boolean(document.getElementById('zo-attach-gtt')?.checked);
  const stopLossPrice = Number(document.getElementById('zo-gtt-sl')?.value || 0);
  const targetPrice = Number(document.getElementById('zo-gtt-t1')?.value || 0);
  const addToPortfolio = transactionType === 'BUY' && Boolean(document.getElementById('zo-add-portfolio')?.checked);

  if (submitBtn) { submitBtn.disabled = true; submitBtn.textContent = 'Submitting to Zerodha...'; }
  if (resultBox) { resultBox.hidden = true; resultBox.textContent = ''; }

  try {
    const res = await fetch('/api/zerodha/orders', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        symbol,
        exchange,
        transactionType,
        orderType,
        product,
        variety,
        quantity,
        price,
        triggerPrice,
        referenceLtp: Number(zerodhaTicketContext?.refLtp || price || 0),
        attachOcoGtt,
        stopLossPrice,
        targetPrice,
        tag: 'BharatStockAI'
      })
    });
    const data = await res.json();
    if (!res.ok) throw new Error(data.error || `Zerodha rejected order (HTTP ${res.status}).`);

    if (resultBox) {
      resultBox.hidden = false;
      resultBox.style.color = '#34d399';
      resultBox.textContent = data.gttMessage ? `${data.message} | ${data.gttMessage}` : data.message;
    }

    // Automatically add & lock the new position in My Portfolio (with linked Zerodha GTT ID!) on BUY
    if (addToPortfolio && typeof portfolioPositions !== 'undefined') {
      const entryBuy = roundPrice2(data.effectivePrice || price || zerodhaTicketContext?.refLtp || 0);
      const t2 = zerodhaTicketContext?.target2 > targetPrice
        ? zerodhaTicketContext.target2
        : (targetPrice > 0 ? roundPrice2(targetPrice * 1.07) : 0);
      portfolioPositions.push(normalizePortfolioPositionRecord({
        id: `${Date.now()}-${Math.random().toString(36).slice(2, 8)}`,
        symbol: symbol.includes('.') ? symbol : `${symbol}.${exchange === 'BSE' ? 'BO' : 'NS'}`,
        name: currentStockData?.symbol === symbol ? (currentStockData.companyName || symbol) : symbol,
        sector: currentStockData?.symbol === symbol ? (currentStockData.sector || 'Indian Equity') : 'Indian Equity',
        buyPrice: entryBuy,
        quantity,
        style: zerodhaTicketContext?.style || currentTradingMode || 'swing',
        openedAt: getTodayIsoDate(),
        initialStopLoss: stopLossPrice,
        trailingStopLoss: stopLossPrice,
        target1: targetPrice,
        target2: t2,
        highestPriceSeen: entryBuy,
        planLocked: stopLossPrice > 0 && targetPrice > 0,
        zerodhaGttId: data.gttTriggerId || null,
        notes: `${data.isDryRun ? '[DRY-RUN] ' : ''}Zerodha Order #${data.orderId}`
      }));
      savePortfolioPositions();
      renderPortfolio();
    }
  } catch (err) {
    if (resultBox) {
      resultBox.hidden = false;
      resultBox.style.color = '#f87171';
      resultBox.textContent = `Order Error: ${err.message}`;
    }
  } finally {
    if (submitBtn) {
      submitBtn.disabled = false;
      submitBtn.textContent = zerodhaStatus?.dryRunMode
        ? `🧪 Simulate ${transactionType} Order`
        : `Confirm LIVE ${transactionType} on Zerodha`;
    }
  }
}

function openZerodhaBuyForCurrentStock() {
  if (!currentStockData) return;
  const sig = currentTradingMode === 'positional' ? currentStockData.positionalSignal : currentStockData.swingSignal;
  const qty = (typeof lastComputedSizing !== 'undefined' && lastComputedSizing?.recommendedQuantity > 0)
    ? lastComputedSizing.recommendedQuantity
    : 1;
  const bestEntry = Number(
    sig?.entryZone?.bestEntryPrice
    || sig?.entryZone?.idealEntry
    || sig?.suggestedEntry
    || currentStockData.currentPrice
    || 0
  );
  openZerodhaOrderTicket({
    symbol: currentStockData.symbol,
    side: 'BUY',
    quantity: qty,
    price: bestEntry,
    referenceLtp: Number(currentStockData.currentPrice || bestEntry || 0),
    bestEntryLabel: sig?.entryZone?.bestEntryReason || '',
    stopLoss: Number(sig?.stopLoss || 0),
    target1: Number(sig?.target1 || 0),
    target2: Number(sig?.target2 || 0),
    style: currentTradingMode || 'swing'
  });
}

function openZerodhaBuyFromTopPick(symbol) {
  if (typeof unifiedPicksResponse === 'undefined' || !unifiedPicksResponse) return;
  const rec = (unifiedPicksResponse.recommendations || []).find(r => r.symbol === symbol);
  if (!rec) return;
  const bestEntry = Number(rec.suggestedBestEntry || rec.idealEntry || rec.currentPrice || 0);
  openZerodhaOrderTicket({
    symbol: rec.symbol,
    side: 'BUY',
    quantity: Math.max(1, Number(rec.recommendedShares || 1)),
    price: bestEntry,
    referenceLtp: Number(rec.currentPrice || bestEntry || 0),
    bestEntryLabel: rec.bestEntryReason || '',
    stopLoss: Number(rec.stopLoss || 0),
    target1: Number(rec.target1 || 0),
    target2: Number(rec.target2 || 0),
    style: (rec.recommendedMode || 'swing').toLowerCase()
  });
}

async function placeOrUpdateZerodhaGttForPosition(positionId) {
  const pos = (portfolioPositions || []).find(p => p.id === positionId);
  if (!pos) return;
  const notice = document.getElementById('portfolio-notice');
  const status = await loadZerodhaStatus();
  if (!status?.configured) {
    openZerodhaModal();
    return;
  }
  const analysis = portfolioQuotes.get(pos.id);
  const ltp = Number(analysis?.currentPrice || pos.buyPrice || 0);
  const activeSl = Math.max(Number(pos.initialStopLoss || 0), Number(pos.trailingStopLoss || 0));
  const target = pos.target1Booked && Number(pos.target2 || 0) > ltp ? Number(pos.target2) : Number(pos.target1 || 0);
  const qty = Math.max(1, Math.round(Number(pos.quantity || 1)));

  if (!(activeSl > 0) || !(target > 0)) {
    if (notice) notice.textContent = `Lock your Stop-Loss and Target 1 on ${pos.symbol} first before placing a Zerodha OCO GTT.`;
    return;
  }

  try {
    const isUpdate = Boolean(pos.zerodhaGttId);
    const url = isUpdate ? `/api/zerodha/gtt/${pos.zerodhaGttId}` : '/api/zerodha/gtt';
    const res = await fetch(url, {
      method: isUpdate ? 'PUT' : 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        symbol: pos.symbol,
        exchange: pos.symbol.endsWith('.BO') ? 'BSE' : 'NSE',
        quantity: qty,
        lastPrice: ltp,
        stopLossPrice: activeSl,
        targetPrice: target,
        product: 'CNC'
      })
    });
    const data = await res.json();
    if (!res.ok) throw new Error(data.error || `GTT request failed (HTTP ${res.status})`);
    pos.zerodhaGttId = data.triggerId;
    savePortfolioPositions();
    renderPortfolio();
    if (notice) notice.textContent = `🟠 ${data.message}`;
  } catch (err) {
    if (notice) notice.textContent = `Zerodha GTT error for ${pos.symbol}: ${err.message}`;
  }
}
