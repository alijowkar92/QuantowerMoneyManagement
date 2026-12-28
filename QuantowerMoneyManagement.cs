// Quantower Money Management — phase 07, read-only prototype (build 0.4).
// No order submission, modification or cancellation.
// Estimates for ONE new Market or Limit entry only. No account/day authorization.
// Account equity, daily risk, existing positions/orders, and P95 execution
// sampling are not yet integrated or validated.

using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using TradingPlatform.BusinessLayer;
using TradingPlatform.BusinessLayer.Chart;
using TradingPlatform.BusinessLayer.Native;

namespace QuantowerMoneyManagement
{
    internal static class RiskEngine
    {
        // Use decimal money arithmetic and round contracts DOWN.
        internal static bool TrySize(decimal budget, decimal entry, decimal stop,
            decimal tickSize, decimal tickValue, decimal roundTripCommission,
            decimal slippageTicksPerExecution, out int quantity, out decimal totalRisk)
        {
            quantity = 0;
            totalRisk = 0;
            if (budget <= 0 || entry <= 0 || stop <= 0 || entry == stop ||
                tickSize <= 0 || tickValue <= 0 ||
                roundTripCommission < 0 || slippageTicksPerExecution < 0)
                return false;

            try
            {
                decimal distanceTicks = decimal.Ceiling(Math.Abs(entry - stop) / tickSize);
                decimal riskPerContract = distanceTicks * tickValue
                    + roundTripCommission
                    + 2m * slippageTicksPerExecution * tickValue;

                if (riskPerContract <= 0) return false;
                decimal contracts = decimal.Floor(budget / riskPerContract);
                if (contracts > int.MaxValue) return false;
                quantity = (int)contracts;
                totalRisk = quantity * riskPerContract;
                return totalRisk <= budget;
            }
            catch (OverflowException)
            {
                quantity = 0;
                totalRisk = 0;
                return false;
            }
        }
        // A favorable target must have positive reward after the estimated
        // round-trip costs. Round target ticks down, risk ticks up.
        internal static bool TryRatio(decimal entry, decimal stop, decimal target, decimal tickSize,
            decimal tickValue, decimal commission, decimal slippage, out decimal ratio)
        {
            ratio = 0;
            if (entry <= 0 || stop <= 0 || target <= 0 || stop == entry ||
                tickSize <= 0 || tickValue <= 0 || commission < 0 || slippage < 0) return false;
            if ((stop < entry && target <= entry) || (stop > entry && target >= entry)) return false;
            try
            {
                decimal costs = commission + 2m * slippage * tickValue;
                decimal risk = decimal.Ceiling(Math.Abs(entry - stop) / tickSize) * tickValue + costs;
                decimal reward = decimal.Floor(Math.Abs(target - entry) / tickSize) * tickValue - costs;
                if (risk <= 0 || reward <= 0) return false;
                ratio = reward / risk;
                return true;
            }
            catch (OverflowException) { return false; }
        }
    }

    // Standard Windows dialog, created only when the user clicks Risk.
    // No global keyboard hooks, additional application processes, or UI packages.
    // The modal message loop is on a dedicated background thread, not the chart thread.
    internal sealed class RiskInputDialog
    {
        private const int IDOK = 1, IDCANCEL = 2, EditId = 101, ErrorId = 102;
        private const uint WM_INITDIALOG = 0x0110, WM_COMMAND = 0x0111, WM_CLOSE = 0x0010,
            WM_NCDESTROY = 0x0082, EM_SETSEL = 0x00B1, EM_LIMITTEXT = 0x00C5,
            CancelMessage = 0x8514;
        private readonly bool percent;
        private readonly decimal? initial;
        private readonly Action<RiskInputDialog, decimal?, bool> completed;
        private int cancelled;
        private IntPtr dialogWindow;
        private decimal? result;
        private bool failed;

        internal RiskInputDialog(bool percent, decimal? initial,
            Action<RiskInputDialog, decimal?, bool> completed)
        {
            this.percent = percent;
            this.initial = initial;
            this.completed = completed;
        }

        internal void Start()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "QMM risk input" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal void Cancel()
        {
            Interlocked.Exchange(ref cancelled, 1);
            IntPtr hwnd = Interlocked.CompareExchange(ref dialogWindow, IntPtr.Zero, IntPtr.Zero);
            if (hwnd != IntPtr.Zero) PostMessageW(hwnd, CancelMessage, IntPtr.Zero, IntPtr.Zero);
        }

        private void Run()
        {
            GCHandle pin = default;
            try
            {
                if (Volatile.Read(ref cancelled) != 0) return;
                byte[] template = BuildTemplate(percent);
                pin = GCHandle.Alloc(template, GCHandleType.Pinned);
                DialogProcedure procedure = ProcessMessage;
                IntPtr value = DialogBoxIndirectParamW(GetModuleHandleW(null),
                    pin.AddrOfPinnedObject(), IntPtr.Zero, procedure, IntPtr.Zero);
                GC.KeepAlive(procedure);
                if (value == new IntPtr(-1)) failed = true;
            }
            catch (Exception)
            {
                failed = true;
                result = null;
            }
            finally
            {
                if (pin.IsAllocated) pin.Free();
                Interlocked.Exchange(ref dialogWindow, IntPtr.Zero);
                if (Volatile.Read(ref cancelled) != 0) result = null;
                completed(this, result, failed);
            }
        }

        private IntPtr ProcessMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (message == WM_INITDIALOG)
                {
                    Interlocked.Exchange(ref dialogWindow, hwnd);
                    if (Volatile.Read(ref cancelled) != 0)
                    {
                        EndDialog(hwnd, IntPtr.Zero);
                        return new IntPtr(1);
                    }
                    SetDlgItemTextW(hwnd, EditId,
                        initial?.ToString("0.##", CultureInfo.CurrentCulture) ?? "");
                    IntPtr edit = GetDlgItem(hwnd, EditId);
                    SendMessageW(edit, EM_LIMITTEXT, new IntPtr(18), IntPtr.Zero);
                    SetFocus(edit);
                    SendMessageW(edit, EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
                    return IntPtr.Zero;  // Focus was assigned explicitly.
                }
                if (message == WM_COMMAND)
                {
                    int id = (int)(wParam.ToInt64() & 0xffff);
                    if (id == IDOK)
                    {
                        var buffer = new StringBuilder(64);
                        GetDlgItemTextW(hwnd, EditId, buffer, buffer.Capacity);
                        const NumberStyles style = NumberStyles.AllowDecimalPoint |
                            NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
                        string value = buffer.ToString();
                        bool parsed = decimal.TryParse(value, style, CultureInfo.CurrentCulture, out decimal amount) ||
                            decimal.TryParse(value, style, CultureInfo.InvariantCulture, out amount);
                        if (!parsed || amount <= 0 || decimal.Round(amount, 2) != amount ||
                            (percent && amount > 100))
                        {
                            SetDlgItemTextW(hwnd, ErrorId, percent ? "Enter 0.01 to 100%" : "Positive amount, max 2 decimals");
                            return new IntPtr(1);
                        }
                        if (Volatile.Read(ref cancelled) == 0) result = amount;
                        EndDialog(hwnd, new IntPtr(1));
                        return new IntPtr(1);
                    }
                    if (id == IDCANCEL)
                    {
                        EndDialog(hwnd, IntPtr.Zero);
                        return new IntPtr(1);
                    }
                }
                if (message == WM_CLOSE || (message == CancelMessage && Volatile.Read(ref cancelled) != 0))
                {
                    EndDialog(hwnd, IntPtr.Zero);
                    return new IntPtr(1);
                }
                if (message == WM_NCDESTROY)
                    Interlocked.Exchange(ref dialogWindow, IntPtr.Zero);
                return IntPtr.Zero;
            }
            catch (Exception)
            {
                failed = true;
                result = null;
                EndDialog(hwnd, IntPtr.Zero);
                return new IntPtr(1);
            }
        }

        // Standard Win32 DLGTEMPLATE/DLGITEMTEMPLATE, WORD strings,
        // DWORD-aligned items. Built-in EDIT/STATIC/BUTTON control classes.
        private static byte[] BuildTemplate(bool percent)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.Unicode, true);
            const uint visible = 0x50000000u;               // WS_CHILD | WS_VISIBLE
            const uint tab = 0x00010000u;                   // WS_TABSTOP
            writer.Write(0x80C808C0u);                      // popup/caption/sysmenu, modal frame, font, center
            writer.Write(0u);
            writer.Write((ushort)5);
            writer.Write((short)0); writer.Write((short)0);
            writer.Write((short)174); writer.Write((short)76);
            writer.Write((ushort)0); writer.Write((ushort)0);
            WriteText(writer, percent ? "Risk (%)" : "Risk (USD)");
            writer.Write((ushort)9);
            WriteText(writer, "Segoe UI");
            Item(writer, visible, 8, 7, 158, 10, 100, 0x82, "Risk for the next entry");
            Item(writer, visible | tab | 0x00800080u, 8, 19, 158, 15, EditId, 0x81, "");
            Item(writer, visible, 8, 37, 158, 11, ErrorId, 0x82, "");
            Item(writer, visible | tab | 1u, 60, 53, 50, 15, IDOK, 0x80, "OK");
            Item(writer, visible | tab, 116, 53, 50, 15, IDCANCEL, 0x80, "Cancel");
            return stream.ToArray();
        }

        private static void WriteText(BinaryWriter writer, string value)
        {
            foreach (char c in value) writer.Write((ushort)c);
            writer.Write((ushort)0);
        }

        private static void Item(BinaryWriter writer, uint style, short x, short y, short w, short h,
            ushort id, ushort controlClass, string title)
        {
            while ((writer.BaseStream.Position & 3) != 0) writer.Write((byte)0);
            writer.Write(style); writer.Write(0u);
            writer.Write(x); writer.Write(y); writer.Write(w); writer.Write(h);
            writer.Write(id); writer.Write((ushort)0xffff); writer.Write(controlClass);
            WriteText(writer, title);
            writer.Write((ushort)0);
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr DialogProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr DialogBoxIndirectParamW(IntPtr instance, IntPtr template, IntPtr owner,
            DialogProcedure callback, IntPtr parameter);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string module);
        [DllImport("user32.dll")]
        private static extern bool EndDialog(IntPtr dialog, IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool SetDlgItemTextW(IntPtr dialog, int id, string text);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern uint GetDlgItemTextW(IntPtr dialog, int id, StringBuilder text, int length);
        [DllImport("user32.dll")]
        private static extern IntPtr GetDlgItem(IntPtr dialog, int id);
        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr SendMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    }

    public sealed class QuantowerMoneyManagement : Indicator
    {
        [InputParameter("Round-trip commission per contract (USD)", 1)]
        public string Commission = "";

        [InputParameter("Initial slippage per execution (ticks)", 2)]
        public string SlippageTicks = "";

        [InputParameter("Stop line color", 3)]
        public Color StopColor = Color.FromArgb(210, 135, 125);

        [InputParameter("Text color", 4)]
        public Color TextColor = Color.FromArgb(227, 233, 239);

        [InputParameter("Panel color", 5)]
        public Color PanelColor = Color.FromArgb(31, 44, 54);

        [InputParameter("Limit entry line color", 6)]
        public Color EntryColor = Color.FromArgb(123, 170, 207);

        [InputParameter("Reward line color", 7)]
        public Color RewardColor = Color.FromArgb(120, 185, 164);

        // Conservative prototype-only freshness guard, not a measured SLA.
        private static readonly TimeSpan QuoteAgeLimit = TimeSpan.FromSeconds(5);
        private readonly object ui = new object();
        private IChart chart;
        private bool active;
        private enum DragTarget { None, Panel, Stop, Entry, Reward }
        private DragTarget drag;
        private bool panelPositionSet;
        private Point panelOffset;
        private Point panelGrab;
        private Rectangle chartBounds;
        private Rectangle panelHeader;
        private float layoutScale = 1f;

        // Cached derived colors: recalculate only when Settings colors change.
        private bool paletteReady;
        private int lastPanelArgb;
        private int lastTextArgb;
        private Color effectivePanelColor;
        private Color effectiveTextColor;
        private Color effectiveSelectedColor;
        private Color effectiveBorderColor;

        private double stopPrice = double.NaN;
        private double entryPrice = double.NaN;
        private double rewardPrice = double.NaN;
        private bool limitMode;
        private bool rewardEnabled;
        private Rectangle button, rewardButton, handle, entryHandle, rewardHandle;
        private Rectangle panel, usdButton, percentButton, riskButton, marketButton, limitButton;

        // Risk is session-local; changing currency clears it.
        private bool percentMode;
        private decimal? riskBudget;
        private RiskInputDialog riskDialog;
        private bool refreshRequested;
        private string inputStatus = "";

        // The size/ratio cache is keyed by every numeric input to those pure
        // calculations. Quotes, timestamp, tick metadata and validity are still
        // checked on each paint before a cached calculation can be displayed.
        private bool calcReady;
        private (decimal? budget, decimal entry, decimal stop, decimal? target,
            decimal tick, decimal value, decimal fee, decimal slip) calcKey;
        private int cachedQty;
        private decimal? cachedRatio;
        private bool cachedSizeValid;

        private RenderResources render;

        public QuantowerMoneyManagement() : base()
        {
            Name = "Quantower Money Management";
            Description = "Read-only SL and market-entry size preview. No trading.";
            SeparateWindow = false;
            OnBackGround = false;
            AllowFitAuto = false;
        }

        protected override void OnInit()
        {
            lock (ui)
            {
                active = true;
                ResetSession();
                ConnectChart(CurrentChart);
            }
        }

        protected override void OnUpdate(UpdateArgs args)
        {
            // No trading or history scans.
        }

        protected override void OnClear()
        {
            lock (ui)
            {
                active = false;
                ConnectChart(null);
                ResetSession();
                render?.Dispose();
                render = null;
            }
        }

        private void ResetSession()
        {
            drag = DragTarget.None;
            stopPrice = entryPrice = rewardPrice = double.NaN;
            limitMode = rewardEnabled = percentMode = false;
            riskBudget = null;
            panelPositionSet = false;
            panelOffset = Point.Empty;
            calcReady = false;
            refreshRequested = false;
            inputStatus = "";
            CancelRiskDialog();
            ClearHitTargets();
        }

        private void CancelRiskDialog()
        {
            RiskInputDialog dialog = riskDialog;
            riskDialog = null;
            dialog?.Cancel();
        }

        private void OpenRiskDialog()
        {
            if (riskDialog != null) return;
            inputStatus = "";
            var dialog = new RiskInputDialog(percentMode, riskBudget, RiskDialogCompleted);
            riskDialog = dialog;
            try { dialog.Start(); }
            catch (Exception)
            {
                riskDialog = null;
                inputStatus = "Risk editor unavailable";
            }
        }

        // Called on the dialog thread. Never call chart APIs from this thread.
        // On the next chart repaint or mouse event the visible value is refreshed.
        private void RiskDialogCompleted(RiskInputDialog dialog, decimal? value, bool failed)
        {
            lock (ui)
            {
                if (!active || !ReferenceEquals(dialog, riskDialog)) return;
                riskDialog = null;
                if (value.HasValue && !failed)
                {
                    riskBudget = value;
                    calcReady = false;
                }
                inputStatus = failed ? "Risk editor unavailable" : "";
                refreshRequested = true;
            }
        }

        private void ClearHitTargets()
        {
            button = rewardButton = handle = entryHandle = rewardHandle = Rectangle.Empty;
            panel = panelHeader = chartBounds = Rectangle.Empty;
            usdButton = percentButton = riskButton = marketButton = limitButton = Rectangle.Empty;
        }

        // All subscription changes occur under ui.
        private void ConnectChart(IChart next)
        {
            if (ReferenceEquals(chart, next)) return;
            if (chart != null)
            {
                chart.MouseDown -= MouseDown;
                chart.MouseMove -= MouseMove;
                chart.MouseUp -= MouseUp;
                chart.MouseLeave -= MouseLeave;
            }
            chart = next;
            if (chart != null)
            {
                chart.MouseDown += MouseDown;
                chart.MouseMove += MouseMove;
                chart.MouseUp += MouseUp;
                chart.MouseLeave += MouseLeave;
            }
            ResetSession();
        }

        private void MouseDown(object sender, ChartMouseNativeEventArgs e)
        {
            if (e.Button != NativeMouseButtons.Left ||
                e.Window == null || !e.Window.IsMainWindow || e.Handled) return;

            lock (ui)
            {
                if (!active || !ReferenceEquals(e.Chart, chart)) return;
                if (refreshRequested)
                {
                    refreshRequested = false;
                    e.NeedRedraw = true;
                }

                Point point = e.Location;
                // While the separate editor is open, panel/line interactions
                // are ignored. Closing/cancelling it restores the prior state.
                if (riskDialog != null)
                {
                    if (panel.Contains(point) || handle.Contains(point) ||
                        entryHandle.Contains(point) || rewardHandle.Contains(point))
                        e.Handled = true;
                    return;
                }

                if (usdButton.Contains(point) || percentButton.Contains(point))
                {
                    bool nextMode = percentButton.Contains(point);
                    if (nextMode != percentMode)
                    {
                        percentMode = nextMode;
                        riskBudget = null;
                        calcReady = false;
                        inputStatus = "";
                        e.NeedRedraw = true;
                    }
                    e.Handled = true;
                }
                else if (riskButton.Contains(point))
                {
                    OpenRiskDialog();
                    e.Handled = true;
                    e.NeedRedraw = true;
                }
                else if (marketButton.Contains(point) || limitButton.Contains(point))
                {
                    bool nextMode = limitButton.Contains(point);
                    if (nextMode != limitMode)
                    {
                        limitMode = nextMode;
                        entryPrice = limitMode ? CenterPrice(e.Window) : double.NaN;
                        calcReady = false;
                        e.NeedRedraw = true;
                    }
                    e.Handled = true;
                }
                else if (rewardButton.Contains(point))
                {
                    rewardEnabled = !rewardEnabled;
                    rewardPrice = rewardEnabled ? CenterPrice(e.Window) : double.NaN;
                    calcReady = false;
                    e.Handled = true;
                    e.NeedRedraw = true;
                }
                else if (button.Contains(point))
                {
                    if (!double.IsFinite(stopPrice) || handle.IsEmpty)
                    {
                        stopPrice = CenterPrice(e.Window);
                        calcReady = false;
                        e.NeedRedraw = true;
                    }
                    e.Handled = true;
                }
                else if (panelHeader.Contains(point))
                {
                    drag = DragTarget.Panel;
                    panelGrab = new Point(point.X - panel.Left, point.Y - panel.Top);
                    e.Handled = true;
                    e.NeedMouseCapture = true;
                }
                else if (panel.Contains(point))
                {
                    e.Handled = true;
                }
                else if (handle.Contains(point) || entryHandle.Contains(point) || rewardHandle.Contains(point))
                {
                    drag = handle.Contains(point) ? DragTarget.Stop :
                        entryHandle.Contains(point) ? DragTarget.Entry : DragTarget.Reward;
                    e.Handled = true;
                    e.NeedMouseCapture = true;
                }
            }
        }

        private void MouseMove(object sender, ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if (!active || !ReferenceEquals(e.Chart, chart)) return;
                if (refreshRequested)
                {
                    refreshRequested = false;
                    e.NeedRedraw = true;
                }
                if (drag == DragTarget.None || e.Window == null || !e.Window.IsMainWindow) return;

                if (drag == DragTarget.Panel)
                {
                    if (!chartBounds.IsEmpty && !panel.IsEmpty)
                    {
                        Point previous = panelPositionSet
                            ? ClampPanelOffset(chartBounds, panel.Width, panel.Height, panelOffset.X, panelOffset.Y)
                            : new Point(panel.Left - chartBounds.Left, panel.Top - chartBounds.Top);
                        Point next = ClampPanelOffset(chartBounds, panel.Width, panel.Height,
                            e.X - panelGrab.X - chartBounds.Left, e.Y - panelGrab.Y - chartBounds.Top);
                        if (next != previous)
                        {
                            panelOffset = next;
                            panelPositionSet = true;
                            e.NeedRedraw = true;
                        }
                    }
                    e.Handled = true;
                    e.NeedMouseCapture = true;
                    return;
                }

                Rectangle r = e.Window.ClientRectangle;
                double y = Math.Clamp((double)e.Y, r.Top, Math.Max(r.Top, r.Bottom - 1));
                double nextPrice = PriceAt(e.Window, y);
                if (double.IsFinite(nextPrice))
                {
                    double previous = drag == DragTarget.Stop ? stopPrice :
                        drag == DragTarget.Entry ? entryPrice : rewardPrice;
                    // Request a redraw only if a real, tick-rounded price changes.
                    if (nextPrice != previous)
                    {
                        if (drag == DragTarget.Stop) stopPrice = nextPrice;
                        else if (drag == DragTarget.Entry) entryPrice = nextPrice;
                        else if (drag == DragTarget.Reward) rewardPrice = nextPrice;
                        calcReady = false;
                        e.NeedRedraw = true;
                    }
                }
                e.Handled = true;
                e.NeedMouseCapture = true;
            }
        }

        private void MouseUp(object sender, ChartMouseNativeEventArgs e) => EndDrag(e);
        private void MouseLeave(object sender, ChartMouseNativeEventArgs e) => EndDrag(e);

        private void EndDrag(ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if (drag == DragTarget.None || !ReferenceEquals(e.Chart, chart)) return;
                drag = DragTarget.None;
                e.Handled = true;
                e.NeedMouseCapture = false;
            }
        }

        private double CenterPrice(IChartWindow window)
        {
            Rectangle r = window.ClientRectangle;
            return PriceAt(window, r.Top + r.Height / 2.0);
        }

        private double PriceAt(IChartWindow window, double y)
        {
            try
            {
                if (window.CoordinatesConverter == null || Symbol == null) return double.NaN;
                double price = window.CoordinatesConverter.GetPrice(y);
                if (!double.IsFinite(price) || price <= 0) return double.NaN;
                double tick = Symbol.GetTickSize(price);
                if (!double.IsFinite(tick) || tick <= 0) return double.NaN;
                double rounded = Math.Round(price / tick, MidpointRounding.AwayFromZero) * tick;
                return double.IsFinite(rounded) && rounded > 0 ? rounded : double.NaN;
            }
            catch (Exception) { return double.NaN; }
        }

        private static bool ReadNumber(string text, out decimal number)
        {
            // Accept a decimal separator, but never silently accept grouping.
            const NumberStyles style = NumberStyles.AllowDecimalPoint |
                NumberStyles.AllowLeadingSign | NumberStyles.AllowLeadingWhite |
                NumberStyles.AllowTrailingWhite;
            return decimal.TryParse(text, style, CultureInfo.InvariantCulture, out number)
                || decimal.TryParse(text, style, CultureInfo.CurrentCulture, out number);
        }

        private static bool TryContract(Symbol symbol, out decimal tick, out decimal tickValue)
        {
            tick = 0;
            tickValue = 0;
            if (symbol == null || symbol.SymbolType != SymbolType.Futures ||
                symbol.FutureContractType == FutureContractType.Spread) return false;

            // Contract specifications for the four approved CME futures roots.
            // Verify the live SDK tick size/value against those specifications.
            string root = (symbol.Root ?? "").Trim().ToUpperInvariant();
            if (root.Length == 0) root = (symbol.Name ?? "").Trim().ToUpperInvariant();
            switch (root)
            {
                case "YM":  tick = 1m;    tickValue = 5m;   break;
                case "MYM": tick = 1m;    tickValue = 0.5m; break;
                case "NQ":  tick = 0.25m; tickValue = 5m;   break;
                case "MNQ": tick = 0.25m; tickValue = 0.5m; break;
                default: return false;
            }
            return true;
        }

        private string Preview(out int? quantity, out string ratioText, out string rewardStatus)
        {
            quantity = null;
            ratioText = rewardEnabled ? "—" : "Off";
            rewardStatus = "";
            if (!string.IsNullOrEmpty(inputStatus)) return inputStatus;
            if (riskDialog != null) return "Editing risk";
            if (!double.IsFinite(stopPrice)) return "Click SL to create a line";
            try
            {
                Symbol s = Symbol;
                if (!TryContract(s, out decimal tick, out decimal tickValue))
                    return "Unsupported or unverified symbol";

                if (s.Connection == null || s.Connection.State != ConnectionState.Connected)
                    return "Waiting for connected quotes";

                DateTime time = s.QuoteDateTime;
                double bid = s.Bid;
                double ask = s.Ask;
                if (time != s.QuoteDateTime) return "Waiting for stable quote";
                if (time.Kind == DateTimeKind.Unspecified ||
                    time == DateTime.MinValue) return "Quote timestamp unverified";
                TimeSpan age = DateTime.UtcNow - time.ToUniversalTime();
                if (age < TimeSpan.Zero || age > QuoteAgeLimit)
                    return "Waiting for fresh quotes";

                if (!double.IsFinite(bid) || !double.IsFinite(ask) || bid <= 0 || ask < bid)
                    return "Invalid Bid / Ask";

                decimal entry;
                string direction;
                if (limitMode)
                {
                    if (!double.IsFinite(entryPrice)) return "Set Limit entry";
                    if (stopPrice < entryPrice)
                    {
                        if (entryPrice >= ask) return "Buy Limit must be below Ask";
                        if (stopPrice >= bid) return "Price at or below SL";
                        direction = "LONG";
                    }
                    else if (stopPrice > entryPrice)
                    {
                        if (entryPrice <= bid) return "Sell Limit must be above Bid";
                        if (stopPrice <= ask) return "Price at or above SL";
                        direction = "SHORT";
                    }
                    else return "Entry and SL must differ";
                    entry = (decimal)entryPrice;
                }
                else if (stopPrice < bid)
                {
                    direction = "LONG";
                    entry = (decimal)ask;
                }
                else if (stopPrice > ask)
                {
                    direction = "SHORT";
                    entry = (decimal)bid;
                }
                else return "SL is inside or at the spread";

                double actualTick = s.GetTickSize((double)entry);
                double actualCost = s.GetTickCost((double)entry);
                if (!double.IsFinite(actualTick) || !double.IsFinite(actualCost) ||
                    Math.Abs(actualTick - (double)tick) > 0.0000001 ||
                    Math.Abs(actualCost - (double)tickValue) > 0.0000001)
                    return "Tick size / value not verified";

                if (!ReadNumber(Commission, out decimal commission) || commission < 0)
                    return "Set round-trip commission";
                if (!ReadNumber(SlippageTicks, out decimal slippage) || slippage < 0)
                    return "Set initial slippage in ticks";

                decimal? target = rewardEnabled && double.IsFinite(rewardPrice) ? (decimal)rewardPrice : null;
                decimal? sizingBudget = !percentMode && riskBudget.HasValue && riskBudget.Value > 0
                    ? riskBudget : null;
                var key = (sizingBudget, entry, (decimal)stopPrice, target, tick, tickValue, commission, slippage);
                if (!calcReady || key != calcKey)
                {
                    calcKey = key;
                    cachedQty = 0;
                    cachedSizeValid = sizingBudget.HasValue &&
                        RiskEngine.TrySize(sizingBudget.Value, entry, (decimal)stopPrice, tick, tickValue,
                            commission, slippage, out cachedQty, out _);
                    cachedRatio = null;
                    if (rewardEnabled && target.HasValue &&
                        RiskEngine.TryRatio(entry, (decimal)stopPrice, target.Value, tick, tickValue,
                            commission, slippage, out decimal rr))
                        cachedRatio = rr;
                    calcReady = true;
                }
                if (rewardEnabled)
                {
                    if (!target.HasValue) rewardStatus = "Set Reward line";
                    else if ((direction == "LONG" && target.Value <= entry) ||
                        (direction == "SHORT" && target.Value >= entry))
                        rewardStatus = "Reward on wrong side of entry";
                    else if (!cachedRatio.HasValue) rewardStatus = "Net reward not positive";
                    else ratioText = "1 : " + (cachedRatio.Value < 0.01m
                        ? "<0.01" : cachedRatio.Value.ToString("0.00", CultureInfo.InvariantCulture));
                }
                if (!riskBudget.HasValue || riskBudget.Value <= 0) return "Set risk";
                if (percentMode) return "Account equity not verified";
                if (!cachedSizeValid) return "Risk inputs invalid";
                quantity = cachedQty;
                return cachedQty == 0 ? "Below minimum contract risk" : direction + " | Entry estimate";
            }
            catch (Exception)
            {
                quantity = null;
                ratioText = rewardEnabled ? "—" : "Off";
                rewardStatus = "";
                return "Data unavailable";
            }
        }

        // Logical layout units, scaled together with the text for DPI.
        private int U(int value) => (int)Math.Round(value * layoutScale);

        private Point ClampPanelOffset(Rectangle r, int width, int height, int x, int y)
        {
            int margin = U(6);
            // Keep a narrow lane available for the independently draggable SL handle.
            int right = Math.Max(margin, r.Width - U(160) - width);
            int bottom = Math.Max(margin, r.Height - margin - height);
            return new Point(Math.Clamp(x, margin, right), Math.Clamp(y, margin, bottom));
        }

        // WCAG relative-luminance contrast used as a desktop legibility benchmark.
        private static double Linear(byte component)
        {
            double channel = component / 255.0;
            return channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        }

        private static double Luminance(Color color) =>
            0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

        private static double Contrast(Color a, Color b)
        {
            double la = Luminance(a), lb = Luminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        private static Color Blend(Color background, Color foreground, double weight) =>
            Color.FromArgb(
                (int)Math.Round(background.R + (foreground.R - background.R) * weight),
                (int)Math.Round(background.G + (foreground.G - background.G) * weight),
                (int)Math.Round(background.B + (foreground.B - background.B) * weight));

        private void ResolvePalette()
        {
            if (paletteReady && lastPanelArgb == PanelColor.ToArgb() &&
                lastTextArgb == TextColor.ToArgb()) return;

            lastPanelArgb = PanelColor.ToArgb();
            lastTextArgb = TextColor.ToArgb();
            paletteReady = true;
            effectivePanelColor = Color.FromArgb(255, PanelColor);
            Color requestedText = Color.FromArgb(255, TextColor);
            effectiveTextColor = Contrast(requestedText, effectivePanelColor) >= 4.5
                ? requestedText
                : (Contrast(Color.White, effectivePanelColor) >= Contrast(Color.Black, effectivePanelColor)
                    ? Color.White : Color.Black);

            effectiveSelectedColor = Blend(effectivePanelColor, effectiveTextColor, 0.12);
            if (Contrast(effectiveTextColor, effectiveSelectedColor) < 4.5)
                effectiveSelectedColor = effectivePanelColor;

            effectiveBorderColor = Blend(effectivePanelColor, effectiveTextColor, 0.65);
            if (Contrast(effectiveBorderColor, effectivePanelColor) < 3.0 ||
                Contrast(effectiveBorderColor, effectiveSelectedColor) < 3.0)
                effectiveBorderColor = effectiveTextColor;
        }

        // Three reusable text layouts, shared across every cell and paint.
        private sealed class TextLayout : IDisposable
        {
            internal readonly StringFormat Near = Create(StringAlignment.Near);
            internal readonly StringFormat Center = Create(StringAlignment.Center);
            internal readonly StringFormat Far = Create(StringAlignment.Far);

            private static StringFormat Create(StringAlignment alignment) => new StringFormat
            {
                Alignment = alignment,
                LineAlignment = StringAlignment.Center,
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap
            };

            public void Dispose()
            {
                Near.Dispose();
                Center.Dispose();
                Far.Dispose();
            }
        }

        private static void DrawCell(Graphics g, string value, Font font, Brush text,
            Rectangle bounds, StringFormat format)
        {
            if (bounds.Width < 1 || bounds.Height < 1) return;
            g.DrawString(value, font, text, bounds, format);
        }

        private static void DrawButton(Graphics g, Rectangle bounds, string value,
            Font font, Brush text, Brush fill, Pen border, TextLayout layout)
        {
            if (bounds.Width < 1 || bounds.Height < 1) return;
            g.FillRectangle(fill, bounds);
            g.DrawRectangle(border, bounds.X, bounds.Y, bounds.Width - 1, bounds.Height - 1);
            DrawCell(g, value, font, text, bounds, layout.Center);
        }

        // GDI+ resources are reused across paint calls and disposed on
        // indicator clear or visual-setting/DPI changes.
        private sealed class RenderResources : IDisposable
        {
            internal readonly (int panel, int text, int selection, int border, int stop, int entry, int reward, float scale) Key;
            internal readonly SolidBrush Background, Text, Selected;
            internal readonly Pen Border, Stop, Entry, Reward;
            internal readonly Font Font, Small;
            internal readonly TextLayout Layout;

            internal RenderResources(Color panel, Color text, Color selection, Color border,
                Color stop, Color entry, Color reward, float scale)
            {
                Key = (panel.ToArgb(), text.ToArgb(), selection.ToArgb(), border.ToArgb(),
                    stop.ToArgb(), entry.ToArgb(), reward.ToArgb(), scale);
                Background = new SolidBrush(panel);
                Text = new SolidBrush(text);
                Selected = new SolidBrush(selection);
                Border = new Pen(border, Math.Max(1f, scale));
                Stop = new Pen(stop, 1.5f * scale);
                Entry = new Pen(entry, 1.5f * scale) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
                Reward = new Pen(reward, 1.5f * scale) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dot };
                Font = new Font("Segoe UI", 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                Small = new Font("Segoe UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
                Layout = new TextLayout();
            }

            public void Dispose()
            {
                Layout.Dispose(); Font.Dispose(); Small.Dispose();
                Border.Dispose(); Stop.Dispose(); Entry.Dispose(); Reward.Dispose();
                Background.Dispose(); Text.Dispose(); Selected.Dispose();
            }
        }

        private RenderResources GetRenderResources()
        {
            ResolvePalette();
            var key = (effectivePanelColor.ToArgb(), effectiveTextColor.ToArgb(),
                effectiveSelectedColor.ToArgb(), effectiveBorderColor.ToArgb(),
                StopColor.ToArgb(), EntryColor.ToArgb(), RewardColor.ToArgb(), layoutScale);
            if (render == null || render.Key != key)
            {
                render?.Dispose();
                render = null;
                render = new RenderResources(effectivePanelColor, effectiveTextColor, effectiveSelectedColor,
                    effectiveBorderColor, StopColor, EntryColor, RewardColor, layoutScale);
            }
            return render;
        }

        private Rectangle DrawPriceLine(Graphics g, Rectangle chartRect, IChartWindow window,
            double price, int lane, Pen line)
        {
            if (!double.IsFinite(price)) return Rectangle.Empty;
            double sy = window.CoordinatesConverter.GetChartY(price);
            if (!double.IsFinite(sy) || sy < chartRect.Top + U(14) || sy >= chartRect.Bottom - U(14))
                return Rectangle.Empty;
            int py = (int)Math.Round(sy);
            var grip = new Rectangle(chartRect.Right - U(49 + lane * 52),
                py - U(13), U(42), U(26));
            g.DrawLine(line, chartRect.Left, py, grip.Left, py);
            return grip;
        }

        private static void DrawPriceHandle(Graphics g, Rectangle grip, string name, RenderResources res)
        {
            if (grip.IsEmpty) return;
            g.FillRectangle(res.Background, grip);
            g.DrawRectangle(res.Border, grip.X, grip.Y, grip.Width - 1, grip.Height - 1);
            DrawCell(g, name, res.Font, res.Text, grip, res.Layout.Center);
        }

        public override void OnPaintChart(PaintChartEventArgs args)
        {
            if (args.Graphics == null) return;
            lock (ui)
            {
                if (!active) return;
                IChart current = CurrentChart;
                if (!ReferenceEquals(current, chart)) ConnectChart(current);
                IChartWindow window = chart?.MainWindow;
                if (window == null || args.WindowIndex != window.WindowNumber ||
                    window.CoordinatesConverter == null) return;

                Rectangle r = args.Rectangle;
                ClearHitTargets();
                if (r.Width < 430 || r.Height < 290) return;

                Graphics g = args.Graphics;
                float requestedScale = Math.Clamp(g.DpiX / 96f, 1f, 2f);
                layoutScale = Math.Min(requestedScale, Math.Min(r.Width / 430f, r.Height / 290f));
                chartBounds = r;
                refreshRequested = false;
                RenderResources res = GetRenderResources();
                var background = res.Background;
                var text = res.Text;
                var selected = res.Selected;
                var border = res.Border;
                var font = res.Font;
                var small = res.Small;
                var layout = res.Layout;

                int w = U(258), h = U(272);
                Point pos = ClampPanelOffset(r, w, h,
                    panelPositionSet ? panelOffset.X : r.Width - U(160) - w,
                    panelPositionSet ? panelOffset.Y : U(35));
                int x = r.Left + pos.X, y = r.Top + pos.Y;
                panel = new Rectangle(x, y, w, h);
                rewardButton = new Rectangle(panel.Right - U(49), y + U(5), U(42), U(26));
                button = new Rectangle(rewardButton.Left - U(47), y + U(5), U(42), U(26));
                panelHeader = new Rectangle(x + U(5), y + U(3), button.Left - x - U(9), U(30));
                int valueX = x + w / 2;
                int valueW = panel.Right - valueX - U(7);
                int half = (valueW - U(4)) / 2;
                marketButton = new Rectangle(valueX, y + U(38), half, U(26));
                limitButton = new Rectangle(valueX + half + U(4), y + U(38), valueW - half - U(4), U(26));
                usdButton = new Rectangle(valueX, y + U(69), half, U(26));
                percentButton = new Rectangle(valueX + half + U(4), y + U(69), valueW - half - U(4), U(26));
                riskButton = new Rectangle(valueX, y + U(100), valueW, U(28));

                // Handles use separate lanes so equal/nearby prices can be moved
                // independently. Draw the stop handle last, keeping its priority clear.
                if (rewardEnabled) rewardHandle = DrawPriceLine(g, r, window, rewardPrice, 2, res.Reward);
                if (limitMode) entryHandle = DrawPriceLine(g, r, window, entryPrice, 1, res.Entry);
                handle = DrawPriceLine(g, r, window, stopPrice, 0, res.Stop);
                DrawPriceHandle(g, rewardHandle, "RR", res);
                DrawPriceHandle(g, entryHandle, "Entry", res);
                DrawPriceHandle(g, handle, "SL", res);

                string status = Preview(out int? quantity, out string rr, out string rewardStatus);
                string risk = riskBudget.HasValue
                    ? riskBudget.Value.ToString("0.##", CultureInfo.InvariantCulture) + (percentMode ? " %" : " $")
                    : (percentMode ? "Set %" : "Set USD");
                string stopText = double.IsFinite(stopPrice)
                    ? stopPrice.ToString("0.##", CultureInfo.InvariantCulture) : "—";
                string entryText = !limitMode ? "Market" : double.IsFinite(entryPrice)
                    ? entryPrice.ToString("0.##", CultureInfo.InvariantCulture) : "—";

                g.FillRectangle(background, panel);
                g.DrawRectangle(border, panel.X, panel.Y, panel.Width - 1, panel.Height - 1);
                for (int i = 0; i < 3; i++)
                    g.DrawLine(border, x + U(9), y + U(12 + i * 4), x + U(19), y + U(12 + i * 4));
                DrawCell(g, "MM v0.4", font, text,
                    new Rectangle(x + U(24), y + U(3), button.Left - x - U(28), U(30)), layout.Near);
                DrawButton(g, button, "SL", font, text, double.IsFinite(stopPrice) ? selected : background, border, layout);
                DrawButton(g, rewardButton, rewardEnabled ? "[RR]" : "RR", font, text,
                    rewardEnabled ? selected : background, border, layout);

                int labelWidth = valueX - x - U(10);
                DrawCell(g, "Order type", font, text, new Rectangle(x + U(7), y + U(38), labelWidth, U(26)), layout.Near);
                DrawButton(g, marketButton, limitMode ? "Market" : "[Market]", small, text, limitMode ? background : selected, border, layout);
                DrawButton(g, limitButton, limitMode ? "[Limit]" : "Limit", small, text, limitMode ? selected : background, border, layout);
                DrawCell(g, "Risk mode", font, text, new Rectangle(x + U(7), y + U(69), labelWidth, U(26)), layout.Near);
                DrawButton(g, usdButton, percentMode ? "$" : "[$]", font, text, percentMode ? background : selected, border, layout);
                DrawButton(g, percentButton, percentMode ? "[%]" : "%", font, text, percentMode ? selected : background, border, layout);
                DrawCell(g, "Risk", font, text, new Rectangle(x + U(7), y + U(100), labelWidth, U(28)), layout.Near);
                DrawButton(g, riskButton, risk, font, text, selected, border, layout);
                DrawValueRow(g, "Entry", entryText, x, y + U(132), valueX, valueW, res);
                DrawValueRow(g, "Stop Loss", stopText, x, y + U(154), valueX, valueW, res);
                DrawValueRow(g, "Contracts (est.)", quantity?.ToString(CultureInfo.InvariantCulture) ?? "—",
                    x, y + U(176), valueX, valueW, res);
                DrawValueRow(g, "Risk : Reward", rr, x, y + U(198), valueX, valueW, res);
                DrawCell(g, status, small, text, new Rectangle(x + U(7), y + U(220), w - U(14), U(17)), layout.Near);
                DrawCell(g, rewardStatus, small, text, new Rectangle(x + U(7), y + U(237), w - U(14), U(17)), layout.Near);
                DrawCell(g, "Preview only | Account/day unchecked", small, text,
                    new Rectangle(x + U(7), y + U(254), w - U(14), U(16)), layout.Near);
            }
        }

        private void DrawValueRow(Graphics g, string name, string value, int x, int y,
            int valueX, int valueW, RenderResources res)
        {
            DrawCell(g, name, res.Font, res.Text,
                new Rectangle(x + U(7), y, valueX - x - U(10), U(22)), res.Layout.Near);
            DrawCell(g, value, res.Font, res.Text,
                new Rectangle(valueX, y, valueW, U(22)), res.Layout.Far);
        }
    }
}
