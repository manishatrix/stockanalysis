# BharatStock AI | Quant Swing & Positional Trading Decision Desk (NSE / BSE)

**BharatStock AI** is an ASP.NET Core (.NET 10) quantitative trading decision-support platform for Indian equities (**Nifty 500**). It combines live technical analysis, auto-detected macro market regimes, a **Self-Evolving 500-Stock Genetic Strategy Engine**, **Live Internet News Sentiment (with optional Google Gemini AI)**, **Multi-Source Recent Financials (`Screener.in` + `Yahoo Finance`)**, historical backtesting, capital-based position sizing, and **local multi-user portfolio persistence** across devices.

> **Disclaimer:** This platform is a quantitative research and decision-support tool. Backtested metrics, probabilities, and AI sentiment scores are not financial advice or guaranteed returns.

---

## ✨ Core Features

### 1. Opening Multi-User Profile Screen & Local Server Persistence
- **Welcome / Name Selector Page**: Prompts for your name on app open and lists existing saved profiles on the server for one-click sign-in.
- **Cross-Device Local Storage**: Saves each person's **Portfolio Positions**, **Capital & Risk Settings**, **Paper Trades**, **Trade Journal**, and **Price/RSI/Quality Alerts** directly on the host machine under `data/users/<name>.json`.
- **Switch User Anytime**: Use the header **`👤 <Name> · Switch`** control to switch between multiple people's portfolios without restarting the server.

### 2. Startup Evolution Gate & Fresh Dashboard Loading
- Opening the app warms up and runs a **fresh Evolution Lab pass** first (with a live progress overlay showing generation count, stocks validated, best fitness, and elapsed time — plus an optional *Skip & Load Dashboard Now* button), clears stale in-memory caches, and loads live dashboard data.

### 3. Self-Evolving Nifty 500 Strategy Research Engine (Evolution Lab)
- **Genetic Algorithm Search**: Evolves ~25-gene `StrategyGenome` rule-sets across **11 Swing** and **9 Positional** strategy families (`MomentumBreakout`, `EmaPullback`, `VolatilityContractionBreakout`, `CrossSectionalMomentumBreakout`, `LowVolMomentumPullback`, `MeanReversionOversoldBounce`, `Stage2TrendFollowing`, `RiskAdjustedMomentumFactor`, `DualMomentumSectorLeader`, etc.).
- **Default High-Quality Configuration**:
  - Population Size: `64`
  - Generations / Seed: `30`
  - Multi-Seed Search: `4` seeds (`20261128, 133742, 424242, 777333` — 120 total generations, 7,680 candidates tested per run; auto-rolls fresh seeds on repeat manual runs + **🎲 New Seeds** button)
  - History Range: `5 Years` (full market cycle)
  - Chronological Walk-Forward Folds: `4` (with 5-bar embargo gap)
  - Untouched Final Holdout: `20%` (~1 full unseen year)
- **Target Market Regime Evolution**: Run Evolution in **`🌐 All Regimes (Auto)`** (default) or target a specific mode (**`🚀 Strong Bullish`**, **`🐂 Weak Bullish`**, **`🦀 Sideways`**, **`🐻 Bearish`**). Each regime keeps its own saved Evolution slot without overwriting others.
- **Realistic Indian Delivery Cost Simulation**: Models next-day open fills, conservative stop-loss-first intrabar collision rules, discount brokerage (0.03% capped at ₹20/order), STT (0.10%/side), NSE transaction charges, SEBI fee, stamp duty (0.015%), 18% GST, slippage, max 12 concurrent positions, and 25% sector concentration caps.
- **Strict Statistical Approval Gate**: Computes multi-fold Walk-Forward metrics, untouched Holdout performance, **Probability of Backtest Overfitting (PBO)**, Bayesian Laplace-smoothed unseen win probabilities (`Prob`), and per-stock backtest net return (`BT`), labeling each of the 501 stocks honestly as **`APPROVED FOR PAPER TRADING`**, **`REJECTED`**, or **`INSUFFICIENT EVIDENCE`**.
- **Checkpoints & Permanent Registry**: Persists experiment history under `data/evolution/experiments/` and approved algorithms under `data/evolution/approved_registry.json`.

### 4. Today's Top Picks — Unified Buy Conviction Ranking
- Synthesizes **Live Technical Quality**, **Entry Zones & No-Chase Limits**, **Multi-Timeframe Alignment**, **Sector Strength**, **Evolution Lab Unseen Validation** (matched to the active market regime), **Live Internet News Trend**, **Recent Financials Health**, and **Your Capital Position Sizing** into a single 0–100 ranked buy list (`🔥 TOP BUY TODAY`, `✅ STRONG CANDIDATE`, `👀 WAIT PULLBACK`, `⛔ AVOID`).
- Severe red flags (**`Extremely Bad News`** or **`Pathetic` Financials**) automatically block a stock from being promoted to `🔥 TOP BUY TODAY`.
- Switching market regimes in the top bar automatically refreshes **Today's Top Picks**.

### 5. Live Internet News Trend (Fresh ≤14d + Optional Google Gemini AI)
- Scours **Google News India RSS (`when:14d`)** and **Yahoo Finance News** in parallel, strictly dropping stale articles older than 21 days.
- Classifies each stock into **`Extremely Good News`**, **`Good News`**, **`Neutral`**, **`Bad News`**, or **`Extremely Bad News`** (`-100` to `+100`) with a **`🔥 TRENDING`** detector and clickable live headlines with relative timestamps.
- **Optional Google Gemini AI Integration**: Click **`✨ Setup Gemini AI`** in the header to paste a Google AI Studio Gemini API key (`gemini-2.5-flash` default, or `gemini-2.5-pro`). When enabled, fresh news for **Market Analysis** and the **Top 25 Picks** is semantically analyzed by Gemini AI to understand real shareholder impact.
- **Cost & Quota Protection (Max 2×/Day)**: Persists news, Gemini analysis, and financials on disk under `data/intelligence_cache/` with a **12-hour TTL** and hard **2 live fetches per stock per IST day** cap — surviving app restarts and manual refreshes.

### 6. Multi-Source Recent Financials Health
- **Multi-Source Pipeline**: Fetches recent quarterly & annual Indian filings from **Screener.in (Consolidated → Standalone fallback)** as primary source, with **Yahoo Finance Fundamentals Timeseries** as automatic fallback.
- Grades Revenue YoY growth, Net Profit YoY growth, margins, consecutive profitable quarters, Debt-to-Equity, Operating Cash Flow, and **ROCE / ROE / P/E** into **`Excellent`** (≥78), **`Good`** (55–77), **`Bad`** (35–54), or **`Pathetic`** (<35).

### 7. Market Analysis, Macro Regime Radar & Nifty 500 Scanner
- **Auto Macro Regime Radar**: Live detection from **NIFTY 50** (vs 50/200 EMA & 52W High), **India VIX**, and **Nifty 500 Breadth / Advance-Decline ratio** (`Strong Bullish`, `Weak Bullish`, `Sideways`, `Bearish`), with manual override and *Reset to Auto*.
- **Swing (3–15D) & Positional (3–8W) Technical Engines**: 100-point Trade Quality Score, 5-level Entry-Zone & No-Chase Matrix, structural Stop Loss (with wide-stop warnings), Target 1 & Target 2, Multi-Timeframe Confirmation (`4H/Daily/Weekly` or `Daily/Weekly/Monthly`), EMA 20/50/200, RSI(14), MACD(12,26,9), ATR(14), and Volume Multiplier.
- **Interactive Dark-Theme Charts**: TradingView Lightweight Charts candlestick + volume histogram with EMA overlays and horizontal Entry/No-Chase/SL/Target markers.
- **Nifty 500 Scanner**: Progressive 501-stock scanner with live **stock/symbol/sector search**, category pills, Swing/Positional signal filters, Algo Approved filter, sortable Volume Multiplier, and one-click `+ Add Position`.

### 8. Backtesting, Paper Trading, Trade Journal, Portfolio & Alerts
- **Single-Stock Walk-Forward Backtester**: Configurable range, capital, risk %, brokerage/taxes, slippage, equity curve, R-multiple distribution, regime breakdown, and full trade log.
- **Capital Position Sizer**: Calculates exact share quantity from account capital, risk % per trade, max portfolio exposure, max sector exposure, and max concurrent positions.
- **Paper Trading & Journal**: Open simulated trades directly from signals or Top Picks, refresh live prices, and close trades into your Trade Journal with realized P&L and R-multiples.
- **Sector Strength & Price/RSI/Quality Alerts**: Real-time sector rankings and configurable alerts with toast notifications.

---

## 🛠️ Prerequisites & Running the Application

- **.NET 10 SDK** (`net10.0`)

Run locally:
```powershell
dotnet run --launch-profile http
```

Open in your browser:
```text
http://localhost:5000
```

To access from another device on the same Wi-Fi/LAN (so multiple people can use their profiles from phones/laptops), bind to all interfaces:
```powershell
dotnet run --urls "http://0.0.0.0:5000"
```
Then open `http://<your-pc-local-ip>:5000` from the other device.

### Optional: Configuring Google Gemini AI
You can configure your Gemini API key in any of three ways (priority order):
1. **In the Web UI**: Click **`✨ Setup Gemini AI`** in the top header and save your key (stored locally in `data/app_settings.json`).
2. **Environment Variable**: Set `GEMINI_API_KEY`.
3. **`appsettings.json`**: Add `"Gemini": { "ApiKey": "...", "Model": "gemini-2.5-flash" }`.

---

## 🧪 Running Unit Tests

```powershell
dotnet test IndianStockAnalyzer.Tests/IndianStockAnalyzer.Tests.csproj
```

Covers technical scoring, entry zones, stop-loss preservation, position sizing, conservative stop-first backtesting, causal indicator invariance, walk-forward embargo & holdout splits, regime-targeted genetic operators, concurrent file persistence, multi-user profile isolation, stale-news filtering, Gemini AI JSON parsing, Screener.in HTML parsing, and the 12-hour twice-daily cache cap (**28 unit tests**).

---

## 📁 Project Structure & Local Data Directories

```text
stockanalysis/
├── Program.cs                              # ASP.NET Core minimal API & DI setup
├── Models/
│   ├── StockModels.cs                      # Quotes, indicators, signals, news, financials, Top Picks
│   ├── EvolutionModels.cs                  # StrategyGenome, EvolutionConfig, WalkForward & Stock reports
│   └── UserProfileModels.cs                # Multi-user portfolio, risk, paper trades, journal & alerts
├── Services/
│   ├── StockDataService.cs                 # Core stock analysis, watchlist scan & Unified Top Picks
│   ├── StockIntelligenceService.cs         # Fresh news, Gemini AI analyzer, Screener.in + Yahoo financials
│   ├── TechnicalAnalysisService.cs         # Indicators, Swing/Positional signals, MTF & Quality Score
│   ├── BacktestService.cs                  # Single-stock walk-forward backtester
│   ├── PositionSizingService.cs            # Risk & exposure-capped share sizing
│   ├── UserProfilePersistenceService.cs    # Per-user local disk persistence (data/users/)
│   ├── AppSettingsService.cs               # Local Gemini API key persistence (data/app_settings.json)
│   └── Evolution/                          # Modular 500-stock self-evolving genetic research engine
├── wwwroot/
│   ├── index.html                          # Single-page multi-tab dashboard + Welcome & Startup overlays
│   ├── css/dashboard.css                   # Dark trading-desk styling
│   └── js/                                 # dashboard.js, evolution-lab.js, top-picks.js, trading-workbench.js
├── IndianStockAnalyzer.Tests/              # xUnit test suites (EvolutionEngineTests & TradingEngineTests)
└── data/
    ├── nifty500.csv & nifty50.csv          # Official NSE constituent lists (501 symbols)
    ├── ohlcv_cache/                        # 12-hour local OHLCV historical cache
    ├── intelligence_cache/                 # 12-hour / max 2x-daily news, Gemini & financials cache
    ├── evolution/                          # Experiment checkpoints & permanent approved_registry.json
    ├── users/                              # Per-person portfolio & workbench JSON files
    └── app_settings.json                   # Local optional Gemini API settings (not tracked)
```

---

## 📡 REST API Reference

### Market Analysis, Scanner & Top Picks
- `GET /api/stocks/{symbol}?range=1y&regime=auto&refreshFromSource=false` — Full OHLCV, indicators, Swing & Positional trade plans, Algo confirmation, Live News Trend, and Recent Financials.
- `GET /api/stocks/{symbol}/intelligence?refresh=false` — Live Internet News Sentiment & Recent Financials health report.
- `GET /api/watchlist?regime=auto` — Progressive 501-stock Nifty 500 scanner rows.
- `GET /api/watchlist/status?regime=strong_bullish` — Live scan progress counter.
- `GET /api/market-regime` — Auto-detected macro regime (NIFTY 50, India VIX, Nifty 500 breadth, A/D ratio).
- `GET /api/sectors?regime=auto` — Nifty 500 sector strength rankings.
- `GET /api/recommendations/today?regime=auto&capital=500000&riskPct=1.0&refresh=false` — Unified Today's Top Picks rankings.
- `GET /api/search?q={query}` — Stock symbol/name/sector autocomplete.
- `GET /api/market-status` — Live NSE/BSE IST session status.
- `POST /api/position-size` — Capital-based position sizing calculator.
- `POST /api/backtest` — Single-stock walk-forward historical backtest.
- `POST /api/dashboard/refresh-cache` — Clears in-memory market/watchlist caches.

### Evolution Lab
- `GET /api/evolution/current` — Active/latest evolution experiment state, KPIs, walk-forward report & generation history.
- `POST /api/evolution/start?ifNotRunning=false` — Launch a new evolution experiment (supports `targetMarketRegime`).
- `POST /api/evolution/pause` / `POST /api/evolution/resume` / `POST /api/evolution/cancel` — Experiment lifecycle controls.
- `GET /api/evolution/stocks` — Independent 501-stock research reports.
- `GET /api/evolution/readiness` — 501-stock historical data quality & readiness audit.
- `GET /api/evolution/experiments` — Saved experiment history for comparison.
- `GET /api/evolution/approved` — Permanent registry of validated algorithms.

### Multi-User Profiles & AI Settings
- `GET /api/users` — Lists saved user profiles on the server.
- `POST /api/users/select` — Loads or creates a user profile by name (`{ "name": "..." }`).
- `GET /api/users/{userId}` & `PUT /api/users/{userId}` — Loads/saves a user's portfolio positions, risk settings, paper trades, trade journal, and alerts.
- `GET /api/settings/ai` & `POST /api/settings/ai` — Checks or updates local Google Gemini AI settings.

---

Constituent CSVs (`data/nifty500.csv` and `data/nifty50.csv`) are sourced from [Nifty Indices](https://www.niftyindices.com/). Refresh them when index constituents change.

`manishatrix` is the code and repo owner.
