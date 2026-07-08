# LucidGoldFlowScalper

`LucidGoldFlowScalper` is a production-grade, algorithmic order flow scalping strategy built for the **Quantower** trading platform using C# (.NET 10). It is designed to navigate and pass the **Lucid Trading 25K Flex Evaluation Account** (and similar prop-firm models) trading **Micro Gold Futures (MGC)** or **Full-size Gold Futures (GC)**.

The strategy's primary directive is **capital preservation**, strictly enforcing non-bypassable circuit breakers and proprietary risk metrics (such as the Lucid trailing drawdown limit) while capitalizing on high-conviction order flow imbalances and liquidity sweeps.

---

## ⚡ Key Features

*   **Multi-Engine Composite Analysis**: Combines five specialized analytics engines into a unified signal score.
*   **Prop-Firm Compliance Guardian**: Automated monitoring of the Lucid trailing drawdown, consistency rules (preventing any single day from exceeding 30% of target profits), and hard daily loss limits.
*   **Adaptive Signal Aggregator**: Dynamically shifts entry score thresholds (e.g., entering "Cautious Mode" after a loss, or relaxing parameters to meet minimum daily trade requirements).
*   **Economic Calendar Filter**: Automatically flattens positions and suspends trading around high-impact macroeconomic releases (e.g., NFP, CPI, FOMC, ISM).
*   **Rigid Kill-Zone Execution**: Restricts trading to high-liquidity windows (London Open, NY Open, NY PM) with cooling-off periods to avoid overtrading.

---

## 🏛️ Strategy Architecture

The codebase is split into modular components, isolating analysis from state, risk, and execution:

```
Quantower Orderflow Algo/
├── Config/
│   └── StrategyParameters.cs       # Central repository of all parameters, thresholds & news schedules
├── Engines/
│   ├── DOMAnalysisEngine.cs        # L2 orderbook wall detection, spoofing warnings & absorption
│   ├── LiquidityEngine.cs          # Swing liquidity sweeps & stacked order tracking
│   ├── MarketStructureEngine.cs    # Multi-timeframe trend (HTF bias) & structural breaks (BOS/CHOCH)
│   ├── OrderFlowEngine.cs          # Footprint cumulative delta, stacked imbalances & volume spikes
│   └── VolumeProfileEngine.cs      # Session POC, VAH/VAL boundaries & value distribution
├── Logging/
│   └── StrategyLogger.cs           # Thread-safe logging to C:\QuantowerLogs
├── Risk/
│   ├── LucidRuleMonitor.cs         # Tracks trailing drawdown & consistency compliance
│   ├── PositionManager.cs          # Standardized target/stop order submission & execution
│   └── RiskManager.cs              # Circuit breaker checks & active risk monitoring
├── Signals/
│   ├── EntrySignal.cs              # Internal representation of buy/sell triggers
│   ├── SignalAggregator.cs         # Mathematical pipeline scoring & vetoes
│   └── TradeSetup.cs               # Container for targets, stops & setup attributes
├── State/
│   └── TradingStateMachine.cs      # Strategy state engine (Init, Trading, Cautious, CircuitBreaker)
└── LucidGoldFlowScalper.cs         # Quantower Strategy Entry-Point (lifecycle and event loop)
```

---

## 🔬 Multi-Engine Scoring System

The **Signal Aggregator** compiles raw data from five engines into a single composite score (`0` to `100`). An entry requires a score $\ge$ **70** (or **80** in cautious mode) alongside matching HTF bias:

| Engine | Primary Contribution | Max Score Weight |
| :--- | :--- | :--- |
| **Order Flow** | Footprint stacked imbalance ratio (3x threshold), cumulative delta acceleration. | **25 points** |
| **DOM L2** | Limit walls detection (MGC: $\ge$ 200, GC: $\ge$ 50 lots), bid-ask imbalance ratio $\ge$ 3.0. | **20 points** |
| **Market Structure** | CHOCH & BOS alignment on intermediate (15m) and entry (3m) charts. | **20 points** |
| **Liquidity** | Sweeps of swing highs/lows and interaction with stacked order liquidity. | **20 points** |
| **Volume Profile** | Interaction relative to Value Area High (VAH) / Value Area Low (VAL). | **15 points** |

### Vetoes & Penalties:
*   **Fake DOM Wall (Spoofing)**: Raw score is penalized by **-20 points** if a wall flashes and vanishes within 5 seconds without trading.
*   **POC Cluster Avoidance**: Raw score is penalized by **-10 points** if price is inside the Point of Control (POC) cluster to prevent trading in chop.
*   **Counter-Trend Veto**: Setup direction *must* align with the 60m HTF bias, unless conviction is exceptionally high ($\ge 85$).

---

## 🛡️ Circuit Breakers (Emergency Halts)

Safety filters are non-bypassable and monitored on every tick:

| Identifier | Name | Condition | Action |
| :--- | :--- | :--- | :--- |
| **CB-1** | Hard Daily Loss | Daily loss exceeds **$100.00** (MGC) or custom parameter. | Absolute strategy shutdown. |
| **CB-2** | Trailing Drawdown | Account balance falls within **$100.00** buffer of Trailing Drawdown Floor. | Absolute strategy shutdown. |
| **CB-3** | Max Single Loss | Any single trade loss exceeds **$50.00** (slippage guard). | Strategy shutdown / manual review. |
| **CB-4** | Rapid Loss | Combined losses exceed **$50.00** in a rolling 20-minute window. | Pauses trading for 90 minutes. |
| **CB-5** | Consecutive Losers | **3 consecutive losses** occur. | Pauses trading for 90 minutes. |
| **CB-6** | Volatility Spike | Real-time ATR exceeds 5x baseline volatility. | Pauses trading for 15 minutes. |

---

## 📅 Kill Zones & Trading Windows

The algorithm targets high-volume sessions and restricts entry outside defined zones (unless explicitly configured):

*   **London Session**: 2:00 AM – 5:00 AM ET (high volatility overlap)
*   **NY Open Session**: 8:30 AM – 11:00 AM ET (wait 20 minutes post-open to avoid open-shakeout)
*   **NY PM Session**: 1:30 PM – 3:30 PM ET (late day trending / squeeze)
*   **Cooling-Off**: Mandates a **5-minute pause** after *any* trade closing.
*   **Macro News Lockout**: Automatically suspends trading **5 minutes before** and **5 minutes after** high-impact announcements (NFP, CPI, Retail Sales, ISM, FOMC releases).

---

## 🛠️ Quantower Setup & Compilation

### Requirements
*   Quantower Trading Platform (v1.146.x or newer)
*   .NET 10 SDK

### Compiling and Loading
1.  Open the workspace in your IDE (VS 2022 or JetBrains Rider).
2.  Restore NuGet packages and confirm reference to `TradingPlatform.BusinessLayer.dll` in your Quantower directory:
    ```xml
    <Reference Include="TradingPlatform.BusinessLayer">
      <HintPath>C:\Quantower\TradingPlatform\v1.146.13\bin\TradingPlatform.BusinessLayer.dll</HintPath>
    </Reference>
    ```
3.  Build the project. The DLL will be outputted directly to the Quantower Script folder:
    ```
    %QuantowerDir%\Settings\Scripts\Strategies\Quantower Orderflow Algo\LucidGoldFlowScalper.dll
    ```
4.  Launch Quantower, open the **Strategy Runner** panel, and load **LucidGoldFlowScalper**.
5.  Configure your parameters (Symbol, Daily Loss Limit, Trailing Drawdown boundaries, etc.) and hit **Start**.

---

## 📝 License

This software is proprietary and confidential. All rights reserved. Authorized for use specifically on evaluation and funded accounts managed by the project author.
