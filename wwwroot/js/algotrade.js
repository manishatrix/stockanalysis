// AlgoTrade Live Signal Scanner & Instant WhatsApp (+918008439238) Buy / Profit / Cut-Loss Reminder UI

let algoTradeLatestSnap = null;
let algoTradeAutoPollTimer = null;

function escAlgo(v) {
  if (v === null || v === undefined) return '';
  return String(v).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
}

function fmtAlgoInr(v, d = 0) {
  const n = Number(v ?? 0);
  const abs = Math.abs(n).toLocaleString('en-IN', { minimumFractionDigits: d, maximumFractionDigits: d });
  return n < 0 ? `-₹${abs}` : `₹${abs}`;
}

function fmtAlgoSignedPct(v, d = 2) {
  const n = Number(v ?? 0);
  return `${n >= 0 ? '+' : ''}${n.toFixed(d)}%`;
}

async function loadAlgoTradeDashboard(forceRefresh = false) {
  try {
    const res = await fetch(`/api/algotrade/dashboard?refresh=${forceRefresh ? 'true' : 'false'}`, { cache: 'no-store' });
    if (!res.ok) return;
    const snap = await res.json();
    algoTradeLatestSnap = snap;
    renderAlgoTradeDashboard(snap);
  } catch (err) {
    console.debug('AlgoTrade dashboard load error:', err);
  }
}

async function scanAlgoTradeNow(autoSend = false) {
  setAlgoBusy(true, autoSend
    ? 'Scanning high-certainty Buy-Now signals & dispatching WhatsApp alerts to your number...'
    : 'Scanning live high-certainty Buy-Now signals & checking active positions...');
  try {
    const res = await fetch(`/api/algotrade/scan?autoSend=${autoSend ? 'true' : 'false'}`, { method: 'POST' });
    if (res.ok) {
      algoTradeLatestSnap = await res.json();
      renderAlgoTradeDashboard(algoTradeLatestSnap);
    }
  } finally {
    setAlgoBusy(false);
  }
}

async function checkAlgoRemindersNow(autoSend = true) {
  setAlgoBusy(true, 'Checking live prices on all tracked positions & sending due Cut-Loss / Profit reminders...');
  try {
    const res = await fetch(`/api/algotrade/check-reminders?autoSend=${autoSend ? 'true' : 'false'}`, { method: 'POST' });
    if (res.ok) {
      algoTradeLatestSnap = await res.json();
      renderAlgoTradeDashboard(algoTradeLatestSnap);
    }
  } finally {
    setAlgoBusy(false);
  }
}

function onAlgoProviderChange() {
  const prov = document.getElementById('algo-wa-provider')?.value || 'CallMeBot';
  const cmb = document.getElementById('algo-cred-callmebot');
  const meta = document.getElementById('algo-cred-meta');
  const tw = document.getElementById('algo-cred-twilio');
  if (cmb) cmb.hidden = prov !== 'CallMeBot';
  if (meta) meta.hidden = prov !== 'MetaCloud';
  if (tw) tw.hidden = prov !== 'Twilio';
}

async function saveAlgoWhatsAppConfig(event) {
  if (event) event.preventDefault();
  const payload = {
    phoneNumber: document.getElementById('algo-wa-phone')?.value || '+918008439238',
    provider: document.getElementById('algo-wa-provider')?.value || 'CallMeBot',
    callMeBotApiKey: (document.getElementById('algo-wa-cmb-key')?.value || '').trim() || null,
    metaPhoneNumberId: (document.getElementById('algo-wa-meta-id')?.value || '').trim() || null,
    metaAccessToken: (document.getElementById('algo-wa-meta-token')?.value || '').trim() || null,
    twilioAccountSid: (document.getElementById('algo-wa-tw-sid')?.value || '').trim() || null,
    twilioAuthToken: (document.getElementById('algo-wa-tw-token')?.value || '').trim() || null,
    twilioFromNumber: (document.getElementById('algo-wa-tw-from')?.value || '').trim() || null,
    autoSendBuyAlerts: !!document.getElementById('algo-auto-buy')?.checked,
    autoSendExitReminders: !!document.getElementById('algo-auto-exit')?.checked,
    monitorManishTradingPositions: !!document.getElementById('algo-mon-manish')?.checked,
    minCertaintyScore: Number(document.getElementById('algo-min-cert')?.value || 75),
    reminderRepeatMinutes: Number(document.getElementById('algo-repeat-min')?.value || 15)
  };
  setAlgoBusy(true, 'Saving WhatsApp alert configuration...');
  try {
    const res = await fetch('/api/algotrade/config', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(payload)
    });
    if (res.ok) {
      algoTradeLatestSnap = await res.json();
      ['algo-wa-cmb-key', 'algo-wa-meta-token', 'algo-wa-tw-token'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.value = '';
      });
      renderAlgoTradeDashboard(algoTradeLatestSnap);
      showAlgoToast(`Saved WhatsApp settings for ${algoTradeLatestSnap.whatsApp?.phoneNumber || '+918008439238'}.`);
    }
  } finally {
    setAlgoBusy(false);
  }
}

async function sendAlgoTestWhatsApp() {
  setAlgoBusy(true, 'Sending test WhatsApp alert...');
  try {
    const res = await fetch('/api/algotrade/test-whatsapp', { method: 'POST' });
    if (!res.ok) return;
    const data = await res.json();
    if (data.dashboard) {
      algoTradeLatestSnap = data.dashboard;
      renderAlgoTradeDashboard(algoTradeLatestSnap);
    }
    const d = data.dispatch;
    if (d) {
      showAlgoToast(d.delivered
        ? `✅ Test WhatsApp delivered to ${d.phoneNumber}!`
        : `📲 ${d.deliveryDetail}`, d.waMeLink);
      if (!d.delivered && d.waMeLink) {
        // Also fire desktop browser notification if granted
        triggerBrowserAlert('BharatStock AI AlgoTrade Test', d.messageText);
      }
    }
  } finally {
    setAlgoBusy(false);
  }
}

async function sendAlgoBuyWhatsApp(symbol) {
  setAlgoBusy(true, `Sending instant BUY NOW WhatsApp alert for ${symbol}...`);
  try {
    const res = await fetch(`/api/algotrade/alert-buy/${encodeURIComponent(symbol)}`, { method: 'POST' });
    if (!res.ok) return;
    const data = await res.json();
    if (data.dashboard) {
      algoTradeLatestSnap = data.dashboard;
      renderAlgoTradeDashboard(algoTradeLatestSnap);
    }
    const d = data.dispatch;
    if (d) {
      showAlgoToast(d.delivered
        ? `✅ BUY NOW WhatsApp sent for ${symbol} to ${d.phoneNumber}!`
        : `📲 ${d.deliveryDetail}`, d.waMeLink);
    }
  } finally {
    setAlgoBusy(false);
  }
}

async function markAlgoOpportunityBought(symbol) {
  const opp = (algoTradeLatestSnap?.buyNowCandidates || []).find(c => c.symbol === symbol);
  if (!opp) return;
  const payload = {
    symbol: opp.symbol,
    companyName: opp.companyName,
    sector: opp.sector,
    entryPrice: opp.currentPrice,
    quantity: opp.recommendedShares,
    stopLoss: opp.stopLossPrice,
    target1: opp.target1Price,
    target2: opp.target2Price,
    strategy: opp.sourceStrategy
  };
  const res = await fetch('/api/algotrade/positions/track', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload)
  });
  if (res.ok) {
    algoTradeLatestSnap = await res.json();
    renderAlgoTradeDashboard(algoTradeLatestSnap);
    showAlgoToast(`✅ Tracking ${symbol} (${opp.recommendedShares} sh @ ₹${opp.currentPrice}) — Cut-Loss & Profit WhatsApp nagging armed!`);
  }
}

async function algoPositionAction(id, actionPath) {
  const res = await fetch(`/api/algotrade/positions/${encodeURIComponent(id)}/${actionPath}`, { method: 'POST' });
  if (!res.ok) return;
  const data = await res.json();
  if (data.dashboard) {
    algoTradeLatestSnap = data.dashboard;
    renderAlgoTradeDashboard(algoTradeLatestSnap);
    if (data.dispatch) showAlgoToast(data.dispatch.deliveryDetail, data.dispatch.waMeLink);
  } else {
    algoTradeLatestSnap = data;
    renderAlgoTradeDashboard(algoTradeLatestSnap);
  }
}

function setAlgoBusy(busy, msg) {
  const st = document.getElementById('algo-status-msg');
  if (st && msg) { st.textContent = `⏳ ${msg}`; st.style.color = '#38bdf8'; }
  ['algo-scan-btn', 'algo-rem-btn', 'algo-test-wa-btn'].forEach(id => {
    const b = document.getElementById(id);
    if (b) b.disabled = !!busy;
  });
}

function showAlgoToast(text, waMeLink = null) {
  const el = document.getElementById('algo-toast-banner');
  if (!el) return;
  el.hidden = false;
  el.innerHTML = `<span>${escAlgo(text)}</span>${waMeLink ? ` <a href="${escAlgo(waMeLink)}" target="_blank" rel="noopener" class="btn-search" style="padding:0.2rem 0.6rem; font-size:0.72rem; text-decoration:none; background:#16a34a; margin-left:0.5rem;">📲 Open in WhatsApp</a>` : ''}`;
}

function triggerBrowserAlert(title, body) {
  try {
    if ('Notification' in window && Notification.permission === 'granted') {
      new Notification(title, { body: String(body || '').slice(0, 180) });
    }
  } catch {}
}

function enableBrowserNotificationsForAlgo() {
  if ('Notification' in window && Notification.permission !== 'granted') {
    Notification.requestPermission();
  }
}

function renderAlgoTradeDashboard(snap) {
  if (!snap) return;
  const wa = snap.whatsApp || {};
  const buyNowList = snap.buyNowCandidates || [];
  const highCertCnt = buyNowList.filter(c => c.passesAllGates).length;
  const urgentCnt = Number(snap.urgentReminderCount || 0);

  const navBadge = document.getElementById('algotrade-count');
  if (navBadge) {
    navBadge.textContent = String(highCertCnt + urgentCnt);
    navBadge.style.background = urgentCnt > 0 ? '#ef4444' : (highCertCnt > 0 ? '#10b981' : '');
  }

  const stEl = document.getElementById('algo-status-msg');
  if (stEl) {
    stEl.textContent = `${snap.statusMessage || 'Ready'} · Regime: ${snap.regimeLabel || '--'} · Target WhatsApp: ${wa.phoneNumber || '+918008439238'} (${wa.gatewayConfigured ? `✅ Auto-Push Ready via ${wa.provider}` : '⚠️ Paste free CallMeBot API key below for silent background push, or use 1-click wa.me'})`;
    stEl.style.color = wa.gatewayConfigured ? '#34d399' : '#fbbf24';
  }

  // Sync config inputs without clobbering user focus
  const setVal = (id, v) => {
    const el = document.getElementById(id);
    if (el && document.activeElement !== el && v !== undefined && v !== null) el.value = String(v);
  };
  setVal('algo-wa-phone', wa.phoneNumber || '+918008439238');
  setVal('algo-wa-provider', wa.provider || 'CallMeBot');
  setVal('algo-min-cert', wa.minCertaintyScore ?? 75);
  setVal('algo-repeat-min', wa.reminderRepeatMinutes ?? 15);
  onAlgoProviderChange();

  const setChk = (id, v) => { const el = document.getElementById(id); if (el) el.checked = !!v; };
  setChk('algo-auto-buy', wa.autoSendBuyAlerts);
  setChk('algo-auto-exit', wa.autoSendExitReminders);
  setChk('algo-mon-manish', wa.monitorManishTradingPositions);

  const credHint = document.getElementById('algo-wa-cred-hint');
  if (credHint) {
    credHint.textContent = wa.gatewayConfigured
      ? `✅ Automated Gateway Active (${wa.provider}: ${wa.credentialHint})`
      : `⚠️ ${wa.credentialHint} — 30-sec FREE setup: send "I allow callmebot to send me messages" to +34 644 71 98 39 on WhatsApp and paste the received apikey.`;
    credHint.style.color = wa.gatewayConfigured ? '#34d399' : '#fbbf24';
  }

  // 1. Urgent Exit / Profit / Cut-Loss Reminders Banner
  const activePos = snap.activePositions || [];
  const urgentBox = document.getElementById('algo-urgent-reminders-box');
  if (urgentBox) {
    const urgents = activePos.filter(p => p.pendingAction && p.pendingAction !== 'HOLD');
    if (urgents.length === 0) {
      urgentBox.hidden = true;
    } else {
      urgentBox.hidden = false;
      urgentBox.innerHTML = `
        <div style="font-weight:800; color:#f87171; font-size:0.86rem; margin-bottom:0.45rem;">
          🚨 ${urgents.length} URGENT ACTION REMINDER${urgents.length === 1 ? '' : 'S'} — WhatsApp repeats every ${wa.reminderRepeatMinutes ?? 15} min until you act!
        </div>
        ${urgents.map(p => `
          <div style="display:flex; justify-content:space-between; align-items:center; flex-wrap:wrap; gap:0.5rem; padding:0.55rem 0.75rem; margin-bottom:0.4rem; border-radius:8px; background:rgba(15,23,42,0.88); border:1px solid ${p.pendingAction === 'CUT_LOSS' ? 'rgba(239,68,68,0.75)' : 'rgba(16,185,129,0.65)'};">
            <div>
              <span class="tbl-badge ${p.pendingAction === 'CUT_LOSS' ? 'extreme-bad' : 'strong-buy'}">${escAlgo(p.pendingActionLabel)}</span>
              <b style="margin-left:0.45rem; font-size:0.9rem;">${escAlgo(p.symbol)}</b>
              <span style="font-size:0.76rem; color:#cbd5e1; margin-left:0.4rem;">(${p.quantity} sh · Live ₹${Number(p.lastPrice).toFixed(2)} · <b class="${Number(p.pnlPct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">${fmtAlgoSignedPct(p.pnlPct)} / ${fmtAlgoInr(p.pnlInr)}</b> · Reminded ${p.reminderCount}×)</span>
              <div style="font-size:0.75rem; color:#f1f5f9; margin-top:2px;">${escAlgo(p.pendingActionMessage)}</div>
            </div>
            <div style="display:flex; gap:0.35rem; flex-wrap:wrap;">
              ${p.pendingAction === 'BOOK_PROFIT_T1' ? `<button type="button" class="btn-search" style="background:#10b981; padding:0.3rem 0.65rem; font-size:0.74rem;" onclick="algoPositionAction('${escAlgo(p.id)}','book-t1')">🎯 Book 50% + Lock BE</button>` : ''}
              ${p.pendingAction === 'LOCK_BREAKEVEN' ? `<button type="button" class="btn-search" style="background:#0284c7; padding:0.3rem 0.65rem; font-size:0.74rem;" onclick="algoPositionAction('${escAlgo(p.id)}','lock-be')">🛡️ Lock Breakeven SL</button>` : ''}
              <button type="button" class="btn-search" style="background:#ef4444; padding:0.3rem 0.65rem; font-size:0.74rem;" onclick="algoPositionAction('${escAlgo(p.id)}','close')">✓ Mark Sold (Stop Alerts)</button>
              <button type="button" class="btn-table-action" style="padding:0.3rem 0.55rem; font-size:0.72rem;" onclick="algoPositionAction('${escAlgo(p.id)}','resend-whatsapp')">📲 WhatsApp Now</button>
              <button type="button" class="btn-table-action" style="padding:0.3rem 0.55rem; font-size:0.72rem;" onclick="algoPositionAction('${escAlgo(p.id)}','snooze?minutes=60')">💤 Snooze 1h</button>
            </div>
          </div>
        `).join('')}
      `;
    }
  }

  // 2. High-Certainty BUY NOW Candidates Table
  const buyBody = document.getElementById('algo-buy-tbody');
  if (buyBody) {
    if (buyNowList.length === 0) {
      buyBody.innerHTML = '<tr><td colspan="7" class="portfolio-empty">No high-certainty Buy-Now setups clear all institutional gates right now (capital protected — check again after next scan).</td></tr>';
    } else {
      buyBody.innerHTML = buyNowList.map(o => {
        const badgeCls = o.passesAllGates ? 'strong-buy' : (o.sectorCapBlocked ? 'extreme-bad' : 'hold');
        const reasonsHtml = (o.reasons || []).map(r => `<div style="font-size:0.7rem; color:#6ee7b7;">✔ ${escAlgo(r)}</div>`).join('');
        const warnHtml = (o.warnings || []).map(w => `<div style="font-size:0.7rem; color:#fcd34d;">⚠ ${escAlgo(w)}</div>`).join('');
        return `
          <tr style="${o.passesAllGates ? 'background:rgba(16,185,129,0.07);' : ''}">
            <td>
              <span class="tbl-badge ${badgeCls}" style="font-weight:800;">${escAlgo(o.certaintyTier)}</span>
              <div style="font-size:0.86rem; font-weight:800; margin-top:3px; color:#f8fafc;">${escAlgo(o.symbol)} <span class="badge-mini">${o.certaintyScore}/100</span></div>
              <div style="font-size:0.7rem; color:#94a3b8;">${escAlgo(o.companyName)} · ${escAlgo(o.sector)} · ${escAlgo(o.liquidityBucket)}</div>
            </td>
            <td style="font-family:monospace;">
              <div style="font-size:0.92rem; font-weight:800;">₹${Number(o.currentPrice).toFixed(2)}</div>
              <div class="${Number(o.dailyChangePct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}" style="font-size:0.72rem;">${fmtAlgoSignedPct(o.dailyChangePct)} today</div>
              <div style="font-size:0.69rem; color:#38bdf8;">E[R] +${Number(o.expectedValueR).toFixed(2)}R</div>
            </td>
            <td style="font-family:monospace; font-size:0.76rem;">
              <div>SL: <b style="color:#f87171;">₹${Number(o.stopLossPrice).toFixed(2)}</b> (-${Number(o.riskPct).toFixed(1)}%)</div>
              <div>T1: <b style="color:#34d399;">₹${Number(o.target1Price).toFixed(2)}</b> (${Number(o.riskRewardRatio).toFixed(2)}R)</div>
              <div>T2: <b style="color:#38bdf8;">₹${Number(o.target2Price).toFixed(2)}</b> · BE @ ₹${Number(o.breakevenTriggerPrice).toFixed(1)}</div>
            </td>
            <td style="font-family:monospace; font-size:0.76rem;">
              <div><b>${o.recommendedShares} sh</b></div>
              <div style="color:#cbd5e1;">Cap: ${fmtAlgoInr(o.estimatedCapitalInr)}</div>
              <div style="color:#94a3b8;">Risk: ${fmtAlgoInr(o.riskAmountInr)}</div>
            </td>
            <td>${reasonsHtml}${warnHtml}</td>
            <td style="font-size:0.72rem;">
              ${o.alreadyAlertedToday ? '<span class="tbl-badge strong-buy">📲 Alerted Today</span>' : '<span class="badge-mini">Pending Alert</span>'}
              ${o.alreadyHeld ? '<div style="margin-top:3px;"><span class="tbl-badge buy">📂 Tracking Exits</span></div>' : ''}
            </td>
            <td>
              <div style="display:flex; flex-direction:column; gap:0.28rem;">
                <button type="button" class="btn-search" style="padding:0.26rem 0.55rem; font-size:0.72rem; background:#16a34a;" onclick="sendAlgoBuyWhatsApp('${escAlgo(o.symbol)}')">📲 Send WhatsApp</button>
                <a href="${escAlgo(o.waMeLink)}" target="_blank" rel="noopener" class="btn-table-action" style="text-align:center; text-decoration:none; padding:0.22rem 0.5rem; font-size:0.7rem; color:#4ade80; border-color:rgba(74,222,128,0.45);">💬 Open wa.me</a>
                ${!o.alreadyHeld ? `<button type="button" class="btn-table-action" style="padding:0.24rem 0.5rem; font-size:0.71rem; color:#38bdf8; border-color:rgba(56,189,248,0.45);" onclick="markAlgoOpportunityBought('${escAlgo(o.symbol)}')">✅ Mark Bought (Track Exits)</button>` : ''}
                ${typeof openZerodhaOrderTicket === 'function' ? `<button type="button" class="btn-table-action" style="padding:0.24rem 0.5rem; font-size:0.71rem;" onclick="openZerodhaOrderTicket({ symbol:'${escAlgo(o.symbol)}', side:'BUY', quantity:${o.recommendedShares}, price:${o.currentPrice}, stopLoss:${o.stopLossPrice}, target1:${o.target1Price}, style:'positional' })">🟢 Buy (Kite)</button>` : ''}
              </div>
            </td>
          </tr>
        `;
      }).join('');
    }
  }

  // 3. Active Tracked Positions (Exit / Profit / Cut-Loss Monitor)
  const posBody = document.getElementById('algo-pos-tbody');
  if (posBody) {
    if (activePos.length === 0) {
      posBody.innerHTML = '<tr><td colspan="7" class="portfolio-empty">No active AlgoTrade positions tracked yet. Click <b>✅ Mark Bought (Track Exits)</b> above to arm automatic Cut-Loss &amp; Profit-Booking WhatsApp reminders.</td></tr>';
    } else {
      posBody.innerHTML = activePos.map(p => {
        const actCls = p.pendingAction === 'CUT_LOSS' ? 'extreme-bad'
          : (p.pendingAction.startsWith('BOOK_') || p.pendingAction === 'LOCK_BREAKEVEN') ? 'strong-buy'
          : p.pendingAction === 'PROTECT_PROFIT' ? 'hold' : 'buy';
        return `
          <tr>
            <td>
              <b>${escAlgo(p.symbol)}</b> <span class="badge-mini">${escAlgo(p.origin)}</span>
              <div style="font-size:0.7rem; color:#94a3b8;">${escAlgo(p.strategy)} · Since ${escAlgo(p.entryDateIst)}</div>
            </td>
            <td style="font-family:monospace;"><b>${p.quantity} sh</b> @ ₹${Number(p.entryPrice).toFixed(2)}</td>
            <td style="font-family:monospace;">
              <b>₹${Number(p.lastPrice).toFixed(2)}</b>
              <div style="font-size:0.69rem; color:#94a3b8;">High ₹${Number(p.highestPriceSeen).toFixed(2)} · ${escAlgo(p.priceSource || 'Live')}</div>
            </td>
            <td style="font-family:monospace;" class="${Number(p.pnlPct) >= 0 ? 'portfolio-positive' : 'portfolio-negative'}">
              <b>${fmtAlgoInr(p.pnlInr)} (${fmtAlgoSignedPct(p.pnlPct)})</b>
              <div style="font-size:0.7rem;">${Number(p.rMultiple) >= 0 ? '+' : ''}${Number(p.rMultiple).toFixed(2)}R</div>
            </td>
            <td style="font-family:monospace; font-size:0.74rem;">
              <div>SL: <b style="color:${p.breakevenLocked ? '#34d399' : '#f87171'};">₹${Number(p.activeStopLoss).toFixed(2)}</b> ${p.breakevenLocked ? '🛡️ BE' : ''}</div>
              <div>T1: ₹${Number(p.target1).toFixed(1)} ${p.target1Booked ? '✓' : ''} · T2: ₹${Number(p.target2).toFixed(1)}</div>
            </td>
            <td>
              <span class="tbl-badge ${actCls}">${escAlgo(p.pendingActionLabel)}</span>
              <div style="font-size:0.71rem; color:#cbd5e1; margin-top:2px;">${escAlgo(p.pendingActionMessage)}</div>
              <div style="font-size:0.68rem; color:#94a3b8;">WhatsApp Reminders Sent: <b>${p.reminderCount}</b></div>
            </td>
            <td>
              <div style="display:flex; flex-direction:column; gap:0.25rem;">
                ${!p.target1Booked ? `<button type="button" class="btn-table-action" style="font-size:0.7rem; color:#34d399;" onclick="algoPositionAction('${escAlgo(p.id)}','book-t1')">🎯 Book 50% + BE</button>` : ''}
                ${!p.breakevenLocked ? `<button type="button" class="btn-table-action" style="font-size:0.7rem; color:#38bdf8;" onclick="algoPositionAction('${escAlgo(p.id)}','lock-be')">🛡️ Lock BE</button>` : ''}
                <button type="button" class="btn-table-action" style="font-size:0.7rem;" onclick="algoPositionAction('${escAlgo(p.id)}','resend-whatsapp')">📲 Send WhatsApp</button>
                <button type="button" class="btn-table-action" style="font-size:0.7rem; color:#f87171;" onclick="algoPositionAction('${escAlgo(p.id)}','close')">✓ Mark Sold</button>
              </div>
            </td>
          </tr>
        `;
      }).join('');
    }
  }

  // 4. WhatsApp Dispatch Outbox / Audit Log
  const logBody = document.getElementById('algo-log-tbody');
  if (logBody) {
    const logs = snap.recentAlerts || [];
    if (logs.length === 0) {
      logBody.innerHTML = '<tr><td colspan="6" class="portfolio-empty">No WhatsApp messages dispatched yet. Click <b>📲 Send Test WhatsApp</b> above to verify delivery to +918008439238.</td></tr>';
    } else {
      logBody.innerHTML = logs.slice(0, 25).map(l => `
        <tr>
          <td style="font-family:monospace; font-size:0.72rem; white-space:nowrap;">${escAlgo(l.sentAtIst)}</td>
          <td><span class="tbl-badge ${l.alertType === 'CUT_LOSS' ? 'extreme-bad' : l.alertType === 'BUY_NOW' || l.alertType.startsWith('BOOK_') ? 'strong-buy' : 'buy'}">${escAlgo(l.alertType)}</span></td>
          <td><b>${escAlgo(l.symbol)}</b><div style="font-size:0.69rem; color:#94a3b8;">${escAlgo(l.phoneNumber)}</div></td>
          <td style="font-size:0.72rem; white-space:pre-line; max-width:380px;">${escAlgo(l.messageText)}</td>
          <td style="font-size:0.72rem;">
            <span class="tbl-badge ${l.delivered ? 'strong-buy' : 'hold'}">${l.delivered ? '✅ Delivered' : '📲 Queued / wa.me'}</span>
            <div style="font-size:0.68rem; color:#94a3b8; margin-top:2px;">${escAlgo(l.deliveryDetail)}</div>
          </td>
          <td><a href="${escAlgo(l.waMeLink)}" target="_blank" rel="noopener" class="btn-table-action" style="text-decoration:none; font-size:0.7rem; color:#4ade80; border-color:rgba(74,222,128,0.45); white-space:nowrap;">💬 Open WhatsApp</a></td>
        </tr>
      `).join('');
    }
  }
}

document.addEventListener('DOMContentLoaded', () => {
  loadAlgoTradeDashboard(false);
  algoTradeAutoPollTimer = setInterval(() => {
    const panel = document.getElementById('algotrade-panel');
    if (panel && !panel.hidden) loadAlgoTradeDashboard(false);
  }, 30000);
});
