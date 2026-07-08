// =============================================================================
// LucidGoldFlowScalper — Strategy Parameters
// =============================================================================
// All strategy-wide constants live here.  No magic numbers elsewhere.
// Target framework : .NET 8
// SDK              : TradingPlatform.BusinessLayer
// =============================================================================

using System;
using System.Collections.Generic;

namespace LucidGoldFlowScalper
{
    // =========================================================================
    // StrategyParameters
    // =========================================================================

    /// <summary>
    /// Centralised, read-only repository of every constant used by the
    /// LucidGoldFlowScalper strategy.  All fields are <c>public const</c> so
    /// the compiler can inline them; changing a value here automatically
    /// propagates across the entire code-base.
    /// </summary>
    public static class StrategyParameters
    {
        public const int ABSORPTION_EXPIRY_SECONDS = 60;
        public const int NEAREST_WALL_TICK_RANGE = 20;

        public const int FAKE_WALL_SIGNAL_WINDOW_SECONDS = 5;

        public const double ICEBERG_VOLUME_TOLERANCE = 0.2;
        public const int CHOCH_EXPIRY_BARS = 5;

        public const int STOP_RUN_SCAN_DEPTH = 50;
        public const int BURST_WINDOW_SECONDS = 3;
        public const double DISPLACEMENT_RANGE_MULTIPLIER = 1.5;
        public const double DISPLACEMENT_CLOSE_FRACTION = 0.75;
        public const double AVG_RANGE_EMA_DECAY = 0.1;
        public const int PACE_WINDOW_SECONDS = 10;
        public const double PACE_EMA_ALPHA = 0.1;

        public const double EXHAUSTION_RANGE_FRACTION = 0.20;

        public const long EXHAUSTION_DELTA_THRESHOLD = 50;
        public const int ABSORPTION_TICKS_THRESHOLD = 2;
        public const double DELTA_ALIGNMENT_DIVISOR = 10.0;
        public const int DELTA_ALIGNMENT_MAX_SCORE = 20;
        public const int BURST_MIN_PRINTS = 10;

        // ---------------------------------------------------------------------
        // Version
        // ---------------------------------------------------------------------

        /// <summary>Semantic version of this strategy build.</summary>
        public const string VERSION = "1.0.0";

        // ---------------------------------------------------------------------
        // Instrument defaults
        // ---------------------------------------------------------------------

        /// <summary>Default instrument symbol used when none is configured.</summary>
        public const string DEFAULT_SYMBOL = "MGC";

        /// <summary>Minimum price increment for Micro Gold (MGC), in USD.</summary>
        public const double MGC_TICK_SIZE = 0.10;

        /// <summary>Dollar value of one MGC tick ($0.10 x 10 oz = $1.00).</summary>
        public const double MGC_TICK_VALUE = 1.00;

        /// <summary>Minimum price increment for full-size Gold (GC), in USD.</summary>
        public const double GC_TICK_SIZE = 0.10;

        /// <summary>Dollar value of one GC tick ($0.10 x 100 oz = $10.00).</summary>
        public const double GC_TICK_VALUE = 10.00;

        /// <summary>
        /// ATR threshold in ticks above which the GC session is considered
        /// high-volatility and may trigger circuit-breaker logic.
        /// </summary>
        public const int GC_ATR_THRESHOLD_TICKS = 800;

        /// <summary>
        /// Minimum visible order size (lots) on the GC DOM that classifies an
        /// order as institutional.
        /// </summary>
        public const int GC_DOM_INSTITUTIONAL_SIZE = 50;

        // ---------------------------------------------------------------------
        // Entry Logic
        // ---------------------------------------------------------------------

        /// <summary>Minimum composite signal score required to consider an entry.</summary>
        public const int MIN_SIGNAL_SCORE = 70;

        /// <summary>
        /// Score threshold used when the strategy is operating in cautious
        /// mode (e.g., after a recent loss).
        /// </summary>
        public const int CAUTIOUS_SIGNAL_SCORE = 80;

        /// <summary>Score above which the strategy treats a signal as critical / highest conviction.</summary>
        public const int CRITICAL_SCORE = 85;

        /// <summary>
        /// Reduced score threshold applied during low-volatility periods when
        /// the strategy may relax its entry filter.
        /// </summary>
        public const int RELAXED_SCORE = 60;

        /// <summary>DOM lot size that classifies an MGC order as "large".</summary>
        public const int LARGE_LOT_THRESHOLD_MGC = 50;

        /// <summary>DOM lot size that classifies a GC order as "large".</summary>
        public const int LARGE_LOT_THRESHOLD_GC = 20;

        /// <summary>Default number of contracts per entry order.</summary>
        public const int FIXED_CONTRACTS = 1;

        // ---------------------------------------------------------------------
        // Footprint
        // ---------------------------------------------------------------------

        /// <summary>
        /// Bid/ask delta ratio required at a price level for it to qualify as a
        /// footprint imbalance cell (e.g., 3.0 = 3x more volume on one side).
        /// </summary>
        public const double STACKED_IMBALANCE_RATIO = 3.0;

        /// <summary>Number of consecutive imbalance cells needed to form a stacked imbalance.</summary>
        public const int MIN_STACKED_LEVELS = 3;

        /// <summary>Standard-deviation multiplier used when detecting abnormal delta spikes.</summary>
        public const double DELTA_STDDEV_MULTIPLIER = 2.0;

        /// <summary>Number of historical bars retained for footprint-based calculations.</summary>
        public const int FOOTPRINT_HISTORY_BARS = 10;

        /// <summary>Rolling tick window used for micro-delta momentum tracking.</summary>
        public const int DELTA_MICRO_WINDOW = 50;

        /// <summary>Number of bars looked back when computing cumulative delta statistics.</summary>
        public const int DELTA_LOOKBACK_BARS = 20;

        // ---------------------------------------------------------------------
        // Tape Reading
        // ---------------------------------------------------------------------

        /// <summary>
        /// Minimum number of repeat prints at the same price x size to flag
        /// a potential iceberg order.
        /// </summary>
        public const int ICEBERG_MIN_REPEAT_PRINTS = 4;

        /// <summary>Number of recent tape prints scanned when detecting a stop-run pattern.</summary>
        public const int STOP_RUN_LOOKBACK_PRINTS = 20;

        /// <summary>Minimum number of prints that must arrive to constitute a momentum burst.</summary>
        public const int MOMENTUM_BURST_PRINTS = 5;

        /// <summary>Time window (seconds) within which the burst prints must occur.</summary>
        public const int MOMENTUM_BURST_SECONDS = 10;

        /// <summary>Multiplier applied to average pace to detect a tape pace spike.</summary>
        public const double PACE_SPIKE_MULTIPLIER = 3.0;

        /// <summary>Seconds to inhibit new entries after a pace spike fires.</summary>
        public const int PACE_INHIBIT_SECONDS = 60;

        /// <summary>Maximum capacity of the rolling recent-large-orders ring buffer.</summary>
        public const int RECENT_LARGE_ORDERS_CAPACITY = 20;

        /// <summary>Rolling window (prints) used for aggression-ratio calculations.</summary>
        public const int AGGRESSION_WINDOW_PRINTS = 200;

        // ---------------------------------------------------------------------
        // Swing Detection
        // ---------------------------------------------------------------------

        /// <summary>Fractal N parameter for the higher time-frame swing detection pass.</summary>
        public const int HTF_FRACTAL_N = 8;

        /// <summary>Fractal N parameter for the intermediate time-frame swing detection pass.</summary>
        public const int MID_FRACTAL_N = 5;

        /// <summary>Fractal N parameter for the entry time-frame swing detection pass.</summary>
        public const int ENTRY_FRACTAL_N = 3;

        /// <summary>Number of historical swing highs/lows kept in memory per direction.</summary>
        public const int SWING_HISTORY_COUNT = 10;

        // ---------------------------------------------------------------------
        // Liquidity / FVG / Order Blocks
        // ---------------------------------------------------------------------

        /// <summary>Maximum bar age of a Fair Value Gap before it is automatically invalidated.</summary>
        public const int FVG_MAX_AGE_BARS = 20;

        /// <summary>Maximum number of active FVGs tracked simultaneously.</summary>
        public const int FVG_MAX_ACTIVE = 10;

        /// <summary>Lower bound of the Optimal Trade Entry retracement zone (as a fraction of FVG range).</summary>
        public const double FVG_OTE_LOW = 0.50;

        /// <summary>Upper bound of the Optimal Trade Entry retracement zone (as a fraction of FVG range).</summary>
        public const double FVG_OTE_HIGH = 0.75;

        /// <summary>
        /// Number of ticks price must trade beyond a prior swing high/low to confirm
        /// a liquidity sweep.
        /// </summary>
        public const int LIQUIDITY_SWEEP_TICKS = 1;

        // ---------------------------------------------------------------------
        // DOM (Depth of Market)
        // ---------------------------------------------------------------------

        /// <summary>Bid/ask size ratio required to flag a DOM level as imbalanced.</summary>
        public const double DOM_IMBALANCE_RATIO = 3.0;

        /// <summary>Number of consecutive imbalanced DOM levels to form a stacked DOM imbalance.</summary>
        public const int DOM_STACKED_LEVELS = 3;

        /// <summary>Minimum visible size (contracts) for a DOM level to be called a "wall" on MGC.</summary>
        public const int DOM_WALL_SIZE_MGC = 200;

        /// <summary>Minimum visible size (contracts) for a DOM level to be called a "wall" on GC.</summary>
        public const int DOM_WALL_SIZE_GC = 50;

        /// <summary>Polling interval (milliseconds) for DOM snapshot refreshes.</summary>
        public const int DOM_REFRESH_MS = 100;

        /// <summary>Seconds after which a stale DOM snapshot is discarded.</summary>
        public const int DOM_TIMEOUT_SECONDS = 30;

        /// <summary>
        /// Time window (seconds) used to detect fake-wall behaviour - a large order
        /// that appears and disappears without being hit.
        /// </summary>
        public const int FAKE_WALL_DETECT_SECONDS = 5;

        /// <summary>Number of price levels captured on each side of the order book.</summary>
        public const int DOM_LEVELS = 20;

        // ---------------------------------------------------------------------
        // Volume Profile
        // ---------------------------------------------------------------------

        /// <summary>Fraction of total session volume that defines the Value Area (e.g., 0.70 = 70 %).</summary>
        public const double VALUE_AREA_PERCENT = 0.70;

        /// <summary>Maximum number of prior trading days used to build composite volume profiles.</summary>
        public const int PROFILE_MAX_DAYS = 3;

        // ---------------------------------------------------------------------
        // Risk
        // ---------------------------------------------------------------------

        /// <summary>Maximum allowable intraday loss (USD) before all trading is halted.</summary>
        public const double DAILY_LOSS_LIMIT = 100.0;

        /// <summary>Intraday loss level (USD) at which the strategy switches to warning mode.</summary>
        public const double DAILY_LOSS_WARNING = 70.0;

        /// <summary>Maximum trailing drawdown permitted by the Lucid prop-firm rules (USD).</summary>
        public const double LUCID_TRAILING_DD = 1500.0;

        /// <summary>Conservative drawdown buffer maintained above the Lucid trailing DD floor.</summary>
        public const double DD_BUFFER_CONSERVATIVE = 200.0;

        /// <summary>Emergency drawdown buffer - last line of defence before rule violation.</summary>
        public const double DD_BUFFER_EMERGENCY = 100.0;

        /// <summary>
        /// Fraction of the calculated position size actually used, providing an
        /// additional safety margin against slippage / calculation errors.
        /// </summary>
        public const double SAFETY_MARGIN = 0.90;

        // ---------------------------------------------------------------------
        // Targets
        // ---------------------------------------------------------------------

        /// <summary>Default profit target in ticks.</summary>
        public const int TARGET_TICKS = 100;

        /// <summary>Default initial stop-loss distance in ticks.</summary>
        public const int STOP_TICKS = 30;

        /// <summary>Number of ticks in profit at which the partial-profit / trailing stop is triggered.</summary>
        public const int PARTIAL_TRAIL_TRIGGER_TICKS = 60;

        /// <summary>
        /// Cumulative delta reversal threshold (delta units) that triggers an early
        /// exit from a winning trade.
        /// </summary>
        public const int EARLY_EXIT_DELTA_REVERSAL = 200;

        /// <summary>Ticks added / subtracted when adjusting the target around a DOM wall.</summary>
        public const int DOM_WALL_ADJUST_TICKS = 20;

        /// <summary>Ticks of clearance required above/below a DOM wall before setting target at the wall.</summary>
        public const int DOM_WALL_CLEAR_TICKS = 5;

        /// <summary>Floor for the dynamically adjusted profit target (ticks).</summary>
        public const int MIN_ADJUSTED_TARGET_TICKS = 60;

        /// <summary>
        /// If the target lands within this many ticks of a volume-profile level, the
        /// target is shifted to avoid the level.
        /// </summary>
        public const int VP_LEVEL_WARNING_TICKS = 15;

        // ---------------------------------------------------------------------
        // Timing
        // ---------------------------------------------------------------------

        /// <summary>Minutes to pause after any trade before new entries are permitted.</summary>
        public const int COOLING_OFF_MINUTES = 5;

        /// <summary>Buffer (minutes) around high-impact news events during which no entries are taken.</summary>
        public const int NEWS_BUFFER_MINUTES = 5;

        /// <summary>Hour (ET, 24 h) at which the regular trading session closes.</summary>
        public const int SESSION_CLOSE_HOUR_ET = 16;

        /// <summary>Minute (ET) at which the regular trading session closes.</summary>
        public const int SESSION_CLOSE_MINUTE_ET = 45;

        /// <summary>Hour (ET, 24 h) of the overnight rollover - strategy resumes after this.</summary>
        public const int SESSION_ROLLOVER_HOUR_ET = 18;

        /// <summary>Minimum number of bars that must load before the strategy starts trading.</summary>
        public const int WARMUP_BARS_REQUIRED = 3;

        /// <summary>
        /// Seconds allowed for a protective (stop / target) order to confirm before
        /// the strategy escalates to emergency flatten.
        /// </summary>
        public const int PROTECTIVE_ORDER_TIMEOUT_SECONDS = 2;

        /// <summary>Pause duration (seconds) imposed after a loss that triggers cooling-off mode.</summary>
        public const int COOLING_OFF_LOSS_SECONDS = 300;

        /// <summary>Rolling window (minutes) used to evaluate rapid-loss circuit breaker.</summary>
        public const int RAPID_LOSS_WINDOW_MINUTES = 20;

        /// <summary>Pause duration (minutes) after the consecutive-loser circuit breaker trips.</summary>
        public const int CONSECUTIVE_LOSER_PAUSE_MINUTES = 90;

        /// <summary>Pause duration (minutes) when a high-volatility circuit breaker fires.</summary>
        public const int HIGH_VOL_PAUSE_MINUTES = 15;

        // ---------------------------------------------------------------------
        // Circuit Breaker thresholds
        // ---------------------------------------------------------------------

        /// <summary>Maximum allowable single-trade loss (USD) - CB-3 circuit breaker.</summary>
        public const double CB3_MAX_SINGLE_LOSS = 50.0;

        /// <summary>Maximum allowable rapid cumulative loss within RAPID_LOSS_WINDOW_MINUTES - CB-4.</summary>
        public const double CB4_RAPID_LOSS = 50.0;

        /// <summary>
        /// Multiplier applied to baseline volatility; if exceeded, the CB-6
        /// high-volatility circuit breaker trips.
        /// </summary>
        public const double CB6_VOL_SPIKE_MULTIPLIER = 5.0;

        /// <summary>Number of consecutive losing trades that triggers the CB-5 pause.</summary>
        public const int CONSECUTIVE_LOSS_LIMIT = 3;

        // ---------------------------------------------------------------------
        // Kill zones (ET hours, 24 h format)
        // ---------------------------------------------------------------------

        /// <summary>London kill-zone start hour (ET, 24 h).</summary>
        public const int LONDON_START_HOUR = 2;

        /// <summary>London kill-zone start minute (ET).</summary>
        public const int LONDON_START_MIN = 0;

        /// <summary>London kill-zone end hour (ET, 24 h).</summary>
        public const int LONDON_END_HOUR = 5;

        /// <summary>London kill-zone end minute (ET).</summary>
        public const int LONDON_END_MIN = 0;

        /// <summary>New York open kill-zone start hour (ET, 24 h).</summary>
        public const int NYOPEN_START_HOUR = 8;

        /// <summary>New York open kill-zone start minute (ET).</summary>
        public const int NYOPEN_START_MIN = 30;

        /// <summary>New York open kill-zone end hour (ET, 24 h).</summary>
        public const int NYOPEN_END_HOUR = 11;

        /// <summary>New York open kill-zone end minute (ET).</summary>
        public const int NYOPEN_END_MIN = 0;

        /// <summary>
        /// Minutes to wait after the NY open before taking entries, allowing
        /// initial volatility to settle.
        /// </summary>
        public const int NYOPEN_VOLATILITY_WAIT_MINUTES = 20;

        /// <summary>New York PM session kill-zone start hour (ET, 24 h).</summary>
        public const int NYPM_START_HOUR = 13;

        /// <summary>New York PM session kill-zone start minute (ET).</summary>
        public const int NYPM_START_MIN = 30;

        /// <summary>New York PM session kill-zone end hour (ET, 24 h).</summary>
        public const int NYPM_END_HOUR = 15;

        /// <summary>New York PM session kill-zone end minute (ET).</summary>
        public const int NYPM_END_MIN = 30;

        // ---------------------------------------------------------------------
        // Lucid Compliance
        // ---------------------------------------------------------------------

        /// <summary>Maximum simultaneous open contracts allowed under Lucid prop-firm rules for MGC.</summary>
        public const int LUCID_MAX_CONTRACTS_MGC = 5;

        /// <summary>
        /// Lucid consistency rule: no single day may account for more than this
        /// percentage of total account profit (expressed as a whole number, e.g. 30 = 30 %).
        /// </summary>
        public const double LUCID_CONSISTENCY_RULE_PCT = 30.0;

        /// <summary>
        /// Scaling factor applied to position size when the consistency rule is
        /// approaching its threshold.
        /// </summary>
        public const double LUCID_CONSISTENCY_ADJUST_FACTOR = 0.90;

        // ---------------------------------------------------------------------
        // Trade Count
        // ---------------------------------------------------------------------

        /// <summary>Target minimum number of trades per calendar day.</summary>
        public const int MIN_TRADES_PER_DAY = 4;

        /// <summary>Hour (ET, 24 h) at which the prior-day trade-count review is performed.</summary>
        public const int TRADE_COUNT_CHECK_HOUR_ET = 4;

        // ---------------------------------------------------------------------
        // Logging
        // ---------------------------------------------------------------------

        /// <summary>Absolute path to the directory where strategy log files are written.</summary>
        public const string LOG_DIRECTORY = @"C:\QuantowerLogs";

        /// <summary>Filename prefix prepended to every log file.</summary>
        public const string LOG_FILE_PREFIX = "LucidGoldFlowScalper";
    }

    // =========================================================================
    // NewsEventCalendar
    // =========================================================================

    /// <summary>
    /// Provides a static calendar of recurring high-impact economic news events
    /// (expressed as UTC hour/minute pairs) and a helper method to determine
    /// whether the current moment falls inside a protected news window.
    /// </summary>
    /// <remarks>
    /// The windows represent the typical scheduled release time of each
    /// event.  Use <see cref="IsHighImpactWindow"/> with an appropriate buffer
    /// (usually <see cref="StrategyParameters.NEWS_BUFFER_MINUTES"/>) to block
    /// entries both before and after the release.
    ///
    /// <para>
    /// This is a best-effort static calendar based on recurring schedules.
    /// For mission-critical deployments, supplement with a live economic
    /// calendar feed.
    /// </para>
    /// </remarks>
    public static class NewsEventCalendar
    {
        /// <summary>
        /// UTC (hour, minute) pairs that mark the nominal release time of
        /// recurring high-impact economic events that can move gold markets.
        /// </summary>
        /// <remarks>
        /// <list type="bullet">
        ///   <item><description>(13, 30) - NFP / Initial Jobless Claims - 8:30 AM ET</description></item>
        ///   <item><description>(14, 0)  - ISM Manufacturing / Factory Orders - 9:00 AM ET</description></item>
        ///   <item><description>(18, 0)  - FOMC Rate Decision - 2:00 PM ET (common slot)</description></item>
        ///   <item><description>(18, 30) - FOMC Press Conference - 2:30 PM ET</description></item>
        ///   <item><description>(12, 30) - Retail Sales / CPI - 7:30 AM ET</description></item>
        ///   <item><description>(15, 0)  - EIA Petroleum Status Report - 10:00 AM ET (indirect gold driver)</description></item>
        /// </list>
        /// All times are UTC and assume US Eastern Standard Time offset (UTC-5).
        /// During US Daylight Saving Time (UTC-4) these times shift by +1 hour.
        /// </remarks>
        public static readonly HashSet<(int hour, int minute)> HighImpactUtcWindows =
            new HashSet<(int hour, int minute)>
            {
                (13, 30), // NFP / Initial Claims        - 8:30 AM ET = 13:30 UTC (EST)
                (14,  0), // ISM / Factory Orders        - 9:00 AM ET = 14:00 UTC (EST)
                (18,  0), // FOMC Decision (common)      - 2:00 PM ET = 18:00 UTC (EST)
                (18, 30), // FOMC Press Conference       - 2:30 PM ET = 18:30 UTC (EST)
                (12, 30), // Retail Sales / CPI          - 7:30 AM ET = 12:30 UTC (EST)
                (15,  0), // EIA Petroleum Status Report - 10:00 AM ET = 15:00 UTC (EST)
            };

        /// <summary>
        /// Determines whether <paramref name="utcNow"/> falls within
        /// <paramref name="bufferMinutes"/> of any entry in
        /// <see cref="HighImpactUtcWindows"/>, and only on weekdays.
        /// </summary>
        /// <param name="utcNow">
        /// The current UTC timestamp (must have DateTimeKind.Utc
        /// or DateTimeKind.Unspecified; the method does not
        /// perform time-zone conversion).
        /// </param>
        /// <param name="bufferMinutes">
        /// The guard window in minutes around each event time.  Entries are
        /// blocked from (eventTime - bufferMinutes) to
        /// (eventTime + bufferMinutes).
        /// </param>
        /// <returns>
        /// <see langword="true"/> if <paramref name="utcNow"/> is a weekday and
        /// within <paramref name="bufferMinutes"/> of any high-impact event
        /// window; otherwise <see langword="false"/>.
        /// </returns>
        /// <example>
        /// <code>
        /// bool blocked = NewsEventCalendar.IsHighImpactWindow(
        ///     DateTime.UtcNow,
        ///     StrategyParameters.NEWS_BUFFER_MINUTES);
        /// if (blocked) return; // skip entry
        /// </code>
        /// </example>
        public static bool IsHighImpactWindow(DateTime utcNow, int bufferMinutes)
        {
            // No news protection needed on weekends - futures are lightly traded
            // and major data releases do not fall on Saturday/Sunday.
            if (utcNow.DayOfWeek == DayOfWeek.Saturday ||
                utcNow.DayOfWeek == DayOfWeek.Sunday)
            {
                return false;
            }

            // Express the current time as total minutes since midnight UTC so we
            // can do simple integer arithmetic against event windows.
            int nowMinutes = utcNow.Hour * 60 + utcNow.Minute;

            foreach ((int hour, int minute) in HighImpactUtcWindows)
            {
                int eventMinutes = hour * 60 + minute;
                int delta = Math.Abs(nowMinutes - eventMinutes);

                if (delta <= bufferMinutes)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
