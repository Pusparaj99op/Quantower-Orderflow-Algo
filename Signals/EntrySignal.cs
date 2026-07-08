#nullable enable

// ─────────────────────────────────────────────────────────────────────────────
//  LucidGoldFlowScalper — EntrySignal.cs
//  Signal data structures produced by each analysis engine.
//  Pure data model — no SDK references.
//  Target Framework : .NET 8
//  Namespace        : LucidGoldFlowScalper
// ─────────────────────────────────────────────────────────────────────────────

namespace LucidGoldFlowScalper
{
    // ═══════════════════════════════════════════════════════════════════════════
    //  ENUMERATIONS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Directional bias for a trade signal, structural break, or delta measurement.
    /// </summary>
    public enum TradeDirection
    {
        /// <summary>Buyer-aggressive / upside directional bias.</summary>
        Long,

        /// <summary>Seller-aggressive / downside directional bias.</summary>
        Short,

        /// <summary>No discernible directional edge; stand aside.</summary>
        Neutral
    }

    /// <summary>
    /// Institutional session window during which high-conviction entries are sought.
    /// Kill zones align with peak liquidity and price-delivery periods on Gold (XAUUSD).
    /// </summary>
    public enum KillZone
    {
        /// <summary>London Open — 02:00–05:00 ET (07:00–10:00 UTC).</summary>
        London,

        /// <summary>New York Open — 08:00–11:00 ET (13:00–16:00 UTC).</summary>
        NYOpen,

        /// <summary>New York PM / London Close — 13:00–15:30 ET (18:00–20:30 UTC).</summary>
        NYPM,

        /// <summary>Outside all defined kill zones; no new entries permitted.</summary>
        None
    }

    /// <summary>
    /// Higher-time-frame directional bias derived from the <c>MarketStructureEngine</c>
    /// on the 15-minute or 1-hour chart prior to seeking LTF entries.
    /// </summary>
    public enum HTFBias
    {
        /// <summary>HTF structure is printing higher highs and higher lows.</summary>
        Bullish,

        /// <summary>HTF structure is printing lower highs and lower lows.</summary>
        Bearish,

        /// <summary>HTF structure is ambiguous or in a range — directional edge unclear.</summary>
        Neutral
    }

    /// <summary>
    /// Operational lifecycle state of the trading strategy.
    /// Governs which actions (signal evaluation, order submission, etc.) are permitted.
    /// </summary>
    public enum StrategyState
    {
        /// <summary>Strategy is loading engines and warming up indicator buffers.</summary>
        Initializing,

        /// <summary>All engines ready; strategy is actively scanning for setups.</summary>
        Ready,

        /// <summary>
        /// Drawdown or streak thresholds approaching limits; position size reduced and
        /// signal score threshold raised.
        /// </summary>
        Cautious,

        /// <summary>A position is currently open and being managed.</summary>
        InTrade,

        /// <summary>
        /// Post-trade cooldown period active (default 3 minutes after any close).
        /// No new entries until timer expires.
        /// </summary>
        CoolingOff,

        /// <summary>Current time is outside all defined kill zones.</summary>
        OutsideHours,

        /// <summary>Strategy halted due to a high-impact news event proximity window.</summary>
        PausedNews,

        /// <summary>
        /// Conservative mode — daily loss limit &gt; 50 % consumed; trades only A+ setups
        /// with minimum score threshold elevated.
        /// </summary>
        Conservative,

        /// <summary>
        /// Hard shutdown triggered — daily drawdown limit hit or maximum daily trades
        /// reached. No new activity until next session.
        /// </summary>
        Shutdown,

        /// <summary>An unrecoverable error has occurred; manual review required.</summary>
        Error
    }

    /// <summary>
    /// Lifecycle state of an individual trade from signal identification through closure.
    /// Drives the order-management state machine in <c>TradeManager</c>.
    /// </summary>
    public enum TradeState
    {
        /// <summary>No active trade setup in progress.</summary>
        None,

        /// <summary>A composite signal has met the minimum score threshold.</summary>
        SignalIdentified,

        /// <summary>A limit or market entry order has been submitted to the broker.</summary>
        EntrySubmitted,

        /// <summary>Entry order confirmed filled by the execution engine.</summary>
        EntryFilled,

        /// <summary>Stop-loss and take-profit protective orders have been placed.</summary>
        ProtectiveOrdersPlaced,

        /// <summary>Position is live; trailing-stop and breakeven logic are active.</summary>
        Active,

        /// <summary>Trade closed at or beyond take-profit target — winning outcome.</summary>
        ClosedWin,

        /// <summary>Trade closed at stop-loss — losing outcome.</summary>
        ClosedLoss,

        /// <summary>Trade closed at entry price after breakeven move — no gain or loss.</summary>
        ClosedBreakeven
    }

    // ═══════════════════════════════════════════════════════════════════════════
    //  SIGNAL STRUCTS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Output produced by the <c>OrderFlowEngine</c> delta tracking sub-system
    /// on every incoming tick or bar close.
    /// </summary>
    /// <remarks>
    /// Delta = cumulative ask-aggressed volume minus bid-aggressed volume over the
    /// measurement window. Divergences, exhaustion prints, and absorption events
    /// are flagged as Boolean properties and factored into the composite signal score.
    /// </remarks>
    public struct DeltaSignal
    {
        /// <summary>
        /// Delta accumulated over the current micro-window (typically the last 10 seconds
        /// of tick activity). Used for ultra-short momentum confirmation.
        /// </summary>
        public long MicroDelta { get; set; }
        public bool IsLongAligned { get; set; }
        public bool IsShortAligned { get; set; }

        /// <summary>
        /// Cumulative delta from the current session open (00:00 ET).
        /// Provides macro-level buying or selling conviction context.
        /// </summary>
        public long SessionDelta { get; set; }

        /// <summary>
        /// Delta over the most recently completed bar. Used for bar-level delta
        /// divergence and exhaustion detection.
        /// </summary>
        public long BarDelta { get; set; }

        /// <summary>
        /// Net directional assessment derived from <see cref="MicroDelta"/>
        /// and <see cref="BarDelta"/> combined.
        /// </summary>
        public TradeDirection Direction { get; set; }

        /// <summary>
        /// <see langword="true"/> when price prints a new swing extreme while delta
        /// diverges (e.g., new price high accompanied by a lower delta high — bearish
        /// hidden weakness; or vice versa for bullish hidden strength).
        /// </summary>
        public bool DivergenceDetected { get; set; }
        public TradeDirection DivergenceDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when a large delta spike is immediately followed by
        /// a sharp, violent reversal in the opposite direction — indicating trapped
        /// aggressive participants.
        /// </summary>
        public bool ExhaustionDetected { get; set; }

        /// <summary>
        /// <see langword="true"/> when a large directional delta push produces a
        /// disproportionately small price displacement, suggesting a passive counterparty
        /// absorbing the aggression at a price level of interest.
        /// </summary>
        public bool AbsorptionDetected { get; set; }

        /// <summary>
        /// Composite confidence score for this delta reading on a 0–100 scale.
        /// Values below 50 are considered low-confidence and do not increment the
        /// composite signal score.
        /// </summary>
        public int Confidence { get; set; }
    }

    /// <summary>
    /// Output produced by the <c>OrderFlowEngine</c> footprint analysis sub-system
    /// on bar close or on significant intra-bar footprint events.
    /// </summary>
    /// <remarks>
    /// Footprint bars display bid and ask volume at each price level within a candle.
    /// Imbalances, high-delta prints, unfinished auctions, and absorption clusters
    /// are the primary signals extracted from this data.
    /// </remarks>
    public struct FootprintSignal
    {
        public FootprintPattern Patterns { get; set; }
        public bool IsLongAligned { get; set; }
        public bool IsShortAligned { get; set; }
        public bool StackedImbalanceBull { get; set; }
        public bool StackedImbalanceBear { get; set; }
        public int StackedImbalanceLevels { get; set; }
        public TradeDirection Direction { get; set; }
        public int Confidence { get; set; }

        /// <summary>
        /// <see langword="true"/> when three or more consecutive price levels within the
        /// bar show bullish bid/ask imbalance (ask volume significantly exceeds bid
        /// volume), indicating stacked buying pressure.
        /// </summary>
        public bool StackedImbalanceBullish { get; set; }

        /// <summary>
        /// <see langword="true"/> when three or more consecutive price levels within the
        /// bar show bearish bid/ask imbalance (bid volume significantly exceeds ask
        /// volume), indicating stacked selling pressure.
        /// </summary>
        public bool StackedImbalanceBearish { get; set; }

        /// <summary>
        /// <see langword="true"/> when large aggressive orders are met by passive
        /// counterparty volume that prevents price from moving through a level,
        /// evidenced by high total volume with minimal net displacement.
        /// </summary>
        public bool AbsorptionDetected { get; set; }

        /// <summary>
        /// <see langword="true"/> when the footprint bar shows extreme one-sided volume
        /// at the high or low of the bar with price reversing sharply — a "blowoff"
        /// or exhaustion candle signal.
        /// </summary>
        public bool ExhaustionPrint { get; set; }

        /// <summary>
        /// <see langword="true"/> when the bar closed without trading at the extreme
        /// price level, leaving an "unfinished" auction that the market is likely to
        /// return to fill (a.k.a. a single-print or naked POC scenario).
        /// </summary>
        public bool UnfinishedAuction { get; set; }

        /// <summary>
        /// <see langword="true"/> when the bar's absolute delta exceeds a configurable
        /// multiple of the session average delta, marking it as an anomalously high-
        /// conviction bar.
        /// </summary>
        public bool HighDeltaBar { get; set; }

        /// <summary>
        /// Directional bias of the <see cref="HighDeltaBar"/> reading.
        /// <see cref="TradeDirection.Neutral"/> when <see cref="HighDeltaBar"/> is
        /// <see langword="false"/>.
        /// </summary>
        public TradeDirection HighDeltaDirection { get; set; }

        /// <summary>
        /// Composite footprint score on a 0–25 scale, contributed to the
        /// <c>SignalAggregator</c> composite signal score.
        /// </summary>
        public TradeDirection SetupDirection { get; set; }
        public int Score { get; set; }
    }

    /// <summary>
    /// Output produced by the tape-reading (time-and-sales) sub-system of the
    /// <c>OrderFlowEngine</c>, updated on each qualifying print cluster.
    /// </summary>
    /// <remarks>
    /// The tape reader monitors large prints, iceberg orders, stop-run signatures,
    /// and pace-of-tape changes to identify institutional aggression or manipulation
    /// events in real time.
    /// </remarks>
    public struct TapeSignal
    {
        /// <summary>
        /// <see langword="true"/> when a persistent large-lot passive order is
        /// detected at a specific price level, repeatedly absorbing aggressive
        /// flow — characteristic of an iceberg (hidden) limit order.
        /// </summary>
        public bool IcebergDetected { get; set; }
        public bool IsLongAligned { get; set; }
        public bool IsShortAligned { get; set; }

        /// <summary>
        /// The <em>trade</em> direction implied by the iceberg detection.
        /// Note: the iceberg itself is passive in the opposing direction; this
        /// property reflects the expected breakout or reversal direction <em>away</em>
        /// from the iceberg.
        /// <para>
        /// Example: a buy iceberg absorbing sellers implies a
        /// <see cref="TradeDirection.Long"/> breakout signal.
        /// </para>
        /// </summary>
        public TradeDirection IcebergDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when a rapid sequence of large prints through a
        /// prior swing high or low is detected, consistent with a stop-hunt or
        /// liquidity-sweep event on the tape.
        /// </summary>
        public bool StopRunDetected { get; set; }

        /// <summary>
        /// Expected reversal direction <em>after</em> the stop run.
        /// A stop run through lows targets resting sell-stops and typically resolves
        /// <see cref="TradeDirection.Long"/> as those stops are filled and reversed.
        /// </summary>
        public TradeDirection StopRunDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when a sudden, sustained acceleration of trade
        /// size and pace is detected, indicating institutional momentum participation
        /// beginning or continuing in a breakout scenario.
        /// </summary>
        public bool BurstDetected { get; set; }

        /// <summary>
        /// Direction of the <see cref="MomentumBurst"/> event.
        /// <see cref="TradeDirection.Neutral"/> when <see cref="MomentumBurst"/>
        /// is <see langword="false"/>.
        /// </summary>
        public TradeDirection BurstDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when a pace-of-tape spike is currently active.
        /// Entries are inhibited for 60 seconds after a pace spike fires to avoid
        /// chasing a disorderly market.
        /// </summary>
        public bool PaceSpikeActive { get; set; }

        /// <summary>
        /// Current rolling average of tape prints per second over a configurable
        /// lookback window (default 10 seconds). Used to normalise the pace spike
        /// threshold dynamically across different volatility regimes.
        /// </summary>
        public double PrintsPerSecondEma { get; set; }

        /// <summary>
        /// Composite tape score on a 0–25 scale, contributed to the
        /// <c>SignalAggregator</c> composite signal score.
        /// </summary>
        public TradeDirection SetupDirection { get; set; }
        public int Score { get; set; }
    }

    /// <summary>
    /// Output produced by the <c>MarketStructureEngine</c> on bar close,
    /// summarising the current higher-time-frame and lower-time-frame
    /// structural context.
    /// </summary>
    /// <remarks>
    /// Market structure analysis identifies swing highs/lows, Break of Structure
    /// (BOS), Market Structure Shift (MSS), and Change of Character (CHOCH) events
    /// on the configured HTF chart (default 15-minute) as well as displacement
    /// candles that confirm institutional intent.
    /// </remarks>
    public struct StructureSignal
    {
        /// <summary>
        /// Current higher-time-frame bias derived from the sequence of swing
        /// highs and lows on the reference chart.
        /// </summary>
        public HTFBias HTFBias { get; set; }
        public bool IsLongAligned { get; set; }
        public bool IsShortAligned { get; set; }

        /// <summary>
        /// <see langword="true"/> when a Market Structure Shift has been confirmed
        /// on the lower-time-frame chart — a break of a previous significant
        /// swing high or low accompanied by a displacement candle.
        /// </summary>
        public bool MSSDetected { get; set; }

        /// <summary>
        /// Directional bias implied by the MSS event.
        /// <see cref="TradeDirection.Neutral"/> when <see cref="MSSDetected"/>
        /// is <see langword="false"/>.
        /// </summary>
        public TradeDirection MSSDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when a Change of Character has been identified —
        /// a break <em>against</em> the prevailing swing structure, signalling a
        /// potential reversal in the dominant trend.
        /// </summary>
        public bool CHOCHDetected { get; set; }

        /// <summary>
        /// Directional bias implied by the CHOCH event.
        /// <see cref="TradeDirection.Neutral"/> when <see cref="CHOCHDetected"/>
        /// is <see langword="false"/>.
        /// </summary>
        public TradeDirection CHOCHDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when a strong, impulsive displacement candle
        /// (typically 3x average bar range or more) has been detected, confirming
        /// institutional participation in the directional move.
        /// </summary>
        public bool DisplacementDetected { get; set; }

        /// <summary>
        /// Direction of the displacement candle.
        /// <see cref="TradeDirection.Neutral"/> when
        /// <see cref="DisplacementDetected"/> is <see langword="false"/>.
        /// </summary>
        public TradeDirection DisplacementDirection { get; set; }

        /// <summary>
        /// Composite market structure score on a 0–20 scale, contributed to the
        /// <c>SignalAggregator</c> composite signal score.
        /// </summary>
        public TradeDirection SetupDirection { get; set; }
        public int Score { get; set; }
    }

    /// <summary>
    /// Output produced by the <c>LiquidityEngine</c>, summarising liquidity
    /// sweep, Fair Value Gap (FVG), and Order Block (OB) context.
    /// </summary>
    /// <remarks>
    /// The liquidity engine tracks resting liquidity pools (swing highs/lows),
    /// displacement-created FVGs, and order block zones. A sweep of a liquidity
    /// pool followed by a reversal entry through an FVG or OB represents a
    /// high-conviction ICT-style trade model.
    /// </remarks>
    public struct LiquiditySignal
    {
        /// <summary>
        /// <see langword="true"/> when price has swept (traded beyond) a prior
        /// swing high or low that had resting stop orders, then reversed — the
        /// classic "stop hunt" or "inducement" setup.
        /// </summary>
        public bool LiquiditySweepDetected { get; set; }
        public bool IsLongAligned { get; set; }
        public bool IsShortAligned { get; set; }

        /// <summary>
        /// Expected trade direction <em>after</em> the liquidity sweep reversal.
        /// A sweep of sell-stops below a swing low anticipates a
        /// <see cref="TradeDirection.Long"/> continuation.
        /// </summary>
        public TradeDirection SweepDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when the current price is within a valid,
        /// unconsumed Fair Value Gap aligned with the prevailing
        /// HTF bias and the most recent liquidity sweep.
        /// </summary>
        public bool FVGEntryValid { get; set; }

        /// <summary>
        /// Directional bias of the qualifying FVG.
        /// <see cref="TradeDirection.Neutral"/> when <see cref="FVGEntryValid"/>
        /// is <see langword="false"/>.
        /// </summary>
        public TradeDirection FVGDirection { get; set; }

        /// <summary>
        /// Price midpoint of the qualifying Fair Value Gap, used as the
        /// precision entry limit order price.
        /// 0.0 when <see cref="FVGEntryValid"/> is <see langword="false"/>.
        /// </summary>
        public double FVGMidpoint { get; set; }

        /// <summary>
        /// <see langword="true"/> when price is currently trading into a valid
        /// Order Block zone aligned with the HTF bias and a prior sweep event.
        /// </summary>
        public bool OrderBlockEntry { get; set; }

        /// <summary>
        /// Directional bias of the qualifying Order Block (Bullish or Bearish OB).
        /// <see cref="TradeDirection.Neutral"/> when <see cref="OrderBlockEntry"/>
        /// is <see langword="false"/>.
        /// </summary>
        public TradeDirection OBDirection { get; set; }

        /// <summary>
        /// Composite liquidity score on a 0–30 scale, contributed to the
        /// <c>SignalAggregator</c> composite signal score.
        /// Liquidity signals carry the highest individual weight in the composite.
        /// </summary>
        public TradeDirection SetupDirection { get; set; }
        public int Score { get; set; }
    }

    /// <summary>
    /// Output produced by the <c>DOMAnalysisEngine</c>, summarising current
    /// Depth of Market (Level II) conditions.
    /// </summary>
    /// <remarks>
    /// DOM data is inherently ephemeral and subject to spoofing. The engine applies
    /// validation heuristics (persistence checks, size-change velocity) to filter
    /// fake walls and flag stale snapshots. If the DOM feed has not updated within
    /// 30 seconds, <see cref="DOMDataFresh"/> is set to <see langword="false"/> and
    /// DOM-derived scores are zeroed in the composite.
    /// </remarks>
    public struct DOMSignal
    {
        /// <summary>
        /// <see langword="true"/> when the DOM shows persistent passive absorption
        /// at a specific price level — a large resting limit order that has
        /// withstood multiple aggressive hits without pulling.
        /// </summary>
        public bool AbsorptionDetected { get; set; }
        public bool IsLongAligned { get; set; }
        public bool IsShortAligned { get; set; }

        /// <summary>
        /// Expected trade direction implied by the DOM absorption.
        /// Absorption on the bid implies a buyer; absorption on the ask implies a seller.
        /// <see cref="TradeDirection.Neutral"/> when <see cref="AbsorptionDetected"/>
        /// is <see langword="false"/>.
        /// </summary>
        public TradeDirection AbsorptionDirection { get; set; }

        /// <summary>
        /// <see langword="true"/> when multiple consecutive bid levels in the DOM
        /// ladder each show significantly more bid size than ask size, representing
        /// a stacked buy imbalance consistent with institutional bid stacking.
        /// </summary>
        public bool StackedImbalanceBullish { get; set; }

        /// <summary>
        /// <see langword="true"/> when multiple consecutive ask levels in the DOM
        /// ladder each show significantly more ask size than bid size, representing
        /// a stacked sell imbalance consistent with institutional offer stacking.
        /// </summary>
        public bool StackedImbalanceBearish { get; set; }

        /// <summary>
        /// Price of the nearest significant DOM wall (large passive size cluster)
        /// within a configurable proximity band of the current market price.
        /// <see langword="null"/> when no qualifying wall exists within the search range.
        /// </summary>
        public double? NearestWallPrice { get; set; }

        /// <summary>
        /// <see langword="true"/> when a large DOM wall has pulled (disappeared)
        /// within a configurable detection window, consistent with a spoofed or
        /// fake wall used to manipulate short-term order flow. Disqualifies the
        /// adjacent DOM absorption or imbalance flags for scoring purposes.
        /// </summary>
        public bool FakeWallDetected { get; set; }

        /// <summary>
        /// <see langword="true"/> when the DOM snapshot was received within the last
        /// 30 seconds. <see langword="false"/> indicates a stale or disconnected
        /// Level II feed; DOM-derived score contributions are zeroed when stale.
        /// </summary>
        public bool DOMDataFresh { get; set; }

        /// <summary>
        /// Composite DOM score on a 0–25 scale, contributed to the
        /// <c>SignalAggregator</c> composite signal score.
        /// Score is forced to 0 when <see cref="DOMDataFresh"/> is
        /// <see langword="false"/> or <see cref="FakeWallDetected"/> is
        /// <see langword="true"/>.
        /// </summary>
        public TradeDirection SetupDirection { get; set; }
        public int Score { get; set; }
    }

    /// <summary>
    /// Output produced by the <c>VolumeProfileEngine</c>, summarising the
    /// current session and prior-session volume profile context.
    /// </summary>
    /// <remarks>
    /// The volume profile engine maintains a rolling session TPO / volume profile
    /// and identifies key auction price references: the Point of Control (POC),
    /// Value Area High (VAH), Value Area Low (VAL), and the prior session's POC.
    /// Price proximity to these levels informs entry timing and score weighting.
    /// </remarks>
    public struct VolumeProfileSignal
    {
        /// <summary>
        /// Current session Point of Control — the single price level at which the
        /// greatest volume has traded in the current session.
        /// </summary>
        public double POC { get; set; }
        public bool IsLongAligned { get; set; }
        public bool IsShortAligned { get; set; }

        /// <summary>
        /// Value Area High — the upper boundary of the price range containing
        /// approximately 70% of the current session's traded volume.
        /// </summary>
        public double VAH { get; set; }

        /// <summary>
        /// Value Area Low — the lower boundary of the price range containing
        /// approximately 70% of the current session's traded volume.
        /// </summary>
        public double VAL { get; set; }

        /// <summary>
        /// Point of Control of the prior trading session. Acts as a significant
        /// reference level for mean-reversion and breakout trades at the open
        /// of the current session.
        /// </summary>
        public double PrevSessionPOC { get; set; }

        /// <summary>
        /// <see langword="true"/> when the current market price is within 5 ticks
        /// of the current session <see cref="POC"/>. Trades at or near POC carry
        /// reduced directional conviction and lower score weighting.
        /// </summary>
        public bool NearPOC { get; set; }

        /// <summary>
        /// <see langword="true"/> when the current market price is within 5 ticks
        /// of the <see cref="VAH"/>. Breakout longs above VAH or rejection shorts
        /// from VAH are standard volume profile trade models.
        /// </summary>
        public bool NearVAH { get; set; }

        /// <summary>
        /// <see langword="true"/> when the current market price is within 5 ticks
        /// of the <see cref="VAL"/>. Breakout shorts below VAL or rejection longs
        /// from VAL are standard volume profile trade models.
        /// </summary>
        public bool NearVAL { get; set; }

        /// <summary>
        /// <see langword="true"/> when the current market price is within 5 ticks
        /// of the <see cref="PrevSessionPOC"/>. Prior session POC frequently acts
        /// as support or resistance on the subsequent session's open.
        /// </summary>
        public bool NearPrevPOC { get; set; }

        /// <summary>
        /// <see langword="true"/> when the current market price is trading outside
        /// the current session value area (<see cref="VAH"/>–<see cref="VAL"/>).
        /// Outside-value trading supports mean-reversion entries back towards
        /// <see cref="POC"/> when aligned with the HTF bias.
        /// </summary>
        public bool OutsideValueArea { get; set; }

        /// <summary>
        /// Composite volume profile score on a -10 to +20 scale.
        /// Negative values are assigned when price is at POC (low conviction zone);
        /// positive values when price is at VAH/VAL extremes or outside the value area.
        /// Contributed to the <c>SignalAggregator</c> composite signal score.
        /// </summary>
        public TradeDirection SetupDirection { get; set; }
        public int Score { get; set; }
        public double EvaluatedPrice { get; set; }
    }
}
