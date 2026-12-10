using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TradingPlatform.BusinessLayer;

namespace strategyTesting
{
    /// <summary>
    /// Micro / mini scalping straddle, repeated through each session (ET). Default sessions:
    ///   19:01-20:00, 23:01-00:00 (midnight), 01:01-02:00, 02:01-03:00.
    /// Sessions starting 18:00 or later trade Sunday-Thursday evenings (the Globex session that opens
    /// at 18:00); the others trade Monday-Friday. A flat time of 00:00 means midnight.
    ///
    /// Each straddle: market buy 10 micro (MNQ) + market sell 1 mini (NQ), sent at the same time.
    /// The first straddle opens at the session start. All levels are measured from each side's actual
    /// (average) entry fill.
    ///   - Stop (tick-level): a trade print at or beyond entry -/+ STOP_TICKS closes that side at market.
    ///     The other side stays open and becomes the winner.
    ///   - Winner breakeven: from the moment the loser's stop triggers, a print at or beyond the
    ///     winner's entry closes it at market.
    ///   - Winner trail: the winner's best price is tracked from that moment. Once the best is
    ///     TRAIL_ACTIVATE_TICKS in favour, a print TRAIL_TICKS back from the best closes it at market.
    ///     Before that only the breakeven applies.
    ///   - Flat time: whatever is open is closed at market; no new straddle opens after it.
    ///   - Backup orders (fail-safe, server side): a STOP at entry -/+ BACKUP_STOP_TICKS and a LIMIT at
    ///     entry +/- BACKUP_TP_TICKS on each side, placed as soon as the side has filled. They should
    ///     not fill in normal operation and are cancelled as soon as their side is flat.
    /// When both sides are out, the next straddle opens WAIT_SECONDS later, until the flat time.
    /// One straddle at a time per session. If one side fails to fill, the side that filled is closed.
    /// Account stop loss: no new straddle while the balance is that far below Starting Balance.
    ///
    /// Fees for P&L: the per-side fee inputs per contract per fill (10 x 2 x $0.60 + 1 x 2 x $0.65
    /// = $13.30 per straddle). Log: Downloads\Straddle_trades.csv, one row per straddle.
    /// </summary>
    public class strategyTesting : Strategy, ICurrentAccount
    {
        [InputParameter("Account", 1)]
        public Account CurrentAccount { get; set; }

        [InputParameter("Micro symbol (e.g. MNQ)", 2)]
        public Symbol MicroSymbol { get; set; }

        [InputParameter("Micro quantity (MICRO_QTY)", 3, 1, 1000, 1, 0)]
        public int MicroQty = 10;

        [InputParameter("Mini symbol (e.g. NQ)", 4)]
        public Symbol MiniSymbol { get; set; }

        [InputParameter("Mini quantity (MINI_QTY)", 5, 1, 1000, 1, 0)]
        public int MiniQty = 1;

        [InputParameter("Direction", 6, variants: new object[]
        {
            "Long micro / short mini", 0,
            "Short micro / long mini", 1
        })]
        public int Direction = 0;

        [InputParameter("Session start times (ET, comma separated)", 7)]
        public string SessionStartsText = "19:01, 23:01, 01:01, 02:01";

        // 00:00 = midnight at the end of the session's day.
        [InputParameter("Session flat times (ET, same order as start times)", 8)]
        public string SessionFlatsText = "20:00, 00:00, 02:00, 03:00";

        [InputParameter("Stop per side, tick-level (ticks, STOP_TICKS)", 9, 1, 100000, 1, 0)]
        public int StopTicks = 10;

        [InputParameter("Winner trail activates at (ticks in favour, TRAIL_ACTIVATE_TICKS)", 10, 1, 100000, 1, 0)]
        public int TrailActivateTicks = 20;

        [InputParameter("Winner trailing stop (ticks behind the best price, TRAIL_TICKS)", 11, 1, 100000, 1, 0)]
        public int TrailTicks = 3;

        [InputParameter("Wait after a straddle closes before the next (seconds, WAIT_SECONDS)", 12, 0, 100000, 1, 0)]
        public int WaitSeconds = 60;

        [InputParameter("Backup broker stop (ticks against entry, BACKUP_STOP_TICKS)", 13, 1, 100000, 1, 0)]
        public int BackupStopTicks = 175;

        [InputParameter("Backup broker take profit (ticks in favour, BACKUP_TP_TICKS)", 14, 1, 100000, 1, 0)]
        public int BackupTakeProfitTicks = 175;

        // P&L fees, per contract per fill. 10 x 2 x 0.60 + 1 x 2 x 0.65 = $13.30 per straddle.
        [InputParameter("Micro fee per contract per side ($, for P&L)", 15, 0, 100, 0.01, 2)]
        public double MicroFeePerSide = 0.60;

        [InputParameter("Mini fee per contract per side ($, for P&L)", 16, 0, 100, 0.01, 2)]
        public double MiniFeePerSide = 0.65;

        // Account stop loss: no new straddle opens while the account balance is this many dollars or
        // more below Starting Balance. Open straddles are managed as usual. 0 = off.
        [InputParameter("Account stop loss: no new straddles at balance - Starting Balance <= -this ($, 0 = off)", 22, 0, 10000000, 1, 0)]
        public double AccountStopLoss = 600;

        [InputParameter("Starting Balance", 23)]
        public double StartingBalance { get; set; }

        // ------------------------------------------------------------------
        // Constants
        // ------------------------------------------------------------------

        private const int TimerMs = 50;
        // Entry trigger: sleep until this long before a scheduled time, then spin to the exact time.
        private static readonly TimeSpan EntrySpinLead = TimeSpan.FromMilliseconds(40);
        // Sessions starting from 18:00 belong to the evening Globex session: Sunday-Thursday.
        private static readonly TimeSpan EveningFrom = new TimeSpan(18, 0, 0);
        // A session is skipped if the strategy was not running within this long after its start.
        private static readonly TimeSpan EntryLateLimit = TimeSpan.FromSeconds(60);
        // A side whose market entry has not filled by then counts as failed.
        private const int EntryFillTimeoutSeconds = 10;
        private const int ProtectRetrySeconds = 5;
        private const int NotConnectedRetrySeconds = 5;
        // Strategy close orders: retry timing.
        private const int CloseRetrySeconds = 5;
        private const int CloseSlowAfterRejects = 12;
        private const int CloseSlowRetrySeconds = 30;
        // The broker does not always report every fill (seen 2026-12-01). When the account
        // position and the reported fills disagree this long, the account is trusted.
        private const int MismatchConfirmSeconds = 3;
        private const int EntrySettleSeconds = 5;
        private const int StopFlattenWaitSeconds = 5;
        private const double Eps = 1e-9;

        // ------------------------------------------------------------------
        // Types / state
        // ------------------------------------------------------------------

        private enum Role { Entry, TakeProfit, Backup, Close }

        private sealed class OrderRef
        {
            public string Id;
            public Straddle Straddle;
            public Leg Leg;
            public Role Role;
            public string Reason;        // close orders: STOP / BREAKEVEN / TRAIL / FLAT_TIME / ENTRY_FAILED / EXCESS
            public double Price, Qty, PosAtSend;
            public DateTime PlacedUtc, CancelUtc = DateTime.MinValue;
            public bool Seen, Gone;
        }

        // One side of a straddle (MICRO or MINI).
        private sealed class Leg
        {
            public string Name;          // "MICRO" / "MINI"
            public Symbol Symbol;
            public int Qty;
            public Side Side;
            public int Dir => Side == Side.Buy ? 1 : -1;
            public double FeePerSide;
            public double RefPrice = double.NaN;   // last trade price when the entry was sent (slippage reference)
            public double PosBefore;               // account position before the entry (missing-fill check)
            public OrderRef Entry, Tp, Backup, Close;
            public bool EntryFailed;
            public string FailNote = "";
            // Reported fills. Pos is signed (+ long), Cash = -(signed qty * price) summed.
            public double Pos, Cash, EntryQty, EntryNotional, ExitQty, ExitNotional, Fees;
            public double EntryFill => EntryQty > 0 ? EntryNotional / EntryQty : double.NaN;
            // All levels are measured from the actual (average) entry fill; the reference price is
            // only a fallback until a fill is known (log text only).
            public double BasePrice => double.IsNaN(EntryFill) ? RefPrice : EntryFill;
            public double ExitFill => ExitQty > 0 ? ExitNotional / ExitQty : double.NaN;
            // The account showed this side flat but the broker never reported every exit fill.
            public bool ForcedFlat;
            public double ForcedMark = double.NaN;
            public double Remaining => ForcedFlat ? 0 : Pos;   // signed
            public bool HasPos => Math.Abs(Remaining) > Eps;
            public string CloseReason;                         // null = the strategy is not closing this side
            public int CloseAttempts, CloseRejects, ProtectFailures;
            public DateTime CloseNextUtc = DateTime.MinValue, ProtectNextUtc = DateTime.MinValue;
            public bool NoPositionLogged;
            public string ExitReason = "";
            public double MaeTicks = double.NaN, MfeTicks = double.NaN;
            public DateTime FirstEntryEt = DateTime.MinValue, FirstExitEt = DateTime.MinValue;
            // Winner phase: set when the other side's stop triggers. Best = best trade price since.
            public bool Winner, TrailOn;
            public double Best = double.NaN;
            // Slippage. Strategy closes are measured from their trigger level (stop, entry, trail
            // level; last price at flat time); backup fills from their order price.
            public double CloseRefPrice = double.NaN;
            public double ExitSlipTickQty, ExitSlipQty;   // sum of (slip ticks * qty) over exit fills with a reference
            // Ticks worse than the reference: + = paid more / received less.
            public double EntrySlipTicks => double.IsNaN(EntryFill) || double.IsNaN(RefPrice) ? double.NaN
                : (EntryFill - RefPrice) * Dir / Symbol.TickSize;
            public double ExitSlipTicks => ExitSlipQty > Eps ? ExitSlipTickQty / ExitSlipQty : double.NaN;
        }

        // A daily session: start, flat, and its state for the day it is running.
        private sealed class SessionDef
        {
            public string Name;          // "19:01", "23:01", "01:01", "02:01"
            public TimeSpan Start, Flat;
            public DateTime HandledDay = DateTime.MinValue;   // ET date the start time was reached
            // Running session (ActiveDay = MinValue when not running).
            public DateTime ActiveDay = DateTime.MinValue;
            public DateTime FlatUtc, NextEntryUtc;
            public int Count;                                  // straddles opened this session
            public bool NotConnectedLogged;
        }

        // One straddle within a session.
        private sealed class Straddle
        {
            public SessionDef Def;
            public int N;                // 1, 2, ... within the session
            public string Tag => $"{Def.Name} #{N}";
            public DateTime DayEt, FlatUtc, ScheduledUtc, EnteredUtc, EnteredEt, EntryDeadlineUtc;
            public bool EntryResolved;
            public string Closing;       // FLAT_TIME / ENTRY_FAILED / NO_TRADE / STOPPED, null = not closing
            public readonly List<Leg> Legs = new List<Leg>();
            public readonly List<string> Notes = new List<string>();
        }

        private sealed class SymbolCheck
        {
            public DateTime MismatchSinceUtc = DateTime.MinValue;
            public bool MismatchLogged;
        }

        private readonly object _sync = new object();
        private bool _stopping, _ready;
        private readonly List<SessionDef> _sessions = new List<SessionDef>();
        private readonly List<Straddle> _open = new List<Straddle>();
        private readonly Dictionary<string, OrderRef> _orders = new Dictionary<string, OrderRef>();
        private readonly Dictionary<string, double> _last = new Dictionary<string, double>();   // last trade price by symbol id
        private readonly Dictionary<string, SymbolCheck> _checks = new Dictionary<string, SymbolCheck>();
        private double _cumulativePnl;
        private string _csvPath;
        private System.Timers.Timer _timer;
        // Fast loop: fires entries and flat times at the exact time, and runs a step as soon as an
        // entry fills or a stop / breakeven / trail triggers.
        private Thread _fastThread;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        public strategyTesting()
        {
            Name = "strategyTesting";
            Description = "Scalping straddle: long micro / short mini, repeated through each session " +
                          "(default 19:01-20:00, 23:01-00:00, 01:01-02:00, 02:01-03:00 ET). 10-tick tick-level stop per side; " +
                          "the remaining side gets a breakeven stop and a 3-tick trail from +20; next straddle 60 s after both are out. " +
                          "175-tick broker backup stop and take profit on each side.";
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
            if (StopTicks < 1 || TrailActivateTicks < 1 || TrailTicks < 1 || BackupStopTicks < 1 || BackupTakeProfitTicks < 1 || WaitSeconds < 0)
            { Log("Stop, trail and backup ticks must be at least 1, and the wait 0 or more seconds.", StrategyLoggingLevel.Error); return; }
            if (BackupStopTicks <= StopTicks)
                Log($"Backup stop ({BackupStopTicks}t) is not beyond the {StopTicks}-tick stop; it may fill first.", StrategyLoggingLevel.Error);
            if (TrailTicks >= TrailActivateTicks)
                Log($"Trail ({TrailTicks}t) is not inside the {TrailActivateTicks}-tick activation; it can close the winner below its entry.", StrategyLoggingLevel.Error);
            if (!BuildSessions(out string sessionError)) { Log(sessionError, StrategyLoggingLevel.Error); return; }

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
                _open.Clear();
                _orders.Clear();
                _last.Clear();
                _checks.Clear();
                _cumulativePnl = 0;
                foreach (Symbol s in new[] { MicroSymbol, MiniSymbol })
                    _checks[s.Id] = new SymbolCheck();
                // Sessions whose start is already past when the strategy starts are not traded today.
                DateTime nowEt = ToEastern(DateTime.UtcNow);
                foreach (SessionDef d in _sessions.Where(d => nowEt.TimeOfDay > d.Start + EntryLateLimit))
                    d.HandledDay = nowEt.Date;
            }

            Core.Instance.TradeAdded -= OnTradeAdded;
            Core.Instance.TradeAdded += OnTradeAdded;
            foreach (Symbol s in new[] { MicroSymbol, MiniSymbol })
            {
                s.NewLast -= OnNewLast;
                s.NewLast += OnNewLast;
            }

            _ready = true;
            _timer = new System.Timers.Timer(TimerMs) { AutoReset = true };
            _timer.Elapsed += (s, e) => OnTimer();
            _timer.Start();
            _fastThread = new Thread(FastLoop) { IsBackground = true, Name = "strategyTesting entry", Priority = ThreadPriority.AboveNormal };
            _fastThread.Start();

            Log($"Straddle started. {(Direction == 0 ? "BUY" : "SELL")} {MicroQty} {MicroSymbol.Name} / " +
                $"{(Direction == 0 ? "SELL" : "BUY")} {MiniQty} {MiniSymbol.Name}. Sessions (ET): " +
                string.Join("; ", _sessions.Select(d => $"{d.Name}-{FlatText(d.Flat)}")) +
                $". Stop {StopTicks}t tick-level; winner breakeven at entry, {TrailTicks}t trail from +{TrailActivateTicks}t; " +
                $"next straddle {WaitSeconds}s after both sides are out. Backup broker stop {BackupStopTicks}t and take profit {BackupTakeProfitTicks}t. " +
                $"Fees ${MicroFeePerSide:F2} / ${MiniFeePerSide:F2} per contract per side " +
                $"(${2 * (MicroQty * MicroFeePerSide + MiniQty * MiniFeePerSide):F2} per straddle). " +
                $"Tick value: {MicroSymbol.Name} ${TickValue(MicroSymbol):F2}, {MiniSymbol.Name} ${TickValue(MiniSymbol):F2}. Log: {_csvPath}. " +
                (AccountStopLoss <= 0 ? "Account stop loss off." :
                    $"Account stop loss: no new straddles at {StartingBalance - AccountStopLoss:F2} or below " +
                    $"(Starting Balance {StartingBalance:F2} - {AccountStopLoss:F2}); balance now {CurrentAccount.Balance:F2}."),
                StrategyLoggingLevel.Info);
            if (AccountStopLoss > 0 && StartingBalance <= 0)
                Log("Account stop loss is OFF: Starting Balance is not set.", StrategyLoggingLevel.Error);
        }

        private bool BuildSessions(out string error)
        {
            error = "";
            _sessions.Clear();
            string[] starts = SplitList(SessionStartsText), flats = SplitList(SessionFlatsText);
            if (starts.Length == 0) { error = "At least one session start time is needed."; return false; }
            if (starts.Length != flats.Length) { error = $"{starts.Length} session start times but {flats.Length} flat times; they must pair up."; return false; }
            for (int i = 0; i < starts.Length; i++)
            {
                if (!TryParseTime(starts[i], out TimeSpan start)) { error = $"Session start '{starts[i]}' is not HH:mm or HH:mm:ss."; return false; }
                if (!TryParseTime(flats[i], out TimeSpan flat)) { error = $"Flat time '{flats[i]}' is not HH:mm or HH:mm:ss."; return false; }
                if (flat == TimeSpan.Zero) flat = TimeSpan.FromDays(1);   // 00:00 = midnight at the end of the session's day
                if (flat <= start) { error = $"Flat time {flats[i]} must be after start time {starts[i]} (same ET day, or 00:00 for midnight)."; return false; }
                string name = start.ToString(start.Seconds == 0 ? @"hh\:mm" : @"hh\:mm\:ss", CultureInfo.InvariantCulture);
                if (_sessions.Any(d => d.Start == start)) { error = $"Session start {name} is listed twice."; return false; }
                _sessions.Add(new SessionDef { Name = name, Start = start, Flat = flat });
            }
            _sessions.Sort((a, b) => a.Start.CompareTo(b.Start));
            return true;
        }

        private static string FlatText(TimeSpan flat) => flat >= TimeSpan.FromDays(1) ? "00:00" : flat.ToString(@"hh\:mm", CultureInfo.InvariantCulture);

        private static string[] SplitList(string text) =>
            (text ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);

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
                    foreach (Straddle s in _open.ToList()) Finish(s, "STOPPED");
                    return;
                }
                Log("Strategy stopped: cancelling orders and closing positions on both symbols.", StrategyLoggingLevel.Trading);
                foreach (Straddle s in _open) s.Closing = "STOPPED";
                CancelWorkingOrdersOnSymbols("strategy stopped");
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
                foreach (Straddle s in _open.ToList()) Finish(s, "STOPPED" + (flat ? "" : " (not confirmed flat)"));
                if (flat) Log("Strategy stopped: both symbols are flat.", StrategyLoggingLevel.Trading);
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

        // Runs entries and flat times at the exact time (the timer alone can be up to TimerMs late),
        // and runs a step at once when woken (entry fill, stop / breakeven / trail trigger).
        private void FastLoop()
        {
            DateTime lastFiredUtc = DateTime.MinValue;
            while (!_stopping)
            {
                try
                {
                    DateTime target = NextScheduledUtc(lastFiredUtc);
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

        // The next time (UTC) after afterUtc that something is scheduled: a session start not handled yet,
        // the next straddle of a running session, or an open straddle's flat time. MaxValue if none.
        private DateTime NextScheduledUtc(DateTime afterUtc)
        {
            lock (_sync)
            {
                DateTime nowEt = ToEastern(DateTime.UtcNow), best = DateTime.MaxValue;
                void Consider(DateTime t) { if (t > afterUtc && t < best) best = t; }
                for (int day = 0; day <= 1; day++)
                {
                    DateTime dateEt = nowEt.Date.AddDays(day);
                    foreach (SessionDef d in _sessions)
                        if (d.HandledDay != dateEt && IsTradingDay(dateEt, d.Start))
                            Consider(EasternToUtc(dateEt + d.Start));
                }
                foreach (SessionDef d in _sessions)
                    if (d.ActiveDay != DateTime.MinValue && !_open.Any(s => s.Def == d) && d.NextEntryUtc < d.FlatUtc)
                        Consider(d.NextEntryUtc);
                foreach (Straddle s in _open)
                    if (s.Closing == null) Consider(s.FlatUtc);
                return best;
            }
        }

        private void Step(DateTime nowUtc)
        {
            DateTime nowEt = ToEastern(nowUtc);
            RunSessions(nowUtc, nowEt);
            foreach (Straddle s in _open.ToList()) Manage(s, nowUtc);
            foreach (Symbol s in new[] { MicroSymbol, MiniSymbol }) Reconcile(s, nowUtc);
            foreach (Straddle s in _open.ToList())
                if (IsFinished(s)) Finish(s, s.Closing ?? "CLOSED");
        }

        // Starts sessions at their start time, then opens straddles one at a time until the flat time.
        private void RunSessions(DateTime nowUtc, DateTime nowEt)
        {
            TimeSpan tod = nowEt.TimeOfDay;
            foreach (SessionDef d in _sessions)
            {
                // Session start.
                if (d.HandledDay != nowEt.Date && tod >= d.Start)
                {
                    d.HandledDay = nowEt.Date;
                    if (IsTradingDay(nowEt.Date, d.Start))
                    {
                        if (tod >= d.Flat || tod > d.Start + EntryLateLimit)
                        {
                            string why = $"strategy was not running at the {d.Start:hh\\:mm\\:ss} session start";
                            Log($"{d.Name} session MISSED at {nowEt:HH:mm:ss}: {why}.", StrategyLoggingLevel.Error);
                            WriteSkipRow(d, 0, "MISSED", why, nowEt);
                        }
                        else
                        {
                            d.ActiveDay = nowEt.Date;
                            d.FlatUtc = EasternToUtc(nowEt.Date + d.Flat);
                            d.NextEntryUtc = EasternToUtc(nowEt.Date + d.Start);
                            d.Count = 0;
                            d.NotConnectedLogged = false;
                            Log($"{d.Name} session started (flat {FlatText(d.Flat)} ET).", StrategyLoggingLevel.Trading);
                        }
                    }
                }

                if (d.ActiveDay == DateTime.MinValue) continue;
                if (nowUtc >= d.FlatUtc || d.NextEntryUtc >= d.FlatUtc)
                {
                    if (!_open.Any(s => s.Def == d))
                    {
                        Log($"{d.Name} session ended: {d.Count} straddle(s).", StrategyLoggingLevel.Trading);
                        d.ActiveDay = DateTime.MinValue;
                    }
                    continue;
                }
                if (_open.Any(s => s.Def == d) || nowUtc < d.NextEntryUtc) continue;

                if (!Core.Instance.Connections.All.Any(c => c.State == ConnectionState.Connected))
                {
                    if (!d.NotConnectedLogged) Log($"{d.Name} session: not connected; retrying every {NotConnectedRetrySeconds}s.", StrategyLoggingLevel.Error);
                    d.NotConnectedLogged = true;
                    d.NextEntryUtc = nowUtc.AddSeconds(NotConnectedRetrySeconds);
                    continue;
                }
                d.NotConnectedLogged = false;
                if (AccountStopHit(out string accountText))
                {
                    string why = "account stop loss: " + accountText;
                    Log($"{d.Name} session stopped at {nowEt:HH:mm:ss}: {why}. No more straddles this session.", StrategyLoggingLevel.Trading);
                    WriteSkipRow(d, d.Count + 1, "ACCOUNT_STOP", why, nowEt);
                    d.ActiveDay = DateTime.MinValue;
                    continue;
                }
                Enter(d, nowUtc, nowEt);
            }
        }

        // True when the account balance is AccountStopLoss or more below Starting Balance.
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

        // ------------------------------------------------------------------
        // Entry
        // ------------------------------------------------------------------

        private void Enter(SessionDef def, DateTime nowUtc, DateTime nowEt)
        {
            def.Count++;
            var s = new Straddle
            {
                Def = def,
                N = def.Count,
                DayEt = def.ActiveDay,
                FlatUtc = def.FlatUtc,
                ScheduledUtc = def.NextEntryUtc,
                EnteredUtc = nowUtc,
                EnteredEt = nowEt,
                EntryDeadlineUtc = nowUtc.AddSeconds(EntryFillTimeoutSeconds)
            };
            Side microSide = Direction == 0 ? Side.Buy : Side.Sell;
            Side miniSide = microSide == Side.Buy ? Side.Sell : Side.Buy;
            s.Legs.Add(new Leg { Name = "MICRO", Symbol = MicroSymbol, Qty = MicroQty, Side = microSide, FeePerSide = Math.Max(0, MicroFeePerSide) });
            s.Legs.Add(new Leg { Name = "MINI", Symbol = MiniSymbol, Qty = MiniQty, Side = miniSide, FeePerSide = Math.Max(0, MiniFeePerSide) });

            foreach (Leg leg in s.Legs)
            {
                leg.RefPrice = LastPrice(leg.Symbol);
                leg.PosBefore = NetPosition(leg.Symbol);
            }
            // Both market orders go out at the same time (PlaceOrder waits for the broker's reply).
            var jobs = new List<PlaceJob>();
            foreach (Leg leg in s.Legs)
            {
                if (double.IsNaN(leg.RefPrice) || leg.RefPrice <= 0) { leg.EntryFailed = true; leg.FailNote = "no price"; continue; }
                jobs.Add(new PlaceJob { S = s, Leg = leg, Role = Role.Entry, Side = leg.Side, Qty = leg.Qty, Type = OrderType.Market });
            }
            DateTime sentUtc = DateTime.UtcNow;
            PlaceMany(jobs);
            DateTime acceptedUtc = DateTime.UtcNow;
            foreach (PlaceJob j in jobs)
            {
                j.Leg.Entry = j.Ref;
                if (j.Ref == null) { j.Leg.EntryFailed = true; j.Leg.FailNote = j.Error; }
            }

            Log($"{s.Tag} ENTERED (flat {FlatText(def.Flat)} ET): " + string.Join(", ", s.Legs.Select(l =>
                    $"{l.Side} {l.Qty} {l.Symbol.Name} last {Fmt(l.RefPrice, "G10")}" + (l.EntryFailed ? $" FAILED: {l.FailNote}" : ""))) +
                $". Orders sent {(sentUtc - s.ScheduledUtc).TotalMilliseconds:F1}ms after {ToEastern(s.ScheduledUtc):HH:mm:ss}, " +
                $"accepted in {(acceptedUtc - sentUtc).TotalMilliseconds:F0}ms.", StrategyLoggingLevel.Trading);

            if (s.Legs.All(l => l.EntryFailed))
            {
                s.EntryResolved = true;
                s.Notes.Add("both entry orders failed: " + string.Join("; ", s.Legs.Select(l => $"{l.Name} {l.FailNote}")));
                WriteRow(s, "NO_TRADE", double.NaN, 0, double.NaN);
                def.NextEntryUtc = nowUtc.AddSeconds(WaitSeconds);
                return;
            }
            _open.Add(s);
            if (s.Legs.Any(l => l.EntryFailed))
                BeginClosing(s, "ENTRY_FAILED", "one entry order failed: " +
                    string.Join("; ", s.Legs.Where(l => l.EntryFailed).Select(l => $"{l.Name} {l.FailNote}")));
        }

        private double LastPrice(Symbol symbol) =>
            _last.TryGetValue(symbol.Id, out double p) && p > 0 ? p : symbol.Last;

        private double Level(Leg l, double ticksInFavour) => l.BasePrice + l.Dir * ticksInFavour * l.Symbol.TickSize;
        private double BackupTpPrice(Leg l) => RoundTick(l.Symbol, Level(l, BackupTakeProfitTicks));
        private double BackupStopPrice(Leg l) => RoundTick(l.Symbol, Level(l, -BackupStopTicks));

        // ------------------------------------------------------------------
        // Stop, breakeven and trailing stop (tick-level, on every trade print)
        // ------------------------------------------------------------------

        //   Before either side is out: a print at or beyond entry -/+ STOP_TICKS closes that side (STOP);
        //   the other side becomes the winner.
        //   Winner: best price tracked from then on. While the best is under TRAIL_ACTIVATE_TICKS in
        //   favour, a print at or beyond the entry closes it (BREAKEVEN). From then on, a print
        //   TRAIL_TICKS back from the best closes it (TRAIL).
        //   Levels are measured from the side's average entry fill, not rounded to the tick.
        private void CheckExit(Straddle s, Leg leg, double price)
        {
            if (s.Closing != null || leg.CloseReason != null || leg.Remaining * leg.Dir <= Eps || double.IsNaN(leg.EntryFill)) return;
            double tick = leg.Symbol.TickSize, entry = leg.EntryFill;
            double favour = (price - entry) * leg.Dir / tick;

            if (!leg.Winner)
            {
                if (favour <= -StopTicks + 1e-6)
                {
                    Trigger(s, leg, "STOP", Level(leg, -StopTicks), price);
                    foreach (Leg other in s.Legs.Where(l => l != leg)) MakeWinner(s, other, $"{leg.Name} stopped out");
                }
                return;
            }

            if (double.IsNaN(leg.Best) || (leg.Dir > 0 ? price > leg.Best : price < leg.Best)) leg.Best = price;
            double bestFavour = (leg.Best - entry) * leg.Dir / tick;
            if (bestFavour >= TrailActivateTicks - 1e-6)
            {
                double level = leg.Best - leg.Dir * TrailTicks * tick;
                if (!leg.TrailOn)
                {
                    leg.TrailOn = true;
                    Log($"{s.Tag} {leg.Name}: +{bestFavour:F0} ticks; {TrailTicks}-tick trail active (level {Fmt(level, "G10")}).", StrategyLoggingLevel.Trading);
                }
                if ((price - level) * leg.Dir <= 1e-9) Trigger(s, leg, "TRAIL", level, price);
            }
            else if (favour <= 1e-6)
                Trigger(s, leg, "BREAKEVEN", entry, price);
        }

        // The other side's stop triggered (or it went out by the backup stop): this side is the winner.
        private void MakeWinner(Straddle s, Leg leg, string why)
        {
            // A side still filling becomes the winner too; one already out or failed does not.
            if (leg.Winner || leg.CloseReason != null || leg.EntryFailed || !leg.HasPos && !IsWorking(leg.Entry)) return;
            leg.Winner = true;
            leg.Best = LastPrice(leg.Symbol);
            if (double.IsNaN(leg.Best) || leg.Best <= 0) leg.Best = leg.EntryFill;
            Log($"{s.Tag} {leg.Name}: {why}; winner stop at its entry {Fmt(leg.EntryFill, "G10")}, " +
                $"{TrailTicks}-tick trail from +{TrailActivateTicks} ticks (best so far {Fmt(leg.Best, "G10")}).", StrategyLoggingLevel.Trading);
            CheckExit(s, leg, leg.Best);
        }

        private void Trigger(Straddle s, Leg leg, string reason, double level, double price)
        {
            leg.CloseReason = reason;
            leg.CloseRefPrice = level;
            Log($"{s.Tag} {leg.Name} {reason}: {leg.Symbol.Name} traded {price} (level {Fmt(level, "G10")}, entry fill {Fmt(leg.EntryFill, "G10")}). " +
                $"Closing {leg.Remaining:G} at market.", StrategyLoggingLevel.Trading);
            _wake.Set();   // the fast loop sends the close at once (not from inside the price event)
        }

        // ------------------------------------------------------------------
        // Managing an open straddle
        // ------------------------------------------------------------------

        private void Manage(Straddle s, DateTime nowUtc)
        {
            if (s.Closing == null && nowUtc >= s.FlatUtc)
                BeginClosing(s, "FLAT_TIME", $"flat time {FlatText(s.Def.Flat)}");

            if (!s.EntryResolved) ResolveEntry(s, nowUtc);

            var protect = new List<Leg>();
            foreach (Leg leg in s.Legs)
            {
                TrackProtective(s, leg, leg.Tp, nowUtc);
                TrackProtective(s, leg, leg.Backup, nowUtc);

                // Over-filled (e.g. a backup order and a strategy close both filled): close the excess.
                if (leg.Remaining * leg.Dir < -Eps && leg.CloseReason == null && !IsWorking(leg.Entry))
                {
                    leg.CloseReason = "EXCESS";
                    Log($"{s.Tag} {leg.Name}: position is {leg.Remaining:G} against the entry side; closing the excess.",
                        StrategyLoggingLevel.Error);
                }

                if (leg.CloseReason != null) ManageClose(s, leg, nowUtc);
                else if (s.Closing == null && leg.HasPos) protect.Add(leg);

                // Side closed: its backup orders must not fill later.
                if (!leg.HasPos && leg.EntryQty > 0 && !IsWorking(leg.Entry))
                {
                    CancelRef(leg.Tp, "side closed");
                    CancelRef(leg.Backup, "side closed");
                }
            }
            if (protect.Count > 0) EnsureProtection(s, protect, nowUtc);
        }

        // Both market entries filled, or the fill timeout passed: decide what went in.
        private void ResolveEntry(Straddle s, DateTime nowUtc)
        {
            if (s.Legs.All(l => l.EntryFailed || l.EntryQty >= l.Qty - Eps)) { s.EntryResolved = true; return; }
            if (nowUtc < s.EntryDeadlineUtc) return;
            s.EntryResolved = true;

            foreach (Leg leg in s.Legs.Where(l => !l.EntryFailed && l.EntryQty < l.Qty - Eps))
            {
                if (IsWorking(leg.Entry)) CancelRef(leg.Entry, "entry not filled in time");
                double moved = (NetPosition(leg.Symbol) - leg.PosBefore) * leg.Dir;
                if (leg.EntryQty <= Eps && !IsWorking(leg.Entry) && Math.Abs(moved - leg.Qty) < Eps)
                {
                    // The account took the position but the broker never reported the fill.
                    ApplyFill(s, leg, leg.Entry, leg.Side, leg.Qty, leg.RefPrice, DateTime.UtcNow, true);
                    s.Notes.Add($"{leg.Name}: entry fill not reported; account shows {leg.Qty}, last price used");
                    Log($"{s.Tag} {leg.Name}: entry fill not reported but the account position moved by {leg.Qty}; " +
                        "using the last price.", StrategyLoggingLevel.Error);
                }
                else if (leg.EntryQty <= Eps)
                {
                    leg.EntryFailed = true;
                    leg.FailNote = $"not filled within {EntryFillTimeoutSeconds}s";
                }
                else
                    s.Notes.Add($"{leg.Name}: entry only {leg.EntryQty:G} of {leg.Qty} filled; rest cancelled");
            }

            if (s.Legs.All(l => l.EntryFailed))
            {
                s.Closing = s.Closing ?? "NO_TRADE";
                s.Notes.Add("no entry filled: " + string.Join("; ", s.Legs.Select(l => $"{l.Name} {l.FailNote}")));
                // A cancelled entry can still fill late: close it if it does.
                foreach (Leg leg in s.Legs) leg.CloseReason = leg.CloseReason ?? "ENTRY_FAILED";
            }
            else if (s.Legs.Any(l => l.EntryFailed) && s.Closing == null)
                BeginClosing(s, "ENTRY_FAILED", "entry did not fill: " +
                    string.Join("; ", s.Legs.Where(l => l.EntryFailed).Select(l => $"{l.Name} {l.FailNote}")));
        }

        // Places the broker backup take profit (limit) and backup stop (stop) once the side has filled.
        // All missing orders (both sides) are sent at the same time.
        private void EnsureProtection(Straddle s, IList<Leg> legs, DateTime nowUtc)
        {
            var jobs = new List<PlaceJob>();
            var ready = new List<Leg>();
            foreach (Leg leg in legs)
            {
                if (leg.EntryQty <= Eps || IsWorking(leg.Entry) && leg.EntryQty < leg.Qty - Eps) continue;
                if (leg.Tp != null && leg.Backup != null) continue;
                if (nowUtc < leg.ProtectNextUtc) continue;
                Side exit = leg.Side == Side.Buy ? Side.Sell : Side.Buy;
                double qty = Math.Abs(leg.Remaining);
                if (leg.Tp == null)
                    jobs.Add(new PlaceJob { S = s, Leg = leg, Role = Role.TakeProfit, Side = exit, Qty = qty, Type = OrderType.Limit, Price = BackupTpPrice(leg) });
                if (leg.Backup == null)
                    jobs.Add(new PlaceJob { S = s, Leg = leg, Role = Role.Backup, Side = exit, Qty = qty, Type = OrderType.Stop, Price = BackupStopPrice(leg) });
                ready.Add(leg);
            }
            if (jobs.Count == 0) return;
            PlaceMany(jobs);

            foreach (Leg leg in ready)
            {
                var failures = new List<string>();
                foreach (PlaceJob j in jobs.Where(x => x.Leg == leg))
                {
                    if (j.Role == Role.TakeProfit) { if (j.Ref != null) leg.Tp = j.Ref; else failures.Add("backup take profit: " + j.Error); }
                    else { if (j.Ref != null) leg.Backup = j.Ref; else failures.Add("backup stop: " + j.Error); }
                }
                if (failures.Count == 0)
                {
                    PlaceJob first = jobs.First(x => x.Leg == leg);
                    Log($"{s.Tag} {leg.Name}: entry fill {Fmt(leg.EntryFill, "G10")}; {first.Side} {first.Qty:G} {leg.Symbol.Name} backup take profit {BackupTpPrice(leg)} " +
                        $"and backup stop {BackupStopPrice(leg)} working (stop level {Fmt(Level(leg, -StopTicks), "G10")}).", StrategyLoggingLevel.Trading);
                    continue;
                }
                leg.ProtectFailures++;
                leg.ProtectNextUtc = nowUtc.AddSeconds(ProtectRetrySeconds);
                if (leg.ProtectFailures == 1 || leg.ProtectFailures % 12 == 0)
                    Log($"{s.Tag} {leg.Name}: order refused ({string.Join("; ", failures)}). Retrying every {ProtectRetrySeconds}s; " +
                        "the tick-level stop still applies.", StrategyLoggingLevel.Error);
                if (leg.ProtectFailures == 1) s.Notes.Add($"{leg.Name} refused: {string.Join("; ", failures)}");
            }
        }

        // A backup order that stops working without being cancelled by the strategy has filled
        // (or was rejected / cancelled elsewhere). Remembered so missing fill reports can be explained.
        private void TrackProtective(Straddle s, Leg leg, OrderRef r, DateTime nowUtc)
        {
            if (r == null || r.Gone) return;
            if (IsWorking(r)) { r.Seen = true; return; }
            if (r.CancelUtc != DateTime.MinValue) return;
            if (!r.Seen && (nowUtc - r.PlacedUtc).TotalSeconds < EntrySettleSeconds) return;
            r.Gone = true;
            if (leg.HasPos)
                Log($"{s.Tag} {leg.Name} {r.Role} order {r.Id} is no longer working " +
                    (r.Seen ? "(filled, or cancelled outside the strategy)" : "(never seen working: rejected?)") + ".",
                    r.Seen ? StrategyLoggingLevel.Trading : StrategyLoggingLevel.Error);
        }

        // ------------------------------------------------------------------
        // Strategy close orders (stop, breakeven, trail, flat time, failed entry, excess)
        // ------------------------------------------------------------------

        private void BeginClosing(Straddle s, string reason, string detail)
        {
            s.Closing = reason;
            Log($"{s.Tag} {reason}: {detail}. Cancelling its backup orders and closing at market.", StrategyLoggingLevel.Trading);
            foreach (Leg leg in s.Legs)
            {
                CancelRef(leg.Tp, reason);
                CancelRef(leg.Backup, reason);
                if (leg.CloseReason == null) leg.CloseRefPrice = LastPrice(leg.Symbol);
                leg.CloseReason = leg.CloseReason ?? reason;
            }
            if (reason == "FLAT_TIME") s.Notes.Add($"flat time {FlatText(s.Def.Flat)}");
        }

        //   One close order working at a time, sized from what this side still holds. It goes out at
        //   once: the backup orders are far away and are cancelled when the side is flat.
        //   Gone without reducing the position = rejected: retry every 5 s, every 30 s after 12 in a row.
        private void ManageClose(Straddle s, Leg leg, DateTime nowUtc)
        {
            double pos = leg.Remaining;
            if (Math.Abs(pos) < Eps)
            {
                if (!IsWorking(leg.Entry) && !IsWorking(leg.Close))
                {
                    if (leg.CloseAttempts > 0)
                        Log($"{s.Tag} {leg.Name}: flat after {leg.CloseAttempts} close order(s) ({leg.CloseReason}).", StrategyLoggingLevel.Trading);
                    leg.CloseReason = null;
                    leg.CloseAttempts = leg.CloseRejects = 0;
                    leg.Close = null;
                }
                return;
            }
            if (IsWorking(leg.Entry)) return;   // the entry is still filling

            if (leg.Close != null)
            {
                if (IsWorking(leg.Close) || !leg.Close.Seen && (nowUtc - leg.Close.PlacedUtc).TotalSeconds < 2) return;
                if (Math.Abs(pos) >= Math.Abs(leg.Close.PosAtSend) - Eps) leg.CloseRejects++;
                else leg.CloseRejects = 0;
                leg.Close = null;
            }
            if (nowUtc < leg.CloseNextUtc) return;

            // Never send more than the account holds in that direction (fills can go unreported).
            double actual = NetPosition(leg.Symbol);
            double qty = Math.Sign(actual) == Math.Sign(pos) ? Math.Min(Math.Abs(pos), Math.Abs(actual)) : 0;
            if (qty < Eps)
            {
                if (!leg.NoPositionLogged)
                    Log($"{s.Tag} {leg.Name}: {Math.Abs(pos):G} to close but the account shows {actual:G} {leg.Symbol.Name}; " +
                        "waiting for the fills to be reported.", StrategyLoggingLevel.Error);
                leg.NoPositionLogged = true;
                leg.CloseNextUtc = nowUtc.AddSeconds(CloseRetrySeconds);
                return;
            }
            leg.NoPositionLogged = false;

            Side side = pos > 0 ? Side.Sell : Side.Buy;
            int rejectsBefore = leg.CloseRejects;
            leg.CloseAttempts++;
            leg.Close = Place(s, leg, Role.Close, side, qty, OrderType.Market, double.NaN, leg.CloseReason, out string error);
            if (leg.Close != null)
            {
                leg.Close.PosAtSend = pos;
                Log($"{s.Tag} {leg.Name} close #{leg.CloseAttempts} ({leg.CloseReason}): {side} {qty:G} {leg.Symbol.Name} at market " +
                    $"(order {leg.Close.Id}).", StrategyLoggingLevel.Trading);
            }
            else
            {
                leg.CloseRejects++;
                Log($"{s.Tag} {leg.Name} close #{leg.CloseAttempts} ({leg.CloseReason}) REJECTED: {side} {qty:G} {leg.Symbol.Name}: " +
                    $"{error} ({leg.CloseRejects} in a row).", StrategyLoggingLevel.Error);
            }
            if (rejectsBefore < CloseSlowAfterRejects && leg.CloseRejects >= CloseSlowAfterRejects)
                Log($"{s.Tag} {leg.Name}: {CloseSlowAfterRejects} rejected closes in a row; retrying every {CloseSlowRetrySeconds}s.",
                    StrategyLoggingLevel.Error);
            leg.CloseNextUtc = nowUtc.AddSeconds(leg.CloseRejects >= CloseSlowAfterRejects ? CloseSlowRetrySeconds : CloseRetrySeconds);
        }

        // ------------------------------------------------------------------
        // Missing fill reports: compare the account with the reported fills
        // ------------------------------------------------------------------

        private void Reconcile(Symbol symbol, DateTime nowUtc)
        {
            SymbolCheck c = _checks[symbol.Id];
            var legs = _open.SelectMany(s => s.Legs.Select(l => (s, l))).Where(x => SameSymbol(x.l.Symbol, symbol)).ToList();
            double expected = legs.Sum(x => x.l.Remaining);
            double actual = NetPosition(symbol);
            bool settling = legs.Any(x => IsWorking(x.l.Entry) || IsWorking(x.l.Close)
                                          || (nowUtc - x.s.EnteredUtc).TotalSeconds < EntrySettleSeconds);
            if (Math.Abs(expected - actual) < Eps || settling)
            {
                c.MismatchSinceUtc = DateTime.MinValue;
                c.MismatchLogged = false;
                return;
            }
            if (c.MismatchSinceUtc == DateTime.MinValue) { c.MismatchSinceUtc = nowUtc; return; }
            if ((nowUtc - c.MismatchSinceUtc).TotalSeconds < MismatchConfirmSeconds) return;

            // The account is flat: every side on this symbol is closed, whatever was reported.
            if (Math.Abs(actual) < Eps)
            {
                foreach (var (s, l) in legs.Where(x => x.l.HasPos)) ForceFlat(s, l, "account flat");
                return;
            }
            // One side's backup order is gone and the account is short exactly that side's position.
            var gone = legs.Where(x => x.l.HasPos && (x.l.Tp?.Gone == true || x.l.Backup?.Gone == true)).ToList();
            foreach (var (s, l) in gone)
            {
                if (Math.Abs(expected - actual - l.Remaining) < Eps) { ForceFlat(s, l, $"its {(l.Tp?.Gone == true ? "backup take profit" : "backup stop")} order is gone"); return; }
            }
            if (!c.MismatchLogged)
            {
                c.MismatchLogged = true;
                Log($"{symbol.Name}: account position {actual:G} but the reported fills add up to {expected:G} " +
                    $"({string.Join(", ", legs.Select(x => $"{x.s.Tag} {x.l.Name} {x.l.Remaining:G}"))}). Check the platform.",
                    StrategyLoggingLevel.Error);
            }
        }

        private void ForceFlat(Straddle s, Leg leg, string why)
        {
            leg.ForcedFlat = true;
            leg.ForcedMark = leg.Tp?.Gone == true ? leg.Tp.Price
                : leg.Backup?.Gone == true ? leg.Backup.Price
                : !double.IsNaN(leg.ExitFill) ? leg.ExitFill
                : LastPrice(leg.Symbol);
            s.Notes.Add($"{leg.Name}: broker did not report the exit of {Math.Abs(leg.Pos):G} contract(s) ({why}); " +
                        $"P&L uses {Fmt(leg.ForcedMark, "G10")} for them");
            Log($"{s.Tag} {leg.Name}: treating {Math.Abs(leg.Pos):G} {leg.Symbol.Name} as closed ({why}); " +
                "the broker did not report those exit fills.", StrategyLoggingLevel.Error);
            OnSideExited(s, leg, leg.Tp?.Gone == true ? "BACKUP_TP" : leg.Backup?.Gone == true ? "BACKUP_STOP" : leg.CloseReason ?? "CLOSED");
        }

        // A side went flat. Out by the backup stop (the strategy missed its stop): the other side
        // becomes the winner, as after a STOP. Any other exit changes nothing.
        private void OnSideExited(Straddle s, Leg leg, string how)
        {
            if (how != "BACKUP_STOP" || s.Closing != null) return;
            foreach (Leg other in s.Legs.Where(l => l != leg)) MakeWinner(s, other, $"{leg.Name} out by the backup stop");
        }

        // ------------------------------------------------------------------
        // Finish
        // ------------------------------------------------------------------

        private bool IsFinished(Straddle s)
        {
            return s.EntryResolved && s.Legs.All(l => !l.HasPos && !IsWorking(l.Entry) && !IsWorking(l.Close));
        }

        private void Finish(Straddle s, string outcome)
        {
            // Every working order of this straddle is cancelled.
            foreach (Leg leg in s.Legs)
                foreach (OrderRef r in new[] { leg.Entry, leg.Tp, leg.Backup, leg.Close })
                    CancelRef(r, "straddle finished");
            _open.Remove(s);

            double gross = 0, fees = 0;
            bool unknown = false;
            foreach (Leg leg in s.Legs)
            {
                fees += leg.Fees;
                if (leg.EntryQty <= Eps) continue;
                double g = LegGross(leg);
                if (double.IsNaN(g)) unknown = true; else gross += g;
            }
            double net = unknown ? double.NaN : gross - fees;
            if (!double.IsNaN(net)) _cumulativePnl += net;

            // Next straddle of this session after the wait (none after the flat time).
            DateTime nowUtc = DateTime.UtcNow;
            if (s.Def.ActiveDay == s.DayEt) s.Def.NextEntryUtc = nowUtc.AddSeconds(WaitSeconds);
            bool more = s.Def.ActiveDay == s.DayEt && s.Def.NextEntryUtc < s.Def.FlatUtc && !_stopping;

            Log($"{s.Tag} closed ({outcome}): " + string.Join(", ", s.Legs.Select(l =>
                    $"{l.Name} {l.Side} {l.EntryQty:G} {l.Symbol.Name} fill {Fmt(l.EntryFill, "G10")} " +
                    $"out {Fmt(l.ExitFill, "G10")} P&L {Fmt(LegGross(l))}{(l.ExitReason.Length > 0 ? " " + l.ExitReason : "")} " +
                    $"(MAE {Fmt(l.MaeTicks, "F0")}t, MFE {Fmt(l.MfeTicks, "F0")}t, " +
                    $"slippage entry {Fmt(l.EntrySlipTicks, "F1")}t exit {Fmt(l.ExitSlipTicks, "F1")}t)")) +
                $". Gross {Fmt(unknown ? double.NaN : gross)}, fees {fees:F2}, net {Fmt(net)}, this run {_cumulativePnl:F2}. " +
                (more ? $"Next straddle at {ToEastern(s.Def.NextEntryUtc):HH:mm:ss} ET." : "No more straddles this session."),
                StrategyLoggingLevel.Trading);

            foreach (Leg leg in s.Legs.Where(l => l.EntryFailed))
                s.Notes.Add($"{leg.Name} {leg.Symbol.Name} entry failed: {leg.FailNote}");
            if (unknown) s.Notes.Add("exit price unknown for a side; P&L unknown");
            WriteRow(s, outcome, unknown ? double.NaN : gross, fees, net);
        }

        // Realized P&L in dollars. Contracts whose exit was never reported are valued at ForcedMark.
        private static double LegGross(Leg leg)
        {
            if (leg.EntryQty <= Eps) return double.NaN;
            double points = leg.Cash;
            if (Math.Abs(leg.Pos) > Eps)
            {
                double mark = !double.IsNaN(leg.ForcedMark) ? leg.ForcedMark : leg.ExitFill;
                if (double.IsNaN(mark)) return double.NaN;
                points += leg.Pos * mark;
            }
            return points / leg.Symbol.TickSize * TickValue(leg.Symbol);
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
                    _last[symbol.Id] = last.Price;
                    foreach (Straddle s in _open.ToList())
                        foreach (Leg leg in s.Legs.Where(l => SameSymbol(l.Symbol, symbol)))
                        {
                            UpdateExcursion(leg, last.Price);
                            CheckExit(s, leg, last.Price);
                        }
                }
                catch (Exception ex) { Log("Price update error: " + ex, StrategyLoggingLevel.Error); }
            }
        }

        private static void UpdateExcursion(Leg leg, double price)
        {
            if (!leg.HasPos || double.IsNaN(leg.EntryFill) || price <= 0) return;
            double ticks = (price - leg.EntryFill) * leg.Dir / leg.Symbol.TickSize;
            leg.MaeTicks = Math.Min(double.IsNaN(leg.MaeTicks) ? 0 : leg.MaeTicks, ticks);
            leg.MfeTicks = Math.Max(double.IsNaN(leg.MfeTicks) ? 0 : leg.MfeTicks, ticks);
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
                if (!_open.Contains(r.Straddle))
                {
                    Log($"{r.Straddle.Tag} {r.Leg.Name}: fill after the straddle was finished: {trade.Side} {trade.Quantity} " +
                        $"{trade.Symbol?.Name} @ {trade.Price} (order {trade.OrderId}). Check the platform.", StrategyLoggingLevel.Error);
                    return;
                }
                ApplyFill(r.Straddle, r.Leg, r, trade.Side, trade.Quantity, trade.Price, trade.DateTime, false);
                return;
            }

            // Unknown order id: an entry still filling on that side, else the oldest open side it reduces.
            var legs = _open.SelectMany(s => s.Legs.Select(l => (s, l))).Where(x => SameSymbol(x.l.Symbol, trade.Symbol)).ToList();
            var match = legs.FirstOrDefault(x => trade.Side == x.l.Side && IsWorking(x.l.Entry) && x.l.EntryQty < x.l.Qty - Eps);
            if (match.l == null)
                match = legs.FirstOrDefault(x => x.l.HasPos && (trade.Side == Side.Buy ? -1 : 1) * Math.Sign(x.l.Remaining) > 0);
            if (match.l == null)
            {
                if (IsOurSymbol(trade.Symbol))
                    Log($"Unmatched execution on {trade.Symbol?.Name}: {trade.Side} {trade.Quantity} @ {trade.Price} (order {trade.OrderId}).",
                        StrategyLoggingLevel.Error);
                return;
            }
            Log($"Execution on {trade.Symbol?.Name} with unknown order {trade.OrderId}; assigned to the {match.s.Tag} {match.l.Name} side.",
                StrategyLoggingLevel.Error);
            OrderRef guess = trade.Side == match.l.Side && IsWorking(match.l.Entry) ? match.l.Entry : null;
            ApplyFill(match.s, match.l, guess, trade.Side, trade.Quantity, trade.Price, trade.DateTime, false);
        }

        private void ApplyFill(Straddle s, Leg leg, OrderRef r, Side side, double qty, double price, DateTime timeUtc, bool synthetic)
        {
            double signed = side == Side.Buy ? qty : -qty;
            bool isEntry = r != null && r.Role == Role.Entry;
            // An exit's price counts toward MAE / MFE: update while the side is still open.
            if (!isEntry) UpdateExcursion(leg, price);
            leg.Pos += signed;
            leg.Cash -= signed * price;
            DateTime et = ToEastern(timeUtc == default ? DateTime.UtcNow : timeUtc);

            if (isEntry)
            {
                leg.EntryQty += qty;
                leg.EntryNotional += price * qty;
                if (leg.FirstEntryEt == DateTime.MinValue) leg.FirstEntryEt = et;
                UpdateExcursion(leg, price);
                if (!synthetic)
                    Log($"{s.Tag} {leg.Name} entry fill: {side} {qty:G} {leg.Symbol.Name} @ {price}.", StrategyLoggingLevel.Trading);
                // Fully filled: wake the fast loop to place the backup orders now. Not placed from here,
                // because this runs inside the platform's fill event.
                if (leg.EntryQty >= leg.Qty - Eps) _wake.Set();
                // The stop is live from the first fill: check the latest print against the new average.
                if (_last.TryGetValue(leg.Symbol.Id, out double lastPrice)) CheckExit(s, leg, lastPrice);
            }
            else
            {
                leg.ExitQty += qty;
                leg.ExitNotional += price * qty;
                if (leg.FirstExitEt == DateTime.MinValue) leg.FirstExitEt = et;
                string reason = r == null ? "CLOSED"
                    : r.Role == Role.TakeProfit ? "BACKUP_TP"
                    : r.Role == Role.Backup ? "BACKUP_STOP"
                    : r.Reason ?? "CLOSED";
                // Exit slippage vs the level that triggered this exit (not for an excess close).
                double exitRef = r == null || r.Reason == "EXCESS" ? double.NaN
                    : r.Role == Role.TakeProfit || r.Role == Role.Backup ? r.Price
                    : leg.CloseRefPrice;
                if (!double.IsNaN(exitRef) && exitRef > 0)
                {
                    leg.ExitSlipTickQty += (exitRef - price) * leg.Dir / leg.Symbol.TickSize * qty;
                    leg.ExitSlipQty += qty;
                }
                if (leg.ExitReason.Length == 0) leg.ExitReason = reason;
                else if (!leg.ExitReason.Split('+').Contains(reason)) leg.ExitReason += "+" + reason;
                Log($"{s.Tag} {leg.Name} exit fill ({reason}): {side} {qty:G} {leg.Symbol.Name} @ {price}.", StrategyLoggingLevel.Trading);

                // Side now flat: cancel its backup orders at once rather than on the next step.
                // The side-closed check in Manage stays as the fallback.
                if (!leg.HasPos)
                {
                    CancelRef(leg.Tp, "side flat");
                    CancelRef(leg.Backup, "side flat");
                    OnSideExited(s, leg, reason);
                }
            }

            // P&L fees: the input rate per contract per fill (broker-reported fees are not used).
            leg.Fees += qty * leg.FeePerSide;
        }

        // ------------------------------------------------------------------
        // Orders and positions
        // ------------------------------------------------------------------

        private sealed class PlaceJob
        {
            public Straddle S;
            public Leg Leg;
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

        private OrderRef Place(Straddle s, Leg leg, Role role, Side side, double qty, string orderType, double price, string reason, out string error)
        {
            var j = new PlaceJob { S = s, Leg = leg, Role = role, Side = side, Qty = qty, Type = orderType, Price = price, Reason = reason };
            PlaceMany(new[] { j });
            error = j.Error;
            return j.Ref;
        }

        // Sends the orders at the same time: PlaceOrder blocks until the broker answers (~40ms here),
        // so one after the other would delay each later order by that much. The first goes out on this
        // thread, the rest on their own threads. Called under _sync; the results are recorded here.
        private void PlaceMany(IList<PlaceJob> jobs)
        {
            if (jobs.Count == 0) return;
            foreach (PlaceJob j in jobs)
            {
                string role = j.Role == Role.Close ? j.Reason : j.Role == Role.TakeProfit ? "BACKUPTP" : j.Role == Role.Backup ? "BACKUPSTOP" : "ENTRY";
                var p = new PlaceOrderRequestParameters
                {
                    Symbol = j.Leg.Symbol,
                    Account = CurrentAccount,
                    Side = j.Side,
                    Quantity = j.Qty,
                    OrderTypeId = j.Type,
                    TimeInForce = TimeInForce.Day,
                    Comment = $"STR{j.S.Def.Name.Replace(":", "")}N{j.S.N}_{j.Leg.Name}_{role}"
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
                    Id = j.Result.OrderId, Straddle = j.S, Leg = j.Leg, Role = j.Role, Reason = j.Reason,
                    Price = j.Price, Qty = j.Qty, PlacedUtc = DateTime.UtcNow
                };
                _orders[j.Ref.Id] = j.Ref;
            }
            while (_deferredTrades.TryDequeue(out Trade t)) HandleTrade(t);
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
        private readonly System.Collections.Concurrent.ConcurrentQueue<Trade> _deferredTrades = new System.Collections.Concurrent.ConcurrentQueue<Trade>();

        private static Order FindOrder(string id) => Core.Instance.Orders.FirstOrDefault(o => o.Id == id);

        private static bool IsWorking(OrderRef r)
        {
            if (r == null) return false;
            Order o = FindOrder(r.Id);
            return o != null && IsWorking(o);
        }

        private void CancelRef(OrderRef r, string reason)
        {
            if (r == null) return;
            Order o = FindOrder(r.Id);
            if (o == null || !IsWorking(o)) return;
            if (r.CancelUtc != DateTime.MinValue && (DateTime.UtcNow - r.CancelUtc).TotalSeconds < CloseRetrySeconds) return;
            r.CancelUtc = DateTime.UtcNow;
            TradingOperationResult result = Core.Instance.CancelOrder((IOrder)o);
            if (result.Status != TradingOperationResultStatus.Success)
                Log($"Cancel failed ({reason}): {r.Straddle.Tag} {r.Leg.Name} {r.Role} order {r.Id}: {result.Message}", StrategyLoggingLevel.Error);
        }

        // Net position on the account for a symbol: + long, - short.
        private double NetPosition(Symbol symbol)
        {
            return Core.Instance.Positions.Where(p => IsOurAccount(p.Account) && SameSymbol(p.Symbol, symbol))
                .Sum(p => p.Side == Side.Buy ? p.Quantity : -p.Quantity);
        }

        private bool IsOurSymbol(Symbol s) => SameSymbol(s, MicroSymbol) || SameSymbol(s, MiniSymbol);

        private bool AnyPositionsOrWorkingOrders()
        {
            return Core.Instance.Positions.Any(p => IsOurAccount(p.Account) && IsOurSymbol(p.Symbol))
                || Core.Instance.Orders.Any(o => IsOurAccount(o.Account) && IsOurSymbol(o.Symbol) && IsWorking(o));
        }

        private static bool IsWorking(Order o)
        {
            return o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled;
        }

        private void CancelWorkingOrdersOnSymbols(string reason)
        {
            foreach (Order order in Core.Instance.Orders.Where(o => IsOurAccount(o.Account) && IsWorking(o) && IsOurSymbol(o.Symbol)).ToList())
            {
                TradingOperationResult result = Core.Instance.CancelOrder((IOrder)order);
                if (result.Status != TradingOperationResultStatus.Success)
                    Log($"Cancel failed ({reason}): order {order.Id} {order.Symbol?.Name}: {result.Message}", StrategyLoggingLevel.Error);
            }
        }

        private void CloseAllPositions(string reason)
        {
            foreach (Position p in Core.Instance.Positions.Where(p => IsOurAccount(p.Account) && IsOurSymbol(p.Symbol)).ToList())
            {
                TradingOperationResult result = Core.Instance.ClosePosition(p);
                if (result.Status == TradingOperationResultStatus.Success)
                    Log($"Close requested ({reason}): {p.Symbol?.Name} {p.Side} {p.Quantity}.", StrategyLoggingLevel.Trading);
                else
                    Log($"Close refused ({reason}): {p.Symbol?.Name} {p.Side} {p.Quantity}: {result.Message}.", StrategyLoggingLevel.Error);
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

        private static double RoundTick(Symbol s, double price)
        {
            if (double.IsNaN(price)) return price;
            return Math.Round(Math.Round(price / s.TickSize) * s.TickSize, 10);
        }

        private static double TickValue(Symbol s)
        {
            double v = s.GetTickCost(s.Last);
            return double.IsNaN(v) || v <= 0 ? s.GetTickCost(1) : v;
        }

        // ------------------------------------------------------------------
        // CSV log
        // ------------------------------------------------------------------

        private const int CsvColumnsPerSide = 14;
        // Slippage in ticks, + = worse than the reference. Entry: fill vs the last price when the entry
        // was sent. Exit: fill vs the trigger level (stop, entry, trail level; last price at flat time)
        // or the backup order price. slippage_usd = both sides' entry + exit slippage in dollars.
        private const string CsvHeader =
            "date,session,straddle,outcome,detail,entry_time," +
            "micro_symbol,micro_side,micro_qty,micro_entry_price,micro_fill,micro_exit,micro_exit_reason,micro_pnl," +
            "micro_mae_ticks,micro_mfe_ticks,micro_fill_time,micro_exit_time,micro_entry_slip_ticks,micro_exit_slip_ticks," +
            "mini_symbol,mini_side,mini_qty,mini_entry_price,mini_fill,mini_exit,mini_exit_reason,mini_pnl," +
            "mini_mae_ticks,mini_mfe_ticks,mini_fill_time,mini_exit_time,mini_entry_slip_ticks,mini_exit_slip_ticks," +
            "gross_pnl,fees,slippage_usd,net_pnl,run_pnl_after";

        private static double SlippageUsd(Leg l)
        {
            double ticks = (double.IsNaN(l.EntrySlipTicks) ? 0 : l.EntrySlipTicks * l.EntryQty) + l.ExitSlipTickQty;
            return ticks * TickValue(l.Symbol);
        }

        private void WriteRow(Straddle s, string outcome, double gross, double fees, double net)
        {
            var v = new List<string>
            {
                s.DayEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                s.Def.Name,
                s.N.ToString(CultureInfo.InvariantCulture),
                outcome,
                CsvText(string.Join("; ", s.Notes.Distinct())),
                s.EnteredEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            };
            foreach (string name in new[] { "MICRO", "MINI" })
            {
                Leg l = s.Legs.FirstOrDefault(x => x.Name == name);
                v.Add(l?.Symbol?.Name ?? "");
                v.Add(l == null ? "" : l.Side.ToString());
                v.Add(l == null ? "" : l.EntryQty.ToString("G", CultureInfo.InvariantCulture));
                v.Add(Csv(l?.RefPrice, "G10"));
                v.Add(Csv(l?.EntryFill, "G10"));
                v.Add(Csv(l?.ExitFill, "G10"));
                v.Add(l?.ExitReason ?? "");
                v.Add(Csv(l == null ? (double?)null : LegGross(l)));
                v.Add(Csv(l?.MaeTicks, "F1"));
                v.Add(Csv(l?.MfeTicks, "F1"));
                v.Add(l == null || l.FirstEntryEt == DateTime.MinValue ? "" : TimeText(l.FirstEntryEt));
                v.Add(l == null || l.FirstExitEt == DateTime.MinValue ? "" : TimeText(l.FirstExitEt));
                v.Add(Csv(l?.EntrySlipTicks, "F2"));
                v.Add(Csv(l?.ExitSlipTicks, "F2"));
            }
            v.Add(Csv(gross));
            v.Add(Csv(fees));
            v.Add(Csv(s.Legs.Where(l => l.EntryQty > Eps).Sum(SlippageUsd)));
            v.Add(Csv(net));
            v.Add(Csv(_cumulativePnl));
            AppendCsv(v);
        }

        // A row for a session start or straddle that did not trade: no side data, just the reason.
        private void WriteSkipRow(SessionDef def, int n, string outcome, string detail, DateTime nowEt)
        {
            var v = new List<string>
            {
                nowEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                def.Name,
                n > 0 ? n.ToString(CultureInfo.InvariantCulture) : "",
                outcome,
                CsvText(detail),
                nowEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
            };
            v.AddRange(Enumerable.Repeat("", 2 * CsvColumnsPerSide + 4));   // both sides, then gross / fees / slippage / net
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

        // Evening sessions (18:00+) trade Sunday-Thursday (the Globex session opening at 18:00);
        // every other session Monday-Friday.
        private static bool IsTradingDay(DateTime dateEt, TimeSpan start)
        {
            if (dateEt == DateTime.MinValue) return false;
            DayOfWeek d = dateEt.DayOfWeek;
            return start >= EveningFrom
                ? d != DayOfWeek.Friday && d != DayOfWeek.Saturday
                : d != DayOfWeek.Saturday && d != DayOfWeek.Sunday;
        }

        private static DateTime EasternToUtc(DateTime et)
        {
            DateTime local = DateTime.SpecifyKind(et, DateTimeKind.Unspecified);
            return Eastern.IsInvalidTime(local) ? TimeZoneInfo.ConvertTimeToUtc(local.AddHours(1), Eastern)
                : TimeZoneInfo.ConvertTimeToUtc(local, Eastern);
        }
    }
}
