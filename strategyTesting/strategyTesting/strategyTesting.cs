using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using TradingPlatform.BusinessLayer;

namespace strategyTesting
{
    /// <summary>
    /// TEST BENCH for trying out a strategy, in Quantower's backtester or live (e.g. on a sim account).
    /// Simple on purpose: no disconnect handling, no repair of broker fills that never get reported,
    /// no server-side backup stop.
    ///
    /// NO CLOCK: nothing reads the computer's clock. Everything runs when a price arrives, so what gets
    /// traded is decided only by the data: in the backtester, the date / time range you pick.
    /// The data's own timestamps are used for three things only:
    ///   - which 1-minute bar a price belongs to;
    ///   - the trading day: CME's day starts at 18:00 ET, so Sunday 18:00 ET to Monday 17:00 ET is Monday;
    ///   - the daily close: from the Daily close time (default 16:55 ET) open trades are closed at market
    ///     and no new ones open until the next day.
    ///
    /// DAILY LIMITS: each day's realized P&L (net after fees, or net with assumed slippage) is checked
    /// whenever a trade finishes. Once it reaches -Daily stop loss or +Daily take profit, no new trades
    /// open for the rest of that day; open trades keep their normal exits. Both reset each day.
    /// A trade's P&L counts on the day it finishes.
    ///
    /// The file has three sections:
    ///   1. TEST BENCH INPUTS     account, symbols, fees, account limits, slippage, CSV   keep
    ///   2. STRATEGY UNDER TEST   the strategy's inputs and hooks                         REPLACE THIS
    ///   3. TEST BENCH            bars, orders, fills, P&L, CSV                           keep
    ///
    /// To test another strategy, replace everything between "STRATEGY START" and "STRATEGY END".
    /// The section must provide these hooks (the bench calls them one at a time):
    ///   bool StrategyStart(out string error)   once at start: check inputs, reset state (false = don't run)
    ///   void OnPrice(Symbol symbol, double price)   every price update on the symbol
    ///   void OnBar(Symbol symbol, Bar bar)     every closed 1-minute bar (Open, High, Low, Close, Volume)
    ///   void OnTradeClosed(TestTrade trade)    a trade finished (exit filled, or entry never filled)
    ///
    /// What the bench gives the strategy:
    ///   OpenTrade(group, name, symbol, side, qty, tpTicks, slTicks, note, out error)
    ///       market entry; once filled, a broker LIMIT take profit and STOP stop loss are placed
    ///       tpTicks / slTicks from the fill (0 = not placed). Returns null if the order is refused.
    ///   CloseTrade(trade, reason, refPrice)   cancels its working orders and closes what is left at market;
    ///       refPrice = the price that triggered the close, for exit slippage (omit = last price)
    ///   Trades                      trades not finished yet (TestTrade: Side, Dir, EntryFill, Pos, IsOpen, Closing, Tag, ...)
    ///   ClosedBars(symbol), LastPrice(symbol)
    ///   EntriesBlocked(out why)     daily stop loss / take profit hit, or past the daily close
    ///   LogSkip(group, outcome, detail)   CSV row for an entry that was not taken
    ///
    /// Strategy stop (or the end of the backtest): working orders cancelled, open trades closed at market.
    /// CSVs (in Downloads), written as things happen:
    ///   &lt;CSV file&gt;          one row per trade and per skipped entry, with its trading day
    ///   &lt;CSV file&gt;_daily    one row per trading day: trades, P&L, whether a daily limit was hit
    /// </summary>
    public class strategyTesting : Strategy, ICurrentAccount
    {
        // =====================================================================
        // 1. TEST BENCH INPUTS (keep; strategy inputs go in section 2, numbered 20+)
        // =====================================================================

        [InputParameter("Account", 1)]
        public Account CurrentAccount { get; set; }

        [InputParameter("Symbol", 2)]
        public Symbol TradeSymbol { get; set; }

        // Used for a fill only when the broker does not report a fee for it (none, or 0).
        [InputParameter("Fee per contract per side ($, when broker fee not reported)", 4, 0, 100, 0.01, 2)]
        public double FeePerContractSide = 0.60;

        [InputParameter("Daily stop loss: no new trades today once the day's P&L <= -this ($, 0 = off)", 6, 0, 10000000, 1, 0)]
        public double DailyStopLoss = 600;

        [InputParameter("Daily take profit: no new trades today once the day's P&L >= this ($, 0 = off)", 7, 0, 10000000, 1, 0)]
        public double DailyTakeProfit = 100;

        [InputParameter("Daily limits use", 8, variants: new object[]
        {
            "Net P&L (after fees)", 0,
            "Net P&L with assumed slippage", 1,
        })]
        public int DailyLimitBasis = 0;

        [InputParameter("Daily close time, ET (HH:mm): close open trades, no new ones until the next day", 9)]
        public string DailyCloseEt = "16:55";

        [InputParameter("CSV log file name (in Downloads)", 10)]
        public string CsvFileName = "strategyTesting_trades.csv";

        // Backtest and sim fills are close to perfect. Each side of a trade is charged at least this much
        // slippage in the adjusted P&L: when the measured slippage is smaller, the difference is a cost.
        [InputParameter("Assumed slippage per side (ticks, charged in adjusted P&L)", 11, 0, 1000, 1, 0)]
        public int AssumedSlipTicks = 2;

        public strategyTesting()
        {
            Name = "strategyTesting";
            Description = "Test bench: " + StrategyTitle;
        }

        // =====================================================================
        // 2. STRATEGY UNDER TEST: replace everything from STRATEGY START to STRATEGY END
        // =====================================================================
        // ---------------------------- STRATEGY START ----------------------------
        //
        // EMA crossover on the symbol, 1-minute bars. On a bar close where the fast EMA crosses above the
        // slow EMA: close any short, then go long. Crosses below: close any long, then go short.
        // Mode can limit it to long only or short only (then a cross the other way just closes).
        // Optional broker take profit / stop loss in ticks from the fill.
        // The new trade opens only once the old one is fully closed (the bench needs that).
        // The EMAs warm up on the first Slow-period bars of the data; no signal before that. They carry on
        // across days (the bench closes trades at the daily close; the next trade needs a new cross).

        private const string StrategyTitle = "EMA crossover (1-minute bars)";

        [InputParameter("EMA: quantity", 20, 1, 1000, 1, 0)]
        public int Quantity = 1;

        [InputParameter("EMA: fast period (bars)", 21, 1, 1000, 1, 0)]
        public int FastPeriod = 9;

        [InputParameter("EMA: slow period (bars)", 22, 2, 1000, 1, 0)]
        public int SlowPeriod = 21;

        [InputParameter("EMA: mode", 23, variants: new object[]
        {
            "Long and short", 0,
            "Long only", 1,
            "Short only", 2
        })]
        public int Mode = 0;

        [InputParameter("EMA: take profit (ticks from fill, 0 = none)", 24, 0, 100000, 1, 0)]
        public int TakeProfitTicks = 0;

        [InputParameter("EMA: stop loss (ticks from fill, 0 = none)", 25, 0, 100000, 1, 0)]
        public int StopLossTicks = 0;

        private const string Group = "EMA";
        private double _fast = double.NaN, _slow = double.NaN, _diff = double.NaN;
        private int _emaBars;
        private Side? _pending;          // side to open once flat (set by a cross)

        private bool StrategyStart(out string error)
        {
            error = null;
            if (FastPeriod >= SlowPeriod) { error = "Fast EMA period must be smaller than the slow period."; return false; }
            _fast = _slow = _diff = double.NaN;
            _emaBars = 0;
            _pending = null;
            Log($"EMA {FastPeriod}/{SlowPeriod} on {TradeSymbol.Name} 1-minute bars, " +
                $"{(Mode == 0 ? "long and short" : Mode == 1 ? "long only" : "short only")}, qty {Quantity}, " +
                $"TP {(TakeProfitTicks > 0 ? TakeProfitTicks + "t" : "none")}, SL {(StopLossTicks > 0 ? StopLossTicks + "t" : "none")}. " +
                $"Warming up on the first {SlowPeriod} bars.", StrategyLoggingLevel.Info);
            return true;
        }

        // Updates both EMAs with a bar close; _diff = fast - slow (NaN until SlowPeriod bars are in).
        private void UpdateEma(double close)
        {
            _emaBars++;
            _fast = double.IsNaN(_fast) ? close : _fast + 2.0 / (FastPeriod + 1) * (close - _fast);
            _slow = double.IsNaN(_slow) ? close : _slow + 2.0 / (SlowPeriod + 1) * (close - _slow);
            _diff = _emaBars >= SlowPeriod ? _fast - _slow : double.NaN;
        }

        private bool Allowed(Side side) => Mode == 0 || (Mode == 1 ? side == Side.Buy : side == Side.Sell);

        private void OnBar(Symbol symbol, Bar bar)
        {
            if (!SameSymbol(symbol, TradeSymbol)) return;
            double prev = _diff;
            UpdateEma(bar.Close);
            double diff = _diff;
            if (double.IsNaN(prev) || double.IsNaN(diff)) return;

            Side? cross = prev <= 0 && diff > 0 ? Side.Buy : prev >= 0 && diff < 0 ? Side.Sell : (Side?)null;
            if (cross == null) return;
            Log($"EMA cross {(cross == Side.Buy ? "UP" : "DOWN")}: bar close {bar.Close}, fast {_fast:G6}, slow {_slow:G6}.",
                StrategyLoggingLevel.Trading);

            // Close a trade on the other side; open the new side once flat (in OnPrice).
            foreach (TestTrade t in Trades.ToList())
                if (t.Side != cross.Value) CloseTrade(t, "CROSS", bar.Close);
            bool alreadyIn = Trades.Any(t => t.Side == cross.Value && t.Closing == null);
            _pending = Allowed(cross.Value) && !alreadyIn ? cross : null;
        }

        private void OnPrice(Symbol symbol, double price)
        {
            if (_pending == null || Trades.Count > 0) return;

            Side side = _pending.Value;
            _pending = null;
            if (EntriesBlocked(out string why))
            {
                Log($"EMA {side} entry skipped: {why}.", StrategyLoggingLevel.Trading);
                LogSkip(Group, "BLOCKED", why);
                return;
            }
            OpenTrade(Group, side == Side.Buy ? "LONG" : "SHORT", TradeSymbol, side, Quantity, TakeProfitTicks, StopLossTicks,
                $"EMA {FastPeriod}/{SlowPeriod} cross, fast {_fast:G6} slow {_slow:G6}", out string error);
            if (error != null) Log($"EMA {side} entry refused: {error}.", StrategyLoggingLevel.Error);
        }

        private void OnTradeClosed(TestTrade t)
        {
            // Nothing to do: a pending entry opens from OnPrice once no trade is left.
        }

        // ----------------------------- STRATEGY END -----------------------------

        // =====================================================================
        // 3. TEST BENCH: shared by every strategy; normally no changes needed
        // =====================================================================

        private const string OrderTag = "TEST";            // order comment prefix
        private const int MaxClosedBars = 1440;
        private const double Eps = 1e-9;

        // ------------------------------------------------------------------
        // Types / state
        // ------------------------------------------------------------------

        private sealed class Bar
        {
            public double Open, High, Low, Close, Volume;
            internal long Minute;                       // bench only: which minute of the data the bar covers
        }

        private enum Role { Entry, TakeProfit, StopLoss, Close }

        // One position opened by the strategy: a market entry, optional TP / SL, a close.
        private sealed class TestTrade
        {
            public string Group, Name, Note = "";
            public Symbol Symbol;
            public Side Side;
            public int Dir => Side == Side.Buy ? 1 : -1;
            public double Qty, FeePerSide;
            public int TpTicks, SlTicks;
            public object Tag;                          // free for the strategy
            public double RefPrice = double.NaN;        // last price when the entry was sent
            public string EntryId, TpId, SlId, CloseId;
            public bool EntryResolved, ProtectDone;
            // Retries wait for a later bar (counted in closed bars, not time).
            public long ProtectRetryBar, CloseRetryBar, ClosingBar;
            public long EntryBar;                       // bars closed when the entry was sent
            public string Closing;                      // why it is being closed, null = not closing
            // Fills. Pos is signed (+ long); Cash = -(signed qty * price) summed.
            public double Pos, Cash, EntryQty, EntryNotional, ExitQty, ExitNotional, Fees;
            public double EntryFill => EntryQty > Eps ? EntryNotional / EntryQty : double.NaN;
            public double ExitFill => ExitQty > Eps ? ExitNotional / ExitQty : double.NaN;
            public bool IsOpen => EntryQty > Eps && Math.Abs(Pos) > Eps;
            public double MaeTicks = double.NaN, MfeTicks = double.NaN;
            public string ExitReason = "";
            // Slippage in ticks, + = worse than the reference price (paid more / received less).
            //   Entry: fill vs RefPrice (last price when the entry was sent).
            //   Exit:  TP / SL fills vs their order price; market closes vs CloseRefPrice (the price
            //          that triggered the close, e.g. the bar close for a bar stop, else the last price).
            public double CloseRefPrice = double.NaN;
            public double ExitSlipTickQty, ExitSlipQty;   // sum of (slip ticks * qty) over exit fills with a reference
            public double EntrySlipTicks => double.IsNaN(EntryFill) || double.IsNaN(RefPrice) ? double.NaN
                : (EntryFill - RefPrice) * Dir / Symbol.TickSize;
            public double ExitSlipTicks => ExitSlipQty > Eps ? ExitSlipTickQty / ExitSlipQty : double.NaN;
            // Entry + exit slippage in dollars (NaN parts count as 0).
            public double SlippageUsd(double tickValue) =>
                ((double.IsNaN(EntrySlipTicks) ? 0 : EntrySlipTicks * EntryQty) + ExitSlipTickQty) * tickValue;
        }

        private sealed class BarBuilder
        {
            public Bar Current;
            public readonly List<Bar> Closed = new List<Bar>();
            public double Last = double.NaN;
        }

        private readonly object _sync = new object();
        private volatile bool _running;
        // Fills are queued by the platform event and applied at the next price update.
        private readonly ConcurrentQueue<Trade> _fills = new ConcurrentQueue<Trade>();
        private readonly List<TestTrade> _trades = new List<TestTrade>();
        private readonly Dictionary<string, (TestTrade Trade, Role Role, double Price)> _orders = new Dictionary<string, (TestTrade, Role, double)>();
        private readonly HashSet<string> _cancelSent = new HashSet<string>();
        private readonly Dictionary<string, BarBuilder> _bars = new Dictionary<string, BarBuilder>();
        private long _barsClosed;                           // closed bars so far, all symbols (the retry counter)
        private long _lastMinute = long.MinValue;           // latest data minute seen
        private double _runPnl, _runPnlAdj;
        private string _csvPath, _dailyCsvPath;
        private Symbol[] _benchSymbols = new Symbol[0];

        // Trading day and daily close, from the data's timestamps (never the computer's clock).
        private static readonly TimeSpan DayStartEt = TimeSpan.FromHours(18);   // CME's day starts 18:00 ET
        private TimeZoneInfo _et;
        private TimeSpan _dailyClose;
        private DateTime _day;                  // current trading day (date), default = no data yet
        private string _dayText = "";
        private DateTime _minuteEt;             // ET time of the latest data minute
        private bool _afterDailyClose;          // between the daily close and the next day's start
        // No entries until the new day's first bar has closed, so a cross on the previous day's last bar
        // (which closes when the new day's first price arrives) does not open a trade at the reopen.
        private long _dayStartMinute = long.MinValue, _lastBarMinute = long.MinValue;
        private sealed class DayStats
        {
            public int Trades, Wins, Losses;
            public double Gross, Fees, Net, SlipCost, NetAdj;
            public string Limit = "", LimitEt = "";
        }
        private DayStats _dayStats = new DayStats();
        private bool _dayWritten;               // this day's summary row is written
        private string _gapNote = "";          // data gap before this day, for its summary row

        private IReadOnlyList<TestTrade> Trades => _trades;

        private IEnumerable<Symbol> BenchSymbols => _benchSymbols;

        // ------------------------------------------------------------------
        // Lifecycle
        // ------------------------------------------------------------------

        protected override void OnRun()
        {
            _running = false;
            if (CurrentAccount == null) { Log("Account must be selected.", StrategyLoggingLevel.Error); return; }
            if (TradeSymbol == null) { Log("Symbol must be selected.", StrategyLoggingLevel.Error); return; }
            TradeSymbol = Core.GetSymbol(TradeSymbol.CreateInfo());
            if (TradeSymbol == null || TradeSymbol.TickSize <= 0)
            { Log("Symbol could not be loaded or has an invalid tick size.", StrategyLoggingLevel.Error); return; }
            _benchSymbols = new[] { TradeSymbol };

            if (!TimeSpan.TryParseExact((DailyCloseEt ?? "").Trim(), @"h\:mm", CultureInfo.InvariantCulture, out _dailyClose) ||
                _dailyClose >= DayStartEt || _dailyClose < TimeSpan.FromHours(1))
            { Log($"Daily close time \"{DailyCloseEt}\" must be HH:mm between 01:00 and 17:59 ET.", StrategyLoggingLevel.Error); return; }
            _et = EasternTime();
            if (_et == null) { Log("Eastern time zone not found on this computer.", StrategyLoggingLevel.Error); return; }

            string file = string.IsNullOrWhiteSpace(CsvFileName) ? "strategyTesting_trades.csv" : CsvFileName.Trim();
            string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            _csvPath = Path.Combine(downloads, file);
            _dailyCsvPath = Path.Combine(downloads, Path.GetFileNameWithoutExtension(file) + "_daily" +
                (Path.GetExtension(file).Length > 0 ? Path.GetExtension(file) : ".csv"));
            try { EnsureHeader(_csvPath, CsvHeader); EnsureHeader(_dailyCsvPath, DailyCsvHeader); }
            catch (Exception ex) { Log("CSV setup failed: " + ex.Message, StrategyLoggingLevel.Error); }

            lock (_sync)
            {
                _trades.Clear();
                _orders.Clear();
                _cancelSent.Clear();
                _bars.Clear();
                while (_fills.TryDequeue(out _)) { }
                foreach (Symbol s in BenchSymbols) _bars[s.Id] = new BarBuilder();
                _barsClosed = 0;
                _lastMinute = long.MinValue;
                _runPnl = _runPnlAdj = 0;
                _day = default;
                _dayText = "";
                _minuteEt = default;
                _afterDailyClose = false;
                _dayStartMinute = _lastBarMinute = long.MinValue;
                _dayWritten = false;
                _gapNote = "";
                _dayStats = new DayStats();
                if (!StrategyStart(out string error)) { Log(error, StrategyLoggingLevel.Error); return; }
            }

            Core.Instance.TradeAdded -= OnTradeAdded;
            Core.Instance.TradeAdded += OnTradeAdded;
            foreach (Symbol s in BenchSymbols) { s.NewLast -= OnNewLast; s.NewLast += OnNewLast; }
            _running = true;

            Log($"Test bench started: {StrategyTitle}. Symbols: {string.Join(", ", BenchSymbols.Select(s => $"{s.Name} (tick ${TickValue(s):F2})"))}. " +
                $"Account {CurrentAccount.Name}. Assumed slippage {AssumedSlipTicks}t per side. " +
                $"Daily stop loss {(DailyStopLoss > 0 ? "-" + DailyStopLoss.ToString("F2", CultureInfo.InvariantCulture) : "off")}, " +
                $"daily take profit {(DailyTakeProfit > 0 ? "+" + DailyTakeProfit.ToString("F2", CultureInfo.InvariantCulture) : "off")} " +
                $"on {(DailyLimitBasis == 1 ? "net P&L with assumed slippage" : "net P&L")}. " +
                $"Daily close {_dailyClose:hh\\:mm} ET. Logs: {_csvPath}, {_dailyCsvPath}.", StrategyLoggingLevel.Info);
        }

        protected override void OnStop()
        {
            _running = false;
            Core.Instance.TradeAdded -= OnTradeAdded;
            foreach (Symbol s in BenchSymbols) s.NewLast -= OnNewLast;

            lock (_sync)
            {
                // Cancel this run's working orders and close what its trades still hold.
                foreach (string id in _orders.Keys.ToList()) Cancel(id, force: true);
                foreach (TestTrade t in _trades.ToList())
                {
                    if (Math.Abs(t.Pos) > Eps)
                    {
                        Side side = t.Pos > 0 ? Side.Sell : Side.Buy;
                        Place(t, Role.Close, side, Math.Abs(t.Pos), OrderType.Market, double.NaN, out string err);
                        Log($"Stop: closing {t.Group} {t.Name} {side} {Math.Abs(t.Pos):G} {t.Symbol.Name} at market" +
                            (err != null ? $" REFUSED: {err}" : "") + ".", err != null ? StrategyLoggingLevel.Error : StrategyLoggingLevel.Trading);
                    }
                    t.Note += "strategy stopped; exit fill not recorded; ";
                    _trades.Remove(t);
                    WriteRow(t, "STOPPED", double.NaN, t.Fees, double.NaN, double.NaN, double.NaN);
                }
                EndDay();
            }
            Log($"Test bench stopped. Run net {_runPnl:F2}, with assumed slippage {_runPnlAdj:F2}. Check the platform that everything is flat.",
                StrategyLoggingLevel.Info);
        }

        protected override void OnRemove()
        {
            TradeSymbol = null;
            CurrentAccount = null;
        }

        protected override void OnInitializeMetrics(Meter meter)
        {
            base.OnInitializeMetrics(meter);
            meter.CreateObservableCounter("run_net_pnl", () => _runPnl, description: "Run net P&L");
            meter.CreateObservableCounter("run_net_pnl_adj", () => _runPnlAdj, description: "Run net P&L with assumed slippage");
        }

        // ------------------------------------------------------------------
        // Main loop: every price update is one step
        // ------------------------------------------------------------------

        private void OnNewLast(Symbol symbol, Last last)
        {
            if (!_running || last == null || last.Price <= 0) return;
            lock (_sync)
            {
                if (!_running) return;
                try { Step(symbol, last); }
                catch (Exception ex) { Log("Step error: " + ex, StrategyLoggingLevel.Error); }
            }
        }

        private void OnTradeAdded(Trade trade)
        {
            if (_running && trade != null) _fills.Enqueue(trade);
        }

        private void Step(Symbol symbol, Last last)
        {
            symbol = BenchSymbols.FirstOrDefault(s => SameSymbol(s, symbol));
            if (symbol == null) return;

            // The price's minute only decides which bar it goes in (never goes backwards).
            DateTime time = last.Time.Kind == DateTimeKind.Local ? last.Time.ToUniversalTime() : last.Time;
            long minute = time == default ? _lastMinute : time.Ticks / TimeSpan.TicksPerMinute;
            bool newMinute = minute > _lastMinute;
            long prevMinute = _lastMinute;
            if (newMinute) _lastMinute = minute;
            if (_lastMinute == long.MinValue) return;

            while (_fills.TryDequeue(out Trade f)) ApplyFill(f);
            if (newMinute) NewMinute(prevMinute, last.Price);
            // Close finished bars first, so the strategy sees a bar before the first price after it.
            foreach (Symbol s in BenchSymbols) RollBar(s, _lastMinute);
            ApplyPrint(symbol, last.Price, last.Size);
            OnPrice(symbol, last.Price);
            if (_afterDailyClose)
                foreach (TestTrade t in _trades) CloseTrade(t, "DAILY_CLOSE");
            if (_trades.Count > 0)
            {
                while (_fills.TryDequeue(out Trade f)) ApplyFill(f);   // fills reported by orders sent this step
                foreach (TestTrade t in _trades.ToList()) Manage(t);
            }
            // Day's summary: written once the daily close has passed and nothing is open.
            if (_afterDailyClose && _trades.Count == 0) EndDay();
        }

        // ------------------------------------------------------------------
        // Trading day and daily close (from the data's minute, in ET)
        // ------------------------------------------------------------------

        private const int DataGapDays = 4;     // a longer stretch with no prices (weekends are ~2) is reported

        private void NewMinute(long prevMinute, double price)
        {
            string gap = null;
            if (prevMinute != long.MinValue && _lastMinute - prevMinute > DataGapDays * 24 * 60)
            {
                DateTime from = new DateTime(prevMinute * TimeSpan.TicksPerMinute, DateTimeKind.Utc);
                DateTime to = new DateTime(_lastMinute * TimeSpan.TicksPerMinute, DateTimeKind.Utc);
                gap = $"no prices from {from:yyyy-MM-dd HH:mm} to {to:yyyy-MM-dd HH:mm} UTC";
                Log($"DATA GAP: {gap} ({(to - from).TotalDays:F0} days). Results across it are not meaningful.", StrategyLoggingLevel.Error);
                foreach (TestTrade t in _trades) t.Note += $"data gap while open: {gap}; ";
            }
            DateTime utc = new DateTime(_lastMinute * TimeSpan.TicksPerMinute, DateTimeKind.Utc);
            _minuteEt = TimeZoneInfo.ConvertTimeFromUtc(utc, _et);
            DateTime day = _minuteEt.TimeOfDay >= DayStartEt ? _minuteEt.Date.AddDays(1) : _minuteEt.Date;
            if (day != _day)
            {
                EndDay();
                _day = day;
                _dayWritten = false;
                _dayText = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                _dayStats = new DayStats();
                _dayStartMinute = _lastMinute;
                // Normally flat by now. If the data skipped the daily close (e.g. an early close), close here.
                foreach (TestTrade t in _trades)
                {
                    t.Note += "still open at the start of a new day; ";
                    CloseTrade(t, "NEW_DAY", price);   // measure exit slippage from the new day's first price
                }
                Log($"Trading day {_dayText} ({day:ddd}).", StrategyLoggingLevel.Info);
            }
            bool after = _minuteEt.TimeOfDay >= _dailyClose && _minuteEt.TimeOfDay < DayStartEt;
            if (after && !_afterDailyClose)
                Log($"Daily close {_dailyClose:hh\\:mm} ET: closing open trades, no new trades until the next day.", StrategyLoggingLevel.Trading);
            _afterDailyClose = after;
            if (gap != null) _gapNote = gap;   // shown on the summary row of the day the data resumes
        }

        // Writes the finished day's summary row (once per day that had data).
        private void EndDay()
        {
            if (_day == default || _dayWritten) return;
            _dayWritten = true;
            DayStats d = _dayStats;
            AppendLine(_dailyCsvPath, string.Join(",", new[]
            {
                _dayText, _day.ToString("ddd", CultureInfo.InvariantCulture),
                d.Trades.ToString(CultureInfo.InvariantCulture), d.Wins.ToString(CultureInfo.InvariantCulture),
                d.Losses.ToString(CultureInfo.InvariantCulture),
                Csv(d.Gross), Csv(d.Fees), Csv(d.Net), Csv(d.SlipCost), Csv(d.NetAdj), d.Limit, d.LimitEt,
                Csv(_runPnl), Csv(_runPnlAdj), CsvText(_gapNote)
            }));
            _gapNote = "";
            Log($"Day {_dayText} done: {d.Trades} trades, net {d.Net:F2}, with assumed slippage {d.NetAdj:F2}" +
                (d.Limit.Length > 0 ? $", {d.Limit} hit at {d.LimitEt} ET" : "") + $". Run net {_runPnl:F2}.",
                StrategyLoggingLevel.Info);
        }

        // Adds a finished trade to today's numbers and checks the daily limits.
        private void CountForDay(double gross, double fees, double net, double slipCost, double netAdj)
        {
            DayStats d = _dayStats;
            d.Trades++;
            if (net > Eps) d.Wins++; else if (net < -Eps) d.Losses++;
            d.Gross += gross; d.Fees += fees; d.Net += net; d.SlipCost += slipCost; d.NetAdj += netAdj;
            if (d.Limit.Length > 0) return;
            double pnl = DailyLimitBasis == 1 ? d.NetAdj : d.Net;
            if (DailyStopLoss > 0 && pnl <= -DailyStopLoss + Eps) d.Limit = "STOP_LOSS";
            else if (DailyTakeProfit > 0 && pnl >= DailyTakeProfit - Eps) d.Limit = "TAKE_PROFIT";
            if (d.Limit.Length == 0) return;
            d.LimitEt = _minuteEt.ToString("HH:mm", CultureInfo.InvariantCulture);
            Log($"Daily {(d.Limit == "STOP_LOSS" ? "stop loss" : "take profit")} hit: day P&L {pnl:F2}. " +
                "No new trades until the next day.", StrategyLoggingLevel.Trading);
        }

        private static TimeZoneInfo EasternTime()
        {
            foreach (string id in new[] { "Eastern Standard Time", "America/New_York" })
                try { return TimeZoneInfo.FindSystemTimeZoneById(id); } catch { }
            return null;
        }

        // ------------------------------------------------------------------
        // 1-minute bars from trade prints
        // ------------------------------------------------------------------

        private void ApplyPrint(Symbol symbol, double price, double size)
        {
            BarBuilder b = _bars[symbol.Id];
            if (b.Current == null)
                b.Current = new Bar { Minute = _lastMinute, Open = price, High = price, Low = price };
            b.Current.High = Math.Max(b.Current.High, price);
            b.Current.Low = Math.Min(b.Current.Low, price);
            b.Current.Close = price;
            if (!double.IsNaN(size) && size > 0) b.Current.Volume += size;
            b.Last = price;
            foreach (TestTrade t in _trades) if (SameSymbol(t.Symbol, symbol)) UpdateExcursion(t, price);
        }

        // Closes the current bar once a price from a later minute arrives (minutes without trades have no bar).
        private void RollBar(Symbol symbol, long minute)
        {
            BarBuilder b = _bars[symbol.Id];
            if (b.Current == null || b.Current.Minute >= minute) return;
            Bar bar = b.Current;
            b.Current = null;
            b.Closed.Add(bar);
            _lastBarMinute = bar.Minute;
            if (b.Closed.Count > MaxClosedBars) b.Closed.RemoveAt(0);
            _barsClosed++;
            OnBar(symbol, bar);
        }

        // Closed 1-minute bars since the strategy started, oldest first.
        private IReadOnlyList<Bar> ClosedBars(Symbol symbol) => _bars[symbol.Id].Closed;

        private double LastPrice(Symbol symbol)
        {
            double p = _bars[symbol.Id].Last;
            return double.IsNaN(p) ? symbol.Last : p;
        }

        // ------------------------------------------------------------------
        // Trades: open / close / manage
        // ------------------------------------------------------------------

        private TestTrade OpenTrade(string group, string name, Symbol symbol, Side side, double qty,
                                    int tpTicks, int slTicks, string note, out string error)
        {
            var t = new TestTrade
            {
                Group = group, Name = name, Symbol = symbol, Side = side, Qty = qty,
                TpTicks = tpTicks, SlTicks = slTicks, Note = string.IsNullOrEmpty(note) ? "" : note + "; ",
                FeePerSide = Math.Max(0, FeePerContractSide),
                RefPrice = LastPrice(symbol),
                EntryBar = _barsClosed
            };
            t.EntryId = Place(t, Role.Entry, side, qty, OrderType.Market, double.NaN, out error);
            if (t.EntryId == null)
            {
                t.Note += "entry refused: " + error;
                WriteRow(t, "REFUSED", double.NaN, 0, double.NaN, double.NaN, double.NaN);
                return null;
            }
            _trades.Add(t);
            Log($"{group} {name}: {side} {qty:G} {symbol.Name} at market (last {Fmt(t.RefPrice, "G10")}).", StrategyLoggingLevel.Trading);
            return t;
        }

        private void CloseTrade(TestTrade t, string reason, double refPrice = double.NaN)
        {
            if (t == null || t.Closing != null || !_trades.Contains(t)) return;
            t.Closing = reason;
            t.ClosingBar = _barsClosed;
            t.CloseRefPrice = double.IsNaN(refPrice) || refPrice <= 0 ? LastPrice(t.Symbol) : refPrice;
            Log($"{t.Group} {t.Name}: closing ({reason}).", StrategyLoggingLevel.Trading);
        }

        private void Manage(TestTrade t)
        {
            // Entry: wait for the fill. When closing before it filled, cancel what is left.
            if (!t.EntryResolved)
            {
                if (t.EntryQty >= t.Qty - Eps) t.EntryResolved = true;
                else if (IsWorking(t.EntryId))
                {
                    if (t.Closing != null) Cancel(t.EntryId);
                    return;
                }
                // The order is no longer working but its fill may not be reported yet (the backtester fills
                // market orders at once and reports the fill separately): wait a full bar before giving up.
                else if (_barsClosed < t.EntryBar + 2) return;
                else
                {
                    t.EntryResolved = true;   // cancelled / rejected / done
                    if (t.EntryQty > Eps) t.Note += $"entry only {t.EntryQty:G} of {t.Qty:G} filled; ";
                }
            }

            if (t.EntryQty <= Eps) { t.Note += "entry not filled; "; Finish(t, "NOT_FILLED"); return; }
            if (Math.Abs(t.Pos) < Eps && !IsWorking(t.CloseId)) { Finish(t, "CLOSED"); return; }

            // Position on the wrong side (e.g. TP and a close both filled): close the excess.
            if (t.Pos * t.Dir < -Eps && t.Closing == null) CloseTrade(t, "EXCESS");

            if (t.Closing != null) CloseStep(t);
            else if (!t.ProtectDone && _barsClosed >= t.ProtectRetryBar) PlaceProtection(t);
        }

        // Broker take profit (limit) and stop loss (stop), from the actual entry fill.
        private void PlaceProtection(TestTrade t)
        {
            Side exit = t.Side == Side.Buy ? Side.Sell : Side.Buy;
            double qty = Math.Abs(t.Pos);
            var failed = new List<string>();
            if (t.TpTicks > 0 && t.TpId == null)
            {
                double price = RoundTick(t.Symbol, t.EntryFill + t.Dir * t.TpTicks * t.Symbol.TickSize);
                t.TpId = Place(t, Role.TakeProfit, exit, qty, OrderType.Limit, price, out string e);
                if (t.TpId == null) failed.Add("take profit: " + e);
                else Log($"{t.Group} {t.Name}: take profit {price} working.", StrategyLoggingLevel.Trading);
            }
            if (t.SlTicks > 0 && t.SlId == null)
            {
                double price = RoundTick(t.Symbol, t.EntryFill - t.Dir * t.SlTicks * t.Symbol.TickSize);
                t.SlId = Place(t, Role.StopLoss, exit, qty, OrderType.Stop, price, out string e);
                if (t.SlId == null) failed.Add("stop loss: " + e);
                else Log($"{t.Group} {t.Name}: stop loss {price} working.", StrategyLoggingLevel.Trading);
            }
            if (failed.Count == 0) { t.ProtectDone = true; return; }
            t.ProtectRetryBar = _barsClosed + 1;
            Log($"{t.Group} {t.Name}: {string.Join("; ", failed)}. Retrying at the next bar.", StrategyLoggingLevel.Error);
        }

        // Cancel the trade's resting orders, then close what is left at market. If a cancel has not
        // gone through by the next bar, the close goes out anyway.
        private void CloseStep(TestTrade t)
        {
            bool cancelling = false;
            foreach (string id in new[] { t.EntryId, t.TpId, t.SlId })
                if (IsWorking(id)) { Cancel(id); cancelling = true; }
            if (cancelling && _barsClosed == t.ClosingBar) return;
            if (Math.Abs(t.Pos) < Eps || IsWorking(t.CloseId) || _barsClosed < t.CloseRetryBar) return;

            // Never send more than the account holds in that direction (a fill report may still be on its way).
            double net = NetPosition(t.Symbol);
            double qty = Math.Sign(net) == Math.Sign(t.Pos) ? Math.Min(Math.Abs(t.Pos), Math.Abs(net)) : 0;
            t.CloseRetryBar = _barsClosed + 1;   // a close that does not flatten is retried at the next bar
            if (qty < Eps) return;

            Side side = t.Pos > 0 ? Side.Sell : Side.Buy;
            t.CloseId = Place(t, Role.Close, side, qty, OrderType.Market, double.NaN, out string error);
            Log($"{t.Group} {t.Name} close ({t.Closing}): {side} {qty:G} {t.Symbol.Name} at market" +
                (t.CloseId == null ? $" REFUSED: {error}. Retrying at the next bar." : "."),
                t.CloseId == null ? StrategyLoggingLevel.Error : StrategyLoggingLevel.Trading);
        }

        private void Finish(TestTrade t, string outcome)
        {
            foreach (string id in new[] { t.EntryId, t.TpId, t.SlId, t.CloseId }) Cancel(id);
            _trades.Remove(t);

            double gross = double.NaN, net = double.NaN, slipCost = double.NaN, netAdj = double.NaN;
            if (t.EntryQty > Eps)
            {
                gross = t.Cash / t.Symbol.TickSize * TickValue(t.Symbol);
                net = gross - t.Fees;
                slipCost = AssumedSlipCost(t);
                netAdj = net - slipCost;
                _runPnl += net;
                _runPnlAdj += netAdj;
                CountForDay(gross, t.Fees, net, slipCost, netAdj);
            }
            Log($"{t.Group} {t.Name} {outcome}: {t.Side} {t.EntryQty:G} {t.Symbol.Name} fill {Fmt(t.EntryFill, "G10")} " +
                $"exit {Fmt(t.ExitFill, "G10")} {t.ExitReason} (MAE {Fmt(t.MaeTicks, "F0")}t, MFE {Fmt(t.MfeTicks, "F0")}t, " +
                $"slippage entry {Fmt(t.EntrySlipTicks, "F1")}t exit {Fmt(t.ExitSlipTicks, "F1")}t = ${t.SlippageUsd(TickValue(t.Symbol)):F2}). " +
                $"Gross {Fmt(gross)}, fees {t.Fees:F2}, net {Fmt(net)}, run {_runPnl:F2}. " +
                $"With {AssumedSlipTicks}t assumed slippage per side: cost {Fmt(slipCost)}, net {Fmt(netAdj)}, run {_runPnlAdj:F2}.",
                StrategyLoggingLevel.Trading);
            WriteRow(t, outcome, gross, t.Fees, net, slipCost, netAdj);
            OnTradeClosed(t);
        }

        // Extra cost so each side is charged at least AssumedSlipTicks: per side, the assumed slippage
        // minus the measured slippage (never below 0), times the quantity, in dollars.
        private double AssumedSlipCost(TestTrade t)
        {
            double entry = Math.Max(0, AssumedSlipTicks - (double.IsNaN(t.EntrySlipTicks) ? 0 : t.EntrySlipTicks)) * t.EntryQty;
            double exit = Math.Max(0, AssumedSlipTicks - (double.IsNaN(t.ExitSlipTicks) ? 0 : t.ExitSlipTicks)) * t.ExitQty;
            return (entry + exit) * TickValue(t.Symbol);
        }

        // ------------------------------------------------------------------
        // Fills
        // ------------------------------------------------------------------

        private void ApplyFill(Trade f)
        {
            if (!IsOurAccount(f.Account) || f.OrderId == null || f.Price <= 0 || f.Quantity <= 0) return;
            if (!_orders.TryGetValue(f.OrderId, out var o) || !_trades.Contains(o.Trade)) return;
            TestTrade t = o.Trade;
            double signed = f.Side == Side.Buy ? f.Quantity : -f.Quantity;

            if (o.Role == Role.Entry)
            {
                t.Pos += signed;
                t.Cash -= signed * f.Price;
                t.EntryQty += f.Quantity;
                t.EntryNotional += f.Price * f.Quantity;
                UpdateExcursion(t, f.Price);
                Log($"{t.Group} {t.Name} entry fill: {f.Side} {f.Quantity:G} {t.Symbol.Name} @ {f.Price}.", StrategyLoggingLevel.Trading);
            }
            else
            {
                UpdateExcursion(t, f.Price);   // the exit price counts toward MAE / MFE
                t.Pos += signed;
                t.Cash -= signed * f.Price;
                t.ExitQty += f.Quantity;
                t.ExitNotional += f.Price * f.Quantity;
                string reason = o.Role == Role.TakeProfit ? "TAKE_PROFIT" : o.Role == Role.StopLoss ? "STOP_LOSS" : t.Closing ?? "CLOSED";
                // Exit slippage vs the TP / SL order price, or the price that triggered the close.
                double exitRef = o.Role == Role.TakeProfit || o.Role == Role.StopLoss ? o.Price
                    : t.Closing == "EXCESS" ? double.NaN : t.CloseRefPrice;
                if (!double.IsNaN(exitRef) && exitRef > 0)
                {
                    t.ExitSlipTickQty += (exitRef - f.Price) * t.Dir / t.Symbol.TickSize * f.Quantity;
                    t.ExitSlipQty += f.Quantity;
                }
                if (t.ExitReason.Length == 0) t.ExitReason = reason;
                else if (!t.ExitReason.Split('+').Contains(reason)) t.ExitReason += "+" + reason;
                Log($"{t.Group} {t.Name} exit fill ({reason}): {f.Side} {f.Quantity:G} {t.Symbol.Name} @ {f.Price}.", StrategyLoggingLevel.Trading);
            }

            double fee = PnlNumber(f, "Fee");
            t.Fees += !double.IsNaN(fee) && Math.Abs(fee) > Eps ? Math.Abs(fee) : f.Quantity * t.FeePerSide;
        }

        private static void UpdateExcursion(TestTrade t, double price)
        {
            if (!t.IsOpen || price <= 0) return;
            double ticks = (price - t.EntryFill) * t.Dir / t.Symbol.TickSize;
            t.MaeTicks = Math.Min(double.IsNaN(t.MaeTicks) ? 0 : t.MaeTicks, ticks);
            t.MfeTicks = Math.Max(double.IsNaN(t.MfeTicks) ? 0 : t.MfeTicks, ticks);
        }

        // ------------------------------------------------------------------
        // Orders, positions, account
        // ------------------------------------------------------------------

        // Places an order and records it; returns the order id, or null (error set) if refused.
        private string Place(TestTrade t, Role role, Side side, double qty, string orderType, double price, out string error)
        {
            error = null;
            var p = new PlaceOrderRequestParameters
            {
                Symbol = t.Symbol,
                Account = CurrentAccount,
                Side = side,
                Quantity = qty,
                OrderTypeId = orderType,
                Comment = $"{OrderTag}_{t.Group.Replace(":", "")}_{t.Name}_{role.ToString().ToUpperInvariant()}"
            };
            if (orderType == OrderType.Limit) p.Price = price;
            if (orderType == OrderType.Stop) p.TriggerPrice = price;
            try
            {
                TradingOperationResult r = Core.Instance.PlaceOrder(p);
                if (r == null || r.Status != TradingOperationResultStatus.Success || string.IsNullOrEmpty(r.OrderId))
                {
                    error = r?.Message ?? "order refused";
                    return null;
                }
                _orders[r.OrderId] = (t, role, price);
                return r.OrderId;
            }
            catch (Exception ex)
            {
                error = "place order failed: " + ex.Message;
                return null;
            }
        }

        private static Order FindOrder(string id) =>
            id == null ? null : Core.Instance.Orders.FirstOrDefault(o => o.Id == id);

        private static bool IsWorking(string id)
        {
            Order o = FindOrder(id);
            return o != null && (o.Status == OrderStatus.Opened || o.Status == OrderStatus.PartiallyFilled);
        }

        // Cancels a working order; each order is sent one cancel (unless forced).
        private void Cancel(string id, bool force = false)
        {
            if (!IsWorking(id)) return;
            if (!_cancelSent.Add(id) && !force) return;
            TradingOperationResult r = Core.Instance.CancelOrder((IOrder)FindOrder(id));
            if (r.Status != TradingOperationResultStatus.Success)
                Log($"Cancel failed: order {id}: {r.Message}", StrategyLoggingLevel.Error);
        }

        // Net account position for a symbol: + long, - short.
        private double NetPosition(Symbol symbol) =>
            Core.Instance.Positions.Where(p => IsOurAccount(p.Account) && SameSymbol(p.Symbol, symbol))
                .Sum(p => p.Side == Side.Buy ? p.Quantity : -p.Quantity);

        // True (with the reason) once today's daily stop loss / take profit is hit, or after the daily close.
        private bool EntriesBlocked(out string why)
        {
            why = null;
            DayStats d = _dayStats;
            double pnl = DailyLimitBasis == 1 ? d.NetAdj : d.Net;
            if (d.Limit == "STOP_LOSS")
                why = $"daily stop loss hit at {d.LimitEt} ET (day P&L {pnl:F2}, limit -{DailyStopLoss:F2})";
            else if (d.Limit == "TAKE_PROFIT")
                why = $"daily take profit hit at {d.LimitEt} ET (day P&L {pnl:F2}, target +{DailyTakeProfit:F2})";
            else if (_afterDailyClose)
                why = $"after the daily close {_dailyClose:hh\\:mm} ET";
            else if (_lastBarMinute < _dayStartMinute)
                why = "new day: waiting for its first bar to close";
            return why != null;
        }

        private bool IsOurAccount(Account account) =>
            account != null && CurrentAccount != null && (ReferenceEquals(account, CurrentAccount) || account.Id == CurrentAccount.Id);

        private static bool SameSymbol(Symbol a, Symbol b) =>
            a != null && b != null && (ReferenceEquals(a, b) || a.Id == b.Id);

        private static double RoundTick(Symbol s, double price) =>
            double.IsNaN(price) ? price : Math.Round(Math.Round(price / s.TickSize) * s.TickSize, 10);

        private static double TickValue(Symbol s)
        {
            double v = s.GetTickCost(s.Last);
            return double.IsNaN(v) || v <= 0 ? s.GetTickCost(1) : v;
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

        // ------------------------------------------------------------------
        // CSV log (rows in the order things happened)
        // ------------------------------------------------------------------

        private const string DailyCsvHeader =
            "day,weekday,trades,wins,losses,gross_pnl,fees,net_pnl,assumed_slip_cost,net_pnl_adj," +
            "limit_hit,limit_hit_et,run_pnl,run_pnl_adj,data_gap_before";

        private const string CsvHeader =
            "day,group,name,outcome,detail,symbol,side,qty,entry_ref,entry_fill,entry_slip_ticks," +
            "exit_ref,exit_fill,exit_slip_ticks,exit_reason,mae_ticks,mfe_ticks,slippage_usd,gross_pnl,fees,net_pnl,run_pnl," +
            "assumed_slip_cost,net_pnl_adj,run_pnl_adj";

        private void WriteRow(TestTrade t, string outcome, double gross, double fees, double net, double slipCost, double netAdj)
        {
            AppendCsv(new List<string>
            {
                _dayText, CsvText(t.Group), CsvText(t.Name), outcome, CsvText(t.Note.TrimEnd(' ', ';')), t.Symbol?.Name ?? "", t.Side.ToString(),
                t.EntryQty.ToString("G", CultureInfo.InvariantCulture),
                Csv(t.RefPrice, "G10"), Csv(t.EntryFill, "G10"), Csv(t.EntrySlipTicks, "F2"),
                Csv(ExitRefPrice(t), "G10"), Csv(t.ExitFill, "G10"), Csv(t.ExitSlipTicks, "F2"), t.ExitReason,
                Csv(t.MaeTicks, "F1"), Csv(t.MfeTicks, "F1"), Csv(t.EntryQty > Eps ? t.SlippageUsd(TickValue(t.Symbol)) : double.NaN),
                Csv(gross), Csv(fees), Csv(net), Csv(_runPnl), Csv(slipCost), Csv(netAdj), Csv(_runPnlAdj)
            });
        }

        // The reference the exit was measured from: the TP / SL order that filled, else the close trigger price.
        private double ExitRefPrice(TestTrade t)
        {
            if (t.ExitReason.StartsWith("TAKE_PROFIT") || t.ExitReason.StartsWith("STOP_LOSS"))
            {
                string id = t.ExitReason.StartsWith("TAKE_PROFIT") ? t.TpId : t.SlId;
                if (id != null && _orders.TryGetValue(id, out var o)) return o.Price;
            }
            return t.CloseRefPrice;
        }

        // A row for an entry the strategy decided not to take.
        private void LogSkip(string group, string outcome, string detail)
        {
            var v = new List<string> { _dayText, CsvText(group), "", outcome, CsvText(detail) };
            v.AddRange(Enumerable.Repeat("", 16));
            v.Add(Csv(_runPnl));
            v.Add("");
            v.Add("");
            v.Add(Csv(_runPnlAdj));
            AppendCsv(v);
        }

        private void AppendCsv(List<string> values) => AppendLine(_csvPath, string.Join(",", values));

        // Each row is written straight to the file (opened, appended, closed), so nothing waits in memory
        // and a run that ends without OnStop loses no rows.
        private void AppendLine(string path, string row)
        {
            try { File.AppendAllText(path, row + Environment.NewLine); }
            catch (Exception ex) { Log("CSV write failed: " + ex.Message + " | row: " + row, StrategyLoggingLevel.Error); }
        }

        // Writes the header to a new file; an existing file with a different header is kept as name-1.csv, name-2.csv, ...
        private static void EnsureHeader(string path, string header)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (File.Exists(path) && new FileInfo(path).Length > 0)
            {
                if (string.Equals(File.ReadLines(path).FirstOrDefault(), header, StringComparison.Ordinal)) return;
                string dir = Path.GetDirectoryName(path), name = Path.GetFileNameWithoutExtension(path);
                int n = 1;
                while (File.Exists(Path.Combine(dir, $"{name}-{n}.csv"))) n++;
                File.Move(path, Path.Combine(dir, $"{name}-{n}.csv"));
            }
            File.AppendAllText(path, header + Environment.NewLine);
        }

        private static string Csv(double value, string format = "F2") =>
            double.IsNaN(value) || double.IsInfinity(value) ? "" : value.ToString(format, CultureInfo.InvariantCulture);

        private static string CsvText(string text) =>
            string.IsNullOrEmpty(text) ? "" : "\"" + text.Replace("\"", "\"\"") + "\"";

        private static string Fmt(double value, string format = "F2") =>
            double.IsNaN(value) ? "n/a" : value.ToString(format, CultureInfo.InvariantCulture);
    }
}
