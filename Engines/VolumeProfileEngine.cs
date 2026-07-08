#nullable enable
// ─────────────────────────────────────────────────────────────────────────────
//  LucidGoldFlowScalper — VolumeProfileEngine
//  File   : Engines/VolumeProfileEngine.cs
//  Target : .NET 8
//  Author : LucidGoldFlowScalper Project
// ─────────────────────────────────────────────────────────────────────────────
//  Builds session and composite volume profiles from raw trade prints.
//  Tracks POC, VAH, VAL, and previous-session levels.
//  All calculation is from tick data — no OHLCV approximation.
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;
using System.Linq;

namespace LucidGoldFlowScalper
{
    // =========================================================================
    //  Supporting types (companion to this file)
    // =========================================================================

    /// <summary>
    /// Lightweight structured logger for strategy engines.
    /// Wraps <see cref="Action{String}"/> delegates so the main strategy can
    /// forward messages to whatever sink it uses (Quantower log, file, etc.).
    /// </summary>


    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Snapshot of the current volume-profile context relative to <c>currentPrice</c>.
    /// Returned by <see cref="VolumeProfileEngine.GetVolumeProfileSignal"/>.
    /// </summary>


    // =========================================================================
    //  VolumeProfileEngine
    // =========================================================================

    /// <summary>
    /// Builds session and composite volume profiles from raw trade prints.
    /// Tracks POC, VAH, VAL, and previous session levels.
    /// All calculation is from tick data — no OHLCV approximation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Threading:</b> This class is NOT thread-safe. All calls must be
    /// marshalled to the same thread (the strategy's data thread in Quantower).
    /// </para>
    /// <para>
    /// <b>Session lifecycle:</b>
    /// <list type="number">
    ///   <item>Call <see cref="OnNewTrade"/> for every tape print.</item>
    ///   <item>Call <see cref="RecalculateValueArea"/> on each bar close.</item>
    ///   <item>Call <see cref="OnNewSession"/> at each session boundary.</item>
    /// </list>
    /// </para>
    /// </remarks>
    public sealed class VolumeProfileEngine
    {
        // ── Constants ─────────────────────────────────────────────────────────

        /// <summary>
        /// Maximum number of daily profiles kept in the rolling composite window.
        /// Older profiles are evicted (FIFO) when this limit is exceeded.
        /// </summary>
        private const int PROFILE_MAX_DAYS = 3;

        /// <summary>
        /// Value Area percentage — fraction of total session volume that must
        /// fall inside the VAL-VAH band. Standard market-profile convention is
        /// 70% (0.70).
        /// </summary>
        private const double VALUE_AREA_PERCENT = 0.70;

        /// <summary>
        /// Proximity threshold (in ticks) used for all "Near*" flag checks.
        /// </summary>
        private const int PROXIMITY_TICKS = 5;

        /// <summary>
        /// Minimum number of new trade prints before a full POC recalculation
        /// is triggered. Recalculating on every tick would be O(N log N) per
        /// print; batching to every 100 prints keeps the hot path O(1).
        /// </summary>
        private const long POC_RECALC_INTERVAL = 100;

        /// <summary>
        /// Top percentile threshold for HVN classification (top 20%).
        /// </summary>
        private const double HVN_PERCENTILE = 0.80;

        /// <summary>
        /// Bottom percentile threshold for LVN classification (bottom 20%).
        /// </summary>
        private const double LVN_PERCENTILE = 0.20;

        // ── Dependencies ──────────────────────────────────────────────────────

        /// <summary>Structured logger forwarded from the main strategy.</summary>
        private readonly StrategyLogger _logger;

        /// <summary>
        /// Minimum price increment (tick size) for the instrument being tracked.
        /// Trade prices are rounded to the nearest multiple of this value before
        /// being bucketed into the profile dictionaries.
        /// </summary>
        private readonly double _tickSize;

        // ── Session profile state ─────────────────────────────────────────────

        /// <summary>
        /// Maps rounded price levels to cumulative volume traded at that level
        /// for the current session.
        /// </summary>
        private readonly Dictionary<double, long> _sessionProfile = new();

        /// <summary>
        /// Rolling composite profile built from the last <see cref="PROFILE_MAX_DAYS"/>
        /// daily snapshots plus (optionally) the current session.
        /// </summary>
        private readonly Dictionary<double, long> _compositeProfile = new();

        /// <summary>Price of the Point of Control for the current session.</summary>
        private double _sessionPOC;

        /// <summary>Value Area High for the current session.</summary>
        private double _sessionVAH;

        /// <summary>Value Area Low for the current session.</summary>
        private double _sessionVAL;

        // ── Previous session reference levels ─────────────────────────────────

        /// <summary>POC of the most recently completed session.</summary>
        private double _prevSessionPOC;

        /// <summary>VAH of the most recently completed session.</summary>
        private double _prevSessionVAH;

        /// <summary>VAL of the most recently completed session.</summary>
        private double _prevSessionVAL;

        // ── Aggregated counters ───────────────────────────────────────────────

        /// <summary>Total volume traded in the current session.</summary>
        private long _sessionTotalVolume;

        /// <summary>
        /// Number of completed sessions since the engine was initialised.
        /// Incremented on each <see cref="OnNewSession"/> call.
        /// </summary>
        private int _sessionDayCount;

        /// <summary>UTC timestamp when the current session was started.</summary>
        private DateTime _sessionStartTime = DateTime.UtcNow;

        // ── Daily profile archive ─────────────────────────────────────────────

        /// <summary>
        /// FIFO queue of archived daily profile snapshots (price to volume maps).
        /// Holds up to <see cref="PROFILE_MAX_DAYS"/> entries.
        /// Oldest entry is dequeued when the limit is exceeded.
        /// </summary>
        private readonly Queue<Dictionary<double, long>> _dailyProfiles = new();

        // ── POC recalculation optimisation ────────────────────────────────────

        /// <summary>
        /// Dirty flag set to <c>true</c> whenever a new trade print changes
        /// the session profile. POC is re-derived from scratch only when this
        /// flag is <c>true</c> AND the recalculation interval has elapsed.
        /// </summary>
        private bool _pocDirty = true;

        /// <summary>
        /// Number of trade prints received since the last POC recalculation.
        /// Reset to 0 after each recalculation.
        /// </summary>
        private long _printsSincePOCCalc;

        // ─────────────────────────────────────────────────────────────────────
        //  Constructor
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Initialises a new <see cref="VolumeProfileEngine"/>.
        /// </summary>
        /// <param name="logger">
        /// Structured logger instance shared with other engines in the strategy.
        /// Must not be <c>null</c>.
        /// </param>
        /// <param name="tickSize">
        /// The instrument's minimum price increment (e.g. 0.25 for Gold futures).
        /// Must be strictly positive.
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="logger"/> is <c>null</c>.
        /// </exception>
        /// <exception cref="ArgumentOutOfRangeException">
        /// Thrown when <paramref name="tickSize"/> is less than or equal to 0.
        /// </exception>
        public VolumeProfileEngine(StrategyLogger logger, double tickSize)
        {
            _logger   = logger   ?? throw new ArgumentNullException(nameof(logger));
            _tickSize = tickSize  > 0
                ? tickSize
                : throw new ArgumentOutOfRangeException(nameof(tickSize), "Tick size must be strictly positive.");
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Public read-only properties
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Gets the current session's Point of Control price.
        /// Returns 0 when no data has been processed yet.
        /// </summary>
        public double SessionPOC => _sessionPOC;

        /// <summary>
        /// Gets the current session's Value Area High price.
        /// Valid only after at least one call to <see cref="RecalculateValueArea"/>.
        /// </summary>
        public double SessionVAH => _sessionVAH;

        /// <summary>
        /// Gets the current session's Value Area Low price.
        /// Valid only after at least one call to <see cref="RecalculateValueArea"/>.
        /// </summary>
        public double SessionVAL => _sessionVAL;

        /// <summary>
        /// Gets the previous session's Point of Control price.
        /// Returns 0 before the first <see cref="OnNewSession"/> call.
        /// </summary>
        public double PrevSessionPOC => _prevSessionPOC;

        /// <summary>
        /// Gets the previous session's Value Area High price.
        /// Returns 0 before the first <see cref="OnNewSession"/> call.
        /// </summary>
        public double PrevSessionVAH => _prevSessionVAH;

        /// <summary>
        /// Gets the previous session's Value Area Low price.
        /// Returns 0 before the first <see cref="OnNewSession"/> call.
        /// </summary>
        public double PrevSessionVAL => _prevSessionVAL;

        /// <summary>
        /// Gets <c>true</c> when the current session profile contains at least
        /// one price level — i.e. <see cref="OnNewTrade"/> has been called at
        /// least once since the last session reset.
        /// </summary>
        public bool HasData => _sessionProfile.Count > 0;

        /// <summary>
        /// Gets the total number of completed sessions since engine start.
        /// </summary>
        public int SessionDayCount => _sessionDayCount;

        /// <summary>
        /// Gets the UTC timestamp at which the current session began.
        /// </summary>
        public DateTime SessionStartTime => _sessionStartTime;

        /// <summary>
        /// Gets the total volume accumulated in the current session.
        /// </summary>
        public long SessionTotalVolume => _sessionTotalVolume;

        // ─────────────────────────────────────────────────────────────────────
        //  Core hot-path: trade ingestion
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Processes a single trade print and updates both the session profile
        /// and the composite rolling profile.
        /// </summary>
        /// <remarks>
        /// <b>Performance note:</b> This method is on the critical (hot) path
        /// and is O(1) per call. The expensive O(N log N) POC recalculation is
        /// deferred until at least <see cref="POC_RECALC_INTERVAL"/> prints have
        /// accumulated since the last calculation.
        /// </remarks>
        /// <param name="price">
        /// Raw trade price as reported by the exchange feed.
        /// Will be rounded to the nearest tick before bucketing.
        /// </param>
        /// <param name="volume">
        /// Volume (contracts / lots) of the print. Must be greater than or equal to 0.
        /// Fractional volumes (e.g. from FX) are cast to <see cref="long"/>
        /// by truncation — use a volume multiplier in the caller if sub-unit
        /// precision matters.
        /// </param>
        public void OnNewTrade(double price, double volume)
        {
            if (volume < 0)
                return; // Defensive: ignore malformed prints.

            // Bucket the price into the nearest tick-aligned level.
            double roundedPrice = Math.Round(price / _tickSize) * _tickSize;
            long   vol          = (long)volume;

            // ── Update session profile ────────────────────────────────────────
            if (_sessionProfile.TryGetValue(roundedPrice, out long existing))
                _sessionProfile[roundedPrice] = existing + vol;
            else
                _sessionProfile[roundedPrice] = vol;

            // ── Update composite profile ──────────────────────────────────────
            if (_compositeProfile.TryGetValue(roundedPrice, out long compExisting))
                _compositeProfile[roundedPrice] = compExisting + vol;
            else
                _compositeProfile[roundedPrice] = vol;

            _sessionTotalVolume   += vol;
            _printsSincePOCCalc++;
            _pocDirty              = true;

            // Defer POC recalculation to a batch boundary.
            if (_printsSincePOCCalc >= POC_RECALC_INTERVAL)
                RecalculatePOC();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  POC recalculation (batched, not per-tick)
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Recalculates the session Point of Control from the current profile.
        /// </summary>
        /// <remarks>
        /// O(N) where N is the number of distinct price levels.
        /// Uses a linear scan rather than LINQ OrderByDescending to avoid
        /// O(N log N) overhead on the hot path.
        /// Called internally by <see cref="OnNewTrade"/> every
        /// <see cref="POC_RECALC_INTERVAL"/> prints; also safe to call directly.
        /// </remarks>
        private void RecalculatePOC()
        {
            if (_sessionProfile.Count == 0)
                return;

            // Linear scan: find the key with the maximum value.
            double bestPrice  = 0;
            long   bestVolume = long.MinValue;

            foreach (KeyValuePair<double, long> kv in _sessionProfile)
            {
                if (kv.Value > bestVolume)
                {
                    bestVolume = kv.Value;
                    bestPrice  = kv.Key;
                }
            }

            _sessionPOC         = bestPrice;
            _pocDirty           = false;
            _printsSincePOCCalc = 0;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Value Area calculation — called on each bar close
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Recalculates the session Value Area High and Value Area Low using the
        /// standard TPO / market-profile outward-expansion algorithm.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Algorithm summary:
        /// <list type="number">
        ///   <item>Ensure POC is up-to-date (calls <see cref="RecalculatePOC"/>
        ///   when dirty).</item>
        ///   <item>Sort profile levels by price ascending.</item>
        ///   <item>Seed the Value Area volume with the POC level's volume.</item>
        ///   <item>Expand upward and downward one level at a time — always taking
        ///   whichever side adds more volume — until the cumulative volume
        ///   reaches at least 70% of total session volume.</item>
        ///   <item>Record the outer bounds as VAH and VAL.</item>
        /// </list>
        /// </para>
        /// <para>
        /// Call this method on every bar-close event from the main strategy.
        /// It is O(N log N) due to the sort step; N is the number of distinct
        /// price levels in the session profile.
        /// </para>
        /// </remarks>
        public void RecalculateValueArea()
        {
            if (_sessionProfile.Count == 0 || _sessionTotalVolume == 0)
                return;

            // Make sure POC is current before we anchor the value area.
            if (_pocDirty || _printsSincePOCCalc > 0)
                RecalculatePOC();

            // ── Build sorted price/volume list ────────────────────────────────
            List<(double Price, long Volume)> levels =
                _sessionProfile
                    .Select(kv => (kv.Key, kv.Value))
                    .OrderBy(x => x.Key)
                    .ToList();

            if (levels.Count == 0)
                return;

            // ── Locate POC index in the sorted list ───────────────────────────
            int pocIndex = 0;
            for (int i = 0; i < levels.Count; i++)
            {
                if (levels[i].Price == _sessionPOC)
                {
                    pocIndex = i;
                    break;
                }
            }

            // ── Outward expansion ─────────────────────────────────────────────
            double targetVolume = _sessionTotalVolume * VALUE_AREA_PERCENT;
            long   vaVolume     = levels[pocIndex].Volume;
            int    lo           = pocIndex;
            int    hi           = pocIndex;

            while (vaVolume < targetVolume)
            {
                bool canGoUp   = hi < levels.Count - 1;
                bool canGoDown = lo > 0;

                if (!canGoUp && !canGoDown)
                    break; // All levels exhausted — value area spans the entire profile.

                long nextUp   = canGoUp   ? levels[hi + 1].Volume : long.MinValue;
                long nextDown = canGoDown ? levels[lo - 1].Volume : long.MinValue;

                // Tie-break: prefer upward expansion (standard market-profile convention).
                if (nextUp >= nextDown)
                {
                    hi++;
                    vaVolume += levels[hi].Volume;
                }
                else
                {
                    lo--;
                    vaVolume += levels[lo].Volume;
                }
            }

            _sessionVAH = levels[hi].Price;
            _sessionVAL = levels[lo].Price;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Session lifecycle
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Archives the current session's profile, resets session state, and
        /// rebuilds the composite rolling profile for the new session.
        /// </summary>
        /// <remarks>
        /// Call this method at each session open (e.g. 18:00 ET for CME Gold).
        /// The current session data is snapshotted before reset, so no volume
        /// information is lost.
        /// </remarks>
        public void OnNewSession()
        {
            // Ensure POC and VA are finalised before archiving.
            if (_pocDirty || _printsSincePOCCalc > 0)
                RecalculatePOC();

            // ── Archive completed session profile ─────────────────────────────
            if (_sessionProfile.Count > 0)
            {
                // Shallow copy — the source dictionary is about to be cleared and
                // the values are value types (long), so no deep copy is needed.
                var snapshot = new Dictionary<double, long>(_sessionProfile);
                _dailyProfiles.Enqueue(snapshot);

                // Evict the oldest day when the rolling window is full.
                while (_dailyProfiles.Count > PROFILE_MAX_DAYS)
                    _dailyProfiles.Dequeue();
            }

            // ── Preserve previous-session reference levels ────────────────────
            _prevSessionPOC = _sessionPOC;
            _prevSessionVAH = _sessionVAH;
            _prevSessionVAL = _sessionVAL;

            _logger.Info(
                $"New session started — prev POC={_prevSessionPOC:F1}, VAH={_prevSessionVAH:F1}, VAL={_prevSessionVAL:F1}");

            // ── Reset current-session accumulators ────────────────────────────
            _sessionProfile.Clear();
            _sessionTotalVolume = 0;
            _sessionPOC         = 0;
            _sessionVAH         = 0;
            _sessionVAL         = 0;
            _pocDirty           = true;
            _printsSincePOCCalc = 0;
            _sessionDayCount++;
            _sessionStartTime   = DateTime.UtcNow;

            // Rebuild the composite profile from archived days only.
            // The current session starts empty and accumulates live via OnNewTrade.
            RebuildCompositeProfile();
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Composite profile rebuild
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Clears and reconstructs <see cref="_compositeProfile"/> by aggregating
        /// all archived daily profile snapshots held in <see cref="_dailyProfiles"/>.
        /// </summary>
        /// <remarks>
        /// Called automatically by <see cref="OnNewSession"/> after the previous
        /// session snapshot has been pushed onto the queue. May also be called
        /// manually if the daily snapshot queue is modified externally (e.g.
        /// during initialisation from historical data).
        /// </remarks>
        private void RebuildCompositeProfile()
        {
            _compositeProfile.Clear();

            foreach (Dictionary<double, long> dayProfile in _dailyProfiles)
            {
                foreach (KeyValuePair<double, long> kv in dayProfile)
                {
                    if (_compositeProfile.TryGetValue(kv.Key, out long existing))
                        _compositeProfile[kv.Key] = existing + kv.Value;
                    else
                        _compositeProfile[kv.Key] = kv.Value;
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Signal generation
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Evaluates the current price against key volume-profile levels and
        /// returns a composite <see cref="VolumeProfileSignal"/>.
        /// </summary>
        /// <param name="currentPrice">
        /// The most recent traded price (or mid-price) to evaluate.
        /// </param>
        /// <returns>
        /// A <see cref="VolumeProfileSignal"/> containing proximity flags and a
        /// directional bias score. Returns a zeroed signal if the session profile
        /// has no data yet.
        /// </returns>
        /// <remarks>
        /// <b>Score table:</b>
        /// <list type="table">
        ///   <listheader>
        ///     <term>Condition</term>
        ///     <term>Score delta</term>
        ///     <term>Rationale</term>
        ///   </listheader>
        ///   <item>
        ///     <term>NearPOC</term>
        ///     <term>-10</term>
        ///     <term>POC is a chop zone; high rejection probability.</term>
        ///   </item>
        ///   <item>
        ///     <term>NearVAH (price at or below VAH)</term>
        ///     <term>+15</term>
        ///     <term>Approaching VAH from inside, short bias, mean reversion.</term>
        ///   </item>
        ///   <item>
        ///     <term>NearVAL (price at or above VAL)</term>
        ///     <term>+15</term>
        ///     <term>Approaching VAL from inside, long bias, mean reversion.</term>
        ///   </item>
        ///   <item>
        ///     <term>NearPrevPOC</term>
        ///     <term>+20</term>
        ///     <term>Strong prior reference; high confluence.</term>
        ///   </item>
        ///   <item>
        ///     <term>OutsideValueArea above VAH</term>
        ///     <term>+10</term>
        ///     <term>Bullish breakout from the value area.</term>
        ///   </item>
        ///   <item>
        ///     <term>OutsideValueArea below VAL</term>
        ///     <term>-10</term>
        ///     <term>Bearish breakdown from the value area.</term>
        ///   </item>
        /// </list>
        /// </remarks>
        public VolumeProfileSignal GetVolumeProfileSignal(double currentPrice)
        {
            if (!HasData)
            {
                return new VolumeProfileSignal
                {
                    EvaluatedPrice = currentPrice,
                    POC = _sessionPOC,
                    VAH = _sessionVAH,
                    VAL = _sessionVAL
                };
            }

            double proximity = PROXIMITY_TICKS * _tickSize;

            // ── Proximity flags ───────────────────────────────────────────────
            bool nearPOC     = Math.Abs(currentPrice - _sessionPOC)     <= proximity;
            bool nearVAH     = Math.Abs(currentPrice - _sessionVAH)     <= proximity;
            bool nearVAL     = Math.Abs(currentPrice - _sessionVAL)     <= proximity;
            bool nearPrevPOC = Math.Abs(currentPrice - _prevSessionPOC) <= proximity;
            bool outsideVA   = currentPrice > _sessionVAH || currentPrice < _sessionVAL;

            // ── Composite score ───────────────────────────────────────────────
            int score = 0;

            // POC: chop zone — penalise.
            if (nearPOC)
                score -= 10;

            // VAH: price approaching from inside (price <= VAH) — short bias.
            if (nearVAH && currentPrice <= _sessionVAH)
                score += 15;

            // VAL: price approaching from inside (price >= VAL) — long bias.
            if (nearVAL && currentPrice >= _sessionVAL)
                score += 15;

            // Previous-session POC: strong confluent reference level.
            if (nearPrevPOC)
                score += 20;

            // Outside value area: breakout direction scoring.
            if (outsideVA)
            {
                if (currentPrice > _sessionVAH)
                    score += 10;  // Bullish breakout above VAH.
                else
                    score -= 10;  // Bearish breakdown below VAL.
            }

            return new VolumeProfileSignal
            {
                NearPOC          = nearPOC,
                NearVAH          = nearVAH,
                NearVAL          = nearVAL,
                NearPrevPOC      = nearPrevPOC,
                OutsideValueArea = outsideVA,
                Score            = score,
                EvaluatedPrice   = currentPrice,
                POC = _sessionPOC,
                VAH = _sessionVAH,
                VAL = _sessionVAL
            };
        }

        // ─────────────────────────────────────────────────────────────────────
        //  HVN / LVN classification
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Determines whether the given price corresponds to a High Volume Node
        /// (HVN) in the current session profile.
        /// </summary>
        /// <param name="price">
        /// The price level to test. Will be rounded to the nearest tick.
        /// </param>
        /// <returns>
        /// <c>true</c> when the volume at <paramref name="price"/> is at or above
        /// the 80th percentile of all session-profile volumes; otherwise <c>false</c>.
        /// </returns>
        /// <remarks>
        /// HVN levels act as price magnets and tend to slow down or reverse
        /// directional moves. They are areas of strong prior acceptance.
        /// </remarks>
        public bool IsHVN(double price)
        {
            if (_sessionProfile.Count == 0)
                return false;

            double roundedPrice = Math.Round(price / _tickSize) * _tickSize;

            if (!_sessionProfile.TryGetValue(roundedPrice, out long levelVolume))
                return false; // No trades at this level.

            double threshold = CalculateVolumePercentile(HVN_PERCENTILE);
            return levelVolume >= threshold;
        }

        /// <summary>
        /// Determines whether the given price corresponds to a Low Volume Node
        /// (LVN) in the current session profile.
        /// </summary>
        /// <param name="price">
        /// The price level to test. Will be rounded to the nearest tick.
        /// </param>
        /// <returns>
        /// <c>true</c> when the volume at <paramref name="price"/> is at or below
        /// the 20th percentile of all session-profile volumes; otherwise <c>false</c>.
        /// </returns>
        /// <remarks>
        /// LVN levels represent areas of prior price rejection — price tends to
        /// move quickly through them, making them useful for breakout targets and
        /// stop placement.
        /// </remarks>
        public bool IsLVN(double price)
        {
            if (_sessionProfile.Count == 0)
                return false;

            double roundedPrice = Math.Round(price / _tickSize) * _tickSize;

            if (!_sessionProfile.TryGetValue(roundedPrice, out long levelVolume))
                return false; // No trades at this level.

            double threshold = CalculateVolumePercentile(LVN_PERCENTILE);
            return levelVolume <= threshold;
        }

        // ─────────────────────────────────────────────────────────────────────
        //  Private helpers
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Calculates the volume value at the given <paramref name="percentile"/>
        /// across all price levels in the current session profile using the
        /// nearest-rank method.
        /// </summary>
        /// <param name="percentile">
        /// A value in [0, 1] representing the desired percentile.
        /// For example, 0.80 returns the 80th percentile.
        /// </param>
        /// <returns>
        /// The volume value at the requested percentile, or 0 when the profile
        /// is empty.
        /// </returns>
        private double CalculateVolumePercentile(double percentile)
        {
            if (_sessionProfile.Count == 0)
                return 0;

            // Gather all volumes and sort ascending.
            long[] sortedVolumes =
                _sessionProfile.Values
                    .OrderBy(v => v)
                    .ToArray();

            // Nearest-rank method: ceiling of (percentile * N), then convert to
            // a 0-based index by subtracting 1.
            int index = (int)Math.Ceiling(percentile * sortedVolumes.Length) - 1;
            index = Math.Clamp(index, 0, sortedVolumes.Length - 1);

            return sortedVolumes[index];
        }
    }
}
