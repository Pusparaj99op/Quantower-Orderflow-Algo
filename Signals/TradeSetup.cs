#nullable enable

// ─────────────────────────────────────────────────────────────────────────────
//  LucidGoldFlowScalper — TradeSetup.cs
//  Composite signal record and supporting trade/market-structure data types.
//  Pure data model — no SDK references.
//  Target Framework : .NET 8
//  Namespace        : LucidGoldFlowScalper
// ─────────────────────────────────────────────────────────────────────────────

using System;
using System.Collections.Generic;

namespace LucidGoldFlowScalper
{
    // ═══════════════════════════════════════════════════════════════════════════
    //  COMPOSITE SIGNAL
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// The unified, aggregated signal produced by <c>SignalAggregator</c> on every
    /// evaluation cycle. Combines scores from all five analysis engines into a single
    /// actionable trade directive.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The <see cref="RawScore"/> is the arithmetic sum of scores returned by each
    /// engine (Delta, Footprint, Tape, Structure, Liquidity, DOM, VolumeProfile).
    /// The <see cref="AdjustedScore"/> applies contextual multipliers for kill-zone
    /// alignment, HTF bias confluence, and active volatility filters.
    /// </para>
    /// <para>
    /// A <see cref="CompositeSignal"/> with <see cref="TradeDirection.Neutral"/> or
    /// <see cref="AdjustedScore"/> below the configured threshold must not result in
    /// order submission. Use the <see cref="Neutral"/> singleton in those cases.
    /// </para>
    /// </remarks>
    public sealed record CompositeSignal
    {
        /// <summary>
        /// The net directional bias of the composite signal.
        /// Only <see cref="TradeDirection.Long"/> and <see cref="TradeDirection.Short"/>
        /// may produce trade entries; <see cref="TradeDirection.Neutral"/> signals must
        /// be discarded without order submission.
        /// </summary>
        public required TradeDirection Direction { get; init; }

        /// <summary>
        /// Arithmetic sum of all engine scores before contextual adjustments.
        /// Maximum theoretical value is 100+ (Delta 0-100 confidence multiplied,
        /// Footprint 0-25, Tape 0-25, Structure 0-20, Liquidity 0-30, DOM 0-25,
        /// VolumeProfile -10 to +20).
        /// </summary>
        public required int RawScore { get; init; }

        /// <summary>
        /// Score after kill-zone multiplier, HTF-alignment bonus, and news/volatility
        /// penalty adjustments have been applied. This is the value compared against
        /// the configured minimum entry threshold (default 70).
        /// </summary>
        public required int AdjustedScore { get; init; }

        /// <summary>
        /// Human-readable summary of the primary reasons this signal was generated.
        /// Used in strategy logging and the Quantower strategy panel status line.
        /// Example: "LQ Sweep + FVG Entry + Stacked Bid Imbalance | NYOpen KZ | Bullish HTF"
        /// </summary>
        public required string Reason { get; init; }

        /// <summary>
        /// Calculated limit order entry price. For long signals, this is typically
        /// the FVG midpoint or Order Block zone high. For short signals, the FVG
        /// midpoint or OB zone low.
        /// </summary>
        public required double EntryPrice { get; init; }

        /// <summary>
        /// Initial protective stop-loss price. Placed below the liquidity sweep low
        /// (for longs) or above the sweep high (for shorts) plus a configurable
        /// buffer in ticks.
        /// </summary>
        public required double StopLossPrice { get; init; }

        /// <summary>
        /// Initial take-profit target price, calculated from the risk/reward ratio
        /// applied to the distance between <see cref="EntryPrice"/> and
        /// <see cref="StopLossPrice"/> (minimum 1:2 R:R enforced by the strategy).
        /// </summary>
        public required double TakeProfitPrice { get; init; }

        /// <summary>
        /// UTC timestamp at which this signal was evaluated and scored.
        /// Used for signal expiry logic — signals older than the configurable expiry
        /// window (default 30 seconds) are discarded without order submission.
        /// </summary>
        public required DateTime Timestamp { get; init; }

        /// <summary>
        /// Per-engine score breakdown for diagnostic logging and parameter tuning.
        /// Keys are engine names (e.g. "Delta", "Footprint", "Tape", "Structure",
        /// "Liquidity", "DOM", "VolumeProfile"); values are the integer scores
        /// contributed by each engine before adjustment.
        /// </summary>
        public required Dictionary<string, int> Components { get; init; }

        /// <summary>
        /// The kill zone active at signal evaluation time. Signals generated outside
        /// a defined kill zone receive a score penalty and are typically below the
        /// entry threshold unless <c>AllowTradesOutsideKillZone</c> is enabled.
        /// </summary>
        public required KillZone ActiveKillZone { get; init; }

        /// <summary>
        /// A snapshot of the <see cref="DOMSignal"/> that contributed to this composite.
        /// Preserved for post-trade analysis and real-time display on the strategy panel.
        /// Default-initialised (all fields false/zero) when DOM data was stale or absent.
        /// </summary>
        public DOMSignal DOMContext { get; init; }

        /// <summary>
        /// A snapshot of the <see cref="VolumeProfileSignal"/> that contributed to this
        /// composite. Preserved for post-trade analysis and reference-level display.
        /// Default-initialised when the volume profile engine has not yet completed
        /// its initial warm-up period.
        /// </summary>
        public VolumeProfileSignal VPContext { get; init; }

        /// <summary>
        /// A pre-constructed neutral signal instance representing "no actionable edge".
        /// Return this from aggregator methods instead of <see langword="null"/> to
        /// avoid null-reference handling throughout the strategy pipeline.
        /// </summary>
        public static readonly CompositeSignal Neutral = new()
        {
            Direction       = TradeDirection.Neutral,
            RawScore        = 0,
            AdjustedScore   = 0,
            Reason          = "No signal",
            EntryPrice      = 0,
            StopLossPrice   = 0,
            TakeProfitPrice = 0,
            Timestamp       = DateTime.UtcNow,
            Components      = new Dictionary<string, int>(),
            ActiveKillZone  = KillZone.None
        };
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  TAPE / TIME-AND-SALES TYPES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Represents a single large-lot tape print captured by the time-and-sales
    /// reader when volume exceeds the configurable "large print" threshold.
    /// </summary>
    /// <remarks>
    /// Large prints are stored in a rolling ring buffer within the tape-reading
    /// sub-system. Clusters of large prints at the same price level over a short
    /// interval are the primary signal used for iceberg and institutional aggression
    /// detection.
    /// </remarks>
    public readonly struct LargePrint
    {
        /// <summary>
        /// The execution price of the large-lot trade as reported by the exchange feed.
        /// </summary>
        public double Price { get; init; }

        /// <summary>
        /// The executed volume (number of contracts or lots) of this single print.
        /// </summary>
        public double Volume { get; init; }

        /// <summary>
        /// Whether the aggressor on this print was a buyer (hitting the offer) or
        /// a seller (hitting the bid). Derived from the tick-rule or exchange-flagged
        /// aggressor side where available.
        /// </summary>
        public TradeDirection Direction { get; init; }

        /// <summary>
        /// UTC timestamp at which this print was received from the exchange feed.
        /// Used to cluster prints within the configurable detection window (default 2s).
        /// </summary>
        public DateTime Timestamp { get; init; }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  FOOTPRINT TYPES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Stores the bid and ask volume traded at a single price tick within a footprint bar.
    /// Used internally by the <c>OrderFlowEngine</c> footprint matrix.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="BidVolume"/> is the total volume of sell-aggressed (bid-hit) trades
    /// at this price level within the bar. <see cref="AskVolume"/> is the total volume
    /// of buy-aggressed (ask-lifted) trades at the same price level.
    /// </para>
    /// <para>
    /// This is a <see langword="struct"/> (not <see langword="readonly"/>) to allow
    /// in-place accumulation within the footprint matrix dictionary without boxing.
    /// </para>
    /// </remarks>
    public struct FootprintCell
    {
        /// <summary>
        /// Total volume of sell-aggressed (bid-hit) trades at this price level
        /// within the current bar.
        /// </summary>
        public double BidVolume;

        /// <summary>
        /// Total volume of buy-aggressed (ask-lifted) trades at this price level
        /// within the current bar.
        /// </summary>
        public double AskVolume;

        /// <summary>
        /// Net delta at this price level: positive values indicate net buying pressure;
        /// negative values indicate net selling pressure.
        /// Computed as <see cref="AskVolume"/> minus <see cref="BidVolume"/>.
        /// </summary>
        public readonly double Delta => AskVolume - BidVolume;

        /// <summary>
        /// Total two-sided volume traded at this price level regardless of aggressor side.
        /// Computed as <see cref="BidVolume"/> plus <see cref="AskVolume"/>.
        /// </summary>
        public readonly double TotalVolume => BidVolume + AskVolume;
    }


    // NOTE: DOMLevel struct is defined in Engines/DOMAnalysisEngine.cs.
    // It is shared across the namespace — do NOT redefine here.

    // ═══════════════════════════════════════════════════════════════════════════
    //  MARKET STRUCTURE TYPES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Represents a confirmed swing high or swing low identified by the
    /// <c>MarketStructureEngine</c> on the lower-time-frame chart.
    /// </summary>
    /// <remarks>
    /// Swing points are stored in a bounded FIFO collection. They serve as the
    /// reference liquidity pools for sweep detection, BOS/MSS/CHOCH classification,
    /// and stop-loss placement beneath the most recent sweep low (or above the
    /// sweep high for shorts).
    /// </remarks>
    public sealed class SwingPoint
    {
        /// <summary>
        /// The price level of the swing high or swing low.
        /// </summary>
        public double Price { get; set; }

        /// <summary>
        /// Zero-based index of the bar on which this swing was confirmed.
        /// Confirmation requires a configurable number of lower bars (default 2)
        /// on each side of the pivot.
        /// </summary>
        public int BarIndex { get; set; }

        /// <summary>
        /// Total volume traded on the bar at which this swing was printed.
        /// Higher volume at a swing extreme increases its weight as a significant
        /// liquidity pool.
        /// </summary>
        public double Volume { get; set; }

        /// <summary>
        /// <see langword="true"/> when this point is a swing high (local price maximum);
        /// <see langword="false"/> when it is a swing low (local price minimum).
        /// </summary>
        public bool IsHigh { get; set; }

        /// <summary>
        /// <see langword="true"/> when price has traded through this swing level,
        /// consuming the resting stop orders (a "sweep" or "stop-hunt" event).
        /// Swept swing points remain in the collection for structural reference
        /// but are no longer candidates for active entry triggers.
        /// </summary>
        public bool Swept { get; set; }

        /// <summary>
        /// UTC timestamp at which the swing was confirmed (i.e., the close of the
        /// second bar following the pivot bar).
        /// </summary>
        public DateTime Timestamp { get; set; }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  ICT / SMART MONEY CONCEPT TYPES
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Represents an identified Fair Value Gap (FVG) — a three-candle price
    /// inefficiency created by a displacement candle — tracked by the
    /// <c>LiquidityEngine</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// An FVG exists when there is a gap between Bar[n-2].High and Bar[n].Low
    /// (bullish FVG, created by a strong upward displacement) or between
    /// Bar[n-2].Low and Bar[n].High (bearish FVG).
    /// </para>
    /// <para>
    /// The FVG is considered valid for entry until price trades through
    /// the <see cref="Midpoint"/> at which point <see cref="Consumed"/> is set
    /// to <see langword="true"/> and the zone is removed from the active entry list.
    /// </para>
    /// </remarks>
    public sealed class FairValueGap
    {
        /// <summary>
        /// Upper price boundary of the Fair Value Gap.
        /// For a bullish FVG: the low of the candle after the displacement candle.
        /// For a bearish FVG: the low of the candle preceding the displacement candle.
        /// </summary>
        public double HighPrice { get; set; }

        /// <summary>
        /// Lower price boundary of the Fair Value Gap.
        /// For a bullish FVG: the high of the candle preceding the displacement candle.
        /// For a bearish FVG: the high of the candle after the displacement candle.
        /// </summary>
        public double LowPrice { get; set; }

        /// <summary>
        /// The arithmetic midpoint of the FVG, used as the precision entry limit
        /// order price. Computed as (<see cref="HighPrice"/> + <see cref="LowPrice"/>) / 2.
        /// </summary>
        public double Midpoint => (HighPrice + LowPrice) / 2.0;

        /// <summary>
        /// Whether this FVG represents bullish (upward) or bearish (downward)
        /// displacement. Entries are only considered when FVG direction aligns
        /// with the prevailing HTF bias.
        /// </summary>
        public TradeDirection Direction { get; set; }

        /// <summary>
        /// Zero-based index of the displacement (middle) candle on which this
        /// FVG was formed. Used to correlate the FVG with the corresponding
        /// swing point and delta signal from the same bar.
        /// </summary>
        public int BarIndex { get; set; }

        /// <summary>
        /// <see langword="true"/> when price has traded through the <see cref="Midpoint"/>
        /// of this FVG, indicating the inefficiency has been largely filled.
        /// Consumed FVGs are excluded from entry consideration but retained in the
        /// collection for structural reference.
        /// </summary>
        public bool Consumed { get; set; }
    }

    /// <summary>
    /// Represents an identified Order Block — the last opposing candle before a
    /// significant displacement move — tracked by the <c>LiquidityEngine</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A bullish Order Block is the last bearish (down-close) candle before a
    /// strong bullish displacement. A bearish Order Block is the last bullish
    /// (up-close) candle before a strong bearish displacement.
    /// </para>
    /// <para>
    /// Order Blocks are considered valid until price closes beyond the opposing
    /// edge of the zone (<see cref="ZoneLow"/> for bullish OBs, <see cref="ZoneHigh"/>
    /// for bearish OBs), at which point <see cref="Invalidated"/> is set to
    /// <see langword="true"/> and the block is removed from the active entry list.
    /// </para>
    /// </remarks>
    public sealed class OrderBlock
    {
        /// <summary>
        /// Upper price boundary of the Order Block zone.
        /// For a bullish OB: the high of the last bearish candle before the displacement.
        /// For a bearish OB: the high of the last bullish candle before the displacement.
        /// </summary>
        public double ZoneHigh { get; set; }

        /// <summary>
        /// Lower price boundary of the Order Block zone.
        /// For a bullish OB: the low of the last bearish candle before the displacement.
        /// For a bearish OB: the low of the last bullish candle before the displacement.
        /// </summary>
        public double ZoneLow { get; set; }

        /// <summary>
        /// Whether this is a bullish (demand) or bearish (supply) Order Block.
        /// Entries are only considered when OB direction aligns with the HTF bias
        /// and a prior liquidity sweep in the same direction.
        /// </summary>
        public TradeDirection Direction { get; set; }

        /// <summary>
        /// Zero-based index of the Order Block candle on the lower-time-frame chart.
        /// Used to correlate the OB formation with the structural sweep and FVG
        /// from the same price sequence.
        /// </summary>
        public int BarIndex { get; set; }

        /// <summary>
        /// <see langword="true"/> when a candle has closed beyond the opposite edge
        /// of this zone (a close below <see cref="ZoneLow"/> for bullish OBs or
        /// above <see cref="ZoneHigh"/> for bearish OBs), signalling that the
        /// institutional order at this level has been fully consumed or cancelled.
        /// Invalidated blocks are excluded from entry consideration.
        /// </summary>
        public bool Invalidated { get; set; }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  EXCEPTION TYPE
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Strategy-specific exception that enriches the standard <see cref="Exception"/>
    /// with the <see cref="StrategyState"/> active at the time of the fault.
    /// </summary>
    /// <remarks>
    /// Throw <see cref="TradingException"/> for recoverable or domain-specific faults
    /// (e.g., order rejection, feed interruption, invalid parameter configuration).
    /// The strategy's top-level error handler logs the state context and transitions
    /// to <see cref="StrategyState.Error"/> or <see cref="StrategyState.Shutdown"/>
    /// depending on severity.
    /// </remarks>
    public sealed class TradingException : Exception
    {
        /// <summary>
        /// String representation of the <see cref="LucidGoldFlowScalper.StrategyState"/>
        /// that was active when this exception was thrown.
        /// Preserved as a string so the exception remains serialisable and SDK-free.
        /// </summary>
        public string StrategyState { get; }

        /// <summary>
        /// Initialises a new <see cref="TradingException"/> with a descriptive message
        /// and the strategy state context.
        /// </summary>
        /// <param name="message">
        /// A human-readable description of the error condition, suitable for logging
        /// and the Quantower strategy panel alert strip.
        /// </param>
        /// <param name="state">
        /// String representation of the <see cref="LucidGoldFlowScalper.StrategyState"/>
        /// active at the time of the fault (use <c>nameof</c> or <c>.ToString()</c>
        /// on the enum value).
        /// </param>
        public TradingException(string message, string state)
            : base(message)
            => StrategyState = state;

        /// <summary>
        /// Initialises a new <see cref="TradingException"/> with a descriptive message,
        /// the strategy state context, and a reference to the inner exception that
        /// caused this exception.
        /// </summary>
        /// <param name="message">
        /// A human-readable description of the error condition.
        /// </param>
        /// <param name="state">
        /// String representation of the <see cref="LucidGoldFlowScalper.StrategyState"/>
        /// active at the time of the fault.
        /// </param>
        /// <param name="inner">
        /// The original exception that triggered this domain-level fault.
        /// </param>
        public TradingException(string message, string state, Exception inner)
            : base(message, inner)
            => StrategyState = state;
    }
}
