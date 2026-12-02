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
    /// Micro / mini straddle in up to two daily windows (ET, Monday-Friday):
    ///   - OVERNIGHT: enter 01:00, again at 02:00 if the first is closed, close everything 04:00
    ///                (inputs; blank start = off)
    ///   - MORNING:   enter 09:30, again at 10:00 if the first is closed, close everything 10:30
    ///
    /// At each entry time two market orders go in at once on different
    /// symbols, so the account does not net them together:
    ///   - the micro leg (default 10 contracts, e.g. MNQ) on the chosen side, and
    ///   - the mini leg  (default 1 contract,  e.g. NQ)  on the opposite side.
    /// Each leg carries its own broker-side take profit and stop loss (ticks from the fill,
    /// defaults TP 80 / SL 40). When price runs one way, the losing leg stops out and the winning
    /// leg keeps going to its target.
    ///
    /// At the window's end time any working orders on the two symbols are
    /// cancelled and anything still open is closed at market. Stopping the strategy does the same.
    /// Backup stop (for when the broker TP/SL cannot fill, e.g. a CME volatility halt):
    ///   1. Each open leg is checked every second against its entry price.
    ///   2. At SL + 4 ticks (44 by default) against the entry, a 5-second timer starts.
    ///   3. If the broker stop fills or price comes back during the wait, nothing is done.
    ///   4. Still open after 5 s: that leg's TP/SL are cancelled (the other leg's orders stay).
    ///   5. 0.5 s later a market order closes the leg.
    ///   6. Rejected: a new market order every 5 s, one working at a time, sized from the position.
    ///   7. After 12 rejects in a row, every 30 s instead.
    ///   8. Retrying stops once the leg is flat.
    ///   9. When the straddle finishes, every working order on the account is cancelled.
    /// The broker TP/SL are still sent with every entry, unchanged.
    ///
    /// Second entry (input, default 10:00 ET): if the first straddle is already fully closed at
    /// that moment, a new straddle with the same settings is opened. If the first is still open
    /// then, there is no second straddle that day.
    ///
    /// Log: Downloads\Straddle_trades.csv, one row per straddle. Nothing is saved between runs.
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

        // A second straddle opens at this time only if the first one is already closed. Blank = off.
        [InputParameter("Second entry time if first is closed (ET, HH:mm, blank = off)", 8)]
        public string SecondEntryTimeText = "10:00";

        [InputParameter("End time - close everything (ET, HH:mm or HH:mm:ss)", 9)]
        public string EndTimeText = "10:30";

        // Overnight straddle: same settings, its own start and close-everything time. Blank start = off.
        [InputParameter("Overnight start time (ET, HH:mm, blank = off)", 10)]
        public string OvernightStartText = "01:00";

        // Second overnight straddle, only if the first overnight one is already closed. Blank = off.
        [InputParameter("Overnight second entry time if first is closed (ET, HH:mm, blank = off)", 11)]
        public string OvernightSecondEntryText = "02:00";

        [InputParameter("Overnight end time - close everything (ET, HH:mm)", 12)]
        public string OvernightEndText = "04:00";

        [InputParameter("Take profit (ticks)", 13, 1, 100000, 1, 0)]
        public int TakeProfitTicks = 85;

        [InputParameter("Stop loss (ticks)", 14, 1, 100000, 1, 0)]
        public int StopLossTicks = 40;

        // Used for a fill only when the broker does not report a fee for it (none, or 0).
        [InputParameter("Micro fee per side ($, when broker fee not reported)", 15, 0, 100, 0.01, 2)]
        public double MicroFeePerSide = 0.59;

        [InputParameter("Mini fee per side ($, when broker fee not reported)", 16, 0, 100, 0.01, 2)]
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
        // Backup stop timing (e.g. CME halts, when the broker TP/SL cannot fill).
        private const int BackupWaitSeconds = 5;          // leg past the backup level this long -> take over
        private const int BackupCloseDelayMs = 500;       // after cancelling the leg's TP/SL, before the first close
        private const int BackupRetrySeconds = 5;         // between close attempts
        private const int BackupSlowAfterRejects = 12;    // rejects in a row before slowing down
        private const int BackupSlowRetrySeconds = 30;
        private const int CloseRetrySeconds = 5;
        private const int StopFlattenWaitSeconds = 5;
        // The broker does not always report every exit fill (seen 2026-12-01: account flat, 3 of 10
        // MNQ exits never reported). After this long, flat with no working orders counts as closed.
        private const int EntrySettleSeconds = 5;
        private const int FlatConfirmSeconds = 3;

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
            // Backup stop. TriggerUtc: when price first reached the backup level (MinValue = not armed).
            // Active: the strategy has cancelled this leg's TP/SL and is closing it with its own orders.
            public DateTime BackupTriggerUtc = DateTime.MinValue;
            public bool BackupActive, BackupFlatLogged;
            public string BackupOrderId;                  // the one backup close order allowed at a time
            public double BackupOrderPos;                 // net position when that order was sent
            public int BackupAttempts, BackupRejects;     // rejects = in a row
            public DateTime BackupNextUtc = DateTime.MaxValue;
            // Excursion from the average entry fill while the leg is open, in ticks (+ = in our favor).
            // MAE = worst (0 or below), MFE = best (0 or above). NaN until the first entry fill.
            public double MaeTicks = double.NaN, MfeTicks = double.NaN;
            public bool IsOpen => EntryQty > 0 && ExitQty < EntryQty - 1e-9;
            // ET time of the first entry fill and the first exit fill (MinValue = none yet).
            public DateTime FirstEntryEt = DateTime.MinValue, FirstExitEt = DateTime.MinValue;
        }

        private enum TradeState { Idle, InTrade, Closing, Done }

        // A daily trading window: straddle at Start (and optionally again at Second if the
        // previous one is closed), everything closed at End.
        private sealed class Window
        {
            public string Name;              // "OVERNIGHT" / "MORNING"
            public TimeSpan Start, End;
            public TimeSpan? Second;
            public bool FirstHandled, SecondHandled;   // entry time reached today (entered or skipped)
        }

        private readonly object _sync = new object();
        private bool _stopping, _ready;
        private readonly List<Window> _windows = new List<Window>();
        private Window _active;   // window of the current / last straddle
        private TradeState _state = TradeState.Idle;
        private DateTime _dayEt = DateTime.MinValue;
        private DateTime _enteredEt, _closingStartUtc, _lastCloseRequestUtc = DateTime.MinValue;
        private DateTime _enteredUtc, _flatSinceUtc = DateTime.MinValue;
        private string _skipNote = "";
        private readonly List<Leg> _legs = new List<Leg>();
        private double _cumulativePnl;
        private string _csvPath;
        private System.Timers.Timer _timer;

        public strategyTesting()
        {
            Name = "strategyTesting";
            Description = "Straddle: at the start time buy one symbol and sell the other (default 10 micro vs 1 mini), " +
                          "each with its own TP/SL in ticks; everything is closed at the window's end time. " +
                          "Windows: overnight 01:00-04:00 ET (re-entry at 02:00 if flat) and morning 09:30-10:30 ET (re-entry at 10:00 if flat).";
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
            _windows.Clear();
            if (!TryParseTime(StartTimeText, out TimeSpan start)) { Log($"Start time '{StartTimeText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
            if (!TryParseTime(EndTimeText, out TimeSpan end)) { Log($"End time '{EndTimeText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
            if (end <= start) { Log("End time must be after the start time.", StrategyLoggingLevel.Error); return; }
            TimeSpan? secondTime = null;
            if (!string.IsNullOrWhiteSpace(SecondEntryTimeText))
            {
                if (!TryParseTime(SecondEntryTimeText, out TimeSpan second)) { Log($"Second entry time '{SecondEntryTimeText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
                if (second <= start || second >= end) { Log("Second entry time must be after the start time and before the end time.", StrategyLoggingLevel.Error); return; }
                secondTime = second;
            }
            _windows.Add(new Window { Name = "MORNING", Start = start, End = end, Second = secondTime });

            if (!string.IsNullOrWhiteSpace(OvernightStartText))
            {
                if (!TryParseTime(OvernightStartText, out TimeSpan oStart)) { Log($"Overnight start time '{OvernightStartText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
                if (!TryParseTime(OvernightEndText, out TimeSpan oEnd)) { Log($"Overnight end time '{OvernightEndText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
                if (oEnd <= oStart) { Log("Overnight end time must be after the overnight start time (same ET day).", StrategyLoggingLevel.Error); return; }
                if (oStart < end && start < oEnd) { Log("Overnight window overlaps the morning window.", StrategyLoggingLevel.Error); return; }
                TimeSpan? oSecondTime = null;
                if (!string.IsNullOrWhiteSpace(OvernightSecondEntryText))
                {
                    if (!TryParseTime(OvernightSecondEntryText, out TimeSpan oSecond)) { Log($"Overnight second entry time '{OvernightSecondEntryText}' is not HH:mm or HH:mm:ss.", StrategyLoggingLevel.Error); return; }
                    if (oSecond <= oStart || oSecond >= oEnd) { Log("Overnight second entry time must be after the overnight start time and before the overnight end time.", StrategyLoggingLevel.Error); return; }
                    oSecondTime = oSecond;
                }
                _windows.Add(new Window { Name = "OVERNIGHT", Start = oStart, End = oEnd, Second = oSecondTime });
            }
            _windows.Sort((a, b) => a.Start.CompareTo(b.Start));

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
                $"{(Direction == 0 ? "SELL" : "BUY")} {MiniQty} {MiniSymbol.Name}. Windows (ET): " +
                string.Join("; ", _windows.Select(w => $"{w.Name} enter {w.Start:hh\\:mm\\:ss}" +
                    (w.Second.HasValue ? $", again at {w.Second.Value:hh\\:mm\\:ss} if closed" : "") +
                    $", close all {w.End:hh\\:mm\\:ss}")) + ". " +
                $"TP {TakeProfitTicks} ticks, SL {StopLossTicks} ticks. " +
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
                case TradeState.InTrade:
                    if (tod >= _active.End)
                    {
                        BeginClosing("END_TIME", $"{_active.Name} end time {_active.End:hh\\:mm\\:ss}", nowUtc);
                        return;
                    }
                    SkipEntriesDue(nowEt);
                    ManageInTrade(nowUtc);
                    return;

                case TradeState.Closing:
                    SkipEntriesDue(nowEt);
                    ManageClosing(nowUtc);
                    return;

                default:   // Idle / Done: flat, look for the next entry time
                    TryEntries(nowEt);
                    return;
            }
        }

        // Opens a straddle when a window's entry time arrives and nothing is open.
        private void TryEntries(DateTime nowEt)
        {
            if (!IsTradingDay(_dayEt)) return;
            TimeSpan tod = nowEt.TimeOfDay;
            foreach (Window w in _windows)
            {
                if (!w.FirstHandled && tod >= w.Start)
                {
                    w.FirstHandled = true;
                    if (tod >= w.End || tod > w.Start + EntryLateLimit)
                    {
                        string why = $"strategy was not running at the {w.Start:hh\\:mm\\:ss} start time";
                        Log($"{w.Name} straddle MISSED: {why}.", StrategyLoggingLevel.Info);
                        WriteSkipRow(w, "MISSED", why, nowEt);
                    }
                    else { Enter(nowEt, w); return; }
                }
                if (w.Second.HasValue && !w.SecondHandled && tod >= w.Second.Value)
                {
                    w.SecondHandled = true;
                    if (tod >= w.End || tod > w.Second.Value + EntryLateLimit)
                    {
                        string why = $"strategy was not running at the {w.Second.Value:hh\\:mm\\:ss} second entry time";
                        Log($"{w.Name} second straddle MISSED: {why}.", StrategyLoggingLevel.Info);
                        WriteSkipRow(w, "MISSED", why, nowEt);
                    }
                    else
                    {
                        Log($"{w.Name} second entry time {w.Second.Value:hh\\:mm\\:ss}: previous straddle is closed, opening a new straddle.",
                            StrategyLoggingLevel.Trading);
                        Enter(nowEt, w);
                        return;
                    }
                }
            }
        }

        // A straddle is still open when an entry time arrives: that entry is skipped for today.
        private void SkipEntriesDue(DateTime nowEt)
        {
            TimeSpan tod = nowEt.TimeOfDay;
            foreach (Window w in _windows)
            {
                bool first = !w.FirstHandled && tod >= w.Start;
                bool second = w.Second.HasValue && !w.SecondHandled && tod >= w.Second.Value;
                if (!first && !second) continue;
                if (first) w.FirstHandled = true;
                if (second) w.SecondHandled = true;
                string why = $"{_active?.Name} straddle entered at {_enteredEt:HH:mm:ss} still open " + OpenLegsText();
                Log($"{w.Name} {(second ? "second " : "")}straddle SKIPPED at {nowEt:HH:mm:ss}: {why}.", StrategyLoggingLevel.Info);
                WriteSkipRow(w, "SKIPPED", why, nowEt);
            }
        }

        // What the strategy believes is still open, e.g. "(MICRO 3 of 10 open; account position MNQZ6 3)".
        private string OpenLegsText()
        {
            bool inTrade = _state == TradeState.InTrade || _state == TradeState.Closing;
            var parts = _legs.Where(l => inTrade && l.IsOpen).Select(l => $"{l.Name} {l.EntryQty - l.ExitQty:G} of {l.EntryQty:G} open").ToList();
            var positions = Core.Instance.Positions.Where(p => IsOurAccount(p.Account) && IsOurSymbol(p.Symbol))
                .Select(p => $"{p.Symbol?.Name} {p.Side} {p.Quantity:G}").ToList();
            parts.Add(positions.Count == 0 ? "account flat" : "account position " + string.Join(", ", positions));
            if (Core.Instance.Orders.Any(o => IsOurAccount(o.Account) && IsOurSymbol(o.Symbol) && IsWorking(o)))
                parts.Add("working orders exist");
            return "(" + string.Join("; ", parts) + ")";
        }

        private void RollDayIfNeeded(DateTime nowEt)
        {
            if (nowEt.Date == _dayEt) return;
            if (_state == TradeState.InTrade || _state == TradeState.Closing) return; // finish the open trade first
            _dayEt = nowEt.Date;
            _state = TradeState.Idle;
            _legs.Clear();
            _skipNote = "";
            foreach (Window w in _windows) w.FirstHandled = w.SecondHandled = false;
        }

        // ------------------------------------------------------------------
        // Entry
        // ------------------------------------------------------------------

        private void Enter(DateTime nowEt, Window window)
        {
            _active = window;
            _enteredEt = nowEt;
            string block = "";
            if (!Core.Instance.Connections.All.Any(c => c.State == ConnectionState.Connected)) block = "not connected";
            else if (AnyPositionsOrWorkingOrders()) block = "a position or working order already exists on the micro or mini symbol";
            if (block.Length > 0)
            {
                _state = TradeState.Done;
                _skipNote = block;
                Log($"{window.Name} straddle SKIPPED at {nowEt:HH:mm:ss}: {block}.", StrategyLoggingLevel.Error);
                WriteSkipRow(window, "SKIPPED", block + " " + OpenLegsText(), nowEt);
                return;
            }
            _enteredUtc = DateTime.UtcNow;
            _flatSinceUtc = DateTime.MinValue;

            Side microSide = Direction == 0 ? Side.Buy : Side.Sell;
            Side miniSide = microSide == Side.Buy ? Side.Sell : Side.Buy;
            _legs.Clear();
            _legs.Add(new Leg { Name = "MICRO", Symbol = MicroSymbol, Qty = MicroQty, Side = microSide, FeePerSide = Math.Max(0, MicroFeePerSide) });
            _legs.Add(new Leg { Name = "MINI", Symbol = MiniSymbol, Qty = MiniQty, Side = miniSide, FeePerSide = Math.Max(0, MiniFeePerSide) });
            _state = TradeState.InTrade;

            foreach (Leg leg in _legs) PlaceEntry(leg);

            Log($"{window.Name} straddle ENTERED (close all at {window.End:hh\\:mm\\:ss} ET): " + string.Join(", ", _legs.Select(l =>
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
            foreach (Leg leg in _legs) CheckBackupStop(leg, nowUtc);

            // Both legs filled and both flat (TP/SL hit on each): straddle done.
            if (AnyPositionsOrWorkingOrders()) { _flatSinceUtc = DateTime.MinValue; return; }
            if (_legs.All(l => l.OrderFailed || (l.EntryQty >= l.Qty - 1e-9 && l.ExitQty >= l.EntryQty - 1e-9)))
            {
                FinishDay("BRACKETS");
                return;
            }

            // The account is flat with no working orders, but not every fill was reported by the broker.
            // Trust the account: once it has stayed flat for a few seconds, the straddle is closed.
            if (_flatSinceUtc == DateTime.MinValue) _flatSinceUtc = nowUtc;
            if ((nowUtc - _enteredUtc).TotalSeconds >= EntrySettleSeconds
                && (nowUtc - _flatSinceUtc).TotalSeconds >= FlatConfirmSeconds)
            {
                Log("Account is flat on both symbols with no working orders, but the broker did not report every fill: " +
                    string.Join(", ", _legs.Select(l => $"{l.Name} entries {l.EntryQty:G}/{l.Qty}, exits {l.ExitQty:G}/{l.EntryQty:G}")) +
                    ". Treating the straddle as closed.", StrategyLoggingLevel.Error);
                FinishDay("BRACKETS");
            }
        }

        // ------------------------------------------------------------------
        // Backup stop (broker TP/SL not filling, e.g. during a CME halt)
        // ------------------------------------------------------------------

        // Runs every second for each leg.
        //   1. Watch: compare the open leg's price with its entry.
        //   2. Trigger: StopLoss + BackupStopExtraTicks against the entry starts a BackupWaitSeconds timer.
        //   3. Wait: broker stop fills or price comes back -> timer cleared, nothing done.
        //   4. Cancel: still open after the wait -> cancel this leg's TP/SL only.
        //   5. Close: BackupCloseDelayMs later, a market order sized from the current position.
        //   6-8. ManageBackupClose retries until the leg is flat.
        private void CheckBackupStop(Leg leg, DateTime nowUtc)
        {
            if (leg.EntryQty <= 0) return;
            if (leg.BackupActive) { ManageBackupClose(leg, nowUtc); return; }

            if (Math.Abs(NetPosition(leg.Symbol)) < 1e-9)
            {
                if (leg.BackupTriggerUtc != DateTime.MinValue)
                {
                    leg.BackupTriggerUtc = DateTime.MinValue;
                    Log($"{leg.Name} {leg.Symbol.Name} backup stop: leg closed by the broker during the wait; backup not needed.",
                        StrategyLoggingLevel.Trading);
                }
                return;
            }

            double last = leg.Symbol.Last;
            if (double.IsNaN(last) || last <= 0 || double.IsNaN(leg.EntryFill)) return;
            UpdateExcursion(leg, last);   // in case a trade print was missed
            double ticks = (last - leg.EntryFill) * leg.Dir / leg.Symbol.TickSize;
            int level = StopLossTicks + BackupStopExtraTicks;

            if (ticks > -level)
            {
                if (leg.BackupTriggerUtc != DateTime.MinValue)
                {
                    leg.BackupTriggerUtc = DateTime.MinValue;
                    Log($"{leg.Name} {leg.Symbol.Name} backup stop: price came back to {-ticks:F0} ticks against; timer cleared.",
                        StrategyLoggingLevel.Trading);
                }
                return;
            }

            if (leg.BackupTriggerUtc == DateTime.MinValue)
            {
                leg.BackupTriggerUtc = nowUtc;
                Log($"{leg.Name} {leg.Symbol.Name} backup stop ARMED: {-ticks:F0} ticks against the entry (SL {StopLossTicks}, " +
                    $"backup at {level}). Taking over in {BackupWaitSeconds}s if the broker stop has not filled.",
                    StrategyLoggingLevel.Error);
                return;
            }
            if ((nowUtc - leg.BackupTriggerUtc).TotalSeconds < BackupWaitSeconds) return;

            // Still open after the wait: cancel this leg's TP/SL (the other leg's orders stay), then close it.
            leg.BackupActive = true;
            leg.BackupNextUtc = nowUtc.AddMilliseconds(BackupCloseDelayMs + 1000);   // fallback if the delayed send does not run
            Log($"{leg.Name} {leg.Symbol.Name} backup stop TAKING OVER: still open {BackupWaitSeconds}s after reaching " +
                $"{level} ticks against ({-ticks:F0} now). Cancelling its take profit and stop loss; market close in " +
                $"{BackupCloseDelayMs}ms.", StrategyLoggingLevel.Error);
            CancelWorkingOrders("backup stop", leg.Symbol);

            System.Threading.Tasks.Task.Delay(BackupCloseDelayMs).ContinueWith(_ =>
            {
                if (_stopping) return;
                lock (_sync)
                {
                    if (_stopping || !_legs.Contains(leg) || leg.BackupAttempts > 0) return;
                    if (_state != TradeState.InTrade && _state != TradeState.Closing) return;
                    ManageBackupClose(leg, DateTime.UtcNow, force: true);
                }
            });
        }

        //   6. Retry: a new market order every BackupRetrySeconds while the leg is still open.
        //      Only one backup close order works at a time; each is sized from the current position.
        //   7. Slow down: after BackupSlowAfterRejects rejects in a row, retry every BackupSlowRetrySeconds.
        //   8. Stop when flat.
        private void ManageBackupClose(Leg leg, DateTime nowUtc, bool force = false)
        {
            double pos = NetPosition(leg.Symbol);
            if (Math.Abs(pos) < 1e-9)
            {
                if (!leg.BackupFlatLogged)
                {
                    leg.BackupFlatLogged = true;
                    Log($"{leg.Name} {leg.Symbol.Name} backup stop: leg is flat after {leg.BackupAttempts} close order(s).",
                        StrategyLoggingLevel.Trading);
                }
                return;
            }
            leg.BackupFlatLogged = false;
            if (!force && nowUtc < leg.BackupNextUtc) return;
            int rejectsBefore = leg.BackupRejects;

            // The previous close order: still working -> wait for it (one at a time).
            if (leg.BackupOrderId != null)
            {
                Order prev = Core.Instance.Orders.FirstOrDefault(o => o.Id == leg.BackupOrderId);
                if (prev != null && IsWorking(prev))
                {
                    leg.BackupNextUtc = nowUtc.AddSeconds(BackupInterval(leg));
                    return;
                }
                // Gone without flattening us. If the position did not shrink, the exchange rejected or cancelled it.
                if (Math.Abs(pos) >= Math.Abs(leg.BackupOrderPos) - 1e-9) leg.BackupRejects++;
                else leg.BackupRejects = 0;
                leg.BackupOrderId = null;
            }

            Side side = pos > 0 ? Side.Sell : Side.Buy;
            double qty = Math.Abs(pos);
            leg.BackupAttempts++;
            TradingOperationResult result = Core.Instance.PlaceOrder(new PlaceOrderRequestParameters
            {
                Symbol = leg.Symbol,
                Account = CurrentAccount,
                Side = side,
                Quantity = qty,
                OrderTypeId = OrderType.Market,
                TimeInForce = TimeInForce.Day,
                Comment = $"STRADDLE_{leg.Name}_BACKUP"
            });
            if (result.Status == TradingOperationResultStatus.Success)
            {
                leg.BackupOrderId = result.OrderId;
                leg.BackupOrderPos = pos;
                Log($"{leg.Name} backup close #{leg.BackupAttempts} sent: {side} {qty:G} {leg.Symbol.Name} at market " +
                    $"(order {result.OrderId}).", StrategyLoggingLevel.Trading);
            }
            else
            {
                leg.BackupRejects++;
                Log($"{leg.Name} backup close #{leg.BackupAttempts} REJECTED: {side} {qty:G} {leg.Symbol.Name}: " +
                    $"{result.Message} ({leg.BackupRejects} in a row).", StrategyLoggingLevel.Error);
            }
            if (rejectsBefore < BackupSlowAfterRejects && leg.BackupRejects >= BackupSlowAfterRejects)
                Log($"{leg.Name} backup close: {BackupSlowAfterRejects} rejects in a row; retrying every {BackupSlowRetrySeconds}s.",
                    StrategyLoggingLevel.Error);
            leg.BackupNextUtc = nowUtc.AddSeconds(BackupInterval(leg));
        }

        private static int BackupInterval(Leg leg) =>
            leg.BackupRejects >= BackupSlowAfterRejects ? BackupSlowRetrySeconds : BackupRetrySeconds;

        // Net position on the account for a symbol: + long, - short.
        private double NetPosition(Symbol symbol)
        {
            return Core.Instance.Positions.Where(p => IsOurAccount(p.Account) && SameSymbol(p.Symbol, symbol))
                .Sum(p => p.Side == Side.Buy ? p.Quantity : -p.Quantity);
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
            CloseLegsNotInBackup(reason);
        }

        // End-time / failed-entry close. A leg the backup stop has taken over is left to it, so the two
        // never cancel each other's orders or send two closes for the same position.
        private void CloseLegsNotInBackup(string reason)
        {
            foreach (Symbol s in new[] { MicroSymbol, MiniSymbol })
            {
                if (_legs.Any(l => l.BackupActive && SameSymbol(l.Symbol, s))) continue;
                CancelWorkingOrders(reason, s);
                ClosePositions(reason, s);
            }
        }

        private void ManageClosing(DateTime nowUtc)
        {
            foreach (Leg leg in _legs.Where(l => l.BackupActive)) ManageBackupClose(leg, nowUtc);
            if (AnyPositionsOrWorkingOrders())
            {
                if ((nowUtc - _lastCloseRequestUtc).TotalSeconds >= CloseRetrySeconds)
                    CloseLegsNotInBackup(_skipNote + " retry");
                return;
            }
            // Flat: give the closing executions a few seconds to arrive.
            bool fillsIn = _legs.All(l => l.ExitQty >= l.EntryQty - 1e-9);
            if (fillsIn || (nowUtc - _closingStartUtc).TotalSeconds >= 10)
                FinishDay(_skipNote);
        }

        private void FinishDay(string outcome)
        {
            CancelAllAccountOrders(outcome);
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

            Log($"{_active?.Name} straddle closed ({outcome}): " + string.Join(", ", _legs.Select(l =>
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
            foreach (Leg leg in _legs.Where(l => l.EntryQty > 0 && l.ExitQty > 0 && l.ExitQty < l.EntryQty - 1e-9))
                notes.Add($"{leg.Name}: broker reported exits for only {leg.ExitQty:G} of {leg.EntryQty:G} contracts " +
                          "(account was flat); P&L covers the reported contracts only");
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
                if (_state != TradeState.InTrade && _state != TradeState.Closing) return;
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
                    // Reason per fill: a leg can exit partly at the stop and partly at the target.
                    double ticks = (trade.Price - leg.EntryFill) * leg.Dir / leg.Symbol.TickSize;
                    string reason = leg.BackupActive ? "BACKUP_STOP"
                        : _state == TradeState.Closing ? _skipNote
                        : ticks >= TakeProfitTicks - 1 ? "TAKE_PROFIT"
                        : ticks <= -(StopLossTicks - 1) ? "STOP_LOSS" : "CLOSED";
                    if (leg.ExitReason.Length == 0) leg.ExitReason = reason;
                    else if (!leg.ExitReason.Split('+').Contains(reason)) leg.ExitReason += "+" + reason;
                    Log($"{leg.Name} exit fill ({reason}): {trade.Side} {trade.Quantity} {leg.Symbol.Name} @ {trade.Price}.",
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

        // Backup stop step 9: when a straddle finishes, cancel every working order on the account
        // (all symbols), so no leftover TP/SL or backup close can fill later.
        private void CancelAllAccountOrders(string reason)
        {
            List<Order> working = Core.Instance.Orders.Where(o => IsOurAccount(o.Account) && IsWorking(o)).ToList();
            if (working.Count == 0) return;
            Log($"Straddle finished ({reason}): cancelling {working.Count} working order(s) on the account: " +
                string.Join(", ", working.Select(o => $"{o.Symbol?.Name} {o.Side} {o.OrderTypeId} {o.Id}")) + ".",
                StrategyLoggingLevel.Trading);
            foreach (Order order in working)
            {
                TradingOperationResult result = Core.Instance.CancelOrder((IOrder)order);
                if (result.Status != TradingOperationResultStatus.Success)
                    Log($"Cancel failed (finish): order {order.Id} {order.Symbol?.Name}: {result.Message}", StrategyLoggingLevel.Error);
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
            "date,session,outcome,detail,entry_time,micro_symbol,micro_side,micro_qty,micro_entry,micro_exit,micro_exit_reason,micro_pnl," +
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
                _active?.Name ?? "",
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
            AppendCsv(v);
        }

        // A row for an entry time that did not produce a straddle: no leg data, just the reason.
        private void WriteSkipRow(Window window, string outcome, string detail, DateTime nowEt)
        {
            var v = new List<string>
            {
                _dayEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                window.Name,
                outcome,
                CsvText(detail),
                nowEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            };
            v.AddRange(Enumerable.Repeat("", 2 * 13 + 3));   // 13 columns per leg, then gross / fees / net
            v.Add(Csv(_cumulativePnl));
            AppendCsv(v);
        }

        private void AppendCsv(List<string> values)
        {
            string row = string.Join(",", values);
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
