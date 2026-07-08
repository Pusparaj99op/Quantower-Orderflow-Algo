#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace LucidGoldFlowScalper
{
    // ─────────────────────────────────────────────────────────────────────────────
    //  Supporting data models used by LiquidityEngine (and shared across engines)
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Identifies a swing high or swing low discovered on a given timeframe.</summary>


    /// <summary>Direction of a trade signal or market structure element.</summary>


    /// <summary>Higher-timeframe directional bias used to filter lower-timeframe setups.</summary>


    /// <summary>Represents an identified Fair Value Gap (imbalance between three consecutive candles).</summary>


    /// <summary>Represents an Order Block — the last opposing candle before a significant displacement.</summary>


    /// <summary>Aggregated signal produced by <see cref="LiquidityEngine"/> for consumption by the signal aggregator.</summary>


    // ─────────────────────────────────────────────────────────────────────────────
    //  Internal utility: fixed-size circular buffer (ring buffer)
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Thread-safe, fixed-capacity ring buffer.
    /// Oldest items are overwritten when capacity is exceeded.
    /// Indexed from oldest (0) to newest (Count-1).
    /// </summary>


    // ─────────────────────────────────────────────────────────────────────────────
    //  LiquidityEngine
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tracks institutional liquidity pools (swing highs / swing lows), detects
    /// liquidity sweeps, identifies Fair Value Gaps and Order Blocks, and produces
    /// a scored <see cref="LiquiditySignal"/> for the signal aggregator.
    /// </summary>
    public sealed class LiquidityEngine
    {
        // ─── Constants ──────────────────────────────────────────────────────────

        /// <summary>Maximum number of active FVGs maintained per direction.</summary>
        private const int FVG_MAX_ACTIVE = 10;

        /// <summary>FVGs older than this many bars are automatically expired.</summary>
        private const int FVG_MAX_AGE_BARS = 50;

        /// <summary>Maximum Order Blocks maintained per direction.</summary>
        private const int OB_MAX_PER_DIRECTION = 5;

        /// <summary>Sweep signal expires after this many bars.</summary>
        private const int SWEEP_EXPIRY_BARS = 5;

        /// <summary>
        /// Two swing points within this many ticks of each other are treated as duplicates
        /// during liquidity pool merging.
        /// </summary>
        private const int DEDUP_TICK_TOLERANCE = 5;

        /// <summary>A sweep is triggered when price comes within this many ticks of a pool.</summary>
        private const int SWEEP_PROXIMITY_TICKS = 1;

        /// <summary>
        /// OTE (Optimal Trade Entry) zone lower bound within a FVG: 50% of the gap.
        /// Price must be between 50 % and 75 % fill for a valid OTE entry.
        /// </summary>
        private const double OTE_LOW_PERCENT = 0.50;

        /// <summary>OTE zone upper bound within a FVG: 75% of the gap.</summary>
        private const double OTE_HIGH_PERCENT = 0.75;

        /// <summary>
        /// A displacement candle is considered large when its range is at least this
        /// multiple of the recent average range.
        /// </summary>
        private const double DISPLACEMENT_RANGE_MULTIPLIER = 2.0;

        /// <summary>A bullish displacement candle must close in the upper portion of its range.</summary>
        private const double CLOSE_UPPER_QUARTILE = 0.75;

        /// <summary>A bearish displacement candle must close in the lower portion of its range.</summary>
        private const double CLOSE_LOWER_QUARTILE = 0.25;

        // ─── Dependencies ───────────────────────────────────────────────────────

        private readonly StrategyLogger _logger;
        private readonly double _tickSize;

        // ─── Liquidity pools ────────────────────────────────────────────────────

        /// <summary>HTF and MidTF swing highs forming buy-side liquidity. Sorted descending by price.</summary>
        private readonly List<SwingPoint> _buySideLiquidity = new();

        /// <summary>HTF and MidTF swing lows forming sell-side liquidity. Sorted ascending by price.</summary>
        private readonly List<SwingPoint> _sellSideLiquidity = new();

        // ─── FVG pools ──────────────────────────────────────────────────────────

        /// <summary>Active bullish (long) Fair Value Gaps. Capped at <see cref="FVG_MAX_ACTIVE"/>.</summary>
        private readonly List<FairValueGap> _bullFVGs = new();

        /// <summary>Active bearish (short) Fair Value Gaps. Capped at <see cref="FVG_MAX_ACTIVE"/>.</summary>
        private readonly List<FairValueGap> _bearFVGs = new();

        // ─── Order Block pools ──────────────────────────────────────────────────

        /// <summary>Active bullish Order Blocks.</summary>
        private readonly List<OrderBlock> _bullOBs = new();

        /// <summary>Active bearish Order Blocks.</summary>
        private readonly List<OrderBlock> _bearOBs = new();

        // ─── Sweep state ────────────────────────────────────────────────────────

        /// <summary>True when an unresolved sweep has been detected within the expiry window.</summary>
        private bool _sweepDetected = false;

        /// <summary>Direction of the last detected sweep reversal.</summary>
        private TradeDirection _sweepDirection = TradeDirection.Neutral;

        /// <summary>UTC timestamp when the current sweep was first detected.</summary>
        private DateTime _sweepDetectedAt = DateTime.MinValue;

        /// <summary>Bar index at which the sweep was first detected (for bar-count expiry).</summary>
        private int _sweepDetectedBarIndex = 0;

        /// <summary>Price level that triggered the sweep.</summary>
        private double _sweepPrice = 0;

        // ─── General bar tracking ────────────────────────────────────────────────

        /// <summary>Bar index of the most recently processed bar.</summary>
        private int _currentEntryBarIndex = 0;

        // ─── Circular buffers for pattern detection ──────────────────────────────

        /// <summary>Rolling 3-bar history for FVG detection (oldest → newest).</summary>
        private readonly CircularBuffer<(double o, double h, double l, double c)> _fvgBuffer = new(3);

        /// <summary>Rolling 5-bar history for Order Block detection (oldest → newest).</summary>
        private readonly CircularBuffer<(double o, double h, double l, double c)> _obBuffer = new(5);

        // ─── Constructor ────────────────────────────────────────────────────────

        /// <summary>
        /// Initialises the <see cref="LiquidityEngine"/>.
        /// </summary>
        /// <param name="logger">Strategy logger instance for structured log output.</param>
        /// <param name="tickSize">Tick size of the traded instrument (e.g., 0.10 for MGC).</param>
        public LiquidityEngine(StrategyLogger logger, double tickSize)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            if (tickSize <= 0) throw new ArgumentOutOfRangeException(nameof(tickSize), "Tick size must be positive.");
            _tickSize = tickSize;
        }

        // ─── Public API ─────────────────────────────────────────────────────────

        /// <summary>
        /// Merges HTF and MidTF swing highs into the buy-side liquidity pool and
        /// swing lows into the sell-side pool. Duplicate levels within
        /// <see cref="DEDUP_TICK_TOLERANCE"/> ticks are collapsed to the first occurrence.
        /// </summary>
        /// <param name="htfHighs">Swing highs from the higher timeframe (e.g., 60-minute).</param>
        /// <param name="htfLows">Swing lows from the higher timeframe.</param>
        /// <param name="midTFHighs">Swing highs from the medium timeframe (e.g., 15-minute).</param>
        /// <param name="midTFLows">Swing lows from the medium timeframe.</param>
        public void UpdateLiquidityPools(
            List<SwingPoint> htfHighs,
            List<SwingPoint> htfLows,
            List<SwingPoint> midTFHighs,
            List<SwingPoint> midTFLows)
        {
            // ── Buy-side (swing highs) ─────────────────────────────────────────
            var allHighs = htfHighs.Concat(midTFHighs);
            foreach (var swing in allHighs)
            {
                if (!IsDuplicatePool(_buySideLiquidity, swing.Price))
                    _buySideLiquidity.Add(swing);
            }
            _buySideLiquidity.Sort((a, b) => b.Price.CompareTo(a.Price)); // descending

            // ── Sell-side (swing lows) ─────────────────────────────────────────
            var allLows = htfLows.Concat(midTFLows);
            foreach (var swing in allLows)
            {
                if (!IsDuplicatePool(_sellSideLiquidity, swing.Price))
                    _sellSideLiquidity.Add(swing);
            }
            _sellSideLiquidity.Sort((a, b) => a.Price.CompareTo(b.Price)); // ascending

            _logger.Info($"[LiquidityEngine] Pools updated → BuySide={_buySideLiquidity.Count}, SellSide={_sellSideLiquidity.Count}");
        }

        /// <summary>
        /// Called once per completed bar on the entry timeframe. Runs sweep detection,
        /// FVG detection, Order Block detection, and performs housekeeping (expiry,
        /// invalidation) on all tracked structures.
        /// </summary>
        /// <param name="open">Bar open price.</param>
        /// <param name="high">Bar high price.</param>
        /// <param name="low">Bar low price.</param>
        /// <param name="close">Bar close price.</param>
        /// <param name="barIndex">Sequential bar index (0-based, monotonically increasing).</param>
        public void OnNewBar(double open, double high, double low, double close, int barIndex)
        {
            _currentEntryBarIndex = barIndex;

            // ── Sweep detection ─────────────────────────────────────────────────

            // Buy-side liquidity sweep: bar's high reached within 1 tick of a pool high
            // → price ran stops above and may reverse short
            foreach (var pool in _buySideLiquidity.Where(p => !p.Swept))
            {
                if (high >= pool.Price - SWEEP_PROXIMITY_TICKS * _tickSize)
                {
                    pool.Swept = true;
                    _sweepDetected = true;
                    _sweepDirection = TradeDirection.Short; // reversal after buyside sweep
                    _sweepDetectedAt = DateTime.UtcNow;
                    _sweepDetectedBarIndex = barIndex;
                    _sweepPrice = pool.Price;
                    _logger.Info($"[LiquidityEngine] Buy-side sweep detected at {pool.Price:F2} → Short reversal setup (bar {barIndex})");
                    break; // one sweep per bar is sufficient
                }
            }

            // Sell-side liquidity sweep: bar's low reached within 1 tick of a pool low
            // → price ran stops below and may reverse long
            if (!_sweepDetected || _sweepDirection == TradeDirection.Short) // allow override on same bar if stronger
            {
                foreach (var pool in _sellSideLiquidity.Where(p => !p.Swept))
                {
                    if (low <= pool.Price + SWEEP_PROXIMITY_TICKS * _tickSize)
                    {
                        pool.Swept = true;
                        _sweepDetected = true;
                        _sweepDirection = TradeDirection.Long; // reversal after sellside sweep
                        _sweepDetectedAt = DateTime.UtcNow;
                        _sweepDetectedBarIndex = barIndex;
                        _sweepPrice = pool.Price;
                        _logger.Info($"[LiquidityEngine] Sell-side sweep detected at {pool.Price:F2} → Long reversal setup (bar {barIndex})");
                        break;
                    }
                }
            }

            // ── Pattern detection ───────────────────────────────────────────────
            DetectFVG(open, high, low, close, barIndex);
            DetectOrderBlock(open, high, low, close, barIndex);

            // ── Housekeeping ────────────────────────────────────────────────────
            ExpireFVGs(barIndex, close);
            InvalidateOrderBlocks(close);

            // ── Sweep expiry ────────────────────────────────────────────────────
            if (_sweepDetected && barIndex - _sweepDetectedBarIndex >= SWEEP_EXPIRY_BARS)
            {
                _logger.Debug($"[LiquidityEngine] Sweep signal expired (bar {barIndex})");
                _sweepDetected = false;
                _sweepDirection = TradeDirection.Neutral;
            }
        }

        /// <summary>
        /// Allows the <c>OrderFlowEngine</c> to notify the LiquidityEngine of a sweep
        /// that was detected externally via tape / delta analysis.
        /// </summary>
        /// <param name="price">The price level at which the sweep occurred.</param>
        /// <param name="direction">
        /// Direction of the reversal setup implied by the sweep
        /// (<see cref="TradeDirection.Long"/> = sell-side swept, <see cref="TradeDirection.Short"/> = buy-side swept).
        /// </param>
        public void MarkSweep(double price, TradeDirection direction)
        {
            _sweepDetected = true;
            _sweepDirection = direction;
            _sweepDetectedAt = DateTime.UtcNow;
            _sweepDetectedBarIndex = _currentEntryBarIndex;
            _sweepPrice = price;
            _logger.Info($"[LiquidityEngine] External sweep notification: price={price:F2}, reversal={direction}");
        }

        /// <summary>
        /// Evaluates current price against all active liquidity structures and returns
        /// a scored <see cref="LiquiditySignal"/> aligned with the provided HTF bias.
        /// </summary>
        /// <param name="currentPrice">Current mid or last-trade price.</param>
        /// <param name="bias">Higher-timeframe directional bias.</param>
        /// <returns>A <see cref="LiquiditySignal"/> with individual flags and a composite score.</returns>
        public LiquiditySignal GetLiquiditySignal(double currentPrice, HTFBias bias)
        {
            bool sweepDetected = false;
            TradeDirection sweepDir = TradeDirection.Neutral;

            bool fvgEntryValid = false;
            bool obEntry = false;
            TradeDirection setupDir = TradeDirection.Neutral;
            int score = 0;

            // ── Sweep component ─────────────────────────────────────────────────
            if (_sweepDetected)
            {
                bool sweepAligned = bias == HTFBias.Neutral
                    || (_sweepDirection == TradeDirection.Long && bias == HTFBias.Bullish)
                    || (_sweepDirection == TradeDirection.Short && bias == HTFBias.Bearish);

                if (sweepAligned)
                {
                    sweepDetected = true;
                    sweepDir = _sweepDirection;
                    setupDir = _sweepDirection;
                    score += 35;
                }
            }

            // ── FVG OTE component ────────────────────────────────────────────────
            // Bullish FVGs — aligned with Long or Neutral bias
            if (bias != HTFBias.Bearish)
            {
                foreach (var fvg in _bullFVGs.Where(f => !f.Consumed))
                {
                    double gapRange = fvg.HighPrice - fvg.LowPrice;
                    double oteLow = fvg.LowPrice + gapRange * OTE_LOW_PERCENT;
                    double oteHigh = fvg.LowPrice + gapRange * OTE_HIGH_PERCENT;

                    if (currentPrice >= oteLow && currentPrice <= oteHigh)
                    {
                        fvgEntryValid = true;
                        if (setupDir == TradeDirection.Neutral) setupDir = TradeDirection.Long;
                        score += 30;
                        _logger.Debug($"[LiquidityEngine] Price inside Bull FVG OTE [{oteLow:F2}-{oteHigh:F2}]");
                        break;
                    }
                }
            }

            // Bearish FVGs — aligned with Short or Neutral bias
            if (bias != HTFBias.Bullish && !fvgEntryValid)
            {
                foreach (var fvg in _bearFVGs.Where(f => !f.Consumed))
                {
                    double gapRange = fvg.HighPrice - fvg.LowPrice;
                    double oteLow = fvg.LowPrice + gapRange * (1.0 - OTE_HIGH_PERCENT); // 25%-50% from top
                    double oteHigh = fvg.LowPrice + gapRange * (1.0 - OTE_LOW_PERCENT); // 50% from top

                    if (currentPrice >= oteLow && currentPrice <= oteHigh)
                    {
                        fvgEntryValid = true;
                        if (setupDir == TradeDirection.Neutral) setupDir = TradeDirection.Short;
                        score += 30;
                        _logger.Debug($"[LiquidityEngine] Price inside Bear FVG OTE [{oteLow:F2}-{oteHigh:F2}]");
                        break;
                    }
                }
            }

            // ── Order Block component ────────────────────────────────────────────
            // Bullish OBs
            if (bias != HTFBias.Bearish)
            {
                foreach (var ob in _bullOBs.Where(o => !o.Invalidated))
                {
                    if (currentPrice >= ob.ZoneLow && currentPrice <= ob.ZoneHigh)
                    {
                        obEntry = true;
                        if (setupDir == TradeDirection.Neutral) setupDir = TradeDirection.Long;
                        score += 25;
                        _logger.Debug($"[LiquidityEngine] Price inside Bull OB [{ob.ZoneLow:F2}-{ob.ZoneHigh:F2}]");
                        break;
                    }
                }
            }

            // Bearish OBs
            if (bias != HTFBias.Bullish && !obEntry)
            {
                foreach (var ob in _bearOBs.Where(o => !o.Invalidated))
                {
                    if (currentPrice >= ob.ZoneLow && currentPrice <= ob.ZoneHigh)
                    {
                        obEntry = true;
                        if (setupDir == TradeDirection.Neutral) setupDir = TradeDirection.Short;
                        score += 25;
                        _logger.Debug($"[LiquidityEngine] Price inside Bear OB [{ob.ZoneLow:F2}-{ob.ZoneHigh:F2}]");
                        break;
                    }
                }
            }

            return new LiquiditySignal
            {
                LiquiditySweepDetected = sweepDetected,
                SweepDirection = sweepDir,
                FVGEntryValid = fvgEntryValid,
                OrderBlockEntry = obEntry,
                SetupDirection = setupDir,
                Score = score
            };
        }

        /// <summary>Number of valid (unconsumed) bullish Fair Value Gaps currently tracked.</summary>
        public int ActiveBullFVGCount => _bullFVGs.Count(f => !f.Consumed);

        /// <summary>Number of valid (unconsumed) bearish Fair Value Gaps currently tracked.</summary>
        public int ActiveBearFVGCount => _bearFVGs.Count(f => !f.Consumed);

        /// <summary>
        /// Returns a human-readable description of the most recent sweep event, or
        /// <c>"None"</c> if no sweep is currently active.
        /// </summary>
        public string GetLastSweepDescription()
        {
            if (!_sweepDetected)
                return "None";

            string side = _sweepDirection == TradeDirection.Long ? "Sell-Side (→ Long reversal)" : "Buy-Side (→ Short reversal)";
            int barsAgo = _currentEntryBarIndex - _sweepDetectedBarIndex;
            return $"{side} sweep at {_sweepPrice:F2} detected {barsAgo} bar(s) ago (UTC {_sweepDetectedAt:HH:mm:ss})";
        }

        // ─── Private helpers ─────────────────────────────────────────────────────

        /// <summary>
        /// Detects Fair Value Gaps using a 3-bar rolling window. A bullish FVG exists
        /// when the current bar's low is above bar[-2]'s high; a bearish FVG exists when
        /// the current bar's high is below bar[-2]'s low.
        /// </summary>
        private void DetectFVG(double open, double high, double low, double close, int barIndex)
        {
            _fvgBuffer.Add((open, high, low, close));

            if (!_fvgBuffer.IsFull)
                return;

            // Buffer layout: [0]=oldest  [1]=middle  [2]=current(newest)
            var bar0 = _fvgBuffer[0]; // two bars ago
            var bar2 = _fvgBuffer[2]; // current bar (newest)

            // Bullish FVG: current bar's low is above the oldest bar's high
            if (bar2.l > bar0.h)
            {
                var fvg = new FairValueGap
                {
                    HighPrice = bar2.l,
                    LowPrice = bar0.h,
                    Direction = TradeDirection.Long,
                    BarIndex = barIndex
                };
                _bullFVGs.Add(fvg);
                EnforceMaxFVGs(_bullFVGs);
                _logger.Debug($"[LiquidityEngine] FVG detected: Long at {fvg.LowPrice:F2}-{fvg.HighPrice:F2} (bar {barIndex})");
            }

            // Bearish FVG: current bar's high is below the oldest bar's low
            if (bar2.h < bar0.l)
            {
                var fvg = new FairValueGap
                {
                    HighPrice = bar0.l,
                    LowPrice = bar2.h,
                    Direction = TradeDirection.Short,
                    BarIndex = barIndex
                };
                _bearFVGs.Add(fvg);
                EnforceMaxFVGs(_bearFVGs);
                _logger.Debug($"[LiquidityEngine] FVG detected: Short at {fvg.LowPrice:F2}-{fvg.HighPrice:F2} (bar {barIndex})");
            }
        }

        /// <summary>
        /// Detects Order Blocks by looking for a large displacement candle in the 5-bar
        /// rolling window. The Order Block is the last opposing candle prior to that
        /// displacement.
        /// </summary>
        private void DetectOrderBlock(double open, double high, double low, double close, int barIndex)
        {
            _obBuffer.Add((open, high, low, close));

            if (!_obBuffer.IsFull)
                return;

            // Current bar is the newest entry [4]
            var current = _obBuffer[4];
            double currentRange = current.h - current.l;

            // Calculate average range of the previous 4 bars
            double avgRange = 0;
            for (int i = 0; i < 4; i++)
            {
                var b = _obBuffer[i];
                avgRange += (b.h - b.l);
            }
            avgRange /= 4.0;

            if (avgRange <= 0) return;

            bool isDisplacement = currentRange >= DISPLACEMENT_RANGE_MULTIPLIER * avgRange;
            if (!isDisplacement) return;

            bool isBullishDisplacement =
                current.c > current.o &&
                (current.c - current.l) / currentRange >= CLOSE_UPPER_QUARTILE;

            bool isBearishDisplacement =
                current.c < current.o &&
                (current.h - current.c) / currentRange >= (1.0 - CLOSE_LOWER_QUARTILE);

            // Bullish displacement → last bearish candle in previous bars is the OB
            if (isBullishDisplacement)
            {
                for (int i = 3; i >= 0; i--)
                {
                    var candidate = _obBuffer[i];
                    if (candidate.c < candidate.o) // bearish candle
                    {
                        var ob = new OrderBlock
                        {
                            ZoneLow = candidate.l,
                            ZoneHigh = candidate.h,
                            Direction = TradeDirection.Long,
                            BarIndex = barIndex - 1
                        };
                        _bullOBs.Add(ob);
                        EnforceMaxOBs(_bullOBs);
                        _logger.Debug($"[LiquidityEngine] Bull OB detected: [{ob.ZoneLow:F2}-{ob.ZoneHigh:F2}] (bar {ob.BarIndex})");
                        break;
                    }
                }
            }

            // Bearish displacement → last bullish candle in previous bars is the OB
            if (isBearishDisplacement)
            {
                for (int i = 3; i >= 0; i--)
                {
                    var candidate = _obBuffer[i];
                    if (candidate.c > candidate.o) // bullish candle
                    {
                        var ob = new OrderBlock
                        {
                            ZoneLow = candidate.l,
                            ZoneHigh = candidate.h,
                            Direction = TradeDirection.Short,
                            BarIndex = barIndex - 1
                        };
                        _bearOBs.Add(ob);
                        EnforceMaxOBs(_bearOBs);
                        _logger.Debug($"[LiquidityEngine] Bear OB detected: [{ob.ZoneLow:F2}-{ob.ZoneHigh:F2}] (bar {ob.BarIndex})");
                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Expires FVGs that have exceeded the maximum age and marks those whose
        /// midpoint has been traded through as consumed.
        /// </summary>
        private void ExpireFVGs(int currentBarIndex, double closePrice)
        {
            foreach (var fvg in _bullFVGs)
            {
                if (currentBarIndex - fvg.BarIndex > FVG_MAX_AGE_BARS)
                    fvg.Consumed = true;
                else if (closePrice < fvg.Midpoint)          // price filled through the midpoint bearishly
                    fvg.Consumed = true;
            }

            foreach (var fvg in _bearFVGs)
            {
                if (currentBarIndex - fvg.BarIndex > FVG_MAX_AGE_BARS)
                    fvg.Consumed = true;
                else if (closePrice > fvg.Midpoint)          // price filled through the midpoint bullishly
                    fvg.Consumed = true;
            }
        }

        /// <summary>
        /// Invalidates Order Blocks where price has closed through the opposing edge,
        /// confirming the zone has been breached.
        /// </summary>
        private void InvalidateOrderBlocks(double closePrice)
        {
            foreach (var ob in _bullOBs)
            {
                // Bull OB invalidated if price closes below the zone low
                if (closePrice < ob.ZoneLow)
                    ob.Invalidated = true;
            }

            foreach (var ob in _bearOBs)
            {
                // Bear OB invalidated if price closes above the zone high
                if (closePrice > ob.ZoneHigh)
                    ob.Invalidated = true;
            }
        }

        /// <summary>
        /// Returns <c>true</c> when any existing pool price is within
        /// <see cref="DEDUP_TICK_TOLERANCE"/> ticks of <paramref name="price"/>.
        /// </summary>
        private bool IsDuplicatePool(List<SwingPoint> pool, double price)
        {
            double tolerance = DEDUP_TICK_TOLERANCE * _tickSize;
            return pool.Any(p => Math.Abs(p.Price - price) <= tolerance);
        }

        /// <summary>
        /// Removes the oldest entry from <paramref name="fvgList"/> when the list
        /// exceeds <see cref="FVG_MAX_ACTIVE"/>.
        /// </summary>
        private static void EnforceMaxFVGs(List<FairValueGap> fvgList)
        {
            while (fvgList.Count > FVG_MAX_ACTIVE)
                fvgList.RemoveAt(0);
        }

        /// <summary>
        /// Removes the oldest entry from <paramref name="obList"/> when the list
        /// exceeds <see cref="OB_MAX_PER_DIRECTION"/>.
        /// </summary>
        private static void EnforceMaxOBs(List<OrderBlock> obList)
        {
            while (obList.Count > OB_MAX_PER_DIRECTION)
                obList.RemoveAt(0);
        }
    }
}
