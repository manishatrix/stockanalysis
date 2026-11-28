# BharatStock AI | Indian Stock Swing & Positional Trading Analyzer

A modern, high-performance C# ASP.NET Core web application that fetches real-time and historical Indian stock pricing and volume data from free public feeds (Yahoo Finance / NSE), computes algorithmic technical indicators, and generates precision **Entry Points, Stop Losses (Exit), and Target Prices** for **Swing Trading (3-15 days)** and **Positional Trading (3-8 weeks)**.

---

## 🚀 Key Features

1. **Free Indian Stock Data Feed**:
   - Fetches live market prices, daily OHLCV (Open, High, Low, Close, Volume), 52-week High/Low, and historical candlestick series directly from public financial feeds for NSE stocks (`RELIANCE.NS`, `TCS.NS`, `INFY.NS`, `HDFCBANK.NS`, `TATAMOTORS.NS`, `HAL.NS`, `ZOMATO.NS`, etc.).
   - Autocomplete & search support for any NSE/BSE stock ticker.

2. **Swing vs Positional Trading Engines**:
   - **⚡ Swing Trading (3 - 15 Days)**:
     - Short-term momentum & pullback strategies using EMA 20 and EMA 50.
     - Dynamic Stop Loss anchored below 20-day swing lows or 1.4x ATR (2% - 5.5% risk limit).
     - Target 1 (1.6x RRR) and Target 2 (2.8x RRR).
   - **🎯 Positional Trading (3 - 8 Weeks)**:
     - Stage-2 structural trend following using EMA 50 and EMA 200 (Golden Cross alignment).
     - Structural Stop Loss below the 50-day EMA or multi-week support minus 1.0 ATR.
     - Multi-week targets (10% - 25%+ upside potential).
   - Both engines apply the selected market regime; positional signals use a separate range-support/ceiling strategy in sideways markets and capital-preservation rules in bearish markets.

3. **Technical Analysis Engine**:
   - **EMAs**: 20 EMA (Swing), 50 EMA (Positional), 200 EMA (Structural Baseline).
   - **RSI (14)**: Wilder's smoothed momentum oscillator with oversold (<35) and bullish power regimes (50-70).
   - **MACD (12, 26, 9)**: Fast/Slow lines, Signal line, and Histogram momentum expansion.
   - **Volume Multiplier**: Latest volume divided by the integer-truncated arithmetic mean of the latest 20 daily-bar volumes (including the latest bar), rounded to two decimals. The dashboard highlights ≥1.35x; the scanner's institutional-volume filter includes ≥1.3x. Click the scanner's Volume Multiplier heading to sort high-to-low or low-to-high.
   - **ATR (14)**: Volatility-adjusted stop-loss and profit target sizing.
   - **Support & Resistance**: Dynamic 20-day and multi-week swing pivot points.

4. **Interactive Bloomberg / TradingView Dark Theme Dashboard**:
   - TradingView Lightweight Candlestick Chart with Volume histogram.
   - Interactive overlays for EMA 20 (Cyan), EMA 50 (Orange), EMA 200 (Purple).
   - Horizontal visual price markers for **Suggested Entry (Blue)**, **Stop Loss (Red)**, **Target 1 (Green)**, and **Target 2 (Gold)**.
   - Live Trade Quality Checklist (Trend, Momentum, Volume, Risk/Reward).
   - Paginated Nifty 500 scanner with progressive analysis, quick filters, and independent Swing/Positional signal filters.

5. **Personal Portfolio Tracker**:
   - Add stocks by NSE/BSE ticker or a matching stock name, with buy price and share quantity.
   - Review current value, unrealized profit/loss, the nominal break-even exit price, and the active model stop-loss and targets.
   - Refreshes prices and trade plans from the stock-analysis source, bypassing the app's short-lived response cache. If a forced source refresh fails, the tracker reports the error and marks any retained quote as stale instead of substituting synthetic data. Positions are stored in browser local storage on the current device and are not synced to a server.
   - The break-even level excludes taxes, brokerage, and slippage; market gaps and execution prices can still result in a loss.

---

## 🛠️ Running the Application

The web server runs locally on **`http://localhost:5000`**.

To run manually:
```powershell
dotnet run --launch-profile http
```

Then open your browser and navigate to:
```
http://localhost:5000
```

---

## 📡 REST API Reference

- `GET /api/stocks/{symbol}?range=1y` - Fetch full OHLCV history, technical indicators, and both Swing & Positional trade plans for any stock.
- `GET /api/watchlist` - Returns all Nifty 500 constituent rows immediately and updates their analysis progressively. The current official CSV snapshot contains 501 unique symbols.
- `GET /api/watchlist/status?regime=bullish` - Returns scanner progress for the selected market regime.
- `GET /api/search?q={query}` - Autocomplete search for Indian stocks.
- `GET /api/market-status` - Returns live NSE/BSE IST market hours status.

The scanner constituent files are stored in `data\nifty500.csv` and `data\nifty50.csv`, sourced from [Nifty Indices](https://www.niftyindices.com/). Refresh these files from the official site when constituents change.

manishatrix is the code and repo owner 
