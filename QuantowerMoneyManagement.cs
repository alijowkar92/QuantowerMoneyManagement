// Quantower Money Management — phase 07, read-only prototype (build 0.3).
// No order submission, modification or cancellation.
// Calculations below are estimates for ONE new market entry only.
// Account equity, daily risk, existing positions/orders, and P95 execution
// sampling are not yet integrated or validated.

using System;
using System.Drawing;
using System.Globalization;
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

        // Conservative prototype-only freshness guard, not a measured SLA.
        private static readonly TimeSpan QuoteAgeLimit = TimeSpan.FromSeconds(5);
        private readonly object ui = new object();
        private IChart chart;
        private bool active;
        private bool dragging;
        private bool draggingPanel;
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
        private Rectangle button;
        private Rectangle handle;
        private Rectangle panel;
        private Rectangle usdButton;
        private Rectangle percentButton;
        private Rectangle riskButton;

        // Risk is session-local, not an indicator setting. Changing mode clears it.
        private bool percentMode;
        private decimal? riskBudget;
        private bool editingRisk;
        private string draftRisk = "";
        private bool replaceDraft;
        private string editorError = "";
        private Rectangle editor;
        private readonly Rectangle[] digitKeys = new Rectangle[12];
        private Rectangle cancelKey;
        private Rectangle applyKey;
        private static readonly string[] KeyLabels =
            { "1", "2", "3", "4", "5", "6", "7", "8", "9", ".", "0", "Del" };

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
                stopPrice = double.NaN;
                dragging = false;
                draggingPanel = false;
                ResetRisk();
                ClearHitTargets();
                ConnectChart(CurrentChart);
            }
        }

        protected override void OnUpdate(UpdateArgs args)
        {
            // No trading or history scans. The chart renders the latest preview.
        }

        protected override void OnClear()
        {
            lock (ui)
            {
                active = false;
                ConnectChart(null);
                dragging = false;
                draggingPanel = false;
                stopPrice = double.NaN;
                ResetRisk();
                ClearHitTargets();
            }
        }

        private void ResetRisk()
        {
            percentMode = false;
            riskBudget = null;
            CloseEditor();
        }

        private void CloseEditor()
        {
            editingRisk = false;
            draftRisk = "";
            replaceDraft = false;
            editorError = "";
            editor = Rectangle.Empty;
            cancelKey = Rectangle.Empty;
            applyKey = Rectangle.Empty;
        }

        private void ClearHitTargets()
        {
            button = Rectangle.Empty;
            handle = Rectangle.Empty;
            panel = Rectangle.Empty;
            panelHeader = Rectangle.Empty;
            chartBounds = Rectangle.Empty;
            usdButton = Rectangle.Empty;
            percentButton = Rectangle.Empty;
            riskButton = Rectangle.Empty;
            editor = Rectangle.Empty;
            cancelKey = Rectangle.Empty;
            applyKey = Rectangle.Empty;
            Array.Clear(digitKeys, 0, digitKeys.Length);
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
            dragging = false;
            draggingPanel = false;
            panelPositionSet = false;
            panelOffset = Point.Empty;
            stopPrice = double.NaN;
            ResetRisk();
            ClearHitTargets();
        }

        private void MouseDown(object sender, ChartMouseNativeEventArgs e)
        {
            if (e.Button != NativeMouseButtons.Left ||
                e.Window == null || !e.Window.IsMainWindow || e.Handled) return;

            lock (ui)
            {
                if (!active || !ReferenceEquals(e.Chart, chart)) return;

                Point point = e.Location;
                // The editor is inert outside its own hit area; an outside
                // click closes the draft without committing any change.
                if (editingRisk)
                {
                    if (editor.Contains(point))
                        EditRiskAt(point);
                    else
                        CloseEditor();

                    e.Handled = true;
                    e.NeedRedraw = true;
                    return;
                }

                if (usdButton.Contains(point) || percentButton.Contains(point))
                {
                    bool nextMode = percentButton.Contains(point);
                    if (nextMode != percentMode)
                    {
                        percentMode = nextMode;
                        riskBudget = null;
                    }
                    e.Handled = true;
                    e.NeedRedraw = true;
                }
                else if (riskButton.Contains(point))
                {
                    editingRisk = true;
                    draftRisk = riskBudget?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
                    replaceDraft = true;
                    editorError = "";
                    e.Handled = true;
                    e.NeedRedraw = true;
                }
                else if (!button.IsEmpty && button.Contains(point))
                {
                    // Create (or recenter an off-screen) SL on ONE click.
                    if (!double.IsFinite(stopPrice) || handle.IsEmpty)
                    {
                        Rectangle r = e.Window.ClientRectangle;
                        SetStop(e.Window, r.Top + r.Height / 2.0);
                    }
                    e.Handled = true;
                    e.NeedRedraw = true;
                }
                else if (panelHeader.Contains(point))
                {
                    // Moving the header cannot modify risk or the stop.
                    dragging = false;
                    draggingPanel = true;
                    panelGrab = new Point(point.X - panel.Left, point.Y - panel.Top);
                    e.Handled = true;
                    e.NeedMouseCapture = true;
                    e.NeedRedraw = true;
                }
                else if (panel.Contains(point))
                {
                    // Consume clicks on read-only panel cells.
                    e.Handled = true;
                }
                else if (!handle.IsEmpty && handle.Contains(point))
                {
                    draggingPanel = false;
                    dragging = true;
                    e.Handled = true;
                    e.NeedMouseCapture = true;
                }
            }
        }

        private void EditRiskAt(Point point)
        {
            if (cancelKey.Contains(point))
            {
                CloseEditor();
                return;
            }
            if (applyKey.Contains(point))
            {
                if (!decimal.TryParse(draftRisk, NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out decimal amount) ||
                    amount <= 0 || (percentMode && amount > 100))
                {
                    editorError = percentMode ? "Enter 0.01 to 100%" : "Enter a positive amount";
                    return;
                }
                riskBudget = amount;
                CloseEditor();
                return;
            }

            for (int i = 0; i < digitKeys.Length; i++)
            {
                if (!digitKeys[i].Contains(point)) continue;
                editorError = "";
                string key = KeyLabels[i];
                if (key == "Del")
                {
                    replaceDraft = false;
                    if (draftRisk.Length > 0)
                        draftRisk = draftRisk.Substring(0, draftRisk.Length - 1);
                    return;
                }
                if (replaceDraft)
                {
                    draftRisk = "";
                    replaceDraft = false;
                }
                if (key == ".")
                {
                    if (draftRisk.Contains(".")) return;
                    if (draftRisk.Length == 0) draftRisk = "0";
                }
                // Keep the entire value visible and restrict it to two decimals.
                if (draftRisk.Length >= 15) return;
                int dot = draftRisk.IndexOf('.');
                if (dot >= 0 && draftRisk.Length - dot - 1 >= 2) return;
                if (draftRisk == "0" && key != ".") draftRisk = "";
                draftRisk += key;
                return;
            }
        }

        private void MouseMove(object sender, ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if (!active || (!dragging && !draggingPanel) || !ReferenceEquals(e.Chart, chart) ||
                    e.Window == null || !e.Window.IsMainWindow) return;

                if (draggingPanel)
                {
                    if (!chartBounds.IsEmpty && !panel.IsEmpty)
                    {
                        panelOffset = ClampPanelOffset(chartBounds, panel.Width, panel.Height,
                            e.X - panelGrab.X - chartBounds.Left,
                            e.Y - panelGrab.Y - chartBounds.Top);
                        panelPositionSet = true;
                    }
                    e.Handled = true;
                    e.NeedMouseCapture = true;
                    e.NeedRedraw = true;
                    return;
                }

                Rectangle r = e.Window.ClientRectangle;
                double y = Math.Clamp((double)e.Y, r.Top, Math.Max(r.Top, r.Bottom - 1));
                SetStop(e.Window, y);
                e.Handled = true;
                e.NeedMouseCapture = true;
                e.NeedRedraw = true;
            }
        }

        private void MouseUp(object sender, ChartMouseNativeEventArgs e)
        {
            EndDrag(e);
        }

        private void MouseLeave(object sender, ChartMouseNativeEventArgs e)
        {
            EndDrag(e);
        }

        private void EndDrag(ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if ((!dragging && !draggingPanel) || !ReferenceEquals(e.Chart, chart)) return;
                dragging = false;
                draggingPanel = false;
                e.Handled = true;
                e.NeedMouseCapture = false;
                e.NeedRedraw = true;
            }
        }

        private void SetStop(IChartWindow window, double y)
        {
            if (window.CoordinatesConverter == null || Symbol == null) return;
            double price = window.CoordinatesConverter.GetPrice(y);
            if (!double.IsFinite(price) || price <= 0) return;
            double tick = Symbol.GetTickSize(price);
            if (!double.IsFinite(tick) || tick <= 0) return;
            double rounded = Math.Round(price / tick, MidpointRounding.AwayFromZero) * tick;
            if (double.IsFinite(rounded) && rounded > 0) stopPrice = rounded;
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

        private string Preview(double stop, out int? quantity)
        {
            quantity = null;
            if (!riskBudget.HasValue || riskBudget.Value <= 0) return "Set risk";
            if (percentMode) return "Account equity not verified";
            if (!double.IsFinite(stop)) return "Click SL to create a line";
            try
            {
                Symbol s = Symbol;
                if (!TryContract(s, out decimal tick, out decimal tickValue))
                    return "Unsupported or unverified symbol";

                if (s.Connection == null || s.Connection.State != ConnectionState.Connected)
                    return "Waiting for connected quotes";

                // Read a consistent timestamp around Bid/Ask.
                DateTime time = s.QuoteDateTime;
                double bid = s.Bid;
                double ask = s.Ask;
                if (time != s.QuoteDateTime) return "Waiting for stable quote";
                if (time.Kind == DateTimeKind.Unspecified ||
                    time == DateTime.MinValue) return "Quote timestamp unverified";
                TimeSpan age = DateTime.UtcNow - time.ToUniversalTime();
                if (age < TimeSpan.Zero || age > QuoteAgeLimit)
                    return "Waiting for fresh quotes";

                if (!double.IsFinite(bid) || !double.IsFinite(ask) ||
                    bid <= 0 || ask < bid) return "Invalid Bid / Ask";

                decimal entry;
                string direction;
                if (stop < bid)
                {
                    direction = "LONG";
                    entry = (decimal)ask;
                }
                else if (stop > ask)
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

                decimal budget = riskBudget.Value;
                if (!ReadNumber(Commission, out decimal commission) || commission < 0)
                    return "Set round-trip commission";
                if (!ReadNumber(SlippageTicks, out decimal slippage) || slippage < 0)
                    return "Set initial slippage in ticks";

                if (!RiskEngine.TrySize(budget, entry, (decimal)stop, tick, tickValue,
                    commission, slippage, out int qty, out _))
                    return "Risk inputs invalid";

                quantity = qty;
                return qty == 0 ? "Below minimum contract risk" : direction + " | Entry estimate";
            }
            catch (Exception)
            {
                // A failed read or calculation must never produce a quantity.
                quantity = null;
                return "Data unavailable";
            }
        }

        // Logical layout units, scaled together with the text for DPI.
        private int U(int value) => (int)Math.Round(value * layoutScale);

        private Point ClampPanelOffset(Rectangle r, int width, int height, int x, int y)
        {
            int margin = U(6);
            // Keep a narrow lane available for the independently draggable SL handle.
            int right = Math.Max(margin, r.Width - U(56) - width);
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

        // Three text layouts per frame, shared across every cell and button.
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
                // Do not shrink targets/text below the minimum logical layout size.
                if (r.Width < 324 || r.Height < 232)
                {
                    CloseEditor();
                    return;
                }

                Graphics g = args.Graphics;
                float requestedScale = Math.Clamp(g.DpiX / 96f, 1f, 2f);
                layoutScale = Math.Min(requestedScale, Math.Min(r.Width / 324f, r.Height / 232f));
                chartBounds = r;
                ResolvePalette();
                using var background = new SolidBrush(effectivePanelColor);
                using var text = new SolidBrush(effectiveTextColor);
                using var line = new Pen(StopColor, 1.5f * layoutScale);
                using var border = new Pen(effectiveBorderColor, Math.Max(1f, layoutScale));
                using var selected = new SolidBrush(effectiveSelectedColor);
                using var font = new Font("Segoe UI", 13f * layoutScale, FontStyle.Regular, GraphicsUnit.Pixel);
                using var small = new Font("Segoe UI", 12f * layoutScale, FontStyle.Regular, GraphicsUnit.Pixel);
                using var layout = new TextLayout();

                int w = U(258), h = U(190);
                Point pos = ClampPanelOffset(r, w, h,
                    panelPositionSet ? panelOffset.X : r.Width - U(56) - w,
                    panelPositionSet ? panelOffset.Y : U(35));
                int x = r.Left + pos.X, y = r.Top + pos.Y;
                panel = new Rectangle(x, y, w, h);
                button = new Rectangle(panel.Right - U(49), y + U(5), U(42), U(26));
                panelHeader = new Rectangle(x + U(5), y + U(3), button.Left - x - U(9), U(30));
                int valueX = x + w / 2;
                int valueW = panel.Right - valueX - U(7);
                int half = (valueW - U(4)) / 2;
                usdButton = new Rectangle(valueX, y + U(38), half, U(26));
                percentButton = new Rectangle(valueX + half + U(4), y + U(38), valueW - half - U(4), U(26));
                riskButton = new Rectangle(valueX, y + U(69), valueW, U(28));

                // Preserve the verified SL creation/dragging mechanism.
                if (double.IsFinite(stopPrice))
                {
                    double stopY = window.CoordinatesConverter.GetChartY(stopPrice);
                    if (double.IsFinite(stopY) && stopY >= r.Top + U(14) && stopY < r.Bottom - U(14))
                    {
                        int py = (int)Math.Round(stopY);
                        handle = new Rectangle(r.Right - U(49), py - U(13), U(42), U(26));
                        g.DrawLine(line, r.Left, py, handle.Left, py);
                        g.FillRectangle(background, handle);
                        g.DrawRectangle(border, handle.X, handle.Y, handle.Width - 1, handle.Height - 1);
                        DrawCell(g, "SL", font, text, handle, layout.Center);
                    }
                }

                string status = Preview(stopPrice, out int? quantity);
                string risk = riskBudget.HasValue
                    ? riskBudget.Value.ToString("0.##", CultureInfo.InvariantCulture) + (percentMode ? " %" : " $")
                    : (percentMode ? "Set %" : "Set USD");
                string stopText = double.IsFinite(stopPrice)
                    ? stopPrice.ToString("0.##", CultureInfo.InvariantCulture)
                    : "—";

                g.FillRectangle(background, panel);
                g.DrawRectangle(border, panel.X, panel.Y, panel.Width - 1, panel.Height - 1);
                // A small grip identifies the only region that moves the panel.
                for (int i = 0; i < 3; i++)
                    g.DrawLine(border, x + U(9), y + U(12 + i * 4), x + U(19), y + U(12 + i * 4));
                DrawCell(g, "Money Management", font, text,
                    new Rectangle(x + U(24), y + U(3), button.Left - x - U(28), U(30)), layout.Near);
                DrawButton(g, button, "SL", font, text, background, border, layout);
                DrawCell(g, "Risk mode", font, text,
                    new Rectangle(x + U(7), y + U(38), valueX - x - U(10), U(26)), layout.Near);
                DrawButton(g, usdButton, percentMode ? "$" : "[$]", font, text, percentMode ? background : selected, border, layout);
                DrawButton(g, percentButton, percentMode ? "[%]" : "%", font, text, percentMode ? selected : background, border, layout);

                DrawCell(g, "Risk", font, text,
                    new Rectangle(x + U(7), y + U(69), valueX - x - U(10), U(28)), layout.Near);
                DrawButton(g, riskButton, risk, font, text, selected, border, layout);
                DrawCell(g, "Stop Loss", font, text,
                    new Rectangle(x + U(7), y + U(100), valueX - x - U(10), U(23)), layout.Near);
                DrawCell(g, stopText, font, text,
                    new Rectangle(valueX, y + U(100), valueW, U(23)), layout.Far);
                DrawCell(g, "Contracts (est.)", font, text,
                    new Rectangle(x + U(7), y + U(124), valueX - x - U(10), U(23)), layout.Near);
                DrawCell(g, quantity?.ToString(CultureInfo.InvariantCulture) ?? "—", font, text,
                    new Rectangle(valueX, y + U(124), valueW, U(23)), layout.Far);
                DrawCell(g, status, small, text, new Rectangle(x + U(7), y + U(148), w - U(14), U(19)), layout.Near);
                DrawCell(g, "Preview only | Account/day unchecked", small, text,
                    new Rectangle(x + U(7), y + U(168), w - U(14), U(18)), layout.Near);

                if (editingRisk)
                    DrawRiskEditor(g, r, font, small, text, background, selected, border, layout);
            }
        }

        private void DrawRiskEditor(Graphics g, Rectangle chartRectangle, Font font, Font small,
            Brush text, Brush background, Brush selected, Pen border, TextLayout layout)
        {
            int w = panel.Width, h = U(220);
            int x = panel.Left;
            int y = panel.Bottom + U(4);
            // Prefer a separate keypad below the panel, then above it. In a
            // short chart it is a temporary overlay, always fully inside bounds.
            if (y + h > chartRectangle.Bottom - U(5))
                y = panel.Top - U(4) - h;
            y = Math.Clamp(y, chartRectangle.Top + U(5), chartRectangle.Bottom - h - U(5));
            editor = new Rectangle(x, y, w, h);
            g.FillRectangle(background, editor);
            g.DrawRectangle(border, editor.X, editor.Y, editor.Width - 1, editor.Height - 1);

            DrawCell(g, percentMode ? "Risk (%)" : "Risk (USD)", small, text,
                new Rectangle(x + U(6), y + U(3), w - U(12), U(19)), layout.Near);
            Rectangle display = new Rectangle(x + U(6), y + U(24), w - U(12), U(28));
            g.FillRectangle(selected, display);
            DrawCell(g, draftRisk.Length == 0 ? "—" : draftRisk, font, text,
                new Rectangle(display.X + U(4), display.Y, display.Width - U(8), display.Height), layout.Far);

            int keyWidth = (w - U(20)) / 3;
            int keyHeight = U(26);
            for (int i = 0; i < digitKeys.Length; i++)
            {
                digitKeys[i] = new Rectangle(x + U(6) + (i % 3) * (keyWidth + U(4)),
                    y + U(57 + (i / 3) * 29), keyWidth, keyHeight);
                DrawButton(g, digitKeys[i], KeyLabels[i], font, text, background, border, layout);
            }

            int actionWidth = (w - U(16)) / 2;
            cancelKey = new Rectangle(x + U(6), y + U(174), actionWidth, U(26));
            applyKey = new Rectangle(cancelKey.Right + U(4), y + U(174), w - U(16) - actionWidth, U(26));
            DrawButton(g, cancelKey, "Cancel", font, text, background, border, layout);
            DrawButton(g, applyKey, "Apply", font, text, selected, border, layout);
            DrawCell(g, editorError, small, text, new Rectangle(x + U(6), y + U(201), w - U(12), U(17)), layout.Near);
        }
    }
}
