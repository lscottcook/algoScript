# Strategy template

Starting point for a new Quantower strategy: one symbol, entries at set US Eastern times.

## Create a new strategy

```powershell
powershell -ExecutionPolicy Bypass -File .\Template\New-Strategy.ps1 -Name MyStrategy
```

This creates `MyStrategy\` beside `Template\` with the project, namespace, class, assembly,
Quantower output folder (`Settings\Scripts\Strategies\MyStrategy`), order comment tag and CSV
file name renamed.

## Write the strategy

Edit the **STRATEGY LOGIC** section of the `.cs` file:

- `DecideEntry(slot, nowEt, out skipReason)`: called at each entry time. Return `Side.Buy`,
  `Side.Sell`, or `null` with a reason to skip.
- `CheckExit(trade, bar)`: called on each closed 1-minute bar while in a position. Return a
  reason such as `"BAR_STOP"` to close at market, or `null` to hold.

Both can read `ClosedBars` (1-minute OHLCV bars built from trade prints), `LastPrice` and
`TradeSymbol`. Add inputs after the last `[InputParameter]`.

## What it already handles

- Market entry at the exact entry time (missed by more than 60 s = skipped)
- Broker take profit (limit) and stop loss (stop) from the actual entry fill
- Flat time per entry time: cancel orders, close at market
- Rejected closes retried; broker fills that never get reported reconciled against the account
- Account stop loss / take profit vs Starting Balance blocks new entries
- Flatten on strategy stop
- CSV log in Downloads, one row per entry time (traded or skipped)

When Quantower updates, change the version path (e.g. `v1.147.14`) in the template `.csproj`.
That way new strategies start on the new version.
