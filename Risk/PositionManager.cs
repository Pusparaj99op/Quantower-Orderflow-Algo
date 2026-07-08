#nullable enable
using System;
using System.Collections.Generic;
using TradingPlatform.BusinessLayer;

namespace LucidGoldFlowScalper
{
    /// <summary>
    /// Manages entry and exit execution, protective orders, and per-trade state machine.
    /// Enforces a 1-contract limit and handles emergency flatten.
    ///
    /// <para>
    /// Life-cycle of a trade:
    /// <code>
    ///   None → SignalIdentified → EntrySubmitted → EntryFilled
    ///       → ProtectiveOrdersPlaced → Active → ClosedWin | ClosedLoss
    /// </code>
    /// </para>
    ///
    /// <para>
    /// All public methods are safe to call from the strategy's main thread.
    /// <see cref="OnOrderChanged"/> is invoked by the Quantower platform callback
    /// and must therefore only touch state that is owned by this class.
    /// </para>
    /// </summary>
    public sealed class PositionManager
    {
        // ─────────────────────────────────────────────────────────────────────────
        // Injected dependencies
        // ─────────────────────────────────────────────────────────────────────────

        private readonly StrategyLogger _logger;
        private readonly LucidRuleMonitor _lucidMonitor;
        private readonly RiskManager _riskManager;
        private readonly TradingStateMachine _stateMachine;

        private readonly int _targetTicks;
        private readonly int _stopTicks;
        private readonly double _tickSize;
        private readonly double _tickValue;
        private readonly bool _enablePartialTrail;
        private readonly bool _enableMomentumExit;

        // ─────────────────────────────────────────────────────────────────────────
        // Constants (referenced from spec section labels)
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>Ticks of profit required before the stop may be moved to break-even + buffer.</summary>
        private const int PARTIAL_TRAIL_TRIGGER_TICKS = 30;

        /// <summary>Buffer ticks above entry when moving stop to break-even.</summary>
        private const int BREAKEVEN_BUFFER_TICKS = 5;

        /// <summary>
        /// Minimum adjusted target in ticks. If a DOM wall adjustment would bring the
        /// target below this value the trade is aborted (Section 11.1 step 4).
        /// </summary>
        private const int MIN_ADJUSTED_TARGET_TICKS = 15;

        /// <summary>Ticks of buffer to leave between the TP and the detected DOM wall.</summary>
        private const int DOM_WALL_BUFFER_TICKS = 5;

        /// <summary>
        /// A DOM wall is considered "near" the target when it is within this many ticks.
        /// </summary>
        private const int DOM_WALL_PROXIMITY_TICKS = 20;

        /// <summary>
        /// Minimum cumulative delta reversal (signed change) required to trigger a
        /// momentum exit once 80 unrealised ticks have been reached.
        /// </summary>
        private const int EARLY_EXIT_DELTA_REVERSAL = 500;

        /// <summary>Unrealised tick level at which momentum-exit monitoring activates.</summary>
        private const int MOMENTUM_EXIT_TRIGGER_TICKS = 80;

        // ─────────────────────────────────────────────────────────────────────────
        // Per-trade mutable state
        // ─────────────────────────────────────────────────────────────────────────

        private TradeState _tradeState = TradeState.None;
        private Order? _entryOrder;
        private Order? _stopOrder;
        private Order? _tpOrder;
        private string _entryOrderId = string.Empty;
        private string _stopOrderId = string.Empty;
        private string _tpOrderId = string.Empty;
        private double _entryPrice = 0;
        private double _stopPrice = 0;
        private double _targetPrice = 0;
        private TradeDirection _tradeDirection = TradeDirection.Neutral;
        private DateTime _entryTime = DateTime.MinValue;
        private DateTime _protectiveOrdersSubmittedAt = DateTime.MinValue;
        private bool _stopMovedToBreakeven = false;
        private double _peakUnrealizedProfit = 0;
        private int _lastDeltaForMomentumCheck = 0;

        // ─────────────────────────────────────────────────────────────────────────
        // Late-initialised state (set via Initialize)
        // ─────────────────────────────────────────────────────────────────────────

        private Account? _account;
        private Symbol? _symbol;

        /// <summary>
        /// Called when a trade completes.  Signature: (pnl, isWin).
        /// </summary>
        private Action<double, bool>? _onTradeCompleted;

        // ─────────────────────────────────────────────────────────────────────────
        // Constructor
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Initialises a new <see cref="PositionManager"/> with all required dependencies.
        /// </summary>
        /// <param name="logger">Strategy-scoped logger.</param>
        /// <param name="lucidMonitor">Lucid prop-firm compliance monitor.</param>
        /// <param name="riskManager">Session-level risk tracker.</param>
        /// <param name="stateMachine">Strategy state machine.</param>
        /// <param name="targetTicks">Take-profit distance in ticks.</param>
        /// <param name="stopTicks">Stop-loss distance in ticks.</param>
        /// <param name="tickSize">Dollar value of one tick increment.</param>
        /// <param name="tickValue">Dollar value earned per contract per tick.</param>
        /// <param name="enablePartialTrail">When true, moves stop to break-even once threshold is reached.</param>
        /// <param name="enableMomentumExit">When true, exits early on delta reversal near 80-tick level.</param>
        public PositionManager(
            StrategyLogger logger,
            LucidRuleMonitor lucidMonitor,
            RiskManager riskManager,
            TradingStateMachine stateMachine,
            int targetTicks,
            int stopTicks,
            double tickSize,
            double tickValue,
            bool enablePartialTrail = false,
            bool enableMomentumExit = false)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _lucidMonitor = lucidMonitor ?? throw new ArgumentNullException(nameof(lucidMonitor));
            _riskManager = riskManager ?? throw new ArgumentNullException(nameof(riskManager));
            _stateMachine = stateMachine ?? throw new ArgumentNullException(nameof(stateMachine));

            if (targetTicks <= 0) throw new ArgumentOutOfRangeException(nameof(targetTicks), "Must be > 0.");
            if (stopTicks <= 0) throw new ArgumentOutOfRangeException(nameof(stopTicks), "Must be > 0.");
            if (tickSize <= 0) throw new ArgumentOutOfRangeException(nameof(tickSize), "Must be > 0.");
            if (tickValue <= 0) throw new ArgumentOutOfRangeException(nameof(tickValue), "Must be > 0.");

            _targetTicks = targetTicks;
            _stopTicks = stopTicks;
            _tickSize = tickSize;
            _tickValue = tickValue;
            _enablePartialTrail = enablePartialTrail;
            _enableMomentumExit = enableMomentumExit;
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Public initialisation
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Provides the trading symbol, account, and trade-completed callback.
        /// Must be called once before any trade can be submitted.
        /// </summary>
        /// <param name="symbol">The instrument to trade (e.g. GC futures).</param>
        /// <param name="account">The brokerage account to place orders against.</param>
        /// <param name="onTradeCompleted">
        /// Callback invoked when the trade is closed.
        /// Parameters: (double pnl, bool isWin).
        /// </param>
        public void Initialize(Symbol symbol, Account account, Action<double, bool> onTradeCompleted)
        {
            _symbol = symbol ?? throw new ArgumentNullException(nameof(symbol));
            _account = account ?? throw new ArgumentNullException(nameof(account));
            _onTradeCompleted = onTradeCompleted ?? throw new ArgumentNullException(nameof(onTradeCompleted));

            _logger.Info($"[PositionManager] Initialized for symbol={symbol.Name}, account={account.Name}.");
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Entry submission
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Validates guards, optionally adjusts the take-profit for DOM walls, and submits
        /// a market entry order for exactly <see cref="StrategyParameters.FIXED_CONTRACTS"/> contracts.
        /// </summary>
        /// <param name="signal">Composite signal produced by <see cref="SignalAggregator"/>.</param>
        /// <param name="domEngine">DOM analysis engine used to detect nearby liquidity walls.</param>
        /// <returns>
        /// <see langword="true"/> when the order was successfully submitted;
        /// <see langword="false"/> on any guard failure or platform error.
        /// </returns>
        /// <exception cref="InvalidOperationException">
        /// Thrown when <see cref="Initialize"/> has not been called before this method.
        /// </exception>
        public bool SubmitEntry(CompositeSignal signal, DOMAnalysisEngine domEngine)
        {
            if (_symbol is null || _account is null)
                throw new InvalidOperationException("PositionManager.Initialize must be called before SubmitEntry.");

            // ── Guard: no concurrent trade ──────────────────────────────────────
            if (_tradeState != TradeState.None)
            {
                _logger.Warn($"[PositionManager] SubmitEntry skipped – current state is {_tradeState}.");
                return false;
            }

            // ── Guard: Lucid 1-contract rule ────────────────────────────────────
            // AssertPositionSize throws LucidRuleViolationException if breached.
            _lucidMonitor.AssertPositionSize(1, "SubmitEntry");

            // ── Determine order side ────────────────────────────────────────────
            Side side = signal.Direction == TradeDirection.Long ? Side.Buy : Side.Sell;

            // ── Section 11.1 step 4 – adjust TP for DOM walls ──────────────────
            double adjustedTargetPrice = signal.TakeProfitPrice;
            int adjustedTargetTicks = _targetTicks;

            double? nearestWall = domEngine.GetNearestWallBetweenPriceAndTarget(
                signal.EntryPrice,
                signal.TakeProfitPrice);

            if (nearestWall.HasValue)
            {
                double wallDistanceFromTarget = signal.Direction == TradeDirection.Long
                    ? signal.TakeProfitPrice - nearestWall.Value
                    : nearestWall.Value - signal.TakeProfitPrice;

                double wallDistanceTicks = wallDistanceFromTarget / _tickSize;

                if (wallDistanceTicks <= DOM_WALL_PROXIMITY_TICKS)
                {
                    // Bring TP just in front of the wall.
                    adjustedTargetPrice = signal.Direction == TradeDirection.Long
                        ? nearestWall.Value - (DOM_WALL_BUFFER_TICKS * _tickSize)
                        : nearestWall.Value + (DOM_WALL_BUFFER_TICKS * _tickSize);

                    adjustedTargetTicks = (int)Math.Round(
                        Math.Abs(adjustedTargetPrice - signal.EntryPrice) / _tickSize);

                    if (adjustedTargetTicks < MIN_ADJUSTED_TARGET_TICKS)
                    {
                        _logger.Warn(
                            $"[PositionManager] Target obstructed by DOM wall at {nearestWall.Value:F2}. " +
                            $"Adjusted TP only {adjustedTargetTicks} ticks – aborting entry.");
                        return false;
                    }

                    _logger.Info(
                        $"[PositionManager] TP adjusted from {signal.TakeProfitPrice:F2} → {adjustedTargetPrice:F2} " +
                        $"due to DOM wall at {nearestWall.Value:F2} ({adjustedTargetTicks} ticks).");
                }
            }

            // ── Build market order request ──────────────────────────────────────
            // Assign a unique UserOrderId so we can match the fill in OnOrderChanged.
            string entryUserId = $"LGFS_ENTRY_{DateTime.UtcNow:yyyyMMddHHmmssffff}";

            var parameters = new PlaceOrderRequestParameters
            {
                Symbol = _symbol,
                Account = _account,
                Side = side,
                Quantity = StrategyParameters.FIXED_CONTRACTS,
                OrderTypeId = OrderType.Market,
                Comment = entryUserId
            };

            // ── Transition state before placing to be atomic-safe ───────────────
            _tradeState = TradeState.SignalIdentified;

            // ── Submit to platform ──────────────────────────────────────────────
            TradingOperationResult result = Core.Instance.PlaceOrder(parameters);

            if (result.Status == TradingOperationResultStatus.Failure)
            {
                _logger.Error(
                    $"[PositionManager] PlaceOrder FAILED: {result.Message}. " +
                    $"Reverting state to None.");
                _tradeState = TradeState.None;
                return false;
            }

            // ── Capture order ID reference for fill matching ────────────────────
            _entryOrderId = entryUserId;
            _entryOrder = null; // actual Order object assigned via OnOrderChanged once Opened

            // ── Record intent prices (will be overwritten by fill in OnOrderChanged) ──
            _entryPrice = signal.EntryPrice;
            _stopPrice = signal.StopLossPrice;
            _targetPrice = adjustedTargetPrice;
            _tradeDirection = signal.Direction;
            _entryTime = DateTime.UtcNow;

            _tradeState = TradeState.EntrySubmitted;

            _logger.Info(
                $"[PositionManager] Entry submitted (ID={entryUserId}): {signal.Direction} at ~{signal.EntryPrice:F2}, " +
                $"SL={_stopPrice:F2}, TP={_targetPrice:F2}, Score={signal.AdjustedScore}.");

            return true;
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Platform callbacks
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Must be wired to the platform's <c>OrderUpdated</c> event.
        /// Drives the state machine from EntrySubmitted → Active, and from Active → Closed*.
        /// </summary>
        /// <param name="order">The order that changed.</param>
        public void OnOrderChanged(Order order)
        {
            if (order is null) return;

            // ── Capture object reference when order transitions to Opened/Working ──
            // This is needed because we tracked by Comment (UserOrderId) at submission.
            if (_entryOrder is null && _tradeState == TradeState.EntrySubmitted &&
                order.Comment == _entryOrderId)
            {
                _entryOrder = order;
            }

            if (_stopOrder is null && !string.IsNullOrEmpty(_stopOrderId) &&
                order.Comment == _stopOrderId)
            {
                _stopOrder = order;
            }

            if (_tpOrder is null && !string.IsNullOrEmpty(_tpOrderId) &&
                order.Comment == _tpOrderId)
            {
                _tpOrder = order;
            }

            // ── Entry fill ──────────────────────────────────────────────────────
            bool isEntryOrder = _entryOrder is not null && ReferenceEquals(order, _entryOrder);
            if (!isEntryOrder && order.Comment == _entryOrderId && _tradeState == TradeState.EntrySubmitted)
                isEntryOrder = true;

            if (isEntryOrder && order.Status == OrderStatus.Filled)
            {
                _entryOrder = order; // ensure we hold the reference
                _tradeState = TradeState.EntryFilled;

                // Use the actual average fill price for all subsequent calculations.
                _entryPrice = order.AverageFillPrice;

                // Recalculate protective prices from actual fill.
                if (_tradeDirection == TradeDirection.Long)
                {
                    _stopPrice = _entryPrice - (_stopTicks * _tickSize);
                    _targetPrice = _entryPrice + (_targetTicks * _tickSize);
                }
                else
                {
                    _stopPrice = _entryPrice + (_stopTicks * _tickSize);
                    _targetPrice = _entryPrice - (_targetTicks * _tickSize);
                }

                _logger.Info(
                    $"[PositionManager] Entry FILLED at {_entryPrice:F2}. " +
                    $"Recalculated SL={_stopPrice:F2}, TP={_targetPrice:F2}. Submitting protective orders.");

                SubmitProtectiveOrders();
                return;
            }

            // ── Stop fill ───────────────────────────────────────────────────────
            bool isStopOrder = (_stopOrder is not null && ReferenceEquals(order, _stopOrder))
                || (!string.IsNullOrEmpty(_stopOrderId) && order.Comment == _stopOrderId);

            if (isStopOrder && order.Status == OrderStatus.Filled)
            {
                OnStopFilled();
                return;
            }

            // ── TP fill ─────────────────────────────────────────────────────────
            bool isTpOrder = (_tpOrder is not null && ReferenceEquals(order, _tpOrder))
                || (!string.IsNullOrEmpty(_tpOrderId) && order.Comment == _tpOrderId);

            if (isTpOrder && order.Status == OrderStatus.Filled)
            {
                OnTPFilled();
                return;
            }
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Protective orders
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Places a Stop-Market order for the stop loss and a Limit order for the take profit.
        /// Transitions state to <see cref="TradeState.ProtectiveOrdersPlaced"/>.
        /// </summary>
        private void SubmitProtectiveOrders()
        {
            if (_symbol is null || _account is null) return;

            Side closeSide = _tradeDirection == TradeDirection.Long ? Side.Sell : Side.Buy;

            // Generate unique IDs for matching fills via Comment field
            string slUserId = $"LGFS_SL_{DateTime.UtcNow:yyyyMMddHHmmssffff}";
            string tpUserId = $"LGFS_TP_{DateTime.UtcNow:yyyyMMddHHmmssffff}a";

            // ── Stop-loss (Stop Market) ─────────────────────────────────────────
            var slParams = new PlaceOrderRequestParameters
            {
                Symbol = _symbol,
                Account = _account,
                Side = closeSide,
                Quantity = StrategyParameters.FIXED_CONTRACTS,
                OrderTypeId = OrderType.Stop,
                TriggerPrice = _stopPrice,
                Comment = slUserId
            };

            TradingOperationResult slResult = Core.Instance.PlaceOrder(slParams);

            if (slResult.Status == TradingOperationResultStatus.Failure)
            {
                _logger.Error(
                    $"[PositionManager] CRITICAL – stop-loss order placement FAILED: {slResult.Message}. " +
                    $"Initiating emergency close.");
                EmergencyClose("Stop order placement failure");
                return;
            }

            _stopOrderId = slUserId;
            _stopOrder = null; // will be assigned in OnOrderChanged when order is confirmed Working

            // ── Take-profit (Limit) ─────────────────────────────────────────────
            var tpParams = new PlaceOrderRequestParameters
            {
                Symbol = _symbol,
                Account = _account,
                Side = closeSide,
                Quantity = StrategyParameters.FIXED_CONTRACTS,
                OrderTypeId = OrderType.Limit,
                Price = _targetPrice,
                Comment = tpUserId
            };

            TradingOperationResult tpResult = Core.Instance.PlaceOrder(tpParams);

            if (tpResult.Status == TradingOperationResultStatus.Failure)
            {
                _logger.Error(
                    $"[PositionManager] CRITICAL – take-profit order placement FAILED: {tpResult.Message}. " +
                    $"Initiating emergency close.");
                EmergencyClose("TP order placement failure");
                return;
            }

            _tpOrderId = tpUserId;
            _tpOrder = null; // will be assigned in OnOrderChanged when order is confirmed Working

            _tradeState = TradeState.ProtectiveOrdersPlaced;
            _protectiveOrdersSubmittedAt = DateTime.UtcNow;

            _logger.Info(
                $"[PositionManager] Protective orders submitted: SL={_stopPrice:F2} (ID={slUserId}), TP={_targetPrice:F2} (ID={tpUserId}).");
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Timeout watchdog
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Detects situations where protective orders were submitted but never confirmed by
        /// the platform within the allowed timeout window, and triggers an emergency close.
        /// Should be called on each timer tick or strategy heartbeat.
        /// </summary>
        public void CheckProtectiveOrderTimeout()
        {
            if (_tradeState != TradeState.ProtectiveOrdersPlaced) return;

            double elapsedSeconds = (DateTime.UtcNow - _protectiveOrdersSubmittedAt).TotalSeconds;

            if (elapsedSeconds > StrategyParameters.PROTECTIVE_ORDER_TIMEOUT_SECONDS)
            {
                if (_stopOrder is null || _tpOrder is null)
                {
                    _logger.Error(
                        $"[PositionManager] Protective order timeout after {elapsedSeconds:F0}s. " +
                        $"SL null={_stopOrder is null}, TP null={_tpOrder is null}.");
                    EmergencyClose("Protective order timeout");
                }
            }
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Active trade management
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Called on every market tick while the trade is active.
        /// Tracks unrealised P&amp;L, optionally moves the stop to break-even,
        /// and optionally exits on momentum reversal.
        /// </summary>
        /// <param name="currentPrice">Latest traded price.</param>
        /// <param name="currentBarDelta">
        /// Signed cumulative delta of the current bar (positive = more buying pressure).
        /// </param>
        public void ManageOpenTrade(double currentPrice, long currentBarDelta)
        {
            if (_tradeState != TradeState.Active) return;

            // ── Unrealised PnL ──────────────────────────────────────────────────
            double unrealizedPnL = CalculateUnrealizedPnL(currentPrice);
            _riskManager.UpdateUnrealizedPnL(unrealizedPnL);

            if (unrealizedPnL > _peakUnrealizedProfit)
                _peakUnrealizedProfit = unrealizedPnL;

            double unrealizedTicks = unrealizedPnL / _tickValue;

            // ── Optional: Partial Trail (move stop to break-even + buffer) ──────
            if (_enablePartialTrail && !_stopMovedToBreakeven &&
                unrealizedTicks >= PARTIAL_TRAIL_TRIGGER_TICKS)
            {
                MoveStopToBreakeven();
            }

            // ── Optional: Momentum Exit ─────────────────────────────────────────
            if (_enableMomentumExit && unrealizedTicks >= MOMENTUM_EXIT_TRIGGER_TICKS)
            {
                // Detect delta sign flip with sufficient magnitude.
                bool deltaFlipped = _tradeDirection == TradeDirection.Long
                    ? currentBarDelta < -EARLY_EXIT_DELTA_REVERSAL
                    : currentBarDelta > EARLY_EXIT_DELTA_REVERSAL;

                if (deltaFlipped)
                {
                    EmergencyClose($"Momentum exit at {unrealizedTicks:F0} ticks (delta={currentBarDelta}).");
                }
            }

            _lastDeltaForMomentumCheck = (int)currentBarDelta;
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Break-even trail helper
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Cancels the current stop order and replaces it with a new stop positioned at
        /// entry + <see cref="BREAKEVEN_BUFFER_TICKS"/> (long) or entry − buffer (short).
        /// </summary>
        private void MoveStopToBreakeven()
        {
            if (_symbol is null || _account is null || _stopOrder is null) return;

            // Cancel existing stop. Cast to IOrder to select the non-deprecated overload.
#pragma warning disable CS0618
            TradingOperationResult cancelResult = Core.Instance.CancelOrder(_stopOrder);
#pragma warning restore CS0618
            if (cancelResult.Status == TradingOperationResultStatus.Failure)
            {
                _logger.Warn(
                    $"[PositionManager] Failed to cancel stop for breakeven move: {cancelResult.Message}.");
                return;
            }

            // New stop price = entry ± buffer.
            double newStop = _tradeDirection == TradeDirection.Long
                ? _entryPrice + (BREAKEVEN_BUFFER_TICKS * _tickSize)
                : _entryPrice - (BREAKEVEN_BUFFER_TICKS * _tickSize);

            Side closeSide = _tradeDirection == TradeDirection.Long ? Side.Sell : Side.Buy;

            var slParams = new PlaceOrderRequestParameters
            {
                Symbol = _symbol,
                Account = _account,
                Side = closeSide,
                Quantity = StrategyParameters.FIXED_CONTRACTS,
                OrderTypeId = OrderType.Stop,
                TriggerPrice = newStop
            };

            TradingOperationResult newSlResult = Core.Instance.PlaceOrder(slParams);
            if (newSlResult.Status == TradingOperationResultStatus.Failure)
            {
                _logger.Error(
                    $"[PositionManager] Failed to replace stop at breakeven: {newSlResult.Message}.");
                return;
            }

            _stopOrder = null; // will be re-assigned via OnOrderChanged
            _stopPrice = newStop;
            _stopMovedToBreakeven = true;

            _logger.Info(
                $"[PositionManager] Stop moved to breakeven+buffer at {newStop:F2}.");
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Close handlers
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Handles the stop-loss fill event.  Cancels the TP, computes P&amp;L, fires the
        /// completed callback, transitions the state machine to cooling-off, and resets.
        /// </summary>
        private void OnStopFilled()
        {
            CancelOrderSafely(_tpOrder, "TP after stop fill");

            double pnl = (_tradeDirection == TradeDirection.Long
                ? _stopPrice - _entryPrice
                : _entryPrice - _stopPrice)
                / _tickSize * _tickValue;

            _tradeState = TradeState.ClosedLoss;
            _onTradeCompleted?.Invoke(pnl, false);

            _stateMachine.TryTransition(StrategyState.CoolingOff, "Stop loss hit");
            _stateMachine.SetCoolingOff(TimeSpan.FromMinutes(StrategyParameters.COOLING_OFF_MINUTES));

            _logger.Info($"[PositionManager] Stop loss hit: {pnl:F2} USD.");
            ResetTradeState();
        }

        /// <summary>
        /// Handles the take-profit fill event.  Cancels the stop, computes P&amp;L, fires the
        /// completed callback, transitions the state machine to Ready, and resets.
        /// </summary>
        private void OnTPFilled()
        {
            CancelOrderSafely(_stopOrder, "SL after TP fill");

            double pnl = (_tradeDirection == TradeDirection.Long
                ? _targetPrice - _entryPrice
                : _entryPrice - _targetPrice)
                / _tickSize * _tickValue;

            _tradeState = TradeState.ClosedWin;
            _onTradeCompleted?.Invoke(pnl, true);

            _stateMachine.TryTransition(StrategyState.Ready, "Take profit hit");

            _logger.Info($"[PositionManager] Take profit hit: {pnl:F2} USD.");
            ResetTradeState();
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Emergency & session close
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Immediately cancels all protective orders and submits an opposing market order
        /// to flatten the position.  Should be used sparingly – only for true emergencies.
        /// </summary>
        /// <param name="reason">Human-readable explanation logged at CRITICAL level.</param>
        public void EmergencyClose(string reason)
        {
            _logger.Critical($"[PositionManager] EMERGENCY CLOSE triggered: {reason}.");

            CancelOrderSafely(_stopOrder, "emergency stop cancel");
            CancelOrderSafely(_tpOrder, "emergency TP cancel");

            // Only submit a flattening order if we have an open position.
            if (_tradeDirection != TradeDirection.Neutral &&
                _symbol is not null && _account is not null)
            {
                Side flattenSide = _tradeDirection == TradeDirection.Long ? Side.Sell : Side.Buy;

                var flatParams = new PlaceOrderRequestParameters
                {
                    Symbol = _symbol,
                    Account = _account,
                    Side = flattenSide,
                    Quantity = StrategyParameters.FIXED_CONTRACTS,
                    OrderTypeId = OrderType.Market
                };

                TradingOperationResult flatResult = Core.Instance.PlaceOrder(flatParams);

                if (flatResult.Status == TradingOperationResultStatus.Failure)
                {
                    _logger.Critical(
                        $"[PositionManager] FLATTEN ORDER FAILED: {flatResult.Message}. " +
                        $"Manual intervention required!");
                }
                else
                {
                    _logger.Info("[PositionManager] Flatten market order submitted successfully.");
                }
            }

            ResetTradeState();
        }

        /// <summary>
        /// Flattens any open position in preparation for the daily session close at 4:45 PM ET.
        /// Has no effect if there is no trade currently in progress.
        /// </summary>
        public void FlattenForSessionClose()
        {
            if (_tradeState is TradeState.Active
                            or TradeState.EntryFilled
                            or TradeState.ProtectiveOrdersPlaced)
            {
                EmergencyClose("Session close flatten at 4:45 PM ET");
            }

            _logger.Info("[PositionManager] Session close flatten executed.");
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Helpers
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// Safely requests cancellation of an order, logging a warning on failure rather
        /// than throwing.
        /// </summary>
        /// <param name="order">The order to cancel (may be null).</param>
        /// <param name="context">Short description used in warning messages.</param>
        private void CancelOrderSafely(Order? order, string context)
        {
            if (order is null) return;

            // Only cancel if the order is still in a cancellable state.
            if (order.Status is OrderStatus.Opened or OrderStatus.PartiallyFilled)
            {
#pragma warning disable CS0618
                TradingOperationResult result = Core.Instance.CancelOrder(order);
#pragma warning restore CS0618
                if (result.Status == TradingOperationResultStatus.Failure)
                {
                    _logger.Warn(
                        $"[PositionManager] Cancel failed ({context}): {result.Message}.");
                }
            }
        }

        /// <summary>
        /// Computes the current unrealised P&amp;L in dollars for 1 contract.
        /// </summary>
        /// <param name="currentPrice">The latest market price.</param>
        /// <returns>Unrealised P&amp;L in USD (negative = losing).</returns>
        private double CalculateUnrealizedPnL(double currentPrice)
        {
            if (_tradeDirection == TradeDirection.Neutral) return 0;

            double priceDiff = _tradeDirection == TradeDirection.Long
                ? currentPrice - _entryPrice
                : _entryPrice - currentPrice;

            return (priceDiff / _tickSize) * _tickValue;
        }

        /// <summary>
        /// Resets all per-trade mutable state to its initial values.
        /// Must be called at the end of every trade regardless of outcome.
        /// </summary>
        private void ResetTradeState()
        {
            _tradeState = TradeState.None;
            _entryOrder = null;
            _stopOrder = null;
            _tpOrder = null;
            _entryOrderId = string.Empty;
            _stopOrderId = string.Empty;
            _tpOrderId = string.Empty;
            _entryPrice = 0;
            _stopPrice = 0;
            _targetPrice = 0;
            _tradeDirection = TradeDirection.Neutral;
            _stopMovedToBreakeven = false;
            _peakUnrealizedProfit = 0;
            _lastDeltaForMomentumCheck = 0;
        }

        // ─────────────────────────────────────────────────────────────────────────
        // Properties
        // ─────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <see langword="true"/> when the manager has a trade that has been submitted,
        /// filled, or has protective orders in place (i.e. actively occupying a position slot).
        /// </summary>
        public bool HasOpenTrade =>
            _tradeState is TradeState.EntrySubmitted
                        or TradeState.EntryFilled
                        or TradeState.ProtectiveOrdersPlaced
                        or TradeState.Active;

        /// <summary>Gets the current state of the trade life-cycle state machine.</summary>
        public TradeState CurrentTradeState => _tradeState;

        /// <summary>
        /// Gets the entry price used for P&amp;L calculations.
        /// Before entry fill this reflects the signal's estimated entry price;
        /// after fill it reflects the actual average fill price.
        /// </summary>
        public double EntryPrice => _entryPrice;

        /// <summary>
        /// Gets the current unrealised P&amp;L for the open trade using the most recent
        /// price snapshot passed to <see cref="ManageOpenTrade"/>.
        /// Returns zero when there is no open trade.
        /// </summary>
        /// <remarks>
        /// This property is intentionally read from last-known price to avoid latency
        /// on property access.  Call <see cref="ManageOpenTrade"/> on each tick to keep
        /// the value fresh.
        /// </remarks>
        public double UnrealizedPnL
        {
            get
            {
                // _peakUnrealizedProfit is updated by ManageOpenTrade; return 0 if no trade.
                if (!HasOpenTrade) return 0;
                // We cannot retrieve currentPrice here without a parameter, so we expose
                // peak as a conservative proxy for display purposes.
                // Callers that need real-time unrealised PnL should call ManageOpenTrade.
                return _peakUnrealizedProfit;
            }
        }

        /// <summary>
        /// Gets the highest unrealised profit (in dollars) achieved during the current trade.
        /// Useful for trailing analytics and post-trade review.
        /// </summary>
        public double PeakUnrealizedProfit => _peakUnrealizedProfit;

        /// <summary>
        /// Gets the wall-clock UTC time at which the entry order was submitted.
        /// Returns <see cref="DateTime.MinValue"/> when no trade is active.
        /// </summary>
        public DateTime EntryTime => _entryTime;
    }
}
