using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TradingPlatform.BusinessLayer;

namespace Template
{
    /// <summary>
    /// STARTER STRATEGY: copy this project to begin a new Quantower strategy.
    ///
    /// Make a new strategy:  powershell -File New-Strategy.ps1 -Name MyStrategy   (in the template folder)
    /// That copies the project and renames the project, namespace, class, output folder, order tag
    /// and CSV file. Then edit only the "STRATEGY LOGIC" section: DecideEntry() and CheckExit().
    ///
    /// What the plumbing does (one symbol, times in US Eastern):
    ///   - At each entry time calls DecideEntry(). A side returned = market order for Quantity.
    ///     An entry time missed by more than 60 s (strategy not running) is skipped.
    ///   - Once the entry fills: broker LIMIT take profit and broker STOP stop loss, measured in ticks
    ///     from the actual fill (0 ticks = that order is not placed).
    ///   - On every closed 1-minute bar (built from trade prints) calls CheckExit(); a reason returned
    ///     closes the position at market (take profit cancelled, stop loss left until flat).
    ///   - At the entry time's flat time: working orders cancelled, position closed at market.
    ///   - When the position is flat, its remaining TP / SL orders are cancelled.
    ///   - Rejected closes are retried every 5 s (every 30 s after 12 rejects in a row).
    ///   - The account position is checked against the reported fills (brokers sometimes drop fill
    ///     reports); when they disagree for 3 s and the account is flat, the account is trusted.
    ///   - Account stop loss / take profit vs Starting Balance: no new entries once hit.
    ///   - Strategy stop: working orders cancelled and positions closed on the symbol.
    ///   - Log: Downloads\&lt;CSV file&gt;, one row per entry time (traded or skipped).
    /// Entry times 18:00 or later trade Sunday-Thursday (Globex evening session); others Monday-Friday.
    /// </summary>
    public class Template : Strategy, ICurrentAccount
    {
        // ------------------------------------------------------------------
        // Inputs (add strategy-specific inputs after the last one)
        // ------------------------------------------------------------------

        [InputParameter("Account", 1)]
        public Account CurrentAccount { get; set; }

        [InputParameter("Symbol", 2)]
        public Symbol TradeSymbol { get; set; }

        [InputParameter("Quantity", 3, 1, 1000, 1, 0)]
        public int Quantity = 1;

        [InputParameter("Direction (used by the example DecideEntry)", 4, variants: new object[]
        {
            "Long", 0,
            "Short", 1
        })]
        public int Direction = 0;

        [InputParameter("Entry times (ET, comma separated)", 5)]
        public string EntryTimesText = "09:30";

        [InputParameter("Flat times (ET, same order as entry times, 00:00 = midnight)", 6)]
        public string FlatTimesText = "10:15";

        [InputParameter("Take profit (ticks from entry fill, 0 = none)", 7, 0, 100000, 1, 0)]
        public int TakeProfitTicks = 40;

        [InputParameter("Stop loss (ticks from entry fill, 0 = none)", 8, 0, 100000, 1, 0)]
        public int StopLossTicks = 20;

        // Used for a fill only when the broker does not report a fee for it (none, or 0).
        [InputParameter("Fee per contract per side ($, when broker fee not reported)", 9, 0, 100, 0.01, 2)]
        public double FeePerSide = 0.62;

        [InputParameter("Starting Balance", 10)]
        public double StartingBalance { get; set; }

        [InputParameter("Account stop loss: no new entries at balance - Starting Balance <= -this ($, 0 = off)", 11, 0, 10000000, 1, 0)]
        public double AccountStopLoss = 0;

        [InputParameter("Account take profit: no new entries at balance - Starting Balance >= this ($, 0 = off)", 12, 0, 10000000, 1, 0)]
        public double AccountTakeProfit = 0;

        [InputParameter("CSV log file name (in Downloads)", 13)]
        public string CsvFileName = "Template_trades.csv";

        // =====================================================================
        // STRATEGY LOGIC: edit this section for a new strategy
        // =====================================================================
        //
        // Data available here (all under the strategy lock; do not block or sleep):
        //   ClosedBars      closed 1-minute bars, oldest first (since the strategy started, last 24 h)
        //   LastPrice       latest trade print on TradeSymbol
        //   TradeSymbol     Bid / Ask / Last / TickSize
        //   slot.Name       the entry time ("09:30"), slot.Entry / slot.Flat as TimeSpans
        //   t.Side, t.Dir (+1 long / -1 short), t.EntryFill, t.MaeTicks, t.MfeTicks, t.EnteredEt

        // Called once at each entry time. Return the side to trade, or null to skip (set skipReason:
        // it goes to the log and the CSV).
        private Side? DecideEntry(Slot slot, DateTime nowEt, out string skipReason)
        {
            skipReason = null;

            // Example filter (replace): skip when the last closed bar's range is under 4 ticks.
            // Bar last = ClosedBars.LastOrDefault();
            // if (last == null) { skipReason = "no 1-minute bar yet"; return null; }
            // if ((last.High - last.Low) / TradeSymbol.TickSize < 4) { skipReason = "last bar range < 4 ticks"; return null; }

            return Direction == 0 ? Side.Buy : Side.Sell;
        }

        // Called on every closed 1-minute bar while the position is open (entry filled). Return a short
        // reason (e.g. "BAR_STOP") to close at market, or null to keep holding. The broker TP / SL
        // orders work independently of this.
        private string CheckExit(OpenTrade t, Bar bar)
        {
            // Example (replace): close when a bar closes 20+ ticks against the entry fill.
            // double ticks = (bar.Close - t.EntryFill) * t.Dir / TradeSymbol.TickSize;
            // if (ticks <= -20) return "BAR_STOP";

            return null;
        }

        // =====================================================================
        // Plumbing below: normally no changes needed
        // =====================================================================

        private const string OrderTag = "Template";           // order comment prefix
        private const int TimerMs = 50;
        private static readonly TimeSpan EntrySpinLead = TimeSpan.FromMilliseconds(40);
        private static readonly TimeSpan EveningFrom = new TimeSpan(18, 0, 0);
        private static readonly TimeSpan EntryLateLimit = TimeSpan.FromSeconds(60);
        private const int EntryFillTimeoutSeconds = 10;
        private const int ProtectRetrySeconds = 5;
        private const int CloseRetrySeconds = 5;
        private const int CloseSlowAfterRejects = 12;
        private const int CloseSlowRetrySeconds = 30;
        private const int CancelWaitMs = 1000;
        private const int MismatchConfirmSeconds = 3;
        private const int EntrySettleSeconds = 5;
        private const int StopFlattenWaitSeconds = 5;
        private const int MaxClosedBars = 1440;
        private const double Eps = 1e-9;

        // ------------------------------------------------------------------
        // Types / state
        // ------------------------------------------------------------------

        private enum Role { Entry, TakeProfit, StopLoss, Close }

        private sealed class OrderRef
        {
            public string Id;
            public OpenTrade Trade;
            public Role Role;
            public string Reason;        // close orders: the close reason
            public double Price, Qty, PosAtSend;
            public DateTime PlacedUtc, CancelUtc = DateTime.MinValue;
            public bool Seen, Gone;
        }

        // An entry time with its flat time.
        private sealed class Slot
        {
            public string Name;
            public TimeSpan Entry, Flat;
            public DateTime HandledDay = DateTime.MinValue;   // ET date the entry time was reached
        }

        // A 1-minute bar built from trade prints, timed by the local clock.
        private sealed class Bar
        {
            public DateTime StartUtc;
            public double Open = double.NaN, High = double.NaN, Low = double.NaN, Close = double.NaN, Volume;
        }

        // One position opened at one entry time on one day.
        private sealed class OpenTrade
        {
            public Slot Slot;
            public DateTime DayEt, EnteredUtc, EnteredEt, EntryDeadlineUtc;
            public Side Side;
            public int Dir => Side == Side.Buy ? 1 : -1;
            public int Qty;
            public double RefPrice = double.NaN;    // price when the entry was sent
            public double PosBefore;                // account position before the entry (missing-fill check)
            public OrderRef Entry, Tp, Sl, Close;
            public bool EntryResolved, EntryFailed;
            public string FailNote = "";
            // Reported fills. Pos is signed (+ long), Cash = -(signed qty * price) summed.
            public double Pos, Cash, EntryQty, EntryNotional, ExitQty, ExitNotional, Fees;
            public int EstimatedFeeFills;
            public double EntryFill => EntryQty > 0 ? EntryNotional / EntryQty : double.NaN;
            public double BasePrice => double.IsNaN(EntryFill) ? RefPrice : EntryFill;
            public double ExitFill => ExitQty > 0 ? ExitNotional / ExitQty : double.NaN;
            public bool ForcedFlat;                 // account flat, broker never reported every exit fill
            public double ForcedMark = double.NaN;
            public double Remaining => ForcedFlat ? 0 : Pos;
            public bool HasPos => Math.Abs(Remaining) > Eps;
            public string Closing;                  // FLAT_TIME / STOPPED / NO_TRADE, null = not closing
            public string CloseReason;              // null = the strategy is not closing the position
            public int CloseAttempts, CloseRejects, ProtectFailures;
            public DateTime CloseNextUtc = DateTime.MinValue, ProtectNextUtc = DateTime.MinValue;
            public bool NoPositionLogged;
            public double CloseRefPrice = double.NaN;
            public string ExitReason = "";
            public double MaeTicks = double.NaN, MfeTicks = double.NaN;
            public DateTime FirstEntryEt = DateTime.MinValue, FirstExitEt = DateTime.MinValue;
            public readonly List<string> Notes = new List<string>();
        }

        private readonly object _sync = new object();
        private bool _stopping, _ready;
        private readonly List<Slot> _slots = new List<Slot>();
        private readonly List<OpenTrade> _open = new List<OpenTrade>();
        private readonly Dictionary<string, OrderRef> _orders = new Dictionary<string, OrderRef>();
        private readonly List<Bar> ClosedBars = new List<Bar>();
        private Bar _bar;
        private double LastPrice = double.NaN;
        private DateTime _mismatchSinceUtc = DateTime.MinValue;
        private bool _mismatchLogged;
        private double _cumulativePnl;
        private string _csvPath;
        private System.Timers.Timer _timer;
        private Thread _fastThread;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        public Template()
        {
            Name = "Template";
            Description = "Starter strategy: market entry at set ET times, broker take profit / stop loss, flat at set times.";
        }

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------

        protected override void OnRun()
        {
            _stopping = false;
            _ready = false;

            if (CurrentAccount == null) { Log("Account must be selected.", StrategyLoggingLevel.Error); return; }
            if (TradeSymbol == null) { Log("Symbol must be selected.", StrategyLoggingLevel.Error); return; }
            if (Quantity < 1) { Log("Quantity must be at least 1.", StrategyLoggingLevel.Error); return; }
            if (!BuildSlots(out string slotError)) { Log(slotError, StrategyLoggingLevel.Error); return; }

            Symbol symbol = Core.GetSymbol(TradeSymbol.CreateInfo());
            if (symbol == null || symbol.TickSize <= 0) { Log("Symbol could not be loaded or has an invalid tick size.", StrategyLoggingLevel.Error); return; }
            TradeSymbol = symbol;

            string file = string.IsNullOrWhiteSpace(CsvFileName) ? Name + "_trades.csv" : CsvFileName.Trim();
            _csvPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", file);
            try { EnsureHeader(_csvPath, CsvHeader); }
            catch (Exception ex) { Log("CSV setup failed: " + ex.Message, StrategyLoggingLevel.Error); }

            lock (_sync)
            {
                _open.Clear();
                _orders.Clear();
                ClosedBars.Clear();
                _bar = null;
                LastPrice = double.NaN;
                _mismatchSinceUtc = DateTime.MinValue;
                _mismatchLogged = false;
                _cumulativePnl = 0;
                // Entry times already past when the strategy starts are not traded today.
                DateTime nowEt = ToEastern(DateTime.UtcNow);
                foreach (Slot d in _slots.Where(d => nowEt.TimeOfDay > d.Entry + EntryLateLimit))
                    d.HandledDay = nowEt.Date;
            }

            Core.Instance.TradeAdded -= OnTradeAdded;
            Core.Instance.TradeAdded += OnTradeAdded;
            TradeSymbol.NewLast -= OnNewLast;
            TradeSymbol.NewLast += OnNewLast;

            _ready = true;
            _timer = new System.Timers.Timer(TimerMs) { AutoReset = true };
            _timer.Elapsed += (s, e) => OnTimer();
            _timer.Start();
            _fastThread = new Thread(FastLoop) { IsBackground = true, Name = Name + " entry", Priority = ThreadPriority.AboveNormal };
            _fastThread.Start();

            Log($"{Name} started on {TradeSymbol.Name} x{Quantity}. Times (ET): " +
                string.Join("; ", _slots.Select(d => $"{d.Name} enter {d.Entry:hh\\:mm\\:ss}, flat {d.Flat:hh\\:mm\\:ss}")) +
                $". TP {(TakeProfitTicks > 0 ? TakeProfitTicks + "t" : "none")}, SL {(StopLossTicks > 0 ? StopLossTicks + "t" : "none")}. " +
                $"Tick value ${TickValue(TradeSymbol):F2}. " +
                (AccountStopLoss <= 0 ? "Account stop loss off. " : $"Account stop loss at {StartingBalance - AccountStopLoss:F2}. ") +
                (AccountTakeProfit <= 0 ? "Account take profit off. " : $"Account take profit at {StartingBalance + AccountTakeProfit:F2}. ") +
                $"Balance now {CurrentAccount.Balance:F2}. Log: {_csvPath}.",
                StrategyLoggingLevel.Info);
            if ((AccountStopLoss > 0 || AccountTakeProfit > 0) && StartingBalance <= 0)
                Log("Account stop loss and take profit are OFF: Starting Balance is not set.", StrategyLoggingLevel.Error);
        }

        protected override void OnStop()
        {
            _stopping = true;
            _timer?.Stop();
            _timer?.Dispose();
            _timer = null;
            _wake.Set();
            if (_fastThread != null && _fastThread != Thread.CurrentThread) _fastThread.Join(2000);
            _fastThread = null;

            if (_ready) FlattenOnStop();

            Core.Instance.TradeAdded -= OnTradeAdded;
            if (TradeSymbol != null) TradeSymbol.NewLast -= OnNewLast;
            Log($"{Name} stopped.", StrategyLoggingLevel.Info);
        }

        protected override void OnRemove()
        {
            TradeSymbol = null;
            CurrentAccount = null;
        }

        protected override void OnInitializeMetrics(Meter meter)
        {
            base.OnInitializeMetrics(meter);
            meter.CreateObservableCounter("balance",
                () => CurrentAccount == null ? 0 : CurrentAccount.Balance - StartingBalance,
                description: "Balance");
        }

        private bool BuildSlots(out string error)
        {
            error = "";
            _slots.Clear();
            string[] entries = SplitList(EntryTimesText), flats = SplitList(FlatTimesText);
            if (entries.Length == 0) { error = "At least one entry time is needed."; return false; }
            if (entries.Length != flats.Length) { error = $"{entries.Length} entry times but {flats.Length} flat times; they must pair up."; return false; }
            for (int i = 0; i < entries.Length; i++)
            {
                if (!TryParseTime(entries[i], out TimeSpan entry)) { error = $"Entry time '{entries[i]}' is not HH:mm or HH:mm:ss."; return false; }
                if (!TryParseTime(flats[i], out TimeSpan flat)) { error = $"Flat time '{flats[i]}' is not HH:mm or HH:mm:ss."; return false; }
                if (flat == TimeSpan.Zero) flat = TimeSpan.FromDays(1);   // 00:00 = midnight at the end of the entry day
                if (flat <= entry) { error = $"Flat time {flats[i]} must be after entry time {entries[i]} (same ET day, or 00:00 for midnight)."; return false; }
                string name = entry.ToString(entry.Seconds == 0 ? @"hh\:mm" : @"hh\:mm\:ss", CultureInfo.InvariantCulture);
                if (_slots.Any(d => d.Entry == entry)) { error = $"Entry time {name} is listed twice."; return false; }
                _slots.Add(new Slot { Name = name, Entry = entry, Flat = flat });
            }
            _slots.Sort((a, b) => a.Entry.CompareTo(b.Entry));
            return true;
        }

        private void FlattenOnStop()
        {
            lock (_sync)
            {
                if (!AnyPositionsOrWorkingOrders())
                {
                    foreach (OpenTrade t in _open.ToList()) Finish(t, "STOPPED");
                    return;
                }
                Log("Strategy stopped: cancelling orders and closing positions.", StrategyLoggingLevel.Trading);
                foreach (OpenTrade t in _open) t.Closing = "STOPPED";
                CancelWorkingOrders("strategy stopped");
                CloseAllPositions("strategy stopped");
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(StopFlattenWaitSeconds);
            while (DateTime.UtcNow < deadline)
            {
                lock (_sync) { if (!AnyPositionsOrWorkingOrders()) break; }
                Thread.Sleep(250);
            }

            lock (_sync)
            {
                bool flat = !AnyPositionsOrWorkingOrders();
                foreach (OpenTrade t in _open.ToList()) Finish(t, "STOPPED" + (flat ? "" : " (not confirmed flat)"));
                if (flat) Log("Strategy stopped: flat.", StrategyLoggingLevel.Trading);
                else Log($"Strategy stopped: positions or orders still open after {StopFlattenWaitSeconds}s. Check the platform and flatten manually.",
                         StrategyLoggingLevel.Error);
            }
        }

        // ------------------------------------------------------------------
        // Main loop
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

        // Fires entries at the exact entry time (the timer alone can be up to TimerMs late) and runs a
        // step straight after an entry fill so the TP / SL go out without waiting for the timer.
        private void FastLoop()
        {
            DateTime lastFiredUtc = DateTime.MinValue;
            while (!_stopping)
            {
                try
                {
                    DateTime target = NextEntryUtc(lastFiredUtc);
                    TimeSpan wait = target == DateTime.MaxValue ? TimeSpan.FromSeconds(1) : target - DateTime.UtcNow - EntrySpinLead;
                    if (wait > TimeSpan.Zero)
                    {
                        if (wait > TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
                        if (_wake.WaitOne(wait)) OnTimer();
                        continue;
                    }
                    while (DateTime.UtcNow < target && !_stopping) Thread.SpinWait(20);
                    lastFiredUtc = target;
                    OnTimer();
                }
                catch (Exception ex) { Log("Entry trigger error: " + ex, StrategyLoggingLevel.Error); Thread.Sleep(100); }
            }
        }

        private DateTime NextEntryUtc(DateTime afterUtc)
        {
            lock (_sync)
            {
                DateTime nowEt = ToEastern(DateTime.UtcNow), best = DateTime.MaxValue;
                for (int day = 0; day <= 1; day++)
                {
                    DateTime dateEt = nowEt.Date.AddDays(day);
                    foreach (Slot d in _slots)
                    {
                        if (d.HandledDay == dateEt || !IsTradingDay(dateEt, d.Entry)) continue;
                        DateTime t = EasternToUtc(dateEt + d.Entry);
                        if (t > afterUtc && t < best) best = t;
                    }
                }
                return best;
            }
        }

        private void Step(DateTime nowUtc)
        {
            RollBar(nowUtc);   // close a finished bar first, so an entry at hh:mm:00 sees it
            DateTime nowEt = ToEastern(nowUtc);
            TryEntries(nowUtc, nowEt);
            foreach (OpenTrade t in _open.ToList()) Manage(t, nowUtc, nowEt);
            Reconcile(nowUtc);
            foreach (OpenTrade t in _open.ToList())
                if (IsFinished(t)) Finish(t, t.Closing ?? "CLOSED");
        }

        private void TryEntries(DateTime nowUtc, DateTime nowEt)
        {
            TimeSpan tod = nowEt.TimeOfDay;
            foreach (Slot d in _slots)
            {
                if (d.HandledDay == nowEt.Date || tod < d.Entry) continue;
                d.HandledDay = nowEt.Date;
                if (!IsTradingDay(nowEt.Date, d.Entry)) continue;

                string skip = null, outcome = "SKIPPED";
                Side? side = null;
                if (tod >= d.Flat || tod > d.Entry + EntryLateLimit)
                {
                    skip = $"strategy was not running at the {d.Entry:hh\\:mm\\:ss} entry time";
                    outcome = "MISSED";
                }
                else if (_open.Any(t => t.Slot == d))
                    skip = "this entry time still has a position or working order";
                else if (!Core.Instance.Connections.All.Any(c => c.State == ConnectionState.Connected))
                    skip = "not connected";
                else if (AccountStopHit(out string stopText)) { skip = "account stop loss: " + stopText; outcome = "ACCOUNT_STOP"; }
                else if (AccountTargetHit(out string targetText)) { skip = "account take profit: " + targetText; outcome = "ACCOUNT_TP"; }
                else
                {
                    try { side = DecideEntry(d, nowEt, out skip); }
                    catch (Exception ex) { skip = "DecideEntry error: " + ex.Message; outcome = "ERROR"; }
                    if (side == null) skip = skip ?? "DecideEntry returned no side";
                }

                if (side == null)
                {
                    Log($"{d.Name} {outcome} at {nowEt:HH:mm:ss}: {skip}.",
                        outcome == "MISSED" || outcome == "ERROR" ? StrategyLoggingLevel.Error : StrategyLoggingLevel.Trading);
                    WriteSkipRow(d, outcome, skip, nowEt);
                    continue;
                }
                Enter(d, side.Value, nowUtc, nowEt);
            }
        }

        private bool AccountStopHit(out string text)
        {
            text = "";
            if (AccountStopLoss <= 0 || StartingBalance <= 0 || CurrentAccount == null) return false;
            double balance = CurrentAccount.Balance;
            if (double.IsNaN(balance) || balance <= 0) return false;
            double change = balance - StartingBalance;
            text = $"balance {balance:F2} is {change:F2} vs Starting Balance {StartingBalance:F2} (limit -{AccountStopLoss:F2})";
            return change <= -AccountStopLoss + Eps;
        }

        private bool AccountTargetHit(out string text)
        {
            text = "";
            if (AccountTakeProfit <= 0 || StartingBalance <= 0 || CurrentAccount == null) return false;
            double balance = CurrentAccount.Balance;
            if (double.IsNaN(balance) || balance <= 0) return false;
            double change = balance - StartingBalance;
            text = $"balance {balance:F2} is +{change:F2} vs Starting Balance {StartingBalance:F2} (target +{AccountTakeProfit:F2})";
            return change >= AccountTakeProfit - Eps;
        }

        // ------------------------------------------------------------------
        // Entry
        // ------------------------------------------------------------------

        private void Enter(Slot slot, Side side, DateTime nowUtc, DateTime nowEt)
        {
            var t = new OpenTrade
            {
                Slot = slot,
                DayEt = nowEt.Date,
                EnteredUtc = nowUtc,
                EnteredEt = nowEt,
                EntryDeadlineUtc = nowUtc.AddSeconds(EntryFillTimeoutSeconds),
                Side = side,
                Qty = Quantity,
                RefPrice = !double.IsNaN(LastPrice) ? LastPrice : TradeSymbol.Last,
                PosBefore = NetPosition()
            };

            DateTime sentUtc = DateTime.UtcNow;
            t.Entry = Place(t, Role.Entry, side, t.Qty, OrderType.Market, double.NaN, null, out string error);
            DateTime acceptedUtc = DateTime.UtcNow;
            DateTime entryUtc = EasternToUtc(nowEt.Date + slot.Entry);

            if (t.Entry == null)
            {
                t.EntryResolved = t.EntryFailed = true;
                t.FailNote = error;
                t.Notes.Add("entry order failed: " + error);
                Log($"{slot.Name} entry FAILED: {side} {t.Qty} {TradeSymbol.Name}: {error}.", StrategyLoggingLevel.Error);
                WriteRow(t, "NO_TRADE", double.NaN, 0, double.NaN);
                return;
            }
            _open.Add(t);
            Log($"{slot.Name} ENTERED: {side} {t.Qty} {TradeSymbol.Name} at market, price {Fmt(t.RefPrice, "G10")} " +
                $"(flat {slot.Flat:hh\\:mm\\:ss} ET). Sent {(sentUtc - entryUtc).TotalMilliseconds:F1}ms after {slot.Entry:hh\\:mm\\:ss}, " +
                $"accepted in {(acceptedUtc - sentUtc).TotalMilliseconds:F0}ms.", StrategyLoggingLevel.Trading);
        }

        private double TpPrice(OpenTrade t) => RoundTick(t.BasePrice + t.Dir * TakeProfitTicks * TradeSymbol.TickSize);
        private double SlPrice(OpenTrade t) => RoundTick(t.BasePrice - t.Dir * StopLossTicks * TradeSymbol.TickSize);

        // ------------------------------------------------------------------
        // Managing an open position
        // ------------------------------------------------------------------

        private void Manage(OpenTrade t, DateTime nowUtc, DateTime nowEt)
        {
            if (t.Closing == null && (nowEt.TimeOfDay >= t.Slot.Flat || nowEt.Date != t.DayEt))
                BeginClosing(t, "FLAT_TIME", $"flat time {t.Slot.Flat:hh\\:mm\\:ss}");

            if (!t.EntryResolved) ResolveEntry(t, nowUtc);

            TrackProtective(t, t.Tp, nowUtc);
            TrackProtective(t, t.Sl, nowUtc);

            // Over-filled (e.g. the stop loss and a strategy close both filled): close the excess.
            if (t.Remaining * t.Dir < -Eps && t.CloseReason == null && !IsWorking(t.Entry))
            {
                t.CloseReason = "EXCESS";
                Log($"{t.Slot.Name}: position is {t.Remaining:G} against the entry side; closing the excess.", StrategyLoggingLevel.Error);
            }

            if (t.CloseReason != null) ManageClose(t, nowUtc);
            else if (t.Closing == null && t.HasPos) EnsureProtection(t, nowUtc);

            if (!t.HasPos && t.EntryQty > 0 && !IsWorking(t.Entry))
            {
                CancelRef(t.Tp, "position closed");
                CancelRef(t.Sl, "position closed");
            }
        }

        // The market entry filled, or the fill timeout passed: decide what went in.
        private void ResolveEntry(OpenTrade t, DateTime nowUtc)
        {
            if (t.EntryQty >= t.Qty - Eps) { t.EntryResolved = true; return; }
            if (nowUtc < t.EntryDeadlineUtc) return;
            t.EntryResolved = true;

            if (IsWorking(t.Entry)) CancelRef(t.Entry, "entry not filled in time");
            double moved = (NetPosition() - t.PosBefore) * t.Dir;
            if (t.EntryQty <= Eps && !IsWorking(t.Entry) && Math.Abs(moved - t.Qty) < Eps)
            {
                // The account took the position but the broker never reported the fill.
                ApplyFill(t, t.Entry, t.Side, t.Qty, t.RefPrice, DateTime.UtcNow, double.NaN, true);
                t.Notes.Add($"entry fill not reported; account shows {t.Qty}, entry price used");
                Log($"{t.Slot.Name}: entry fill not reported but the account position moved by {t.Qty}; using the entry price.",
                    StrategyLoggingLevel.Error);
            }
            else if (t.EntryQty <= Eps)
            {
                t.EntryFailed = true;
                t.FailNote = $"not filled within {EntryFillTimeoutSeconds}s";
                t.Closing = t.Closing ?? "NO_TRADE";
                t.CloseReason = t.CloseReason ?? "ENTRY_FAILED";   // a cancelled entry can still fill late: close it if so
                Log($"{t.Slot.Name}: entry {t.FailNote}.", StrategyLoggingLevel.Error);
            }
            else
                t.Notes.Add($"entry only {t.EntryQty:G} of {t.Qty} filled; rest cancelled");
        }

        // Places the broker take profit (limit) and stop loss (stop) once the entry has filled.
        private void EnsureProtection(OpenTrade t, DateTime nowUtc)
        {
            if (t.EntryQty <= Eps || IsWorking(t.Entry) && t.EntryQty < t.Qty - Eps) return;
            bool needTp = TakeProfitTicks > 0 && t.Tp == null, needSl = StopLossTicks > 0 && t.Sl == null;
            if (!needTp && !needSl || nowUtc < t.ProtectNextUtc) return;

            Side exit = t.Side == Side.Buy ? Side.Sell : Side.Buy;
            double qty = Math.Abs(t.Remaining);
            var jobs = new List<PlaceJob>();
            if (needTp) jobs.Add(new PlaceJob { T = t, Role = Role.TakeProfit, Side = exit, Qty = qty, Type = OrderType.Limit, Price = TpPrice(t) });
            if (needSl) jobs.Add(new PlaceJob { T = t, Role = Role.StopLoss, Side = exit, Qty = qty, Type = OrderType.Stop, Price = SlPrice(t) });
            PlaceMany(jobs);

            var failures = new List<string>();
            foreach (PlaceJob j in jobs)
            {
                if (j.Ref == null) { failures.Add($"{j.Role}: {j.Error}"); continue; }
                if (j.Role == Role.TakeProfit) t.Tp = j.Ref; else t.Sl = j.Ref;
                Log($"{t.Slot.Name}: {exit} {qty:G} {TradeSymbol.Name} {j.Role} {j.Price} working.", StrategyLoggingLevel.Trading);
            }
            if (failures.Count == 0) return;
            t.ProtectFailures++;
            t.ProtectNextUtc = nowUtc.AddSeconds(ProtectRetrySeconds);
            if (t.ProtectFailures == 1 || t.ProtectFailures % 12 == 0)
                Log($"{t.Slot.Name}: order refused ({string.Join("; ", failures)}). Retrying every {ProtectRetrySeconds}s.", StrategyLoggingLevel.Error);
            if (t.ProtectFailures == 1) t.Notes.Add("refused: " + string.Join("; ", failures));
        }

        // A TP / SL order that stops working without being cancelled by the strategy has filled
        // (or was rejected / cancelled elsewhere). Remembered so missing fill reports can be explained.
        private void TrackProtective(OpenTrade t, OrderRef r, DateTime nowUtc)
        {
            if (r == null || r.Gone) return;
            if (IsWorking(r)) { r.Seen = true; return; }
            if (r.CancelUtc != DateTime.MinValue) return;
            if (!r.Seen && (nowUtc - r.PlacedUtc).TotalSeconds < EntrySettleSeconds) return;
            r.Gone = true;
            if (t.HasPos)
                Log($"{t.Slot.Name} {r.Role} order {r.Id} is no longer working " +
                    (r.Seen ? "(filled, or cancelled outside the strategy)" : "(never seen working: rejected?)") + ".",
                    r.Seen ? StrategyLoggingLevel.Trading : StrategyLoggingLevel.Error);
        }

        // ------------------------------------------------------------------
        // 1-minute bars
        // ------------------------------------------------------------------

        private static DateTime FloorMinute(DateTime utc) =>
            new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

        // Closes the current bar once its minute is over (minutes without trades make no bar).
        private void RollBar(DateTime nowUtc)
        {
            if (_bar == null || _bar.StartUtc == FloorMinute(nowUtc)) return;
            Bar closed = _bar;
            _bar = null;
            ClosedBars.Add(closed);
            if (ClosedBars.Count > MaxClosedBars) ClosedBars.RemoveRange(0, ClosedBars.Count - MaxClosedBars);
            OnBarClose(closed);
        }

        private void OnBarClose(Bar bar)
        {
            foreach (OpenTrade t in _open.ToList())
            {
                if (t.Closing != null || t.CloseReason != null || bar.StartUtc < FloorMinute(t.EnteredUtc)) continue;
                if (t.Remaining * t.Dir <= Eps || double.IsNaN(t.EntryFill)) continue;
                string reason;
                try { reason = CheckExit(t, bar); }
                catch (Exception ex) { Log("CheckExit error: " + ex, StrategyLoggingLevel.Error); continue; }
                if (string.IsNullOrEmpty(reason)) continue;

                t.CloseReason = reason;
                t.CloseRefPrice = bar.Close;
                Log($"{t.Slot.Name} {reason}: 1-minute bar {ToEastern(bar.StartUtc):HH:mm} closed at {bar.Close} " +
                    $"(entry fill {Fmt(t.EntryFill, "G10")}). Closing {t.Remaining:G} at market; take profit cancelled, " +
                    "stop loss left working until flat.", StrategyLoggingLevel.Trading);
                CancelRef(t.Tp, reason);
                ManageClose(t, DateTime.UtcNow);
            }
        }

        // ------------------------------------------------------------------
        // Strategy close orders (CheckExit, flat time, failed entry, excess)
        // ------------------------------------------------------------------

        private void BeginClosing(OpenTrade t, string reason, string detail)
        {
            t.Closing = reason;
            Log($"{t.Slot.Name} {reason}: {detail}. Cancelling its working orders and closing at market.", StrategyLoggingLevel.Trading);
            CancelRef(t.Tp, reason);
            CancelRef(t.Sl, reason);
            if (t.CloseReason == null) t.CloseRefPrice = LastPrice;
            t.CloseReason = t.CloseReason ?? reason;
            t.Notes.Add(reason == "FLAT_TIME" ? $"flat time {t.Slot.Flat:hh\\:mm}" : reason);
        }

        // One close order working at a time, sized from what the position still holds.
        // Gone without reducing the position = rejected: retry every 5 s, every 30 s after 12 in a row.
        private void ManageClose(OpenTrade t, DateTime nowUtc)
        {
            double pos = t.Remaining;
            if (Math.Abs(pos) < Eps)
            {
                if (!IsWorking(t.Entry) && !IsWorking(t.Close))
                {
                    if (t.CloseAttempts > 0)
                        Log($"{t.Slot.Name}: flat after {t.CloseAttempts} close order(s) ({t.CloseReason}).", StrategyLoggingLevel.Trading);
                    t.CloseReason = null;
                    t.CloseAttempts = t.CloseRejects = 0;
                    t.Close = null;
                }
                return;
            }
            if (IsWorking(t.Entry)) return;   // the entry is still filling

            if (t.Close != null)
            {
                if (IsWorking(t.Close) || !t.Close.Seen && (nowUtc - t.Close.PlacedUtc).TotalSeconds < 2) return;
                if (Math.Abs(pos) >= Math.Abs(t.Close.PosAtSend) - Eps) t.CloseRejects++;
                else t.CloseRejects = 0;
                t.Close = null;
            }
            // Let the cancels of the TP / SL land first, so they cannot fill with the close.
            foreach (OrderRef r in new[] { t.Tp, t.Sl })
                if (r != null && r.CancelUtc != DateTime.MinValue && IsWorking(r) && (nowUtc - r.CancelUtc).TotalMilliseconds < CancelWaitMs)
                    return;
            if (nowUtc < t.CloseNextUtc) return;

            // Never send more than the account holds in that direction (fills can go unreported).
            double actual = NetPosition();
            double qty = Math.Sign(actual) == Math.Sign(pos) ? Math.Min(Math.Abs(pos), Math.Abs(actual)) : 0;
            if (qty < Eps)
            {
                if (!t.NoPositionLogged)
                    Log($"{t.Slot.Name}: {Math.Abs(pos):G} to close but the account shows {actual:G} {TradeSymbol.Name}; " +
                        "waiting for the fills to be reported.", StrategyLoggingLevel.Error);
                t.NoPositionLogged = true;
                t.CloseNextUtc = nowUtc.AddSeconds(CloseRetrySeconds);
                return;
            }
            t.NoPositionLogged = false;

            Side side = pos > 0 ? Side.Sell : Side.Buy;
            int rejectsBefore = t.CloseRejects;
            t.CloseAttempts++;
            t.Close = Place(t, Role.Close, side, qty, OrderType.Market, double.NaN, t.CloseReason, out string error);
            if (t.Close != null)
            {
                t.Close.PosAtSend = pos;
                Log($"{t.Slot.Name} close #{t.CloseAttempts} ({t.CloseReason}): {side} {qty:G} {TradeSymbol.Name} at market (order {t.Close.Id}).",
                    StrategyLoggingLevel.Trading);
            }
            else
            {
                t.CloseRejects++;
                Log($"{t.Slot.Name} close #{t.CloseAttempts} ({t.CloseReason}) REJECTED: {side} {qty:G} {TradeSymbol.Name}: " +
                    $"{error} ({t.CloseRejects} in a row).", StrategyLoggingLevel.Error);
            }
            if (rejectsBefore < CloseSlowAfterRejects && t.CloseRejects >= CloseSlowAfterRejects)
                Log($"{t.Slot.Name}: {CloseSlowAfterRejects} rejected closes in a row; retrying every {CloseSlowRetrySeconds}s.", StrategyLoggingLevel.Error);
            t.CloseNextUtc = nowUtc.AddSeconds(t.CloseRejects >= CloseSlowAfterRejects ? CloseSlowRetrySeconds : CloseRetrySeconds);
        }

        // ------------------------------------------------------------------
        // Missing fill reports: compare the account with the reported fills
        // ------------------------------------------------------------------

        private void Reconcile(DateTime nowUtc)
        {
            double expected = _open.Sum(t => t.Remaining);
            double actual = NetPosition();
            bool settling = _open.Any(t => IsWorking(t.Entry) || IsWorking(t.Close) || (nowUtc - t.EnteredUtc).TotalSeconds < EntrySettleSeconds);
            if (Math.Abs(expected - actual) < Eps || settling)
            {
                _mismatchSinceUtc = DateTime.MinValue;
                _mismatchLogged = false;
                return;
            }
            if (_mismatchSinceUtc == DateTime.MinValue) { _mismatchSinceUtc = nowUtc; return; }
            if ((nowUtc - _mismatchSinceUtc).TotalSeconds < MismatchConfirmSeconds) return;

            // The account is flat: every position is closed, whatever was reported.
            if (Math.Abs(actual) < Eps)
            {
                foreach (OpenTrade t in _open.Where(x => x.HasPos)) ForceFlat(t, "account flat");
                return;
            }
            // A TP or SL order is gone and the account is short exactly that position.
            foreach (OpenTrade t in _open.Where(x => x.HasPos && (x.Tp?.Gone == true || x.Sl?.Gone == true)))
            {
                if (Math.Abs(expected - actual - t.Remaining) < Eps)
                {
                    ForceFlat(t, $"its {(t.Tp?.Gone == true ? "take profit" : "stop loss")} order is gone");
                    return;
                }
            }
            if (!_mismatchLogged)
            {
                _mismatchLogged = true;
                Log($"{TradeSymbol.Name}: account position {actual:G} but the reported fills add up to {expected:G} " +
                    $"({string.Join(", ", _open.Select(t => $"{t.Slot.Name} {t.Remaining:G}"))}). Check the platform.",
                    StrategyLoggingLevel.Error);
            }
        }

        private void ForceFlat(OpenTrade t, string why)
        {
            t.ForcedFlat = true;
            t.ForcedMark = t.Tp?.Gone == true ? t.Tp.Price : t.Sl?.Gone == true ? t.Sl.Price : t.ExitFill;
            if (t.ExitReason.Length == 0)
                t.ExitReason = t.Tp?.Gone == true ? "TAKE_PROFIT" : t.Sl?.Gone == true ? "STOP_LOSS" : t.CloseReason ?? "CLOSED";
            t.Notes.Add($"broker did not report the exit of {Math.Abs(t.Pos):G} contract(s) ({why}); P&L uses {Fmt(t.ForcedMark, "G10")} for them");
            Log($"{t.Slot.Name}: treating {Math.Abs(t.Pos):G} {TradeSymbol.Name} as closed ({why}); the broker did not report those exit fills.",
                StrategyLoggingLevel.Error);
        }

        // ------------------------------------------------------------------
        // Finish
        // ------------------------------------------------------------------

        private bool IsFinished(OpenTrade t) =>
            t.EntryResolved && !t.HasPos && !IsWorking(t.Entry) && !IsWorking(t.Close);

        private void Finish(OpenTrade t, string outcome)
        {
            foreach (OrderRef r in new[] { t.Entry, t.Tp, t.Sl, t.Close }) CancelRef(r, "finished");
            _open.Remove(t);

            double gross = Gross(t);
            double net = double.IsNaN(gross) ? (t.EntryQty > Eps ? double.NaN : -t.Fees) : gross - t.Fees;
            if (!double.IsNaN(net)) _cumulativePnl += net;

            Log($"{t.Slot.Name} closed ({outcome}): {t.Side} {t.EntryQty:G} {TradeSymbol.Name} fill {Fmt(t.EntryFill, "G10")} " +
                $"out {Fmt(t.ExitFill, "G10")} {t.ExitReason} (MAE {Fmt(t.MaeTicks, "F0")}t, MFE {Fmt(t.MfeTicks, "F0")}t). " +
                $"Gross {Fmt(gross)}, fees {t.Fees:F2}, net {Fmt(net)}, this run {_cumulativePnl:F2}.", StrategyLoggingLevel.Trading);

            if (t.EntryFailed) t.Notes.Add("entry failed: " + t.FailNote);
            if (t.EntryQty > Eps && double.IsNaN(gross)) t.Notes.Add("exit price unknown; P&L unknown");
            if (t.EstimatedFeeFills > 0) t.Notes.Add($"fee estimated at ${FeePerSide:F2}/side on {t.EstimatedFeeFills} fill(s)");
            WriteRow(t, outcome, gross, t.Fees, net);
        }

        // Realized P&L in dollars. Contracts whose exit was never reported are valued at ForcedMark.
        private double Gross(OpenTrade t)
        {
            if (t.EntryQty <= Eps) return double.NaN;
            double points = t.Cash;
            if (Math.Abs(t.Pos) > Eps)
            {
                double mark = !double.IsNaN(t.ForcedMark) ? t.ForcedMark : t.ExitFill;
                if (double.IsNaN(mark)) return double.NaN;
                points += t.Pos * mark;
            }
            return points / TradeSymbol.TickSize * TickValue(TradeSymbol);
        }

        // ------------------------------------------------------------------
        // Executions and prices
        // ------------------------------------------------------------------

        private void OnNewLast(Symbol symbol, Last last)
        {
            if (_stopping || !_ready || last == null || last.Price <= 0) return;
            lock (_sync)
            {
                if (_stopping) return;
                try
                {
                    DateTime nowUtc = DateTime.UtcNow;
                    RollBar(nowUtc);
                    if (_bar == null) _bar = new Bar { StartUtc = FloorMinute(nowUtc), Open = last.Price, High = last.Price, Low = last.Price };
                    _bar.Close = last.Price;
                    _bar.High = Math.Max(_bar.High, last.Price);
                    _bar.Low = Math.Min(_bar.Low, last.Price);
                    if (!double.IsNaN(last.Size) && last.Size > 0) _bar.Volume += last.Size;
                    LastPrice = last.Price;
                    foreach (OpenTrade t in _open) UpdateExcursion(t, last.Price);
                }
                catch (Exception ex) { Log("Price update error: " + ex, StrategyLoggingLevel.Error); }
            }
        }

        private void UpdateExcursion(OpenTrade t, double price)
        {
            if (!t.HasPos || double.IsNaN(t.EntryFill) || price <= 0) return;
            double ticks = (price - t.EntryFill) * t.Dir / TradeSymbol.TickSize;
            t.MaeTicks = Math.Min(double.IsNaN(t.MaeTicks) ? 0 : t.MaeTicks, ticks);
            t.MfeTicks = Math.Max(double.IsNaN(t.MfeTicks) ? 0 : t.MfeTicks, ticks);
        }

        private void OnTradeAdded(Trade trade)
        {
            if (trade == null || !IsOurAccount(trade.Account) || trade.Price <= 0 || trade.Quantity <= 0) return;
            if (t_placingHelper) { _deferredTrades.Enqueue(trade); return; }
            lock (_sync) HandleTrade(trade);
        }

        private void HandleTrade(Trade trade)
        {
            if (trade.OrderId != null && _orders.TryGetValue(trade.OrderId, out OrderRef r))
            {
                if (!_open.Contains(r.Trade))
                {
                    Log($"{r.Trade.Slot.Name}: fill after the position was finished: {trade.Side} {trade.Quantity} " +
                        $"{trade.Symbol?.Name} @ {trade.Price} (order {trade.OrderId}). Check the platform.", StrategyLoggingLevel.Error);
                    return;
                }
                ApplyFill(r.Trade, r, trade.Side, trade.Quantity, trade.Price, trade.DateTime, PnlNumber(trade, "Fee"), false);
                return;
            }
            if (!SameSymbol(trade.Symbol, TradeSymbol)) return;

            // Unknown order id: an entry still filling on that side, else the oldest position it reduces.
            OpenTrade match = _open.FirstOrDefault(t => trade.Side == t.Side && IsWorking(t.Entry) && t.EntryQty < t.Qty - Eps)
                ?? _open.FirstOrDefault(t => t.HasPos && (trade.Side == Side.Buy ? -1 : 1) * Math.Sign(t.Remaining) > 0);
            if (match == null)
            {
                Log($"Unmatched execution on {trade.Symbol?.Name}: {trade.Side} {trade.Quantity} @ {trade.Price} (order {trade.OrderId}).",
                    StrategyLoggingLevel.Error);
                return;
            }
            Log($"Execution on {trade.Symbol?.Name} with unknown order {trade.OrderId}; assigned to {match.Slot.Name}.", StrategyLoggingLevel.Error);
            OrderRef guess = trade.Side == match.Side && IsWorking(match.Entry) ? match.Entry : null;
            ApplyFill(match, guess, trade.Side, trade.Quantity, trade.Price, trade.DateTime, PnlNumber(trade, "Fee"), false);
        }

        private void ApplyFill(OpenTrade t, OrderRef r, Side side, double qty, double price, DateTime timeUtc, double fee, bool synthetic)
        {
            double signed = side == Side.Buy ? qty : -qty;
            bool isEntry = r != null && r.Role == Role.Entry;
            if (!isEntry) UpdateExcursion(t, price);
            t.Pos += signed;
            t.Cash -= signed * price;
            DateTime et = ToEastern(timeUtc == default ? DateTime.UtcNow : timeUtc);

            if (isEntry)
            {
                t.EntryQty += qty;
                t.EntryNotional += price * qty;
                if (t.FirstEntryEt == DateTime.MinValue) t.FirstEntryEt = et;
                UpdateExcursion(t, price);
                if (!synthetic)
                    Log($"{t.Slot.Name} entry fill: {side} {qty:G} {TradeSymbol.Name} @ {price}.", StrategyLoggingLevel.Trading);
                // Fully filled: wake the fast loop to place the TP / SL now (not from inside the fill event).
                if (t.EntryQty >= t.Qty - Eps) _wake.Set();
            }
            else
            {
                t.ExitQty += qty;
                t.ExitNotional += price * qty;
                if (t.FirstExitEt == DateTime.MinValue) t.FirstExitEt = et;
                string reason = r == null ? "CLOSED"
                    : r.Role == Role.TakeProfit ? "TAKE_PROFIT"
                    : r.Role == Role.StopLoss ? "STOP_LOSS"
                    : r.Reason ?? "CLOSED";
                if (t.ExitReason.Length == 0) t.ExitReason = reason;
                else if (!t.ExitReason.Split('+').Contains(reason)) t.ExitReason += "+" + reason;
                Log($"{t.Slot.Name} exit fill ({reason}): {side} {qty:G} {TradeSymbol.Name} @ {price}.", StrategyLoggingLevel.Trading);

                // Flat: cancel the TP / SL at once, so the other one cannot fill before the next step.
                if (!t.HasPos)
                {
                    CancelRef(t.Tp, "position flat");
                    CancelRef(t.Sl, "position flat");
                }
            }

            if (!double.IsNaN(fee) && Math.Abs(fee) > Eps) t.Fees += Math.Abs(fee);
            else
            {
                t.Fees += qty * Math.Max(0, FeePerSide);
                t.EstimatedFeeFills++;
            }
        }

        // ------------------------------------------------------------------
        // Orders and positions
        // ------------------------------------------------------------------

        private sealed class PlaceJob
        {
            public OpenTrade T;
            public Role Role;
            public Side Side;
            public double Qty;
            public string Type;
            public double Price = double.NaN;
            public string Reason;
            public PlaceOrderRequestParameters Request;
            public TradingOperationResult Result;
            public string Error = "";
            public OrderRef Ref;
        }

        private OrderRef Place(OpenTrade t, Role role, Side side, double qty, string orderType, double price, string reason, out string error)
        {
            var j = new PlaceJob { T = t, Role = role, Side = side, Qty = qty, Type = orderType, Price = price, Reason = reason };
            PlaceMany(new[] { j });
            error = j.Error;
            return j.Ref;
        }

        // Sends the orders at the same time: PlaceOrder blocks until the broker answers, so one after
        // the other would delay each later order. The first goes out on this thread, the rest on their
        // own threads. Called under _sync; the results are recorded here.
        private void PlaceMany(IList<PlaceJob> jobs)
        {
            if (jobs.Count == 0) return;
            foreach (PlaceJob j in jobs)
            {
                var p = new PlaceOrderRequestParameters
                {
                    Symbol = TradeSymbol,
                    Account = CurrentAccount,
                    Side = j.Side,
                    Quantity = j.Qty,
                    OrderTypeId = j.Type,
                    TimeInForce = TimeInForce.Day,
                    Comment = $"{OrderTag}{j.T.Slot.Name.Replace(":", "")}_{(j.Role == Role.Close ? j.Reason : j.Role.ToString().ToUpperInvariant())}"
                };
                if (j.Type == OrderType.Limit) p.Price = j.Price;
                if (j.Type == OrderType.Stop) p.TriggerPrice = j.Price;
                j.Request = p;
            }

            var others = new List<Task>();
            for (int i = 1; i < jobs.Count; i++)
            {
                PlaceJob j = jobs[i];
                others.Add(Task.Factory.StartNew(() => SendOrder(j, true), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default));
            }
            SendOrder(jobs[0], false);
            Task.WaitAll(others.ToArray());

            foreach (PlaceJob j in jobs)
            {
                if (j.Result == null || j.Result.Status != TradingOperationResultStatus.Success || string.IsNullOrEmpty(j.Result.OrderId))
                {
                    if (j.Error.Length == 0) j.Error = j.Result?.Message ?? "order refused";
                    continue;
                }
                j.Ref = new OrderRef
                {
                    Id = j.Result.OrderId,
                    Trade = j.T,
                    Role = j.Role,
                    Reason = j.Reason,
                    Price = j.Price,
                    Qty = j.Qty,
                    PlacedUtc = DateTime.UtcNow
                };
                _orders[j.Ref.Id] = j.Ref;
            }
            while (_deferredTrades.TryDequeue(out Trade tr)) HandleTrade(tr);
        }

        private static void SendOrder(PlaceJob j, bool helperThread)
        {
            t_placingHelper = helperThread;
            try { j.Result = Core.Instance.PlaceOrder(j.Request); }
            catch (Exception ex) { j.Error = "place order failed: " + ex.Message; }
            finally { t_placingHelper = false; }
        }

        // Set on a helper thread while it is inside PlaceOrder. A fill reported on that thread is queued,
        // not handled: the thread that started PlaceMany holds _sync and is waiting for this one.
        [ThreadStatic] private static bool t_placingHelper;
        private readonly ConcurrentQueue<Trade> _deferredTrades = new ConcurrentQueue<Trade>();

        private static Order FindOrder(string id) => Core.Instance.Orders.FirstOrDefault(o => o.Id == id);

        private static bool IsWorking(OrderRef r)
        {
            if (r == null) return false;
            Order o = FindOrder(r.Id);
            return o != null && IsWorking(o);
        }

        private static bool IsWorking(Order o) =>
            o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled;

        private void CancelRef(OrderRef r, string reason)
        {
            if (r == null) return;
            Order o = FindOrder(r.Id);
            if (o == null || !IsWorking(o)) return;
            if (r.CancelUtc != DateTime.MinValue && (DateTime.UtcNow - r.CancelUtc).TotalSeconds < CloseRetrySeconds) return;
            r.CancelUtc = DateTime.UtcNow;
            TradingOperationResult result = Core.Instance.CancelOrder((IOrder)o);
            if (result.Status != TradingOperationResultStatus.Success)
                Log($"Cancel failed ({reason}): {r.Trade.Slot.Name} {r.Role} order {r.Id}: {result.Message}", StrategyLoggingLevel.Error);
        }

        // Net account position on the symbol: + long, - short.
        private double NetPosition() =>
            Core.Instance.Positions.Where(p => IsOurAccount(p.Account) && SameSymbol(p.Symbol, TradeSymbol))
                .Sum(p => p.Side == Side.Buy ? p.Quantity : -p.Quantity);

        private bool AnyPositionsOrWorkingOrders() =>
            Core.Instance.Positions.Any(p => IsOurAccount(p.Account) && SameSymbol(p.Symbol, TradeSymbol))
            || Core.Instance.Orders.Any(o => IsOurAccount(o.Account) && SameSymbol(o.Symbol, TradeSymbol) && IsWorking(o));

        private void CancelWorkingOrders(string reason)
        {
            foreach (Order order in Core.Instance.Orders.Where(o => IsOurAccount(o.Account) && IsWorking(o) && SameSymbol(o.Symbol, TradeSymbol)).ToList())
            {
                TradingOperationResult result = Core.Instance.CancelOrder((IOrder)order);
                if (result.Status != TradingOperationResultStatus.Success)
                    Log($"Cancel failed ({reason}): order {order.Id} {order.Symbol?.Name}: {result.Message}", StrategyLoggingLevel.Error);
            }
        }

        private void CloseAllPositions(string reason)
        {
            foreach (Position p in Core.Instance.Positions.Where(p => IsOurAccount(p.Account) && SameSymbol(p.Symbol, TradeSymbol)).ToList())
            {
                TradingOperationResult result = Core.Instance.ClosePosition(p);
                if (result.Status == TradingOperationResultStatus.Success)
                    Log($"Close requested ({reason}): {p.Symbol?.Name} {p.Side} {p.Quantity}.", StrategyLoggingLevel.Trading);
                else
                    Log($"Close refused ({reason}): {p.Symbol?.Name} {p.Side} {p.Quantity}: {result.Message}.", StrategyLoggingLevel.Error);
            }
        }

        private bool IsOurAccount(Account account) =>
            account != null && CurrentAccount != null && (ReferenceEquals(account, CurrentAccount) || account.Id == CurrentAccount.Id);

        private static bool SameSymbol(Symbol a, Symbol b) =>
            a != null && b != null && (ReferenceEquals(a, b) || a.Id == b.Id);

        private double RoundTick(double price) =>
            double.IsNaN(price) ? price : Math.Round(Math.Round(price / TradeSymbol.TickSize) * TradeSymbol.TickSize, 10);

        private static double TickValue(Symbol s)
        {
            double v = s.GetTickCost(s.Last);
            return double.IsNaN(v) || v <= 0 ? s.GetTickCost(1) : v;
        }

        // ------------------------------------------------------------------
        // CSV log (add columns at the end of the header and in WriteRow / WriteSkipRow together)
        // ------------------------------------------------------------------

        private const string CsvHeader =
            "date,slot,outcome,detail,entry_time,symbol,side,qty,entry_price,fill,exit,exit_reason," +
            "mae_ticks,mfe_ticks,fill_time,exit_time,gross_pnl,fees,net_pnl,run_pnl_after";
        private const int CsvTradeColumns = 14;   // columns after entry_time up to net_pnl

        private void WriteRow(OpenTrade t, string outcome, double gross, double fees, double net)
        {
            AppendCsv(new List<string>
            {
                t.DayEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                t.Slot.Name,
                outcome,
                CsvText(string.Join("; ", t.Notes.Distinct())),
                t.EnteredEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                TradeSymbol.Name,
                t.Side.ToString(),
                t.EntryQty.ToString("G", CultureInfo.InvariantCulture),
                Csv(t.RefPrice, "G10"),
                Csv(t.EntryFill, "G10"),
                Csv(t.ExitFill, "G10"),
                t.ExitReason,
                Csv(t.MaeTicks, "F1"),
                Csv(t.MfeTicks, "F1"),
                t.FirstEntryEt == DateTime.MinValue ? "" : t.FirstEntryEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                t.FirstExitEt == DateTime.MinValue ? "" : t.FirstExitEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                Csv(gross),
                Csv(fees),
                Csv(net),
                Csv(_cumulativePnl)
            });
        }

        // A row for an entry time that did not trade: just the reason.
        private void WriteSkipRow(Slot slot, string outcome, string detail, DateTime nowEt)
        {
            var v = new List<string>
            {
                nowEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                slot.Name,
                outcome,
                CsvText(detail),
                nowEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            };
            v.AddRange(Enumerable.Repeat("", CsvTradeColumns));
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

        private static string Csv(double value, string format = "F2") =>
            double.IsNaN(value) || double.IsInfinity(value) ? "" : value.ToString(format, CultureInfo.InvariantCulture);

        private static string CsvText(string text) =>
            string.IsNullOrEmpty(text) ? "" : "\"" + text.Replace("\"", "\"\"") + "\"";

        private static string Fmt(double value, string format = "F2") =>
            double.IsNaN(value) ? "n/a" : value.ToString(format, CultureInfo.InvariantCulture);

        private static string[] SplitList(string text) =>
            (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);

        // ------------------------------------------------------------------
        // Time (US Eastern)
        // ------------------------------------------------------------------

        private static readonly TimeZoneInfo Eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");

        private static DateTime ToEastern(DateTime utc)
        {
            DateTime normalized = utc.Kind == DateTimeKind.Utc ? utc
                : utc.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(utc, DateTimeKind.Utc)
                : utc.ToUniversalTime();
            return TimeZoneInfo.ConvertTimeFromUtc(normalized, Eastern);
        }

        private static DateTime EasternToUtc(DateTime et)
        {
            DateTime local = DateTime.SpecifyKind(et, DateTimeKind.Unspecified);
            return Eastern.IsInvalidTime(local) ? TimeZoneInfo.ConvertTimeToUtc(local.AddHours(1), Eastern)
                : TimeZoneInfo.ConvertTimeToUtc(local, Eastern);
        }

        private static bool TryParseTime(string text, out TimeSpan value)
        {
            string[] formats = { @"h\:mm", @"hh\:mm", @"h\:mm\:ss", @"hh\:mm\:ss" };
            return TimeSpan.TryParseExact((text ?? "").Trim(), formats, CultureInfo.InvariantCulture, out value)
                   && value >= TimeSpan.Zero && value < TimeSpan.FromDays(1);
        }

        // Entry times from 18:00 trade Sunday-Thursday (Globex evening session); others Monday-Friday.
        private static bool IsTradingDay(DateTime dateEt, TimeSpan entry)
        {
            if (dateEt == DateTime.MinValue) return false;
            DayOfWeek d = dateEt.DayOfWeek;
            return entry >= EveningFrom
                ? d != DayOfWeek.Friday && d != DayOfWeek.Saturday
                : d != DayOfWeek.Saturday && d != DayOfWeek.Sunday;
        }
    }
}
