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
    /// Micro / mini straddle, independent legs per day (ET). Defaults:
    ///   09:30 leg: enter 09:30:00, flat 10:15, TP 85 ticks
    ///   10:00 leg: enter 10:00:00, flat 10:15, TP 85 ticks
    ///   02:01 leg: enter 02:01:00, flat 03:00, TP 100 ticks
    ///   19:01 leg: enter 19:01:00, flat 20:00, TP 100 ticks, skipped if the minute before entry
    ///              traded under 497 contracts (volume filter, see below)
    ///   23:01 leg: enter 23:01:00, flat 00:00 (midnight), TP 100 ticks, no volume filter
    /// A leg entering 09:30-16:00 ET uses the morning TP; any other leg uses the overnight TP.
    /// Legs entering 18:00 or later trade Sunday-Thursday evenings (the Globex session that opens
    /// at 18:00); all other legs trade Monday-Friday. A flat time of 00:00 means midnight.
    ///
    /// Volume filter: contracts traded in the 1 minute before entry (e.g. 19:00:00-19:01:00),
    /// counted from the trade prints on the volume symbol (MNQ by default). A leg listed in the
    /// minimum-volume input is skipped when that minute's volume is below its minimum, or when the
    /// strategy was not running for the whole minute (volume not measured). The 1-minute volume of
    /// both symbols is logged and written to the CSV for every leg.
    ///
    /// Range filter: high - low in ticks over the N minutes before entry, from the same trade prints.
    /// Default 09:30=192:30: the 09:30 leg is skipped when the 09:00:00-09:29:59 range is under 192
    /// ticks, or when the strategy was not running for that whole window.
    /// Each leg is independent: one straddle per leg per day, and the 10:00 leg opens even if
    /// the 09:30 leg is still open (their orders and positions are tracked separately).
    ///
    /// Each straddle: market buy 10 micro (MNQ) + market sell 1 mini (NQ), both at once.
    /// If one side fails to fill, the side that filled is closed at once.
    ///
    /// Prices come from 1-minute bars built from the trade prints (the strategy only acts on bar
    /// closes). Entry price = the 1-minute bar close at the entry time, i.e. the last trade before
    /// it. TP and stops are measured from the actual entry fill (entry price until it is known):
    ///   - Take profit: broker LIMIT order at entry +/- TP ticks.
    ///   - Stop: strategy-managed. When a 1-minute bar closes 20+ ticks against the entry, that
    ///     side alone is closed with a MARKET order (its TP is cancelled first). The other side
    ///     is untouched. Rejected closes are retried every 5 s (every 30 s after 12 rejects).
    ///   - Backup stop: broker STOP order at entry -/+ 175 ticks, placed with the TP. It sits on the
    ///     server and is only the failure backup: it fills if the strategy dies (crash, disconnect)
    ///     and price runs 175 ticks against. With the strategy running it should almost never fill.
    ///   - Breakeven tighten: when one side exits by the bar-close stop or the backup stop, the other
    ///     side's bar-close stop moves to BREAKEVEN_TICKS (default 0 = its entry fill) for bars closing
    ///     after that exit. A take-profit or flat-time exit changes nothing. TP and backup orders are
    ///     never changed.
    /// When one side closes, its remaining TP / backup stop are cancelled.
    /// At the flat time, the leg's working orders are cancelled and what is open is closed at market.
    /// When both sides are closed, every working order of that leg is cancelled.
    ///
    /// Log: Downloads\Straddle_trades.csv, one row per leg per day, with the 1-minute volume before
    /// entry and the slippage per side (entry: fill vs entry price; exit: fill vs the price that
    /// triggered the exit). Nothing is saved between runs.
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

        [InputParameter("Entry times (ET, comma separated)", 7)]
        public string EntryTimesText = "09:30, 10:00, 02:01, 19:01, 23:01";


        // Label kept as before so saved settings still load (00:00 = midnight).
        [InputParameter("Flat times (ET, same order as entry times)", 8)]
        public string FlatTimesText = "10:15, 10:15, 03:00, 20:00, 00:00";


        [InputParameter("Stop - 1-minute bar close (ticks, STOP_TICKS)", 9, 1, 100000, 1, 0)]
        public int StopTicks = 20;

        [InputParameter("Take profit, legs 09:30-16:00 (ticks, TP_TICKS_MORNING)", 10, 1, 100000, 1, 0)]
        public int TpTicksMorning = 85;

        [InputParameter("Take profit, other legs (ticks, TP_TICKS_OVERNIGHT)", 11, 1, 100000, 1, 0)]
        public int TpTicksOvernight = 100;

        [InputParameter("Backup broker stop if the strategy fails (ticks, FAILURE_BACKUP_TICKS)", 14, 1, 100000, 1, 0)]
        public int BackupTicks = 175;

        // Used for a fill only when the broker does not report a fee for it (none, or 0).
        [InputParameter("Micro fee per side ($, when broker fee not reported)", 15, 0, 100, 0.01, 2)]
        public double MicroFeePerSide = 0.60;

        [InputParameter("Mini fee per side ($, when broker fee not reported)", 16, 0, 100, 0.01, 2)]
        public double MiniFeePerSide = 0.65;

        [InputParameter("Starting Balance", 17)]
        public double StartingBalance { get; set; }

        // Hard skip: entry time = minimum contracts traded in the minute before entry.
        [InputParameter("Minimum 1-minute volume before entry (entry=contracts, e.g. 19:01=497)", 18)]
        public string MinVolumeText = "19:01=497";

        [InputParameter("Volume / range filters measured on", 19, variants: new object[]
        {
            "Mini symbol (NQ)", 0,
            "Micro symbol (MNQ)", 1
        })]
        public int VolumeSymbolChoice = 1;

        // Hard skip: entry time = minimum high-low range (ticks) over the N minutes before entry.
        // 09:30=192:30 skips 09:30 when the 09:00:00-09:29:59 range is under 192 ticks.
        [InputParameter("Minimum range before entry (entry=ticks:minutes, e.g. 09:30=192:30)", 20)]
        public string MinRangeText = "09:30=192:30";

        // When one side exits at a loss (bar-close stop or backup stop), the other side's bar-close
        // stop moves from STOP_TICKS to this many ticks against its entry fill (0 = the entry price).
        [InputParameter("Breakeven stop for the other side after a side stops out (ticks, BREAKEVEN_TICKS)", 21, -100000, 100000, 1, 0)]
        public int BreakevenTicks = 0;

        // Account stop loss: no new straddle opens while the account balance is this many dollars or
        // more below Starting Balance. Open straddles are managed as usual. 0 = off.
        [InputParameter("Account stop loss: no new straddles at balance - Starting Balance <= -this ($, 0 = off)", 22, 0, 10000000, 1, 0)]
        public double AccountStopLoss = 600;

        // Account take profit: no new straddle opens once the account balance is this many dollars or
        // more above Starting Balance. Open straddles are managed as usual. 0 = off.
        [InputParameter("Account take profit: no new straddles at balance - Starting Balance >= this ($, 0 = off)", 24, 0, 10000000, 1, 0)]
        public double AccountTakeProfit = 100;

        // ------------------------------------------------------------------
        // Constants
        // ------------------------------------------------------------------

        private const int TimerMs = 50;
        // Entry trigger: sleep until this long before an entry time, then spin to the exact time.
        private static readonly TimeSpan EntrySpinLead = TimeSpan.FromMilliseconds(40);
        private static readonly TimeSpan MorningFrom = new TimeSpan(9, 30, 0);
        private static readonly TimeSpan MorningUntil = new TimeSpan(16, 0, 0);
        // Legs entering from 18:00 belong to the evening session: Sunday-Thursday.
        private static readonly TimeSpan EveningFrom = new TimeSpan(18, 0, 0);
        // An entry is skipped if the strategy was not running within this long after its time.
        private static readonly TimeSpan EntryLateLimit = TimeSpan.FromSeconds(60);
        // A side whose market entry has not filled by then counts as failed.
        private const int EntryFillTimeoutSeconds = 10;
        private const int ProtectRetrySeconds = 5;
        // Strategy close orders (bar-close stop, flat time, failed entry): retry timing.
        private const int CloseRetrySeconds = 5;
        private const int CloseSlowAfterRejects = 12;
        private const int CloseSlowRetrySeconds = 30;
        private const int CancelWaitMs = 1000;            // after cancelling a side's orders, before its market close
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
            public string Reason;        // close orders: BAR_STOP / FLAT_TIME / ENTRY_FAILED / EXCESS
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
            public int EstimatedFeeFills;
            public double RefPrice = double.NaN;   // 1-minute bar close at the entry time
            public double PosBefore;               // account position before the entry (missing-fill check)
            public OrderRef Entry, Tp, Backup, Close;
            public bool EntryFailed;
            public string FailNote = "";
            // Reported fills. Pos is signed (+ long), Cash = -(signed qty * price) summed.
            public double Pos, Cash, EntryQty, EntryNotional, ExitQty, ExitNotional, Fees;
            public double EntryFill => EntryQty > 0 ? EntryNotional / EntryQty : double.NaN;
            // Take profit, bar stop and backup are all measured from the actual (average) entry
            // fill; the bar-close reference price is only a fallback until a fill is known.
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
            // Slippage. Close orders are measured from the price that triggered them (bar close,
            // last price at flat time); TP / backup fills from their order price.
            public double CloseRefPrice = double.NaN;
            // Breakeven tighten: after the other side stopped out, bars closing after TightFromUtc
            // use TightStopTicks instead of STOP_TICKS (null = not tightened).
            public int? TightStopTicks;
            public DateTime TightFromUtc = DateTime.MaxValue;
            public double ExitSlipTickQty, ExitSlipQty;   // sum of (slip ticks * qty) over exit fills with a reference
            // Ticks worse than the reference: + = paid more / received less.
            public double EntrySlipTicks => double.IsNaN(EntryFill) || double.IsNaN(RefPrice) ? double.NaN
                : (EntryFill - RefPrice) * Dir / Symbol.TickSize;
            public double ExitSlipTicks => ExitSlipQty > Eps ? ExitSlipTickQty / ExitSlipQty : double.NaN;
        }

        // A daily leg definition: entry time, flat time, take profit.
        private sealed class SlotDef
        {
            public string Name;          // "09:30", "10:00", "02:01", "19:01", "23:01"
            public TimeSpan Entry, Flat;
            public int TpTicks;
            public double MinVolume = double.NaN;             // NaN = no volume filter
            public double MinRangeTicks = double.NaN;         // NaN = no range filter
            public int RangeMinutes;                          // range measured over this many minutes before entry
            public DateTime HandledDay = DateTime.MinValue;   // ET date the entry time was reached
        }

        // One straddle: a leg's position on one day.
        private sealed class Straddle
        {
            public SlotDef Def;
            public DateTime DayEt, EnteredUtc, EnteredEt, EntryDeadlineUtc;
            public bool EntryResolved;
            public double MicroVolume = double.NaN, MiniVolume = double.NaN;   // contracts in the minute before entry
            public double RangeTicks = double.NaN;                             // range filter value (legs with one)
            public string Closing;       // FLAT_TIME / ENTRY_FAILED / STOPPED, null = not closing
            public readonly List<Leg> Legs = new List<Leg>();
            public readonly List<string> Notes = new List<string>();
        }

        // 1-minute bar built from trade prints, timed by the local clock.
        private sealed class BarBuilder
        {
            public DateTime StartUtc = DateTime.MinValue;
            public double Close = double.NaN;
            public double LastPrice = double.NaN;   // latest trade print (exit reference at flat time)
            public bool HasTrade;
            public double Volume;                    // contracts traded in the current minute
            public double High = double.NaN, Low = double.NaN;
            public double LastClose = double.NaN;
            public double LastVolume;                // contracts traded in the bar of LastCloseStartUtc
            public DateTime LastCloseStartUtc = DateTime.MinValue;
            // Closed bars' high / low by bar start (last few hours), for the range filter.
            public readonly SortedDictionary<DateTime, (double High, double Low)> Recent =
                new SortedDictionary<DateTime, (double High, double Low)>();
        }

        private sealed class SymbolCheck
        {
            public DateTime MismatchSinceUtc = DateTime.MinValue;
            public bool MismatchLogged;
        }

        private readonly object _sync = new object();
        private bool _stopping, _ready;
        private readonly List<SlotDef> _slots = new List<SlotDef>();
        private readonly List<Straddle> _open = new List<Straddle>();
        private readonly Dictionary<string, OrderRef> _orders = new Dictionary<string, OrderRef>();
        private readonly Dictionary<string, BarBuilder> _bars = new Dictionary<string, BarBuilder>();
        private readonly Dictionary<string, SymbolCheck> _checks = new Dictionary<string, SymbolCheck>();
        private double _cumulativePnl;
        private DateTime _printsSinceUtc = DateTime.MaxValue;   // trade prints counted from here (volume is complete after)
        private string _csvPath;
        private System.Timers.Timer _timer;
        // Fast loop: fires entries at the exact entry time and runs a step as soon as an entry fills.
        private Thread _fastThread;
        private readonly AutoResetEvent _wake = new AutoResetEvent(false);

        public strategyTesting()
        {
            Name = "strategyTesting";
            Description = "Straddle: long micro / short mini at each entry time (default 19:01, 23:01, 02:01, 09:30, 10:00 ET), " +
                          "broker TP limit, 175-tick broker backup stop (exit if the strategy fails), 20-tick stop on 1-minute bar closes, " +
                          "flat at each leg's flat time, optional minimum 1-minute volume before entry (default 19:01 >= 497).";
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
            if (StopTicks < 1 || TpTicksMorning < 1 || TpTicksOvernight < 1 || BackupTicks < 1)
            { Log("Stop, take profit and backup stop must be at least 1 tick.", StrategyLoggingLevel.Error); return; }
            if (BackupTicks <= StopTicks)
                Log($"Backup stop ({BackupTicks}t) is not beyond the {StopTicks}-tick bar-close stop; it may fill first.", StrategyLoggingLevel.Error);
            if (!BuildSlots(out string slotError)) { Log(slotError, StrategyLoggingLevel.Error); return; }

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
                _bars.Clear();
                _checks.Clear();
                _cumulativePnl = 0;
                foreach (Symbol s in new[] { MicroSymbol, MiniSymbol })
                {
                    _bars[s.Id] = new BarBuilder();
                    _checks[s.Id] = new SymbolCheck();
                }
                // Entry times already past when the strategy starts are not traded today.
                DateTime nowEt = ToEastern(DateTime.UtcNow);
                foreach (SlotDef d in _slots.Where(d => nowEt.TimeOfDay > d.Entry + EntryLateLimit))
                    d.HandledDay = nowEt.Date;
            }

            Core.Instance.TradeAdded -= OnTradeAdded;
            Core.Instance.TradeAdded += OnTradeAdded;
            lock (_sync) _printsSinceUtc = DateTime.UtcNow;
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
                $"{(Direction == 0 ? "SELL" : "BUY")} {MiniQty} {MiniSymbol.Name}. Legs (ET): " +
                string.Join("; ", _slots.Select(d => $"{d.Name} enter {d.Entry:hh\\:mm\\:ss}, flat {d.Flat:hh\\:mm\\:ss}, TP {d.TpTicks}t" +
                    (double.IsNaN(d.MinVolume) ? "" : $", skip if {VolumeSymbol.Name} 1-minute volume < {d.MinVolume:G}") +
                    (double.IsNaN(d.MinRangeTicks) ? "" : $", skip if {VolumeSymbol.Name} {d.RangeMinutes}-minute range < {d.MinRangeTicks:G}t"))) +
                $". Stop {StopTicks}t on 1-minute bar close, backup broker stop {BackupTicks}t. " +
                $"Tick value: {MicroSymbol.Name} ${TickValue(MicroSymbol):F2}, {MiniSymbol.Name} ${TickValue(MiniSymbol):F2}. Log: {_csvPath}. " +
                (AccountStopLoss <= 0 ? "Account stop loss off." :
                    $"Account stop loss: no new straddles at {StartingBalance - AccountStopLoss:F2} or below " +
                    $"(Starting Balance {StartingBalance:F2} - {AccountStopLoss:F2}). ") +
                (AccountTakeProfit <= 0 ? "Account take profit off. " :
                    $"Account take profit: no new straddles at {StartingBalance + AccountTakeProfit:F2} or above " +
                    $"(Starting Balance {StartingBalance:F2} + {AccountTakeProfit:F2}). ") +
                $"Balance now {CurrentAccount.Balance:F2}.",
                StrategyLoggingLevel.Info);
            if ((AccountStopLoss > 0 || AccountTakeProfit > 0) && StartingBalance <= 0)
                Log("Account stop loss and take profit are OFF: Starting Balance is not set.", StrategyLoggingLevel.Error);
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
                _slots.Add(new SlotDef
                {
                    Name = name,
                    Entry = entry,
                    Flat = flat,
                    TpTicks = entry >= MorningFrom && entry < MorningUntil ? TpTicksMorning : TpTicksOvernight
                });
            }
            _slots.Sort((a, b) => a.Entry.CompareTo(b.Entry));

            // Minimum volume: "19:01=497, ..."
            foreach (string item in SplitList(MinVolumeText))
            {
                string[] kv = item.Split('=');
                if (kv.Length != 2 || !TryParseTime(kv[0], out TimeSpan t)
                    || !double.TryParse(kv[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double min) || min < 0)
                { error = $"Minimum volume '{item}' is not entry=contracts (e.g. 19:01=497)."; return false; }
                SlotDef d = _slots.FirstOrDefault(x => x.Entry == t);
                if (d == null) { Log($"Minimum volume '{item}' ignored: {kv[0]} is not one of the entry times.", StrategyLoggingLevel.Info); continue; }
                d.MinVolume = min;
            }
            // Minimum range: "09:30=192:30, ..." (ticks over the minutes before entry)
            foreach (string item in SplitList(MinRangeText))
            {
                int eq = item.IndexOf('=');
                string[] tm = eq > 0 ? item.Substring(eq + 1).Split(':') : new string[0];
                if (eq <= 0 || tm.Length != 2 || !TryParseTime(item.Substring(0, eq), out TimeSpan t)
                    || !double.TryParse(tm[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double ticks) || ticks < 0
                    || !int.TryParse(tm[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) || minutes < 1 || minutes > 120)
                { error = $"Minimum range '{item}' is not entry=ticks:minutes (e.g. 09:30=192:30, 1-120 minutes)."; return false; }
                SlotDef d = _slots.FirstOrDefault(x => x.Entry == t);
                if (d == null) { Log($"Minimum range '{item}' ignored: {item.Substring(0, eq)} is not one of the entry times.", StrategyLoggingLevel.Info); continue; }
                d.MinRangeTicks = ticks;
                d.RangeMinutes = minutes;
            }
            return true;
        }

        private Symbol VolumeSymbol => VolumeSymbolChoice == 1 ? MicroSymbol : MiniSymbol;

        // Contracts traded on a symbol in the minute starting at minuteUtc (NaN = not fully observed).
        private double MinuteVolume(Symbol symbol, DateTime minuteUtc)
        {
            if (_printsSinceUtc > minuteUtc) return double.NaN;
            BarBuilder b = _bars[symbol.Id];
            if (b.LastCloseStartUtc == minuteUtc) return b.LastVolume;
            return b.LastCloseStartUtc > minuteUtc ? double.NaN : 0;   // no trades in that minute
        }

        // High - low in ticks over [fromUtc, toUtc) from closed 1-minute bars (NaN = not fully observed / no trades).
        private double RangeTicks(Symbol symbol, DateTime fromUtc, DateTime toUtc)
        {
            if (_printsSinceUtc > fromUtc) return double.NaN;
            var bars = _bars[symbol.Id].Recent.Where(kv => kv.Key >= fromUtc && kv.Key < toUtc).Select(kv => kv.Value).ToList();
            if (bars.Count == 0) return double.NaN;
            return (bars.Max(x => x.High) - bars.Min(x => x.Low)) / symbol.TickSize;
        }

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

        // Runs entries at the exact entry time (the timer alone can be up to TimerMs late) and runs a
        // step straight after an entry fill so the TP / backup orders go out without waiting for the timer.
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

        // The next entry time (UTC) after afterUtc that has not been handled yet; MaxValue if none.
        private DateTime NextEntryUtc(DateTime afterUtc)
        {
            lock (_sync)
            {
                DateTime nowEt = ToEastern(DateTime.UtcNow), best = DateTime.MaxValue;
                for (int day = 0; day <= 1; day++)
                {
                    DateTime dateEt = nowEt.Date.AddDays(day);
                    foreach (SlotDef d in _slots)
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
            // Close any finished 1-minute bar first, so an entry at hh:mm:00 uses the bar that just closed.
            foreach (Symbol s in new[] { MicroSymbol, MiniSymbol }) RollBar(s, nowUtc);

            DateTime nowEt = ToEastern(nowUtc);
            TryEntries(nowUtc, nowEt);
            foreach (Straddle s in _open.ToList()) Manage(s, nowUtc, nowEt);
            foreach (Symbol s in new[] { MicroSymbol, MiniSymbol }) Reconcile(s, nowUtc);
            foreach (Straddle s in _open.ToList())
                if (IsFinished(s)) Finish(s, s.Closing ?? "CLOSED");
        }

        private void TryEntries(DateTime nowUtc, DateTime nowEt)
        {
            TimeSpan tod = nowEt.TimeOfDay;
            foreach (SlotDef d in _slots)
            {
                if (d.HandledDay == nowEt.Date || tod < d.Entry) continue;
                d.HandledDay = nowEt.Date;
                if (!IsTradingDay(nowEt.Date, d.Entry)) continue;

                // Filters: measured from the trade prints before the entry time.
                DateTime entryUtc = EasternToUtc(nowEt.Date + d.Entry);
                DateTime minuteUtc = FloorMinute(entryUtc).AddMinutes(-1);
                var f = new Filters
                {
                    MicroVolume = MinuteVolume(MicroSymbol, minuteUtc),
                    MiniVolume = MinuteVolume(MiniSymbol, minuteUtc),
                    RangeTicks = double.IsNaN(d.MinRangeTicks) ? double.NaN
                        : RangeTicks(VolumeSymbol, FloorMinute(entryUtc).AddMinutes(-d.RangeMinutes), FloorMinute(entryUtc))
                };
                double filterVolume = VolumeSymbolChoice == 1 ? f.MicroVolume : f.MiniVolume;
                string window = $"{ToEastern(minuteUtc):HH:mm:ss}-{ToEastern(minuteUtc.AddMinutes(1)):HH:mm:ss}";
                string rangeWindow = $"{ToEastern(FloorMinute(entryUtc).AddMinutes(-d.RangeMinutes)):HH:mm}-{ToEastern(FloorMinute(entryUtc).AddMinutes(-1)):HH:mm}";

                string skip = null, outcome = "SKIPPED";
                if (tod >= d.Flat || tod > d.Entry + EntryLateLimit)
                {
                    skip = $"strategy was not running at the {d.Entry:hh\\:mm\\:ss} entry time";
                    outcome = "MISSED";
                }
                else if (_open.Any(s => s.Def == d))
                    skip = "this leg still has a position or working order";
                else if (!Core.Instance.Connections.All.Any(c => c.State == ConnectionState.Connected))
                    skip = "not connected";
                else if (AccountStopHit(out string accountText))
                {
                    skip = "account stop loss: " + accountText;
                    outcome = "ACCOUNT_STOP";
                }
                else if (AccountTargetHit(out string targetText))
                {
                    skip = "account take profit: " + targetText;
                    outcome = "ACCOUNT_TP";
                }
                else if (!double.IsNaN(d.MinVolume) && double.IsNaN(filterVolume))
                {
                    skip = $"volume filter: {VolumeSymbol.Name} volume {window} not measured (strategy not running for the whole minute)";
                    outcome = "LOW_VOLUME";
                }
                else if (!double.IsNaN(d.MinVolume) && filterVolume < d.MinVolume)
                {
                    skip = $"volume filter: {VolumeSymbol.Name} {filterVolume:G} contracts {window} < {d.MinVolume:G}";
                    outcome = "LOW_VOLUME";
                }
                else if (!double.IsNaN(d.MinRangeTicks) && double.IsNaN(f.RangeTicks))
                {
                    skip = $"range filter: {VolumeSymbol.Name} {rangeWindow} range not measured (strategy not running for the whole window)";
                    outcome = "LOW_RANGE";
                }
                else if (!double.IsNaN(d.MinRangeTicks) && f.RangeTicks < d.MinRangeTicks)
                {
                    skip = $"range filter: {VolumeSymbol.Name} {rangeWindow} range {f.RangeTicks:F0} ticks < {d.MinRangeTicks:G}";
                    outcome = "LOW_RANGE";
                }

                string filterText = $"1-minute volume {window}: {MicroSymbol.Name} {Fmt(f.MicroVolume, "G")}, {MiniSymbol.Name} {Fmt(f.MiniVolume, "G")}" +
                    (double.IsNaN(d.MinRangeTicks) ? "" : $"; {VolumeSymbol.Name} {rangeWindow} range {Fmt(f.RangeTicks, "F0")} ticks");
                if (skip != null)
                {
                    Log($"{d.Name} leg {outcome} at {nowEt:HH:mm:ss}: {skip}. {filterText}.",
                        outcome == "LOW_VOLUME" || outcome == "LOW_RANGE" || outcome == "ACCOUNT_STOP" || outcome == "ACCOUNT_TP" ? StrategyLoggingLevel.Trading : StrategyLoggingLevel.Error);
                    WriteSkipRow(d, outcome, skip, nowEt, f);
                    continue;
                }
                Enter(d, nowUtc, nowEt, f, filterText);   // logs the filters after the orders are sent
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

        // True when the account balance is AccountTakeProfit or more above Starting Balance.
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

        private sealed class Filters
        {
            public double MicroVolume = double.NaN, MiniVolume = double.NaN, RangeTicks = double.NaN;
        }

        // ------------------------------------------------------------------
        // Entry
        // ------------------------------------------------------------------

        private void Enter(SlotDef def, DateTime nowUtc, DateTime nowEt, Filters f, string filterText)
        {
            var s = new Straddle
            {
                Def = def,
                DayEt = nowEt.Date,
                EnteredUtc = nowUtc,
                EnteredEt = nowEt,
                EntryDeadlineUtc = nowUtc.AddSeconds(EntryFillTimeoutSeconds),
                MicroVolume = f.MicroVolume,
                MiniVolume = f.MiniVolume,
                RangeTicks = f.RangeTicks
            };
            Side microSide = Direction == 0 ? Side.Buy : Side.Sell;
            Side miniSide = microSide == Side.Buy ? Side.Sell : Side.Buy;
            s.Legs.Add(new Leg { Name = "MICRO", Symbol = MicroSymbol, Qty = MicroQty, Side = microSide, FeePerSide = Math.Max(0, MicroFeePerSide) });
            s.Legs.Add(new Leg { Name = "MINI", Symbol = MiniSymbol, Qty = MiniQty, Side = miniSide, FeePerSide = Math.Max(0, MiniFeePerSide) });

            foreach (Leg leg in s.Legs)
            {
                BarBuilder bar = _bars[leg.Symbol.Id];
                leg.RefPrice = bar.LastClose;
                if (double.IsNaN(leg.RefPrice))
                {
                    leg.RefPrice = leg.Symbol.Last;
                    s.Notes.Add($"{leg.Name}: no 1-minute bar close yet, last price used as entry price");
                }
                else if (bar.LastCloseStartUtc < FloorMinute(nowUtc).AddMinutes(-1))
                    s.Notes.Add($"{leg.Name}: no trades in the minute before entry, bar close of {ToEastern(bar.LastCloseStartUtc):HH:mm} used");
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

            DateTime entryUtc = EasternToUtc(nowEt.Date + def.Entry);
            Log($"{def.Name} leg filters: {filterText}.", StrategyLoggingLevel.Trading);
            Log($"{def.Name} leg ENTERED (flat {def.Flat:hh\\:mm\\:ss} ET): " + string.Join(", ", s.Legs.Select(l =>
                    $"{l.Side} {l.Qty} {l.Symbol.Name} entry price {Fmt(l.RefPrice, "G10")} " +
                    $"(TP {Fmt(TpPrice(s, l), "G10")}, bar stop {Fmt(StopPrice(l), "G10")}, backup {Fmt(BackupPrice(l), "G10")})" +
                    (l.EntryFailed ? $" FAILED: {l.FailNote}" : ""))) +
                $". Orders sent {(sentUtc - entryUtc).TotalMilliseconds:F1}ms after {def.Entry:hh\\:mm\\:ss}, " +
                $"accepted in {(acceptedUtc - sentUtc).TotalMilliseconds:F0}ms.", StrategyLoggingLevel.Trading);

            if (s.Legs.All(l => l.EntryFailed))
            {
                s.EntryResolved = true;
                s.Notes.Add("both entry orders failed: " + string.Join("; ", s.Legs.Select(l => $"{l.Name} {l.FailNote}")));
                WriteRow(s, "NO_TRADE", double.NaN, 0, double.NaN);
                return;
            }
            _open.Add(s);
            if (s.Legs.Any(l => l.EntryFailed))
                BeginClosing(s, "ENTRY_FAILED", "one entry order failed: " +
                    string.Join("; ", s.Legs.Where(l => l.EntryFailed).Select(l => $"{l.Name} {l.FailNote}")), nowUtc);
        }

        private double TpPrice(Straddle s, Leg l) => RoundTick(l.Symbol, l.BasePrice + l.Dir * s.Def.TpTicks * l.Symbol.TickSize);
        private double StopPrice(Leg l) => RoundTick(l.Symbol, l.BasePrice - l.Dir * StopTicks * l.Symbol.TickSize);
        private double BackupPrice(Leg l) => RoundTick(l.Symbol, l.BasePrice - l.Dir * BackupTicks * l.Symbol.TickSize);

        // ------------------------------------------------------------------
        // Managing an open straddle
        // ------------------------------------------------------------------

        private void Manage(Straddle s, DateTime nowUtc, DateTime nowEt)
        {
            if (s.Closing == null && (nowEt.TimeOfDay >= s.Def.Flat || nowEt.Date != s.DayEt))
                BeginClosing(s, "FLAT_TIME", $"flat time {s.Def.Flat:hh\\:mm\\:ss}", nowUtc);

            if (!s.EntryResolved) ResolveEntry(s, nowUtc);

            var protect = new List<Leg>();
            foreach (Leg leg in s.Legs)
            {
                TrackProtective(s, leg, leg.Tp, nowUtc);
                TrackProtective(s, leg, leg.Backup, nowUtc);

                // Over-filled (e.g. the backup stop and a strategy close both filled): close the excess.
                if (leg.Remaining * leg.Dir < -Eps && leg.CloseReason == null && !IsWorking(leg.Entry))
                {
                    leg.CloseReason = "EXCESS";
                    Log($"{s.Def.Name} {leg.Name}: position is {leg.Remaining:G} against the entry side; closing the excess.",
                        StrategyLoggingLevel.Error);
                }

                if (leg.CloseReason != null) ManageClose(s, leg, nowUtc);
                else if (s.Closing == null && leg.HasPos) protect.Add(leg);

                // Side closed: its TP / backup stop must not fill later.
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
                    ApplyFill(s, leg, leg.Entry, leg.Side, leg.Qty, leg.RefPrice, DateTime.UtcNow, double.NaN, true);
                    s.Notes.Add($"{leg.Name}: entry fill not reported; account shows {leg.Qty}, entry price used");
                    Log($"{s.Def.Name} {leg.Name}: entry fill not reported but the account position moved by {leg.Qty}; " +
                        "using the entry price.", StrategyLoggingLevel.Error);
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
                    string.Join("; ", s.Legs.Where(l => l.EntryFailed).Select(l => $"{l.Name} {l.FailNote}")), nowUtc);
        }

        // Places the broker take profit (limit) and backup stop (stop) once the entry has filled.
        // All missing orders (both sides' TP and backup) are sent at the same time.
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
                    jobs.Add(new PlaceJob { S = s, Leg = leg, Role = Role.TakeProfit, Side = exit, Qty = qty, Type = OrderType.Limit, Price = TpPrice(s, leg) });
                if (leg.Backup == null)
                    jobs.Add(new PlaceJob { S = s, Leg = leg, Role = Role.Backup, Side = exit, Qty = qty, Type = OrderType.Stop, Price = BackupPrice(leg) });
                ready.Add(leg);
            }
            if (jobs.Count == 0) return;
            PlaceMany(jobs);

            foreach (Leg leg in ready)
            {
                var failures = new List<string>();
                foreach (PlaceJob j in jobs.Where(x => x.Leg == leg))
                {
                    if (j.Role == Role.TakeProfit) { if (j.Ref != null) leg.Tp = j.Ref; else failures.Add("take profit: " + j.Error); }
                    else { if (j.Ref != null) leg.Backup = j.Ref; else failures.Add("backup stop: " + j.Error); }
                }
                if (failures.Count == 0)
                {
                    PlaceJob first = jobs.First(x => x.Leg == leg);
                    Log($"{s.Def.Name} {leg.Name}: {first.Side} {first.Qty:G} {leg.Symbol.Name} take profit {TpPrice(s, leg)} and backup stop " +
                        $"{BackupPrice(leg)} working.", StrategyLoggingLevel.Trading);
                    continue;
                }
                leg.ProtectFailures++;
                leg.ProtectNextUtc = nowUtc.AddSeconds(ProtectRetrySeconds);
                if (leg.ProtectFailures == 1 || leg.ProtectFailures % 12 == 0)
                    Log($"{s.Def.Name} {leg.Name}: order refused ({string.Join("; ", failures)}). Retrying every {ProtectRetrySeconds}s; " +
                        "the bar-close stop still applies.", StrategyLoggingLevel.Error);
                if (leg.ProtectFailures == 1) s.Notes.Add($"{leg.Name} refused: {string.Join("; ", failures)}");
            }
        }

        // A TP / backup order that stops working without being cancelled by the strategy has filled
        // (or was rejected / cancelled elsewhere). Remembered so missing fill reports can be explained.
        private void TrackProtective(Straddle s, Leg leg, OrderRef r, DateTime nowUtc)
        {
            if (r == null || r.Gone) return;
            if (IsWorking(r)) { r.Seen = true; return; }
            if (r.CancelUtc != DateTime.MinValue) return;
            if (!r.Seen && (nowUtc - r.PlacedUtc).TotalSeconds < EntrySettleSeconds) return;
            r.Gone = true;
            if (leg.HasPos)
                Log($"{s.Def.Name} {leg.Name} {r.Role} order {r.Id} is no longer working " +
                    (r.Seen ? "(filled, or cancelled outside the strategy)" : "(never seen working: rejected?)") + ".",
                    r.Seen ? StrategyLoggingLevel.Trading : StrategyLoggingLevel.Error);
        }

        // ------------------------------------------------------------------
        // 1-minute bars and the bar-close stop
        // ------------------------------------------------------------------

        private static DateTime FloorMinute(DateTime utc) =>
            new DateTime(utc.Ticks - utc.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);

        // Closes the current bar once its minute is over (bars without trades are not created).
        private void RollBar(Symbol symbol, DateTime nowUtc)
        {
            BarBuilder b = _bars[symbol.Id];
            DateTime minute = FloorMinute(nowUtc);
            if (b.StartUtc == minute) return;
            if (b.HasTrade && b.StartUtc < minute)
            {
                b.LastClose = b.Close;
                b.LastVolume = b.Volume;
                b.LastCloseStartUtc = b.StartUtc;
                b.Recent[b.StartUtc] = (b.High, b.Low);
                while (b.Recent.Count > 0 && b.Recent.Keys.First() < minute.AddHours(-3)) b.Recent.Remove(b.Recent.Keys.First());
                OnBarClose(symbol, b.StartUtc, b.Close);
            }
            b.StartUtc = minute;
            b.HasTrade = false;
            b.Volume = 0;
            b.High = b.Low = double.NaN;
        }

        //   Long side:  a bar closing at or below entry - STOP ticks closes the long side at market.
        //   Short side: a bar closing at or above entry + STOP ticks closes the short side at market.
        //   The other side is untouched.
        //   Breakeven: once the other side has stopped out, bars closing after that exit use
        //   BREAKEVEN_TICKS (0 = at or beyond the entry) instead of STOP_TICKS (reason BREAKEVEN_STOP).
        private void OnBarClose(Symbol symbol, DateTime barStartUtc, double close)
        {
            foreach (Straddle s in _open)
            {
                if (s.Closing != null || barStartUtc < FloorMinute(s.EnteredUtc)) continue;
                foreach (Leg leg in s.Legs.Where(l => SameSymbol(l.Symbol, symbol)))
                {
                    if (leg.CloseReason != null || leg.Remaining * leg.Dir <= Eps || double.IsNaN(leg.BasePrice)) continue;
                    bool tight = leg.TightStopTicks.HasValue && barStartUtc.AddMinutes(1) > leg.TightFromUtc;
                    int stop = tight ? leg.TightStopTicks.Value : StopTicks;
                    double ticks = (close - leg.BasePrice) * leg.Dir / leg.Symbol.TickSize;
                    if (ticks > -stop + 1e-6) continue;

                    leg.CloseReason = tight ? "BREAKEVEN_STOP" : "BAR_STOP";
                    leg.CloseRefPrice = close;
                    Log($"{s.Def.Name} {leg.Name} {(tight ? "BREAKEVEN STOP" : "BAR STOP")}: {leg.Symbol.Name} 1-minute bar {ToEastern(barStartUtc):HH:mm} closed at " +
                        $"{close} = {-ticks:F0} ticks against the entry fill {Fmt(leg.BasePrice, "G10")} (stop {stop}). Closing {leg.Remaining:G} at market; " +
                        "take profit cancelled, backup stop left working until flat.", StrategyLoggingLevel.Trading);
                    CancelRef(leg.Tp, tight ? "breakeven stop" : "bar stop");
                    ManageClose(s, leg, DateTime.UtcNow);
                }
            }
        }

        // ------------------------------------------------------------------
        // Strategy close orders (bar stop, flat time, failed entry, excess)
        // ------------------------------------------------------------------

        private void BeginClosing(Straddle s, string reason, string detail, DateTime nowUtc)
        {
            s.Closing = reason;
            Log($"{s.Def.Name} leg {reason}: {detail}. Cancelling its working orders and closing at market.", StrategyLoggingLevel.Trading);
            foreach (Leg leg in s.Legs)
            {
                CancelRef(leg.Tp, reason);
                CancelRef(leg.Backup, reason);
                if (leg.CloseReason == null) leg.CloseRefPrice = _bars[leg.Symbol.Id].LastPrice;
                leg.CloseReason = leg.CloseReason ?? reason;
            }
            if (reason == "FLAT_TIME") s.Notes.Add($"flat time {s.Def.Flat:hh\\:mm}");
        }

        //   One close order working at a time, sized from what this side still holds.
        //   Gone without reducing the position = rejected: retry every 5 s, every 30 s after 12 in a row.
        private void ManageClose(Straddle s, Leg leg, DateTime nowUtc)
        {
            double pos = leg.Remaining;
            if (Math.Abs(pos) < Eps)
            {
                if (!IsWorking(leg.Entry) && !IsWorking(leg.Close))
                {
                    if (leg.CloseAttempts > 0)
                        Log($"{s.Def.Name} {leg.Name}: flat after {leg.CloseAttempts} close order(s) ({leg.CloseReason}).", StrategyLoggingLevel.Trading);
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
            // Let the cancels of this side's TP / backup land first, so they cannot fill with the close.
            foreach (OrderRef r in new[] { leg.Tp, leg.Backup })
                if (r != null && r.CancelUtc != DateTime.MinValue && IsWorking(r) && (nowUtc - r.CancelUtc).TotalMilliseconds < CancelWaitMs)
                    return;
            if (nowUtc < leg.CloseNextUtc) return;

            // Never send more than the account holds in that direction (fills can go unreported).
            double actual = NetPosition(leg.Symbol);
            double qty = Math.Sign(actual) == Math.Sign(pos) ? Math.Min(Math.Abs(pos), Math.Abs(actual)) : 0;
            if (qty < Eps)
            {
                if (!leg.NoPositionLogged)
                    Log($"{s.Def.Name} {leg.Name}: {Math.Abs(pos):G} to close but the account shows {actual:G} {leg.Symbol.Name}; " +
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
                Log($"{s.Def.Name} {leg.Name} close #{leg.CloseAttempts} ({leg.CloseReason}): {side} {qty:G} {leg.Symbol.Name} at market " +
                    $"(order {leg.Close.Id}).", StrategyLoggingLevel.Trading);
            }
            else
            {
                leg.CloseRejects++;
                Log($"{s.Def.Name} {leg.Name} close #{leg.CloseAttempts} ({leg.CloseReason}) REJECTED: {side} {qty:G} {leg.Symbol.Name}: " +
                    $"{error} ({leg.CloseRejects} in a row).", StrategyLoggingLevel.Error);
            }
            if (rejectsBefore < CloseSlowAfterRejects && leg.CloseRejects >= CloseSlowAfterRejects)
                Log($"{s.Def.Name} {leg.Name}: {CloseSlowAfterRejects} rejected closes in a row; retrying every {CloseSlowRetrySeconds}s.",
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
            // One side's TP or backup order is gone and the account is short exactly that side's position.
            var gone = legs.Where(x => x.l.HasPos && (x.l.Tp?.Gone == true || x.l.Backup?.Gone == true)).ToList();
            foreach (var (s, l) in gone)
            {
                if (Math.Abs(expected - actual - l.Remaining) < Eps) { ForceFlat(s, l, $"its {(l.Tp?.Gone == true ? "take profit" : "backup stop")} order is gone"); return; }
            }
            if (!c.MismatchLogged)
            {
                c.MismatchLogged = true;
                Log($"{symbol.Name}: account position {actual:G} but the reported fills add up to {expected:G} " +
                    $"({string.Join(", ", legs.Select(x => $"{x.s.Def.Name} {x.l.Name} {x.l.Remaining:G}"))}). Check the platform.",
                    StrategyLoggingLevel.Error);
            }
        }

        private void ForceFlat(Straddle s, Leg leg, string why)
        {
            leg.ForcedFlat = true;
            leg.ForcedMark = leg.Tp?.Gone == true ? leg.Tp.Price
                : leg.Backup?.Gone == true ? leg.Backup.Price
                : leg.ExitFill;
            s.Notes.Add($"{leg.Name}: broker did not report the exit of {Math.Abs(leg.Pos):G} contract(s) ({why}); " +
                        $"P&L uses {Fmt(leg.ForcedMark, "G10")} for them");
            Log($"{s.Def.Name} {leg.Name}: treating {Math.Abs(leg.Pos):G} {leg.Symbol.Name} as closed ({why}); " +
                "the broker did not report those exit fills.", StrategyLoggingLevel.Error);
            OnSideExited(s, leg, leg.Tp?.Gone == true ? "TAKE_PROFIT" : leg.Backup?.Gone == true ? "BACKUP_STOP" : leg.CloseReason ?? "CLOSED");
        }

        // A side went flat. If it lost (bar-close stop or backup stop), tighten the other side's
        // bar-close stop to BREAKEVEN_TICKS from the next bar that closes after now. A take profit,
        // flat time or any other exit leaves the other side alone, as does an other side that is
        // already flat or already being closed (both sides out on the same bar close).
        private void OnSideExited(Straddle s, Leg leg, string how)
        {
            if (how != "BAR_STOP" && how != "BACKUP_STOP") return;
            if (s.Closing != null) return;
            foreach (Leg other in s.Legs.Where(l => l != leg))
            {
                if (!other.HasPos || other.CloseReason != null || other.TightStopTicks.HasValue) continue;
                other.TightStopTicks = BreakevenTicks;
                other.TightFromUtc = DateTime.UtcNow;
                s.Notes.Add($"{other.Name} stop tightened to {BreakevenTicks}t after {leg.Name} {how}");
                Log($"{s.Def.Name} {other.Name}: {leg.Name} exited by {how}; its bar-close stop moves from {StopTicks} to " +
                    $"{BreakevenTicks} ticks against the entry fill {Fmt(other.BasePrice, "G10")} " +
                    $"(level {Fmt(RoundTick(other.Symbol, other.BasePrice - other.Dir * BreakevenTicks * other.Symbol.TickSize), "G10")}), " +
                    "from the next 1-minute bar close. TP and backup unchanged.", StrategyLoggingLevel.Trading);
            }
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
            // Every working order of this leg is cancelled; other legs' orders are left alone.
            foreach (Leg leg in s.Legs)
                foreach (OrderRef r in new[] { leg.Entry, leg.Tp, leg.Backup, leg.Close })
                    CancelRef(r, "leg finished");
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

            Log($"{s.Def.Name} leg closed ({outcome}): " + string.Join(", ", s.Legs.Select(l =>
                    $"{l.Name} {l.Side} {l.EntryQty:G} {l.Symbol.Name} price {Fmt(l.RefPrice, "G10")} fill {Fmt(l.EntryFill, "G10")} " +
                    $"out {Fmt(l.ExitFill, "G10")} P&L {Fmt(LegGross(l))}{(l.ExitReason.Length > 0 ? " " + l.ExitReason : "")} " +
                    $"(MAE {Fmt(l.MaeTicks, "F0")}t, MFE {Fmt(l.MfeTicks, "F0")}t, " +
                    $"slippage entry {Fmt(l.EntrySlipTicks, "F1")}t exit {Fmt(l.ExitSlipTicks, "F1")}t)")) +
                $". Gross {Fmt(unknown ? double.NaN : gross)}, fees {fees:F2}, net {Fmt(net)}, this run {_cumulativePnl:F2}.",
                StrategyLoggingLevel.Trading);

            foreach (Leg leg in s.Legs.Where(l => l.EntryFailed))
                s.Notes.Add($"{leg.Name} {leg.Symbol.Name} entry failed: {leg.FailNote}");
            if (unknown) s.Notes.Add("exit price unknown for a side; P&L unknown");
            foreach (Leg leg in s.Legs.Where(l => l.EstimatedFeeFills > 0))
                s.Notes.Add($"{leg.Name} fee estimated at ${leg.FeePerSide:F2}/side on {leg.EstimatedFeeFills} fill(s)");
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
                    DateTime nowUtc = DateTime.UtcNow;
                    RollBar(symbol, nowUtc);
                    BarBuilder b = _bars[symbol.Id];
                    b.Close = last.Price;
                    b.LastPrice = last.Price;
                    b.HasTrade = true;
                    if (!double.IsNaN(last.Size) && last.Size > 0) b.Volume += last.Size;
                    b.High = double.IsNaN(b.High) ? last.Price : Math.Max(b.High, last.Price);
                    b.Low = double.IsNaN(b.Low) ? last.Price : Math.Min(b.Low, last.Price);
                    foreach (Straddle s in _open.ToList())
                        foreach (Leg leg in s.Legs.Where(l => SameSymbol(l.Symbol, symbol)))
                            UpdateExcursion(leg, last.Price);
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
            {
                if (trade.OrderId != null && _orders.TryGetValue(trade.OrderId, out OrderRef r))
                {
                    if (!_open.Contains(r.Straddle))
                    {
                        Log($"{r.Straddle.Def.Name} {r.Leg.Name}: fill after the leg was finished: {trade.Side} {trade.Quantity} " +
                            $"{trade.Symbol?.Name} @ {trade.Price} (order {trade.OrderId}). Check the platform.", StrategyLoggingLevel.Error);
                        return;
                    }
                    ApplyFill(r.Straddle, r.Leg, r, trade.Side, trade.Quantity, trade.Price, trade.DateTime, PnlNumber(trade, "Fee"), false);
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
                Log($"Execution on {trade.Symbol?.Name} with unknown order {trade.OrderId}; assigned to the {match.s.Def.Name} {match.l.Name} side.",
                    StrategyLoggingLevel.Error);
                OrderRef guess = trade.Side == match.l.Side && IsWorking(match.l.Entry) ? match.l.Entry : null;
                ApplyFill(match.s, match.l, guess, trade.Side, trade.Quantity, trade.Price, trade.DateTime, PnlNumber(trade, "Fee"), false);
            }
        }

        private void ApplyFill(Straddle s, Leg leg, OrderRef r, Side side, double qty, double price, DateTime timeUtc, double fee, bool synthetic)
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
                    Log($"{s.Def.Name} {leg.Name} entry fill: {side} {qty:G} {leg.Symbol.Name} @ {price}.", StrategyLoggingLevel.Trading);
                // Fully filled: wake the fast loop to place the TP / backup now. Not placed from here,
                // because this runs inside the platform's fill event.
                if (leg.EntryQty >= leg.Qty - Eps) _wake.Set();
            }
            else
            {
                leg.ExitQty += qty;
                leg.ExitNotional += price * qty;
                if (leg.FirstExitEt == DateTime.MinValue) leg.FirstExitEt = et;
                string reason = r == null ? "CLOSED"
                    : r.Role == Role.TakeProfit ? "TAKE_PROFIT"
                    : r.Role == Role.Backup ? "BACKUP_STOP"
                    : r.Reason ?? "CLOSED";
                // Exit slippage vs the price that triggered this exit (not for an excess close).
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
                Log($"{s.Def.Name} {leg.Name} exit fill ({reason}): {side} {qty:G} {leg.Symbol.Name} @ {price}.", StrategyLoggingLevel.Trading);

                // Side now flat: cancel its TP / backup stop at once rather than on the next timer step,
                // so the backup (which price is moving toward on a stop exit) can't fill in that gap.
                // The side-closed check in Manage stays as the fallback.
                if (!leg.HasPos)
                {
                    CancelRef(leg.Tp, "side flat");
                    CancelRef(leg.Backup, "side flat");
                    OnSideExited(s, leg, reason);
                }
            }

            if (!double.IsNaN(fee) && Math.Abs(fee) > Eps) leg.Fees += Math.Abs(fee);
            else
            {
                leg.Fees += qty * leg.FeePerSide;
                leg.EstimatedFeeFills++;
            }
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
                var p = new PlaceOrderRequestParameters
                {
                    Symbol = j.Leg.Symbol,
                    Account = CurrentAccount,
                    Side = j.Side,
                    Quantity = j.Qty,
                    OrderTypeId = j.Type,
                    TimeInForce = TimeInForce.Day,
                    Comment = $"STR{j.S.Def.Name.Replace(":", "")}_{j.Leg.Name}_{(j.Role == Role.Close ? j.Reason : j.Role.ToString().ToUpperInvariant())}"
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
                Log($"Cancel failed ({reason}): {r.Straddle.Def.Name} {r.Leg.Name} {r.Role} order {r.Id}: {result.Message}", StrategyLoggingLevel.Error);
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
        // Slippage in ticks, + = worse than the reference. Entry: fill vs entry price. Exit: fill vs the
        // TP / backup order price, or the price that triggered the strategy close (bar close,
        // last price at flat time). slippage_usd = both sides' entry + exit slippage in dollars.
        private const string CsvHeader =
            "date,leg,outcome,detail,entry_time,tp_ticks,micro_volume_1m,mini_volume_1m,range_ticks," +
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
                outcome,
                CsvText(string.Join("; ", s.Notes.Distinct())),
                s.EnteredEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                s.Def.TpTicks.ToString(CultureInfo.InvariantCulture),
                Csv(s.MicroVolume, "G"),
                Csv(s.MiniVolume, "G"),
                Csv(s.RangeTicks, "F0")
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

        // A row for an entry time that did not produce a straddle: no side data, just the reason.
        private void WriteSkipRow(SlotDef def, string outcome, string detail, DateTime nowEt, Filters f)
        {
            var v = new List<string>
            {
                nowEt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                def.Name,
                outcome,
                CsvText(detail),
                nowEt.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                def.TpTicks.ToString(CultureInfo.InvariantCulture),
                Csv(f?.MicroVolume, "G"),
                Csv(f?.MiniVolume, "G"),
                Csv(f?.RangeTicks, "F0")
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

        // Evening legs (18:00+) trade Sunday-Thursday (the Globex session opening at 18:00);
        // every other leg Monday-Friday.
        private static bool IsTradingDay(DateTime dateEt, TimeSpan entry)
        {
            if (dateEt == DateTime.MinValue) return false;
            DayOfWeek d = dateEt.DayOfWeek;
            return entry >= EveningFrom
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
