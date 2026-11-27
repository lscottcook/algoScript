using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using TradingPlatform.BusinessLayer;

namespace strategyTesting
{
    /// <summary>
    /// Micro / mini straddle, one per trading day (ET).
    ///
    /// At the start time (input, default 09:30 ET) two market orders go in at once on different
    /// symbols, so the account does not net them together:
    ///   - the micro leg (default 10 contracts, e.g. MNQ) on the chosen side, and
    ///   - the mini leg  (default 1 contract,  e.g. NQ)  on the opposite side.
    /// Each leg carries its own broker-side take profit and stop loss (ticks from the fill,
    /// defaults TP 80 / SL 40). When price runs one way, the losing leg stops out and the winning
    /// leg keeps going to its target.
    ///
    /// At the end time (input, default 10:15 ET) any working orders on the two symbols are
    /// cancelled and anything still open is closed at market. Stopping the strategy does the same.
    /// Backup: if a leg is past its stop loss by BackupStopExtraTicks (bracket missing or not
    /// filled), the strategy closes that leg at market itself.
    ///
    /// Log: Downloads\Straddle_trades.csv, one row per day traded. Nothing is saved between runs.
    /// </summary>
    public class strategyTesting : Strategy, ICurrentAccount
    {
        [InputParameter("Account", 1)]
        public Account CurrentAccount { get; set; }

        [InputParameter("Micro symbol (e.g. MNQ)", 2)]
        public Symbol MicroSymbol { get; set; }

        [InputParameter("Micro quantity", 3, 1, 1000, 1, 0)]
        public int MicroQty = 10;

        [InputParameter("Mini symbol (e.g. NQ)", 4)]
        public Symbol MiniSymbol { get; set; }

        [InputParameter("Mini quantity", 5, 1, 1000, 1, 0)]
        public int MiniQty = 1;

        [InputParameter("Direction", 6, variants: new object[]
        {
            "Long micro / short mini", 0,
            "Short micro / long mini", 1
        })]
        public int Direction = 0;

        [InputParameter("Start time (ET, HH:mm or HH:mm:ss)", 7)]
        public string StartTimeText = "09:30";

        [InputParameter("End time - close everything (ET, HH:mm or HH:mm:ss)", 8)]
        public string EndTimeText = "10:15";

        [InputParameter("Take profit (ticks)", 9, 1, 100000, 1, 0)]
        public int TakeProfitTicks = 85;

        [InputParameter("Stop loss (ticks)", 10, 1, 100000, 1, 0)]
        public int StopLossTicks = 40;

        // Used for a fill only when the broker does not report a fee for it (none, or 0).
        [InputParameter("Micro fee per side ($, when broker fee not reported)", 11, 0, 100, 0.01, 2)]
        public double MicroFeePerSide = 0.59;

        [InputParameter("Mini fee per side ($, when broker fee not reported)", 12, 0, 100, 0.01, 2)]
        public double MiniFeePerSide = 1.99;

        [InputParameter("Starting Balance", 18)]
        public double StartingBalance { get; set; }

        // ------------------------------------------------------------------
        // Constants
        // ------------------------------------------------------------------

        // Entry is skipped if the strategy was not running within this long after the start time.
        private static readonly TimeSpan EntryLateLimit = TimeSpan.FromSeconds(60);
        // Client-side backup for a missing broker stop: close a leg this many ticks past its SL.
        private const int BackupStopExtraTicks = 4;
        private const int CloseRetrySeconds = 5;
        private const int StopFlattenWaitSeconds = 5;

        // ------------------------------------------------------------------
        // Types / state
        // ------------------------------------------------------------------

        private sealed class Leg
        {
            public string Name;          // "MICRO" / "MINI"
            public Symbol Symbol;
            public int Qty;
            public double FeePerSide;    // fallback when the broker reports no fee
            public int EstimatedFeeFills;
            public Side Side;
            public int Dir => Side == Side.Buy ? 1 : -1;
            public string EntryOrderId;
            public bool OrderFailed;
            public string FailNote = "";
            public double EntryQty, EntryNotional, ExitQty, ExitNotional, Fees;
            public double EntryFill => EntryQty > 0 ? EntryNotional / EntryQty : double.NaN;
            public double ExitFill => ExitQty > 0 ? ExitNotional / ExitQty : double.NaN;
            public string ExitReason = "";
            public bool BackupClosed;
            // Excursion from the average entry fill while the leg is open, in ticks (+ = in our favor).
            // MAE = worst (0 or below), MFE = best (0 or above). NaN until the first entry fill.
            public double MaeTicks = double.NaN, MfeTicks = double.NaN;
            public bool IsOpen => EntryQty > 0 && ExitQty < EntryQty - 1e-9;
            // ET time of the first entry fill and the first exit fill (MinValue = none yet).
            public DateTime FirstEntryEt = DateTime.MinValue, FirstExitEt = DateTime.MinValue;
        }

        private enum TradeState { Idle, InTrade, Closing, Done }

        private readonly object _sync = new object();
        private bool _stopping, _ready;
        private TimeSpan _startTime, _endTime;
        private TradeState _state = TradeState.Idle;
        private DateTime _dayEt = DateTime.MinValue;
        private DateTime _enteredEt, _closingStartUtc, _lastCloseRequestUtc = DateTime.MinValue;
        private string _skipNote = "";
        private readonly List<Leg> _legs = new List<Leg>();
        private double _cumulativePnl;
        private string _csvPath;
        private System.Timers.Timer _timer;

        public strategyTesting()
        {
            Name = "strategyTesting";
            Description = "Straddle: at the start time buy one symbol and sell the other (default 10 micro vs 1 mini), " +
                          "each with its own TP/SL in ticks; everything is closed at the end time.";
        }

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------

        protected override void OnRun()
        {
            _stopping = false;
            _ready = false;

            if (CurrentAccount == null) { Log("Account must be selected.", StrategyLoggingLevel.Error); return; }
            if (MicroSymbol == null || MiniSymbol == null) { Log("Micro and mini symbols must be selected.", StrategyLoggingLevel.Error); return; }
            if (MicroQty < 1 || MiniQty < 1) { Log("Quantities must be at least 1.", StrategyLoggingLevel.Error); return; }
            if (TakeProfitTicks < 1 || StopLossTicks < 1) { Log("Take profit and stop loss must be at least 1 tick.", StrategyLoggingLevel.Error); return; }
            if (!TryParseTime(StartTimeText, out _startTime)) { Log($"Start time '{StartTimeText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
            if (!TryParseTime(EndTimeText, out _endTime)) { Log($"End time '{EndTimeText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
            if (_endTime <= _startTime) { Log("End time must be after the start time.", StrategyLoggingLevel.Error); return; }

            Symbol micro = Core.GetSymbol(MicroSymbol.CreateInfo());
            Symbol mini = Core.GetSymbol(MiniSymbol.CreateInfo());
            if (micro == null || mini == null || micro.TickSize <= 0 || mini.TickSize <= 0)
            {
                Log("Symbol could not be loaded or has an invalid tick size.", StrategyLoggingLevel.Error);
                return;
            }
            if (SameSymbol(micro, mini)) { Log("Micro and mini must be different symbols.", StrategyLoggingLevel.Error); return; }
            MicroSymbol = micro;
            MiniSymbol = mini;

            _csvPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "Straddle_trades.csv");
            try { EnsureHeader(_csvPath, CsvHeader); }
            catch (Exception ex) { Log("CSV setup failed: " + ex.Message, StrategyLoggingLevel.Error); }

            lock (_sync)
            {
                _state = TradeState.Idle;
                _legs.Clear();
                _cumulativePnl = 0;
                _dayEt = DateTime.MinValue;
                RollDayIfNeeded(ToEastern(DateTime.UtcNow));
            }

            Core.Instance.TradeAdded -= OnTradeAdded;
            Core.Instance.TradeAdded += OnTradeAdded;
            foreach (Symbol s in new[] { MicroSymbol, MiniSymbol })
            {
                s.NewLast -= OnNewLast;
                s.NewLast += OnNewLast;
            }

            _ready = true;
            _timer = new System.Timers.Timer(1000) { AutoReset = true };
            _timer.Elapsed += (s, e) => OnTimer();
            _timer.Start();

            Log($"Straddle started. {(Direction == 0 ? "BUY" : "SELL")} {MicroQty} {MicroSymbol.Name} / " +
                $"{(Direction == 0 ? "SELL" : "BUY")} {MiniQty} {MiniSymbol.Name} at {_startTime:hh\\:mm\\:ss} ET, " +
                $"TP {TakeProfitTicks} ticks, SL {StopLossTicks} ticks, close everything at {_endTime:hh\\:mm\\:ss} ET. " +
                $"Tick value: {MicroSymbol.Name} ${TickValue(MicroSymbol):F2}, {MiniSymbol.Name} ${TickValue(MiniSymbol):F2}. Log: {_csvPath}.",
                StrategyLoggingLevel.Info);
        }

        protected override void OnStop()
        {
            _stopping = true;
            _timer?.Stop();
            _timer?.Dispose();
            _timer = null;

            if (_ready) FlattenOnStop();

            Core.Instance.TradeAdded -= OnTradeAdded;
            foreach (Symbol s in new[] { MicroSymbol, MiniSymbol })
                if (s != null) s.NewLast -= OnNewLast;
            Log("Straddle stopped.", StrategyLoggingLevel.Info);
        }

        protected override void OnRemove()
        {
            MicroSymbol = MiniSymbol = null;
            CurrentAccount = null;
        }

        protected override void OnInitializeMetrics(Meter meter)
        {
            base.OnInitializeMetrics(meter);
            meter.CreateObservableCounter("balance",
                () => CurrentAccount.Balance - StartingBalance,
                description: "Balance");
        }

        private void FlattenOnStop()
        {
            lock (_sync)
            {
                if (!AnyPositionsOrWorkingOrders())
                {
                    if (_state == TradeState.InTrade || _state == TradeState.Closing) FinishDay("STOPPED");
                    return;
                }
                Log("Strategy stopped: cancelling orders and closing positions on both symbols.", StrategyLoggingLevel.Trading);
                CancelWorkingOrders("strategy stopped");
                CloseAllPositions("strategy stopped");
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(StopFlattenWaitSeconds);
            while (DateTime.UtcNow < deadline)
            {
                lock (_sync) { if (!AnyPositionsOrWorkingOrders()) break; }
                System.Threading.Thread.Sleep(250);
            }

            lock (_sync)
            {
                bool flat = !AnyPositionsOrWorkingOrders();
                if (_state == TradeState.InTrade || _state == TradeState.Closing) FinishDay("STOPPED" + (flat ? "" : " (not confirmed flat)"));
                if (flat) Log("Strategy stopped: both symbols are flat.", StrategyLoggingLevel.Trading);
                else Log($"Strategy stopped: positions or orders still open after {StopFlattenWaitSeconds}s. Check the platform and flatten manually.",
                         StrategyLoggingLevel.Error);
            }
        }

        // ------------------------------------------------------------------
        // Main loop (1 second)
        // ------------------------------------------------------------------

        private void OnTimer()
        {
            if (_stopping || !_ready) return;
            lock (_sync)
            {
                if (_stopping) return;
                try { Step(DateTime.UtcNow); }
                catch (Exception ex) { Log("Step error: " + ex, StrategyLoggingLevel.Error); }
            }
        }

        private void Step(DateTime nowUtc)
        {
            DateTime nowEt = ToEastern(nowUtc);
            RollDayIfNeeded(nowEt);
            TimeSpan tod = nowEt.TimeOfDay;

            switch (_state)
            {
                case TradeState.Idle:
                    if (!IsTradingDay(_dayEt) || tod < _startTime) return;
                    if (tod >= _endTime || tod > _startTime + EntryLateLimit)
                    {
                        _state = TradeState.Done;
                        Log($"Start time {_startTime:hh\\:mm\\:ss} already passed today; no straddle until the next trading day.",
                            StrategyLoggingLevel.Info);
                        return;
                    }
                    Enter(nowEt);
                    return;

                case TradeState.InTrade:
                    if (tod >= _endTime)
                    {
                        BeginClosing("END_TIME", $"end time {_endTime:hh\\:mm\\:ss}", nowUtc);
                        return;
                    }
                    ManageInTrade(nowUtc);
                    return;

                case TradeState.Closing:
                    ManageClosing(nowUtc);
                    return;
            }
        }

        private void RollDayIfNeeded(DateTime nowEt)
        {
            if (nowEt.Date == _dayEt) return;
            if (_state == TradeState.InTrade || _state == TradeState.Closing) return; // finish the open trade first
            _dayEt = nowEt.Date;
            _state = TradeState.Idle;
            _legs.Clear();
            _skipNote = "";
        }

        // ------------------------------------------------------------------
        // Entry
        // ------------------------------------------------------------------

        private void Enter(DateTime nowEt)
        {
            string block = "";
            if (!Core.Instance.Connections.All.Any(c => c.State == ConnectionState.Connected)) block = "not connected";
            else if (AnyPositionsOrWorkingOrders()) block = "a position or working order already exists on the micro or mini symbol";
            if (block.Length > 0)
            {
                _state = TradeState.Done;
                _skipNote = block;
                Log($"Straddle SKIPPED today: {block}.", StrategyLoggingLevel.Error);
                WriteRow("SKIPPED", block);
                return;
            }

            Side microSide = Direction == 0 ? Side.Buy : Side.Sell;
            Side miniSide = microSide == Side.Buy ? Side.Sell : Side.Buy;
            _legs.Clear();
            _legs.Add(new Leg { Name = "MICRO", Symbol = MicroSymbol, Qty = MicroQty, Side = microSide, FeePerSide = Math.Max(0, MicroFeePerSide) });
            _legs.Add(new Leg { Name = "MINI", Symbol = MiniSymbol, Qty = MiniQty, Side = miniSide, FeePerSide = Math.Max(0, MiniFeePerSide) });
            _enteredEt = nowEt;
            _state = TradeState.InTrade;

            foreach (Leg leg in _legs) PlaceEntry(leg);

            Log("Straddle ENTERED: " + string.Join(", ", _legs.Select(l =>
                    $"{l.Side} {l.Qty} {l.Symbol.Name} (last {Fmt(l.Symbol.Last, "G10")})" +
                    (l.OrderFailed ? $" FAILED: {l.FailNote}" : ""))) +
                $"; TP {TakeProfitTicks}t / SL {StopLossTicks}t on each leg.", StrategyLoggingLevel.Trading);

            if (_legs.All(l => l.OrderFailed))
            {
                _state = TradeState.Done;
                WriteRow("NO_TRADE", "both entry orders failed: " + string.Join("; ", _legs.Select(l => l.FailNote)));
            }
            else if (_legs.Any(l => l.OrderFailed))
            {
                // One side only is not a straddle: flatten the side that went in.
                BeginClosing("ENTRY_FAILED", "one entry order failed: " +
                    string.Join("; ", _legs.Where(l => l.OrderFailed).Select(l => $"{l.Name} {l.FailNote}")), DateTime.UtcNow);
            }
        }

        private void PlaceEntry(Leg leg)
        {
            var p = new PlaceOrderRequestParameters
            {
                Symbol = leg.Symbol,
                Account = CurrentAccount,
                Side = leg.Side,
                Quantity = leg.Qty,
                OrderTypeId = OrderType.Market,
                TimeInForce = TimeInForce.Day,
                Comment = $"STRADDLE_{leg.Name}",
                // Offsets are in ticks from the fill price.
                TakeProfit = SlTpHolder.CreateTP(TakeProfitTicks, PriceMeasurement.Offset),
                StopLoss = SlTpHolder.CreateSL(StopLossTicks, PriceMeasurement.Offset)
            };
            TradingOperationResult result = Core.Instance.PlaceOrder(p);
            if (result.Status != TradingOperationResultStatus.Success)
            {
                leg.OrderFailed = true;
                leg.FailNote = result.Message ?? "order refused";
                return;
            }
            leg.EntryOrderId = result.OrderId;
        }

        // ------------------------------------------------------------------
        // In trade
        // ------------------------------------------------------------------

        private void ManageInTrade(DateTime nowUtc)
        {
            foreach (Leg leg in _legs)
            {
                if (leg.EntryQty <= 0 || leg.BackupClosed || !HasPosition(leg.Symbol)) continue;
                double last = leg.Symbol.Last;
                if (double.IsNaN(last) || last <= 0) continue;
                UpdateExcursion(leg, last);   // backup in case a trade print was missed
                double ticks = (last - leg.EntryFill) * leg.Dir / leg.Symbol.TickSize;
                if (ticks <= -(StopLossTicks + BackupStopExtraTicks))
                {
                    leg.BackupClosed = true;
                    leg.ExitReason = "BACKUP_STOP";
                    Log($"{leg.Name} {leg.Symbol.Name} is {-ticks:F0} ticks against the entry (SL {StopLossTicks}); " +
                        "broker stop did not close it - closing at market.", StrategyLoggingLevel.Error);
                    CancelWorkingOrders("backup stop", leg.Symbol);
                    ClosePositions("backup stop", leg.Symbol);
                }
            }

            // Both legs filled and both flat (TP/SL hit on each): done for the day.
            if (_legs.All(l => l.OrderFailed || (l.EntryQty >= l.Qty - 1e-9 && l.ExitQty >= l.EntryQty - 1e-9))
                && !AnyPositionsOrWorkingOrders())
                FinishDay("BRACKETS");
        }

        // ------------------------------------------------------------------
        // Closing
        // ------------------------------------------------------------------

        private void BeginClosing(string reason, string detail, DateTime nowUtc)
        {
            _state = TradeState.Closing;
            _closingStartUtc = nowUtc;
            _skipNote = reason;
            Log($"Straddle {reason}: {detail}. Cancelling orders and closing at market.", StrategyLoggingLevel.Trading);
            CancelWorkingOrders(reason);
            CloseAllPositions(reason);
        }

        private void ManageClosing(DateTime nowUtc)
        {
            if (AnyPositionsOrWorkingOrders())
            {
                if ((nowUtc - _lastCloseRequestUtc).TotalSeconds >= CloseRetrySeconds)
                {
                    CancelWorkingOrders(_skipNote + " retry");
                    CloseAllPositions(_skipNote + " retry");
                }
                return;
            }
            // Flat: give the closing executions a few seconds to arrive.
            bool fillsIn = _legs.All(l => l.ExitQty >= l.EntryQty - 1e-9);
            if (fillsIn || (nowUtc - _closingStartUtc).TotalSeconds >= 10)
                FinishDay(_skipNote);
        }

        private void FinishDay(string outcome)
        {
            double gross = 0, fees = 0;
            bool missing = false;
            foreach (Leg leg in _legs)
            {
                fees += leg.Fees;
                if (leg.EntryQty <= 0) continue;
                if (double.IsNaN(leg.ExitFill)) { missing = true; continue; }
                gross += LegGross(leg);
            }
            double net = missing ? double.NaN : gross - fees;
            if (!double.IsNaN(net)) _cumulativePnl += net;
            _state = TradeState.Done;

            Log($"Straddle closed ({outcome}): " + string.Join(", ", _legs.Select(l =>
                    $"{l.Name} {l.Side} {l.Qty} {l.Symbol.Name} in {Fmt(l.EntryFill, "G10")} out {Fmt(l.ExitFill, "G10")} " +
                    $"P&L {Fmt(LegGross(l))}{(l.ExitReason.Length > 0 ? " " + l.ExitReason : "")} " +
                    $"(MAE {Fmt(l.MaeTicks, "F0")}t ${Fmt(ExcursionDollars(l, l.MaeTicks))}, " +
                    $"MFE {Fmt(l.MfeTicks, "F0")}t ${Fmt(ExcursionDollars(l, l.MfeTicks))}, " +
                    $"first fill {TimeText(l.FirstEntryEt)}, first exit {TimeText(l.FirstExitEt)})")) +
                $". Gross {Fmt(missing ? double.NaN : gross)}, fees {fees:F2}, net {Fmt(net)}, this run {_cumulativePnl:F2}.",
                StrategyLoggingLevel.Trading);
            var notes = new List<string>();
            foreach (Leg leg in _legs.Where(l => l.OrderFailed))
                notes.Add($"{leg.Name} {leg.Symbol.Name} entry order failed: {leg.FailNote}");
            if (missing) notes.Add("exit fill not seen for a leg; P&L unknown");
            foreach (Leg leg in _legs.Where(l => l.EstimatedFeeFills > 0))
                notes.Add($"{leg.Name} fee estimated at ${leg.FeePerSide:F2}/side on {leg.EstimatedFeeFills} fill(s)");
            WriteRow(outcome, string.Join("; ", notes), missing ? double.NaN : gross, fees, net);
        }

        private double LegGross(Leg leg)
        {
            if (leg.EntryQty <= 0 || double.IsNaN(leg.ExitFill)) return double.NaN;
            double qty = Math.Min(leg.EntryQty, leg.ExitQty);
            return leg.Dir * (leg.ExitFill - leg.EntryFill) / leg.Symbol.TickSize * TickValue(leg.Symbol) * qty;
        }

        // ------------------------------------------------------------------
        // Orders, positions, executions
        // ------------------------------------------------------------------

        // Every trade print on either symbol: update that leg's MAE / MFE while it is open.
        private void OnNewLast(Symbol symbol, Last last)
        {
            if (_stopping || last == null || last.Price <= 0) return;
            lock (_sync)
            {
                Leg leg = _legs.FirstOrDefault(l => SameSymbol(l.Symbol, symbol));
                if (leg != null) UpdateExcursion(leg, last.Price);
            }
        }

        private static void UpdateExcursion(Leg leg, double price)
        {
            if (!leg.IsOpen || double.IsNaN(price) || price <= 0) return;
            double ticks = (price - leg.EntryFill) * leg.Dir / leg.Symbol.TickSize;
            leg.MaeTicks = Math.Min(double.IsNaN(leg.MaeTicks) ? 0 : leg.MaeTicks, ticks);
            leg.MfeTicks = Math.Max(double.IsNaN(leg.MfeTicks) ? 0 : leg.MfeTicks, ticks);
        }

        // Excursion in dollars for the contracts filled (before fees).
        private static double ExcursionDollars(Leg leg, double ticks)
        {
            return double.IsNaN(ticks) || leg.EntryQty <= 0 ? double.NaN : ticks * TickValue(leg.Symbol) * leg.EntryQty;
        }

        // The fill's own time in ET; the time it arrived if the broker sent none.
        private static DateTime FillTimeEt(Trade trade)
        {
            DateTime t = trade.DateTime;
            return ToEastern(t == default ? DateTime.UtcNow : t);
        }

        private void OnTradeAdded(Trade trade)
        {
            if (trade == null || !IsOurAccount(trade.Account) || trade.Price <= 0 || trade.Quantity <= 0) return;
            lock (_sync)
            {
                Leg leg = _legs.FirstOrDefault(l => SameSymbol(l.Symbol, trade.Symbol));
                if (leg == null) return;

                bool isEntry = trade.Side == leg.Side && leg.EntryQty < leg.Qty - 1e-9
                               && (trade.OrderId == leg.EntryOrderId || leg.ExitQty <= 0);
                if (isEntry)
                {
                    leg.EntryQty += trade.Quantity;
                    leg.EntryNotional += trade.Price * trade.Quantity;
                    if (leg.FirstEntryEt == DateTime.MinValue) leg.FirstEntryEt = FillTimeEt(trade);
                    UpdateExcursion(leg, trade.Price);
                    Log($"{leg.Name} entry fill: {trade.Side} {trade.Quantity} {leg.Symbol.Name} @ {trade.Price}.", StrategyLoggingLevel.Trading);
                }
                else if (trade.Side != leg.Side && leg.ExitQty < leg.EntryQty - 1e-9)
                {
                    UpdateExcursion(leg, trade.Price);   // while still open, so the exit price counts
                    leg.ExitQty += trade.Quantity;
                    leg.ExitNotional += trade.Price * trade.Quantity;
                    if (leg.FirstExitEt == DateTime.MinValue) leg.FirstExitEt = FillTimeEt(trade);
                    if (leg.ExitReason.Length == 0)
                    {
                        double ticks = (trade.Price - leg.EntryFill) * leg.Dir / leg.Symbol.TickSize;
                        leg.ExitReason = _state == TradeState.Closing ? _skipNote
                            : ticks >= TakeProfitTicks - 1 ? "TAKE_PROFIT"
                            : ticks <= -(StopLossTicks - 1) ? "STOP_LOSS" : "CLOSED";
                    }
                    Log($"{leg.Name} exit fill ({leg.ExitReason}): {trade.Side} {trade.Quantity} {leg.Symbol.Name} @ {trade.Price}.",
                        StrategyLoggingLevel.Trading);
                }
                else
                {
                    Log($"Unmatched execution on {leg.Symbol.Name}: {trade.Side} {trade.Quantity} @ {trade.Price} (order {trade.OrderId}).",
                        StrategyLoggingLevel.Error);
                    return;
                }
                double fee = PnlNumber(trade, "Fee");
                if (!double.IsNaN(fee) && Math.Abs(fee) > 1e-9)
                    leg.Fees += Math.Abs(fee);
                else
                {
                    // Broker did not report a fee for this fill: use the per-side input.
                    leg.Fees += trade.Quantity * leg.FeePerSide;
                    leg.EstimatedFeeFills++;
                }
            }
        }

        private bool IsOurSymbol(Symbol s) => SameSymbol(s, MicroSymbol) || SameSymbol(s, MiniSymbol);

        private bool AnyPositionsOrWorkingOrders()
        {
            return Core.Instance.Positions.Any(p => IsOurAccount(p.Account) && IsOurSymbol(p.Symbol))
                || Core.Instance.Orders.Any(o => IsOurAccount(o.Account) && IsOurSymbol(o.Symbol) && IsWorking(o));
        }

        private bool HasPosition(Symbol symbol)
        {
            return Core.Instance.Positions.Any(p => IsOurAccount(p.Account) && SameSymbol(p.Symbol, symbol));
        }

        private static bool IsWorking(Order o)
        {
            return o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled;
        }

        private void CancelWorkingOrders(string reason, Symbol only = null)
        {
            foreach (Order order in Core.Instance.Orders
                         .Where(o => IsOurAccount(o.Account) && IsWorking(o)
                                     && (only == null ? IsOurSymbol(o.Symbol) : SameSymbol(o.Symbol, only))).ToList())
            {
                TradingOperationResult result = Core.Instance.CancelOrder((IOrder)order);
                if (result.Status != TradingOperationResultStatus.Success)
                    Log($"Cancel failed ({reason}): order {order.Id} {order.Symbol?.Name}: {result.Message}", StrategyLoggingLevel.Error);
            }
        }

        private void CloseAllPositions(string reason) => ClosePositions(reason, null);

        private void ClosePositions(string reason, Symbol only)
        {
            _lastCloseRequestUtc = DateTime.UtcNow;
            foreach (Position p in Core.Instance.Positions
                         .Where(p => IsOurAccount(p.Account)
                                     && (only == null ? IsOurSymbol(p.Symbol) : SameSymbol(p.Symbol, only))).ToList())
            {
                TradingOperationResult result = Core.Instance.ClosePosition(p);
                if (result.Status == TradingOperationResultStatus.Success)
                    Log($"Close requested ({reason}): {p.Symbol?.Name} {p.Side} {p.Quantity}.", StrategyLoggingLevel.Trading);
                else
                    Log($"Close refused ({reason}): {p.Symbol?.Name} {p.Side} {p.Quantity}: {result.Message}. Will retry.",
                        StrategyLoggingLevel.Error);
            }
        }

        private bool IsOurAccount(Account account)
        {
            return account != null && CurrentAccount != null
                && (ReferenceEquals(account, CurrentAccount) || account.Id == CurrentAccount.Id);
        }

        private static bool SameSymbol(Symbol a, Symbol b)
        {
            return a != null && b != null && (ReferenceEquals(a, b) || a.Id == b.Id);
        }

        private static double TickValue(Symbol s)
        {
            double v = s.GetTickCost(s.Last);
            return double.IsNaN(v) || v <= 0 ? s.GetTickCost(1) : v;
        }

        // ------------------------------------------------------------------
        // CSV log
        // ------------------------------------------------------------------

        private const string CsvHeader =
            "date,outcome,detail,entry_time,micro_symbol,micro_side,micro_qty,micro_entry,micro_exit,micro_exit_reason,micro_pnl," +
            "micro_mae_ticks,micro_mfe_ticks,micro_mae,micro_mfe,micro_entry_time,micro_exit_time," +
            "mini_symbol,mini_side,mini_qty,mini_entry,mini_exit,mini_exit_reason,mini_pnl," +
            "mini_mae_ticks,mini_mfe_ticks,mini_mae,mini_mfe,mini_entry_time,mini_exit_time,gross_pnl,fees,net_pnl,run_pnl_after";

        private void WriteRow(string outcome, string detail, double gross = double.NaN, double fees = double.NaN, double net = double.NaN)
        {
            Leg micro = _legs.FirstOrDefault(l => l.Name == "MICRO");
            Leg mini = _legs.FirstOrDefault(l => l.Name == "MINI");
            var v = new List<string>
            {
                _dayEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                outcome,
                CsvText(detail),
                _legs.Count == 0 ? "" : _enteredEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            };
            foreach (Leg l in new[] { micro, mini })
            {
                v.Add(l?.Symbol?.Name ?? "");
                v.Add(l == null ? "" : l.Side.ToString());
                v.Add(l == null ? "" : l.Qty.ToString(CultureInfo.InvariantCulture));
                v.Add(Csv(l?.EntryFill, "G10"));
                v.Add(Csv(l?.ExitFill, "G10"));
                v.Add(l?.ExitReason ?? "");
                v.Add(Csv(l == null ? (double?)null : LegGross(l)));
                v.Add(Csv(l?.MaeTicks, "F1"));
                v.Add(Csv(l?.MfeTicks, "F1"));
                v.Add(Csv(l == null ? (double?)null : ExcursionDollars(l, l.MaeTicks)));
                v.Add(Csv(l == null ? (double?)null : ExcursionDollars(l, l.MfeTicks)));
                v.Add(l == null || l.FirstEntryEt == DateTime.MinValue ? "" : TimeText(l.FirstEntryEt));
                v.Add(l == null || l.FirstExitEt == DateTime.MinValue ? "" : TimeText(l.FirstExitEt));
            }
            v.Add(Csv(gross));
            v.Add(Csv(fees));
            v.Add(Csv(net));
            v.Add(Csv(_cumulativePnl));
            string row = string.Join(",", v);
            try { File.AppendAllText(_csvPath, row + Environment.NewLine); }
            catch (Exception ex) { Log("CSV write failed: " + ex.Message + " | row: " + row, StrategyLoggingLevel.Error); }
        }

        // Writes the header to a new file; an existing file with a different header is archived first.
        private static void EnsureHeader(string path, string header)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                if (string.Equals(File.ReadLines(path).FirstOrDefault(), header, StringComparison.Ordinal)) return;
                File.Move(path, Path.Combine(Path.GetDirectoryName(path),
                    Path.GetFileNameWithoutExtension(path) + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv"));
            }
            File.AppendAllText(path, header + Environment.NewLine);
        }

        // Broker fee members may be plain numbers or PnL items with a Value; NaN if unavailable.
        private static double PnlNumber(object o, string name)
        {
            try
            {
                object v = o?.GetType().GetProperty(name)?.GetValue(o);
                if (v == null) return double.NaN;
                object inner = v.GetType().GetProperty("Value")?.GetValue(v);
                return Convert.ToDouble(inner ?? v, CultureInfo.InvariantCulture);
            }
            catch { return double.NaN; }
        }

        private static string Csv(double? value, string format = "F2")
        {
            return value == null || double.IsNaN(value.Value) || double.IsInfinity(value.Value)
                ? "" : value.Value.ToString(format, CultureInfo.InvariantCulture);
        }

        private static string CsvText(string text)
        {
            return string.IsNullOrEmpty(text) ? "" : "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        private static string TimeText(DateTime et)
        {
            return et == DateTime.MinValue ? "n/a" : et.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        }

        private static string Fmt(double value, string format = "F2")
        {
            return double.IsNaN(value) ? "n/a" : value.ToString(format, CultureInfo.InvariantCulture);
        }

        // ------------------------------------------------------------------
        // Time
        // ------------------------------------------------------------------

        private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        private static DateTime ToEastern(DateTime utc)
        {
            DateTime normalized = utc.Kind == DateTimeKind.Utc ? utc
                : utc.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(utc, DateTimeKind.Utc)
                : utc.ToUniversalTime();
            return TimeZoneInfo.ConvertTimeFromUtc(normalized, Eastern);
        }

        private static bool TryParseTime(string text, out TimeSpan value)
        {
            string[] formats = { @"h\:mm", @"hh\:mm", @"h\:mm\:ss", @"hh\:mm\:ss" };
            return TimeSpan.TryParseExact((text ?? "").Trim(), formats, CultureInfo.InvariantCulture, out value)
                   && value >= TimeSpan.Zero && value < TimeSpan.FromDays(1);
        }

        private static bool IsTradingDay(DateTime dateEt)
        {
            return dateEt != DateTime.MinValue
                && dateEt.DayOfWeek != DayOfWeek.Saturday && dateEt.DayOfWeek != DayOfWeek.Sunday;
        }
    }
}
