#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using TradingPlatform.BusinessLayer;

namespace LucidGoldFlowScalper
{
    // ─────────────────────────────────────────────────────────────────────────────
    //  Supporting data models shared with DOMAnalysisEngine
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Represents a single price level in the aggregated Depth of Market order book.
    /// </summary>
    public sealed class DOMLevel
    {
        /// <summary>Price of this order book level.</summary>
        public double Price { get; init; }

        /// <summary>Total bid size (contracts/lots) resting at this price.</summary>
        public double BidSize { get; set; }

        /// <summary>Total ask size (contracts/lots) resting at this price.</summary>
        public double AskSize { get; set; }
    }

    /// <summary>
    /// Aggregated signal produced by <see cref="DOMAnalysisEngine"/> for the signal aggregator.
    /// </summary>


    // ─────────────────────────────────────────────────────────────────────────────
    //  StrategyParameters — constants used throughout the engine layer
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Central repository for all tunable strategy parameters and algorithm constants.
    /// Change these values to reconfigure the strategy without touching business logic.
    /// </summary>


    // ─────────────────────────────────────────────────────────────────────────────
    //  StrategyLogger — lightweight wrapper consumed by engines
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Strategy-level structured logger. Wraps the Quantower <see cref="Strategy"/>
    /// platform log and optionally writes to a flat file. Engines call the named
    /// level methods so that minimum-level filtering can be applied centrally.
    /// </summary>


    // ─────────────────────────────────────────────────────────────────────────────
    //  DOMAnalysisEngine
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Processes real-time Level 2 (Depth of Market) data to identify institutional
    /// order flow signatures: imbalances, wall levels, absorption events, and fake
    /// wall (spoofing) patterns. Produces a scored <see cref="DOMSignal"/> for the
    /// signal aggregator.
    /// </summary>
    public sealed class DOMAnalysisEngine
    {
        // ─── Dependencies ────────────────────────────────────────────────────────

        private readonly StrategyLogger _logger;

        /// <summary>True when the instrument is Micro Gold (MGC) — adjusts wall size threshold.</summary>
        private readonly bool _isMGC;

        private readonly double _tickSize;

        // ─── Order book state ────────────────────────────────────────────────────

        /// <summary>
        /// Aggregated DOM order book, keyed by price. Updated on every
        /// <see cref="OnLevel2Update"/> call.
        /// </summary>
        private readonly Dictionary<double, DOMLevel> _orderBook = new();

        /// <summary>UTC timestamp of the last DOM snapshot refresh.</summary>
        private DateTime _lastRefresh = DateTime.MinValue;

        /// <summary>UTC timestamp of the last received DOM data (used for freshness check).</summary>
        private DateTime _lastDOMData = DateTime.MinValue;

        // ─── Wall tracking ────────────────────────────────────────────────────────

        /// <summary>
        /// Currently active wall levels: price, total size on the wall side, and the
        /// time the wall was first detected.
        /// </summary>
        private readonly List<(double price, double size, DateTime detectedAt)> _wallLevels = new();

        /// <summary>
        /// Snapshot of wall levels from the previous refresh cycle, used to detect
        /// walls that have been pulled without being traded through.
        /// Key=price, Value=(size at detection, UTC time of detection).
        /// </summary>
        private readonly Dictionary<double, (double size, DateTime seenAt)> _previousWalls = new();

        /// <summary>
        /// Prices at which fake walls (pulled orders without a trade-through) have
        /// been identified.
        /// </summary>
        private readonly List<double> _fakeWallPrices = new();

        /// <summary>Timestamps of fake-wall detection events, parallel to <see cref="_fakeWallPrices"/>.</summary>
        private readonly List<DateTime> _fakeWallDetectedAt = new();

        // ─── Absorption state ─────────────────────────────────────────────────────

        /// <summary>True when an absorption event is active and has not yet expired.</summary>
        private bool _absorptionDetected = false;

        /// <summary>Direction implied by the most recently detected absorption event.</summary>
        private TradeDirection _absorptionDirection = TradeDirection.Neutral;

        /// <summary>UTC timestamp at which the current absorption event was detected.</summary>
        private DateTime _absorptionDetectedAt = DateTime.MinValue;

        // ─── Imbalance state ──────────────────────────────────────────────────────

        /// <summary>True when three or more consecutive levels show bid ≫ ask.</summary>
        private bool _StackedImbalanceBullish = false;

        /// <summary>True when three or more consecutive levels show ask ≫ bid.</summary>
        private bool _StackedImbalanceBearish = false;

        // ─── Current price ────────────────────────────────────────────────────────

        /// <summary>Most recent last-trade or mid price for proximity calculations.</summary>
        private double _currentPrice = 0;

        // ─── Derived threshold ────────────────────────────────────────────────────

        /// <summary>
        /// Wall size threshold in lots/contracts, auto-selected based on
        /// <see cref="_isMGC"/>.
        /// </summary>
        private double _wallSizeThreshold =>
            _isMGC ? StrategyParameters.DOM_WALL_SIZE_MGC : StrategyParameters.DOM_WALL_SIZE_GC;

        // ─── Constructor ──────────────────────────────────────────────────────────

        /// <summary>
        /// Initialises the <see cref="DOMAnalysisEngine"/>.
        /// </summary>
        /// <param name="logger">Strategy logger instance for structured log output.</param>
        /// <param name="isMGC">
        /// Set <c>true</c> when trading Micro Gold Futures (MGC) to use the lower wall
        /// size threshold (<see cref="StrategyParameters.DOM_WALL_SIZE_MGC"/>).
        /// </param>
        /// <param name="tickSize">Tick size of the instrument (e.g., 0.10 for MGC).</param>
        public DOMAnalysisEngine(StrategyLogger logger, bool isMGC, double tickSize)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            if (tickSize <= 0) throw new ArgumentOutOfRangeException(nameof(tickSize), "Tick size must be positive.");
            _isMGC = isMGC;
            _tickSize = tickSize;
        }

        // ─── Public API ───────────────────────────────────────────────────────────

        /// <summary>
        /// Processes a new Level 2 snapshot from the Quantower DOM API.
        /// Updates the order book, detects imbalances, wall levels, and pulled walls.
        /// Calls are throttled to at most once every
        /// <see cref="StrategyParameters.DOM_REFRESH_MS"/> milliseconds.
        /// </summary>
        /// <param name="bids">Read-only list of bid-side Level 2 items.</param>
        /// <param name="asks">Read-only list of ask-side Level 2 items.</param>
        /// <param name="updateTime">UTC timestamp of this update (used for throttling).</param>
        public void OnLevel2Update(
            IReadOnlyList<Level2Item> bids,
            IReadOnlyList<Level2Item> asks,
            DateTime updateTime)
        {
            // ── Throttle ─────────────────────────────────────────────────────────
            if ((updateTime - _lastRefresh).TotalMilliseconds < StrategyParameters.DOM_REFRESH_MS)
                return;

            _lastRefresh = updateTime;
            _lastDOMData = updateTime;

            // ── Rebuild order book ────────────────────────────────────────────────
            _orderBook.Clear();

            // Process bid side (take top DOM_LEVELS levels)
            int bidCount = 0;
            foreach (var item in bids)
            {
                if (bidCount++ >= StrategyParameters.DOM_LEVELS) break;
                if (!_orderBook.TryGetValue(item.Price, out var level))
                {
                    level = new DOMLevel { Price = item.Price };
                    _orderBook[item.Price] = level;
                }
                level.BidSize += item.Size;
            }

            // Process ask side (take top DOM_LEVELS levels)
            int askCount = 0;
            foreach (var item in asks)
            {
                if (askCount++ >= StrategyParameters.DOM_LEVELS) break;
                if (!_orderBook.TryGetValue(item.Price, out var level))
                {
                    level = new DOMLevel { Price = item.Price };
                    _orderBook[item.Price] = level;
                }
                level.AskSize += item.Size;
            }

            // ── Run analyses ──────────────────────────────────────────────────────
            DetectImbalances();
            DetectWalls(updateTime);
            DetectPulling(updateTime);
        }

        /// <summary>
        /// Called by the <c>OrderFlowEngine</c> when a large trade print hits a DOM wall.
        /// Evaluates whether the print constitutes absorption (large size hitting the wall
        /// with minimal resulting price movement).
        /// </summary>
        /// <param name="price">Price level where the large print occurred.</param>
        /// <param name="volume">Print volume in contracts.</param>
        /// <param name="aggressor">Side that initiated the trade (Buy = market buy, Sell = market sell).</param>
        /// <param name="priceMovedLess2Ticks">
        /// True when price moved less than 2 ticks in the aggressor's direction after the print.
        /// </param>
        public void UpdateAbsorptionDetection(
            double price,
            double volume,
            TradeDirection aggressor,
            bool priceMovedLess2Ticks)
        {
            // ── Bearish absorption: market sell hits a large bid wall, price barely moves ──
            if (aggressor == TradeDirection.Short)
            {
                bool largeBidWallPresent = _wallLevels.Any(w =>
                    Math.Abs(w.price - price) <= _tickSize && w.size >= _wallSizeThreshold);

                if (largeBidWallPresent && priceMovedLess2Ticks)
                {
                    _absorptionDetected = true;
                    _absorptionDirection = TradeDirection.Long;  // bid wall absorbed selling → bullish
                    _absorptionDetectedAt = DateTime.UtcNow;
                    _logger.Info($"[DOMAnalysisEngine] Bullish absorption at {price:F2} — sell prints absorbed by bid wall (vol={volume:F0})");
                }
            }

            // ── Bullish absorption: market buy hits a large ask wall, price barely moves ──
            if (aggressor == TradeDirection.Long)
            {
                bool largeAskWallPresent = _wallLevels.Any(w =>
                    Math.Abs(w.price - price) <= _tickSize && w.size >= _wallSizeThreshold);

                if (largeAskWallPresent && priceMovedLess2Ticks)
                {
                    _absorptionDetected = true;
                    _absorptionDirection = TradeDirection.Short; // ask wall absorbed buying → bearish
                    _absorptionDetectedAt = DateTime.UtcNow;
                    _logger.Info($"[DOMAnalysisEngine] Bearish absorption at {price:F2} — buy prints absorbed by ask wall (vol={volume:F0})");
                }
            }
        }

        /// <summary>
        /// Updates the current mid/last-trade price used for proximity calculations
        /// such as nearest-wall lookups.
        /// </summary>
        /// <param name="price">Current market price.</param>
        public void SetCurrentPrice(double price) => _currentPrice = price;

        /// <summary>
        /// Returns <c>true</c> when a DOM snapshot was received within
        /// <see cref="StrategyParameters.DOM_TIMEOUT_SECONDS"/> seconds.
        /// </summary>
        public bool IsDOMDataFresh()
            => (DateTime.UtcNow - _lastDOMData).TotalSeconds < StrategyParameters.DOM_TIMEOUT_SECONDS;

        /// <summary>
        /// Scans wall levels between <paramref name="entryPrice"/> and
        /// <paramref name="targetPrice"/> and returns the price of the nearest such wall,
        /// or <c>null</c> if no wall exists in that range.
        /// </summary>
        /// <param name="entryPrice">Proposed trade entry price.</param>
        /// <param name="targetPrice">Take-profit target price.</param>
        /// <returns>The price of the nearest intervening wall, or <c>null</c>.</returns>
        public double? GetNearestWallBetweenPriceAndTarget(double entryPrice, double targetPrice)
        {
            double lo = Math.Min(entryPrice, targetPrice);
            double hi = Math.Max(entryPrice, targetPrice);

            var walls = _wallLevels
                .Where(w => w.price > lo && w.price < hi)
                .OrderBy(w => Math.Abs(w.price - entryPrice))
                .ToList();

            return walls.Count > 0 ? walls[0].price : null;
        }

        /// <summary>
        /// Builds and returns the current <see cref="DOMSignal"/> representing the
        /// most significant DOM patterns detected in this refresh cycle.
        /// </summary>
        /// <returns>
        /// A <see cref="DOMSignal"/> with scored components and contextual flags.
        /// </returns>
        public DOMSignal GetDOMSignal()
        {
            // ── Absorption expiry check ───────────────────────────────────────────
            if (_absorptionDetected &&
                (DateTime.UtcNow - _absorptionDetectedAt).TotalSeconds > StrategyParameters.ABSORPTION_EXPIRY_SECONDS)
            {
                _absorptionDetected = false;
                _absorptionDirection = TradeDirection.Neutral;
                _logger.Debug("[DOMAnalysisEngine] Absorption detection expired");
            }

            // ── Fake wall check ───────────────────────────────────────────────────
            DateTime fakeWallCutoff = DateTime.UtcNow.AddSeconds(-StrategyParameters.FAKE_WALL_SIGNAL_WINDOW_SECONDS);
            bool recentFakeWall = _fakeWallDetectedAt.Any(t => t >= fakeWallCutoff);

            // ── Nearest wall ──────────────────────────────────────────────────────
            double nearestWallTickRange = StrategyParameters.NEAREST_WALL_TICK_RANGE * _tickSize;
            double? nearestWall = _wallLevels
                .Where(w => Math.Abs(w.price - _currentPrice) <= nearestWallTickRange)
                .OrderBy(w => Math.Abs(w.price - _currentPrice))
                .Select(w => (double?)w.price)
                .FirstOrDefault();

            // ── Score computation ─────────────────────────────────────────────────
            int score = 0;
            if (_absorptionDetected) score += 30;
            if (_StackedImbalanceBullish) score += 20;
            if (_StackedImbalanceBearish) score += 20;
            if (recentFakeWall) score -= 20;

            return new DOMSignal
            {
                AbsorptionDetected = _absorptionDetected,
                AbsorptionDirection = _absorptionDirection,
                StackedImbalanceBullish = _StackedImbalanceBullish,
                StackedImbalanceBearish = _StackedImbalanceBearish,
                FakeWallDetected = recentFakeWall,
                NearestWallPrice = nearestWall,
                DOMDataFresh = IsDOMDataFresh(),
                Score = score
            };
        }

        /// <summary>
        /// Returns <c>true</c> when <paramref name="price"/> has been identified as a
        /// fake (pulled) wall in the current session.
        /// </summary>
        /// <param name="price">Price level to check.</param>
        public bool IsFakeWall(double price) => _fakeWallPrices.Contains(price);

        /// <summary>
        /// Returns all currently tracked wall levels as a list of (price, size) tuples.
        /// </summary>
        public List<(double price, double size)> GetWallLevels()
            => _wallLevels.Select(w => (w.price, w.size)).ToList();

        // ─── Private helpers ──────────────────────────────────────────────────────

        /// <summary>
        /// Scans sorted DOM levels and identifies stacked imbalances where one side
        /// consistently dwarfs the other by <see cref="StrategyParameters.DOM_IMBALANCE_RATIO"/>.
        /// Resets both imbalance flags before each recalculation.
        /// </summary>
        private void DetectImbalances()
        {
            _StackedImbalanceBullish = false;
            _StackedImbalanceBearish = false;

            if (_orderBook.Count < StrategyParameters.DOM_STACKED_LEVELS)
                return;

            var sortedPrices = _orderBook.Keys.OrderBy(p => p).ToList();

            int stackedAsk = 0;
            int stackedBid = 0;

            foreach (double price in sortedPrices)
            {
                var level = _orderBook[price];
                double bid = level.BidSize;
                double ask = level.AskSize;

                // Check ask imbalance: ask dominates bid
                if (ask > 0 && bid > 0 && ask / bid >= StrategyParameters.DOM_IMBALANCE_RATIO)
                {
                    stackedAsk++;
                    stackedBid = 0; // reset opposing counter
                }
                // Check bid imbalance: bid dominates ask
                else if (bid > 0 && ask > 0 && bid / ask >= StrategyParameters.DOM_IMBALANCE_RATIO)
                {
                    stackedBid++;
                    stackedAsk = 0;
                }
                else
                {
                    stackedAsk = 0;
                    stackedBid = 0;
                }

                if (stackedAsk >= StrategyParameters.DOM_STACKED_LEVELS)
                {
                    _StackedImbalanceBearish = true;
                    _logger.Debug("[DOMAnalysisEngine] Stacked ask imbalance detected");
                }

                if (stackedBid >= StrategyParameters.DOM_STACKED_LEVELS)
                {
                    _StackedImbalanceBullish = true;
                    _logger.Debug("[DOMAnalysisEngine] Stacked bid imbalance detected");
                }
            }
        }

        /// <summary>
        /// Scans the current order book for levels whose total side size meets or exceeds
        /// <see cref="_wallSizeThreshold"/>. Maintains the <see cref="_wallLevels"/> list
        /// and snapshots the current wall set into <see cref="_previousWalls"/> for use
        /// by <see cref="DetectPulling"/>.
        /// </summary>
        /// <param name="updateTime">UTC time of this update cycle.</param>
        private void DetectWalls(DateTime updateTime)
        {
            // Snapshot current walls for pulling detection before rebuilding
            _previousWalls.Clear();
            foreach (var wall in _wallLevels)
                _previousWalls[wall.price] = (wall.size, wall.detectedAt);

            // Rebuild active wall list
            _wallLevels.Clear();

            foreach (var kvp in _orderBook)
            {
                double price = kvp.Key;
                var level = kvp.Value;

                // A wall can be on bid or ask side
                double wallSize = Math.Max(level.BidSize, level.AskSize);
                if (wallSize >= _wallSizeThreshold)
                {
                    _wallLevels.Add((price, wallSize, updateTime));
                }
            }
        }

        /// <summary>
        /// Compares the previous wall snapshot against the current wall list to detect
        /// levels that disappeared without being traded through — a signature of spoofing
        /// (fake walls / order pulling). Detected fake walls are added to
        /// <see cref="_fakeWallPrices"/> and a log entry is written at INFO level.
        /// </summary>
        /// <param name="updateTime">UTC time of this update cycle.</param>
        private void DetectPulling(DateTime updateTime)
        {
            double detectionThresholdSeconds = StrategyParameters.FAKE_WALL_DETECT_SECONDS;

            foreach (var kvp in _previousWalls)
            {
                double prevPrice = kvp.Key;
                DateTime seenAt = kvp.Value.seenAt;

                // Wall must have been present for at least FAKE_WALL_DETECT_SECONDS
                if ((updateTime - seenAt).TotalSeconds < detectionThresholdSeconds)
                    continue;

                // Check whether this price still appears in current wall levels
                bool stillPresent = _wallLevels.Any(w => Math.Abs(w.price - prevPrice) < _tickSize * 0.5);
                if (stillPresent)
                    continue;

                // Wall was present but is now gone without being in the current order book
                // at or beyond threshold — classify as fake wall
                if (!_fakeWallPrices.Contains(prevPrice))
                {
                    _fakeWallPrices.Add(prevPrice);
                    _fakeWallDetectedAt.Add(updateTime);
                    _logger.Info($"[DOMAnalysisEngine] Fake wall detected at {prevPrice:F2} — wall pulled after {detectionThresholdSeconds:F1}s");
                }
            }

            // Prune old fake wall records beyond the signal window to avoid unbounded growth
            double pruneWindowSeconds = StrategyParameters.FAKE_WALL_SIGNAL_WINDOW_SECONDS * 6;
            DateTime pruneCutoff = updateTime.AddSeconds(-pruneWindowSeconds);
            for (int i = _fakeWallDetectedAt.Count - 1; i >= 0; i--)
            {
                if (_fakeWallDetectedAt[i] < pruneCutoff)
                {
                    _fakeWallPrices.RemoveAt(i);
                    _fakeWallDetectedAt.RemoveAt(i);
                }
            }
        }
    }
}
