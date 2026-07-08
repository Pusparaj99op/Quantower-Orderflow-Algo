#nullable enable
// =============================================================================
//  LucidGoldFlowScalper — OrderFlowEngine.cs
//  Core intelligence: delta, footprint, tape, pace-of-tape subsystems.
//  Target: .NET 8  |  SDK: TradingPlatform.BusinessLayer
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using TradingPlatform.BusinessLayer;

namespace LucidGoldFlowScalper
{
    // =========================================================================
    //  SHARED ENUMERATIONS
    // =========================================================================

    /// <summary>Direction of an individual tape print or derived signal.</summary>


    /// <summary>Patterns detected in the completed bar's footprint.</summary>
    [Flags]
    public enum FootprintPattern
    {
        /// <summary>No significant pattern.</summary>
        None = 0,
        /// <summary>3+ consecutive price levels with ask/bid >= 3 (bull) or bid/ask >= 3 (bear).</summary>
        StackedImbalance = 1 << 0,
        /// <summary>High volume at swing extreme without price extension.</summary>
        Absorption = 1 << 1,
        /// <summary>Large total volume, tiny range — climactic exhaustion.</summary>
        ExhaustionPrint = 1 << 2,
        /// <summary>Single-print level with extreme unidirectional delta.</summary>
        UnfinishedAuction = 1 << 3,
        /// <summary>Bar delta magnitude exceeds recent standard-deviation threshold.</summary>
        HighDeltaBar = 1 << 4
    }

    // =========================================================================
    //  SHARED STRUCTS
    // =========================================================================

    //  STRATEGY PARAMETERS
    // =========================================================================

    /// <summary>
    /// Central repository of all strategy-wide tuning constants.
    /// Edit values here rather than scattering magic numbers across files.
    /// </summary>


    // =========================================================================
    //  STRATEGY LOGGER
    // =========================================================================

    /// <summary>
    /// Thin logging facade over Quantower's <see cref="Log"/> helper.
    /// Centralises log-level control and prefixing.
    /// </summary>


    // =========================================================================
    //  CIRCULAR BUFFER
    // =========================================================================

    /// <summary>
    /// Fixed-capacity ring buffer providing O(1) Add, O(1) indexed access, and
    /// O(n) enumeration. Not thread-safe by design — call sites are single-threaded.
    /// </summary>
    /// <typeparam name="T">Element type.</typeparam>
    public sealed class CircularBuffer<T>
    {
        private readonly T[] _buffer;
        private int _head = 0;   // index of the oldest element
        private int _tail = 0;   // index where the next element will be written
        private int _count = 0;

        /// <summary>Creates a new CircularBuffer with the given capacity.</summary>
        public CircularBuffer(int capacity)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            _buffer = new T[capacity];
        }

        /// <summary>Maximum number of elements the buffer can hold.</summary>
        public int Capacity => _buffer.Length;

        /// <summary>Current number of elements stored.</summary>
        public int Count => _count;

        /// <summary>True when the buffer has reached its capacity.</summary>
        public bool IsFull => _count == _buffer.Length;

        /// <summary>
        /// Adds an element. When the buffer is full the oldest element is overwritten.
        /// </summary>
        public void Add(T item)
        {
            _buffer[_tail] = item;
            _tail = (_tail + 1) % _buffer.Length;
            if (_count == _buffer.Length)
                _head = (_head + 1) % _buffer.Length;  // overwrite oldest
            else
                _count++;
        }

        /// <summary>
        /// Returns the element at the given logical index (0 = oldest, Count-1 = newest).
        /// </summary>
        public T this[int index]
        {
            get
            {
                if (index < 0 || index >= _count)
                    throw new IndexOutOfRangeException($"Index {index} out of range [0,{_count})");
                return _buffer[(_head + index) % _buffer.Length];
            }
        }

        /// <summary>Returns the newest element, or default if empty.</summary>
        public T? Newest => _count == 0 ? default : _buffer[(_tail - 1 + _buffer.Length) % _buffer.Length];

        /// <summary>Copies elements to a new array, ordered oldest-to-newest.</summary>
        public T[] ToArray()
        {
            var result = new T[_count];
            for (int i = 0; i < _count; i++)
                result[i] = _buffer[(_head + i) % _buffer.Length];
            return result;
        }

        /// <summary>Clears all elements.</summary>
        public void Clear()
        {
            _head = 0; _tail = 0; _count = 0;
            Array.Clear(_buffer, 0, _buffer.Length);
        }
    }

    // =========================================================================
    //  ORDER FLOW ENGINE
    // =========================================================================

    /// <summary>
    /// Core intelligence of the LucidGoldFlowScalper strategy.
    /// <para>
    /// Processes every tape print and bar-close event to compute:
    /// <list type="bullet">
    ///   <item><description>
    ///     Delta signals (micro, bar, session, divergence, exhaustion, absorption).
    ///   </description></item>
    ///   <item><description>
    ///     Footprint patterns (stacked imbalance, absorption, exhaustion print,
    ///     unfinished auction, high-delta bar).
    ///   </description></item>
    ///   <item><description>
    ///     Tape signals (iceberg, stop-run, momentum burst, pace-of-tape).
    ///   </description></item>
    ///   <item><description>
    ///     Delta alignment score for composite entry scoring.
    ///   </description></item>
    /// </list>
    /// </para>
    /// <para>
    /// Design constraints: single-threaded; all public methods are called from the
    /// Quantower strategy thread. No locking is required.
    /// </para>
    /// </summary>
    public sealed class OrderFlowEngine
    {
        // =====================================================================
        //  INJECTED DEPENDENCIES
        // =====================================================================

        private readonly StrategyLogger _logger;
        private readonly bool           _isMGC;
        private readonly double         _tickSize;
        private readonly double         _tickValue;

        // =====================================================================
        //  DELTA TRACKING
        // =====================================================================

        /// <summary>
        /// Cumulative delta for the current session (resets on <see cref="OnSessionReset"/>).
        /// </summary>
        private long _sessionDelta = 0;

        /// <summary>
        /// Cumulative delta for the current bar (resets on <see cref="OnBarClosed"/>).
        /// </summary>
        private long _barDelta = 0;

        /// <summary>
        /// Sum of the last <see cref="StrategyParameters.DELTA_MICRO_WINDOW"/> signed volumes.
        /// </summary>
        private long _microDelta = 0;

        /// <summary>Rolling window of signed volumes for micro-delta computation.</summary>
        private readonly CircularBuffer<long> _microDeltaBuffer
            = new(StrategyParameters.DELTA_MICRO_WINDOW);

        /// <summary>Completed bar deltas retained for look-back analysis.</summary>
        private readonly CircularBuffer<long> _lastBarDeltas
            = new(StrategyParameters.DELTA_LOOKBACK_BARS);

        // Swing tracking for divergence and stop-run detection
        private double _lastSwingHighPrice = 0;
        private double _lastSwingLowPrice  = 0;
        private long   _swingHighDelta     = 0;
        private long   _swingLowDelta      = 0;

        /// <summary>
        /// Bar delta captured at the end of the previous bar, used for divergence logic.
        /// </summary>
        private long _previousBarDeltaForDivergence = 0;

        // =====================================================================
        //  FOOTPRINT TRACKING
        // =====================================================================

        /// <summary>Live footprint for the bar currently in progress.</summary>
        private Dictionary<double, FootprintCell> _currentBarFootprint = new();

        /// <summary>Completed bar footprints (most-recent last in logical order).</summary>
        private readonly CircularBuffer<Dictionary<double, FootprintCell>> _footprintHistory
            = new(StrategyParameters.FOOTPRINT_HISTORY_BARS);

        // Last computed footprint signal — refreshed every OnBarClosed call
        private FootprintSignal _lastFootprintSignal;

        // =====================================================================
        //  TAPE / LARGE-ORDER TRACKING
        // =====================================================================

        /// <summary>Recent large prints for iceberg / stop-run / burst analysis.</summary>
        private readonly List<LargePrint> _recentLargeOrders
            = new(StrategyParameters.RECENT_LARGE_ORDERS_CAPACITY);

        /// <summary>
        /// Recent tape prints for aggression / burst direction analysis.
        /// Tuple: (UTC timestamp, direction, volume).
        /// </summary>
        private readonly CircularBuffer<(DateTime ts, TradeDirection dir, double vol)> _recentPrints
            = new(StrategyParameters.AGGRESSION_WINDOW_PRINTS);

        // ----- Pace of tape --------------------------------------------------
        private double   _avgPrintsPerSecond = 0;
        private int      _printCount         = 0;
        private DateTime _paceWindowStart    = DateTime.UtcNow;
        private DateTime _lastPaceSpike      = DateTime.MinValue;

        // ----- Tape pattern results (updated by UpdateTapeAnalysis) ----------
        private bool           _icebergDetected  = false;
        private TradeDirection _icebergDirection = TradeDirection.Neutral;
        private bool           _stopRunDetected  = false;
        private TradeDirection _stopRunDirection = TradeDirection.Neutral;
        private bool           _burstDetected    = false;
        private TradeDirection _burstDirection   = TradeDirection.Neutral;

        // ----- Iceberg candidates (same-price cluster tracking) --------------
        private readonly List<(double price, double vol, DateTime ts)> _iceberg_candidates = new();

        // =====================================================================
        //  DERIVED PROPERTIES
        // =====================================================================

        /// <summary>
        /// Large-lot size threshold based on whether the instrument is MGC or full GC.
        /// </summary>
        private double _largeLotThreshold =>
            _isMGC
                ? StrategyParameters.LARGE_LOT_THRESHOLD_MGC
                : StrategyParameters.LARGE_LOT_THRESHOLD_GC;

        // =====================================================================
        //  PUBLIC PROPERTIES
        // =====================================================================

        /// <summary>Running cumulative delta since the last session reset.</summary>
        public long CurrentSessionDelta => _sessionDelta;

        /// <summary>Sum of signed volumes in the most recent micro-window prints.</summary>
        public long CurrentMicroDelta => _microDelta;

        /// <summary>Running cumulative delta for the current bar.</summary>
        public long CurrentBarDelta => _barDelta;

        // =====================================================================
        //  CONSTRUCTOR
        // =====================================================================

        /// <summary>
        /// Constructs a new <see cref="OrderFlowEngine"/>.
        /// </summary>
        /// <param name="logger">Logging facade — must not be null.</param>
        /// <param name="isMGC">
        /// <see langword="true"/> when trading the Micro Gold (MGC) contract;
        /// <see langword="false"/> for the full GC contract.
        /// </param>
        /// <param name="tickSize">Minimum price increment of the instrument in points.</param>
        /// <param name="tickValue">Dollar value of one tick.</param>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="logger"/> is null.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when <paramref name="tickSize"/> or <paramref name="tickValue"/> are not positive.
        /// </exception>
        public OrderFlowEngine(
            StrategyLogger logger,
            bool isMGC,
            double tickSize,
            double tickValue)
        {
            _logger    = logger    ?? throw new ArgumentNullException(nameof(logger));
            _isMGC     = isMGC;
            _tickSize  = tickSize  > 0
                ? tickSize
                : throw new ArgumentOutOfRangeException(nameof(tickSize),
                    "Tick size must be positive.");
            _tickValue = tickValue > 0
                ? tickValue
                : throw new ArgumentOutOfRangeException(nameof(tickValue),
                    "Tick value must be positive.");

            _logger.Info(
                $"OrderFlowEngine initialised. Instrument: {(_isMGC ? "MGC" : "GC")}, " +
                $"TickSize={_tickSize}, TickValue={_tickValue}, " +
                $"LargeLotThreshold={_largeLotThreshold}");
        }

        // =====================================================================
        //  PUBLIC: TICK INGESTION
        // =====================================================================

        /// <summary>
        /// Called for every tape print received from the Quantower
        /// <c>HistoryItemLast</c> handler.  Updates all delta, footprint, and
        /// tape sub-systems.
        /// </summary>
        /// <param name="price">Execution price of this print.</param>
        /// <param name="volume">Executed volume (contracts).</param>
        /// <param name="aggressor">Which side initiated the trade.</param>
        /// <param name="timestamp">UTC timestamp of the print.</param>
        public void OnNewTrade(
            double price,
            double volume,
            AggressorFlag aggressor,
            DateTime timestamp)
        {
            if (volume <= 0) return;    // guard: ignore zero/negative fills

            // ------------------------------------------------------------------
            // 1. Determine direction from aggressor flag
            // ------------------------------------------------------------------
            TradeDirection direction = aggressor switch
            {
                AggressorFlag.Buy  => TradeDirection.Long,
                AggressorFlag.Sell => TradeDirection.Short,
                _                  => TradeDirection.Neutral
            };

            // ------------------------------------------------------------------
            // 2. Session & bar delta
            // ------------------------------------------------------------------
            long signedVol = direction == TradeDirection.Long  ?  (long)volume
                           : direction == TradeDirection.Short ? -(long)volume
                           : 0L;

            _sessionDelta += signedVol;
            _barDelta     += signedVol;

            // ------------------------------------------------------------------
            // 3. Micro-delta rolling window
            //    Subtract the value about to be evicted before the ring overwrites it.
            // ------------------------------------------------------------------
            if (_microDeltaBuffer.IsFull)
                _microDelta -= _microDeltaBuffer[0];   // index 0 = oldest element

            _microDeltaBuffer.Add(signedVol);
            _microDelta += signedVol;

            // ------------------------------------------------------------------
            // 4. Footprint: update bid/ask volume at this price level
            // ------------------------------------------------------------------
            if (!_currentBarFootprint.TryGetValue(price, out FootprintCell cell))
                cell = new FootprintCell();

            if (direction == TradeDirection.Long)
                cell.AskVolume += volume;
            else if (direction == TradeDirection.Short)
                cell.BidVolume += volume;

            _currentBarFootprint[price] = cell;

            // ------------------------------------------------------------------
            // 5. Large-lot capture (cap list at RECENT_LARGE_ORDERS_CAPACITY)
            // ------------------------------------------------------------------
            if (volume >= _largeLotThreshold && direction != TradeDirection.Neutral)
            {
                var largePrint = new LargePrint
                {
                    Price     = price,
                    Volume    = volume,
                    Timestamp = timestamp,
                    Direction = direction
                };

                if (_recentLargeOrders.Count >= StrategyParameters.RECENT_LARGE_ORDERS_CAPACITY)
                    _recentLargeOrders.RemoveAt(0);   // evict oldest — O(n) but list is small

                _recentLargeOrders.Add(largePrint);

                // Keep iceberg candidate list in sync
                _iceberg_candidates.Add((price, volume, timestamp));
            }

            // ------------------------------------------------------------------
            // 6. Recent prints buffer (used by burst / aggression analysis)
            // ------------------------------------------------------------------
            _recentPrints.Add((timestamp, direction, volume));
            _printCount++;

            // ------------------------------------------------------------------
            // 7. Derived tape sub-system updates
            // ------------------------------------------------------------------
            UpdateTapeAnalysis(price, volume, aggressor, timestamp);
            UpdatePaceOfTape(timestamp);
        }

        // =====================================================================
        //  PRIVATE: TAPE ANALYSIS
        // =====================================================================

        /// <summary>
        /// Scans the recent large-order list and print buffer to detect:
        /// <list type="bullet">
        ///   <item><description>
        ///     Iceberg orders (>= 4 same-price prints with consistent volume).
        ///   </description></item>
        ///   <item><description>
        ///     Stop runs (large sell sequence below swing low followed by large buys,
        ///     or mirror image for bearish).
        ///   </description></item>
        ///   <item><description>
        ///     Momentum bursts (5+ consecutive same-direction large prints within 10 s).
        ///   </description></item>
        /// </list>
        /// Results are stored in private fields consumed by <see cref="GetTapeSignal"/>.
        /// </summary>
        /// <param name="price">Execution price of the triggering print.</param>
        /// <param name="volume">Volume of the triggering print.</param>
        /// <param name="aggressor">Aggressor side of the triggering print.</param>
        /// <param name="timestamp">UTC timestamp of the triggering print.</param>
        private void UpdateTapeAnalysis(
            double price,
            double volume,
            AggressorFlag aggressor,
            DateTime timestamp)
        {
            // Reset flags to reflect current state, not stale detections
            _icebergDetected  = false;
            _icebergDirection = TradeDirection.Neutral;
            _stopRunDetected  = false;
            _stopRunDirection = TradeDirection.Neutral;
            _burstDetected    = false;
            _burstDirection   = TradeDirection.Neutral;

            // ------------------------------------------------------------------
            // ICEBERG DETECTION
            // Criteria: >= ICEBERG_MIN_REPEAT_PRINTS large prints at the same tick-rounded
            // price with volume within +-ICEBERG_VOLUME_TOLERANCE of the first print.
            // ------------------------------------------------------------------
            if (_recentLargeOrders.Count >= StrategyParameters.ICEBERG_MIN_REPEAT_PRINTS)
            {
                // Group large prints by tick-quantised price
                var priceGroups = new Dictionary<double, List<LargePrint>>();
                foreach (LargePrint lp in _recentLargeOrders)
                {
                    double key = Math.Round(lp.Price / _tickSize) * _tickSize;
                    if (!priceGroups.TryGetValue(key, out List<LargePrint>? group))
                    {
                        group = new List<LargePrint>();
                        priceGroups[key] = group;
                    }
                    group.Add(lp);
                }

                foreach (var kvp in priceGroups)
                {
                    List<LargePrint> group = kvp.Value;
                    if (group.Count < StrategyParameters.ICEBERG_MIN_REPEAT_PRINTS) continue;

                    // Volume consistency check against first print in the group
                    double refVol     = group[0].Volume;
                    double tolerance  = refVol * StrategyParameters.ICEBERG_VOLUME_TOLERANCE;
                    bool   consistent = group.All(p => Math.Abs(p.Volume - refVol) <= tolerance);
                    if (!consistent) continue;

                    // Direction: whichever side has more prints
                    int buyCount  = group.Count(p => p.Direction == TradeDirection.Long);
                    int sellCount = group.Count(p => p.Direction == TradeDirection.Short);

                    _icebergDetected  = true;
                    _icebergDirection = buyCount >= sellCount
                        ? TradeDirection.Long
                        : TradeDirection.Short;

                    _logger.Debug(
                        $"Iceberg detected @ {kvp.Key:F2} | prints={group.Count} " +
                        $"dir={_icebergDirection}");
                    break;  // one iceberg per evaluation is sufficient
                }
            }

            // ------------------------------------------------------------------
            // STOP RUN DETECTION
            // Bullish stop-run: >= 3 large sells at/below swing low price,
            //                  most recent prints are large buys (reversal confirmed).
            // Bearish stop-run: >= 3 large buys at/above swing high,
            //                  most recent prints are large sells.
            // ------------------------------------------------------------------
            int scanDepth = Math.Min(StrategyParameters.STOP_RUN_SCAN_DEPTH, _recentLargeOrders.Count);
            if (scanDepth >= 5)
            {
                var scanWindow = _recentLargeOrders
                    .Skip(_recentLargeOrders.Count - scanDepth)
                    .ToList();

                // Bullish stop-run
                if (_lastSwingLowPrice > 0)
                {
                    int sellsBelowLow = scanWindow.Count(p =>
                        p.Direction == TradeDirection.Short &&
                        p.Price <= _lastSwingLowPrice + _tickSize);

                    if (sellsBelowLow >= 3)
                    {
                        // Confirm reversal: majority of last 3 large prints are buys
                        var tail      = scanWindow.TakeLast(3).ToList();
                        int tailBuys  = tail.Count(p => p.Direction == TradeDirection.Long);
                        if (tailBuys >= 2)
                        {
                            _stopRunDetected  = true;
                            _stopRunDirection = TradeDirection.Long;
                            _logger.Debug(
                                $"Bullish stop-run detected. SellsBelowLow={sellsBelowLow}");
                        }
                    }
                }

                // Bearish stop-run (only checked when bullish not already flagged)
                if (!_stopRunDetected && _lastSwingHighPrice > 0)
                {
                    int buysAboveHigh = scanWindow.Count(p =>
                        p.Direction == TradeDirection.Long &&
                        p.Price >= _lastSwingHighPrice - _tickSize);

                    if (buysAboveHigh >= 3)
                    {
                        var tail       = scanWindow.TakeLast(3).ToList();
                        int tailSells  = tail.Count(p => p.Direction == TradeDirection.Short);
                        if (tailSells >= 2)
                        {
                            _stopRunDetected  = true;
                            _stopRunDirection = TradeDirection.Short;
                            _logger.Debug(
                                $"Bearish stop-run detected. BuysAboveHigh={buysAboveHigh}");
                        }
                    }
                }
            }

            // ------------------------------------------------------------------
            // MOMENTUM BURST DETECTION
            // Walk backwards through _recentLargeOrders from newest print.
            // Count consecutive same-direction prints within BURST_WINDOW_SECONDS.
            // ------------------------------------------------------------------
            if (_recentLargeOrders.Count >= StrategyParameters.BURST_MIN_PRINTS)
            {
                int            burstCount = 1;
                TradeDirection burstDir   = _recentLargeOrders[^1].Direction;
                DateTime       newest     = _recentLargeOrders[^1].Timestamp;

                for (int i = _recentLargeOrders.Count - 2; i >= 0; i--)
                {
                    LargePrint lp = _recentLargeOrders[i];

                    // Outside time window — stop scanning
                    if ((newest - lp.Timestamp).TotalSeconds > StrategyParameters.BURST_WINDOW_SECONDS)
                        break;

                    // Direction break — stop scanning
                    if (lp.Direction != burstDir) break;

                    burstCount++;
                }

                if (burstCount >= StrategyParameters.BURST_MIN_PRINTS &&
                    burstDir != TradeDirection.Neutral)
                {
                    _burstDetected  = true;
                    _burstDirection = burstDir;
                    _logger.Debug($"Momentum burst | count={burstCount} dir={burstDir}");
                }
            }
        }

        // =====================================================================
        //  PRIVATE: PACE OF TAPE
        // =====================================================================

        /// <summary>
        /// Maintains a rolling <see cref="StrategyParameters.PACE_WINDOW_SECONDS"/>-second
        /// prints-per-second counter.  When the instantaneous rate exceeds
        /// <c>_avgPrintsPerSecond * PACE_SPIKE_MULTIPLIER</c> a pace spike is recorded
        /// and the tape inhibit window is activated.  The EMA of prints-per-second is
        /// updated each window roll.
        /// </summary>
        /// <param name="timestamp">UTC timestamp of the triggering print.</param>
        private void UpdatePaceOfTape(DateTime timestamp)
        {
            double elapsedSeconds = (timestamp - _paceWindowStart).TotalSeconds;

            // Only evaluate when the window has elapsed
            if (elapsedSeconds < StrategyParameters.PACE_WINDOW_SECONDS) return;

            double instantaneousRate = _printCount / Math.Max(elapsedSeconds, 0.001);

            // Spike detection: only meaningful once we have an established baseline
            if (_avgPrintsPerSecond > 0 &&
                instantaneousRate > _avgPrintsPerSecond * StrategyParameters.PACE_SPIKE_MULTIPLIER)
            {
                _lastPaceSpike = timestamp;
                _logger.Debug(
                    $"Pace spike: {instantaneousRate:F1} p/s vs EMA {_avgPrintsPerSecond:F1} p/s");
            }

            // EMA update
            if (_avgPrintsPerSecond <= 0)
                _avgPrintsPerSecond = instantaneousRate;
            else
                _avgPrintsPerSecond =
                    StrategyParameters.PACE_EMA_ALPHA * instantaneousRate +
                    (1.0 - StrategyParameters.PACE_EMA_ALPHA) * _avgPrintsPerSecond;

            // Reset window
            _printCount      = 0;
            _paceWindowStart = timestamp;
        }

        // =====================================================================
        //  PUBLIC: BAR CLOSED
        // =====================================================================

        /// <summary>
        /// Called by the strategy when a bar closes.
        /// Analyses the completed footprint for structural patterns, archives the
        /// footprint to history, and resets per-bar accumulators.
        /// </summary>
        /// <param name="barHigh">High price of the completed bar.</param>
        /// <param name="barLow">Low price of the completed bar.</param>
        /// <param name="barClose">Close price of the completed bar.</param>
        /// <param name="barOpen">Open price of the completed bar.</param>
        public void OnBarClosed(
            double barHigh,
            double barLow,
            double barClose,
            double barOpen)
        {
            double barRange = barHigh - barLow;

            // ------------------------------------------------------------------
            // 1. Archive current bar delta then preserve for next-bar divergence
            // ------------------------------------------------------------------
            _lastBarDeltas.Add(_barDelta);

            // ------------------------------------------------------------------
            // 2. Update swing levels from this bar's extremes
            // ------------------------------------------------------------------
            if (_lastSwingHighPrice <= 0 || barHigh > _lastSwingHighPrice)
            {
                _lastSwingHighPrice = barHigh;
                _swingHighDelta     = _barDelta;
            }

            if (_lastSwingLowPrice <= 0 || barLow < _lastSwingLowPrice)
            {
                _lastSwingLowPrice = barLow;
                _swingLowDelta     = _barDelta;
            }

            // ------------------------------------------------------------------
            // 3. Footprint pattern detection on the completing bar
            // ------------------------------------------------------------------
            _lastFootprintSignal = AnalyseFootprint(
                _currentBarFootprint, barHigh, barLow, barOpen, barClose, barRange);

            // ------------------------------------------------------------------
            // 4. Archive footprint & reset per-bar state
            //    Save _barDelta BEFORE reset for use in GetDeltaSignal divergence.
            // ------------------------------------------------------------------
            _previousBarDeltaForDivergence = _barDelta;

            _footprintHistory.Add(_currentBarFootprint);
            _currentBarFootprint = new Dictionary<double, FootprintCell>();
            _barDelta = 0;

            // Iceberg candidate list is bar-scoped; clear at close
            _iceberg_candidates.Clear();

            _logger.Debug(
                $"Bar closed | range={barRange:F2} delta={_previousBarDeltaForDivergence} " +
                $"patterns={_lastFootprintSignal.Patterns}");
        }

        // =====================================================================
        //  PRIVATE: FOOTPRINT ANALYSIS
        // =====================================================================

        /// <summary>
        /// Analyses a completed footprint dictionary for the five structural patterns.
        /// </summary>
        /// <param name="footprint">Dictionary of price level to cell data.</param>
        /// <param name="barHigh">Bar high price.</param>
        /// <param name="barLow">Bar low price.</param>
        /// <param name="barOpen">Bar open price.</param>
        /// <param name="barClose">Bar close price.</param>
        /// <param name="barRange">Absolute range (high - low).</param>
        /// <returns>Fully populated <see cref="FootprintSignal"/>.</returns>
        private FootprintSignal AnalyseFootprint(
            Dictionary<double, FootprintCell> footprint,
            double barHigh,
            double barLow,
            double barOpen,
            double barClose,
            double barRange)
        {
            var result = new FootprintSignal();

            if (footprint.Count == 0)
                return result;

            // Price levels sorted ascending
            double[] levels = footprint.Keys.OrderBy(k => k).ToArray();

            // ------------------------------------------------------------------
            // STACKED IMBALANCE
            // Scan consecutive levels for ask/bid >= IMBALANCE_RATIO (bullish)
            // or bid/ask >= IMBALANCE_RATIO (bearish).
            // ------------------------------------------------------------------
            int bullStack = 0, bearStack = 0;
            int maxBullStack = 0, maxBearStack = 0;

            foreach (double level in levels)
            {
                FootprintCell cell   = footprint[level];
                double        bidVol = cell.BidVolume;
                double        askVol = cell.AskVolume;

                if (bidVol > 0 &&
                    askVol / bidVol >= StrategyParameters.STACKED_IMBALANCE_RATIO)
                {
                    bullStack++;
                    bearStack = 0;
                }
                else if (askVol > 0 &&
                         bidVol / askVol >= StrategyParameters.STACKED_IMBALANCE_RATIO)
                {
                    bearStack++;
                    bullStack = 0;
                }
                else
                {
                    bullStack = 0;
                    bearStack = 0;
                }

                maxBullStack = Math.Max(maxBullStack, bullStack);
                maxBearStack = Math.Max(maxBearStack, bearStack);
            }

            bool stackedBull = maxBullStack >= StrategyParameters.MIN_STACKED_LEVELS;
            bool stackedBear = maxBearStack >= StrategyParameters.MIN_STACKED_LEVELS;

            if (stackedBull || stackedBear)
            {
                result.Patterns              |= FootprintPattern.StackedImbalance;
                result.StackedImbalanceBull   = stackedBull;
                result.StackedImbalanceBear   = stackedBear;
                result.StackedImbalanceLevels = Math.Max(maxBullStack, maxBearStack);
            }

            // ------------------------------------------------------------------
            // ABSORPTION
            // Top-3 highest-volume levels near the bar's extreme (within one tick)
            // with a delta opposing the direction of the extreme (buyers absorbing
            // at low, sellers absorbing at high).
            // ------------------------------------------------------------------
            {
                var topLevels = footprint
                    .Select(kvp => (price: kvp.Key, cell: kvp.Value))
                    .OrderByDescending(x => x.cell.TotalVolume)
                    .Take(3)
                    .ToList();

                bool nearHigh = topLevels.Any(x => Math.Abs(x.price - barHigh) <= _tickSize);
                bool nearLow  = topLevels.Any(x => Math.Abs(x.price - barLow)  <= _tickSize);

                if (nearLow)
                {
                    var lowCandidate = topLevels
                        .FirstOrDefault(x => Math.Abs(x.price - barLow) <= _tickSize);
                    if (lowCandidate.cell.Delta > 0)    // buyers winning at the low
                        result.Patterns |= FootprintPattern.Absorption;
                }

                if (nearHigh && !result.Patterns.HasFlag(FootprintPattern.Absorption))
                {
                    var highCandidate = topLevels
                        .FirstOrDefault(x => Math.Abs(x.price - barHigh) <= _tickSize);
                    if (highCandidate.cell.Delta < 0)   // sellers winning at the high
                        result.Patterns |= FootprintPattern.Absorption;
                }
            }

            // ------------------------------------------------------------------
            // EXHAUSTION PRINT
            // Total bar volume is large but range is < EXHAUSTION_RANGE_FRACTION
            // of the historical average range — climactic volume, no follow-through.
            // ------------------------------------------------------------------
            {
                double totalBarVolume = footprint.Values.Sum(c => c.TotalVolume);
                double avgRange       = ComputeAverageRange();

                if (avgRange > 0 &&
                    totalBarVolume > 0 &&
                    barRange < avgRange * StrategyParameters.EXHAUSTION_RANGE_FRACTION)
                {
                    result.Patterns |= FootprintPattern.ExhaustionPrint;
                }
            }

            // ------------------------------------------------------------------
            // UNFINISHED AUCTION
            // A level where only one side traded (bid or ask = 0) AND the
            // level's absolute delta exceeds the EXHAUSTION_DELTA_THRESHOLD.
            // ------------------------------------------------------------------
            foreach (FootprintCell cell in footprint.Values)
            {
                bool singleSidedLevel = cell.BidVolume <= 0 || cell.AskVolume <= 0;
                bool extremeDelta     = Math.Abs(cell.Delta) >= StrategyParameters.EXHAUSTION_DELTA_THRESHOLD;

                if (singleSidedLevel && extremeDelta)
                {
                    result.Patterns |= FootprintPattern.UnfinishedAuction;
                    break;
                }
            }

            // ------------------------------------------------------------------
            // HIGH DELTA BAR
            // |barDelta| > DELTA_STDDEV_MULTIPLIER * stddev of last N bar deltas.
            // ------------------------------------------------------------------
            {
                long   absBarDelta = Math.Abs(_barDelta);
                double stddev      = ComputeBarDeltaStddev();

                if (stddev > 0 &&
                    absBarDelta > StrategyParameters.DELTA_STDDEV_MULTIPLIER * stddev)
                {
                    result.Patterns |= FootprintPattern.HighDeltaBar;
                }
            }

            // ------------------------------------------------------------------
            // Aggregate direction and confidence
            // ------------------------------------------------------------------
            result.Direction      = ResolveFootprintDirection(result, barClose, barOpen);
            result.Confidence     = ComputeFootprintConfidence(result);
            // Score is the spec-capped contribution to the composite signal (max 25).
            result.Score          = Math.Min(25, result.Confidence / 4);
            result.IsLongAligned  = result.Direction == TradeDirection.Long;
            result.IsShortAligned = result.Direction == TradeDirection.Short;
            result.SetupDirection = result.Direction;

            return result;
        }

        /// <summary>
        /// Resolves the net directional bias implied by the detected footprint patterns,
        /// using bar close vs. open as a tiebreaker for ambiguous patterns.
        /// </summary>
        private static TradeDirection ResolveFootprintDirection(
            FootprintSignal sig,
            double barClose,
            double barOpen)
        {
            int bullScore = 0, bearScore = 0;

            if (sig.StackedImbalanceBull) bullScore += 3;
            if (sig.StackedImbalanceBear) bearScore += 3;

            if (sig.Patterns.HasFlag(FootprintPattern.Absorption))
            {
                // Absorption at low => bullish; at high => bearish
                // Proxy via bar direction (close vs. open)
                if (barClose > barOpen) bullScore += 2;
                else                   bearScore += 2;
            }

            if (sig.Patterns.HasFlag(FootprintPattern.ExhaustionPrint))
            {
                // Exhaustion is counter-trend by nature
                if (barClose > barOpen) bearScore += 1;
                else                   bullScore += 1;
            }

            if (sig.Patterns.HasFlag(FootprintPattern.UnfinishedAuction))
            {
                if (barClose > barOpen) bullScore += 1;
                else                   bearScore += 1;
            }

            if (bullScore > bearScore) return TradeDirection.Long;
            if (bearScore > bullScore) return TradeDirection.Short;
            return TradeDirection.Neutral;
        }

        /// <summary>
        /// Computes a 0–100 footprint confidence score based on pattern count
        /// and stacking depth.
        /// </summary>
        private static int ComputeFootprintConfidence(FootprintSignal sig)
        {
            int score = 0;

            if (sig.Patterns.HasFlag(FootprintPattern.StackedImbalance))
                score += Math.Min(40, sig.StackedImbalanceLevels * 10);

            if (sig.Patterns.HasFlag(FootprintPattern.Absorption))       score += 20;
            if (sig.Patterns.HasFlag(FootprintPattern.HighDeltaBar))     score += 20;
            if (sig.Patterns.HasFlag(FootprintPattern.ExhaustionPrint))  score += 10;
            if (sig.Patterns.HasFlag(FootprintPattern.UnfinishedAuction)) score += 10;

            return Math.Min(100, score);
        }

        // =====================================================================
        //  PRIVATE: STATISTICAL HELPERS
        // =====================================================================

        /// <summary>
        /// Computes the sample standard deviation of all stored bar deltas.
        /// Returns 0 when fewer than 2 samples are available.
        /// </summary>
        private double ComputeBarDeltaStddev()
        {
            int n = _lastBarDeltas.Count;
            if (n < 2) return 0;

            double mean = 0;
            for (int i = 0; i < n; i++)
                mean += _lastBarDeltas[i];
            mean /= n;

            double variance = 0;
            for (int i = 0; i < n; i++)
            {
                double diff = _lastBarDeltas[i] - mean;
                variance += diff * diff;
            }
            variance /= (n - 1);   // Bessel's correction — sample variance
            return Math.Sqrt(variance);
        }

        /// <summary>
        /// Estimates the average bar range from footprint history by using each
        /// archived footprint's price-level spread as a range proxy.
        /// Returns 0 when no history is available.
        /// </summary>
        private double ComputeAverageRange()
        {
            int count = _footprintHistory.Count;
            if (count == 0) return 0;

            double totalRange = 0;
            for (int i = 0; i < count; i++)
            {
                Dictionary<double, FootprintCell> fp = _footprintHistory[i];
                if (fp.Count == 0) continue;
                double high = fp.Keys.Max();
                double low  = fp.Keys.Min();
                totalRange += high - low;
            }
            return totalRange / count;
        }

        // =====================================================================
        //  PUBLIC: SESSION RESET
        // =====================================================================

        /// <summary>
        /// Resets all session-scoped accumulators.
        /// Call this at the start of each new trading session or on instrument
        /// re-subscription.
        /// </summary>
        public void OnSessionReset()
        {
            _sessionDelta = 0;
            _microDeltaBuffer.Clear();
            _microDelta   = 0;
            _recentLargeOrders.Clear();
            _iceberg_candidates.Clear();

            _icebergDetected  = false;
            _icebergDirection = TradeDirection.Neutral;
            _stopRunDetected  = false;
            _stopRunDirection = TradeDirection.Neutral;
            _burstDetected    = false;
            _burstDirection   = TradeDirection.Neutral;

            _lastPaceSpike   = DateTime.MinValue;
            _printCount      = 0;
            _paceWindowStart = DateTime.UtcNow;

            _logger.Info("OrderFlowEngine: session reset");
        }

        // =====================================================================
        //  PUBLIC: SIGNAL GETTERS
        // =====================================================================

        /// <summary>
        /// Computes and returns the current delta signal by evaluating micro-delta,
        /// bar delta, and session delta against historical reference points.
        /// </summary>
        /// <param name="currentPrice">Latest traded price.</param>
        /// <param name="prevHigh">Previous bar's high price (for divergence check).</param>
        /// <param name="prevLow">Previous bar's low price (for divergence check).</param>
        /// <returns>A populated <see cref="DeltaSignal"/> struct.</returns>
        public DeltaSignal GetDeltaSignal(
            double currentPrice,
            double prevHigh,
            double prevLow)
        {
            var sig = new DeltaSignal
            {
                SessionDelta = _sessionDelta,
                MicroDelta   = _microDelta,
                BarDelta     = _barDelta,
                Direction    = _microDelta > 0 ? TradeDirection.Long
                             : _microDelta < 0 ? TradeDirection.Short
                             : TradeDirection.Neutral,
                IsLongAligned  = _microDelta > 0 && _sessionDelta > 0,
                IsShortAligned = _microDelta < 0 && _sessionDelta < 0
            };

            // Delta threshold: require minimum micro-delta magnitude to be meaningful.
            if (Math.Abs(_microDelta) < StrategyParameters.EXHAUSTION_DELTA_THRESHOLD / 2)
            {
                sig.IsLongAligned  = false;
                sig.IsShortAligned = false;
            }

            // ------------------------------------------------------------------
            // DELTA DIVERGENCE
            // Bearish: price breaks above prev high but current barDelta <
            //          previousBarDelta — rising price with diminishing buying.
            // Bullish: price breaks below prev low but current barDelta >
            //          previousBarDelta — falling price with diminishing selling.
            // ------------------------------------------------------------------
            if (prevHigh > 0 && currentPrice > prevHigh &&
                _barDelta < _previousBarDeltaForDivergence)
            {
                sig.DivergenceDetected  = true;
                sig.DivergenceDirection = TradeDirection.Short;  // bearish divergence
            }
            else if (prevLow > 0 && currentPrice < prevLow &&
                     _barDelta > _previousBarDeltaForDivergence)
            {
                sig.DivergenceDetected  = true;
                sig.DivergenceDirection = TradeDirection.Long;   // bullish divergence
            }

            // ------------------------------------------------------------------
            // DELTA EXHAUSTION
            // Micro-delta was large in one direction, now flipped sign with
            // magnitude above the exhaustion threshold.
            // ------------------------------------------------------------------
            bool microFlipped = (_previousBarDeltaForDivergence > 0 && _microDelta < 0) ||
                                (_previousBarDeltaForDivergence < 0 && _microDelta > 0);

            bool magnitudeSignificant =
                Math.Abs(_microDelta) >= StrategyParameters.EXHAUSTION_DELTA_THRESHOLD;

            sig.ExhaustionDetected = microFlipped && magnitudeSignificant;

            // ------------------------------------------------------------------
            // DELTA ABSORPTION
            // Large bar delta (significant one-sided pressure) but price barely
            // moved (< ABSORPTION_TICKS_THRESHOLD ticks from prevHigh/prevLow).
            // ------------------------------------------------------------------
            double referencePrice  = _barDelta >= 0 ? prevHigh : prevLow;
            double priceMove       = referencePrice > 0
                ? Math.Abs(currentPrice - referencePrice)
                : 0;
            double movementTicks   = _tickSize > 0 ? priceMove / _tickSize : 0;
            bool   largeDeltaMag   = Math.Abs(_barDelta) > StrategyParameters.EXHAUSTION_DELTA_THRESHOLD;

            sig.AbsorptionDetected = largeDeltaMag &&
                movementTicks < StrategyParameters.ABSORPTION_TICKS_THRESHOLD;

            // ------------------------------------------------------------------
            // CONFIDENCE
            // Scale absolute micro-delta against DELTA_ALIGNMENT_DIVISOR.
            // Adjustment factor: 1.0 for GC (larger notional); 0.5 for MGC.
            // ------------------------------------------------------------------
            double adjustmentFactor = _isMGC ? 0.5 : 1.0;
            sig.Confidence = Math.Min(100,
                (int)(Math.Abs(_microDelta) /
                      StrategyParameters.DELTA_ALIGNMENT_DIVISOR *
                      adjustmentFactor * 10.0));

            return sig;
        }

        /// <summary>
        /// Returns the footprint signal computed during the most recent
        /// <see cref="OnBarClosed"/> call.
        /// <para>
        /// Note: the signal is stale until the next bar closes. Check against bar
        /// timestamps in the calling strategy to avoid re-using old data.
        /// </para>
        /// </summary>
        /// <returns>The last computed <see cref="FootprintSignal"/>.</returns>
        public FootprintSignal GetFootprintSignal() => _lastFootprintSignal;

        /// <summary>
        /// Assembles and returns the current tape signal, applying pace-of-tape
        /// inhibit logic and computing a composite directional score.
        /// <para>
        /// Score semantics: 0 = tape is inhibited or no pattern; > 0 = directional
        /// pattern detected. Cap of 80 is deliberately left for the upstream aggregator
        /// to apply its own ceiling.
        /// </para>
        /// </summary>
        /// <returns>A populated <see cref="TapeSignal"/> struct.</returns>
        public TapeSignal GetTapeSignal()
        {
            bool paceInhibit = DateTime.UtcNow - _lastPaceSpike <
                               TimeSpan.FromSeconds(StrategyParameters.PACE_INHIBIT_SECONDS);

            var sig = new TapeSignal
            {
                PaceSpikeActive    = paceInhibit,
                IcebergDetected    = _icebergDetected,
                IcebergDirection   = _icebergDirection,
                StopRunDetected    = _stopRunDetected,
                StopRunDirection   = _stopRunDirection,
                BurstDetected      = _burstDetected,
                BurstDirection     = _burstDirection,
                PrintsPerSecondEma = _avgPrintsPerSecond
            };

            // Pace spike inhibit — signal score = 0 blocks upstream from acting
            if (paceInhibit)
            {
                sig.Score = 0;
                return sig;
            }

            // Composite score
            int score = 0;
            if (_icebergDetected) score += 20;
            if (_stopRunDetected) score += 35;
            if (_burstDetected)   score += 25;

            sig.Score = Math.Min(80, score);
            return sig;
        }

        /// <summary>
        /// Returns a 0–<see cref="StrategyParameters.DELTA_ALIGNMENT_MAX_SCORE"/> alignment
        /// score representing how well the current micro-delta agrees with the proposed
        /// trade direction.
        /// </summary>
        /// <param name="signalDirection">
        /// The direction the strategy is evaluating (Long or Short).
        /// </param>
        /// <returns>
        /// Integer score in
        /// [0, <see cref="StrategyParameters.DELTA_ALIGNMENT_MAX_SCORE"/>].
        /// </returns>
        public int GetDeltaAlignmentScore(TradeDirection signalDirection)
        {
            if (signalDirection == TradeDirection.Neutral) return 0;

            bool aligned =
                (signalDirection == TradeDirection.Long  && _microDelta > 0) ||
                (signalDirection == TradeDirection.Short && _microDelta < 0);

            if (!aligned) return 0;

            double raw = Math.Abs(_microDelta) / StrategyParameters.DELTA_ALIGNMENT_DIVISOR;
            return Math.Min(StrategyParameters.DELTA_ALIGNMENT_MAX_SCORE, (int)raw);
        }

        // =====================================================================
        //  PUBLIC: SWING LEVEL SETTERS
        //  Allows the MarketStructureEngine to push confirmed swing levels into
        //  the OrderFlowEngine for stop-run detection accuracy.
        // =====================================================================

        /// <summary>
        /// Updates the reference swing high used in stop-run detection.
        /// Call this from the MarketStructureEngine when a new confirmed swing
        /// high is identified.
        /// </summary>
        /// <param name="price">Confirmed swing high price. Must be positive.</param>
        public void SetSwingHigh(double price)
        {
            if (price > 0)
            {
                _lastSwingHighPrice = price;
                _swingHighDelta     = _sessionDelta;
            }
        }

        /// <summary>
        /// Updates the reference swing low used in stop-run detection.
        /// Call this from the MarketStructureEngine when a new confirmed swing
        /// low is identified.
        /// </summary>
        /// <param name="price">Confirmed swing low price. Must be positive.</param>
        public void SetSwingLow(double price)
        {
            if (price > 0)
            {
                _lastSwingLowPrice = price;
                _swingLowDelta     = _sessionDelta;
            }
        }
    }
}
