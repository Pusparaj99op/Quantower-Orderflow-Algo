#nullable enable

using System;
using System.Collections.Generic;

namespace LucidGoldFlowScalper
{
    // ─────────────────────────────────────────────────────────────────────────────
    //  Enumerations referenced by TradingStateMachine
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// All discrete states the strategy finite-state machine can occupy.
    /// </summary>


    /// <summary>
    /// Trading session kill zones recognised by the strategy.
    /// </summary>


    // ─────────────────────────────────────────────────────────────────────────────
    //  TradingStateMachine
    // ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Global finite-state machine (FSM) that controls all strategy states and
    /// kill-zone scheduling for the <c>LucidGoldFlowScalper</c> strategy.
    ///
    /// <para>
    /// <b>Thread safety:</b> All public methods are intended to be called exclusively
    /// from the Quantower strategy event thread.  No internal locking is applied.
    /// </para>
    ///
    /// <para>
    /// <b>Transitions:</b> Every state change is logged via <see cref="StrategyLogger"/>.
    /// Invalid transitions are rejected and logged as warnings.
    /// Emergency force-transitions are logged at the Critical level.
    /// </para>
    ///
    /// <para>
    /// <b>Kill zones</b> are expressed in US Eastern Time (ET) and follow the
    /// CME Gold / COMEX session structure:
    /// <list type="bullet">
    ///   <item>London  02:00 – 05:00 ET</item>
    ///   <item>NY Open 08:30 – 11:00 ET</item>
    ///   <item>NY PM   13:30 – 15:30 ET</item>
    /// </list>
    /// </para>
    /// </summary>
    public sealed class TradingStateMachine
    {
        // ── Dependencies ──────────────────────────────────────────────────────────

        private readonly StrategyLogger _logger;

        // ── FSM State ─────────────────────────────────────────────────────────────

        private StrategyState _currentState         = StrategyState.Initializing;
        private StrategyState _previousState        = StrategyState.Initializing;
        private DateTime      _stateEnteredAt       = DateTime.UtcNow;
        private string        _lastTransitionReason = string.Empty;

        // ── Kill-zone time-zone ───────────────────────────────────────────────────

        /// <summary>
        /// Eastern Time zone used for all kill-zone and session calculations.
        /// On Linux hosts the IANA id "America/New_York" is accepted by
        /// <see cref="TimeZoneInfo.FindSystemTimeZoneById"/> via ICU; on Windows the
        /// Windows registry id "Eastern Standard Time" is used.
        /// </summary>
        private static readonly TimeZoneInfo _easternTZ =
            TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        // ── Kill-zone enable flags (injected) ─────────────────────────────────────

        private readonly bool _enableLondon;
        private readonly bool _enableNY;
        private readonly bool _enablePM;
        private readonly bool _allowOutsideKillZones;

        // ── Pause / cool-off timers ───────────────────────────────────────────────

        private DateTime _coolingOffExpiry        = DateTime.MinValue;
        private DateTime _newsResumeAt            = DateTime.MinValue;
        private DateTime _highVolResumeAt         = DateTime.MinValue;
        private DateTime _consecutiveLossResumeAt = DateTime.MinValue;
        private DateTime _rapidLossResumeAt       = DateTime.MinValue;

        // ── Public read-only properties ───────────────────────────────────────────

        /// <summary>The state the FSM is currently in.</summary>
        public StrategyState CurrentState => _currentState;

        /// <summary>The state the FSM occupied immediately before the last transition.</summary>
        public StrategyState PreviousState => _previousState;

        /// <summary>UTC timestamp at which the FSM entered <see cref="CurrentState"/>.</summary>
        public DateTime StateEnteredAt => _stateEnteredAt;

        /// <summary>Human-readable reason supplied for the most recent transition.</summary>
        public string LastTransitionReason => _lastTransitionReason;

        // ─────────────────────────────────────────────────────────────────────────
        //  Construction
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Initialises a new <see cref="TradingStateMachine"/>.
        /// </summary>
        /// <param name="logger">Strategy logger used for state-change audit trail.</param>
        /// <param name="enableLondon">
        ///   <see langword="true"/> to activate the London kill zone (02:00–05:00 ET).
        /// </param>
        /// <param name="enableNY">
        ///   <see langword="true"/> to activate the NY Open kill zone (08:30–11:00 ET).
        /// </param>
        /// <param name="enablePM">
        ///   <see langword="true"/> to activate the NY PM kill zone (13:30–15:30 ET).
        /// </param>
        /// <param name="allowOutsideKillZones">
        ///   When <see langword="true"/> the strategy may trade outside all kill zones;
        ///   when <see langword="false"/> the FSM transitions to
        ///   <see cref="StrategyState.OutsideHours"/> when no kill zone is active.
        /// </param>
        public TradingStateMachine(
            StrategyLogger logger,
            bool enableLondon,
            bool enableNY,
            bool enablePM,
            bool allowOutsideKillZones)
        {
            _logger                = logger ?? throw new ArgumentNullException(nameof(logger));
            _enableLondon          = enableLondon;
            _enableNY              = enableNY;
            _enablePM              = enablePM;
            _allowOutsideKillZones = allowOutsideKillZones;
        }

        // ─────────────────────────────────────────────────────────────────────────
        //  Transition API
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Attempts a validated state transition.
        /// </summary>
        /// <param name="newState">The desired target state.</param>
        /// <param name="reason">Human-readable reason for the transition (logged).</param>
        /// <returns>
        ///   <see langword="true"/> if the transition was accepted and applied;
        ///   <see langword="false"/> if the transition was rejected as invalid.
        /// </returns>
        public bool TryTransition(StrategyState newState, string reason)
        {
            if (newState == _currentState)
                return true;

            if (!IsTransitionAllowed(_currentState, newState))
            {
                _logger.Warn($"Invalid transition {_currentState} -> {newState}: {reason}");
                return false;
            }

            var prev              = _currentState;
            _previousState        = prev;
            _currentState         = newState;
            _stateEnteredAt       = DateTime.UtcNow;
            _lastTransitionReason = reason;

            _logger.SetState(newState.ToString());
            _logger.Info(
                $"State transition: {prev} -> {newState}",
                new { reason, timestamp = DateTime.UtcNow });

            return true;
        }

        /// <summary>
        /// Forces an unconditional state transition bypassing all validation.
        /// Reserved for emergency and shutdown scenarios only.
        /// </summary>
        /// <param name="newState">The target state to force into.</param>
        /// <param name="reason">Reason logged at Critical level.</param>
        public void ForceTransition(StrategyState newState, string reason)
        {
            var prev              = _currentState;
            _previousState        = prev;
            _currentState         = newState;
            _stateEnteredAt       = DateTime.UtcNow;
            _lastTransitionReason = reason;

            _logger.SetState(newState.ToString());
            _logger.Critical($"FORCED state transition: {prev} -> {newState}: {reason}");
        }

        // ─────────────────────────────────────────────────────────────────────────
        //  Transition validation — Section 12 spec
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Determines whether a transition from <paramref name="from"/> to
        /// <paramref name="to"/> is permitted by the FSM specification (Section 12).
        /// </summary>
        /// <remarks>
        /// Allowed transitions:
        /// <list type="table">
        ///   <listheader><term>From</term><description>Allowed Targets</description></listheader>
        ///   <item><term>Initializing</term>  <description>Ready</description></item>
        ///   <item><term>Ready</term>         <description>InTrade, Cautious, Conservative, PausedNews, OutsideHours, CoolingOff</description></item>
        ///   <item><term>InTrade</term>       <description>CoolingOff, Ready</description></item>
        ///   <item><term>Cautious</term>      <description>Ready, Conservative, Shutdown</description></item>
        ///   <item><term>Conservative</term>  <description>Ready, Shutdown</description></item>
        ///   <item><term>CoolingOff</term>    <description>Ready</description></item>
        ///   <item><term>PausedNews</term>    <description>Ready</description></item>
        ///   <item><term>OutsideHours</term>  <description>Ready</description></item>
        ///   <item><term>Error</term>         <description>Ready (manual reset only)</description></item>
        ///   <item><term>ANY</term>           <description>Shutdown, Error (always allowed)</description></item>
        ///   <item><term>Shutdown</term>      <description>— (no further transitions)</description></item>
        /// </list>
        /// </remarks>
        /// <param name="from">Current state.</param>
        /// <param name="to">Target state.</param>
        /// <returns>
        ///   <see langword="true"/> when the transition is legal;
        ///   <see langword="false"/> otherwise.
        /// </returns>
        private bool IsTransitionAllowed(StrategyState from, StrategyState to)
        {
            // Universal exits — always permitted from any state.
            if (to == StrategyState.Shutdown || to == StrategyState.Error)
                return true;

            // Self-transition is always blocked to avoid spurious log entries.
            if (from == to)
                return false;

            switch (from)
            {
                case StrategyState.Initializing:
                    return to == StrategyState.Ready;

                case StrategyState.Ready:
                    return to == StrategyState.InTrade
                        || to == StrategyState.Cautious
                        || to == StrategyState.Conservative
                        || to == StrategyState.PausedNews
                        || to == StrategyState.OutsideHours
                        || to == StrategyState.CoolingOff;

                case StrategyState.InTrade:
                    return to == StrategyState.CoolingOff
                        || to == StrategyState.Ready;

                case StrategyState.Cautious:
                    return to == StrategyState.Ready
                        || to == StrategyState.Conservative
                        || to == StrategyState.Shutdown;

                case StrategyState.Conservative:
                    return to == StrategyState.Ready
                        || to == StrategyState.Shutdown;

                case StrategyState.CoolingOff:
                    return to == StrategyState.Ready;

                case StrategyState.PausedNews:
                    return to == StrategyState.Ready;

                case StrategyState.OutsideHours:
                    return to == StrategyState.Ready;

                case StrategyState.Error:
                    // Manual reset path only.
                    return to == StrategyState.Ready;

                case StrategyState.Shutdown:
                    // Terminal state — no further normal transitions.
                    return false;

                default:
                    _logger.Warn($"IsTransitionAllowed: unrecognised 'from' state {from}");
                    return false;
            }
        }

        // ─────────────────────────────────────────────────────────────────────────
        //  Kill-zone helpers
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Returns the <see cref="KillZone"/> that is currently active based on the
        /// real-time Eastern Time clock.
        /// </summary>
        /// <returns>
        ///   The active <see cref="KillZone"/>, or <see cref="KillZone.None"/> when
        ///   the current time does not fall inside any enabled session window.
        /// </returns>
        public KillZone GetCurrentKillZone()
        {
            var etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _easternTZ);
            return ClassifyKillZone(etNow);
        }

        /// <summary>
        /// Indicates whether the current time is inside any active kill zone.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when <see cref="GetCurrentKillZone"/> returns a
        ///   value other than <see cref="KillZone.None"/>.
        /// </returns>
        public bool IsInKillZone() => GetCurrentKillZone() != KillZone.None;

        /// <summary>
        /// Calculates the number of whole minutes remaining in the current kill zone.
        /// </summary>
        /// <returns>
        ///   Whole minutes until the current kill-zone window closes, or
        ///   <c>0</c> when no kill zone is active.
        /// </returns>
        public int MinutesRemainingInKillZone()
        {
            var etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _easternTZ);
            var kz    = ClassifyKillZone(etNow);

            if (kz == KillZone.None)
                return 0;

            var closeET   = GetKillZoneClose(kz, etNow);
            var remaining = closeET - etNow;
            return remaining.TotalMinutes <= 0 ? 0 : (int)Math.Floor(remaining.TotalMinutes);
        }

        /// <summary>
        /// Calculates the <see cref="TimeSpan"/> until the next enabled kill zone opens.
        /// </summary>
        /// <remarks>
        /// If the strategy is currently inside a kill zone this method returns the time
        /// until the <em>next</em> upcoming window (i.e. the current open window is
        /// skipped).  If no kill zones are enabled the method returns
        /// <see cref="TimeSpan.MaxValue"/>.
        /// </remarks>
        /// <returns>
        ///   A non-negative <see cref="TimeSpan"/> representing the wait until the next
        ///   kill zone opens, measured from the current UTC clock.
        /// </returns>
        public TimeSpan TimeUntilNextKillZone()
        {
            var etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _easternTZ);

            // All enabled windows for today.
            var windows = GetEnabledKillZoneWindows(etNow);

            if (windows.Count == 0)
                return TimeSpan.MaxValue;

            TimeSpan shortest = TimeSpan.MaxValue;

            foreach (var (open, _, _) in windows)
            {
                // Only consider windows that have not yet opened.
                if (etNow >= open)
                    continue;

                var wait = open - etNow;
                if (wait < shortest)
                    shortest = wait;
            }

            // All of today's windows are already past — look at tomorrow.
            if (shortest == TimeSpan.MaxValue)
            {
                var tomorrowDate    = etNow.Date.AddDays(1);
                var tomorrowWindows = GetEnabledKillZoneWindowsForDate(tomorrowDate);

                foreach (var (open, _, _) in tomorrowWindows)
                {
                    var wait = open - etNow;
                    if (wait < shortest)
                        shortest = wait;
                }
            }

            return shortest;
        }

        // ─────────────────────────────────────────────────────────────────────────
        //  Cooling-off timer
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Arms the cooling-off timer for the specified duration.
        /// Call this immediately before transitioning to
        /// <see cref="StrategyState.CoolingOff"/>.
        /// </summary>
        /// <param name="duration">How long the strategy should remain in cool-off.</param>
        public void SetCoolingOff(TimeSpan duration)
        {
            _coolingOffExpiry = DateTime.UtcNow + duration;
            _logger.Debug(
                $"CoolingOff timer armed: expires {_coolingOffExpiry:HH:mm:ss} UTC " +
                $"({duration.TotalMinutes:F1} min)");
        }

        /// <summary>
        /// Checks whether the cooling-off period has elapsed.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when <see cref="DateTime.UtcNow"/> is at or after
        ///   the expiry timestamp set by <see cref="SetCoolingOff"/>.
        /// </returns>
        public bool IsCoolingOffExpired() => DateTime.UtcNow >= _coolingOffExpiry;

        // ─────────────────────────────────────────────────────────────────────────
        //  News pause timer
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Arms the news-pause timer so that trading is suppressed for
        /// <paramref name="bufferMinutes"/> minutes from now.
        /// Typically called when a high-impact news event is imminent or just occurred.
        /// </summary>
        /// <param name="bufferMinutes">Number of minutes to pause around the news event.</param>
        public void SetNewsPause(int bufferMinutes)
        {
            _newsResumeAt = DateTime.UtcNow + TimeSpan.FromMinutes(bufferMinutes);
            _logger.Debug(
                $"NewsPause timer armed: resumes {_newsResumeAt:HH:mm:ss} UTC " +
                $"(buffer {bufferMinutes} min)");
        }

        /// <summary>
        /// Checks whether the news-pause window has expired.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when the news buffer has elapsed and normal
        ///   evaluation may resume.
        /// </returns>
        public bool IsNewsPauseExpired() => DateTime.UtcNow >= _newsResumeAt;

        // ─────────────────────────────────────────────────────────────────────────
        //  High-volatility pause timer
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Arms the high-volatility pause timer using the global parameter
        /// <see cref="StrategyParameters.HIGH_VOL_PAUSE_MINUTES"/>.
        /// Call this when realised volatility exceeds the configured spike threshold.
        /// </summary>
        public void SetHighVolatilityPause()
        {
            var duration     = TimeSpan.FromMinutes(StrategyParameters.HIGH_VOL_PAUSE_MINUTES);
            _highVolResumeAt = DateTime.UtcNow + duration;
            _logger.Debug(
                $"HighVol pause armed: resumes {_highVolResumeAt:HH:mm:ss} UTC " +
                $"({duration.TotalMinutes:F1} min)");
        }

        /// <summary>
        /// Checks whether the high-volatility pause has expired.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when the pause window has elapsed and the strategy
        ///   may resume monitoring volatility conditions.
        /// </returns>
        public bool IsHighVolatilityPauseExpired() => DateTime.UtcNow >= _highVolResumeAt;

        // ─────────────────────────────────────────────────────────────────────────
        //  Consecutive-loss pause timer
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Arms the consecutive-loss pause timer using the global parameter
        /// <see cref="StrategyParameters.CONSECUTIVE_LOSER_PAUSE_MINUTES"/>.
        /// Call this when the maximum consecutive-loser threshold is breached.
        /// </summary>
        public void SetConsecutiveLossPause()
        {
            var duration             = TimeSpan.FromMinutes(StrategyParameters.CONSECUTIVE_LOSER_PAUSE_MINUTES);
            _consecutiveLossResumeAt = DateTime.UtcNow + duration;
            _logger.Debug(
                $"ConsecutiveLoss pause armed: resumes {_consecutiveLossResumeAt:HH:mm:ss} UTC " +
                $"({duration.TotalMinutes:F1} min)");
        }

        /// <summary>
        /// Checks whether the consecutive-loss pause has expired.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when the pause window has elapsed and trading
        ///   may tentatively resume.
        /// </returns>
        public bool IsConsecutiveLossPauseExpired() => DateTime.UtcNow >= _consecutiveLossResumeAt;

        // ─────────────────────────────────────────────────────────────────────────
        //  Rapid-loss pause timer
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Arms a fixed 30-minute rapid-loss pause.
        /// Call this when the intra-day P&amp;L drawdown velocity exceeds the
        /// rapid-loss circuit-breaker threshold.
        /// </summary>
        public void SetRapidLossPause()
        {
            _rapidLossResumeAt = DateTime.UtcNow + TimeSpan.FromMinutes(30);
            _logger.Debug(
                $"RapidLoss pause armed: resumes {_rapidLossResumeAt:HH:mm:ss} UTC (30 min fixed)");
        }

        /// <summary>
        /// Checks whether the rapid-loss pause has expired.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when the 30-minute window has elapsed.
        /// </returns>
        public bool IsRapidLossPauseExpired() => DateTime.UtcNow >= _rapidLossResumeAt;

        // ─────────────────────────────────────────────────────────────────────────
        //  Session-boundary detectors
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Indicates whether the current ET time falls inside the CME Gold settlement
        /// pause window of 17:00 – 18:00 ET.
        /// During this window all new entries are suppressed regardless of signals.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when the current ET hour is 17
        ///   (i.e. 17:00:00 inclusive → 17:59:59 inclusive).
        /// </returns>
        public bool IsSessionSettlementWindow()
        {
            var etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _easternTZ);
            // 17:00:00 inclusive → 18:00:00 exclusive
            return etNow.Hour == 17;
        }

        /// <summary>
        /// Indicates whether the current ET time has reached or passed the daily
        /// force-flatten trigger at 16:45 ET (4:45 PM).
        /// When this returns <see langword="true"/> the orchestrator should close all
        /// open positions and block new entries for the remainder of the session.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when ET hour == 16 and ET minute &gt;= 45.
        /// </returns>
        public bool IsDailyFlattenTime()
        {
            var etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _easternTZ);
            return etNow.Hour == 16 && etNow.Minute >= 45;
        }

        /// <summary>
        /// Indicates whether the current ET time is the start of the new CME Globex
        /// session at 18:00 ET (6:00 PM), which acts as the nightly rollover boundary.
        /// The orchestrator should reset daily counters and P&amp;L trackers when this
        /// returns <see langword="true"/>.
        /// </summary>
        /// <returns>
        ///   <see langword="true"/> when ET hour == 18 and ET minute == 0.
        /// </returns>
        public bool IsNewSessionStart()
        {
            var etNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _easternTZ);
            return etNow.Hour == 18 && etNow.Minute == 0;
        }

        // ─────────────────────────────────────────────────────────────────────────
        //  Status summary (UI panel)
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Builds a compact one-line status string suitable for display in the
        /// Quantower strategy panel overlay.
        /// </summary>
        /// <returns>
        ///   A formatted string of the form:
        ///   <c>State: {state} | Kill Zone: {kz} | Remaining: {min}min | In state: {elapsed}s</c>
        /// </returns>
        public string GetStatusSummary()
        {
            var kz        = GetCurrentKillZone();
            var remaining = MinutesRemainingInKillZone();
            var elapsed   = (int)(DateTime.UtcNow - _stateEnteredAt).TotalSeconds;

            return $"State: {_currentState} | Kill Zone: {kz} | Remaining: {remaining}min | In state: {elapsed}s";
        }

        // ─────────────────────────────────────────────────────────────────────────
        //  Private helpers
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Classifies an Eastern Time <see cref="DateTime"/> into a
        /// <see cref="KillZone"/> by comparing it against the enabled session windows.
        /// </summary>
        /// <param name="etNow">Current time expressed in Eastern Time.</param>
        /// <returns>The active <see cref="KillZone"/> or <see cref="KillZone.None"/>.</returns>
        private KillZone ClassifyKillZone(DateTime etNow)
        {
            var tod = etNow.TimeOfDay;

            // London: 02:00 – 05:00 ET
            if (_enableLondon
                && tod >= TimeSpan.FromHours(2)
                && tod <  TimeSpan.FromHours(5))
            {
                return KillZone.London;
            }

            // NY Open: 08:30 – 11:00 ET
            if (_enableNY
                && tod >= new TimeSpan(8, 30, 0)
                && tod <  TimeSpan.FromHours(11))
            {
                return KillZone.NYOpen;
            }

            // NY PM: 13:30 – 15:30 ET
            if (_enablePM
                && tod >= new TimeSpan(13, 30, 0)
                && tod <  new TimeSpan(15, 30, 0))
            {
                return KillZone.NYPM;
            }

            return KillZone.None;
        }

        /// <summary>
        /// Returns the ET <see cref="DateTime"/> at which the specified
        /// <paramref name="kz"/> window closes on the same calendar date as
        /// <paramref name="etNow"/>.
        /// </summary>
        /// <param name="kz">The kill zone whose closing time is required.</param>
        /// <param name="etNow">Reference time (ET) used to anchor the date.</param>
        /// <returns>ET close <see cref="DateTime"/> for the requested window.</returns>
        /// <exception cref="ArgumentOutOfRangeException">
        ///   Thrown when <paramref name="kz"/> is <see cref="KillZone.None"/>.
        /// </exception>
        private static DateTime GetKillZoneClose(KillZone kz, DateTime etNow)
        {
            var date = etNow.Date;
            return kz switch
            {
                KillZone.London => date.AddHours(5),                    // 05:00 ET
                KillZone.NYOpen => date.AddHours(11),                   // 11:00 ET
                KillZone.NYPM   => date.Add(new TimeSpan(15, 30, 0)),   // 15:30 ET
                _               => throw new ArgumentOutOfRangeException(
                                       nameof(kz), kz,
                                       "Cannot get close time for KillZone.None")
            };
        }

        /// <summary>
        /// Builds the ordered list of <c>(open ET, close ET, KillZone)</c> tuples for
        /// all enabled kill zones anchored to the same calendar date as
        /// <paramref name="etNow"/>.
        /// </summary>
        /// <param name="etNow">Reference ET time whose date is used.</param>
        /// <returns>List of enabled windows sorted by open time ascending.</returns>
        private List<(DateTime Open, DateTime Close, KillZone Zone)> GetEnabledKillZoneWindows(DateTime etNow)
            => GetEnabledKillZoneWindowsForDate(etNow.Date);

        /// <summary>
        /// Builds the ordered list of <c>(open ET, close ET, KillZone)</c> tuples for
        /// all enabled kill zones on the given <paramref name="date"/>.
        /// </summary>
        /// <param name="date">Calendar date (ET) for which windows are computed.</param>
        /// <returns>List of enabled windows sorted by open time ascending.</returns>
        private List<(DateTime Open, DateTime Close, KillZone Zone)> GetEnabledKillZoneWindowsForDate(DateTime date)
        {
            var result = new List<(DateTime, DateTime, KillZone)>(3);

            if (_enableLondon)
                result.Add((date.AddHours(2), date.AddHours(5), KillZone.London));

            if (_enableNY)
                result.Add((date.Add(new TimeSpan(8, 30, 0)), date.AddHours(11), KillZone.NYOpen));

            if (_enablePM)
                result.Add((date.Add(new TimeSpan(13, 30, 0)), date.Add(new TimeSpan(15, 30, 0)), KillZone.NYPM));

            // Items are already ordered by open time (London < NYOpen < NYPM).
            return result;
        }
    }
}
