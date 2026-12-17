using System;
using System.Globalization;
using System.IO;
using System.Text;
using TradingPlatform.BusinessLayer;

namespace BackTester_TickLogger
{
    /// <summary>
    /// TICK LOGGER: run it in Quantower's backtester and it writes every trade tick it replays to CSV.
    /// It places no orders.
    ///
    /// Backtester settings for real trade ticks: History type = Last, Period = 1 Tick, Aggregate ticks off.
    ///
    /// Output: one CSV per day (or per month, or one file) in the output folder, named
    /// SYMBOL_yyyy-MM-dd.csv / SYMBOL_yyyy-MM.csv / SYMBOL_ticks.csv. The day / month is the tick's
    /// UTC date. Columns:
    ///   time_utc    tick time from the data, yyyy-MM-dd HH:mm:ss.fffffff
    ///   price       trade price
    ///   size        trade size
    ///   aggressor   Buy / Sell (who hit the other side), or whatever the data says when it doesn't know
    /// Ticks are saved to disk at least once a second, so a run that ends without Quantower stopping the
    /// strategy loses nothing.
    /// Files that already exist are added to, not replaced, so a run that is cut short can be finished
    /// by running the remaining dates. Rerunning the same dates writes their ticks twice.
    /// </summary>
    public class BackTester_TickLogger : Strategy, ICurrentSymbol
    {
        [InputParameter("Symbol", 1)]
        public Symbol CurrentSymbol { get; set; }

        [InputParameter("Output folder (blank = Downloads\\TickData)", 2)]
        public string OutputFolder = "";

        [InputParameter("One file per", 3, variants: new object[]
        {
            "Day", 0,
            "Month", 1,
            "Whole run", 2,
        })]
        public int FileSplit = 0;

        [InputParameter("Progress message every N ticks (0 = off)", 4, 0, 1000000000, 1000, 0)]
        public int ProgressEvery = 1000000;

        private const int WriteBuffer = 1 << 20;     // 1 MB
        private const int SaveEveryMs = 1000;        // unsaved ticks go to disk at least this often

        // Saves buffered ticks to disk once a second. Quantower doesn't always stop the strategy when a
        // backtest ends, so this, not OnStop, is what makes sure the last ticks reach the file.
        // It only decides when the buffer is written out; nothing about the data depends on it.
        private System.Threading.Timer _saveTimer;
        private bool _unsaved;

        private readonly object _sync = new object();
        private Symbol _symbol;
        private string _folder;
        private string _symbolName;
        private string _priceFormat;
        private StreamWriter _writer;
        private string _fileKey;
        private long _ticks, _fileTicks, _files;
        private DateTime _first, _last;

        public BackTester_TickLogger()
        {
            Name = "BackTester_TickLogger";
            Description = "Writes every replayed trade tick (time, price, size, aggressor) to CSV.";
        }

        protected override void OnRun()
        {
            lock (_sync)
            {
                Close();
                _ticks = _fileTicks = _files = 0;
                _first = _last = default;

                _symbol = CurrentSymbol;
                if (_symbol != null && _symbol.State == BusinessObjectState.Fake)
                    _symbol = Core.Instance.GetSymbol(_symbol.CreateInfo());
                if (_symbol == null) { Log("Symbol must be selected.", StrategyLoggingLevel.Error); return; }

                _folder = string.IsNullOrWhiteSpace(OutputFolder)
                    ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "TickData")
                    : OutputFolder.Trim();
                try { Directory.CreateDirectory(_folder); }
                catch (Exception ex) { Log($"Cannot create output folder {_folder}: {ex.Message}", StrategyLoggingLevel.Error); return; }

                _symbolName = string.Concat(_symbol.Name.Split(Path.GetInvalidFileNameChars()));
                _priceFormat = "0." + new string('#', Decimals(_symbol.TickSize));

                _symbol.NewLast -= OnNewLast;
                _symbol.NewLast += OnNewLast;
                _saveTimer?.Dispose();
                _saveTimer = new System.Threading.Timer(_ => Save(), null, SaveEveryMs, SaveEveryMs);
                Log($"Tick logger started on {_symbol.Name}, writing to {_folder} " +
                    $"({(FileSplit == 0 ? "one file per day" : FileSplit == 1 ? "one file per month" : "one file")}).",
                    StrategyLoggingLevel.Info);
            }
        }

        protected override void OnStop()
        {
            lock (_sync)
            {
                if (_symbol != null) _symbol.NewLast -= OnNewLast;
                _saveTimer?.Dispose(); _saveTimer = null;
                Close();
                Log(_ticks == 0
                    ? "Tick logger stopped: no ticks were received."
                    : $"Tick logger stopped: {_ticks:N0} ticks in {_files} file(s), " +
                      $"{_first:yyyy-MM-dd HH:mm:ss} to {_last:yyyy-MM-dd HH:mm:ss} UTC.",
                    StrategyLoggingLevel.Info);
            }
        }

        protected override void OnRemove()
        {
            lock (_sync)
            {
                if (_symbol != null) _symbol.NewLast -= OnNewLast;
                _saveTimer?.Dispose(); _saveTimer = null;
                Close();
                _symbol = null;
                CurrentSymbol = null;
            }
        }

        private void OnNewLast(Symbol symbol, Last last)
        {
            lock (_sync)
            {
                try
                {
                    DateTime t = last.Time.Kind == DateTimeKind.Local ? last.Time.ToUniversalTime() : last.Time;
                    string key = FileSplit == 0 ? t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                               : FileSplit == 1 ? t.ToString("yyyy-MM", CultureInfo.InvariantCulture)
                               : "ticks";
                    if (_writer == null || key != _fileKey) Open(key);

                    _writer.Write(t.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture));
                    _writer.Write(',');
                    _writer.Write(last.Price.ToString(_priceFormat, CultureInfo.InvariantCulture));
                    _writer.Write(',');
                    _writer.Write(last.Size.ToString("0.########", CultureInfo.InvariantCulture));
                    _writer.Write(',');
                    _writer.Write(last.AggressorFlag.ToString());
                    _writer.Write('\n');
                    _unsaved = true;

                    if (_ticks == 0) _first = t;
                    _last = t;
                    _ticks++;
                    _fileTicks++;
                    if (ProgressEvery > 0 && _ticks % ProgressEvery == 0)
                        Log($"{_ticks:N0} ticks logged, now at {t:yyyy-MM-dd HH:mm} UTC.", StrategyLoggingLevel.Info);
                }
                catch (Exception ex)
                {
                    Log($"Tick logging failed, stopping the log: {ex.Message}", StrategyLoggingLevel.Error);
                    symbol.NewLast -= OnNewLast;
                    Close();
                }
            }
        }

        private void Open(string key)
        {
            Close();
            string path = Path.Combine(_folder, $"{_symbolName}_{key}.csv");
            bool isNew = !File.Exists(path) || new FileInfo(path).Length == 0;
            bool endsMidLine = !isNew && LastByte(path) != '\n';
            var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, WriteBuffer);
            _writer = new StreamWriter(stream, new UTF8Encoding(false), WriteBuffer);
            if (isNew) _writer.Write("time_utc,price,size,aggressor\n");
            if (endsMidLine)
            {
                // An earlier run was cut off partway through a line: end it so new ticks start on their own line.
                _writer.Write('\n');
                Log($"{Path.GetFileName(path)} ended partway through a line from an earlier run; " +
                    "that last line is incomplete.", StrategyLoggingLevel.Error);
            }
            _fileKey = key;
            _fileTicks = 0;
            _files++;
        }

        private void Save()
        {
            lock (_sync)
            {
                if (_writer == null || !_unsaved) return;
                try { _writer.Flush(); _unsaved = false; }
                catch (Exception ex) { Log($"Saving tick file failed: {ex.Message}", StrategyLoggingLevel.Error); }
            }
        }

        private static int LastByte(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return -1;
            fs.Seek(-1, SeekOrigin.End);
            return fs.ReadByte();
        }

        private void Close()
        {
            _unsaved = false;
            if (_writer == null) return;
            try { _writer.Flush(); _writer.Dispose(); }
            catch (Exception ex) { Log($"Closing tick file failed: {ex.Message}", StrategyLoggingLevel.Error); }
            _writer = null;
            _fileKey = null;
        }

        private static int Decimals(double tickSize)
        {
            for (int d = 0; d <= 10; d++)
                if (Math.Abs(tickSize * Math.Pow(10, d) - Math.Round(tickSize * Math.Pow(10, d))) < 1e-9) return Math.Max(d, 0);
            return 10;
        }
    }
}
