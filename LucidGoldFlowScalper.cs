// LucidGoldFlowScalper — Production-Grade Order Flow Scalping Strategy
// Target: Lucid Trading 25K Flex Evaluation Account
// Instrument: MGC (Micro Gold Futures) / GC (Full-size Gold Futures)
// Version: 1.0.0
// Author: LucidGoldFlowScalper Project
// Copyright: All rights reserved.

#nullable enable

using System;
using System.Collections.Generic;
using TradingPlatform.BusinessLayer;

namespace LucidGoldFlowScalper
{
    /// <summary>
    /// LucidGoldFlowScalper — Production order flow scalping strategy for Quantower.
    /// Targets the Lucid Trading 25K Flex evaluation account using MGC/GC micro gold futures.
    /// Combines cumulative delta, footprint analysis, DOM absorption, market structure (BOS/CHOCH),
    /// liquidity pool sweeps, FVG entries, and volume profile confluence into a composite signal.
    /// Capital preservation is the #1 priority: hard daily loss limit, trailing DD monitor,
    /// and non-bypassable circuit breakers guard the account at all times.
    /// </summary>
    public class LucidGoldFlowScalper : Strategy
    {
        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: INPUT PARAMETERS
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>Primary symbol. Default MGC (Micro Gold Futures).</summary>
        [InputParameter("Symbol", 0, variants: new object[] { "MGC", "GC" })]
        public string SymbolName { get; set; } = StrategyParameters.DEFAULT_SYMBOL;

        /// <summary>Enable GC (full-size) mode. Requires ATR/DOM institutional check.</summary>
        [InputParameter("Enable GC Mode", 1)]
        public bool EnableGCMode { get; set; } = false;

        /// <summary>Allow trading during the London Open kill zone (2:00–5:00 AM ET).</summary>
        [InputParameter("Enable London Session", 2)]
        public bool EnableLondonSession { get; set; } = true;

        /// <summary>Allow trading during the NY Open kill zone (8:30–11:00 AM ET).</summary>
        [InputParameter("Enable NY Open Session", 3)]
        public bool EnableNYSession { get; set; } = true;

        /// <summary>Allow trading during the NY PM kill zone (1:30–3:30 PM ET).</summary>
        [InputParameter("Enable NY PM Session", 4)]
        public bool EnablePMSession { get; set; } = true;

        /// <summary>Hard daily loss limit in USD. Strategy shuts down at this level.</summary>
        [InputParameter("Daily Loss Limit ($)", 5, 50.0, 200.0, 10.0, 0)]
        public double DailyLossLimit { get; set; } = StrategyParameters.DAILY_LOSS_LIMIT;

        /// <summary>Daily loss warning level. Strategy enters cautious mode.</summary>
        [InputParameter("Daily Loss Warning ($)", 6, 30.0, 150.0, 10.0, 0)]
        public double DailyLossWarning { get; set; } = StrategyParameters.DAILY_LOSS_WARNING;

        /// <summary>Profit target per trade in ticks (MGC: $1/tick, GC: $10/tick).</summary>
        [InputParameter("Target Ticks", 7, 50, 200, 10, 0)]
        public int TargetTicks { get; set; } = StrategyParameters.TARGET_TICKS;

        /// <summary>Stop loss per trade in ticks. Max $30 loss on MGC.</summary>
        [InputParameter("Stop Ticks", 8, 10, 60, 5, 0)]
        public int StopTicks { get; set; } = StrategyParameters.STOP_TICKS;

        /// <summary>Minimum trades per day target. Algorithm relaxes threshold if behind.</summary>
        [InputParameter("Min Trades Per Day", 9, 1, 10, 1, 0)]
        public int MinTradesPerDay { get; set; } = StrategyParameters.MIN_TRADES_PER_DAY;

        /// <summary>Minimum composite signal score to trigger a trade entry (50–100).</summary>
        [InputParameter("Min Signal Score", 10, 50, 100, 5, 0)]
        public int MinSignalScore { get; set; } = StrategyParameters.MIN_SIGNAL_SCORE;

        /// <summary>Enable DOM Level 2 absorption and imbalance analysis.</summary>
        [InputParameter("Enable DOM Analysis", 11)]
        public bool EnableDOMAnalysis { get; set; } = true;

        /// <summary>Enable footprint / cumulative delta analysis from tick data.</summary>
        [InputParameter("Enable Footprint Analysis", 12)]
        public bool EnableFootprintAnalysis { get; set; } = true;

        /// <summary>Enable session and composite volume profile (POC/VAH/VAL).</summary>
        [InputParameter("Enable Volume Profile", 13)]
        public bool EnableVolumeProfile { get; set; } = true;

        /// <summary>Higher timeframe bar period for bias detection (minutes).</summary>
        [InputParameter("HTF Timeframe (min)", 14, 30, 240, 15, 0)]
        public int HTFBiasTimeframeMinutes { get; set; } = 60;

        /// <summary>Mid timeframe bar period for MSS/swing detection (minutes).</summary>
        [InputParameter("Mid Timeframe (min)", 15, 5, 60, 5, 0)]
        public int MidTimeframeMinutes { get; set; } = 15;

        /// <summary>Entry timeframe bar period for CHOCH/footprint (minutes).</summary>
        [InputParameter("Entry Timeframe (min)", 16, 1, 15, 1, 0)]
        public int EntryTimeframeMinutes { get; set; } = 3;

        /// <summary>Automatically flatten position before high-impact news events.</summary>
        [InputParameter("Flatten Before News", 17)]
        public bool FlattenBeforeHighImpactNews { get; set; } = true;

        /// <summary>Minutes buffer before/after news event to suspend trading.</summary>
        [InputParameter("News Buffer (min)", 18, 2, 30, 1, 0)]
        public int NewsBufferMinutes { get; set; } = StrategyParameters.NEWS_BUFFER_MINUTES;

        /// <summary>Allow entries outside defined kill zones (London, NY, PM).</summary>
        [InputParameter("Allow Outside Kill Zones", 19)]
        public bool AllowOutsideKillZones { get; set; } = false;

        /// <summary>Log all tick/DOM/delta details to file (performance impact).</summary>
        [InputParameter("Verbose Logging", 20)]
        public bool VerboseLogging { get; set; } = false;

        /// <summary>Lucid trailing drawdown limit in USD. Verify from Lucid dashboard!</summary>
        [InputParameter("Lucid Trailing DD ($)", 21, 500.0, 3000.0, 100.0, 0)]
        public double LucidTrailingDD { get; set; } = StrategyParameters.LUCID_TRAILING_DD;

        /// <summary>Enable optional stop-to-breakeven trail at 60-tick profit.</summary>
        [InputParameter("Enable Partial Trail", 22)]
        public bool EnablePartialTrail { get; set; } = false;

        /// <summary>Enable early exit at 80 ticks on delta reversal signal.</summary>
        [InputParameter("Enable Momentum Exit", 23)]
        public bool EnableMomentumExit { get; set; } = false;

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: ENGINE INSTANCES
        // ═══════════════════════════════════════════════════════════════════════

        private StrategyLogger? _logger;
        private TradingStateMachine? _stateMachine;
        private OrderFlowEngine? _orderFlowEngine;
        private MarketStructureEngine? _structureEngine;
        private LiquidityEngine? _liquidityEngine;
        private DOMAnalysisEngine? _domEngine;
        private VolumeProfileEngine? _volumeProfileEngine;
        private RiskManager? _riskManager;
        private LucidRuleMonitor? _lucidMonitor;
        private PositionManager? _positionManager;
        private SignalAggregator? _signalAggregator;

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: SYMBOL & MARKET DATA
        // ═══════════════════════════════════════════════════════════════════════

        private Symbol? _symbol;
        private Account? _account;
        private bool _isMGC = true;
        private double _tickSize = StrategyParameters.MGC_TICK_SIZE;
        private double _tickValue = StrategyParameters.MGC_TICK_VALUE;

        // Historical data subscriptions for tick and bar data
        private HistoricalData? _tickData;       // TICK1 + HistoryType.Last for tape/delta
        private HistoricalData? _htfBars;        // 60-min bars for HTF bias
        private HistoricalData? _midBars;        // 15-min bars for MSS
        private HistoricalData? _entryBars;      // 3-min bars for CHOCH/footprint

        // Warm-up tracking
        private int _htfBarCount = 0;
        private int _midBarCount = 0;
        private int _entryBarCount = 0;
        private bool _isWarmedUp = false;
        private int _entryBarIndex = 0;

        // Last tick values for delta divergence detection
        private double _lastBarHigh = 0;
        private double _lastBarLow = 0;
        private double _currentPrice = 0;

        // DOM data timestamp for CB5 monitoring
        private DateTime _lastDOMUpdate = DateTime.MinValue;

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: CONSTRUCTOR
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>Initializes the strategy with name and description.</summary>
        public LucidGoldFlowScalper() : base()
        {
            this.Name = "LucidGoldFlowScalper";
            this.Description =
                "Production order flow scalping strategy for Lucid Trading 25K Flex evaluation. " +
                "Uses cumulative delta, footprint analysis, DOM absorption, market structure (BOS/CHOCH), " +
                "liquidity sweeps, FVGs, order blocks, and volume profile confluence. " +
                "Hard daily loss limit and Lucid trailing drawdown enforcement. MGC/GC only. 1 contract fixed.";
        }

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: LIFECYCLE OVERRIDES
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>Called once when the strategy is created. Performs pre-run initialization.</summary>
        protected override void OnCreated()
        {
            // Nothing to do before OnRun — all initialization happens in OnRun
            // so that parameters are fully bound before engines are constructed.
        }

        /// <summary>
        /// Called when the strategy starts. Executes the full 17-step initialization sequence.
        /// </summary>
        protected override void OnRun()
        {
            try
            {
                InitializeStrategy();
            }
            catch (Exception ex)
            {
                // If init fails, log to console (logger may not be ready) and stop
                Log($"[CRITICAL] Strategy initialization failed: {ex.Message}\n{ex.StackTrace}",
                    StrategyLoggingLevel.Error);
                this.Stop();
            }
        }

        /// <summary>Called when the strategy stops. Flattens all positions and flushes logs.</summary>
        protected override void OnStop()
        {
            try
            {
                _logger?.Info("Strategy stopping — executing OnStop sequence");

                // Emergency flatten any open position
                _positionManager?.FlattenForSessionClose();

                // Unsubscribe from all market data events
                UnsubscribeAll();

                // Log daily summary
                LogDailySummary();

                _logger?.Info($"Strategy stopped cleanly. Version {StrategyParameters.VERSION}");
                _logger?.Flush();
                _logger?.Dispose();
            }
            catch (Exception ex)
            {
                Log($"[ERROR] OnStop exception: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }

        /// <summary>Called when the strategy is removed from the platform.</summary>
        protected override void OnRemove()
        {
            _logger?.Dispose();
        }

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: MARKET DATA CALLBACKS
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>Handles new tick/trade print from the TICK1 history subscription.</summary>
        private void OnNewTickData(object sender, HistoryEventArgs e)
        {
            try
            {
                if (!_isWarmedUp || _orderFlowEngine == null || _signalAggregator == null
                    || _positionManager == null || _riskManager == null || _stateMachine == null
                    || _domEngine == null || _volumeProfileEngine == null)
                    return;

                // Process newest tick item from the event args
                if (e.HistoryItem is HistoryItemLast lastItem)
                {
                    _currentPrice = lastItem.Price;

                    // Route to OrderFlowEngine for delta and tape analysis
                    if (EnableFootprintAnalysis)
                    {
                        _orderFlowEngine.OnNewTrade(
                            lastItem.Price,
                            lastItem.Volume,
                            lastItem.AggressorFlag,
                            DateTime.UtcNow);
                    }

                    // Route to VolumeProfileEngine
                    if (EnableVolumeProfile)
                        _volumeProfileEngine.OnNewTrade(lastItem.Price, lastItem.Volume);

                    // Update DOM engine current price
                    _domEngine.SetCurrentPrice(lastItem.Price);

                    // Manage open trade (trail, momentum exit)
                    if (_positionManager.HasOpenTrade)
                        _positionManager.ManageOpenTrade(lastItem.Price, _orderFlowEngine.CurrentBarDelta);

                    // Check protective order timeout
                    _positionManager.CheckProtectiveOrderTimeout();
                }

                // Evaluate signal and potentially submit entry
                EvaluateAndTrade();

                // Check session flatten time
                if (_stateMachine.IsDailyFlattenTime() && _positionManager.HasOpenTrade)
                {
                    _positionManager.FlattenForSessionClose();
                }

                // Check for session rollover
                if (_stateMachine.IsNewSessionStart())
                {
                    OnSessionRollover();
                }

                // CB5: DOM data timeout
                if (EnableDOMAnalysis && (DateTime.UtcNow - _lastDOMUpdate).TotalSeconds > StrategyParameters.DOM_TIMEOUT_SECONDS)
                {
                    _riskManager.TriggerCB5_ConnectionLoss();
                }
            }
            catch (Exception ex)
            {
                HandleCallbackException(nameof(OnNewTickData), ex);
            }
        }

        /// <summary>Handles new bars on the HTF (60-min) series.</summary>
        private void OnHTFBarUpdate(object sender, HistoryEventArgs e)
        {
            try
            {
                if (_structureEngine == null) return;
                if (e.HistoryItem is HistoryItemBar bar)
                {
                    _structureEngine.OnNewBar(HTFBiasTimeframeMinutes,
                        bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);
                    _htfBarCount++;
                    _logger?.Debug($"HTF bar #{_htfBarCount}: O={bar.Open} H={bar.High} L={bar.Low} C={bar.Close}");
                    CheckWarmup();
                }
            }
            catch (Exception ex) { HandleCallbackException(nameof(OnHTFBarUpdate), ex); }
        }

        /// <summary>Handles new bars on the MidTF (15-min) series.</summary>
        private void OnMidTFBarUpdate(object sender, HistoryEventArgs e)
        {
            try
            {
                if (_structureEngine == null || _liquidityEngine == null) return;
                if (e.HistoryItem is HistoryItemBar bar)
                {
                    _structureEngine.OnNewBar(MidTimeframeMinutes,
                        bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);
                    _midBarCount++;
                    CheckWarmup();
                }
            }
            catch (Exception ex) { HandleCallbackException(nameof(OnMidTFBarUpdate), ex); }
        }

        /// <summary>Handles new bars on the EntryTF (3-min) series.</summary>
        private void OnEntryTFBarUpdate(object sender, HistoryEventArgs e)
        {
            try
            {
                if (_structureEngine == null || _liquidityEngine == null
                    || _orderFlowEngine == null || _volumeProfileEngine == null) return;

                if (e.HistoryItem is HistoryItemBar bar)
                {
                    _entryBarIndex++;
                    _entryBarCount++;

                    // Update last bar high/low for delta divergence
                    _lastBarHigh = bar.High;
                    _lastBarLow = bar.Low;

                    // Notify structure engine
                    _structureEngine.OnNewBar(EntryTimeframeMinutes,
                        bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);

                    // Close footprint bar and detect patterns
                    if (EnableFootprintAnalysis)
                        _orderFlowEngine.OnBarClosed(bar.High, bar.Low, bar.Close, bar.Open);

                    // Notify liquidity engine (FVG/OB detection)
                    _liquidityEngine.OnNewBar(bar.Open, bar.High, bar.Low, bar.Close, _entryBarIndex);

                    // Recalculate value area on bar close
                    if (EnableVolumeProfile)
                        _volumeProfileEngine.RecalculateValueArea();

                    // Update liquidity pools from latest swings
                    UpdateLiquidityPools();

                    // CB6: High volatility check
                    double currentRange = bar.High - bar.Low;
                    double avgRange = _structureEngine.GetAvgBarRange();
                    if (avgRange > 0 && currentRange > avgRange * StrategyParameters.CB6_VOL_SPIKE_MULTIPLIER)
                    {
                        _riskManager?.TriggerCB6_HighVolatility();
                        _stateMachine?.SetHighVolatilityPause();
                    }

                    CheckWarmup();

                    _logger?.Debug($"EntryTF bar #{_entryBarCount}: O={bar.Open} H={bar.High} L={bar.Low} C={bar.Close}");
                }
            }
            catch (Exception ex) { HandleCallbackException(nameof(OnEntryTFBarUpdate), ex); }
        }

        /// <summary>Handles Level 2 DOM updates via symbol.NewLevel2 event.</summary>
        private void OnNewLevel2(Symbol symbol, Level2Quote level2, DOMQuote dom)
        {
            try
            {
                if (!EnableDOMAnalysis || _domEngine == null) return;

                _lastDOMUpdate = DateTime.UtcNow;

                // Get aggregated DOM snapshot from DepthOfMarket
                var depthOfMarket = _symbol?.DepthOfMarket;
                if (depthOfMarket == null) return;

                var domParams = new GetDepthOfMarketParameters
                {
                    GetLevel2ItemsParameters = new GetLevel2ItemsParameters
                    {
                        LevelsCount = StrategyParameters.DOM_LEVELS
                    }
                };

                var collections = depthOfMarket.GetDepthOfMarketAggregatedCollections(domParams);
                if (collections == null) return;

                // Route to DOM engine as sorted arrays
                _domEngine.OnLevel2Update(collections.Bids, collections.Asks, DateTime.UtcNow);

                _logger?.Trace("DOM updated");
            }
            catch (Exception ex) { HandleCallbackException(nameof(OnNewLevel2), ex); }
        }

        /// <summary>Handles new order added events.</summary>
        private void OnOrderAdded(Order order)
        {
            try
            {
                _positionManager?.OnOrderChanged(order);
            }
            catch (Exception ex) { HandleCallbackException(nameof(OnOrderAdded), ex); }
        }

        /// <summary>Handles new position added/changed events.</summary>
        private void OnPositionAdded(Position position)
        {
            try
            {
                if (_riskManager == null || _positionManager == null) return;

                // Update unrealized PnL in risk manager
                if (position != null && position.Symbol?.Id == _symbol?.Id)
                {
                    _riskManager.UpdateUnrealizedPnL(position.GrossPnL.Value);
                    _logger?.Trace($"Position update: Qty={position.Quantity} UnrealizedPnL={position.GrossPnL.Value:F2}");
                }
            }
            catch (Exception ex) { HandleCallbackException(nameof(OnPositionAdded), ex); }
        }

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: STRATEGY METRICS PANEL
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>Provides live metrics to the Quantower strategy runner panel.</summary>
        // NOTE: OnGetMetrics() is the supported Quantower SDK mechanism for exposing
        // custom metrics to the strategy panel. The Obsolete warning is a platform-side
        // annotation; no alternative API exposes per-metric formatted strings in this
        // SDK version, so we suppress it explicitly.
#pragma warning disable CS0618, CS0672
        protected override List<StrategyMetric> OnGetMetrics()
        {
            var result = base.OnGetMetrics();

            try
            {
                if (_stateMachine != null)
                    result.Add(new StrategyMetric
                    {
                        Name = "State",
                        FormattedValue = _stateMachine.CurrentState.ToString()
                    });

                if (_structureEngine != null)
                {
                    var bias = _structureEngine.GetHTFBias();
                    result.Add(new StrategyMetric
                    {
                        Name = "HTF Bias",
                        FormattedValue = bias.ToString()
                    });
                }

                if (_stateMachine != null)
                {
                    var kz = _stateMachine.GetCurrentKillZone();
                    result.Add(new StrategyMetric
                    {
                        Name = "Kill Zone",
                        FormattedValue = $"{kz} ({_stateMachine.MinutesRemainingInKillZone()} min left)"
                    });
                }

                if (_riskManager != null)
                {
                    result.Add(new StrategyMetric
                    {
                        Name = "Daily P&L",
                        FormattedValue = $"${_riskManager.TotalDailyExposure:F2}"
                    });
                    result.Add(new StrategyMetric
                    {
                        Name = "Trades Today",
                        FormattedValue = $"{_riskManager.DailyTradeCount} (W:{_riskManager.DailyWinners} L:{_riskManager.DailyLosers})"
                    });
                    result.Add(new StrategyMetric
                    {
                        Name = "DD Buffer",
                        FormattedValue = $"${_riskManager.DDBuffer:F2} | Floor: ${_riskManager.TrailingDDFloor:F2}"
                    });
                }

                if (_signalAggregator != null)
                {
                    var last = _signalAggregator.LastSignal;
                    result.Add(new StrategyMetric
                    {
                        Name = "Last Signal",
                        FormattedValue = $"{last.AdjustedScore}/{_signalAggregator.EffectiveThreshold} {last.Direction} — {last.Reason}"
                    });
                }

                if (_volumeProfileEngine != null && _volumeProfileEngine.HasData)
                {
                    result.Add(new StrategyMetric
                    {
                        Name = "Session Levels",
                        FormattedValue = $"POC:{_volumeProfileEngine.SessionPOC:F1} VAH:{_volumeProfileEngine.SessionVAH:F1} VAL:{_volumeProfileEngine.SessionVAL:F1}"
                    });
                }

                if (_liquidityEngine != null)
                {
                    result.Add(new StrategyMetric
                    {
                        Name = "Active FVGs",
                        FormattedValue = $"Bull:{_liquidityEngine.ActiveBullFVGCount} Bear:{_liquidityEngine.ActiveBearFVGCount} | Sweep: {_liquidityEngine.GetLastSweepDescription()}"
                    });
                }

                result.Add(new StrategyMetric
                {
                    Name = "Symbol",
                    FormattedValue = $"{SymbolName} | Tick: ${_tickValue} | Warmup: {(_isWarmedUp ? "Ready" : "Waiting")}"
                });
            }
            catch (Exception ex)
            {
                result.Add(new StrategyMetric { Name = "Panel Error", FormattedValue = ex.Message });
            }

            return result;
        }
#pragma warning restore CS0618, CS0672

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: INITIALIZATION SEQUENCE (17 Steps)
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Executes the full 17-step initialization sequence per the spec.
        /// Must complete successfully before any trading activity begins.
        /// </summary>
        private void InitializeStrategy()
        {
            // STEP 1: Initialize logger
            _logger = new StrategyLogger(this.Name, VerboseLogging);
            _logger.Info($"Strategy starting, version {StrategyParameters.VERSION}, {DateTime.UtcNow:O}");

            // STEP 2: Resolve symbol
            _symbol = Core.Instance.GetSymbol(new GetSymbolRequestParameters
            {
                SymbolId = SymbolName
            });

            if (_symbol == null)
            {
                _logger.Critical($"Symbol '{SymbolName}' not found. Aborting.");
                throw new TradingException($"Symbol not found: {SymbolName}", "Initializing");
            }

            // Detect MGC vs GC and set tick parameters
            _isMGC = !EnableGCMode || SymbolName.StartsWith("MGC", StringComparison.OrdinalIgnoreCase);
            _tickSize = _isMGC ? StrategyParameters.MGC_TICK_SIZE : StrategyParameters.GC_TICK_SIZE;
            _tickValue = _isMGC ? StrategyParameters.MGC_TICK_VALUE : StrategyParameters.GC_TICK_VALUE;

            _logger.Info($"Symbol resolved: {_symbol.Name}, isMGC={_isMGC}, tickSize={_tickSize}, tickValue={_tickValue}");

            // STEP 3: Resolve account
            var accounts = Core.Instance.Accounts;
            _account = (accounts != null && accounts.Length > 0) ? accounts[0] : null;
            if (_account == null)
            {
                _logger.Critical("No trading account found. Aborting.");
                throw new TradingException("No account available", "Initializing");
            }
            _logger.Info($"Account resolved: {_account.Name}");

            // STEP 4: Initialize state machine
            _stateMachine = new TradingStateMachine(
                _logger,
                EnableLondonSession,
                EnableNYSession,
                EnablePMSession,
                AllowOutsideKillZones);

            // STEP 5: Initialize engines
            _orderFlowEngine = new OrderFlowEngine(_logger, _isMGC, _tickSize, _tickValue);
            _structureEngine = new MarketStructureEngine(_logger, _tickSize);
            _liquidityEngine = new LiquidityEngine(_logger, _tickSize);
            _domEngine = new DOMAnalysisEngine(_logger, _isMGC, _tickSize);
            _volumeProfileEngine = new VolumeProfileEngine(_logger, _tickSize);

            // STEP 6: Initialize risk layer
            _lucidMonitor = new LucidRuleMonitor(_logger, StrategyParameters.LUCID_CONSISTENCY_RULE_PCT);
            _riskManager = new RiskManager(
                _logger,
                _stateMachine,
                DailyLossLimit,
                DailyLossWarning,
                LucidTrailingDD);

            double initialEquity = _account.Balance;
            _riskManager.Initialize(
                initialEquity,
                onShutdown: () => HandleEmergencyShutdown(),
                onCautious: () => _stateMachine.TryTransition(StrategyState.Cautious, "Daily loss warning level reached"));

            // STEP 7: Initialize signal aggregator
            _signalAggregator = new SignalAggregator(
                _orderFlowEngine,
                _structureEngine,
                _liquidityEngine,
                _domEngine,
                _volumeProfileEngine,
                _riskManager,
                _stateMachine,
                _logger,
                MinSignalScore,
                _tickSize,
                _tickValue,
                TargetTicks,
                StopTicks);

            // STEP 8: Initialize position manager
            _positionManager = new PositionManager(
                _logger,
                _lucidMonitor,
                _riskManager,
                _stateMachine,
                TargetTicks,
                StopTicks,
                _tickSize,
                _tickValue,
                EnablePartialTrail,
                EnableMomentumExit);

            _positionManager.Initialize(_symbol, _account, OnTradeCompleted);

            // STEP 9: Subscribe to bar data for all 3 timeframes using the
            // Symbol.GetHistory(Period, HistoryType, fromTime, toTime) overload
            _htfBars = _symbol.GetHistory(
                new Period(BasePeriod.Minute, HTFBiasTimeframeMinutes),
                HistoryType.Last,
                DateTime.UtcNow.AddDays(-5),
                DateTime.UtcNow);
            _htfBars.NewHistoryItem += OnHTFBarUpdate;

            _midBars = _symbol.GetHistory(
                new Period(BasePeriod.Minute, MidTimeframeMinutes),
                HistoryType.Last,
                DateTime.UtcNow.AddDays(-3),
                DateTime.UtcNow);
            _midBars.NewHistoryItem += OnMidTFBarUpdate;

            _entryBars = _symbol.GetHistory(
                new Period(BasePeriod.Minute, EntryTimeframeMinutes),
                HistoryType.Last,
                DateTime.UtcNow.AddDays(-1),
                DateTime.UtcNow);
            _entryBars.NewHistoryItem += OnEntryTFBarUpdate;

            // STEP 10: Subscribe to tick data for footprint/delta
            _tickData = _symbol.GetHistory(
                Period.TICK1,
                HistoryType.Last,
                DateTime.UtcNow.AddMinutes(-30),
                DateTime.UtcNow);
            _tickData.NewHistoryItem += OnNewTickData;

            // STEP 11: Subscribe to DOM Level 2 data via symbol.NewLevel2
            if (EnableDOMAnalysis)
            {
                _symbol.NewLevel2 += OnNewLevel2;
                _lastDOMUpdate = DateTime.UtcNow;
            }

            // STEP 12: Subscribe to order and position changes via Core events
            Core.Instance.OrderAdded   += OnOrderAdded;
            Core.Instance.PositionAdded += OnPositionAdded;

            // STEP 13: Feed existing historical data into engines to pre-warm
            PrewarmEngines();

            // STEP 14: Transition to INITIALIZING and start warmup counter
            _stateMachine.TryTransition(StrategyState.Initializing, "Strategy started");

            _logger.Info($"Strategy initialization complete. Waiting for warm-up ({StrategyParameters.WARMUP_BARS_REQUIRED} bars per TF).");

            // Log news calendar active times
            if (FlattenBeforeHighImpactNews)
                _logger.Info($"News filter active: {NewsBufferMinutes}min buffer around high-impact events");
        }

        /// <summary>
        /// Pre-warms all engines with existing historical bar data loaded from the subscriptions.
        /// </summary>
        private void PrewarmEngines()
        {
            if (_structureEngine == null || _liquidityEngine == null) return;

            // Feed existing HTF bars
            if (_htfBars != null)
            {
                for (int i = _htfBars.Count - 1; i >= 0; i--)
                {
                    if (_htfBars[i] is HistoryItemBar bar)
                    {
                        _structureEngine.OnNewBar(HTFBiasTimeframeMinutes,
                            bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);
                        _htfBarCount++;
                    }
                }
            }

            // Feed existing MidTF bars
            if (_midBars != null)
            {
                for (int i = _midBars.Count - 1; i >= 0; i--)
                {
                    if (_midBars[i] is HistoryItemBar bar)
                    {
                        _structureEngine.OnNewBar(MidTimeframeMinutes,
                            bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);
                        _midBarCount++;
                    }
                }
            }

            // Feed existing entry TF bars
            if (_entryBars != null)
            {
                for (int i = _entryBars.Count - 1; i >= 0; i--)
                {
                    if (_entryBars[i] is HistoryItemBar bar)
                    {
                        _structureEngine.OnNewBar(EntryTimeframeMinutes,
                            bar.Open, bar.High, bar.Low, bar.Close, bar.Volume);
                        _liquidityEngine.OnNewBar(bar.Open, bar.High, bar.Low, bar.Close, _entryBarIndex++);
                        _entryBarCount++;
                        if (i == 0) { _lastBarHigh = bar.High; _lastBarLow = bar.Low; }
                    }
                }
            }

            // Pre-warm volume profile from tick history
            if (_tickData != null && EnableVolumeProfile && _volumeProfileEngine != null)
            {
                for (int i = _tickData.Count - 1; i >= 0; i--)
                {
                    if (_tickData[i] is HistoryItemLast last)
                        _volumeProfileEngine.OnNewTrade(last.Price, last.Volume);
                }
                _volumeProfileEngine.RecalculateValueArea();
            }

            _logger?.Info($"Pre-warm complete: HTF={_htfBarCount}, Mid={_midBarCount}, Entry={_entryBarCount} bars loaded");
            CheckWarmup();
        }

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: CORE TRADING DECISION
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Main decision loop called after every tick and DOM update.
        /// Implements the entry logic flowchart from Section 18.
        /// </summary>
        private void EvaluateAndTrade()
        {
            if (_stateMachine == null || _signalAggregator == null
                || _positionManager == null || _riskManager == null
                || _domEngine == null || !_isWarmedUp)
                return;

            var state = _stateMachine.CurrentState;

            // Only evaluate when in READY or CAUTIOUS state
            if (state != StrategyState.Ready && state != StrategyState.Cautious)
                return;

            // Check risk manager allowed trading status
            if (!_riskManager.IsAllowedToTrade())
                return;

            // One trade at a time
            if (_positionManager.HasOpenTrade)
                return;

            // Check cooloff expiry — if cooling off has expired, transition back to READY
            if (state == StrategyState.CoolingOff && _stateMachine.IsCoolingOffExpired())
            {
                _stateMachine.TryTransition(StrategyState.Ready, "Cooling off period expired");
                return;
            }

            // Check news pause expiry
            if (state == StrategyState.PausedNews && _stateMachine.IsNewsPauseExpired())
            {
                _stateMachine.TryTransition(StrategyState.Ready, "News pause expired");
                return;
            }

            // Check high vol pause
            if (_stateMachine.IsHighVolatilityPauseExpired() && state != StrategyState.Shutdown)
            {
                // High vol pause has cleared — just log, let normal flow proceed
            }

            // Check for imminent news event — CB7
            if (FlattenBeforeHighImpactNews &&
                NewsEventCalendar.IsHighImpactWindow(DateTime.UtcNow, NewsBufferMinutes))
            {
                if (_positionManager.HasOpenTrade)
                    _positionManager.FlattenForSessionClose();
                _riskManager.TriggerCB7_NewsEvent();
                _stateMachine.TryTransition(StrategyState.PausedNews, "High-impact news event");
                _stateMachine.SetNewsPause(NewsBufferMinutes + 5);
                return;
            }

            // Evaluate composite signal
            var signal = _signalAggregator.EvaluateSignal(
                _currentPrice,
                _positionManager.HasOpenTrade,
                AllowOutsideKillZones,
                MinTradesPerDay);

            // No signal or neutral — nothing to do
            if (signal.Direction == TradeDirection.Neutral || signal.AdjustedScore <= 0)
                return;

            // All guards pass — submit entry
            bool submitted = _positionManager.SubmitEntry(signal, _domEngine);
            if (submitted)
            {
                _stateMachine.TryTransition(StrategyState.InTrade, $"Entry submitted: {signal.Direction} score={signal.AdjustedScore}");
                _logger?.Info($"Trade submitted: {signal.Reason}",
                    new { score = signal.AdjustedScore, kz = signal.ActiveKillZone });
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        // SECTION: HELPER METHODS
        // ═══════════════════════════════════════════════════════════════════════

        /// <summary>Checks if the required number of warm-up bars have been received.</summary>
        private void CheckWarmup()
        {
            if (_isWarmedUp) return;
            if (_htfBarCount >= StrategyParameters.WARMUP_BARS_REQUIRED &&
                _midBarCount >= StrategyParameters.WARMUP_BARS_REQUIRED &&
                _entryBarCount >= StrategyParameters.WARMUP_BARS_REQUIRED)
            {
                _isWarmedUp = true;
                var bias = _structureEngine?.GetHTFBias() ?? HTFBias.Neutral;
                var ddBuffer = _riskManager?.DDBuffer ?? 0;
                _stateMachine?.TryTransition(StrategyState.Ready, "Warm-up complete");
                _logger?.Info($"Strategy fully initialized. HTF Bias: {bias}. DD Buffer: ${ddBuffer:F2}");
            }
        }

        /// <summary>Updates the liquidity engine with latest swing points from structure engine.</summary>
        private void UpdateLiquidityPools()
        {
            if (_structureEngine == null || _liquidityEngine == null) return;
            // This is a simplified bridge — in production, expose HTF/MidTF swing lists from structure engine
            // For now the structure engine maintains swings internally and liquidity engine uses OnNewBar
        }

        /// <summary>Called by PositionManager when a trade closes.</summary>
        private void OnTradeCompleted(double pnlUsd, bool isWin)
        {
            _riskManager?.OnTradeCompleted(pnlUsd, isWin);
            _lucidMonitor?.OnTradeCompleted(pnlUsd);

            if (isWin)
            {
                _stateMachine?.TryTransition(StrategyState.Ready, $"Trade won: ${pnlUsd:F2}");
            }
            else
            {
                _stateMachine?.TryTransition(StrategyState.CoolingOff, $"Trade lost: ${pnlUsd:F2}");
                _stateMachine?.SetCoolingOff(TimeSpan.FromMinutes(StrategyParameters.COOLING_OFF_MINUTES));
            }

            _logger?.Info($"Trade completed: {(isWin ? "WIN" : "LOSS")} ${pnlUsd:F2}",
                new { dailyPnL = _riskManager?.TotalDailyExposure });
        }

        /// <summary>Handles session rollover at 6:00 PM ET.</summary>
        private void OnSessionRollover()
        {
            _logger?.Info("=== SESSION ROLLOVER ===");
            LogDailySummary();

            _orderFlowEngine?.OnSessionReset();
            _volumeProfileEngine?.OnNewSession();
            _riskManager?.OnSessionReset();
            _lucidMonitor?.OnNewSession();

            if (_stateMachine?.CurrentState == StrategyState.Shutdown)
            {
                // New day: reset shutdown state if it was from previous day
                _stateMachine.ForceTransition(StrategyState.Ready, "New session start — daily reset");
                _logger?.Info("New trading day — strategy re-armed");
            }
        }

        /// <summary>Emergency shutdown — closes all positions, halts trading for the day.</summary>
        private void HandleEmergencyShutdown()
        {
            _logger?.Critical("EMERGENCY SHUTDOWN triggered — closing all positions and halting trading");
            _positionManager?.EmergencyClose("Emergency shutdown");
            _stateMachine?.ForceTransition(StrategyState.Shutdown, "Emergency shutdown — daily loss limit hit");
        }

        /// <summary>Logs the daily performance summary.</summary>
        private void LogDailySummary()
        {
            if (_riskManager == null) return;
            _logger?.Info("=== DAILY SUMMARY ===", new
            {
                dailyPnL = _riskManager.TotalDailyExposure,
                trades = _riskManager.DailyTradeCount,
                ddBuffer = _riskManager.DDBuffer,
                ddFloor = _riskManager.TrailingDDFloor,
                consistency = _lucidMonitor?.ConsistencyPercentage
            });
        }

        /// <summary>Unsubscribes from all market data events on stop.</summary>
        private void UnsubscribeAll()
        {
            try
            {
                if (_htfBars != null) _htfBars.NewHistoryItem -= OnHTFBarUpdate;
                if (_midBars != null) _midBars.NewHistoryItem -= OnMidTFBarUpdate;
                if (_entryBars != null) _entryBars.NewHistoryItem -= OnEntryTFBarUpdate;
                if (_tickData != null) _tickData.NewHistoryItem -= OnNewTickData;
                if (_symbol?.DepthOfMarket != null) _symbol.NewLevel2 -= OnNewLevel2;
                Core.Instance.OrderAdded -= OnOrderAdded;
                // OrderUpdated removed - use OrderAdded only;
            }
            catch (Exception ex)
            {
                _logger?.Error($"Error during unsubscribe: {ex.Message}");
            }
        }

        /// <summary>
        /// Handles any exception thrown from a Quantower callback.
        /// Logs the exception, transitions to ERROR state, and closes positions.
        /// Does NOT rethrow — prevents Quantower from killing the strategy thread.
        /// </summary>
        private void HandleCallbackException(string callbackName, Exception ex)
        {
            try
            {
                _logger?.Critical($"Unhandled exception in {callbackName}: {ex.Message}\n{ex.StackTrace}");
                _stateMachine?.ForceTransition(StrategyState.Error, $"Exception in {callbackName}");
                _positionManager?.EmergencyClose($"Callback exception in {callbackName}");
            }
            catch
            {
                // Last resort: log to platform
                Log($"[CRITICAL] Double-fault in HandleCallbackException: {ex.Message}", StrategyLoggingLevel.Error);
            }
        }
    }
}
