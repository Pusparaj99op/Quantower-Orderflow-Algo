#nullable enable
using System;
using TradingPlatform.BusinessLayer;

namespace LucidGoldFlowScalper
{
    /// <summary>
    /// Tracks daily P&amp;L, manages circuit breakers, monitors Lucid trailing drawdown.
    /// All circuit breakers are non-bypassable — once fired they can only be reset
    /// by an explicit session reset (<see cref="OnSessionReset"/>) or manual restart.
    /// </summary>
    public sealed class RiskManager
    {
        // ──────────────────────────────────────────────────────────────────────────────
        // CB thresholds (internal constants — tuned for Lucid 25K Flex)
        // ──────────────────────────────────────────────────────────────────────────────

        /// <summary>Maximum consecutive losing trades before CB2 fires.</summary>
        private const int CONSECUTIVE_LOSS_LIMIT = StrategyParameters.CONSECUTIVE_LOSS_LIMIT;

        /// <summary>Single-trade loss (USD) that triggers CB3.</summary>
        private const double CB3_MAX_SINGLE_LOSS = StrategyParameters.CB3_MAX_SINGLE_LOSS;

        /// <summary>Rapid-loss amount (USD) within a rolling window that triggers CB4.</summary>
        private const double CB4_RAPID_LOSS = StrategyParameters.CB4_RAPID_LOSS;

        /// <summary>Length of the rapid-loss rolling window (minutes).</summary>
        private const double RAPID_LOSS_WINDOW_MINUTES = StrategyParameters.RAPID_LOSS_WINDOW_MINUTES;

        /// <summary>
        /// DDBuffer below this level triggers CB8 — switch to conservative sizing.
        /// Value is expressed in USD distance above the trailing DD floor.
        /// </summary>
        private const double DD_BUFFER_CONSERVATIVE = StrategyParameters.DD_BUFFER_CONSERVATIVE;

        /// <summary>
        /// DDBuffer below this level triggers CB9 — emergency close all positions.
        /// </summary>
        private const double DD_BUFFER_EMERGENCY = StrategyParameters.DD_BUFFER_EMERGENCY;

        // ──────────────────────────────────────────────────────────────────────────────
        // Dependencies (injected via constructor)
        // ──────────────────────────────────────────────────────────────────────────────

        private readonly StrategyLogger _logger;
        private readonly TradingStateMachine _stateMachine;
        private readonly double _dailyLossLimit;
        private readonly double _dailyLossWarning;
        private readonly double _lucidTrailingDD;

        // ──────────────────────────────────────────────────────────────────────────────
        // Daily state
        // ──────────────────────────────────────────────────────────────────────────────

        private double _dailyRealizedPnL = 0;
        private double _dailyUnrealizedPnL = 0;
        private int    _dailyTradeCount = 0;
        private int    _dailyWinners = 0;
        private int    _dailyLosers = 0;
        private double _dailyHighEquity = 0;

        // ──────────────────────────────────────────────────────────────────────────────
        // Account / equity state
        // ──────────────────────────────────────────────────────────────────────────────

        /// <summary>All-time high equity — used to compute the Lucid trailing DD floor.</summary>
        private double _accountHighEquity = 0;

        private double _currentEquity = 0;
        private double _totalCumulativeProfit = 0;
        private double _dailyBestProfitDay = 0;

        // ──────────────────────────────────────────────────────────────────────────────
        // Session / loss tracking
        // ──────────────────────────────────────────────────────────────────────────────

        private DateTime _sessionStart = DateTime.UtcNow;
        private DateTime _lastLossTime = DateTime.MinValue;
        private double   _lastTradeResult = 0;
        private int      _consecutiveLosers = 0;

        // Rolling window for CB4 rapid-loss detection
        private double   _profitInLastWindow = 0;
        private DateTime _windowStart = DateTime.UtcNow;

        // ──────────────────────────────────────────────────────────────────────────────
        // Emergency / callback state
        // ──────────────────────────────────────────────────────────────────────────────

        private bool    _emergencyShutdown = false;
        private Action? _onEmergencyShutdown;
        private Action? _onCautiousMode;

        // ──────────────────────────────────────────────────────────────────────────────
        // Constructor
        // ──────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Creates a new <see cref="RiskManager"/> with all required dependencies.
        /// </summary>
        /// <param name="logger">Shared strategy logger.</param>
        /// <param name="stateMachine">Trading state machine used to trigger pauses/transitions.</param>
        /// <param name="dailyLossLimit">Hard daily loss limit in USD that triggers CB1.</param>
        /// <param name="dailyLossWarning">Soft warning threshold in USD (cautious-mode callback).</param>
        /// <param name="lucidTrailingDD">Lucid trailing drawdown allowance in USD.</param>
        public RiskManager(
            StrategyLogger      logger,
            TradingStateMachine stateMachine,
            double              dailyLossLimit,
            double              dailyLossWarning,
            double              lucidTrailingDD)
        {
            _logger           = logger          ?? throw new ArgumentNullException(nameof(logger));
            _stateMachine     = stateMachine    ?? throw new ArgumentNullException(nameof(stateMachine));
            _dailyLossLimit   = dailyLossLimit;
            _dailyLossWarning = dailyLossWarning;
            _lucidTrailingDD  = lucidTrailingDD;
        }

        // ══════════════════════════════════════════════════════════════════════════════
        // Public API
        // ══════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Initialises the risk manager at strategy start-up.
        /// Must be called once before any trades are processed.
        /// </summary>
        /// <param name="initialEquity">Current account equity at startup.</param>
        /// <param name="onShutdown">
        ///   Callback invoked on an emergency shutdown — typically closes all open
        ///   positions and stops the strategy.
        /// </param>
        /// <param name="onCautious">
        ///   Callback invoked when the daily loss approaches the warning threshold.
        ///   The strategy should reduce sizing or widen filters.
        /// </param>
        public void Initialize(double initialEquity, Action onShutdown, Action onCautious)
        {
            _currentEquity       = initialEquity;
            _onEmergencyShutdown = onShutdown ?? throw new ArgumentNullException(nameof(onShutdown));
            _onCautiousMode      = onCautious  ?? throw new ArgumentNullException(nameof(onCautious));

            // Only set the account high-water mark the very first time (survives restarts
            // when persisted externally; here we guard against re-init resetting it).
            if (_accountHighEquity == 0)
                _accountHighEquity = initialEquity;

            _sessionStart = DateTime.UtcNow;
            _windowStart  = DateTime.UtcNow;

            _logger.Info(
                $"RiskManager initialized, equity: {initialEquity}, " +
                $"AccountHigh: {_accountHighEquity}, " +
                $"DailyLossLimit: {_dailyLossLimit}, " +
                $"LucidTrailingDD: {_lucidTrailingDD}");
        }

        /// <summary>
        /// Must be called after every completed trade (filled + closed).
        /// Updates realized P&amp;L counters, streak tracking and the rapid-loss window,
        /// then evaluates all circuit breakers.
        /// </summary>
        /// <param name="pnlUsd">
        ///   Net P&amp;L of the completed trade in USD (negative for a loss).
        /// </param>
        /// <param name="isWin">
        ///   <see langword="true"/> if the trade closed profitably;
        ///   <see langword="false"/> otherwise.
        /// </param>
        public void OnTradeCompleted(double pnlUsd, bool isWin)
        {
            _dailyRealizedPnL += pnlUsd;
            _dailyTradeCount++;

            if (isWin)
            {
                _dailyWinners++;
                _consecutiveLosers = 0;   // streak reset on any winner
            }
            else
            {
                _dailyLosers++;
                _consecutiveLosers++;
                _lastLossTime = DateTime.UtcNow;
            }

            _lastTradeResult = pnlUsd;

            // ── CB4 rapid-loss rolling window ────────────────────────────────────────
            // Roll the window forward if more than RAPID_LOSS_WINDOW_MINUTES have elapsed.
            double minutesSinceWindowStart =
                (DateTime.UtcNow - _windowStart).TotalMinutes;

            if (minutesSinceWindowStart > RAPID_LOSS_WINDOW_MINUTES)
            {
                // Start a fresh window; discard history older than the window.
                _profitInLastWindow = 0;
                _windowStart        = DateTime.UtcNow;
            }

            _profitInLastWindow += pnlUsd;
            // ────────────────────────────────────────────────────────────────────────

            CheckCircuitBreakers();

            _logger.Info(
                $"Trade completed: {pnlUsd:F2} USD | " +
                $"Daily PnL: {_dailyRealizedPnL:F2} | " +
                $"Consecutive losers: {_consecutiveLosers} | " +
                $"Win/Loss: {_dailyWinners}/{_dailyLosers}");
        }

        /// <summary>
        /// Called on every mark-to-market tick to update open position exposure.
        /// Triggers a full circuit-breaker sweep on each update.
        /// </summary>
        /// <param name="unrealizedPnL">
        ///   Current unrealized P&amp;L of all open positions in USD.
        /// </param>
        public void UpdateUnrealizedPnL(double unrealizedPnL)
        {
            _dailyUnrealizedPnL = unrealizedPnL;

            // Live equity = last known settled equity + current open position exposure.
            // _currentEquity is kept current via UpdateEquity() on each balance event.
            double liveEquity = _currentEquity + unrealizedPnL;

            // Update all-time high (drives the Lucid trailing DD floor).
            if (liveEquity > _accountHighEquity)
                _accountHighEquity = liveEquity;

            // Update daily session high (realized + unrealized peak).
            double dailyCombined = _dailyRealizedPnL + unrealizedPnL;
            if (dailyCombined > _dailyHighEquity)
                _dailyHighEquity = dailyCombined;

            // Soft warning: cautious mode when approaching daily loss limit.
            if (TotalDailyExposure <= -_dailyLossWarning && _onCautiousMode != null)
            {
                _logger.Warn(
                    $"Daily loss warning level hit: {TotalDailyExposure:F2} " +
                    $"(warning: {-_dailyLossWarning:F2} / hard limit: {-_dailyLossLimit:F2})");
                _onCautiousMode.Invoke();
            }

            CheckCircuitBreakers();
        }

        /// <summary>
        /// Updates the known account equity from a balance / account event.
        /// Should be called whenever the account balance changes (fills, fees, etc.).
        /// </summary>
        /// <param name="currentEquity">Current account equity in USD.</param>
        public void UpdateEquity(double currentEquity)
        {
            _currentEquity = currentEquity;

            if (currentEquity > _accountHighEquity)
                _accountHighEquity = currentEquity;

            CheckCircuitBreakers();
        }

        // ── External CB triggers (called by infrastructure monitors) ─────────────────

        /// <summary>
        /// Circuit Breaker 5 — DOM / connection data gap.
        /// Fires when no Level 2 / DOM data has been received for at least 30 seconds.
        /// Triggers an immediate emergency close of all positions.
        /// </summary>
        public void TriggerCB5_ConnectionLoss()
        {
            _logger.Critical(
                "CB5 fired — No DOM data for 30 s. " +
                "Connection loss detected. Initiating emergency close of all positions.");

            FireEmergencyShutdown("CB5_ConnectionLoss");
        }

        /// <summary>
        /// Circuit Breaker 6 — Volatility spike.
        /// Fires when realised or implied volatility exceeds the configured spike threshold.
        /// Pauses new entries for 15 minutes; existing positions are left to their stops.
        /// </summary>
        public void TriggerCB6_HighVolatility()
        {
            _logger.Warn(
                "CB6 fired — Volatility spike detected. " +
                "Pausing new entries for 15 minutes.");

            _stateMachine.SetHighVolatilityPause();
        }

        /// <summary>
        /// Circuit Breaker 7 — Scheduled or unscheduled news event.
        /// Immediately pauses entry logic; open positions are managed by existing stops.
        /// </summary>
        public void TriggerCB7_NewsEvent()
        {
            _logger.Warn(
                "CB7 fired — News event detected. Transitioning to PAUSED_NEWS state.");

            _stateMachine.ForceTransition(StrategyState.PausedNews, "Forced transition");
        }

        // ── Session lifecycle ────────────────────────────────────────────────────────

        /// <summary>
        /// Resets all daily counters at the start of a new trading session.
        /// The all-time account high equity (<c>_accountHighEquity</c>) is intentionally
        /// preserved across sessions because the Lucid trailing DD is account-lifetime.
        /// </summary>
        public void OnSessionReset()
        {
            // Archive best-day record before wiping today's figure.
            if (_dailyRealizedPnL > _dailyBestProfitDay)
                _dailyBestProfitDay = _dailyRealizedPnL;

            _totalCumulativeProfit += _dailyRealizedPnL;

            double winRate = _dailyTradeCount > 0
                ? (double)_dailyWinners / _dailyTradeCount * 100.0
                : 0.0;

            _logger.Info(
                $"═══ SESSION RESET — Daily summary ═══ | " +
                $"Realized PnL: {_dailyRealizedPnL:F2} | " +
                $"Trades: {_dailyTradeCount} (W:{_dailyWinners} / L:{_dailyLosers}) | " +
                $"Win rate: {winRate:F1}% | " +
                $"Session high: {_dailyHighEquity:F2} | " +
                $"Total cumulative: {_totalCumulativeProfit:F2} | " +
                $"Best single day: {_dailyBestProfitDay:F2} | " +
                $"DDBuffer: {DDBuffer:F2} | " +
                $"TrailingDDFloor: {TrailingDDFloor:F2}");

            // Reset all daily counters.
            _dailyRealizedPnL   = 0;
            _dailyUnrealizedPnL = 0;
            _dailyTradeCount    = 0;
            _dailyWinners       = 0;
            _dailyLosers        = 0;
            _dailyHighEquity    = 0;
            _consecutiveLosers  = 0;

            // Reset rapid-loss window.
            _profitInLastWindow = 0;
            _windowStart        = DateTime.UtcNow;

            // Allow trading again on the new day.
            // (A human restart can override this if they choose not to re-enable trading.)
            _emergencyShutdown = false;

            _sessionStart = DateTime.UtcNow;
        }

        // ══════════════════════════════════════════════════════════════════════════════
        // Computed properties
        // ══════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Combined daily realized + unrealized P&amp;L.
        /// Used as the primary measure for CB1 (daily loss limit).
        /// </summary>
        public double TotalDailyExposure => _dailyRealizedPnL + _dailyUnrealizedPnL;

        /// <summary>
        /// Dollar distance between current equity and the Lucid trailing DD floor.
        /// A positive value means the account is safe; zero or negative means the
        /// floor has been breached and CB9 should fire.
        /// </summary>
        public double DDBuffer => _currentEquity - TrailingDDFloor;

        /// <summary>
        /// Absolute equity level that must never be touched (Lucid trailing DD floor).
        /// Rises with the account high-water mark but never falls.
        /// </summary>
        public double TrailingDDFloor => _accountHighEquity - _lucidTrailingDD;

        /// <summary>Whether the emergency-shutdown flag is currently active.</summary>
        public bool IsEmergencyShutdown => _emergencyShutdown;

        /// <summary>Total number of completed trades in the current session.</summary>
        public int DailyTradeCount => _dailyTradeCount;

        /// <summary>Number of winning trades in the current session.</summary>
        public int DailyWinners => _dailyWinners;

        /// <summary>Number of losing trades in the current session.</summary>
        public int DailyLosers => _dailyLosers;

        /// <summary>
        /// Ratio of the best single-day profit to total cumulative profit expressed as
        /// a percentage. Used for Lucid consistency rule compliance monitoring.
        /// Returns 0 when no cumulative profit has been recorded yet.
        /// </summary>
        public double ConsistencyPercentage =>
            _totalCumulativeProfit > 0
                ? _dailyBestProfitDay / _totalCumulativeProfit * 100.0
                : 0.0;

        /// <summary>
        /// Returns <see langword="true"/> if the cooling-off period following the most
        /// recent losing trade has not yet expired.
        /// </summary>
        public bool IsLastLossTooRecent()
        {
            if (_lastLossTime == DateTime.MinValue)
                return false;

            return (DateTime.UtcNow - _lastLossTime).TotalMinutes
                   < StrategyParameters.COOLING_OFF_MINUTES;
        }

        /// <summary>
        /// Determines if the strategy is currently permitted to submit new entries
        /// based on all active risk limits, cooling off timers, and circuit breakers.
        /// </summary>
        /// <returns><see langword="true"/> if allowed; otherwise <see langword="false"/>.</returns>
        public bool IsAllowedToTrade()
        {
            if (_emergencyShutdown)
                return false;

            if (!_stateMachine.IsConsecutiveLossPauseExpired())
                return false;

            if (!_stateMachine.IsRapidLossPauseExpired())
                return false;

            if (IsLastLossTooRecent())
                return false;

            return true;
        }

        /// <summary>
        /// Builds a formatted multi-line status string suitable for display in a UI panel.
        /// </summary>
        /// <returns>Human-readable risk status string.</returns>
        public string GetRiskStatusSummary()
        {
            double winRate = _dailyTradeCount > 0
                ? (double)_dailyWinners / _dailyTradeCount * 100.0
                : 0.0;

            return
                "┌─ RISK STATUS ───────────────────────────────┐\n" +
                $"│ Daily Realized PnL   : {_dailyRealizedPnL,9:F2} USD          │\n" +
                $"│ Daily Unrealized PnL : {_dailyUnrealizedPnL,9:F2} USD          │\n" +
                $"│ Total Daily Exposure : {TotalDailyExposure,9:F2} USD          │\n" +
                $"│ Daily Loss Limit     : {-_dailyLossLimit,9:F2} USD          │\n" +
                "├─────────────────────────────────────────────┤\n" +
                $"│ DD Buffer            : {DDBuffer,9:F2} USD          │\n" +
                $"│ Trailing DD Floor    : {TrailingDDFloor,9:F2} USD          │\n" +
                $"│ Account High Equity  : {_accountHighEquity,9:F2} USD          │\n" +
                "├─────────────────────────────────────────────┤\n" +
                $"│ Trades Today         : {_dailyTradeCount,9}              │\n" +
                $"│ Winners / Losers     : {_dailyWinners,4} / {_dailyLosers,-4}                │\n" +
                $"│ Win Rate             : {winRate,8:F1}%              │\n" +
                $"│ Consecutive Losers   : {_consecutiveLosers,9}              │\n" +
                "├─────────────────────────────────────────────┤\n" +
                $"│ Cumulative Profit    : {_totalCumulativeProfit,9:F2} USD          │\n" +
                $"│ Best Day Profit      : {_dailyBestProfitDay,9:F2} USD          │\n" +
                $"│ Consistency %        : {ConsistencyPercentage,8:F1}%              │\n" +
                $"│ Emergency Shutdown   : {(_emergencyShutdown ? "YES ⚠" : "No  "),9}              │\n" +
                "└─────────────────────────────────────────────┘";
        }

        // ══════════════════════════════════════════════════════════════════════════════
        // Private — Circuit Breaker evaluation loop
        // ══════════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Central evaluation loop — called after every trade completion and on every
        /// unrealized P&amp;L update. Each CB is evaluated independently; multiple CBs can
        /// fire in the same sweep (the most severe takes precedence via state machine).
        /// </summary>
        private void CheckCircuitBreakers()
        {
            // Guard: if already shut down nothing further to check.
            if (_emergencyShutdown)
                return;

            // ── CB1 : Hard daily loss limit ──────────────────────────────────────────
            if (TotalDailyExposure <= -_dailyLossLimit)
            {
                TriggerCB1();
                return; // nothing else matters after emergency shutdown
            }

            // ── Soft warning daily loss ──────────────────────────────────────────────
            if (TotalDailyExposure <= -_dailyLossWarning && _onCautiousMode != null)
            {
                _logger.Warn(
                    $"Daily loss warning level hit: {TotalDailyExposure:F2} " +
                    $"(warning: {-_dailyLossWarning:F2} / hard limit: {-_dailyLossLimit:F2})");
                _onCautiousMode.Invoke();
            }

            // ── CB2 : Consecutive losers ─────────────────────────────────────────────
            if (_consecutiveLosers >= CONSECUTIVE_LOSS_LIMIT)
                TriggerCB2();

            // ── CB3 : Single-trade max loss ──────────────────────────────────────────
            if (_lastTradeResult <= -CB3_MAX_SINGLE_LOSS)
                TriggerCB3();

            // ── CB4 : Rapid loss in rolling window ───────────────────────────────────
            if (_profitInLastWindow <= -CB4_RAPID_LOSS)
                TriggerCB4();

            // ── CB9 before CB8 (emergency first, then conservative) ──────────────────
            if (DDBuffer < DD_BUFFER_EMERGENCY)
            {
                TriggerCB9();
                return;
            }

            // ── CB8 : Conservative DD buffer warning ─────────────────────────────────
            if (DDBuffer < DD_BUFFER_CONSERVATIVE)
                TriggerCB8();
        }

        // ── Individual CB trigger methods ────────────────────────────────────────────

        /// <summary>CB1 — Hard daily loss limit reached. Non-bypassable emergency shutdown.</summary>
        private void TriggerCB1()
        {
            _logger.Critical(
                $"CB1 FIRED — Daily loss limit breached! " +
                $"TotalDailyExposure: {TotalDailyExposure:F2} USD | " +
                $"Limit: {-_dailyLossLimit:F2} USD. " +
                "Initiating immediate emergency shutdown.");

            FireEmergencyShutdown("CB1_DailyLossLimit");
        }

        /// <summary>CB2 — Consecutive loss streak. Pauses new entries until the streak is reviewed.</summary>
        private void TriggerCB2()
        {
            _logger.Warn(
                $"CB2 fired — {_consecutiveLosers} consecutive losing trades " +
                $"(limit: {CONSECUTIVE_LOSS_LIMIT}). " +
                "Setting consecutive-loss pause. No new entries until cool-off expires.");

            _stateMachine.SetConsecutiveLossPause();
        }

        /// <summary>
        /// CB3 — Single-trade loss exceeded the maximum allowed per-trade risk.
        /// Sets a cooling-off period to allow manual review before the next entry.
        /// </summary>
        private void TriggerCB3()
        {
            _logger.Warn(
                $"CB3 fired — Single trade loss of {_lastTradeResult:F2} USD " +
                $"exceeds CB3 threshold of ${CB3_MAX_SINGLE_LOSS:F2}. " +
                "Review position sizing and stop placement before next entry. " +
                "Setting COOLING_OFF state.");

            _stateMachine.ForceTransition(StrategyState.CoolingOff, "Forced transition");
        }

        /// <summary>
        /// CB4 — Rapid loss pace: the rolling 20-minute window has accumulated losses
        /// beyond the acceptable threshold.
        /// </summary>
        private void TriggerCB4()
        {
            _logger.Warn(
                $"CB4 fired — Rapid loss pace detected: {_profitInLastWindow:F2} USD " +
                $"lost in the last {RAPID_LOSS_WINDOW_MINUTES:F0} minutes " +
                $"(threshold: {-CB4_RAPID_LOSS:F2} USD). Setting rapid-loss pause.");

            _stateMachine.SetRapidLossPause();

            // Reset window so CB4 does not fire repeatedly on the same loss cluster.
            _profitInLastWindow = 0;
            _windowStart        = DateTime.UtcNow;
        }

        /// <summary>CB8 — DD buffer critically low; switch to conservative position sizing.</summary>
        private void TriggerCB8()
        {
            _logger.Warn(
                $"CB8 fired — DDBuffer critical: {DDBuffer:F2} USD remaining " +
                $"(conservative threshold: {DD_BUFFER_CONSERVATIVE:F2} USD). " +
                "Switching to CONSERVATIVE mode — reduced sizing applies.");

            _stateMachine.ForceTransition(StrategyState.Conservative, "Forced transition");
        }

        /// <summary>CB9 — DD buffer at emergency level; immediate close of all positions.</summary>
        private void TriggerCB9()
        {
            _logger.Critical(
                $"CB9 FIRED — DDBuffer emergency: {DDBuffer:F2} USD. " +
                $"Trailing DD floor: {TrailingDDFloor:F2} USD. " +
                "Emergency close of all positions initiated NOW.");

            FireEmergencyShutdown("CB9_TrailingDDEmergency");
        }

        // ── Shared emergency-shutdown helper ─────────────────────────────────────────

        /// <summary>
        /// Sets the emergency flag and invokes the registered shutdown callback.
        /// Idempotent — safe to call multiple times; only the first call fires the callback.
        /// </summary>
        /// <param name="reason">Short label used in logging to identify the originating CB.</param>
        private void FireEmergencyShutdown(string reason)
        {
            if (_emergencyShutdown)
            {
                _logger.Warn(
                    $"Emergency already active — ignoring duplicate trigger from {reason}.");
                return;
            }

            _emergencyShutdown = true;

            _logger.Critical(
                $"EMERGENCY SHUTDOWN activated by {reason}. " +
                "All trading halted. Manual intervention required.");

            try
            {
                _onEmergencyShutdown?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.Critical(
                    $"Exception in emergency shutdown callback [{reason}]: {ex.Message}. " +
                    "Positions may still be open — check broker immediately!");
            }
        }
    }
}
