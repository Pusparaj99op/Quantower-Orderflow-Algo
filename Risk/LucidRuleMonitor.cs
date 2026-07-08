#nullable enable
using System;

namespace LucidGoldFlowScalper
{
    /// <summary>
    /// Enforces Lucid Trading prop firm rules: position sizing validation,
    /// daily consistency rule monitoring, and compliance logging.
    /// </summary>
    /// <remarks>
    /// <para>
    ///   The <b>Consistency Rule</b> states that no single trading day's profit may
    ///   represent more than <c>_consistencyRulePct</c> percent (default 30 %) of the
    ///   trader's total cumulative profit.  When today's trajectory would breach this
    ///   cap, the daily profit target is adjusted downward automatically so the strategy
    ///   stops adding to the day's P&amp;L at the appropriate level.
    /// </para>
    /// <para>
    ///   The <b>Position Size Rule</b> is a hard constraint: any attempt to place an
    ///   order with a quantity other than <see cref="StrategyParameters.FIXED_CONTRACTS"/>
    ///   immediately throws a <see cref="TradingException"/> and logs at CRITICAL level.
    /// </para>
    /// </remarks>
    public sealed class LucidRuleMonitor
    {
        // ──────────────────────────────────────────────────────────────────────────────
        // Dependencies (injected via constructor)
        // ──────────────────────────────────────────────────────────────────────────────

        private readonly StrategyLogger _logger;
        private readonly double _consistencyRulePct;   // default 30.0

        // ──────────────────────────────────────────────────────────────────────────────
        // State
        // ──────────────────────────────────────────────────────────────────────────────

        private double _totalCumulativeProfit = 0;
        private double _bestSingleDayProfit = 0;
        private double _todayProfit = 0;
        private bool   _todayTargetReduced = false;
        private double _adjustedTodayTarget = double.MaxValue;

        // ──────────────────────────────────────────────────────────────────────────────
        // Constructor
        // ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Creates a new <see cref="LucidRuleMonitor"/> with the required dependencies.
        /// </summary>
        /// <param name="logger">Shared strategy logger.</param>
        /// <param name="consistencyRulePct">
        ///   Maximum percentage of total cumulative profit that a single day's profit may
        ///   represent before the daily target is reduced.  Defaults to 30.0.
        /// </param>
        public LucidRuleMonitor(StrategyLogger logger, double consistencyRulePct = 30.0)
        {
            _logger             = logger ?? throw new ArgumentNullException(nameof(logger));
            _consistencyRulePct = consistencyRulePct;
        }

        // ══════════════════════════════════════════════════════════════════════════════
        // Public API
        // ══════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Validates that the requested order quantity complies with the Lucid fixed
        /// position-size rule.
        /// </summary>
        /// <param name="quantity">
        ///   Number of contracts about to be submitted to the exchange.
        /// </param>
        /// <param name="context">
        ///   Short description of the calling site (e.g., "LongEntry", "ScaleIn")
        ///   used for logging and exception messages.
        /// </param>
        /// <exception cref="TradingException">
        ///   Thrown immediately if <paramref name="quantity"/> differs from
        ///   <see cref="StrategyParameters.FIXED_CONTRACTS"/>.
        ///   This exception must NOT be caught silently — it is designed to prevent
        ///   non-compliant orders from reaching the broker.
        /// </exception>
        public void AssertPositionSize(int quantity, string context)
        {
            if (quantity != StrategyParameters.FIXED_CONTRACTS)
            {
                string message =
                    $"POSITION SIZE VIOLATION: {quantity} contracts requested at [{context}]. " +
                    $"Only {StrategyParameters.FIXED_CONTRACTS} contract(s) allowed per Lucid rules.";

                _logger.Critical(message);

                throw new TradingException(
                    $"Position size violation: {quantity} contracts",
                    "LucidCompliance");
            }
        }

        /// <summary>
        /// Must be called after every completed trade to update today's running profit
        /// and re-evaluate the consistency rule.
        /// </summary>
        /// <param name="pnlUsd">Net P&amp;L of the completed trade in USD.</param>
        public void OnTradeCompleted(double pnlUsd)
        {
            _todayProfit += pnlUsd;
            CheckConsistencyRule();
        }

        /// <summary>
        /// Must be called at the start of every new trading session.
        /// Archives today's profit into the historical record, resets daily counters,
        /// and logs the Lucid compliance summary.
        /// </summary>
        public void OnNewSession()
        {
            // Archive the best single-day record before clearing today's figure.
            if (_todayProfit > _bestSingleDayProfit)
                _bestSingleDayProfit = _todayProfit;

            _totalCumulativeProfit += _todayProfit;

            _logger.Info(
                $"Lucid compliance: cumulative profit: {_totalCumulativeProfit:F2}, " +
                $"best day: {_bestSingleDayProfit:F2}, " +
                $"consistency %: {ConsistencyPercentage:F1}%");

            // Reset daily tracking.
            _todayProfit          = 0;
            _todayTargetReduced   = false;
            _adjustedTodayTarget  = double.MaxValue;
        }

        // ══════════════════════════════════════════════════════════════════════════════
        // Computed properties
        // ══════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Returns <see langword="true"/> when today's running profit has reached or
        /// exceeded the (possibly adjusted) daily profit target.
        /// </summary>
        public bool IsTodayProfitTargetMet() => _todayProfit >= _adjustedTodayTarget;

        /// <summary>
        /// <see langword="true"/> when the consistency rule has triggered and the
        /// daily profit target has been reduced below the normal daily target.
        /// </summary>
        public bool IsTodayTargetReduced => _todayTargetReduced;

        /// <summary>
        /// The adjusted daily profit target after applying the consistency rule cap.
        /// Returns <see cref="double.MaxValue"/> when no adjustment is active (i.e.,
        /// the consistency rule has not yet been triggered today).
        /// </summary>
        public double AdjustedTodayTarget => _adjustedTodayTarget;

        /// <summary>
        /// The ratio of the best single-day profit to total cumulative profit expressed
        /// as a percentage.  This is the headline Lucid consistency metric.
        /// Returns 0 when no cumulative profit has been recorded yet.
        /// </summary>
        public double ConsistencyPercentage =>
            _totalCumulativeProfit > 0
                ? _bestSingleDayProfit / _totalCumulativeProfit * 100.0
                : 0.0;

        // ══════════════════════════════════════════════════════════════════════════════
        // Private — Consistency rule evaluation
        // ══════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Evaluates the Lucid consistency rule.
        /// If today's profit (or the existing best-day record, whichever is larger)
        /// would represent more than <c>_consistencyRulePct</c> % of cumulative profit,
        /// the daily target is capped and a warning is logged.
        /// </summary>
        private void CheckConsistencyRule()
        {
            // Cannot evaluate the rule until we have a positive cumulative base.
            if (_totalCumulativeProfit <= 0)
                return;

            // Use the larger of: historical best day OR today's current profit.
            // This means the rule also fires if a prior day already exceeded the cap
            // and today is on track to repeat that pattern.
            double effectiveBestDay =
                _bestSingleDayProfit > _todayProfit ? _bestSingleDayProfit : _todayProfit;

            double projectedPct =
                effectiveBestDay / _totalCumulativeProfit * 100.0;

            if (projectedPct > _consistencyRulePct)
            {
                // Compute the maximum profit allowed for today under the rule.
                _adjustedTodayTarget =
                    _totalCumulativeProfit
                    * (_consistencyRulePct / 100.0)
                    * StrategyParameters.LUCID_CONSISTENCY_ADJUST_FACTOR;

                _todayTargetReduced = true;

                _logger.Warn(
                    $"Consistency rule: today profit would exceed {_consistencyRulePct:F1}% cap. " +
                    $"Projected: {projectedPct:F1}% | " +
                    $"Adjusted target: {_adjustedTodayTarget:F2} USD. " +
                    "Strategy will stop adding to today's P&L at this level.");
            }
        }
    }
}
