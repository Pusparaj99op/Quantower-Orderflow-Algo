#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using TradingPlatform.BusinessLayer;

namespace LucidGoldFlowScalper
{
    /// <summary>
    /// Combines all analysis-engine outputs into a single <see cref="CompositeSignal"/> score.
    ///
    /// <para>
    /// Evaluation pipeline (called every qualifying tick):
    /// <list type="number">
    ///   <item>Pre-flight guards – returns <see cref="CompositeSignal.Neutral"/> immediately on any veto.</item>
    ///   <item>HTF bias retrieval – determines the macro direction context.</item>
    ///   <item>Effective threshold calculation – adapts bar based on state and trade-count pressure.</item>
    ///   <item>Per-engine signal collection – gathers raw signals from all five engines.</item>
    ///   <item>Direction determination – picks Long or Short based on net alignment.</item>
    ///   <item>Score calculation – each engine contributes a weighted sub-score.</item>
    ///   <item>Score killer application – hard vetoes and soft penalties.</item>
    ///   <item>Threshold comparison – rejects sub-threshold scores.</item>
    ///   <item>Signal construction – builds the enriched <see cref="CompositeSignal"/>.</item>
    /// </list>
    /// </para>
    /// </summary>
    public sealed class SignalAggregator
    {
        // ─────────────────────────────────────────────────────────────────────────
        // Injected dependencies
        // ─────────────────────────────────────────────────────────────────────────

        private readonly OrderFlowEngine _orderFlow;
        private readonly MarketStructureEngine _structure;
        private readonly LiquidityEngine _liquidity;
        private readonly DOMAnalysisEngine _dom;
        private readonly VolumeProfileEngine _volumeProfile;
        private readonly RiskManager _riskManager;
        private readonly TradingStateMachine _stateMachine;
        private readonly StrategyLogger _logger;

        // ─────────────────────────────────────────────────────────────────────────
        // Configuration parameters (immutable after construction)
        // ─────────────────────────────────────────────────────────────────────────

        private readonly int _minSignalScore;
        private readonly double _tickSize;
        private readonly double _tickValue;
        private readonly int _targetTicks;
        private readonly int _stopTicks;

        // ─────────────────────────────────────────────────────────────────────────
        // Score killer / adjustment constants
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Penalty applied to rawScore when a fake DOM wall is detected.
        /// Does NOT cause an immediate veto – the adjusted score is still compared to threshold.
        /// </summary>
        private const int FAKE_WALL_PENALTY = 20;

        /// <summary>Penalty applied when price is within the Volume Profile POC cluster.</summary>
        private const int NEAR_POC_PENALTY = 10;

        /// <summary>
        /// When the signal direction opposes the HTF bias, a score below this value
        /// triggers a hard veto.  Scores above this value may still be taken as counter-trend
        /// high-conviction setups.
        /// </summary>
        private const int CRITICAL_SCORE = 85;

        /// <summary>Score threshold used when the state machine is in the Cautious state.</summary>
        private const int CAUTIOUS_SIGNAL_SCORE = 80;

        /// <summary>
        /// Relaxed threshold applied when daily trade-count is below the minimum target
        /// and the session still has time remaining (before 4 AM ET cut-off).
        /// </summary>
        private const int RELAXED_SCORE = 60;

        /// <summary>Score uplift added to <see cref="_minSignalScore"/> when operating outside kill zones.</summary>
        private const int OUTSIDE_KZ_SCORE_UPLIFT = 5;

        /// <summary>
        /// Hour (Eastern Time, 24-h) before which the relaxed-score rule may apply
        /// if daily trades are below the minimum.
        /// </summary>
        private const int RELAXED_HOUR_ET_CUTOFF = 4;

        // ─────────────────────────────────────────────────────────────────────────
        // Mutable state
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>The most recently produced signal (Neutral on initialisation).</summary>
        private CompositeSignal _lastSignal = CompositeSignal.Neutral;

        /// <summary>
        /// The threshold that was applied during the most recent <see cref="EvaluateSignal"/> call.
        /// Exposed for diagnostics / UI display.
        /// </summary>
        private int _effectiveThreshold;

        /// <summary>Timestamp used for trade-count enforcement rate-limiting.</summary>
        private DateTime _tradeCountCheckTime = DateTime.UtcNow;

        // ─────────────────────────────────────────────────────────────────────────
        // Constructor
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Creates a new <see cref="SignalAggregator"/> with all required engine dependencies.
        /// </summary>
        /// <param name="orderFlow">Order-flow engine (delta, footprint, tape).</param>
        /// <param name="structure">Market structure engine (HTF bias, swing levels).</param>
        /// <param name="liquidity">Liquidity engine (sweep detection, stacked orders).</param>
        /// <param name="dom">DOM analysis engine (wall detection, iceberg detection).</param>
        /// <param name="volumeProfile">Volume profile engine (POC, VAH, VAL).</param>
        /// <param name="riskManager">Session risk tracker.</param>
        /// <param name="stateMachine">Strategy state machine (kill zones, state).</param>
        /// <param name="logger">Strategy-scoped logger.</param>
        /// <param name="minSignalScore">Minimum score required to generate an actionable signal (default 70).</param>
        /// <param name="tickSize">Dollar value of a single tick increment.</param>
        /// <param name="tickValue">Dollar value earned per contract per tick.</param>
        /// <param name="targetTicks">Default take-profit distance in ticks.</param>
        /// <param name="stopTicks">Default stop-loss distance in ticks.</param>
        public SignalAggregator(
            OrderFlowEngine orderFlow,
            MarketStructureEngine structure,
            LiquidityEngine liquidity,
            DOMAnalysisEngine dom,
            VolumeProfileEngine volumeProfile,
            RiskManager riskManager,
            TradingStateMachine stateMachine,
            StrategyLogger logger,
            int minSignalScore = 70,
            double tickSize = 0.10,
            double tickValue = 10.0,
            int targetTicks = 100,
            int stopTicks = 40)
        {
            _orderFlow = orderFlow ?? throw new ArgumentNullException(nameof(orderFlow));
            _structure = structure ?? throw new ArgumentNullException(nameof(structure));
            _liquidity = liquidity ?? throw new ArgumentNullException(nameof(liquidity));
            _dom = dom ?? throw new ArgumentNullException(nameof(dom));
            _volumeProfile = volumeProfile ?? throw new ArgumentNullException(nameof(volumeProfile));
            _riskManager = riskManager ?? throw new ArgumentNullException(nameof(riskManager));
            _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            if (minSignalScore < 0 || minSignalScore > 100)
                throw new ArgumentOutOfRangeException(nameof(minSignalScore), "Must be between 0 and 100.");
            if (tickSize <= 0) throw new ArgumentOutOfRangeException(nameof(tickSize), "Must be > 0.");
            if (tickValue <= 0) throw new ArgumentOutOfRangeException(nameof(tickValue), "Must be > 0.");
            if (targetTicks <= 0) throw new ArgumentOutOfRangeException(nameof(targetTicks), "Must be > 0.");
            if (stopTicks <= 0) throw new ArgumentOutOfRangeException(nameof(stopTicks), "Must be > 0.");

            _minSignalScore = minSignalScore;
            _tickSize = tickSize;
            _tickValue = tickValue;
            _targetTicks = targetTicks;
            _stopTicks = stopTicks;

            _effectiveThreshold = minSignalScore;
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Core evaluation method
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Runs the full signal evaluation pipeline and returns either an actionable
        /// <see cref="CompositeSignal"/> or <see cref="CompositeSignal.Neutral"/>.
        /// </summary>
        /// <param name="currentPrice">The latest traded price of the instrument.</param>
        /// <param name="hasOpenPosition">
        /// <see langword="true"/> when a trade is already active.
        /// The method returns Neutral immediately to prevent double entries.
        /// </param>
        /// <param name="allowOutsideKillZones">
        /// When <see langword="true"/> signals may be taken outside the defined kill zones
        /// at the cost of a tighter score threshold (+<see cref="OUTSIDE_KZ_SCORE_UPLIFT"/> points).
        /// </param>
        /// <param name="minTradesPerDay">
        /// Minimum desired trade count per session.  Used to apply a relaxed threshold
        /// in the early hours of the session when the count is too low.
        /// </param>
        /// <returns>
        /// A fully populated <see cref="CompositeSignal"/> when an actionable signal is found,
        /// or <see cref="CompositeSignal.Neutral"/> in every other case.
        /// </returns>
        public CompositeSignal EvaluateSignal(
            double currentPrice,
            bool hasOpenPosition,
            bool allowOutsideKillZones,
            int minTradesPerDay)
        {
            // ═══════════════════════════════════════════════════════════════════
            // STEP 1 – Pre-flight guards
            // ═══════════════════════════════════════════════════════════════════

            // Do not stack positions.
            if (hasOpenPosition)
                return CompositeSignal.Neutral;

            // Respect kill zone gate unless explicitly overridden.
            bool inKillZone = _stateMachine.IsInKillZone();
            if (!inKillZone && !allowOutsideKillZones)
                return CompositeSignal.Neutral;

            // Emergency shutdown – all trading halted.
            if (_riskManager.IsEmergencyShutdown)
                return CompositeSignal.Neutral;

            // Strategy state machine must not be in Shutdown.
            if (_stateMachine.CurrentState == StrategyState.Shutdown)
                return CompositeSignal.Neutral;

            // DOM data must be fresh (not stale / disconnected).
            if (!_dom.IsDOMDataFresh())
            {
                _logger.Warn("[SignalAggregator] Skipping evaluation – DOM data is stale.");
                return CompositeSignal.Neutral;
            }

            // Suppress trading around high-impact news events.
            if (NewsEventCalendar.IsHighImpactWindow(DateTime.UtcNow, StrategyParameters.NEWS_BUFFER_MINUTES))
            {
                _logger.Warn("[SignalAggregator] Skipping evaluation – inside news buffer window.");
                return CompositeSignal.Neutral;
            }

            // Cooldown after a recent loss.
            if (_riskManager.IsLastLossTooRecent())
            {
                _logger.Warn("[SignalAggregator] Skipping evaluation – last loss too recent.");
                return CompositeSignal.Neutral;
            }

            // ═══════════════════════════════════════════════════════════════════
            // STEP 2 – HTF bias
            // ═══════════════════════════════════════════════════════════════════

            HTFBias htfBias = _structure.GetHTFBias();

            if (htfBias == HTFBias.Neutral)
            {
                // No clear macro direction – do not trade into indecision.
                return CompositeSignal.Neutral;
            }

            // ═══════════════════════════════════════════════════════════════════
            // STEP 3 – Effective threshold calculation
            // ═══════════════════════════════════════════════════════════════════

            int threshold = _minSignalScore;

            if (_stateMachine.CurrentState == StrategyState.Cautious)
            {
                // Tighten the bar when risk is elevated.
                threshold = Math.Max(threshold, CAUTIOUS_SIGNAL_SCORE);
            }

            if (!inKillZone && allowOutsideKillZones)
            {
                // Outside kill zones = lower-quality price action → raise the bar.
                threshold = Math.Max(threshold, _minSignalScore + OUTSIDE_KZ_SCORE_UPLIFT);
            }

            // Low trade-count relaxation: ease the bar early in the session.
            if (_riskManager.DailyTradeCount < minTradesPerDay)
            {
                TimeZoneInfo etZone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
                DateTime etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, etZone);

                if (etNow.Hour < RELAXED_HOUR_ET_CUTOFF)
                {
                    threshold = Math.Min(threshold, RELAXED_SCORE);
                }
            }

            _effectiveThreshold = threshold;

            // ═══════════════════════════════════════════════════════════════════
            // STEP 4 – Gather engine signals
            // ═══════════════════════════════════════════════════════════════════

            // Provide prev-bar levels to the delta signal calculation.
            double prevHigh = _structure.PreviousBarHigh;
            double prevLow = _structure.PreviousBarLow;

            DeltaSignal deltaSignal = _orderFlow.GetDeltaSignal(currentPrice, prevHigh, prevLow);
            FootprintSignal footprintSignal = _orderFlow.GetFootprintSignal();
            TapeSignal tapeSignal = _orderFlow.GetTapeSignal();
            StructureSignal structureSignal = _structure.GetStructureSignal();
            LiquiditySignal liquiditySignal = _liquidity.GetLiquiditySignal(currentPrice, htfBias);
            DOMSignal domSignal = _dom.GetDOMSignal();
            VolumeProfileSignal VolumeProfileSignal = _volumeProfile.GetVolumeProfileSignal(currentPrice);

            // ═══════════════════════════════════════════════════════════════════
            // STEP 5 – Direction determination
            // ═══════════════════════════════════════════════════════════════════

            // Compute directional alignment scores for Long and Short independently
            // to find the dominant direction.
            int longAlignment = CountLongAlignments(
                htfBias, deltaSignal, footprintSignal,
                tapeSignal, structureSignal, liquiditySignal, domSignal, VolumeProfileSignal);

            int shortAlignment = CountShortAlignments(
                htfBias, deltaSignal, footprintSignal,
                tapeSignal, structureSignal, liquiditySignal, domSignal, VolumeProfileSignal);

            // Require a clear directional winner.
            if (longAlignment == shortAlignment)
                return CompositeSignal.Neutral;

            TradeDirection direction = longAlignment > shortAlignment
                ? TradeDirection.Long
                : TradeDirection.Short;

            // ═══════════════════════════════════════════════════════════════════
            // STEP 6 – Score calculation
            // ═══════════════════════════════════════════════════════════════════

            int deltaScore = _orderFlow.GetDeltaAlignmentScore(direction);            // 0–20
            int footprintScore = footprintSignal.Score;        // 0–25
            int tapeScore = tapeSignal.Score;                  // 0–25
            int structureScore = structureSignal.Score;        // 0–20
            int liquidityScore = liquiditySignal.Score;        // 0–35
            int domScore = domSignal.Score;                    // 0–30
            int vpScore = VolumeProfileSignal.Score;                      // -10 to +20

            int rawScore = Math.Min(
                deltaScore + footprintScore + tapeScore +
                structureScore + liquidityScore + domScore + vpScore,
                100);

            // ═══════════════════════════════════════════════════════════════════
            // STEP 7 – Score killers and penalties
            // ═══════════════════════════════════════════════════════════════════

            // Hard veto: pace spike – anomalous tape activity invalidates the signal.
            if (tapeSignal.PaceSpikeActive)
            {
                _logger.Warn(
                    "[SignalAggregator] Signal vetoed – tape pace spike detected.");
                return CompositeSignal.Neutral;
            }

            // Hard veto: counter-trend signal that doesn't meet the critical threshold.
            bool isCounterTrend = (direction == TradeDirection.Long && htfBias == HTFBias.Bearish)
                               || (direction == TradeDirection.Short && htfBias == HTFBias.Bullish);

            if (isCounterTrend && rawScore < CRITICAL_SCORE)
            {
                _logger.Warn(
                    $"[SignalAggregator] Counter-trend signal vetoed – score {rawScore} < critical {CRITICAL_SCORE}.");
                return CompositeSignal.Neutral;
            }

            // Soft penalty: suspected fake DOM wall.
            if (domSignal.FakeWallDetected)
            {
                rawScore -= FAKE_WALL_PENALTY;
                _logger.Warn(
                    $"[SignalAggregator] Fake DOM wall detected – score penalised by {FAKE_WALL_PENALTY}.");
            }

            // Soft penalty: price near the volume-profile POC (low follow-through zone).
            if (VolumeProfileSignal.NearPOC)
            {
                rawScore -= NEAR_POC_PENALTY;
                _logger.Warn(
                    $"[SignalAggregator] Price near VP POC – score penalised by {NEAR_POC_PENALTY}.");
            }

            int adjustedScore = Math.Clamp(rawScore, 0, 100);

            // ═══════════════════════════════════════════════════════════════════
            // STEP 8 – Threshold gate
            // ═══════════════════════════════════════════════════════════════════

            if (adjustedScore < _effectiveThreshold)
            {
                _logger.Info(
                    $"[SignalAggregator] Score {adjustedScore} below threshold {_effectiveThreshold} – no signal.");
                return CompositeSignal.Neutral;
            }

            // ═══════════════════════════════════════════════════════════════════
            // STEP 9 – Entry / SL / TP price calculation
            // ═══════════════════════════════════════════════════════════════════

            double entry = currentPrice;
            double sl, tp;

            if (direction == TradeDirection.Long)
            {
                sl = entry - (_stopTicks * _tickSize);
                tp = entry + (_targetTicks * _tickSize);
            }
            else
            {
                sl = entry + (_stopTicks * _tickSize);
                tp = entry - (_targetTicks * _tickSize);
            }

            // ═══════════════════════════════════════════════════════════════════
            // STEP 10 – Signal construction
            // ═══════════════════════════════════════════════════════════════════

            // Build component breakdown for logging, telemetry, and the UI scorecard.
            var components = new Dictionary<string, int>(8)
            {
                { "Delta",       deltaScore },
                { "Footprint",   footprintScore },
                { "Tape",        tapeScore },
                { "Structure",   structureScore },
                { "Liquidity",   liquidityScore },
                { "DOM",         domScore },
                { "VP",          vpScore }
            };

            // Human-readable reason string (used by StrategyLogger and UI overlay).
            string reason = BuildReasonString(
                adjustedScore, deltaScore, footprintScore, tapeScore,
                structureScore, liquidityScore, domScore, vpScore);

            var signal = new CompositeSignal
            {
                Direction       = direction,
                RawScore        = rawScore,
                AdjustedScore   = adjustedScore,
                Reason          = reason,
                EntryPrice      = entry,
                StopLossPrice   = sl,
                TakeProfitPrice = tp,
                Timestamp       = DateTime.UtcNow,
                Components      = components,
                ActiveKillZone  = _stateMachine.GetCurrentKillZone(),
                DOMContext      = domSignal,
                VPContext       = VolumeProfileSignal
            };

            _lastSignal = signal;

            _logger.Info(
                $"[SignalAggregator] SIGNAL GENERATED {direction} | {reason} | " +
                $"Entry={entry:F2} SL={sl:F2} TP={tp:F2} | KZ={signal.ActiveKillZone}");

            return signal;
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Direction alignment helpers
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Counts the number of engines that are aligned with a Long direction,
        /// used to determine the dominant signal direction.
        /// </summary>
        private static int CountLongAlignments(
            HTFBias htfBias,
            DeltaSignal delta,
            FootprintSignal footprint,
            TapeSignal tape,
            StructureSignal structure,
            LiquiditySignal liquidity,
            DOMSignal dom,
            VolumeProfileSignal vp)
        {
            int count = 0;
            if (htfBias == HTFBias.Bullish) count++;
            if (delta.IsLongAligned) count++;
            if (footprint.IsLongAligned) count++;
            if (tape.IsLongAligned) count++;
            if (structure.IsLongAligned) count++;
            if (liquidity.IsLongAligned) count++;
            if (dom.IsLongAligned) count++;
            if (vp.IsLongAligned) count++;
            return count;
        }

        /// <summary>
        /// Counts the number of engines that are aligned with a Short direction,
        /// used to determine the dominant signal direction.
        /// </summary>
        private static int CountShortAlignments(
            HTFBias htfBias,
            DeltaSignal delta,
            FootprintSignal footprint,
            TapeSignal tape,
            StructureSignal structure,
            LiquiditySignal liquidity,
            DOMSignal dom,
            VolumeProfileSignal vp)
        {
            int count = 0;
            if (htfBias == HTFBias.Bearish) count++;
            if (delta.IsShortAligned) count++;
            if (footprint.IsShortAligned) count++;
            if (tape.IsShortAligned) count++;
            if (structure.IsShortAligned) count++;
            if (liquidity.IsShortAligned) count++;
            if (dom.IsShortAligned) count++;
            if (vp.IsShortAligned) count++;
            return count;
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Reason string builder
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Builds the human-readable score breakdown string embedded in each signal.
        /// Format: "Score {total}: Delta({d}) + FP({fp}) + Tape({t}) + Struct({s}) + Liq({l}) + DOM({dom}) + VP({vp})"
        /// </summary>
        private static string BuildReasonString(
            int adjustedScore,
            int deltaScore,
            int footprintScore,
            int tapeScore,
            int structureScore,
            int liquidityScore,
            int domScore,
            int vpScore)
        {
            return new StringBuilder(128)
                .Append("Score ")
                .Append(adjustedScore)
                .Append(": Delta(")
                .Append(deltaScore)
                .Append(") + FP(")
                .Append(footprintScore)
                .Append(") + Tape(")
                .Append(tapeScore)
                .Append(") + Struct(")
                .Append(structureScore)
                .Append(") + Liq(")
                .Append(liquidityScore)
                .Append(") + DOM(")
                .Append(domScore)
                .Append(") + VP(")
                .Append(vpScore)
                .Append(')')
                .ToString();
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Properties
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Gets the most recently produced composite signal.
        /// Returns <see cref="CompositeSignal.Neutral"/> until a qualifying signal has been generated.
        /// </summary>
        public CompositeSignal LastSignal => _lastSignal;

        /// <summary>
        /// Gets the effective score threshold that was applied during the most recent
        /// <see cref="EvaluateSignal"/> call.
        /// Useful for UI display and logging (shows whether cautious/relaxed modes are active).
        /// </summary>
        public int EffectiveThreshold => _effectiveThreshold;
    }
}
