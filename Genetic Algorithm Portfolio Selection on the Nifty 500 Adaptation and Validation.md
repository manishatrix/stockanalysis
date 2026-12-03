# Genetic Algorithm Portfolio Selection on the Nifty 500

*Adapting the uploaded notebook to Indian equities: design changes, pitfalls, and a validation plan. Prepared 3 December 2026.*

## 1. Summary

The uploaded notebook evolves a 6-stock, long-only portfolio from 15 hand-picked US large caps, using Sharpe ratio minus drawdown and concentration penalties as fitness. Moving this to the Nifty 500 is not a ticker swap. The universe grows from 15 to roughly 500 names, which changes the search problem, the statistical risk, and the data requirements. India also brings different costs, taxes, risk-free rate, liquidity conditions and price-limit behaviour.

Three conclusions:

- **The main danger is data snooping.** Searching 500 stocks for the highest historical Sharpe will almost always find noise that looks like skill. The original notebook's headline result (58.5% CAGR out-of-sample) was already unreliable because the 15 tickers were chosen with hindsight. A 500-stock universe makes the in-sample result even more flattering and the out-of-sample result less likely to hold.
- **Several parameters must change.** The risk-free rate, trading days, transaction costs, position count, weight limits, and the mutation settings were all tuned for a 15-stock problem.
- **Validation must be walk-forward and compared against random and simple baselines.** A single train/test split is not enough.

**Your data.** Your Nifty 500 history starts in 1999, about 27 years. The original notebook used 2015 onward; sections 11 to 21 use the full history for walk-forward validation, regime coverage and a final hold-out, and keep a five-year fallback.

*Note: this is a methodology writeup. I have not run the code on Nifty 500 data, so no performance numbers are claimed here.*

## 2. How the original notebook works

Each chromosome is a vector of genes, one per stock. A repair function keeps the top N genes, applies a minimum and maximum weight, and normalises to 100%. Fitness is Sharpe ratio less 0.5 times maximum drawdown less 0.1 times the Herfindahl concentration. Selection is by tournament, with elitism, blend crossover and Gaussian mutation. The portfolio is evolved on 2015 to 2022 and evaluated on 2023 onwards with monthly rebalancing and a 0.10% cost per unit traded. That is a single split with about eight years of training data; your history from 1999 supports a much stronger design (section 18).

## 3. Universe and data for the Nifty 500

**Constituents.** NSE publishes the current Nifty 500 list as a CSV on niftyindices.com. Yahoo Finance uses the `.NS` suffix for NSE tickers.

```python
import pandas as pd

url = "https://niftyindices.com/IndexConstituent/ind_nifty500list.csv"
n500 = pd.read_csv(url)
TICKERS = [s + ".NS" for s in n500["Symbol"]]   # e.g. RELIANCE.NS, M&M.NS
```

**Benchmark.** Use a Nifty 500 *total return* index if you can get it from NSE. The notebook's stock prices use `auto_adjust=True`, which includes dividends, so comparing against a price-only index understates the benchmark. Yahoo's `^CRSLDX` (Nifty 500 price index) is a convenient fallback, but verify that it downloads reliably, and treat it as price-only. Also include an equal-weight Nifty 500 baseline built from the same data.

**Survivorship bias.** The list above is today's membership. Stocks that were delisted, merged or dropped from the index are missing, and stocks that rose into the index are over-represented. This is the same bias as the US notebook, spread across more names. The proper fix is point-in-time membership, using NSE's historical reconstitution announcements (the index is reconstituted semi-annually) or a paid data source such as CMIE Prowess or NSE data products.

**A bug that gets worse at scale.** The notebook does `prices.ffill().dropna()`. With 15 mature stocks that is harmless. With 500 stocks, any recent IPO or listing makes `dropna()` truncate the entire dataset to that stock's first trading day. Instead, require a minimum history per stock (for example three years), drop only those stocks, and handle the rest with a mask, so the sample is not silently shortened.

**Data quality.** Yahoo's NSE data has occasional gaps, bad split or bonus adjustments, and stale prices. Check for single-day moves above about 40% and for runs of zero returns. Indian stocks have daily price bands (commonly 5%, 10% or 20%), and illiquid names can show repeated zero-return days that make volatility look artificially low and Sharpe artificially high.

## 4. The search-space and overfitting problem

Choosing 6 stocks from 500 gives about 2×10¹³ combinations before weights. Choosing 20 gives on the order of 10³⁵. A genetic algorithm explores a tiny fraction of that, but it is very good at finding the combinations whose past returns happen to be unusually smooth.

In plain terms: the more candidates you search, the higher the best in-sample Sharpe you will find even if every stock is a pure random walk. The standard error of a Sharpe ratio estimated from about eight years of daily data is already roughly 0.35, and the maximum of many noisy estimates is biased upward. Expect the train-to-test gap to be large.

Ways to reduce the damage:

- **Shrink the candidate set first** with objective, non-return-based filters (see section 6), so the GA does not search all 500 names.
- **Hold more stocks.** With 6 stocks the GA is effectively picking winners. With 20 to 30 stocks and tighter caps, the optimiser has less room to chase noise.
- **Use a robust fitness.** Average (or take the minimum of) Sharpe across several rolling sub-windows inside the training period, rather than one full-period Sharpe.
- **Report a deflated Sharpe ratio** (Bailey and López de Prado), which adjusts for the number of configurations tried.

## 5. Parameter changes for India

| Setting | Original | Suggested for Nifty 500 | Reason |
| --- | --- | --- | --- |
| Tickers | 15 US names | \~500 `.NS` tickers, filtered | Universe |
| Benchmark | SPY | Nifty 500 TRI (or `^CRSLDX` price index) | Local, and dividend-consistent |
| Risk-free rate | 3% | About 6.5% to 7.5% | 10-year G-sec yields moved between roughly 6.5% and 7.4% during 2026 |
| Trading days | 252 | About 250 | NSE trading calendar is slightly shorter; compute from your data |
| Number of stocks | 6 | 15 to 30 | Less noise-chasing, more diversification |
| Max weight | 30% | 6% to 10% | Realistic for liquidity and risk |
| Min weight | 3% | 1% to 2% | Consistent with more names |
| Sector cap | none | 20% to 25% per sector | Financials and IT dominate Indian indices |
| Transaction cost (per side) | 0.10% | About 0.15% for liquid large caps; 0.3% to 0.5% or more for small caps | See below |
| Population / generations | 400 / 150 | 1,500+ / 300+ | Much larger search space |
| Mutation rate | 0.20 per gene | About 2/N per gene | See below |
| Mutation scale | 0.10 | About 0.01 to 0.02 | See below |

**Risk-free rate.** The 10-year government bond yield has been volatile in 2026, trading around 6.7% in mid-year and above 7.3% by late October. Use a value consistent with your test period, or better, a time-varying series rather than a constant. With data from 1999 a time-varying series is essential, because yields moved widely over that span. The notebook's constant 3% would badly flatter Sharpe ratios in India.

**Transaction costs.** On delivery trades, Securities Transaction Tax is charged at 0.1% on each side. Stamp duty, exchange fees, GST and brokerage come on top, and market impact in smaller stocks can exceed all of these combined. The figures above are approximations: check a broker contract note for your actual charges, and add a liquidity-dependent impact term rather than one flat rate.

**Taxes.** Short-term gains on listed equity (held 12 months or less) are taxed at 20%, and long-term gains above ₹1.25 lakh a year at 12.5%, plus surcharge and cess, under rules as reported in early 2026. A monthly-rebalanced strategy realises mostly short-term gains, so the after-tax drag is material and should be modelled. Proposals to change these rates have been discussed ahead of Budget 2027-28, but none has been confirmed, so verify the current rules before relying on them.

## 6. Making the GA suitable for 500 names

**Pre-filter the universe.** Before the GA runs, remove stocks that fail a liquidity test (for example, median daily traded value below a threshold such as ₹5 to 10 crore), have fewer than three years of history, or show many zero-return days. Keep this filter independent of past returns; otherwise you reintroduce hindsight.

**Fix the mutation operator.** In the original, 20% of genes receive noise with a standard deviation of 0.10. With 15 genes that is a modest perturbation. With 500 genes, about 100 genes get noise each time, and the positive ones are as large as the real portfolio weights (roughly 0.02 to 0.10). Mutation therefore rewrites the portfolio almost at random. Scale the mutation rate to about two genes per child and shrink the noise.

**Consider a better encoding.** Selecting the top-N of 500 continuous genes ties "which stocks" to "how much". A cleaner design uses a chromosome made of a set of N stock indices plus a weight vector. Crossover then swaps members of the sets, and mutation replaces one stock or nudges weights.

**Vectorise fitness.** Evaluate the whole population at once with a matrix product of the returns matrix and the weights matrix, instead of a Python loop per individual. This matters at 500 assets and 1,500 individuals.

**Improve the fitness function.**

- Add a turnover or cost term, since costs never entered the original fitness.
- Consider Calmar or Sortino alongside Sharpe, or a drawdown measure such as CVaR.
- Add a sector-cap penalty and a liquidity-participation constraint.

A sketch of the revised settings:

```python
BENCHMARK        = "^CRSLDX"      # replace with a TRI series if available
RISK_FREE_RATE   = 0.07
TRADING_DAYS     = 250
NUMBER_OF_STOCKS = 20
MAX_STOCK_WEIGHT = 0.10
MIN_STOCK_WEIGHT = 0.02
TRANSACTION_COST = 0.0015         # liquid names; use a cost model for others
POPULATION_SIZE  = 1500
GENERATIONS      = 300
MUTATION_RATE    = 2 / len(TICKERS)   # per gene
MUTATION_SCALE   = 0.015
```

## 7. Validation plan

**Walk-forward testing.** Re-optimise on a rolling window (for example five years), trade the next 12 months, then roll forward and repeat. Chain only the out-of-sample segments. This tests the *process*, not one lucky set of weights.

```python
def walk_forward(returns, train_years=5, test_months=12):
    out, start = [], returns.index[0]
    while True:
        train_end = start + pd.DateOffset(years=train_years)
        test_end  = train_end + pd.DateOffset(months=test_months)
        if test_end > returns.index[-1]:
            break
        train = returns.loc[start:train_end]
        test  = returns.loc[train_end:test_end]
        w, _, _ = run_genetic_algorithm(train)       # your GA
        out.append(simulate_rebalanced_portfolio(test, w)[0])
        start += pd.DateOffset(months=test_months)
    return pd.concat(out)
```

**Baselines the GA must beat, after costs and tax:**

1. Equal-weight Nifty 500 (and the Nifty 500 TRI).
2. Thousands of random 20-stock portfolios drawn from the same filtered universe. Report where the GA falls in that distribution; if it is not clearly in the top few percent, it has no demonstrated edge.
3. A simple optimiser (minimum variance or maximum Sharpe with Ledoit-Wolf shrinkage and weight caps).
4. A transparent factor index such as a momentum or low-volatility index from NSE.

**Statistics to report.** Sharpe with a bootstrap confidence interval, the deflated Sharpe ratio, the train-to-test Sharpe gap, turnover, after-tax return, and performance by market regime.

**Regime awareness.** Indian equities have been through very different phases, including the 2020 crash, the 2021 to 2024 mid- and small-cap boom, and corrections since. A single test window dominated by one regime says little about the method. Walk-forward results across several regimes are more informative.

## 8. Practical risks specific to India

- **Liquidity and impact.** The Nifty 500 includes names with thin trading. Backtests that assume you can trade any weight at the closing price will overstate returns.
- **Corporate actions and data errors.** Bonus issues, demergers and delistings are a common source of silent errors in free data.
- **Circuit limits.** Stocks that hit price bands can be impossible to trade at the modelled price.
- **Concentration by sector.** Banks and IT make up a large share of the index, so unconstrained optimisation can quietly load on a few sectors.
- **Rules for advice.** Using this for your own money is a different matter from publishing stock recommendations to others, which can fall under SEBI's research analyst and investment adviser rules.

## 9. Implementation checklist

1. Load Nifty 500 constituents and map to `.NS` tickers.
2. Download prices and volumes; clean bad ticks and unadjusted splits.
3. Apply history, liquidity and zero-return filters per stock; do not truncate the whole panel.
4. Replace the settings in section 5; use a time-varying risk-free series.
5. Fix mutation and vectorise the fitness function.
6. Add sector, liquidity and turnover terms.
7. Run walk-forward validation against the baselines in section 7.
8. Model costs and Indian capital gains tax explicitly.
9. Report deflated Sharpe and confidence intervals, not just CAGR.

## 10. Bottom line

A genetic algorithm is a reasonable tool for a constrained portfolio search, and scaling it to the Nifty 500 is feasible. But the larger the universe, the more the in-sample result reflects the search rather than the stocks. Treat any strong backtest as a hypothesis, and trust it only if it survives walk-forward testing, random-portfolio comparison, realistic costs and taxes. This document is educational and is not investment advice; I'm not a financial advisor or a registered adviser in India.

## 11. Part II: A refined GA for swing trading on the Nifty 500

*This part replaces the stock-weight search of sections 2 to 7 with a rule-learning design that suits swing trading (holding days to a few weeks) and daily data from 1999 (with a five-year fallback in section 19). Everything below is a design and an unrun code sketch, not a tested system or a result.*

### 11.1 What changes and why

The original GA chooses *which stocks* and *how much of each* for the whole test period. Three problems follow for swing trading on 500 names:

- **The search space is huge and mostly noise.** Roughly 500 genes and a few thousand daily observations invite the optimiser to memorise past winners.
- **The output is a list of hindsight winners**, not a repeatable procedure. It says nothing about what to hold next month.
- **It is not swing trading.** Fixed weights rebalanced monthly are a buy-and-hold tilt.

The refined design evolves a *trading rule* instead: how to score every stock each day and how to turn the scores into positions. A genome has about a dozen genes. On every rebalance date the same genome is applied to whichever stocks pass the liquidity filters, so what the GA learns can carry to stocks and periods it was not fitted on.

### 11.2 Chromosome (12 genes)

| # | Gene | Range | Role |
| --- | --- | --- | --- |
| 1 | w\_mom20 | -1 to 1 | Weight on 20-day momentum rank |
| 2 | w\_mom60 | -1 to 1 | Weight on 60-day momentum rank |
| 3 | w\_rs60 | -1 to 1 | Weight on 60-day return relative to the Nifty 500 |
| 4 | w\_rev5 | -1 to 1 | Weight on 5-day reversal (negative of the 5-day return) |
| 5 | w\_trend | -1 to 1 | Weight on price versus its 50-day average |
| 6 | w\_lowvol | -1 to 1 | Weight on low 20-day volatility |
| 7 | w\_volsurge | -1 to 1 | Weight on volume versus its 20-day average |
| 8 | K | 10 to 30 (integer) | Number of positions |
| 9 | R | 5 to 21 (integer) | Trading days between rebalances |
| 10 | stop\_atr | 1.5 to 4.0 | Stop distance in multiples of 14-day ATR |
| 11 | rank\_buffer | 1.0 to 2.5 | Hold an existing name while its rank is within buffer x K |
| 12 | regime\_exposure | 0 to 1 | Share of capital invested when the Nifty 500 is below its 100-day average |

Feature weights are normalised so their absolute values sum to 1, which keeps the score scale constant. Integer genes are rounded after crossover and mutation. Keep the feature list short and fixed: every extra feature adds degrees of freedom that your data must justify. Start with these 12 and, with the long history, add features in groups (section 19), keeping only those that improve walk-forward results.

### 11.3 How one genome is simulated

1. After each close, compute every feature for every stock, convert each to a cross-sectional percentile rank, and combine them with the genome's weights into one score.
2. Remove stocks that fail the filters in sections 17 and 18.3: minimum history, liquidity, surveillance lists.
3. On a rebalance day (every R days), keep existing holdings still ranked within rank\_buffer x K, and fill the remaining slots with the highest-scoring names.
4. Execute at the **next day's open**, never at the close that produced the signal.
5. Exit early if a stock closes below its ATR stop; the exit happens at the next open, so gaps through the stop are charged in full.
6. Scale total exposure by regime\_exposure when the index is below its 100-day average; the rest sits in cash.
7. Charge costs on every trade, and return the net daily return series plus trade statistics.

Features, with the look-ahead guard:

```python
def build_features(close, volume, bench_close):
    ret = close.pct_change()
    raw = {
        'mom20':    close.pct_change(20),
        'mom60':    close.pct_change(60),
        'rs60':     close.pct_change(60).sub(bench_close.pct_change(60), axis=0),
        'rev5':     -close.pct_change(5),
        'trend':    close / close.rolling(50).mean() - 1,
        'lowvol':   -ret.rolling(20).std(),
        'volsurge': volume / volume.rolling(20).mean() - 1,
    }
    # Row s uses data through close s. NaNs (young listings) are ignored by rank().
    return {k: v.rank(axis=1, pct=True) - 0.5 for k, v in raw.items()}

# A signal from close s is traded at open s+1 and earns the open-to-open return
# stored at row s+2. Pair signals with ret_oo.shift(-2) so nothing leaks backwards.
```

## 12. Fitness score

The fitness function decides what the GA breeds for, so most of the robustness work belongs here.

### 12.1 Components

| Component | Definition | Why |
| --- | --- | --- |
| Net Sharpe per fold | Sharpe of daily returns after costs, with the risk-free rate (about 7%) subtracted, computed on each of 4 to 5 overlapping 12-month folds of the training window | Rewards rules that work in several periods, not one |
| Consistency term | Mean of the fold Sharpes minus 0.5 x their standard deviation | Penalises a genome that wins in one fold and fails the others |
| Drawdown penalty | 0.5 x absolute maximum drawdown over the whole training window | Controls tail pain; swing portfolios can bleed in sideways markets |
| Turnover penalty | Penalty when annual turnover exceeds a cap (for example 12 x the portfolio) | Costs are already charged, but this stops an edge that exists only at unrealistic turnover |
| Minimum trades | Fitness of -1,000,000 if fewer than about 150 round trips | A strategy with few trades cannot be evaluated |
| Profit-concentration penalty | Subtract 0.3 when the top 5% of trades make more than half of the profit | Avoids rules that rely on a handful of lucky trades |

```python
def fitness(genome, data, folds, cfg):
    ret, st = run_backtest(genome, data)      # net daily returns and trade statistics
    if st['round_trips'] < cfg['min_trades']:
        return -1e6
    fold_sharpes = [sharpe(ret.loc[a:b], cfg['rf']) for a, b in folds]
    score  = np.mean(fold_sharpes) - 0.5 * np.std(fold_sharpes)
    score -= 0.5 * abs(max_drawdown(ret))
    score -= cfg['to_pen'] * max(0.0, st['annual_turnover'] - cfg['to_cap'])
    if st['top5pct_profit_share'] > 0.5:
        score -= 0.3
    return float(score)
```

### 12.2 Reading the fitness number

- Fitness is a ranking device for the GA, not a forecast. A training fitness of 1.2 does not mean a live Sharpe of 1.2.
- What matters is the **gap** between training fitness and performance on data the GA never saw. A small, stable gap across walk-forward windows is the evidence you want. In the original notebook the test Sharpe was *higher* than the train Sharpe, which points to a lucky period rather than a robust method.
- Optionally compute fitness on after-tax returns, using India's 20% short-term capital gains tax on listed equity (rate as reported in early 2026; verify the current rule). This penalises high-turnover rules more honestly.

## 13. Population, generations and stopping

| Setting | Original notebook | Refined (12 genes) | Reason |
| --- | --- | --- | --- |
| Population | 400 | 240 | About 20 individuals per gene is enough |
| Generations | 150 | Up to 80, with early stopping | The original converged by about generation 15 |
| Elite share | 10% (40) | 5% (12), distinct genomes only | Less pressure to collapse the population |
| Tournament size | 5 | 3, adaptive | Gentler selection |
| Evaluations per run | 60,000 | About 19,000 | Each backtest is heavier, so budget accordingly |
| Final answer | Best training fitness | Best validation fitness, then a robustness check | Guards against overfitting |

**Early stopping on a validation slice.** Keep the last 90 trading days of each training window out of the fitness calculation. Every 5 generations, score the five best genomes on that slice. Stop when the validation score has not improved for four consecutive checks, or at generation 80, and keep the genome with the best *validation* score, not the best training score.

**Choosing the final genome.** Do not take a single winner. Take the top 10 distinct genomes, perturb each gene by 10% a few dozen times, and keep the genome whose perturbed fitness has the best median. A rule on a broad plateau is more likely to survive than one on a spike. Optionally combine the top genomes by averaging their stock scores.

**Compute.** Precompute features once and evaluate the population in parallel (`multiprocessing` or `joblib`). Restrict the day loop to rebalance dates plus stop checks. Run time depends heavily on implementation, so time one backtest first and multiply.

*These sizes are for the 12-gene baseline. Section 19 scales them for the 1999-onward setup.*

## 14. Tournament selection and elitism

**Tournament selection.** Draw k individuals at random without replacement; the fittest becomes a parent. The best individual is in a given tournament with probability k/N and always wins when present, so over N parent draws it receives about k parent slots per generation. With k = 5 the best genome gets about five slots every generation and its descendants take over within a few generations, which is why the original run flattened early. With k = 3 the pressure is gentler.

- Start at k = 2 or 3 for exploration.
- Raise k by one when diversity (section 16) is healthy and fitness has stalled; lower it when diversity falls below the collapse threshold.
- Never let a genome mate with an exact copy of itself.

**Elitism.** Copy the best genomes unchanged into the next generation so progress is never lost.

- Use about 5% of the population (12 of 240), not 10%.
- Make elites **distinct**: skip a candidate closer than 0.05 (normalised distance) to an elite already chosen, so the elite pool is not twelve copies of one idea.
- If you use a stochastic fitness (for example, evaluating on a random 70% of stocks each generation, which acts as a regulariser), re-evaluate the elites every generation, because their stored scores are no longer comparable.

```python
def tournament(pop, fit, k, rng):
    idx = rng.choice(len(pop), size=k, replace=False)
    return pop[idx[np.argmax(fit[idx])]].copy()

def distinct_elites(pop, fit, n, lo, hi, min_dist=0.05):
    z = (pop - lo) / (hi - lo)
    chosen = []
    for i in np.argsort(fit)[::-1]:
        d = [np.linalg.norm(z[i] - z[j]) / np.sqrt(z.shape[1]) for j in chosen]
        if not d or min(d) > min_dist:
            chosen.append(i)
        if len(chosen) == n:
            break
    return pop[chosen].copy()
```

## 15. Crossover and mutation

- **Crossover:** blend crossover (BLX-alpha with alpha = 0.3) on the real genes, applied with probability 0.8. Each child gene is drawn at random from the interval spanned by the two parent values, widened by alpha x range on both sides, then clipped to the gene's bounds. Round integer genes afterwards.
- **Mutation:** per-gene probability 1/L (about 0.08 for 12 genes), with Gaussian noise whose standard deviation is a fraction of each gene's range. Anneal that fraction from 0.10 down to 0.02 over the run, and double it when diversity collapses.
- With a 12-gene genome, mutation is a local tweak. In the 500-gene version, the same settings rewrote most of the portfolio on every mutation.

## 16. Diversity

Premature convergence is the main way a GA fails quietly: the population fills with near-copies, fitness looks stable, and nothing new is explored. Measure it and respond.

**What to track each generation**

- *Genome diversity:* mean pairwise distance between genomes, normalised to 0 to 1 by gene ranges and genome length. For random genomes this is about 0.41, which is your starting reference.
- *Fitness spread:* the standard deviation of fitness, and the gap between the best and the median.
- *Phenotype diversity:* how many distinct sets of top-K holdings the population produces on a sample date. Two different genomes that pick the same stocks are effectively the same strategy.

**Mechanisms**

| Mechanism | How | When |
| --- | --- | --- |
| Random immigrants | Replace 5% of each new generation with random genomes | Always |
| Collapse response | If diversity falls below 0.10, raise immigrants to 20% and double mutation size for a few generations | Triggered |
| Distinct elites | The elite pool must be mutually distant (section 14) | Always |
| Crowding | A child replaces the most similar parent only if it is fitter | Optional |
| Islands | 4 sub-populations of 60 evolve separately; swap the 2 best every 10 generations | Optional, if compute allows |
| Independent restarts | Run the GA from 5 random seeds and compare the final genomes | Strongly recommended |

If independent seeds converge to similar genomes with similar validation fitness, that is mild evidence of real structure. If every seed ends somewhere different, the fitness surface is noisy and the result should not be trusted.

```python
def diversity(pop, lo, hi, rng, pairs=300):
    z = (pop - lo) / (hi - lo)
    i, j = rng.integers(0, len(z), size=(2, pairs))
    return float(np.mean(np.linalg.norm(z[i] - z[j], axis=1) / np.sqrt(z.shape[1])))

def run_ga(data, cfg, lo, hi, rng):
    pop = rng.uniform(lo, hi, size=(cfg['N'], len(lo)))
    for g in range(cfg['G']):
        fit = np.array([fitness(x, data, cfg['folds'], cfg) for x in pop])
        div = diversity(pop, lo, hi, rng)
        sigma = cfg['sigma0'] * (1 - g / cfg['G']) + cfg['sigma_min']
        n_imm = int(0.05 * cfg['N'])
        if div < 0.10:                                   # collapse response
            sigma *= 2
            n_imm = int(0.20 * cfg['N'])
        nxt = list(distinct_elites(pop, fit, cfg['elite'], lo, hi))
        while len(nxt) < cfg['N'] - n_imm:
            p1 = tournament(pop, fit, cfg['k'], rng)
            p2 = tournament(pop, fit, cfg['k'], rng)
            c1, c2 = blx_crossover(p1, p2, lo, hi, rng, cfg['cx_rate'])
            nxt += [mutate(c1, lo, hi, sigma, rng), mutate(c2, lo, hi, sigma, rng)]
        nxt = nxt[:cfg['N'] - n_imm]
        nxt += list(rng.uniform(lo, hi, size=(n_imm, len(lo))))
        pop = np.array(nxt)
        # every 5 generations: score the top genomes on the validation slice and early-stop
    return pop
```

## 17. Rebalancing and trade rules for swing trading

**Cost arithmetic decides the rebalance frequency.** Delivery trades (anything held overnight) pay Securities Transaction Tax of 0.1% on both the buy and the sell, plus stamp duty, exchange fees and GST. Assume about 0.15% per side for a liquid large cap (an approximation; check your broker's contract note), so a round trip costs about 0.30%. If the whole portfolio is replaced at every rebalance:

| Rebalance every | Round trips per year | Cost drag if fully replaced |
| --- | --- | --- |
| 5 trading days | about 50 | about 15% a year |
| 10 trading days | about 25 | about 7.5% a year |
| 21 trading days | about 12 | about 3.6% a year |

A rank buffer keeps real turnover below 100% per rebalance, but the table shows why weekly full turnover needs a very large gross edge, before the 20% short-term capital gains tax on profits. Let the GA choose R between 5 and 21, but let the cost model and the turnover penalty make the trade-off, and be sceptical of any evolved rule that only works at R = 5.

**Rules to build in**

- **Signal at the close, trade at the next open.** Never fill at the close that created the signal.
- **Rank buffer** (gene 11): hold an existing name until it falls out of the top buffer x K. This cuts turnover substantially at little cost to the signal.
- **Stops:** ATR-based, evaluated on closing prices and executed at the next open. Model gap risk honestly, because overnight gaps on results days can exceed any stop.
- **Time exit:** the next rebalance after R days acts as the time stop, so nothing is held indefinitely.
- **Regime filter:** when the Nifty 500 is below its 100-day average, scale exposure (gene 12). Retail delivery trading cannot short stocks, so the alternative to being invested is cash, which earns roughly the risk-free rate in a liquid fund.
- **Liquidity filter:** require, for example, a 60-day median traded value above Rs 10 crore, and keep your own order below about 1% of average daily value. Scale both thresholds to your capital.
- **Skip fragile names:** stocks on NSE surveillance lists, stocks sitting at their price-band limits, and, if you cannot accept gap risk, stocks with results due inside the holding window.
- **Position sizing:** equal weight is the simplest; weight proportional to 1/ATR with a 10% cap is a common improvement.
- **Tax:** swing trades are short-term, so model 20% on net short-term gains, with short-term losses set off against gains.

## 18. Using your full history from 1999

Your history runs from 1999, about 27 years or 6,700 trading days, which is enough to detect a Sharpe ratio of 0.5 and to test across several market cycles. The binding limits are data quality, survivorship bias and a market that changed over time, not sample size. *This section assumes your file holds individual Nifty 500 stocks, not only the index.*

Long history is most valuable for **validation, regime coverage and honest testing**, not for training one large model on everything.

### 18.1 What 27 years changes

| Question | Five years | About 27 years |
| --- | --- | --- |
| Std. error of a true Sharpe of 1.0 | about 0.55 | about 0.24 |
| Std. error of a true Sharpe of 0.5 | about 0.47 | about 0.20 |
| Can you tell a Sharpe of 0.5 from zero (about 2 std. errors)? | No (needs about 18 years) | Yes, marginally (t of about 2.4) |
| Out-of-sample walk-forward record | About 2 years | About 18 years, plus a final hold-out |
| Market regimes covered | One cycle | Several full cycles, including the 2000-01 dot-com bust, the 2003-07 bull market, the 2008 financial crisis and the 2020 crash |
| Genes you can afford | About 12 | About 15 to 20, added one group at a time |

Daily bars do not shorten this. The precision of an average return depends on the *calendar length* of the sample, not on how finely it is sliced. A rough standard error of an annualised Sharpe ratio is sqrt((1 + 0.5 x SR^2) / years).

### 18.2 Problems that grow with the length of history

1. **Survivorship bias is much larger.** If your 1999 file contains today's constituents, it excludes every company that was delisted, merged away or collapsed in 27 years, and it includes firms that were tiny or illiquid back then but grew into the index. Every backtest then rewards the survivors.
2. **The market structure changed.** Electronic trading, rolling settlement (now T+1), Securities Transaction Tax (introduced around 2004), derivatives, algorithmic trading, index funds and the mix of foreign, domestic and retail participants all shifted. A signal that worked in 2003 may have been competed away since. Dates here are approximate; verify them before modelling.
3. **Costs and taxes were not constant.** Brokerage and bid-ask spreads were far higher in the early years. Capital gains tax on listed equity also changed several times (long-term gains were exempt for a long stretch before being reintroduced in 2018, and rates have been revised since).
4. **Liquidity thresholds do not carry across eras.** A traded-value filter of Rs 10 crore is sensible today and would exclude nearly everything in 2001.
5. **Early data is rougher.** Expect missing splits and bonuses, stale prices, unreliable volume and circuit-limit distortions. Many of today's stocks did not exist in 1999, so the panel is unbalanced and the early cross-section is much smaller than 500.

### 18.3 Build a point-in-time universe from your own data

If you cannot get historical Nifty 500 membership, approximate it with a rule that uses only information available on each date. Rank stocks by trailing median traded value, require a minimum listing age, and take the top 500 (or fewer, when fewer exist). This removes the dependence on today's index membership, though it cannot restore stocks missing from your file.

```python
def universe_mask(close, volume, lookback=120, top_n=500, min_days=250):
    traded_value = (close * volume).rolling(lookback, min_periods=lookback // 2).median()
    listed_days = close.notna().cumsum()
    eligible = traded_value.where(listed_days >= min_days)
    rank = eligible.rank(axis=1, ascending=False)
    return (rank <= top_n).shift(1, fill_value=False)   # use yesterday's information only
```

For the tradable subset, replace the fixed Rs 10 crore rule with a relative one, such as the top 70% of that universe by traded value, or a threshold scaled by overall market turnover.

### 18.4 Data split and walk-forward schedule

| Block | Period | Use |
| --- | --- | --- |
| Warm-up | First year (1999 to 2000) | Feature calculation only |
| Development and walk-forward | Training from about 2000; out-of-sample testing about 2005 to 2023 | Training, validation and out-of-sample walk-forward |
| Final hold-out | Last 3 years (from December 2023) | Run **once**, after every design decision is frozen |

The hold-out matters because with 27 years you will be tempted to try many variants. Every variant you test on the development block is another trial that inflates your best result. Keep the final block untouched and count your trials for the deflated Sharpe ratio.

```python
def make_windows(dates, train_years=5, test_months=6, holdout_start='2023-12-01'):
    t0 = dates[0] + pd.DateOffset(years=1)                  # warm-up year
    train_end = t0 + pd.DateOffset(years=train_years)
    windows = []
    while train_end + pd.DateOffset(months=test_months) <= pd.Timestamp(holdout_start):
        test_end = train_end + pd.DateOffset(months=test_months)
        windows.append((t0, train_end, test_end))           # train [t0, train_end), test [train_end, test_end)
        train_end = test_end
        t0 = t0 + pd.DateOffset(months=test_months)         # delete this line for an anchored (expanding) window
    return windows
```

With a 5-year rolling window and 6-month steps this gives roughly 37 out-of-sample windows. If compute is tight, step by 12 months (about 19 windows) and use 3 seeds per window.

**Rolling versus anchored training.** A rolling window adapts to recent conditions; an anchored (expanding) window has more data but weights old market structure equally. Compare the two on walk-forward results, and compare a small set of window lengths (for example 3, 5 and 8 years) rather than a wide grid. Count each choice as a trial.

### 18.5 Check that the edge is stable

- **Performance by year and by regime.** Label periods using the index (for example bull, bear and sideways by trailing 12-month return and drawdown from peak). Report out-of-sample Sharpe and drawdown in each. A rule that only works in bull markets will show it.
- **Edge decay.** Plot rolling 3-year out-of-sample Sharpe. If it was strong before 2012 and fades afterwards, the market has probably adapted, and the full-sample average is misleading.
- **Worst-regime fitness.** With long training windows, replace the mean-minus-std fold score with a low percentile (for example the 20th) of the fold Sharpes, so a genome must hold up in its weakest period.
- **A stronger null test.** The permutation test in section 20 is more informative with longer data, so run it with more repetitions.
- **Feature sanity check before any GA.** On the development block only, sort stocks into deciles by each candidate feature and look at forward 10 to 20 day returns. A feature with no sensible, reasonably monotonic pattern across decades should be dropped. This shrinks the genome and is cheap.

### 18.6 Era-aware costs

Replace the single cost per side with a schedule by period, because a flat 0.15% understates early-era costs and may overstate recent ones for very liquid names. The numbers below are **placeholders to calibrate** from your own brokerage history and contract notes, not facts:

| Period | Cost per side (liquid stocks) | Notes |
| --- | --- | --- |
| Before STT (to about 2004) | Placeholder, for example 0.4% | Higher brokerage and wider spreads |
| After STT, before discount brokers | Placeholder, for example 0.25% | STT of 0.1% on delivery trades |
| Recent years | About 0.15% | As used in section 17 |

Add a liquidity-dependent impact term for less liquid stocks in every era, and test whether results survive when you double the schedule.

### 18.7 If you had only five years

Five years can build and sanity-check a low-dimensional rule-based GA, but cannot prove an edge. If you ever need that fallback, for a quick prototype or a newly listed universe:

- Expect about 1,050 usable days (4.2 years) after warm-up, and about 8 walk-forward windows (540-day training with the last 90 days as validation, 63-day tests and steps), which is roughly two years of chained out-of-sample results.
- Use no more than 12 genes, a fixed feature list, narrow ranges, an ensemble of the top genomes, validation early stopping and the null test in section 20.
- Treat the result as a hypothesis and paper trade it for 3 to 6 months before risking capital.
- Do not use five years to optimise per-stock weights across the Nifty 500; that is the setting most likely to look excellent in-sample and fail live.

### 18.8 What this means for the original stock-weight GA

A long history improves the original design but does not rescue it. Training static weights on 1999 to 2022 and testing on 2023 onward is still one split, one lucky or unlucky draw, with stocks picked using knowledge of who survived. The better upgrade is the walk-forward rule-learning design in Part II, which turns one test period into dozens and asks whether the *method* keeps working as the market changes.

## 19. Recommended configuration

| Item | Five-year fallback | With data from 1999 (recommended) |
| --- | --- | --- |
| Universe | Nifty 500 filtered for at least 250 days of history, traded value of at least Rs 10 crore, not on surveillance lists | Point-in-time rank-based universe (18.3) with a relative liquidity filter |
| Data | Daily open, high, low, close and volume, adjusted for splits and bonuses | Same, from 1999, with early-era data checked for bad splits, stale prices and unreliable volume |
| Genes | 12 (section 11.2) | 15 to 20, added in groups and kept only if walk-forward improves |
| Population / generations | 240 / up to 80 with early stopping | 300 to 400 / up to 100 with early stopping |
| Tournament / elite | k = 3 (adaptive, 2 to 5) / 5%, distinct genomes | Same |
| Crossover / mutation | BLX-alpha 0.3 at rate 0.8 / per-gene 1/L, size annealed 0.10 to 0.02 of range | Same |
| Diversity | 5% immigrants, collapse trigger at 0.10, 5 independent seeds | Same (3 seeds per window if compute is tight) |
| Training window | 540 days, last 90 as validation | 5 years rolling, last 90 days as validation; compare 3, 5 and 8 years and anchored |
| Test window and step | 63 days | 6 months (12 months if compute is limited) |
| Fitness | Fold-based net Sharpe minus 0.5 x its std, minus 0.5 x drawdown, minus a turnover penalty, with a minimum trade count | Same, with 5 to 8 folds and a low-percentile aggregate (for example the 20th) instead of mean minus std |
| Rebalance | Every R days chosen by the GA (5 to 21), with rank buffer, ATR stop and regime filter | Same |
| Costs | About 0.15% per side for liquid names, more for others; STT included; optional 20% short-term capital gains tax | Era schedule (18.6) plus an impact term for less liquid names |
| Final check | Paper trading | Untouched hold-out run once, then paper trading |

## 20. Validation

1. **Walk-forward.** Run the GA separately in every window, trade the following window with the chosen genome, and chain only the out-of-sample returns. Use the window schedule and final hold-out from section 18.4.
2. **Null test (strongly recommended).** Break the link between signals and future returns by randomly permuting the stock columns of the feature matrix on each date, keeping the returns unchanged. Run the full GA on this scrambled data 10 to 20 times. The best fitness it reaches is what the GA can find in *pure noise*. Your real result must clearly exceed that distribution (for example, the 95th percentile); otherwise the apparent edge is just the optimiser's ability to overfit.
3. **Baselines after the same costs:** equal-weight Nifty 500; random top-K portfolios rebalanced on the same schedule; and a fixed hand-chosen rule such as 12-month-minus-1-month momentum, top 20, rebalanced monthly. If the GA does not beat the simple rule out of sample, it adds complexity without value.
4. **Statistics to report:** out-of-sample Sharpe with a bootstrap confidence interval; the deflated Sharpe ratio, counting up to population x generations evaluations as an upper bound on the number of trials; the train-to-test gap; maximum drawdown; turnover; average holding days; hit rate and payoff ratio; after-tax return.
5. **Robustness:** stability across seeds (section 16), and whether the edge survives when you double the cost assumptions.
6. **Paper trade** for several months using the full execution rules before any real capital.

## 21. Revised checklist and caveats

1. Prepare OHLCV data from 1999, clean adjustments and outliers, and build the point-in-time universe (section 18.3).
2. Build the filtered universe and features; confirm there is no look-ahead (signal at close s, fill at open s+1).
3. Implement the backtest engine with costs, stops at the next open, rank buffer and regime filter; test it on a hand-checked example.
4. Implement fold-based fitness, tournament selection, distinct elitism, BLX crossover, annealed mutation, diversity tracking and validation early stopping.
5. Run 5 seeds per window; choose final genomes by validation score and parameter-plateau robustness.
6. Run walk-forward, the null test, the baselines and the report in section 20.
7. Run the untouched hold-out once, then paper trade and size positions conservatively.

*Caveats: the code in this part is an untested sketch, and helper functions such as run\_backtest, sharpe, max\_drawdown, blx\_crossover and mutate are not shown. Cost and tax figures are approximations to verify against your broker and the current rules. Nothing here is investment advice, and I am not a financial advisor.*
