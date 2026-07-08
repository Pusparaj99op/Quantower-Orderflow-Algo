#nullable enable
// ============================================================
// MarketStructureEngine.cs — LucidGoldFlowScalper
// Analyses market structure across three timeframes (HTF=60 min,
// MidTF=15 min, EntryTF=3 min) to determine directional bias,
// detect Market-Structure Shifts (MSS), Change-of-Character (CHOCH),
// and displacement bars.  All public surface is thread-safe by
// convention: OnNewBar must be called from a single dedicated thread.
// ============================================================

using System;
using System.Collections.Generic;
using System.Linq;
using TradingPlatform.BusinessLayer;

namespace LucidGoldFlowScalper
{
    /// <summary>
    /// Analyses three timeframes to build a coherent market-structure picture:
    /// <list type="bullet">
    ///   <item><description><b>HTF (60 min)</b> – produces the macro directional bias (<see cref="HTFBias"/>).</description></item>
    ///   <item><description><b>MidTF (15 min)</b> – detects Market-Structure Shifts (MSS).</description></item>
    ///   <item><description><b>EntryTF (3 min)</b> – detects Change-of-Character (CHOCH) and displacement bars.</description></item>
    /// </list>
    /// Call <see cref="OnNewBar"/> once for every completed bar on any of the three timeframes.
    /// Read state via <see cref="GetStructureSignal"/>, <see cref="GetHTFBias"/>, and helper accessors.
    /// </summary>
    public sealed class MarketStructureEngine
    {
        // ------------------------------------------------------------------ //
        //  Inner type: per-timeframe state container
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Holds all price-history buffers and swing lists for a single timeframe.
        /// </summary>
        private sealed class TimeframeStructure
        {
            /// <summary>Human-readable label: "HTF", "MidTF", or "EntryTF".</summary>
            public string Name { get; }

            /// <summary>Timeframe period expressed in whole minutes (60, 15, or 3).</summary>
            public int PeriodMinutes { get; }

            /// <summary>Number of bars required on each side of a pivot bar for fractal confirmation.</summary>
            public int FractalN { get; }

            /// <summary>Ring buffer of completed bar highs, oldest element first.</summary>
            public CircularBuffer<double> Highs { get; }

            /// <summary>Ring buffer of completed bar lows, oldest element first.</summary>
            public CircularBuffer<double> Lows { get; }

            /// <summary>Ring buffer of completed bar closes, oldest element first.</summary>
            public CircularBuffer<double> Closes { get; }

            /// <summary>Ring buffer of completed bar volumes, oldest element first.</summary>
            public CircularBuffer<double> Volumes { get; }

            /// <summary>Confirmed swing highs, ordered oldest to newest (capped at <see cref="StrategyParameters.SWING_HISTORY_COUNT"/>).</summary>
            public List<SwingPoint> SwingHighs { get; } = new();

            /// <summary>Confirmed swing lows, ordered oldest to newest (capped at <see cref="StrategyParameters.SWING_HISTORY_COUNT"/>).</summary>
            public List<SwingPoint> SwingLows { get; } = new();

            /// <summary>Total bars received since the engine was constructed.</summary>
            public int BarCount { get; set; }

            /// <summary>
            /// Returns <see langword="true"/> once the timeframe has accumulated at least
            /// <see cref="StrategyParameters.WARMUP_BARS_REQUIRED"/> bars.
            /// </summary>
            public bool IsWarmedUp => BarCount >= StrategyParameters.WARMUP_BARS_REQUIRED;

            /// <summary>
            /// Initialises a new <see cref="TimeframeStructure"/>.
            /// </summary>
            /// <param name="name">Human-readable label.</param>
            /// <param name="periodMinutes">Timeframe period in minutes.</param>
            /// <param name="fractalN">Bars required on each side for fractal confirmation.</param>
            /// <param name="bufferSize">Capacity of all price/volume ring buffers.</param>
            public TimeframeStructure(string name, int periodMinutes, int fractalN, int bufferSize)
            {
                Name          = name;
                PeriodMinutes = periodMinutes;
                FractalN      = fractalN;
                Highs         = new CircularBuffer<double>(bufferSize);
                Lows          = new CircularBuffer<double>(bufferSize);
                Closes        = new CircularBuffer<double>(bufferSize);
                Volumes       = new CircularBuffer<double>(bufferSize);
            }
        }

        // ------------------------------------------------------------------ //
        //  Dependencies
        // ------------------------------------------------------------------ //

        private readonly StrategyLogger _logger;
        private readonly double _tickSize;

        // ------------------------------------------------------------------ //
        //  Per-timeframe state
        // ------------------------------------------------------------------ //

        private readonly TimeframeStructure _htf;
        private readonly TimeframeStructure _midTF;
        private readonly TimeframeStructure _entryTF;

        // ------------------------------------------------------------------ //
        //  Signal state
        // ------------------------------------------------------------------ //

        private HTFBias       _currentHTFBias         = HTFBias.Neutral;
        private bool          _mssDetected             = false;
        private TradeDirection _mssDirection           = TradeDirection.Neutral;
        private bool          _chochDetected           = false;
        private TradeDirection _chochDirection         = TradeDirection.Neutral;
        private int           _chochBarsRemaining      = 0;   // countdown to CHOCH expiry
        private bool          _displacementDetected    = false;
        private TradeDirection _displacementDirection  = TradeDirection.Neutral;
        private double        _avgBarRange             = 0.0;  // EMA of entry-TF bar ranges
        private bool          _avgBarRangeInitialised  = false;

        // ------------------------------------------------------------------ //
        //  Constructor
        // ------------------------------------------------------------------ //

        /// <summary>
        /// Initialises the <see cref="MarketStructureEngine"/>.
        /// </summary>
        /// <param name="logger">
        ///   A <see cref="StrategyLogger"/> instance used to emit debug and informational messages.
        /// </param>
        /// <param name="tickSize">
        ///   Instrument tick size (minimum price movement).  Used as a tolerance when
        ///   comparing prices to swing levels.
        /// </param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="logger"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="tickSize"/> is not positive.</exception>
        public MarketStructureEngine(StrategyLogger logger, double tickSize)
        {
            _logger   = logger   ?? throw new ArgumentNullException(nameof(logger));
            _tickSize = tickSize > 0
                ? tickSize
                : throw new ArgumentOutOfRangeException(nameof(tickSize), "Tick size must be positive.");

            // Instantiate per-timeframe containers as specified in the design.
            _htf     = new TimeframeStructure("HTF",     periodMinutes: 60, fractalN: 8, bufferSize:  50);
            _midTF   = new TimeframeStructure("MidTF",   periodMinutes: 15, fractalN: 5, bufferSize: 100);
            _entryTF = new TimeframeStructure("EntryTF", periodMinutes:  3, fractalN: 3, bufferSize: 200);
        }

        // ================================================================== //
        //  Public API
        // ================================================================== //

        /// <summary>
        /// Processes one completed bar on the timeframe identified by <paramref name="periodMinutes"/>.
        /// </summary>
        /// <remarks>
        /// This method must be called from the same thread for all timeframes.  Bars must be supplied
        /// in chronological order per timeframe; out-of-order bars produce undefined behaviour.
        /// <para>
        /// Routing logic:
        /// <list type="bullet">
        ///   <item><description>60  → HTF  → <see cref="UpdateHTFBias"/></description></item>
        ///   <item><description>15  → MidTF → <see cref="DetectMSS"/></description></item>
        ///   <item><description>3   → EntryTF → <see cref="DetectCHOCH"/>, <see cref="DetectDisplacement"/>, <see cref="UpdateAvgBarRange"/></description></item>
        /// </list>
        /// </para>
        /// </remarks>
        /// <param name="periodMinutes">Timeframe period in minutes (3, 15, or 60).</param>
        /// <param name="open">Bar open price.</param>
        /// <param name="high">Bar high price.</param>
        /// <param name="low">Bar low price.</param>
        /// <param name="close">Bar close price.</param>
        /// <param name="volume">Bar volume.</param>
        public void OnNewBar(int periodMinutes, double open, double high, double low, double close, double volume)
        {
            TimeframeStructure? tf = periodMinutes switch
            {
                60 => _htf,
                15 => _midTF,
                 3 => _entryTF,
                _  => null
            };

            if (tf is null)
            {
                _logger.Warn($"OnNewBar: unrecognised period {periodMinutes} min – bar ignored.");
                return;
            }

            // Append OHLCV data to the ring buffers.
            tf.Highs.Add(high);
            tf.Lows.Add(low);
            tf.Closes.Add(close);
            tf.Volumes.Add(volume);
            tf.BarCount++;

            // Run swing detection on the newly updated buffer.
            DetectSwings(tf);

            // Timeframe-specific downstream analysis.
            if (tf == _htf)
            {
                UpdateHTFBias();
            }
            else if (tf == _midTF)
            {
                DetectMSS(_midTF);
            }
            else // _entryTF
            {
                // Decrement CHOCH expiry counter if a CHOCH is outstanding.
                if (_chochDetected)
                {
                    _chochBarsRemaining--;
                    if (_chochBarsRemaining <= 0)
                    {
                        _chochDetected  = false;
                        _chochDirection = TradeDirection.Neutral;
                        _logger.Debug("CHOCH expired (3-bar window elapsed).");
                    }
                }

                // Reset single-bar displacement flag each bar; DetectDisplacement will re-set if warranted.
                _displacementDetected   = false;
                _displacementDirection  = TradeDirection.Neutral;

                UpdateAvgBarRange(high - low);
                DetectCHOCH(_entryTF);
                DetectDisplacement(_entryTF);
            }
        }

        /// <summary>
        /// Returns the current higher-timeframe directional bias.
        /// </summary>
        public HTFBias GetHTFBias() => _currentHTFBias;

        /// <summary>Gets the high of the previous completed bar on the entry timeframe.</summary>
        public double PreviousBarHigh => _entryTF.Highs.Count >= 2
            ? _entryTF.Highs[_entryTF.Highs.Count - 2]
            : 0.0;

        /// <summary>Gets the low of the previous completed bar on the entry timeframe.</summary>
        public double PreviousBarLow => _entryTF.Lows.Count >= 2
            ? _entryTF.Lows[_entryTF.Lows.Count - 2]
            : 0.0;

        /// <summary>
        /// Builds and returns a <see cref="StructureSignal"/> snapshot of the current engine state,
        /// including a weighted confluence score.
        /// </summary>
        /// <remarks>
        /// Score contributions:
        /// <list type="bullet">
        ///   <item><description>+20 — HTF bias is Bullish.</description></item>
        ///   <item><description>-20 — HTF bias is Bearish.</description></item>
        ///   <item><description>+20 — MSS detected in the same direction as HTF bias.</description></item>
        ///   <item><description>-20 — MSS detected against HTF bias.</description></item>
        ///   <item><description>+25 — CHOCH detected in the same direction as HTF bias.</description></item>
        ///   <item><description>+10 — Displacement detected in the same direction as HTF bias (bonus).</description></item>
        /// </list>
        /// </remarks>
        public StructureSignal GetStructureSignal()
        {
            int score = 0;

            // Bias contribution.
            if (_currentHTFBias == HTFBias.Bullish)
                score += 20;
            else if (_currentHTFBias == HTFBias.Bearish)
                score -= 20;

            // MSS contribution.
            if (_mssDetected)
            {
                bool aligned = (_currentHTFBias == HTFBias.Bullish && _mssDirection == TradeDirection.Long)
                            || (_currentHTFBias == HTFBias.Bearish && _mssDirection == TradeDirection.Short);
                score += aligned ? 20 : -20;
            }

            // CHOCH contribution.
            if (_chochDetected)
            {
                bool aligned = (_currentHTFBias == HTFBias.Bullish && _chochDirection == TradeDirection.Long)
                            || (_currentHTFBias == HTFBias.Bearish && _chochDirection == TradeDirection.Short);
                if (aligned) score += 25;
            }

            // Displacement bonus.
            if (_displacementDetected)
            {
                bool aligned = (_currentHTFBias == HTFBias.Bullish && _displacementDirection == TradeDirection.Long)
                            || (_currentHTFBias == HTFBias.Bearish && _displacementDirection == TradeDirection.Short);
                if (aligned) score += 10;
            }

            return new StructureSignal
            {
                HTFBias              = _currentHTFBias,
                MSSDetected          = _mssDetected,
                MSSDirection         = _mssDirection,
                CHOCHDetected        = _chochDetected,
                CHOCHDirection       = _chochDirection,
                DisplacementDetected = _displacementDetected,
                DisplacementDirection = _displacementDirection,
                Score                = score
            };
        }

        /// <summary>
        /// Returns <see langword="true"/> when all three timeframes have accumulated at least
        /// <see cref="StrategyParameters.WARMUP_BARS_REQUIRED"/> bars.
        /// </summary>
        public bool IsWarmedUp() =>
            _htf.IsWarmedUp && _midTF.IsWarmedUp && _entryTF.IsWarmedUp;

        /// <summary>
        /// Returns the most recent unswept HTF swing high price and swing low price as a tuple,
        /// or <see langword="null"/> if either side has no unswept swing points yet.
        /// </summary>
        /// <returns>
        /// <c>(high, low)</c> where <c>high</c> is the most recent unswept HTF swing-high price
        /// and <c>low</c> is the most recent unswept HTF swing-low price; <see langword="null"/> when
        /// either list has no unswept entries.
        /// </returns>
        public (double high, double low)? GetLatestHTFSwingRange()
        {
            SwingPoint? latestHigh = _htf.SwingHighs.LastOrDefault(sp => !sp.Swept);
            SwingPoint? latestLow  = _htf.SwingLows.LastOrDefault(sp  => !sp.Swept);

            if (latestHigh is null || latestLow is null)
                return null;

            return (latestHigh.Price, latestLow.Price);
        }

        /// <summary>
        /// Returns the current exponential moving average of entry-timeframe bar ranges.
        /// Returns 0 until the first bar is received.
        /// </summary>
        public double GetAvgBarRange() => _avgBarRange;

        // ================================================================== //
        //  Private analysis methods
        // ================================================================== //

        /// <summary>
        /// Runs classic N-bar fractal detection on the buffer stored in <paramref name="tf"/> and
        /// registers any newly confirmed swing high or swing low.
        /// </summary>
        /// <remarks>
        /// A pivot is confirmed once exactly N bars have formed on both sides of the candidate bar.
        /// Given that bars arrive newest-last, the candidate position is
        /// <c>Count - FractalN - 1</c> (0-indexed from oldest).
        /// If that index is not yet available the method returns without action.
        ///
        /// After a new swing is added, all existing same-side swings are checked for sweep:
        /// if the most recent close has traded through an older swing level it is marked swept.
        /// </remarks>
        /// <param name="tf">The timeframe structure whose buffers are examined.</param>
        private void DetectSwings(TimeframeStructure tf)
        {
            int n = tf.FractalN;
            int count = tf.Highs.Count;

            // Need at least (2*N + 1) bars to evaluate one candidate.
            if (count < 2 * n + 1)
                return;

            // The candidate is the bar at logical index (count - n - 1).
            int candidateIdx = count - n - 1;
            double candidateHigh   = tf.Highs[candidateIdx];
            double candidateLow    = tf.Lows[candidateIdx];
            double candidateVolume = tf.Volumes[candidateIdx];
            double latestClose     = tf.Closes[tf.Closes.Count - 1];

            // ── Swing-high check ──────────────────────────────────────────────
            bool isSwingHigh = true;
            for (int i = 0; i < count && isSwingHigh; i++)
            {
                if (i == candidateIdx) continue;
                bool isLeftSide  = i >= candidateIdx - n && i < candidateIdx;
                bool isRightSide = i > candidateIdx && i <= candidateIdx + n;
                if ((isLeftSide || isRightSide) && tf.Highs[i] >= candidateHigh)
                    isSwingHigh = false;
            }

            // Only register if this exact bar index has not already been registered.
            if (isSwingHigh && !tf.SwingHighs.Any(sp => sp.BarIndex == tf.BarCount - n - 1))
            {
                var swing = new SwingPoint { Price = candidateHigh, BarIndex = tf.BarCount - n - 1, Volume = candidateVolume, Timestamp = DateTime.UtcNow, IsHigh = true };

                tf.SwingHighs.Add(swing);
                if (tf.SwingHighs.Count > StrategyParameters.SWING_HISTORY_COUNT)
                    tf.SwingHighs.RemoveAt(0);

                _logger.Debug($"Swing detected on {tf.Name}: High at {candidateHigh:F5}");
            }

            // ── Swing-low check ───────────────────────────────────────────────
            bool isSwingLow = true;
            for (int i = 0; i < count && isSwingLow; i++)
            {
                if (i == candidateIdx) continue;
                bool isLeftSide  = i >= candidateIdx - n && i < candidateIdx;
                bool isRightSide = i > candidateIdx && i <= candidateIdx + n;
                if ((isLeftSide || isRightSide) && tf.Lows[i] <= candidateLow)
                    isSwingLow = false;
            }

            if (isSwingLow && !tf.SwingLows.Any(sp => sp.BarIndex == tf.BarCount - n - 1))
            {
                var swing = new SwingPoint { Price = candidateLow, BarIndex = tf.BarCount - n - 1, Volume = candidateVolume, Timestamp = DateTime.UtcNow, IsHigh = false };

                tf.SwingLows.Add(swing);
                if (tf.SwingLows.Count > StrategyParameters.SWING_HISTORY_COUNT)
                    tf.SwingLows.RemoveAt(0);

                _logger.Debug($"Swing detected on {tf.Name}: Low at {candidateLow:F5}");
            }

            // ── Mark swept swings using the latest close ───────────────────────
            // A swing high is swept if the latest close is above it.
            foreach (SwingPoint sp in tf.SwingHighs)
            {
                if (!sp.Swept && latestClose > sp.Price + _tickSize * 0.5)
                    sp.Swept = true;
            }
            // A swing low is swept if the latest close is below it.
            foreach (SwingPoint sp in tf.SwingLows)
            {
                if (!sp.Swept && latestClose < sp.Price - _tickSize * 0.5)
                    sp.Swept = true;
            }
        }

        /// <summary>
        /// Updates <see cref="_currentHTFBias"/> based on the relationship between the latest HTF close
        /// and the most recent unswept HTF swing levels.
        /// </summary>
        /// <remarks>
        /// Logic:
        /// <list type="bullet">
        ///   <item><description><b>Bullish</b> — latest close breaks above the most recent unswept swing high.</description></item>
        ///   <item><description><b>Bearish</b> — latest close breaks below the most recent unswept swing low.</description></item>
        ///   <item><description><b>Neutral</b> — insufficient data or price is within the most recent swing range.</description></item>
        /// </list>
        /// Any change of bias is logged at INFO level.
        /// </remarks>
        private void UpdateHTFBias()
        {
            if (_htf.Closes.Count == 0) return;

            double latestClose = _htf.Closes[_htf.Closes.Count - 1];

            SwingPoint? latestUnsweptHigh = _htf.SwingHighs.LastOrDefault(sp => !sp.Swept);
            SwingPoint? latestUnsweptLow  = _htf.SwingLows.LastOrDefault(sp  => !sp.Swept);

            HTFBias newBias = HTFBias.Neutral;

            if (latestUnsweptHigh is not null && latestClose > latestUnsweptHigh.Price + _tickSize * 0.5)
                newBias = HTFBias.Bullish;
            else if (latestUnsweptLow is not null && latestClose < latestUnsweptLow.Price - _tickSize * 0.5)
                newBias = HTFBias.Bearish;

            if (newBias != _currentHTFBias)
            {
                _logger.Info($"HTF Bias changed: {_currentHTFBias} → {newBias} (close={latestClose:F5})");
                _currentHTFBias = newBias;
            }
        }

        /// <summary>
        /// Detects a Market-Structure Shift (MSS) on the supplied <paramref name="tf"/>.
        /// </summary>
        /// <remarks>
        /// <b>Bullish MSS</b>: The last three confirmed swing highs form a series of lower highs
        /// (descending), and the current bar's close is above the highest of those three levels —
        /// indicating a structural break to the upside.
        ///
        /// <b>Bearish MSS</b>: The last three confirmed swing lows form a series of higher lows
        /// (ascending), and the current bar's close is below the lowest of those three levels —
        /// indicating a structural break to the downside.
        ///
        /// When an MSS is confirmed the flags <see cref="_mssDetected"/> and
        /// <see cref="_mssDirection"/> are updated and the event is logged at INFO level.
        /// </remarks>
        /// <param name="tf">The timeframe structure to examine (typically MidTF).</param>
        private void DetectMSS(TimeframeStructure tf)
        {
            if (tf.Closes.Count == 0) return;
            double close = tf.Closes[tf.Closes.Count - 1];

            // ── Bullish MSS ───────────────────────────────────────────────────
            // Require at least 3 swing highs.
            if (tf.SwingHighs.Count >= 3)
            {
                // Take the last 3 swing highs.
                int cnt = tf.SwingHighs.Count;
                SwingPoint sh1 = tf.SwingHighs[cnt - 3]; // oldest of the three
                SwingPoint sh2 = tf.SwingHighs[cnt - 2];
                SwingPoint sh3 = tf.SwingHighs[cnt - 1]; // most recent

                // Check for a series of lower highs: sh1 > sh2 > sh3.
                bool lowerHighs = sh1.Price > sh2.Price && sh2.Price > sh3.Price;

                // Breakout: close is above the highest of the three (sh1).
                bool breakout = close > sh1.Price + _tickSize * 0.5;

                if (lowerHighs && breakout)
                {
                    bool changed = !_mssDetected || _mssDirection != TradeDirection.Long;
                    _mssDetected  = true;
                    _mssDirection = TradeDirection.Long;
                    if (changed)
                        _logger.Info($"MSS detected: Long (bullish break of {sh1.Price:F5} on {tf.Name})");
                    return;
                }
            }

            // ── Bearish MSS ───────────────────────────────────────────────────
            if (tf.SwingLows.Count >= 3)
            {
                int cnt = tf.SwingLows.Count;
                SwingPoint sl1 = tf.SwingLows[cnt - 3]; // oldest
                SwingPoint sl2 = tf.SwingLows[cnt - 2];
                SwingPoint sl3 = tf.SwingLows[cnt - 1]; // most recent

                // Series of higher lows: sl1 < sl2 < sl3.
                bool higherLows = sl1.Price < sl2.Price && sl2.Price < sl3.Price;

                // Breakdown: close is below the lowest of the three (sl1).
                bool breakdown = close < sl1.Price - _tickSize * 0.5;

                if (higherLows && breakdown)
                {
                    bool changed = !_mssDetected || _mssDirection != TradeDirection.Short;
                    _mssDetected  = true;
                    _mssDirection = TradeDirection.Short;
                    if (changed)
                        _logger.Info($"MSS detected: Short (bearish break of {sl1.Price:F5} on {tf.Name})");
                    return;
                }
            }

            // If neither condition holds, clear the MSS flag so it does not
            // persist indefinitely across bars.
            _mssDetected  = false;
            _mssDirection = TradeDirection.Neutral;
        }

        /// <summary>
        /// Detects a Change-of-Character (CHOCH) on the entry timeframe.
        /// </summary>
        /// <remarks>
        /// CHOCH is defined as the first bar on the entry TF that closes through the most recent
        /// swing level <i>in the direction of the HTF bias</i> after a counter-trend pullback:
        /// <list type="bullet">
        ///   <item>
        ///     <description>
        ///       <b>Long CHOCH</b>: HTF bias Bullish AND the current entry-TF close is above the
        ///       most recent swing high AND that swing high is lower than the preceding swing high
        ///       (confirming a pullback has just been breached).
        ///     </description>
        ///   </item>
        ///   <item>
        ///     <description>
        ///       <b>Short CHOCH</b>: HTF bias Bearish AND the current entry-TF close is below the
        ///       most recent swing low AND that swing low is higher than the preceding swing low.
        ///     </description>
        ///   </item>
        /// </list>
        /// Once detected, the CHOCH flag expires after <see cref="StrategyParameters.CHOCH_EXPIRY_BARS"/> bars.
        /// The expiry countdown is managed in <see cref="OnNewBar"/>.
        /// </remarks>
        /// <param name="tf">The entry timeframe structure.</param>
        private void DetectCHOCH(TimeframeStructure tf)
        {
            // Do not override an already-active CHOCH (let it expire naturally).
            if (_chochDetected) return;
            if (tf.Closes.Count == 0) return;

            double close = tf.Closes[tf.Closes.Count - 1];

            // ── Long CHOCH (bias must be Bullish) ─────────────────────────────
            if (_currentHTFBias == HTFBias.Bullish && tf.SwingHighs.Count >= 2)
            {
                int cnt = tf.SwingHighs.Count;
                SwingPoint prevHigh = tf.SwingHighs[cnt - 2]; // second-most recent
                SwingPoint lastHigh = tf.SwingHighs[cnt - 1]; // most recent

                // Pullback condition: the most recent swing high is lower than the prior one.
                bool lowerHighPullback = lastHigh.Price < prevHigh.Price;

                // CHOCH trigger: close breaks above the most recent (lower) swing high.
                bool breakAbove = close > lastHigh.Price + _tickSize * 0.5;

                if (lowerHighPullback && breakAbove)
                {
                    _chochDetected       = true;
                    _chochDirection      = TradeDirection.Long;
                    _chochBarsRemaining  = StrategyParameters.CHOCH_EXPIRY_BARS;
                    _logger.Info($"CHOCH detected: Long on {tf.Name} (close={close:F5} > swing high={lastHigh.Price:F5})");
                }
            }

            // ── Short CHOCH (bias must be Bearish) ────────────────────────────
            else if (_currentHTFBias == HTFBias.Bearish && tf.SwingLows.Count >= 2)
            {
                int cnt = tf.SwingLows.Count;
                SwingPoint prevLow = tf.SwingLows[cnt - 2];
                SwingPoint lastLow = tf.SwingLows[cnt - 1];

                // Pullback condition: the most recent swing low is higher than the prior one.
                bool higherLowPullback = lastLow.Price > prevLow.Price;

                // CHOCH trigger: close breaks below the most recent (higher) swing low.
                bool breakBelow = close < lastLow.Price - _tickSize * 0.5;

                if (higherLowPullback && breakBelow)
                {
                    _chochDetected       = true;
                    _chochDirection      = TradeDirection.Short;
                    _chochBarsRemaining  = StrategyParameters.CHOCH_EXPIRY_BARS;
                    _logger.Info($"CHOCH detected: Short on {tf.Name} (close={close:F5} < swing low={lastLow.Price:F5})");
                }
            }
        }

        /// <summary>
        /// Detects an impulsive displacement bar on the entry timeframe.
        /// </summary>
        /// <remarks>
        /// Criteria for a displacement bar:
        /// <list type="number">
        ///   <item><description>Bar range (high − low) ≥ <see cref="StrategyParameters.DISPLACEMENT_RANGE_MULTIPLIER"/> × <see cref="_avgBarRange"/>.</description></item>
        ///   <item><description>
        ///     <b>Bullish displacement</b>: close is in the upper <see cref="StrategyParameters.DISPLACEMENT_CLOSE_FRACTION"/> (25%) of the bar's range.
        ///   </description></item>
        ///   <item><description>
        ///     <b>Bearish displacement</b>: close is in the lower <see cref="StrategyParameters.DISPLACEMENT_CLOSE_FRACTION"/> (25%) of the bar's range.
        ///   </description></item>
        /// </list>
        /// Results are stored in <see cref="_displacementDetected"/> and <see cref="_displacementDirection"/>.
        /// The flag is reset at the start of each new entry-TF bar in <see cref="OnNewBar"/>.
        /// </remarks>
        /// <param name="tf">The entry timeframe structure.</param>
        private void DetectDisplacement(TimeframeStructure tf)
        {
            int count = tf.Highs.Count;
            if (count == 0 || _avgBarRange <= 0.0) return;

            double high  = tf.Highs[tf.Highs.Count - 1];
            double low   = tf.Lows[tf.Lows.Count - 1];
            double close = tf.Closes[tf.Closes.Count - 1];
            double range = high - low;

            // Condition 1: range is at least 2× the average range.
            if (range < StrategyParameters.DISPLACEMENT_RANGE_MULTIPLIER * _avgBarRange)
                return;

            double fraction = StrategyParameters.DISPLACEMENT_CLOSE_FRACTION;
            double upperThreshold = high - range * fraction; // top 25% threshold
            double lowerThreshold = low  + range * fraction; // bottom 25% threshold

            if (close >= upperThreshold)
            {
                _displacementDetected  = true;
                _displacementDirection = TradeDirection.Long;
                _logger.Debug($"Displacement (Long): range={range:F5} vs avg={_avgBarRange:F5}, close={close:F5}");
            }
            else if (close <= lowerThreshold)
            {
                _displacementDetected  = true;
                _displacementDirection = TradeDirection.Short;
                _logger.Debug($"Displacement (Short): range={range:F5} vs avg={_avgBarRange:F5}, close={close:F5}");
            }
        }

        /// <summary>
        /// Maintains a single-pole EMA of entry-timeframe bar ranges.
        /// </summary>
        /// <remarks>
        /// Formula: <c>_avgBarRange = _avgBarRange × 0.9 + range × 0.1</c><br/>
        /// On the very first call the EMA is seeded with the raw range so there is no
        /// cold-start distortion.
        /// </remarks>
        /// <param name="range">The current bar's price range (high − low).</param>
        private void UpdateAvgBarRange(double range)
        {
            if (!_avgBarRangeInitialised)
            {
                _avgBarRange            = range;
                _avgBarRangeInitialised = true;
            }
            else
            {
                _avgBarRange = _avgBarRange * StrategyParameters.AVG_RANGE_EMA_DECAY
                             + range        * (1.0 - StrategyParameters.AVG_RANGE_EMA_DECAY);
            }
        }
    }
}
