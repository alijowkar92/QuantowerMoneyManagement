// Quantower Money Management — USD entry-only (build 0.4.21).
// Trading Simulator ONLY: explicit Market + native absolute SL, same-direction
// additions allowed for the exact account/contract. Pending and TP are previews.
// No management buttons, order amendments, automatic exits or live submission.
// Native brackets may split on partial fills. Verify the exact entry OrderId;
// cumulative history snapshots are never added together. Existing orders are
// never changed. Simulator-only scoped SL quantity checks do NOT prove linkage,
// reduce-only or OCO; missing links remain visibly unverified.
// Unknown submission outcomes are not retried. Fresh quote, identity, direction,
// whole-lot, cost and request guards are retained; simulator clock skew <= 1000ms.
// Each entry has its own dollar risk estimate, not aggregate Netting risk.
// Actual losses may exceed the estimate due to fills, gaps, slippage and costs.
// Commission defaults: Tradeify published round-trip fees, 2026-10-17.
// https://help.tradeify.co/en/articles/10468315-trading-commission-fees
// Editable estimates, not live account-specific fees.

using System;
using System.Collections.Generic;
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

    internal static class AccountProbe
    {
        internal static bool SameIdentity(string id, string conn, string otherId, string otherConn) =>
            !string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(conn) &&
            string.Equals(id, otherId, StringComparison.Ordinal) &&
            string.Equals(conn, otherConn, StringComparison.Ordinal);
    }

    internal static class StopCoverageProbe
    {
        internal const string Unknown = "SL unchecked";
        internal const string NoAccount = "Account unchecked";
        internal const string Unlinked = "SL not linked";
        internal const string StateUnknown = "SL state unchecked";
        internal const string NoPosition = "";
        internal const string QuantityUnknown = "SL qty unchecked";
        internal const string Partial = "SL undercovered";
        internal const string Excess = "SL overcovered";
        internal const string DifferentPrices = "SL prices differ";
        internal const string DirectionMismatch = "SL side mismatch";

        internal readonly record struct SimOrder(string Id, string Type, string PositionId,
            int Quantity, double Price, bool Linked);

        internal readonly struct Result
        {
            internal readonly SimOrder[] SimOrders;
            internal readonly bool SimLinkUnchecked;
            internal readonly string Warning;
            internal readonly bool? PositionLong;
            internal readonly double StopPrice;
            // Extra read-only fields for tentative click plans. An empty action
            // issue never certifies authoritative broker state.
            internal readonly string ActionIssue, PositionId, StopId, TargetId;
            internal readonly int OpenQuantity;
            internal readonly double OpenPrice, TargetPrice;
            internal readonly bool StopByPositionId;
            internal Result(string warning, bool? positionLong = null, double stopPrice = double.NaN,
                string actionIssue = "State unchecked", string positionId = null, int openQuantity = 0,
                double openPrice = double.NaN, string stopId = null, string targetId = null,
                double targetPrice = double.NaN, bool stopByPositionId = false,
                SimOrder[] simOrders = null, bool simLinkUnchecked = false)
            {
                Warning = warning;
                PositionLong = positionLong;
                StopPrice = stopPrice;
                ActionIssue = actionIssue;
                PositionId = positionId;
                OpenQuantity = openQuantity;
                OpenPrice = openPrice;
                StopId = stopId;
                TargetId = targetId;
                TargetPrice = targetPrice;
                StopByPositionId = stopByPositionId;
                SimOrders = simOrders;
                SimLinkUnchecked = simLinkUnchecked;
            }
        }

        // Futures lots must be whole, finite and nonnegative. Never round a
        // fractional/missing quantity into apparently valid coverage.
        internal static bool WholePositive(double value) =>
            double.IsFinite(value) && value > 0 && value <= int.MaxValue &&
            value == Math.Truncate(value);

        internal static string QuantityWarning(double open, double covered)
        {
            if (!WholePositive(open) || !double.IsFinite(covered) || covered < 0 ||
                covered != Math.Truncate(covered)) return QuantityUnknown;
            if (covered < open) return Partial;
            if (covered > open) return Excess;
            return "";
        }

        internal static bool SamePrice(double first, double second) =>
            double.IsFinite(first) && double.IsFinite(second) &&
            first > 0 && second > 0 && Math.Abs(first - second) <= 0.0000001;

        // Only a candidate "Opened" status from the SDK cache is recognized.
        // Never infer that other, pending or unfamiliar states are working.
        // Exact Rithmic status mapping and data completeness require a demo.
        internal static bool OpenCandidate(string state) =>
            string.Equals(state, "Opened", StringComparison.Ordinal);

        internal static string PreviewWarning(Result result, bool? proposedLong, double proposedStop)
        {
            if (!string.IsNullOrEmpty(result.Warning)) return result.Warning;
            if (!result.PositionLong.HasValue) return "";
            if (result.SimOrders != null)
            {
                if (proposedLong.HasValue && proposedLong.Value != result.PositionLong.Value)
                    return "Opposite position";
                return result.SimLinkUnchecked ? "SL qty matched | Link unverified" : "SL qty matched";
            }
            if (proposedLong.HasValue && proposedLong.Value != result.PositionLong.Value)
                return "Opposite entry | check";
            if (double.IsFinite(proposedStop) && !SamePrice(result.StopPrice, proposedStop))
                return "SL differs from live";
            return result.StopByPositionId ? "SL by PositionId" : "";
        }

        // Identity is connection + explicit account + exact contract ID, not
        // symbol root, account name or the first available account.
        private static bool SameIdentity(string id, string conn, string symbolId,
            Account account, Symbol symbol) =>
            account != null && symbol != null &&
            AccountProbe.SameIdentity(id, conn, account.Id, account.ConnectionId) &&
            string.Equals(symbol.ConnectionId, conn, StringComparison.Ordinal) &&
            string.Equals(symbol.Id, symbolId, StringComparison.Ordinal);

        private static bool UsableIdentity(Account account, Symbol symbol) =>
            account != null && symbol != null && !string.IsNullOrEmpty(account.Id) &&
            !string.IsNullOrEmpty(account.ConnectionId) && !string.IsNullOrEmpty(symbol.Id) &&
            !string.IsNullOrEmpty(symbol.ConnectionId);

        // Cache-only scan: throttled on repaint, freshly repeated on an
        // explicit TEST click. No new timer, network request or order mutation.
        internal static Result Capture(Account selected, Symbol symbol)
        {
            try
            {
                if (selected == null) return new Result(NoAccount);
                if (SimulatorEntryTrial.IsCandidate(selected, symbol))
                    return SimulatorEntryTrial.CaptureEntryScope(selected, symbol);
                if (!UsableIdentity(selected, symbol) ||
                    !string.Equals(selected.ConnectionId, symbol.ConnectionId, StringComparison.Ordinal) ||
                    symbol.Connection == null || symbol.Connection.State != ConnectionState.Connected)
                    return new Result(Unknown);

                string id = selected.Id, conn = selected.ConnectionId, symbolId = symbol.Id;
                var accounts = Core.Instance.Accounts;
                if (accounts == null || accounts.Length > 2048) return new Result(Unknown);
                int accountMatches = 0;
                foreach (Account a in accounts)
                    if (a != null && AccountProbe.SameIdentity(id, conn, a.Id, a.ConnectionId))
                        accountMatches++;
                if (accountMatches != 1) return new Result(Unknown);

                var positions = Core.Instance.Positions;
                if (positions == null || positions.Length > 2048) return new Result(Unknown);
                Position position = null;
                foreach (Position p in positions)
                {
                    if (p == null) return new Result(Unknown);
                    if (!string.Equals(p.ConnectionId, conn, StringComparison.Ordinal)) continue;
                    if (!UsableIdentity(p.Account, p.Symbol)) return new Result(Unknown);
                    if (!SameIdentity(id, conn, symbolId, p.Account, p.Symbol)) continue;
                    if (position != null) return new Result("Position ambiguous");
                    position = p;
                }
                // Empty cache is not proof of a flat account. This is only
                // a read-only preview; never use it to authorize an entry.
                if (position == null)
                {
                    // In a flat-looking cache, exclude ambiguous working orders
                    // before producing even a local test entry plan.
                    var flatOrders = Core.Instance.Orders;
                    if (flatOrders == null || flatOrders.Length > 2048)
                        return new Result(NoPosition, null, double.NaN, "Orders unchecked");
                    foreach (Order flatOrder in flatOrders)
                    {
                        if (flatOrder == null) return new Result(NoPosition, null, double.NaN, "Orders unchecked");
                        if (!string.Equals(flatOrder.ConnectionId, conn, StringComparison.Ordinal)) continue;
                        if (!UsableIdentity(flatOrder.Account, flatOrder.Symbol))
                            return new Result(NoPosition, null, double.NaN, "Orders unchecked");
                        if (SameIdentity(id, conn, symbolId, flatOrder.Account, flatOrder.Symbol))
                            return new Result(NoPosition, null, double.NaN, "Working orders present");
                    }
                    if (symbol.Connection == null || symbol.Connection.State != ConnectionState.Connected)
                        return new Result(Unknown);
                    return new Result(NoPosition, null, double.NaN, "");
                }
                if (string.IsNullOrEmpty(position.Id) ||
                    !WholePositive(position.Quantity)) return new Result(QuantityUnknown);
                if (position.Side != Side.Buy && position.Side != Side.Sell) return new Result(Unknown);

                string positionId = position.Id;
                double open = position.Quantity;
                Side side = position.Side;
                bool isLong = side == Side.Buy;
                Order linked = position.StopLoss;
                string linkedId = linked?.Id;
                // Keep the existing direct relation as the first choice.
                // Only its absence (not a conflicting/incomplete object) may
                // use an explicit PositionId for read-only coverage.
                bool stopByPositionId = linked == null;
                if (!stopByPositionId && string.IsNullOrEmpty(linkedId)) return new Result(Unlinked, isLong);
                if (!stopByPositionId && (!string.Equals(linked.ConnectionId, conn, StringComparison.Ordinal) ||
                    !SameIdentity(id, conn, symbolId, linked.Account, linked.Symbol)))
                    return new Result(Unknown, isLong);
                double stop = linked?.TriggerPrice ?? double.NaN;
                if (!stopByPositionId && !SamePrice(stop, stop)) return new Result(Unknown, isLong);

                // Initial action test supports a single shared stop and at
                // most one fully linked TP. Do not silently include unrelated
                // working orders or assume that a connector resizes brackets.
                double openPrice = position.OpenPrice;
                Order target = position.TakeProfit;
                string targetId = target?.Id;
                double targetPrice = target?.Price ?? double.NaN;
                var orders = Core.Instance.Orders;
                if (orders == null || orders.Length > 2048) return new Result(Unknown, isLong);
                if (stopByPositionId)
                {
                    bool missingId = false, differentId = false;
                    // Reuse the same bounded order snapshot. A plain opposite
                    // stop with matching size/price is NOT proof of a link.
                    // Do not infer closing intent from direction or quantity.
                    foreach (Order candidate in orders)
                    {
                        if (candidate == null) return new Result(Unknown, isLong);
                        if (!string.Equals(candidate.ConnectionId, conn, StringComparison.Ordinal)) continue;
                        if (!UsableIdentity(candidate.Account, candidate.Symbol)) return new Result(Unknown, isLong);
                        if (!SameIdentity(id, conn, symbolId, candidate.Account, candidate.Symbol) ||
                            !string.Equals(candidate.OrderTypeId, OrderType.Stop, StringComparison.Ordinal)) continue;
                        string candidatePositionId = candidate.PositionId;
                        if (!string.Equals(candidatePositionId, positionId, StringComparison.Ordinal))
                        {
                            if (string.IsNullOrEmpty(candidatePositionId)) missingId = true;
                            else differentId = true;
                            continue;
                        }
                        if (linked != null) return new Result("Multiple SL orders", isLong);
                        linked = candidate;
                    }
                    if (linked == null)
                    {
                        string failure = missingId ? "Stop PosId missing" :
                            differentId ? "Stop PosId mismatch" : Unlinked;
                        return new Result(failure, isLong);
                    }
                    linkedId = linked.Id;
                    stop = linked.TriggerPrice;
                    if (string.IsNullOrEmpty(linkedId) || !SamePrice(stop, stop))
                        return new Result(Unknown, isLong);
                }
                var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
                bool primaryFound = false;
                double covered = 0;
                string actionIssue = SamePrice(openPrice, openPrice) ? "" : "Entry price unchecked";
                if (target != null && (string.IsNullOrEmpty(targetId) ||
                    !SameIdentity(id, conn, symbolId, target.Account, target.Symbol) ||
                    !string.Equals(target.ConnectionId, conn, StringComparison.Ordinal) ||
                    !SamePrice(targetPrice, targetPrice)))
                    actionIssue = "TP unchecked";
                bool targetFound = false;
                int stopCount = 0;
                foreach (Order order in orders)
                {
                    if (order == null) return new Result(Unknown, isLong);
                    if (!string.Equals(order.ConnectionId, conn, StringComparison.Ordinal)) continue;
                    if (!UsableIdentity(order.Account, order.Symbol)) return new Result(Unknown, isLong);
                    if (!SameIdentity(id, conn, symbolId, order.Account, order.Symbol)) continue;

                    bool primary = string.Equals(order.Id, linkedId, StringComparison.Ordinal);
                    bool byPosition = string.Equals(order.PositionId, positionId, StringComparison.Ordinal);
                    bool stopType = string.Equals(order.OrderTypeId, OrderType.Stop, StringComparison.Ordinal);
                    bool isTarget = !string.IsNullOrEmpty(targetId) &&
                        string.Equals(order.Id, targetId, StringComparison.Ordinal);
                    if (isTarget)
                    {
                        if (targetFound || primary ||
                            !string.Equals(order.OrderTypeId, OrderType.Limit, StringComparison.Ordinal) ||
                            (!string.IsNullOrEmpty(order.PositionId) && !byPosition) ||
                            !OpenCandidate(order.Status.ToString()) ||
                            order.Side != (isLong ? Side.Sell : Side.Buy) ||
                            order.RemainingQuantity != open || !SamePrice(order.Price, targetPrice))
                            actionIssue = "TP unchecked";
                        targetFound = true;
                    }
                    else if (!primary && !(byPosition && stopType))
                        actionIssue = "Other orders present";
                    if (!primary && !byPosition)
                    {
                        // An opposite, unlinked stop may be an independent
                        // entry or a closing order. Never count it or silently
                        // certify coverage while the link is ambiguous.
                        if ((stopType || string.Equals(order.OrderTypeId, OrderType.StopLimit, StringComparison.Ordinal)) &&
                            order.Side != side) return new Result("Other SL unchecked", isLong);
                        continue;
                    }
                    if (!stopType)
                    {
                        if (primary || !string.Equals(order.OrderTypeId, OrderType.Limit, StringComparison.Ordinal))
                            return new Result("SL type unchecked", isLong);
                        continue; // Plain limit exits are not SL coverage.
                    }
                    if ((stopByPositionId && primary && !byPosition) ||
                        (!string.IsNullOrEmpty(order.PositionId) && !byPosition))
                        return new Result(Unknown, isLong);
                    if (string.IsNullOrEmpty(order.Id) || !seen.Add(order.Id))
                        return new Result(Unknown, isLong);
                    if (!OpenCandidate(order.Status.ToString())) return new Result(StateUnknown, isLong);
                    if (order.Side != (isLong ? Side.Sell : Side.Buy))
                        return new Result(DirectionMismatch, isLong);
                    if (!SamePrice(order.TriggerPrice, stop)) return new Result(DifferentPrices, isLong);
                    double remaining = order.RemainingQuantity;
                    if (!WholePositive(remaining)) return new Result(QuantityUnknown, isLong);
                    covered += remaining;
                    stopCount++;
                    if (primary) primaryFound = true;
                }
                if (!primaryFound) return new Result(StateUnknown, isLong);

                // Reject obvious changes across the non-atomic cache read.
                // Even an equal quantity here is not an authoritative live check.
                if (symbol.Connection == null || symbol.Connection.State != ConnectionState.Connected ||
                    position.Quantity != open || position.Side != side)
                    return new Result(Unknown, isLong);
                if (stopByPositionId)
                {
                    // Recheck identity, source of association, type, status,
                    // direction, price and observed quantity after the scan.
                    // Any visible transition/conflict makes the plan unknown.
                    if (position.StopLoss != null || stopCount != 1 ||
                        !string.Equals(position.Id, positionId, StringComparison.Ordinal) ||
                        !string.Equals(position.ConnectionId, conn, StringComparison.Ordinal) ||
                        !SameIdentity(id, conn, symbolId, position.Account, position.Symbol) ||
                        !string.Equals(linked.Id, linkedId, StringComparison.Ordinal) ||
                        !string.Equals(linked.PositionId, positionId, StringComparison.Ordinal) ||
                        !string.Equals(linked.ConnectionId, conn, StringComparison.Ordinal) ||
                        !SameIdentity(id, conn, symbolId, linked.Account, linked.Symbol) ||
                        !string.Equals(linked.OrderTypeId, OrderType.Stop, StringComparison.Ordinal) ||
                        !OpenCandidate(linked.Status.ToString()) ||
                        linked.Side != (isLong ? Side.Sell : Side.Buy) ||
                        !SamePrice(linked.TriggerPrice, stop) || linked.RemainingQuantity != covered)
                        return new Result(Unknown, isLong);
                }
                else if (!string.Equals(position.StopLoss?.Id, linkedId, StringComparison.Ordinal) ||
                    !SamePrice(position.StopLoss?.TriggerPrice ?? double.NaN, stop))
                    return new Result(Unknown, isLong);

                // Keep the existing coverage result independent; only action
                // planning requires the extra, more restrictive snapshot.
                if (stopCount != 1) actionIssue = "Multiple SL orders";
                if (target != null && !targetFound) actionIssue = "TP unchecked";
                if ((SamePrice(openPrice, openPrice) && !SamePrice(position.OpenPrice, openPrice)) ||
                    !string.Equals(position.TakeProfit?.Id, targetId, StringComparison.Ordinal) ||
                    (target != null && SamePrice(targetPrice, targetPrice) &&
                        !SamePrice(position.TakeProfit?.Price ?? double.NaN, targetPrice)))
                    actionIssue = "Position changed";
                return new Result(QuantityWarning(open, covered), isLong, stop, actionIssue,
                    positionId, (int)open, openPrice, linkedId, targetId, targetPrice, stopByPositionId);
            }
            catch (Exception) { return new Result(Unknown); }
        }
    }

    internal enum PendingEntryKind { None, BuyLimit, SellLimit, BuyStop, SellStop }

    // Preview only: use a conservative quote-side boundary. Actual stop trigger,
    // fill price and broker/exchange order rules are not modeled here.
    internal static class PendingEntryRules
    {
        internal static PendingEntryKind Classify(double entry, double stop, double bid, double ask)
        {
            if (!ValidInputs(entry, stop, bid, ask) || stop == entry)
                return PendingEntryKind.None;
            if (stop < entry)
            {
                if (entry < ask) return PendingEntryKind.BuyLimit;
                if (entry > ask) return PendingEntryKind.BuyStop;
            }
            else
            {
                if (entry > bid) return PendingEntryKind.SellLimit;
                if (entry < bid) return PendingEntryKind.SellStop;
            }
            return PendingEntryKind.None;
        }

        internal static bool IsLong(PendingEntryKind kind) =>
            kind == PendingEntryKind.BuyLimit || kind == PendingEntryKind.BuyStop;

        internal static string Label(PendingEntryKind kind) => kind switch
        {
            PendingEntryKind.BuyLimit => "Buy Limit",
            PendingEntryKind.SellLimit => "Sell Limit",
            PendingEntryKind.BuyStop => "Buy Stop",
            PendingEntryKind.SellStop => "Sell Stop",
            _ => "Entry"
        };

        internal static bool ValidLines(double entry, double stop) =>
            double.IsFinite(entry) && entry > 0 && double.IsFinite(stop) && stop > 0 && entry != stop;

        private static bool ValidInputs(double entry, double stop, double bid, double ask) =>
            double.IsFinite(entry) && entry > 0 && double.IsFinite(stop) && stop > 0 &&
            double.IsFinite(bid) && bid > 0 && double.IsFinite(ask) && ask >= bid;

        // Never reclassify a captured type on a quote update. Equality/marketable
        // boundaries and a changed SL direction suppress readiness, not planning estimates.
        internal static string Validate(PendingEntryKind kind, double entry, double stop, double bid, double ask)
        {
            if (!ValidInputs(entry, stop, bid, ask)) return "Invalid Pending prices";
            if (stop == entry) return "Entry and SL must differ";
            if (kind == PendingEntryKind.None) return "Move Entry or SL";
            if (IsLong(kind) != (stop < entry)) return "SL crossed Entry | Move either line";
            switch (kind)
            {
                case PendingEntryKind.BuyLimit:
                    if (entry >= ask) return "Buy Limit: Entry crossed";
                    if (stop >= bid) return "Price at or below SL";
                    return "";
                case PendingEntryKind.SellLimit:
                    if (entry <= bid) return "Sell Limit: Entry crossed";
                    if (stop <= ask) return "Price at or above SL";
                    return "";
                case PendingEntryKind.BuyStop:
                    // A protective SL may lie between today's quote and a future
                    // buy-stop trigger. Validate it relative to Entry, not Bid.
                    return entry <= ask ? "Buy Stop: Entry crossed" : "";
                case PendingEntryKind.SellStop:
                    return entry >= bid ? "Sell Stop: Entry crossed" : "";
                default:
                    return "Move Entry or SL";
            }
        }
    }

    // Pure, local TEST rules. Nothing returned here is an order request or
    // broker acknowledgement. A real execution adapter is deliberately absent.
    // A deliberately narrow, repeatable integration experiment. No mutable
    // connection names, price/size matching, or inference of protective intent.
    // The only PlaceOrder call in the entire source is inside this class.
    internal static class SimulatorEntryTrial
    {
        private const int MaxUnverifiedAccounts = 256;
        private const int MaxFillEvents = 2048;
        private const int ObserveIterations = 80;
        private const int ObserveIntervalMs = 125;
        private static readonly object attemptGate = new object();
        private static readonly HashSet<(string connection, string account)> unresolved = new();
        private static bool inFlight;

        internal static bool IsCandidate(Account a, Symbol s)
        {
            try { return a?.Connection?.Type == ConnectionType.TradingSimulator ||
                s?.Connection?.Type == ConnectionType.TradingSimulator; }
            catch (Exception) { return false; }
        }

        // Symbol and account must resolve to the SAME actual SDK connection.
        internal static bool ExactSimulator(Account a, Symbol s)
        {
            try
            {
                if (a == null || s == null || string.IsNullOrEmpty(a.Id) ||
                    string.IsNullOrEmpty(s.Id) || string.IsNullOrEmpty(a.ConnectionId)) return false;
                Connection c = a.Connection;
                return c != null && ReferenceEquals(c, s.Connection) &&
                    c.Type == ConnectionType.TradingSimulator && c.State == ConnectionState.Connected &&
                    string.Equals(c.Id, a.ConnectionId, StringComparison.Ordinal) &&
                    string.Equals(c.Id, s.ConnectionId, StringComparison.Ordinal) &&
                    a.State == BusinessObjectState.Normal && s.State == BusinessObjectState.Normal;
            }
            catch (Exception) { return false; }
        }

        // A confirmed previous submission does not consume any lifetime quota.
        // Uncertain requests stay reserved per account; all indicator instances
        // share the single process-wide in-flight reservation.
        private static string GateIssue(Account a)
        {
            if (a == null) return "Sim state unchecked";
            lock (attemptGate)
            {
                if (inFlight) return "Sim request pending";
                if (unresolved.Contains((a.ConnectionId, a.Id))) return "Sim outcome unchecked";
                if (unresolved.Count >= MaxUnverifiedAccounts) return "Sim state unchecked";
                return "";
            }
        }

        // Exact Simulator account/contract cache snapshot. Other verified scopes
        // do not prevent an independent entry. Missing PosId is permitted ONLY
        // here, as quantity-matched, unverified protection, never as ownership.
        internal static StopCoverageProbe.Result CaptureEntryScope(Account a, Symbol s)
        {
            var unknown = new StopCoverageProbe.Result("Sim state unchecked");
            if (!ExactSimulator(a, s) || s.NettingType != NettingType.OnePosition) return unknown;
            try
            {
                var accounts = Core.Instance.Accounts;
                var positions = Core.Instance.Positions;
                var orders = Core.Instance.Orders;
                if (accounts == null || positions == null || orders == null ||
                    accounts.Length > 2048 || positions.Length > 2048 || orders.Length > 2048) return unknown;
                int matches = 0;
                foreach (Account account in accounts)
                    if (account != null && string.Equals(account.Id, a.Id, StringComparison.Ordinal) &&
                        string.Equals(account.ConnectionId, a.ConnectionId, StringComparison.Ordinal)) matches++;
                if (matches != 1) return unknown;
                Position p = null;
                foreach (Position candidate in positions)
                {
                    if (candidate == null || string.IsNullOrEmpty(candidate.ConnectionId)) return unknown;
                    if (!string.Equals(candidate.ConnectionId, a.ConnectionId, StringComparison.Ordinal)) continue;
                    if (!UsableScope(candidate)) return unknown;
                    if (!SameScope(a, s, candidate)) continue;
                    if (p != null) return new StopCoverageProbe.Result("Position ambiguous");
                    p = candidate;
                }
                int open = 0;
                Side side = Side.Buy;
                string pid = null, directStop = null, directTarget = null;
                double average = double.NaN;
                if (p != null)
                {
                    side = p.Side; pid = p.Id; average = p.OpenPrice;
                    if (string.IsNullOrEmpty(pid) || !PositiveLots(p.Quantity, side, out open) ||
                        !StopCoverageProbe.SamePrice(average, average)) return unknown;
                    Order sl = p.StopLoss, tp = p.TakeProfit;
                    if ((sl != null && (!SameScope(a, s, sl) || string.IsNullOrEmpty(sl.Id))) ||
                        (tp != null && (!SameScope(a, s, tp) || string.IsNullOrEmpty(tp.Id)))) return unknown;
                    directStop = sl?.Id; directTarget = tp?.Id;
                }
                var found = new List<StopCoverageProbe.SimOrder>();
                var ids = new HashSet<string>(StringComparer.Ordinal);
                int covered = 0, targets = 0;
                bool stopFound = false, targetFound = false, unlinked = false;
                foreach (Order o in orders)
                {
                    if (o == null || string.IsNullOrEmpty(o.ConnectionId)) return unknown;
                    if (!string.Equals(o.ConnectionId, a.ConnectionId, StringComparison.Ordinal)) continue;
                    if (!UsableScope(o)) return unknown;
                    if (!SameScope(a, s, o)) continue;
                    // No orphan orders or additional working entry orders.
                    if (p == null) return new StopCoverageProbe.Result("Working orders present");
                    bool stop = string.Equals(o.OrderTypeId, OrderType.Stop, StringComparison.Ordinal);
                    bool target = string.Equals(o.OrderTypeId, OrderType.Limit, StringComparison.Ordinal);
                    bool linked = string.Equals(o.PositionId, pid, StringComparison.Ordinal);
                    if ((!stop && !target) || o.Status != OrderStatus.Opened ||
                        o.Side != (side == Side.Buy ? Side.Sell : Side.Buy) ||
                        string.IsNullOrEmpty(o.Id) || !ids.Add(o.Id) ||
                        (!string.IsNullOrEmpty(o.PositionId) && !linked) ||
                        !PositiveLots(o.RemainingQuantity, o.Side, out int q))
                        return new StopCoverageProbe.Result("Working orders unchecked", side == Side.Buy);
                    double price = stop ? o.TriggerPrice : o.Price;
                    if (!StopCoverageProbe.SamePrice(price, price)) return unknown;
                    if (stop && string.Equals(o.Id, directStop, StringComparison.Ordinal))
                    { stopFound = true; linked = true; }
                    if (target && string.Equals(o.Id, directTarget, StringComparison.Ordinal))
                    { targetFound = true; linked = true; }
                    if (stop)
                    {
                        if (q > open - covered) return new StopCoverageProbe.Result("SL overcovered", side == Side.Buy);
                        covered += q;
                        if (!linked) unlinked = true;
                    }
                    else
                    {
                        if (q > open - targets) return new StopCoverageProbe.Result("TP qty exceeds position", side == Side.Buy);
                        targets += q;
                    }
                    found.Add(new StopCoverageProbe.SimOrder(o.Id, o.OrderTypeId, o.PositionId, q, price, linked));
                }
                if (covered != open) return new StopCoverageProbe.Result("SL undercovered", p == null ? (bool?)null : side == Side.Buy);
                if ((directStop != null && !stopFound) || (directTarget != null && !targetFound)) return unknown;
                if (!ExactSimulator(a, s) || (p != null &&
                    (!SameScope(a, s, p) || !string.Equals(p.Id, pid, StringComparison.Ordinal) ||
                    p.Side != side || !PositiveLots(p.Quantity, side, out int latest) || latest != open ||
                    !StopCoverageProbe.SamePrice(p.OpenPrice, average) ||
                    !string.Equals(p.StopLoss?.Id, directStop, StringComparison.Ordinal) ||
                    !string.Equals(p.TakeProfit?.Id, directTarget, StringComparison.Ordinal)))) return unknown;
                // Sort once for deterministic snapshot comparison across SDK enumeration orders.
                found.Sort((x, y) => string.CompareOrdinal(x.Id, y.Id));
                return new StopCoverageProbe.Result("", p == null ? (bool?)null : side == Side.Buy,
                    actionIssue: "", positionId: pid, openQuantity: open, openPrice: average,
                    stopId: directStop, targetId: directTarget, simOrders: found.ToArray(), simLinkUnchecked: unlinked);
            }
            catch (Exception) { return unknown; }
        }

        private static bool UsableScope(TradingObject item) => item.Account != null && item.Symbol != null &&
            !string.IsNullOrEmpty(item.Account.Id) && !string.IsNullOrEmpty(item.Symbol.Id) &&
            string.Equals(item.ConnectionId, item.Account.ConnectionId, StringComparison.Ordinal) &&
            string.Equals(item.ConnectionId, item.Symbol.ConnectionId, StringComparison.Ordinal);

        // An existing bracket that is already marketable can fill concurrently.
        // Never send another entry against such a known conflict.
        internal static bool WorkingPricesValid(StopCoverageProbe.Result scope, double bid, double ask)
        {
            if (scope.SimOrders == null || !double.IsFinite(bid) || !double.IsFinite(ask) ||
                bid <= 0 || ask < bid) return false;
            if (!scope.PositionLong.HasValue) return scope.SimOrders.Length == 0;
            foreach (var o in scope.SimOrders)
            {
                bool stop = string.Equals(o.Type, OrderType.Stop, StringComparison.Ordinal);
                if (scope.PositionLong.Value ? (stop ? o.Price >= bid : o.Price <= bid) :
                    (stop ? o.Price <= ask : o.Price >= ask)) return false;
            }
            return true;
        }

        private static bool Reserve(Account a, Symbol s, out (string connection, string account) key)
        {
            key = default;
            if (!ExactSimulator(a, s)) return false;
            key = (a.ConnectionId, a.Id);
            lock (attemptGate)
            {
                if (inFlight || unresolved.Count >= MaxUnverifiedAccounts ||
                    !unresolved.Add(key)) return false;
                inFlight = true;
                return true;
            }
        }

        private static void Release((string connection, string account) key, bool submitted, bool terminal)
        {
            lock (attemptGate)
            {
                // A failed preflight did not send. A verified full terminal
                // fill also permits a subsequent separately validated explicit click.
                // All other outcomes remain blocked; never send a retry.
                if (!submitted || terminal) unresolved.Remove(key);
                inFlight = false;
            }
        }

        internal static string EntryIssue(Account a, Symbol s, bool pending, bool reward,
            StopCoverageProbe.Result scope)
        {
            if (!ExactSimulator(a, s)) return "Simulator scope unchecked";
            if (s.NettingType != NettingType.OnePosition) return "Need One Position";
            if (pending) return "Sim trial: Market only";
            if (reward) return "Sim trial: TP off";
            if (scope.SimOrders == null || TestPlanRules.ScopeIssue(scope).Length != 0) return "State unchecked";
            string gate = GateIssue(a);
            if (gate.Length != 0) return gate;
            return "";
        }

        private static bool SameScope(Account a, Symbol s, TradingObject item)
        {
            return item != null && string.Equals(item.ConnectionId, a.ConnectionId, StringComparison.Ordinal) &&
                item.Account != null && item.Symbol != null &&
                string.Equals(item.Account.ConnectionId, a.ConnectionId, StringComparison.Ordinal) &&
                string.Equals(item.Account.Id, a.Id, StringComparison.Ordinal) &&
                string.Equals(item.Symbol.ConnectionId, s.ConnectionId, StringComparison.Ordinal) &&
                string.Equals(item.Symbol.Id, s.Id, StringComparison.Ordinal);
        }

        private readonly record struct Fill(string Id, string OrderId, string PositionId, Side Side,
            double Quantity, double Price);

        private readonly record struct HistoryRow(string Id, string PositionId, string TypeId, Side Side,
            OrderStatus Status, double Total, double Filled, double Average);

        private readonly record struct TradeEvidence(int Quantity, decimal Average, string PositionId,
            bool Missing, bool Conflict)
        {
            internal bool Complete(int requested) => !Missing && !Conflict && Quantity == requested;
        }

        private readonly record struct HistoryEvidence(bool Confirmed, int Quantity, decimal Average,
            string PositionId, bool OtherActivity, string Issue);

        // A sell quantity may be represented as signed or unsigned by the
        // Simulator. Never accept negative BUY quantities or fractional lots.
        private static bool PositiveLots(double raw, Side side, out int lots)
        {
            lots = 0;
            if ((side != Side.Buy && side != Side.Sell) || (raw < 0 && side != Side.Sell) ||
                !StopCoverageProbe.WholePositive(Math.Abs(raw))) return false;
            lots = (int)Math.Abs(raw);
            return true;
        }

        private static bool MergePositionId(ref string known, string value)
        {
            if (string.IsNullOrEmpty(value)) return true;
            if (string.IsNullOrEmpty(known)) { known = value; return true; }
            return string.Equals(known, value, StringComparison.Ordinal);
        }

        // Missing identifiers do not invent fills or establish a position
        // relationship. A positively contradictory record remains a conflict;
        // terminal order history can attest the order independently.
        private static TradeEvidence ReadTrades(List<Fill> fills, bool unavailable,
            string orderId, Side side, int requested)
        {
            if (unavailable || string.IsNullOrEmpty(orderId)) return new TradeEvidence(0, 0m, null, true, false);
            int quantity = 0;
            string pid = null;
            bool missing = false;
            decimal notional = 0m;
            var unique = new Dictionary<string, Fill>(StringComparer.Ordinal);
            foreach (Fill f in fills)
            {
                if (string.IsNullOrEmpty(f.OrderId)) { missing = true; continue; }
                if (!string.Equals(f.OrderId, orderId, StringComparison.Ordinal) || f.Side != side ||
                    !PositiveLots(f.Quantity, side, out int q) || !StopCoverageProbe.SamePrice(f.Price, f.Price) || f.Price >= (double)decimal.MaxValue / int.MaxValue)
                    return new TradeEvidence(quantity, 0m, pid, missing, true);
                if (string.IsNullOrEmpty(f.Id)) { missing = true; continue; }
                if (unique.TryGetValue(f.Id, out Fill previous))
                {
                    // A repeated event can enrich a previously missing PositionId.
                    // It may not change actual fill identity, side, quantity or price.
                    if (!PositiveLots(previous.Quantity, side, out int previousLots) ||
                        previousLots != q || previous.Price != f.Price ||
                        !MergePositionId(ref pid, f.PositionId))
                        return new TradeEvidence(quantity, 0m, pid, missing, true);
                    continue;
                }
                unique.Add(f.Id, f);
                if (!MergePositionId(ref pid, f.PositionId) || q > requested - quantity)
                    return new TradeEvidence(quantity, 0m, pid, missing, true);
                // Missing PositionId is not a missing/excess execution. It
                // limits position attribution only, independently of OrderId.
                quantity += q;
                notional += (decimal)f.Price * q;
            }
            return new TradeEvidence(quantity, quantity > 0 ? notional / quantity : 0m, pid, missing, false);
        }

        // Order history emits cumulative snapshots (Opened, Partial, Filled),
        // not individual executions. An exact matching Filled row must contain
        // the complete requested total and filled quantity and a valid price.
        // Out-of-order/identical history snapshots are not additional fills.
        private static HistoryEvidence ReadHistory(List<HistoryRow> rows, bool unavailable,
            string orderId, Side side, int requested)
        {
            if (unavailable || string.IsNullOrEmpty(orderId))
                return new HistoryEvidence(false, 0, 0m, null, true, "History unchecked");
            bool confirmed = false, other = false, rejected = false;
            string pid = null;
            decimal average = 0m;
            foreach (HistoryRow h in rows)
            {
                if (!string.Equals(h.Id, orderId, StringComparison.Ordinal))
                {
                    // A native unopened/working Stop is expected. Another
                    // executed order (even the SL) changes the scoped position.
                    if (!string.Equals(h.TypeId, OrderType.Stop, StringComparison.Ordinal) ||
                        h.Status == OrderStatus.Filled || h.Status == OrderStatus.PartiallyFilled ||
                        (double.IsFinite(h.Filled) && h.Filled != 0)) other = true;
                    continue;
                }
                if (h.Side != side || !string.Equals(h.TypeId, OrderType.Market, StringComparison.Ordinal))
                    return new HistoryEvidence(false, 0, 0m, null, other, "History conflict");
                // Earlier snapshots may omit quantities. They never confirm
                // a fill; only reject positively inconsistent quantities.
                if (h.Status != OrderStatus.Filled && !double.IsNaN(h.Total) && h.Total != 0 &&
                    (!PositiveLots(h.Total, side, out int earlierTotal) || earlierTotal != requested))
                    return new HistoryEvidence(false, 0, 0m, null, other, "History qty unchecked");
                if (h.Status == OrderStatus.Cancelled || h.Status == OrderStatus.Refused)
                {
                    rejected = true;
                    continue;
                }
                if (h.Status == OrderStatus.Opened || h.Status == OrderStatus.PartiallyFilled)
                {
                    if (!double.IsNaN(h.Filled) && h.Filled != 0 &&
                        (!PositiveLots(h.Filled, side, out int partial) || partial >= requested))
                        return new HistoryEvidence(false, 0, 0m, null, other, "History qty unchecked");
                    if (!MergePositionId(ref pid, h.PositionId))
                        return new HistoryEvidence(false, 0, 0m, null, other, "History conflict");
                    continue;
                }
                if (h.Status != OrderStatus.Filled)
                    return new HistoryEvidence(false, 0, 0m, null, other, "History unchecked");
                if (!PositiveLots(h.Total, side, out int total) || total != requested ||
                    !PositiveLots(h.Filled, side, out int full) || full != requested ||
                    !StopCoverageProbe.SamePrice(h.Average, h.Average) || h.Average >= (double)decimal.MaxValue)
                    return new HistoryEvidence(false, 0, 0m, null, other, "History fill unchecked");
                decimal nextAverage = (decimal)h.Average;
                if ((confirmed && Math.Abs(average - nextAverage) > 0.0000001m) ||
                    !MergePositionId(ref pid, h.PositionId))
                    return new HistoryEvidence(false, 0, 0m, null, other, "History conflict");
                average = nextAverage;
                confirmed = true;
            }
            if (rejected) return new HistoryEvidence(false, 0, 0m, null, other,
                confirmed ? "History conflict" : "History not filled");
            return new HistoryEvidence(confirmed, confirmed ? requested : 0, average, pid, other, "");
        }

        // Attach both handlers BEFORE PlaceOrder; synchronous responses can
        // arrive before its returned OrderId. Two bounded immutable buffers,
        // no history requests, network calls or trading calls from an event.
        private sealed class FillCollector : IDisposable
        {
            private readonly Account account;
            private readonly Symbol symbol;
            private readonly object gate = new object();
            private readonly List<Fill> fills = new();
            private readonly List<HistoryRow> history = new();
            private bool tradeUnavailable, historyUnavailable, closed;

            internal FillCollector(Account a, Symbol s)
            {
                account = a; symbol = s;
                Core.Instance.TradeAdded += OnTrade;
                try { Core.Instance.OrdersHistoryAdded += OnHistory; }
                catch { Core.Instance.TradeAdded -= OnTrade; throw; }
            }

            private void OnTrade(Trade t)
            {
                try
                {
                    if (!SameScope(account, symbol, t)) return;
                    var f = new Fill(t.Id, t.OrderId, t.PositionId, t.Side, t.Quantity, t.Price);
                    lock (gate)
                    {
                        if (closed || tradeUnavailable) return;
                        if (fills.Count >= MaxFillEvents) { tradeUnavailable = true; return; }
                        fills.Add(f);
                    }
                }
                catch (Exception) { lock (gate) tradeUnavailable = true; }
            }

            private void OnHistory(OrderHistory h)
            {
                try
                {
                    if (!SameScope(account, symbol, h)) return;
                    var row = new HistoryRow(h.Id, h.PositionId, h.OrderTypeId, h.Side, h.Status,
                        h.TotalQuantity, h.FilledQuantity, h.AverageFillPrice);
                    lock (gate)
                    {
                        if (closed || historyUnavailable) return;
                        if (history.Count >= MaxFillEvents) { historyUnavailable = true; return; }
                        history.Add(row);
                    }
                }
                catch (Exception) { lock (gate) historyUnavailable = true; }
            }

            internal void Snapshot(string orderId, Side side, int requested,
                out TradeEvidence trade, out HistoryEvidence order)
            {
                lock (gate)
                {
                    trade = ReadTrades(fills, tradeUnavailable, orderId, side, requested);
                    order = ReadHistory(history, historyUnavailable, orderId, side, requested);
                }
            }

            public void Dispose()
            {
                lock (gate) closed = true;
                try { Core.Instance.OrdersHistoryAdded -= OnHistory; }
                finally { Core.Instance.TradeAdded -= OnTrade; }
            }
        }

        // Separate the exact entry fill evidence from the position delta and
        // the additional native stops. Never treat missing PosId as proof of
        // ownership. Previous SL/TP orders are read-only and must be unchanged
        // for the new stop-quantity observation to be reported as matching.
        private static string Coverage(Account a, Symbol s, StopCoverageProbe.Result before,
            string positionId, Side side, int quantity, double stop, decimal average, out int legs)
        {
            legs = 0;
            var after = CaptureEntryScope(a, s);
            string issue = TestPlanRules.ScopeIssue(after);
            if (issue.Length != 0) return issue;
            if (before.SimOrders == null || after.SimOrders == null ||
                !after.PositionLong.HasValue || after.PositionLong.Value != (side == Side.Buy) ||
                before.OpenQuantity > int.MaxValue - quantity ||
                after.OpenQuantity != before.OpenQuantity + quantity ||
                (!string.IsNullOrEmpty(before.PositionId) && !string.Equals(before.PositionId, after.PositionId, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(positionId) && !string.Equals(positionId, after.PositionId, StringComparison.Ordinal)) ||
                (before.OpenQuantity == 0 && !StopCoverageProbe.SamePrice(after.OpenPrice, (double)average)))
                return "Position delta unchecked";
            int added = 0;
            bool unlinked = string.IsNullOrEmpty(positionId);
            int oldIndex = 0;
            foreach (var o in after.SimOrders)
            {
                if (oldIndex < before.SimOrders.Length &&
                    string.Equals(before.SimOrders[oldIndex].Id, o.Id, StringComparison.Ordinal))
                {
                    if (!before.SimOrders[oldIndex].Equals(o)) return "Existing orders changed";
                    oldIndex++;
                    continue;
                }
                if (!string.Equals(o.Type, OrderType.Stop, StringComparison.Ordinal) ||
                    !StopCoverageProbe.SamePrice(o.Price, stop) || o.Quantity > quantity - added)
                    return "New SL qty/price unchecked";
                added += o.Quantity; legs++;
                if (!o.Linked) unlinked = true;
            }
            if (oldIndex != before.SimOrders.Length) return "Existing orders changed";
            if (added != quantity || legs == 0) return "New SL qty unchecked";
            return unlinked ? "SL qty matched | Link unverified" : "";
        }

        // A terminal history record and a Trade collection are independent
        // evidence sources for the entry order, not proof of SL ownership.
        // Keep explicit conflicting identities/quantities fail-closed. A
        // missing TradeId/OrderId does not negate proven terminal history.
        private static string Reconcile(Account a, Symbol s, StopCoverageProbe.Result before, Side side, int quantity, double stop,
            TradeEvidence trade, HistoryEvidence order, out bool complete)
        {
            complete = false;
            string prefix;
            string pid;
            decimal average;
            if (order.Confirmed)
            {
                prefix = "Hist " + order.Quantity + "/" + quantity + " | ";
                if (order.OtherActivity) return prefix + "Other order";
                if (trade.Conflict) return prefix + "Trade conflict";
                if (trade.Quantity == quantity && Math.Abs(order.Average - trade.Average) > 0.0000001m)
                    return prefix + "Price conflict";
                pid = order.PositionId;
                if (!MergePositionId(ref pid, trade.PositionId)) return prefix + "PosId conflict";
                average = order.Average;
            }
            else
            {
                // Do not let a valid Trade snapshot override contradictory
                // or unchecked history; it is a fallback only if history is
                // still pending/absent and no other activity was seen.
                if (!string.IsNullOrEmpty(order.Issue)) return order.Issue;
                if (order.OtherActivity) return "Other order";
                if (trade.Conflict) return "Trade conflict";
                if (!trade.Complete(quantity)) return trade.Missing ? "Trade IDs unchecked" :
                    "Filled " + trade.Quantity + "/" + quantity;
                prefix = "Trade " + trade.Quantity + "/" + quantity + " | ";
                pid = trade.PositionId;
                average = trade.Average;
            }
            string coverage = Coverage(a, s, before, pid, side, quantity, stop, average, out int legs);
            if (coverage.Length != 0 && coverage != "SL qty matched | Link unverified") return prefix + coverage;
            // Unknown scoped Trade events may indicate other activity. Even
            // if the history and current SL match, do not claim full safety.
            if (trade.Missing) return prefix + "Trade IDs unchecked";
            // Prefer a terminal history snapshot when available. With only
            // Trade evidence, keep observing until the bounded window ends.
            complete = order.Confirmed;
            return prefix + (coverage.Length != 0 ? "SL qty OK | Link?" : "SL " + legs + " leg(s)");
        }

        // A terminal order is independent of SL ownership. A filled exact
        // OrderId plus no explicit contradictory fill evidence removes only
        // the unresolved-submission reservation, NOT the fresh scope checks.
        private static bool TerminalEntry(TradeEvidence trade, HistoryEvidence order, int quantity)
        {
            if (!order.Confirmed || order.Quantity != quantity ||
                !string.IsNullOrEmpty(order.Issue) || trade.Conflict ||
                (trade.Quantity == quantity && Math.Abs(order.Average - trade.Average) > 0.0000001m))
                return false;
            string pid = order.PositionId;
            return MergePositionId(ref pid, trade.PositionId);
        }

        // This is the single isolated submission boundary. Both the SDK
        // connection-type guard and exact identity are repeated immediately
        // before the call. A successful response is only a request outcome.
        internal static string Run(Account a, Symbol s, Side side, int quantity, double stop,
            StopCoverageProbe.Result before, Func<bool> finalCheck, Func<bool> sessionActive)
        {
            if (!ExactSimulator(a, s) || !sessionActive() || quantity < 1 ||
                before.SimOrders == null || TestPlanRules.ScopeIssue(before).Length != 0 ||
                (side != Side.Buy && side != Side.Sell) ||
                (before.PositionLong.HasValue && before.PositionLong.Value != (side == Side.Buy)) ||
                before.OpenQuantity > int.MaxValue - quantity ||
                !StopCoverageProbe.SamePrice(stop, stop) || s.NettingType != NettingType.OnePosition ||
                !s.IsTradingAllowed(a) || s.LotStep != 1 ||
                !StopCoverageProbe.WholePositive(s.MinLot) || quantity < s.MinLot)
                return "Sim blocked: account/symbol";
            var types = s.GetAlowedOrderTypes(OrderTypeUsage.Order);
            OrderType market = null;
            if (types == null || types.Count > 128) return "Sim blocked: Market unchecked";
            foreach (OrderType type in types)
                if (type != null && string.Equals(type.Id, OrderType.Market, StringComparison.Ordinal) &&
                    type.Behavior == OrderTypeBehavior.Market)
                { if (market != null) return "Sim blocked: Market ambiguous"; market = type; }
            if (market == null) return "Sim blocked: Market unavailable";
            var request = new PlaceOrderRequestParameters
            {
                Account = a, Symbol = s, Side = side, Quantity = quantity,
                OrderTypeId = OrderType.Market, TimeInForce = TimeInForce.GTC,
                // Native SL in the same request; never place an independent
                // stop afterwards. Let the native bracket cover its fills.
                StopLoss = SlTpHolder.CreateSL(stop, PriceMeasurement.Absolute)
            };
            if (request.StopLoss == null || request.StopLoss.PriceMeasurement != PriceMeasurement.Absolute ||
                request.StopLoss.Type != CloseOrderType.StopLoss || request.StopLoss.IsTrailing ||
                !StopCoverageProbe.SamePrice(request.StopLoss.Price, stop) ||
                market.ValidateOrderRequestParameters(request).State != ValidateState.Valid)
                return "Sim blocked: request invalid";
            if (!finalCheck() || !TestPlanRules.SameScope(before, CaptureEntryScope(a, s)) ||
                !Reserve(a, s, out var key)) return "Sim blocked: setup changed";
            bool submitted = false, terminal = false;
            try
            {
                // Attach before sending, then recheck the exact scope after
                // reserving. Failed preflight releases the unused reservation.
                using var collector = new FillCollector(a, s);
                if (!finalCheck() || !sessionActive() || !TestPlanRules.SameScope(before, CaptureEntryScope(a, s)) ||
                    !ExactSimulator(request.Account, request.Symbol) ||
                    !string.Equals(a.ConnectionId, key.connection, StringComparison.Ordinal) ||
                    !string.Equals(a.Id, key.account, StringComparison.Ordinal) ||
                    !ReferenceEquals(request.Account, a) || !ReferenceEquals(request.Symbol, s) ||
                    !string.Equals(request.ConnectionId, a.ConnectionId, StringComparison.Ordinal) ||
                    request.Quantity != quantity || request.Side != side ||
                    !string.Equals(request.OrderTypeId, OrderType.Market, StringComparison.Ordinal) ||
                    request.StopLoss == null || request.StopLoss.Type != CloseOrderType.StopLoss ||
                    request.StopLoss.PriceMeasurement != PriceMeasurement.Absolute || request.StopLoss.IsTrailing ||
                    !StopCoverageProbe.SamePrice(request.StopLoss.Price, stop) || request.TakeProfit != null)
                    return "Sim blocked: state changed";
                // Exactly one explicit request, never retry or send from an event.
                submitted = true;
                TradingOperationResult result = Core.Instance.PlaceOrder(request);
                if (result == null || result.Status != TradingOperationResultStatus.Success ||
                    string.IsNullOrEmpty(result.OrderId)) return "Sim request unverified";
                string orderId = result.OrderId;
                string state = "Fill unverified";
                for (int i = 0; i < ObserveIterations; i++)
                {
                    if (!sessionActive() || !ExactSimulator(a, s)) return "Sim: connection changed";
                    collector.Snapshot(orderId, side, quantity, out TradeEvidence trade, out HistoryEvidence order);
                    state = Reconcile(a, s, before, side, quantity, stop, trade, order, out bool complete);
                    if (complete)
                    {
                        terminal = TerminalEntry(trade, order, quantity) &&
                            sessionActive() && ExactSimulator(a, s);
                        return state;
                    }
                    Thread.Sleep(ObserveIntervalMs);
                }
                // Final observation includes events arriving during the last
                // sleep. Never infer a terminal outcome from the display text.
                if (!sessionActive() || !ExactSimulator(a, s)) return "Sim: connection changed";
                collector.Snapshot(orderId, side, quantity, out TradeEvidence lastTrade, out HistoryEvidence lastOrder);
                state = Reconcile(a, s, before, side, quantity, stop, lastTrade, lastOrder, out _);
                terminal = TerminalEntry(lastTrade, lastOrder, quantity) &&
                    sessionActive() && ExactSimulator(a, s);
                return "Sim: " + state;
            }
            catch
            {
                terminal = false;
                throw;
            }
            finally { Release(key, submitted, terminal); }
        }
    }

    internal enum TestAction { None, Execute }

    internal static class TestPlanRules
    {
        internal const long RepeatGuardMs = 750;

        internal static string ScopeIssue(StopCoverageProbe.Result state)
        {
            if (!string.IsNullOrEmpty(state.Warning)) return state.Warning;
            // A default/unread struct is not a valid empty scope.
            return state.ActionIssue ?? "State unchecked";
        }

        internal static bool SameScope(StopCoverageProbe.Result a, StopCoverageProbe.Result b)
        {
            return ScopeIssue(a).Length == 0 && ScopeIssue(b).Length == 0 &&
                SameOrders(a.SimOrders, b.SimOrders) && a.SimLinkUnchecked == b.SimLinkUnchecked &&
                a.PositionLong == b.PositionLong && a.OpenQuantity == b.OpenQuantity &&
                a.StopByPositionId == b.StopByPositionId &&
                string.Equals(a.PositionId, b.PositionId, StringComparison.Ordinal) &&
                string.Equals(a.StopId, b.StopId, StringComparison.Ordinal) &&
                string.Equals(a.TargetId, b.TargetId, StringComparison.Ordinal) &&
                a.OpenPrice.Equals(b.OpenPrice) && a.StopPrice.Equals(b.StopPrice) &&
                a.TargetPrice.Equals(b.TargetPrice);
        }

        internal static bool SameOrders(StopCoverageProbe.SimOrder[] a, StopCoverageProbe.SimOrder[] b)
        {
            if (a == null || b == null) return a == b;
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!a[i].Equals(b[i])) return false;
            return true;
        }

        internal static string EntryScope(StopCoverageProbe.Result state, bool isLong, double stop)
        {
            string issue = ScopeIssue(state);
            if (issue.Length != 0) return issue;
            if (state.PositionLong.HasValue)
            {
                if (state.PositionLong.Value != isLong) return "Opposite position";
                // SIM: independent new SL, existing native orders untouched.
                // Outside SIM preserve strict preview coverage rules.
                if (state.SimOrders != null) return "";
                if (state.StopByPositionId) return StopCoverageProbe.Unlinked;
                if (!StopCoverageProbe.SamePrice(state.StopPrice, stop)) return "SL differs from live";
            }
            return "";
        }

        internal static bool CanRepeat(bool hasAccepted, long last, long now) =>
            !hasAccepted || (now >= last && now - last >= RepeatGuardMs);

        internal static bool TickAligned(double price, decimal tick)
        {
            if (!double.IsFinite(price) || price <= 0 || tick <= 0) return false;
            try { return (decimal)price % tick == 0m; }
            catch (OverflowException) { return false; }
        }

        internal static bool TryEntryGeometry(bool pending, PendingEntryKind kind,
            double plannedEntry, double stop, double bid, double ask,
            out bool isLong, out decimal entry)
        {
            isLong = false;
            entry = 0m;
            if (!double.IsFinite(bid) || !double.IsFinite(ask) || bid <= 0 || ask < bid ||
                !double.IsFinite(stop) || stop <= 0) return false;
            try
            {
                if (pending)
                {
                    if (PendingEntryRules.Validate(kind, plannedEntry, stop, bid, ask).Length != 0)
                        return false;
                    isLong = PendingEntryRules.IsLong(kind);
                    entry = (decimal)plannedEntry;
                }
                else if (stop < bid)
                {
                    isLong = true;
                    entry = (decimal)ask;
                }
                else if (stop > ask)
                {
                    entry = (decimal)bid;
                }
                else return false;
                return entry > 0m;
            }
            catch (OverflowException) { return false; }
        }

    }

    // A single Level1 event supplies both prices and its timestamp. Receipt
    // age is measured on a monotonic clock; it is not exchange/data latency.
    internal readonly struct QuoteSnapshot
    {
        internal readonly double Bid, Ask;
        internal readonly DateTime SourceTime;
        internal readonly long ReceivedAt;

        internal QuoteSnapshot(double bid, double ask, DateTime sourceTime, long receivedAt)
        {
            Bid = bid;
            Ask = ask;
            SourceTime = sourceTime;
            ReceivedAt = receivedAt;
        }

        // Preserve the five-second prototype guard. An unzoned/missing source
        // time is NOT verified; a recently received valid pair may still be
        // shown as an explicitly unchecked preview, never as ready to trade.
        internal const long AgeLimitMs = 5000;

        internal bool CanEstimate(long now, DateTime utcNow, out string issue)
        {
            long receiptAge = now - ReceivedAt;
            if (receiptAge < 0 || receiptAge > AgeLimitMs)
            {
                issue = "Waiting for fresh quotes";
                return false;
            }
            if (!double.IsFinite(Bid) || !double.IsFinite(Ask) || Bid <= 0 || Ask < Bid)
            {
                issue = "Invalid Bid / Ask";
                return false;
            }
            if (SourceTime.Kind == DateTimeKind.Unspecified || SourceTime == DateTime.MinValue)
            {
                issue = "Quote time unverified";
                return true; // numeric preview ONLY
            }
            TimeSpan age = utcNow - SourceTime.ToUniversalTime();
            if (age < TimeSpan.Zero || age.TotalMilliseconds > AgeLimitMs)
            {
                issue = "Waiting for fresh quotes";
                return false;
            }
            issue = "";
            return true;
        }

        // A temporary bound for this no-orders TEST prototype only. It is
        // NOT a measured clock offset, latency correction, or live threshold.
        internal const long TestFutureToleranceMs = 1000;

        internal bool CanTestEstimate(long now, DateTime utcNow, out string issue,
            out bool testClockTolerance)
        {
            testClockTolerance = false;
            // Keep the ordinary strict decision and all its original issues.
            if (CanEstimate(now, utcNow, out issue)) return true;
            if (issue != "Waiting for fresh quotes") return false;

            // Isolate only the bounded source-future case. Never tolerate a
            // stale receipt, old source, invalid pair or unknown time kind.
            long receiptAge = now - ReceivedAt;
            if (receiptAge < 0 || receiptAge > AgeLimitMs ||
                !double.IsFinite(Bid) || !double.IsFinite(Ask) || Bid <= 0 || Ask < Bid ||
                SourceTime.Kind == DateTimeKind.Unspecified || SourceTime == DateTime.MinValue)
                return false;

            double sourceAge = (utcNow - SourceTime.ToUniversalTime()).TotalMilliseconds;
            if (sourceAge >= 0 || sourceAge < -TestFutureToleranceMs) return false;

            testClockTolerance = true;
            issue = "";
            return true;
        }

        // Format only an issue already produced by the strict guard, on an
        // explicit TEST Execute click. The same snapshot and clocks are used;
        // these ages are NOT a measured network/exchange latency.
        internal string DescribeIssue(long now, DateTime utcNow, string issue)
        {
            long receiptAge = now - ReceivedAt;
            if (issue == "Waiting for fresh quotes")
            {
                if (receiptAge < 0) return "Rx clock invalid";
                if (receiptAge > AgeLimitMs) return "Rx old " + DiagnosticAge(receiptAge);
                // The strict guard has already passed receipt age, valid
                // Bid/Ask and known source time in this branch.
                double sourceAge = (utcNow - SourceTime.ToUniversalTime()).TotalMilliseconds;
                return (sourceAge < 0 ? "Src future " : "Src old ") +
                    DiagnosticAge(Math.Abs(sourceAge)) + " | Rx " + DiagnosticAge(receiptAge);
            }
            if (issue == "Quote time unverified")
            {
                string reason = SourceTime == DateTime.MinValue ? "No src time" : "Src unzoned";
                return reason + " | Rx " + DiagnosticAge(receiptAge);
            }
            return issue;
        }

        private static string DiagnosticAge(double milliseconds) =>
            milliseconds < 100000d
                ? Math.Ceiling(milliseconds).ToString("0", CultureInfo.InvariantCulture) + "ms"
                : Math.Ceiling(milliseconds / 1000d).ToString("0", CultureInfo.InvariantCulture) + "s";

        // Preview only: an aged pair is still useful for recalculating the
        // CURRENT SL/TP geometry. Retain the strict freshness issue, never
        // pretend that the last prices represent a current executable quote.
        internal bool CanPreview(long now, DateTime utcNow, out string issue)
        {
            if (CanEstimate(now, utcNow, out issue)) return true;
            return issue == "Waiting for fresh quotes" &&
                now >= ReceivedAt &&
                double.IsFinite(Bid) && double.IsFinite(Ask) && Bid > 0 && Ask >= Bid;
        }

        internal bool OlderThan(QuoteSnapshot previous)
        {
            if (ReceivedAt < previous.ReceivedAt) return true;
            return SourceTime.Kind != DateTimeKind.Unspecified &&
                previous.SourceTime.Kind != DateTimeKind.Unspecified &&
                SourceTime != DateTime.MinValue && previous.SourceTime != DateTime.MinValue &&
                SourceTime.ToUniversalTime() < previous.SourceTime.ToUniversalTime();
        }
    }

    // One bounded, synchronized slot per subscribed Symbol. The quote
    // callback does not take the UI lock, call chart APIs, or allocate a queue.
    internal sealed class QuoteFeed : IDisposable
    {
        private readonly Symbol symbol;
        private readonly object gate = new object();
        private QuoteSnapshot latest;
        private bool hasQuote, closed;

        internal QuoteFeed(Symbol symbol)
        {
            this.symbol = symbol;
            symbol.NewQuote += OnQuote;
        }

        private void OnQuote(Symbol sender, Quote quote)
        {
            if (!ReferenceEquals(sender, symbol) || quote == null) return;
            long receivedAt = Environment.TickCount64;
            var next = new QuoteSnapshot(quote.Bid, quote.Ask, quote.Time, receivedAt);
            lock (gate)
            {
                if (closed) return;
                if (hasQuote && next.OlderThan(latest)) return;
                latest = next;
                hasQuote = true;
            }
        }

        // Preserve the strict reader. Only the exact Trading Simulator trial
        // may use the approved TEST tolerance for submission; never Live.
        internal bool TryRead(out double bid, out double ask, out string issue) =>
            TryReadCore(false, out bid, out ask, out issue, out _);

        internal bool TryReadPreview(out double bid, out double ask, out string issue) =>
            TryReadCore(true, out bid, out ask, out issue, out _);

        internal bool TryReadDiagnostic(out double bid, out double ask, out string issue) =>
            TryReadCore(false, out bid, out ask, out issue, out _, true);

        internal bool TryReadTest(out double bid, out double ask, out string issue,
            out bool testClockTolerance, bool diagnostic = false) =>
            TryReadCore(false, out bid, out ask, out issue, out testClockTolerance, diagnostic, true);

        internal bool TryReadTestPreview(out double bid, out double ask, out string issue,
            out bool testClockTolerance) =>
            TryReadCore(true, out bid, out ask, out issue, out testClockTolerance, false, true);

        private bool TryReadCore(bool previewOnly, out double bid, out double ask, out string issue,
            out bool testClockTolerance, bool diagnostic = false, bool testOnly = false)
        {
            testClockTolerance = false;
            bid = ask = double.NaN;
            if (symbol.Connection == null || symbol.Connection.State != ConnectionState.Connected)
            {
                // Require a new observed quote after an observed disconnect.
                lock (gate) { hasQuote = false; }
                issue = diagnostic ? "Quote disconnected" : "Waiting for connected quotes";
                return false;
            }
            QuoteSnapshot snapshot;
            lock (gate)
            {
                if (closed || !hasQuote)
                {
                    issue = diagnostic ? (closed ? "Quote slot closed" : "No quote observed") :
                        "Waiting for first quote";
                    return false;
                }
                snapshot = latest;
            }
            long now = Environment.TickCount64;
            DateTime utcNow = DateTime.UtcNow;
            bool usable;
            if (testOnly)
            {
                usable = snapshot.CanTestEstimate(now, utcNow, out issue, out testClockTolerance);
                // Only the Market numeric preview may fall back to an
                // unchecked pair; its nonempty issue prevents a TEST plan.
                if (!usable && previewOnly) usable = snapshot.CanPreview(now, utcNow, out issue);
            }
            else
            {
                usable = previewOnly
                    ? snapshot.CanPreview(now, utcNow, out issue)
                    : snapshot.CanEstimate(now, utcNow, out issue);
            }
            // Diagnostics change only the text, never usability.
            if (diagnostic && issue.Length != 0)
                issue = snapshot.DescribeIssue(now, utcNow, issue);
            if (!usable) return false;
            bid = snapshot.Bid;
            ask = snapshot.Ask;
            return true;
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (closed) return;
                closed = true;
                hasQuote = false;
            }
            // Never unsubscribe while holding the callback's lock.
            symbol.NewQuote -= OnQuote;
        }
    }

    // Display-only stability. Invalidity is signaled immediately, even when
    // short-lived detailed reasons alternate. Reveal a specific reason (or
    // recovery) only after it stays unchanged for the hold interval.
    // No timer, polling, delayed risk validation or cached ready state.
    internal sealed class QuoteStatusDisplay
    {
        private const long DetailHoldMs = 1500;
        private string candidate;
        private long since;
        private bool unavailable;

        internal void Reset()
        {
            candidate = null;
            since = 0;
            unavailable = false;
        }

        // issue == null: another, directly actionable status; "" : valid quote
        // and order geometry. A non-empty issue means the setup is not ready.
        internal string Update(string normalStatus, string issue, bool pending, long now)
        {
            if (issue == null)
            {
                Reset();
                return normalStatus;
            }

            string notReady = pending ? "Pending not ready" : "Market not ready";
            if (issue.Length != 0) unavailable = true;
            if (!unavailable) return normalStatus;

            if (!string.Equals(candidate, issue, StringComparison.Ordinal))
            {
                candidate = issue;
                since = now;
            }
            if (now - since < DetailHoldMs) return notReady;
            if (issue.Length != 0) return issue;

            Reset();
            return normalStatus;
        }
    }

    // Native, borderless edit control visually aligned with the Risk cell.
    // The small modeless window has the chart's verified native owner; it
    // cannot sit behind that owner. No global keyboard hooks or host subclassing.
    // Its message pump is isolated from chart rendering.
    internal sealed class RiskInputDialog
    {
        private const int EditId = 101;
        private const uint WM_INITDIALOG = 0x0110, WM_ACTIVATE = 0x0006,
            WM_CLOSE = 0x0010, WM_DESTROY = 0x0002, WM_KEYDOWN = 0x0100,
            WM_CTLCOLOREDIT = 0x0133, WM_CTLCOLORDLG = 0x0136,
            WM_SETFONT = 0x0030, EM_SETSEL = 0x00B1, EM_LIMITTEXT = 0x00C5,
            CancelMessage = 0x8514;
        private readonly decimal? initial;
        private readonly IntPtr owner;
        private readonly Rectangle screenBounds;
        private readonly NativeRect ownerBounds;
        private readonly IntPtr dpiContext;
        private readonly uint textColor, backgroundColor;
        private readonly Action<RiskInputDialog, decimal?, bool> completed;
        private readonly Action<RiskInputDialog> invalid;
        private int cancelled;
        private IntPtr dialogWindow, editWindow, brush, editFont;
        private decimal? result;
        private bool failed, ready;

        private RiskInputDialog(decimal? initial, IntPtr owner, Rectangle screenBounds,
            NativeRect ownerBounds, IntPtr dpiContext, Color text, Color background,
            Action<RiskInputDialog, decimal?, bool> completed, Action<RiskInputDialog> invalid)
        {
            this.initial = initial;
            this.owner = owner;
            this.screenBounds = screenBounds;
            this.ownerBounds = ownerBounds;
            this.dpiContext = dpiContext;
            textColor = ToColorRef(text);
            backgroundColor = ToColorRef(background);
            this.completed = completed;
            this.invalid = invalid;
        }

        // Must be called during the user's chart click, with the same coordinate
        // origin used for hit testing. Reject any owner outside this process.
        internal static RiskInputDialog TryCreate(decimal? initial, Point chartClick,
            Rectangle field, Color text, Color background,
            Action<RiskInputDialog, decimal?, bool> completed, Action<RiskInputDialog> invalid)
        {
            try
            {
                if (!OperatingSystem.IsWindows() || !field.Contains(chartClick) || !GetCursorPos(out NativePoint cursor))
                    return null;
                IntPtr owner = GetAncestor(WindowFromPoint(cursor), 2); // GA_ROOT
                if (owner == IntPtr.Zero || !IsWindow(owner) ||
                    GetWindowThreadProcessId(owner, out uint pid) == 0 ||
                    pid != (uint)Environment.ProcessId ||
                    !GetWindowRect(owner, out NativeRect ownerBounds)) return null;

                var bounds = new Rectangle(cursor.X - (chartClick.X - field.Left),
                    cursor.Y - (chartClick.Y - field.Top), field.Width, field.Height);
                if (bounds.Width < 30 || bounds.Height < 18 || bounds.Left < ownerBounds.Left ||
                    bounds.Top < ownerBounds.Top || bounds.Right > ownerBounds.Right || bounds.Bottom > ownerBounds.Bottom)
                    return null;

                var center = new NativePoint { X = bounds.Left + bounds.Width / 2, Y = bounds.Top + bounds.Height / 2 };
                if (GetAncestor(WindowFromPoint(center), 2) != owner) return null;
                return new RiskInputDialog(initial, owner, bounds, ownerBounds,
                    GetThreadDpiAwarenessContext(), text, background, completed, invalid);
            }
            catch (Exception) { return null; }
        }

        internal bool OwnerUnchanged()
        {
            // Called only during editor lifetime, on chart UI thread.
            return IsWindow(owner) && GetWindowRect(owner, out NativeRect now) &&
                now.Left == ownerBounds.Left && now.Top == ownerBounds.Top &&
                now.Right == ownerBounds.Right && now.Bottom == ownerBounds.Bottom;
        }

        internal void Start()
        {
            var thread = new Thread(Run) { IsBackground = true, Name = "QMM inline risk" };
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
            IntPtr previousDpi = IntPtr.Zero;
            DialogProcedure procedure = ProcessMessage;
            try
            {
                if (Volatile.Read(ref cancelled) != 0) return;
                if (dpiContext != IntPtr.Zero) previousDpi = SetThreadDpiAwarenessContext(dpiContext);
                if (!OwnerUnchanged() || GetAncestor(GetForegroundWindow(), 2) != owner)
                {
                    failed = true;
                    return;
                }

                brush = CreateSolidBrush(backgroundColor);
                editFont = CreateFontW(-Math.Max(12, screenBounds.Height / 2), 0, 0, 0, 400,
                    0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
                if (brush == IntPtr.Zero || editFont == IntPtr.Zero)
                {
                    failed = true;
                    return;
                }

                byte[] template = BuildTemplate();
                pin = GCHandle.Alloc(template, GCHandleType.Pinned);
                IntPtr hwnd = CreateDialogIndirectParamW(GetModuleHandleW(null),
                    pin.AddrOfPinnedObject(), owner, procedure, IntPtr.Zero);
                if (hwnd == IntPtr.Zero || editWindow == IntPtr.Zero)
                {
                    failed = true;
                    return;
                }
                if (Volatile.Read(ref cancelled) != 0) return;

                // Position exactly over the cell; no title bar and no taskbar entry.
                // The modeless owned window does not disable the chart.
                if (!SetWindowPos(hwnd, IntPtr.Zero, screenBounds.X, screenBounds.Y,
                    screenBounds.Width, screenBounds.Height, 0x0014))  // NOZORDER | NOACTIVATE
                {
                    failed = true;
                    return;
                }
                if (!GetClientRect(hwnd, out NativeRect client))
                {
                    failed = true;
                    return;
                }

                int w = client.Right - client.Left, h = client.Bottom - client.Top;
                int editHeight = Math.Min(h - 2, Math.Max(16, screenBounds.Height / 2 + 5));
                if (w < 20 || editHeight < 10 ||
                    !MoveWindow(editWindow, 3, (h - editHeight) / 2, w - 6, editHeight, true))
                {
                    failed = true;
                    return;
                }

                ShowWindow(hwnd, 5); // SW_SHOW
                SetForegroundWindow(hwnd);
                SetFocus(editWindow);
                SendMessageW(editWindow, EM_SETSEL, IntPtr.Zero, new IntPtr(-1));

                // Fail closed rather than let the user type into the chart.
                if (GetForegroundWindow() != hwnd || GetFocus() != editWindow)
                {
                    failed = true;
                    return;
                }
                ready = true;

                int messageResult;
                while ((messageResult = GetMessageW(out NativeMessage message, IntPtr.Zero, 0, 0)) > 0)
                {
                    if (message.Message == WM_KEYDOWN &&
                        (message.Window == editWindow || message.Window == hwnd))
                    {
                        long key = message.WParam.ToInt64();
                        if (key == 13) // Enter commits only a validated value.
                        {
                            if (Volatile.Read(ref cancelled) == 0 &&
                                GetForegroundWindow() == hwnd && GetFocus() == editWindow)
                            {
                                if (TryReadValue(hwnd, out decimal amount))
                                {
                                    // Destruction may deactivate the window; do not
                                    // interpret that successful commit as an outside click.
                                    ready = false;
                                    result = amount;
                                    DestroyWindow(hwnd);
                                    break;
                                }
                                invalid(this);
                                SendMessageW(editWindow, EM_SETSEL, IntPtr.Zero, new IntPtr(-1));
                            }
                            else
                            {
                                result = null;
                                DestroyWindow(hwnd);
                                break;
                            }
                            continue;
                        }
                        if (key == 27 || key == 9) // Escape/Tab cancel the uncommitted draft.
                        {
                            ready = false;
                            DestroyWindow(hwnd);
                            break;
                        }
                    }
                    if (!IsDialogMessageW(hwnd, ref message))
                    {
                        TranslateMessage(ref message);
                        DispatchMessageW(ref message);
                    }
                }
                if (messageResult < 0) failed = true;
            }
            catch (Exception)
            {
                failed = true;
                result = null;
            }
            finally
            {
                // DestroyWindow is called only on the owning editor thread.
                ready = false;
                IntPtr hwnd = Interlocked.CompareExchange(ref dialogWindow, IntPtr.Zero, IntPtr.Zero);
                if (hwnd != IntPtr.Zero && IsWindow(hwnd)) DestroyWindow(hwnd);
                Interlocked.Exchange(ref dialogWindow, IntPtr.Zero);
                if (editFont != IntPtr.Zero) DeleteObject(editFont);
                if (brush != IntPtr.Zero) DeleteObject(brush);
                if (pin.IsAllocated) pin.Free();
                if (previousDpi != IntPtr.Zero) SetThreadDpiAwarenessContext(previousDpi);
                GC.KeepAlive(procedure);
                if (Volatile.Read(ref cancelled) != 0 || failed) result = null;
                completed(this, result, failed);
            }
        }

        private bool TryReadValue(IntPtr hwnd, out decimal amount)
        {
            var buffer = new StringBuilder(64);
            GetDlgItemTextW(hwnd, EditId, buffer, buffer.Capacity);
            const NumberStyles style = NumberStyles.AllowDecimalPoint |
                NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite;
            string value = buffer.ToString();
            bool parsed = decimal.TryParse(value, style, CultureInfo.CurrentCulture, out amount) ||
                decimal.TryParse(value, style, CultureInfo.InvariantCulture, out amount);
            return parsed && amount > 0 && decimal.Round(amount, 2) == amount;
        }

        private IntPtr ProcessMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (message == WM_INITDIALOG)
                {
                    Interlocked.Exchange(ref dialogWindow, hwnd);
                    editWindow = GetDlgItem(hwnd, EditId);
                    SetDlgItemTextW(hwnd, EditId,
                        initial?.ToString("0.##", CultureInfo.CurrentCulture) ?? "");
                    SendMessageW(editWindow, EM_LIMITTEXT, new IntPtr(18), IntPtr.Zero);
                    SendMessageW(editWindow, WM_SETFONT, editFont, new IntPtr(1));
                    return new IntPtr(1);
                }
                if (message == WM_CTLCOLOREDIT || message == WM_CTLCOLORDLG)
                {
                    SetTextColor(wParam, textColor);
                    SetBkColor(wParam, backgroundColor);
                    return brush;
                }
                if (message == WM_ACTIVATE && ready && (wParam.ToInt64() & 0xffff) == 0)
                {
                    // Click elsewhere: discard, and never leave a hidden editor.
                    Cancel();
                    return IntPtr.Zero;
                }
                if (message == WM_CLOSE || (message == CancelMessage && Volatile.Read(ref cancelled) != 0))
                {
                    ready = false;
                    DestroyWindow(hwnd);
                    return new IntPtr(1);
                }
                if (message == WM_DESTROY)
                {
                    Interlocked.Exchange(ref dialogWindow, IntPtr.Zero);
                    ready = false;
                    PostQuitMessage(0);
                }
                return IntPtr.Zero;
            }
            catch (Exception)
            {
                failed = true;
                result = null;
                Cancel();
                return new IntPtr(1);
            }
        }

        private static uint ToColorRef(Color color) => (uint)(color.R | (color.G << 8) | (color.B << 16));

        // Standard modeless tool-window template, with one EDIT child.
        // SetWindowPos sizes the popup in screen pixels after creation.
        private static byte[] BuildTemplate()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.Unicode, true);
            writer.Write(0x80800040u);  // WS_POPUP | WS_BORDER | DS_SETFONT
            writer.Write(0x00000080u);  // WS_EX_TOOLWINDOW (no separate taskbar button)
            writer.Write((ushort)1);
            writer.Write((short)0); writer.Write((short)0);
            writer.Write((short)70); writer.Write((short)16);
            writer.Write((ushort)0); writer.Write((ushort)0);
            WriteText(writer, "");
            writer.Write((ushort)9); WriteText(writer, "Segoe UI");
            while ((writer.BaseStream.Position & 3) != 0) writer.Write((byte)0);
            writer.Write(0x50010082u);  // WS_CHILD | WS_VISIBLE | WS_TABSTOP | ES_AUTOHSCROLL | ES_RIGHT
            writer.Write(0u);
            writer.Write((short)0); writer.Write((short)0);
            writer.Write((short)70); writer.Write((short)16);
            writer.Write((ushort)EditId); writer.Write((ushort)0xffff); writer.Write((ushort)0x81);
            WriteText(writer, ""); writer.Write((ushort)0);
            return stream.ToArray();
        }

        private static void WriteText(BinaryWriter writer, string value)
        {
            foreach (char c in value) writer.Write((ushort)c);
            writer.Write((ushort)0);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMessage
        {
            public IntPtr Window;
            public uint Message;
            public IntPtr WParam, LParam;
            public uint Time;
            public NativePoint Point;
            public uint Private;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr DialogProcedure(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr CreateDialogIndirectParamW(IntPtr instance, IntPtr template, IntPtr owner,
            DialogProcedure callback, IntPtr parameter);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW(string module);
        [DllImport("user32.dll")]
        private static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint point);
        [DllImport("user32.dll")]
        private static extern IntPtr WindowFromPoint(NativePoint point);
        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out NativeRect rectangle);
        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr window, out NativeRect rectangle);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")]
        private static extern IntPtr GetFocus();
        [DllImport("user32.dll")]
        private static extern IntPtr GetThreadDpiAwarenessContext();
        [DllImport("user32.dll")]
        private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);
        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")]
        private static extern bool MoveWindow(IntPtr window, int x, int y, int width, int height, bool repaint);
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
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int GetMessageW(out NativeMessage message, IntPtr window, uint min, uint max);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern bool IsDialogMessageW(IntPtr dialog, ref NativeMessage message);
        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref NativeMessage message);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern IntPtr DispatchMessageW(ref NativeMessage message);
        [DllImport("user32.dll")]
        private static extern void PostQuitMessage(int exitCode);
        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateSolidBrush(uint color);
        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")]
        private static extern uint SetTextColor(IntPtr dc, uint color);
        [DllImport("gdi32.dll")]
        private static extern uint SetBkColor(IntPtr dc, uint color);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation,
            int weight, uint italic, uint underline, uint strikeout, uint charSet, uint outputPrecision,
            uint clipPrecision, uint quality, uint pitchAndFamily, string faceName);
    }

    public sealed class QuantowerMoneyManagement : Indicator
    {
        // New field names and sort indexes deliberately avoid inheriting the
        // old single commission input (which may contain a test-only zero).
        [InputParameter("Tradeify MYM / MNQ round-trip commission (USD)", 10)]
        public string TradeifyMicroCommission = "1.82";

        [InputParameter("Tradeify YM / NQ round-trip commission (USD)", 11)]
        public string TradeifyMiniCommission = "5.76";

        [InputParameter("Initial slippage per execution (ticks)", 2)]
        public string SlippageTicks = "";

        [InputParameter("Stop line color", 3)]
        public Color StopColor = Color.FromArgb(210, 135, 125);

        [InputParameter("Text color", 4)]
        public Color TextColor = Color.FromArgb(227, 233, 239);

        [InputParameter("Panel color", 5)]
        public Color PanelColor = Color.FromArgb(31, 44, 54);

        [InputParameter("Pending entry line color", 6)]
        public Color EntryColor = Color.FromArgb(123, 170, 207);

        [InputParameter("Reward line color", 7)]
        public Color RewardColor = Color.FromArgb(120, 185, 164);

        [InputParameter("Account (preview / SIM trial)", 8)]
        public Account ReadOnlyAccount;

        // Independent, low-frequency preview diagnostic. A cache entry cannot
        // survive a symbol/account edit or a visible connection failure.
        // Avoid scans during mouse drags and never force chart repaints.
        private const long CoverageSampleMs = 1000;
        private Account coverageAccount;
        private Symbol coverageSymbol;
        private long coverageReadAt;
        private bool coverageRead;
        private StopCoverageProbe.Result coverageResult;

        private void ResetCoverage()
        {
            coverageAccount = null;
            coverageSymbol = null;
            coverageRead = false;
            coverageReadAt = 0;
            coverageResult = default;
        }

        private string CoverageWarning(bool? proposedLong, long now)
        {
            Account selected = ReadOnlyAccount;
            Symbol symbol = Symbol;
            if (!ReferenceEquals(coverageAccount, selected) ||
                !ReferenceEquals(coverageSymbol, symbol))
            {
                ResetCoverage();
                coverageAccount = selected;
                coverageSymbol = symbol;
            }
            if (selected == null) return StopCoverageProbe.NoAccount;
            try
            {
                if (symbol?.Connection == null ||
                    symbol.Connection.State != ConnectionState.Connected)
                {
                    coverageRead = false;
                    return StopCoverageProbe.Unknown;
                }
            }
            catch (Exception)
            {
                coverageRead = false;
                return StopCoverageProbe.Unknown;
            }
            if (!coverageRead || now < coverageReadAt || now - coverageReadAt >= CoverageSampleMs)
            {
                if (drag != DragTarget.None) return StopCoverageProbe.Unknown;
                coverageResult = StopCoverageProbe.Capture(selected, symbol);
                coverageReadAt = now;
                coverageRead = true;
            }
            return StopCoverageProbe.PreviewWarning(coverageResult, proposedLong, stopPrice);
        }

        // Actions use the existing bounded coverage scan. The painted state
        // is a hint, never a permission to issue an order.
        private readonly record struct TestSetup(Account Account, Symbol Symbol, bool Pending,
            PendingEntryKind Kind, decimal? Budget, double Stop, double Entry,
            bool Reward, double Target, string MicroFee, string MiniFee, string Slip);

        private Rectangle executeButton;
        private bool simTrialPending;
        private long simTrialGeneration;
        private Account simTrialAccount;
        private Symbol simTrialSymbol;
        private string simTrialFeedback = "";
        private TestSetup testDrawSetup, testPressSetup;
        private bool testDrawn, testHasAccepted;
        private long testAcceptedAt;
        // An owned TEST left-click may have no eligible action (blocked or
        // cancelled). Keep consuming that gesture until the left release.
        private bool testClickOwned;
        private TestAction testPressed;
        private Rectangle testPressBounds;
        private StopCoverageProbe.Result testDrawScope, testPressScope;
        private bool? testDrawLong, testPressLong;
        private string testExecuteIssue = "State unchecked", testFeedback = "";
        private int testDrawQuantity, testPressQuantity;

        private TestSetup CurrentTestSetup() => new TestSetup(ReadOnlyAccount, Symbol, pendingMode,
            pendingKind, riskBudget, stopPrice, entryPrice, rewardEnabled, rewardPrice,
            TradeifyMicroCommission, TradeifyMiniCommission, SlippageTicks);

        private static bool SameSetup(TestSetup a, TestSetup b) =>
            ReferenceEquals(a.Account, b.Account) && ReferenceEquals(a.Symbol, b.Symbol) && a.Equals(b);

        private void ResetTestActions()
        {
            simTrialGeneration++;
            simTrialPending = false;
            simTrialAccount = null; simTrialSymbol = null; simTrialFeedback = "";
            testDrawn = testHasAccepted = false;
            testAcceptedAt = 0;
            testClickOwned = false;
            testPressed = TestAction.None;
            testPressBounds = Rectangle.Empty;
            testDrawSetup = testPressSetup = default;
            testDrawScope = testPressScope = default;
            testDrawLong = testPressLong = null;
            testDrawQuantity = testPressQuantity = 0;
            testFeedback = "";
            ClearTestHitTargets();
        }

        private void ClearTestHitTargets()
        {
            executeButton = Rectangle.Empty;
            testExecuteIssue = "State unchecked";
        }

        private Rectangle TestBounds(TestAction action) => action switch
        {
            TestAction.Execute => executeButton,
            _ => Rectangle.Empty
        };

        private string TestIssue(TestAction action) => action switch
        {
            TestAction.Execute => testExecuteIssue,
            _ => "State unchecked"
        };

        private static bool DollarAccount(Account account)
        {
            try
            {
                return account != null && string.Equals(account.AccountCurrency?.IsoCode,
                    "USD", StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        private static bool TickMetadata(Symbol s, double price, decimal tick)
        {
            if (!TestPlanRules.TickAligned(price, tick)) return false;
            double actual = s.GetTickSize(price);
            return double.IsFinite(actual) && Math.Abs(actual - (double)tick) <= 0.0000001;
        }

        // Raw preview hints are collected BEFORE any quote-status smoothing.
        // Account and stop details are captured at most once
        // per existing coverage interval, not once per tick.
        private void UpdateTestButtons(bool rawEntryReady, bool? proposedLong, int displayedQuantity, long now)
        {
            TestSetup setup = CurrentTestSetup();
            if (testDrawn && (!SameSetup(setup, testDrawSetup) ||
                (testFeedback.StartsWith("Test: ", StringComparison.Ordinal) &&
                    !TestPlanRules.SameScope(testDrawScope, coverageResult)))) testFeedback = "";
            testDrawSetup = setup;
            testDrawn = true;
            testDrawLong = proposedLong;
            testDrawQuantity = displayedQuantity;
            testDrawScope = coverageResult;
            string common = "";
            try
            {
                if (riskDialog != null || drag != DragTarget.None) common = "Finish editing";
                else if (setup.Account == null) common = "Select account";
                else if (!coverageRead || !ReferenceEquals(coverageAccount, setup.Account) ||
                    !ReferenceEquals(coverageSymbol, setup.Symbol) || now < coverageReadAt ||
                    now - coverageReadAt >= CoverageSampleMs) common = "State unchecked";
                else common = TestPlanRules.ScopeIssue(testDrawScope);
                decimal tick = 0m;
                if (common.Length == 0 && !TryContract(setup.Symbol, out tick, out _, out _))
                    common = "Symbol unchecked";
                testExecuteIssue = common;
                if (common.Length != 0) return;

                if (!rawEntryReady || !proposedLong.HasValue) testExecuteIssue = "Entry not ready";
                else if (!DollarAccount(setup.Account)) testExecuteIssue = "USD account unchecked";
                else if (!TestPlanRules.TickAligned(setup.Stop, tick) ||
                    (setup.Pending && !TestPlanRules.TickAligned(setup.Entry, tick)) ||
                    (setup.Reward && !TestPlanRules.TickAligned(setup.Target, tick)))
                    testExecuteIssue = "Tick size unchecked";
                else testExecuteIssue = TestPlanRules.EntryScope(testDrawScope, proposedLong.Value, setup.Stop);
                if (SimulatorEntryTrial.IsCandidate(setup.Account, setup.Symbol))
                {
                    if (simTrialPending) testExecuteIssue = "Sim request pending";
                    else if (testExecuteIssue.Length == 0)
                        testExecuteIssue = SimulatorEntryTrial.EntryIssue(setup.Account, setup.Symbol,
                            setup.Pending, setup.Reward, testDrawScope);
                }
            }
            catch (Exception) { testExecuteIssue = "State unchecked"; }
        }

        // Re-evaluate the exact trade inputs rather than using a cached quantity.
        private string FreshEntryTest(TestSetup setup, StopCoverageProbe.Result scope, bool? expectedLong) =>
            FreshEntryTest(setup, scope, expectedLong, out _, out _);

        private string FreshEntryTest(TestSetup setup, StopCoverageProbe.Result scope, bool? expectedLong,
            out int plannedQuantity, out Side plannedSide)
        {
            plannedQuantity = 0; plannedSide = Side.Buy;
            Symbol s = setup.Symbol;
            if (!DollarAccount(setup.Account)) return "USD account unchecked";
            if (!setup.Budget.HasValue || setup.Budget.Value <= 0m)
                return "Risk unchecked";
            if (!TryContract(s, out decimal tick, out decimal tickValue, out bool micro))
                return "Symbol unchecked";
            if (setup.Pending && (pendingAwaitingQuote || !ReferenceEquals(pendingSymbol, s)))
                return "Pending not ready";
            if (!TryReadTestQuote(s, out double bid, out double ask, out string issue,
                out bool testClockTolerance, true) || !string.IsNullOrEmpty(issue))
                return string.IsNullOrEmpty(issue) ? "Quotes unchecked" : issue;
            if (!TestPlanRules.TryEntryGeometry(setup.Pending, setup.Kind, setup.Entry,
                setup.Stop, bid, ask, out bool isLong, out decimal entry)) return "Entry not ready";
            if (!expectedLong.HasValue || isLong != expectedLong.Value) return "Direction changed";
            string scopeIssue = TestPlanRules.EntryScope(scope, isLong, setup.Stop);
            if (scopeIssue.Length != 0) return scopeIssue;
            if (scope.SimOrders != null && !SimulatorEntryTrial.WorkingPricesValid(scope, bid, ask))
                return "Existing order near trigger";
            if (!TickMetadata(s, (double)entry, tick) || !TickMetadata(s, setup.Stop, tick))
                return "Tick size unchecked";
            double cost = s.GetTickCost((double)entry);
            if (!double.IsFinite(cost) || Math.Abs(cost - (double)tickValue) > 0.0000001)
                return "Tick value unchecked";
            if (!ReadNumber(micro ? setup.MicroFee : setup.MiniFee, out decimal fee) || fee < 0 ||
                !ReadNumber(setup.Slip, out decimal slip) || slip < 0)
                return "Costs unchecked";
            if (!RiskEngine.TrySize(setup.Budget.Value, entry, (decimal)setup.Stop, tick, tickValue,
                fee, slip, out int quantity, out _) || quantity < 1) return "No valid quantity";
            if (setup.Reward && (!TickMetadata(s, setup.Target, tick) ||
                !RiskEngine.TryRatio(entry, (decimal)setup.Stop, (decimal)setup.Target,
                    tick, tickValue, fee, slip, out _))) return "TP not ready";
            plannedQuantity = quantity;
            plannedSide = isLong ? Side.Buy : Side.Sell;
            string kind = setup.Pending ? PendingEntryRules.Label(setup.Kind) :
                (isLong ? "Buy Market" : "Sell Market");
            return "Test: " + kind + " x" + quantity.ToString(CultureInfo.InvariantCulture) +
                (testClockTolerance ? " | Clock skew" : "");
        }

        // The worker never performs an order call while holding the UI lock.
        // Validate the captured setup and fresh price again at the submission
        // boundary. A change to quantity/direction after release aborts this
        // experiment rather than sending the previously computed quantity.
        private void StartSimulatorTrial(TestSetup setup, StopCoverageProbe.Result scope, bool? direction)
        {
            if (simTrialPending) { testFeedback = "Sim request pending"; return; }
            string issue = SimulatorEntryTrial.EntryIssue(setup.Account, setup.Symbol, setup.Pending, setup.Reward, scope);
            if (issue.Length != 0) { testFeedback = "Sim blocked: " + issue; return; }
            // Approved Simulator-only quote skew tolerance is already used by
            // FreshEntryTest. Its use for sending is guarded by ExactSimulator.
            string plan = FreshEntryTest(setup, scope, direction, out int quantity, out Side side);
            if (quantity < 1 || !plan.StartsWith("Test: ", StringComparison.Ordinal))
            { testFeedback = "Sim blocked: " + plan; return; }
            if (quantity != testPressQuantity)
            { testFeedback = "Qty changed | Click again"; return; }
            testHasAccepted = true;
            testAcceptedAt = Environment.TickCount64;
            long generation = ++simTrialGeneration;
            simTrialPending = true;
            simTrialAccount = setup.Account; simTrialSymbol = setup.Symbol;
            simTrialFeedback = "Sim: checking entry";
            testFeedback = "";
            bool SessionActive()
            {
                lock (ui) return active && simTrialPending && simTrialGeneration == generation &&
                    ReferenceEquals(ReadOnlyAccount, setup.Account) && ReferenceEquals(Symbol, setup.Symbol);
            }
            bool FinalCheck()
            {
                lock (ui)
                {
                    if (!active || !simTrialPending || simTrialGeneration != generation ||
                        !SameSetup(setup, CurrentTestSetup()) || drag != DragTarget.None || riskDialog != null ||
                        !SimulatorEntryTrial.ExactSimulator(setup.Account, setup.Symbol)) return false;
                    var fresh = StopCoverageProbe.Capture(setup.Account, setup.Symbol);
                    if (!TestPlanRules.SameScope(scope, fresh)) return false;
                    string checkedPlan = FreshEntryTest(setup, fresh, direction, out int q, out Side checkedSide);
                    return checkedPlan.StartsWith("Test: ", StringComparison.Ordinal) && q == quantity && checkedSide == side;
                }
            }
            try
            {
                if (!ThreadPool.QueueUserWorkItem(_ =>
                {
                    string result;
                    try { result = SimulatorEntryTrial.Run(setup.Account, setup.Symbol, side, quantity,
                        setup.Stop, scope, FinalCheck, SessionActive); }
                    catch (Exception) { result = "Sim: request/state unverified"; }
                    lock (ui)
                    {
                        if (simTrialGeneration != generation) return;
                        simTrialPending = false;
                        simTrialFeedback = result;
                        refreshRequested = true;
                    }
                }))
                { simTrialPending = false; simTrialFeedback = "Sim worker unavailable"; }
            }
            catch (Exception) { simTrialPending = false; simTrialFeedback = "Sim worker unavailable"; }
        }

        private void OwnTestClick(ChartMouseNativeEventArgs e)
        {
            testClickOwned = true;
            testPressed = TestAction.None;
            e.Handled = true;
            e.NeedMouseCapture = true;
        }

        private void HoldTestClick(ChartMouseNativeEventArgs e, bool cancel)
        {
            e.Handled = true;
            e.NeedMouseCapture = true;
            // Cancel eligibility, not ownership. Moving back onto the button
            // cannot re-arm a cancelled plan. No redraw for an unchanged hold.
            if (cancel && testPressed != TestAction.None)
            {
                testPressed = TestAction.None;
                testFeedback = "Test cancelled";
                e.NeedRedraw = true;
            }
        }

        private void BeginTestClick(TestAction action, ChartMouseNativeEventArgs e)
        {
            // Capture before ANY eligibility check, including disabled buttons.
            if (testClickOwned)
            {
                HoldTestClick(e, true);
                return;
            }
            OwnTestClick(e);
            e.NeedRedraw = true;
            string issue = TestIssue(action);
            if (issue.Length != 0 || !testDrawn)
            {
                // A disabled Execute remains blocked. Only if the painted
                // setup still matches, inspect the current TEST quote on
                // this explicit click for a more specific explanation.
                if (action == TestAction.Execute && testDrawn && issue == "Entry not ready" &&
                    SameSetup(testDrawSetup, CurrentTestSetup()))
                {
                    if (!TryReadTestQuote(testDrawSetup.Symbol, out _, out _, out string quoteIssue, out _, true) ||
                        !string.IsNullOrEmpty(quoteIssue))
                        issue = string.IsNullOrEmpty(quoteIssue) ? "Quotes unchecked" : quoteIssue;
                    else
                        issue = "Quote OK | Entry blocked";
                }
                testFeedback = "Test blocked: " + issue;
                return;
            }
            if (!SameSetup(testDrawSetup, CurrentTestSetup()))
            {
                testFeedback = "Test blocked: Setup changed";
                return;
            }
            if (!TestPlanRules.CanRepeat(testHasAccepted, testAcceptedAt, Environment.TickCount64))
            {
                testFeedback = "Test blocked: Repeat click";
                return;
            }
            testPressed = action;
            testPressBounds = TestBounds(action);
            testPressSetup = testDrawSetup;
            testPressScope = testDrawScope;
            testPressLong = testDrawLong;
            testPressQuantity = testDrawQuantity;
        }

        private void FinishTestClick(ChartMouseNativeEventArgs e, bool release)
        {
            TestAction action = testPressed;
            testPressed = TestAction.None; // consume before any validation
            testClickOwned = false;
            e.Handled = true;
            e.NeedMouseCapture = false;
            // Releasing a blocked/cancelled press must never revalidate it,
            // overwrite its diagnostic or trigger an action.
            if (action == TestAction.None) return;
            e.NeedRedraw = true;
            if (!release || e.Window == null || !e.Window.IsMainWindow || panelCollapsed ||
                e.Button != NativeMouseButtons.Left ||
                !testPressBounds.Contains(e.Location) || TestBounds(action) != testPressBounds)
            {
                testFeedback = "Test cancelled";
                return;
            }
            try
            {
                TestSetup current = CurrentTestSetup();
                if (riskDialog != null || drag != DragTarget.None || !SameSetup(testPressSetup, current))
                {
                    testFeedback = "Test blocked: Setup changed";
                    return;
                }
                long now = Environment.TickCount64;
                if (!TestPlanRules.CanRepeat(testHasAccepted, testAcceptedAt, now))
                {
                    testFeedback = "Test blocked: Repeat click";
                    return;
                }
                // IMPORTANT: fresh local SDK-cache read on explicit release.
                // The throttled coverage result is not used as authorization.
                var scope = StopCoverageProbe.Capture(current.Account, current.Symbol);
                string issue = TestPlanRules.ScopeIssue(scope);
                if (issue.Length != 0) { testFeedback = "Test blocked: " + issue; return; }
                if (!TestPlanRules.SameScope(testPressScope, scope))
                {
                    testFeedback = "Test blocked: Position changed";
                    return;
                }
                if (SimulatorEntryTrial.IsCandidate(current.Account, current.Symbol))
                {
                    StartSimulatorTrial(current, scope, testPressLong);
                    return;
                }
                string result = FreshEntryTest(current, scope, testPressLong);
                if (result.StartsWith("Test: ", StringComparison.Ordinal))
                {
                    testHasAccepted = true;
                    testAcceptedAt = Environment.TickCount64;
                    testFeedback = result;
                }
                else testFeedback = "Test blocked: " + result;
            }
            catch (Exception) { testFeedback = "Test blocked: Data unavailable"; }
        }

        private Symbol quoteSymbol;
        private QuoteFeed quoteFeed;
        // Reset status smoothing on setup edits. Equality uses Double.Equals
        // for the absent-line NaN sentinels.
        private (Symbol symbol, bool pending, decimal? budget, double stop,
            double entry, bool reward, double target, string microFee, string miniFee, string slip) displayKey;
        private bool displayKeySet;
        private readonly object ui = new object();
        private IChart chart;
        private bool active;
        private enum DragTarget { None, Panel, Stop, Entry, Reward }
        private DragTarget drag;
        private bool panelPositionSet;
        private bool panelCollapsed;
        private Point panelOffset;
        private Point panelGrab;
        private Rectangle chartBounds;
        private Rectangle panelHeader;
        private Rectangle collapseButton;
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
        private bool pendingMode;
        private PendingEntryKind pendingKind;
        private bool pendingAwaitingQuote;
        private Symbol pendingSymbol;
        private readonly QuoteStatusDisplay quoteDisplay = new QuoteStatusDisplay();
        private bool rewardEnabled;
        private Rectangle button, rewardButton, handle, entryHandle, rewardHandle;
        private Rectangle panel, riskButton, marketButton, pendingButton;

        // Dollar risk is session-local.
        private decimal? riskBudget;
        private RiskInputDialog riskDialog;
        private Rectangle editingField;
        private bool refreshRequested;
        private string inputStatus = "";

        // The size/ratio cache is keyed by every numeric input to those pure
        // calculations. Tick metadata and risk inputs must remain valid.
        // Market estimates use an observed quote; unverified source time is
        // marked unchecked. Pending uses fixed lines independently of readiness.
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
            Description = "Risk preview. One controlled Trading Simulator Market+SL trial; no Live execution.";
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
                ConnectQuotes(Symbol);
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
                ConnectQuotes(null);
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
            pendingMode = rewardEnabled = false;
            pendingKind = PendingEntryKind.None;
            pendingAwaitingQuote = false;
            pendingSymbol = null;
            quoteDisplay.Reset();
            displayKeySet = false;
            riskBudget = null;
            ResetCoverage();
            ResetTestActions();
            panelPositionSet = false;
            panelCollapsed = false;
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
            editingField = Rectangle.Empty;
            dialog?.Cancel();
        }

        private void OpenRiskDialog(Point point)
        {
            if (riskDialog != null) return;
            inputStatus = "";
            ResolvePalette();
            RiskInputDialog dialog = RiskInputDialog.TryCreate(riskBudget, point, riskButton,
                effectiveTextColor, effectiveSelectedColor, RiskDialogCompleted, RiskDialogInvalid);
            if (dialog == null)
            {
                inputStatus = "Risk editor unavailable";
                return;
            }
            editingField = riskButton;
            riskDialog = dialog;
            try { dialog.Start(); }
            catch (Exception)
            {
                CancelRiskDialog();
                inputStatus = "Risk editor unavailable";
            }
        }

        private void RiskDialogInvalid(RiskInputDialog dialog)
        {
            lock (ui)
            {
                if (!active || !ReferenceEquals(dialog, riskDialog)) return;
                inputStatus = "Enter a positive USD risk";
                refreshRequested = true;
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
                editingField = Rectangle.Empty;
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
            panel = panelHeader = collapseButton = chartBounds = Rectangle.Empty;
            riskButton = marketButton = pendingButton = Rectangle.Empty;
            ClearTestHitTargets();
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

        // Called only under ui; the event callback owns a different, tiny lock.
        private void ConnectQuotes(Symbol next)
        {
            if (ReferenceEquals(quoteSymbol, next)) return;
            QuoteFeed old = quoteFeed;
            quoteFeed = null;
            quoteSymbol = next;
            displayKeySet = false;
            quoteDisplay.Reset();
            try { old?.Dispose(); }
            catch (Exception) { /* closed slot cannot publish further values */ }
            if (next != null)
            {
                try { quoteFeed = new QuoteFeed(next); }
                catch (Exception) { /* fail closed; no fabricated quote */ }
            }
        }

        private void MouseDown(object sender, ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if (!active || !ReferenceEquals(e.Chart, chart)) return;
                // A second down while still owning a gesture (including a
                // missed release) is consumed and cancels any armed plan.
                // The next observed left up clears the ownership safely.
                if (testClickOwned)
                {
                    HoldTestClick(e, true);
                    return;
                }
                if (e.Button != NativeMouseButtons.Left ||
                    e.Window == null || !e.Window.IsMainWindow || e.Handled) return;
                if (refreshRequested)
                {
                    refreshRequested = false;
                    e.NeedRedraw = true;
                }

                Point point = e.Location;
                bool testHit = executeButton.Contains(point);
                // A chart click outside the active field cancels the draft.
                // Consume that chart event; never use it to initiate another MM action.
                if (riskDialog != null)
                {
                    // A TEST-button press that only closes the editor still
                    // owns its release, but does not arm a TEST plan.
                    if (testHit) OwnTestClick(e);
                    CancelRiskDialog();
                    inputStatus = "";
                    e.Handled = true;
                    e.NeedRedraw = true;
                    return;
                }

                if (testHit)
                {
                    BeginTestClick(TestAction.Execute, e);
                }
                else if (collapseButton.Contains(point))
                {
                    // Preserve the on-screen anchor; the next paint clamps the
                    // expanded panel upwards if it was dragged near the bottom.
                    panelOffset = new Point(panel.Left - chartBounds.Left, panel.Top - chartBounds.Top);
                    panelPositionSet = true;
                    panelCollapsed = !panelCollapsed;
                    // Invalidate hidden/stale controls immediately, before paint.
                    // Do not change any line prices, risk inputs or modes.
                    button = rewardButton = riskButton =
                        marketButton = pendingButton = Rectangle.Empty;
                    ClearTestHitTargets();
                    testFeedback = "";
                    if (drag != DragTarget.None)
                    {
                        drag = DragTarget.None;
                        e.NeedMouseCapture = false;
                    }
                    e.Handled = true;
                    e.NeedRedraw = true;
                }
                else if (riskButton.Contains(point))
                {
                    OpenRiskDialog(point);
                    e.Handled = true;
                    e.NeedRedraw = true;
                }
                else if (marketButton.Contains(point) || pendingButton.Contains(point))
                {
                    bool nextMode = pendingButton.Contains(point);
                    if (nextMode != pendingMode)
                    {
                        pendingMode = nextMode;
                        if (pendingMode)
                        {
                            // One click creates both lines. Preserve an existing
                            // SL, and place a new Entry apart from it.
                            entryPrice = InitialPriceApartFrom(e.Window, stopPrice, false);
                            if (!double.IsFinite(stopPrice))
                                stopPrice = InitialPriceApartFrom(e.Window, entryPrice, true);
                        }
                        else entryPrice = double.NaN;
                        CapturePendingKind();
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
                    // Visibility is not state: an off-screen SL is still active.
                    if (double.IsFinite(stopPrice))
                    {
                        stopPrice = double.NaN;
                        handle = Rectangle.Empty;
                        if (drag == DragTarget.Stop)
                        {
                            drag = DragTarget.None;
                            e.NeedMouseCapture = false;
                        }
                    }
                    else
                    {
                        stopPrice = pendingMode
                            ? InitialPriceApartFrom(e.Window, entryPrice, true)
                            : CenterPrice(e.Window);
                    }
                    // SL can still be turned off manually. Re-enabling it or
                    // moving either line is a new explicit Pending setup.
                    if (pendingMode) CapturePendingKind();
                    calcReady = false;
                    e.Handled = true;
                    e.NeedRedraw = true;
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
                if (testClickOwned)
                {
                    HoldTestClick(e, e.Handled || e.Window == null || !e.Window.IsMainWindow ||
                        !testPressBounds.Contains(e.Location));
                    return;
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
                        if (drag == DragTarget.Stop)
                        {
                            stopPrice = nextPrice;
                            if (pendingMode) CapturePendingKind();
                        }
                        else if (drag == DragTarget.Entry)
                        {
                            entryPrice = nextPrice;
                            CapturePendingKind();
                        }
                        else if (drag == DragTarget.Reward) rewardPrice = nextPrice;
                        calcReady = false;
                        e.NeedRedraw = true;
                    }
                }
                e.Handled = true;
                e.NeedMouseCapture = true;
            }
        }

        private void MouseUp(object sender, ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if (testClickOwned && ReferenceEquals(e.Chart, chart))
                {
                    // Other button releases cannot finish a left-click plan.
                    if (e.Button != NativeMouseButtons.Left) HoldTestClick(e, true);
                    else FinishTestClick(e, active && !e.Handled);
                    return;
                }
            }
            EndDrag(e);
        }

        private void MouseLeave(object sender, ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if (testClickOwned && ReferenceEquals(e.Chart, chart))
                {
                    HoldTestClick(e, true);
                    return;
                }
            }
            EndDrag(e);
        }

        private void EndDrag(ChartMouseNativeEventArgs e)
        {
            lock (ui)
            {
                if (drag == DragTarget.None || !ReferenceEquals(e.Chart, chart)) return;
                bool priceDrag = drag != DragTarget.Panel;
                drag = DragTarget.None;
                e.Handled = true;
                e.NeedMouseCapture = false;
                // One redraw on a completed price-line edit so that the
                // quantity/readiness is not dependent on the next trade tick.
                if (priceDrag) e.NeedRedraw = true;
            }
        }

        private double CenterPrice(IChartWindow window)
        {
            Rectangle r = window.ClientRectangle;
            return PriceAt(window, r.Top + r.Height / 2.0);
        }

        // Initial placement only. Prefer visibly separated lines; if the
        // chart rounds both to one price, use one valid adjacent tick instead.
        // Never move an SL that the user has already positioned.
        private double InitialPriceApartFrom(IChartWindow window, double other, bool preferLower)
        {
            double center = CenterPrice(window);
            if (!double.IsFinite(other)) return center;
            if (double.IsFinite(center) && center != other) return center;

            Rectangle r = window.ClientRectangle;
            double offsetPrice = PriceAt(window, r.Top + r.Height * (preferLower ? 0.60 : 0.40));
            if (double.IsFinite(offsetPrice) && offsetPrice != other) return offsetPrice;

            try
            {
                double tick = Symbol?.GetTickSize(other) ?? double.NaN;
                if (!double.IsFinite(tick) || tick <= 0) return double.NaN;
                double next = other + (preferLower ? -tick : tick);
                return double.IsFinite(next) && next > 0 && next != other ? next : double.NaN;
            }
            catch (Exception) { return double.NaN; }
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

        private static bool TryContract(Symbol symbol, out decimal tick, out decimal tickValue, out bool micro)
        {
            tick = 0;
            tickValue = 0;
            micro = false;
            if (symbol == null || symbol.SymbolType != SymbolType.Futures ||
                symbol.FutureContractType == FutureContractType.Spread) return false;

            // Contract specifications for the four approved CME futures roots.
            // Verify the live SDK tick size/value against those specifications.
            string root = (symbol.Root ?? "").Trim().ToUpperInvariant();
            if (root.Length == 0) root = (symbol.Name ?? "").Trim().ToUpperInvariant();
            switch (root)
            {
                case "YM":  tick = 1m;    tickValue = 5m;   break;
                case "MYM": tick = 1m;    tickValue = 0.5m; micro = true; break;
                case "NQ":  tick = 0.25m; tickValue = 5m;   break;
                case "MNQ": tick = 0.25m; tickValue = 0.5m; micro = true; break;
                default: return false;
            }
            return true;
        }

        // A manual Pending/Entry/SL change starts a new preview classification.
        // If a quote is temporarily unavailable, finish that same edit once
        // on the next usable snapshot. Never flip a captured type passively.
        // An unverified source time always keeps the preview unchecked.
        private void CapturePendingKind()
        {
            pendingKind = PendingEntryKind.None;
            pendingSymbol = null;
            pendingAwaitingQuote = false;
            quoteDisplay.Reset();
            if (!pendingMode || !PendingEntryRules.ValidLines(entryPrice, stopPrice)) return;
            try
            {
                Symbol s = Symbol;
                if (s == null) return;
                pendingSymbol = s;
                if (TryReadTestQuote(s, out double bid, out double ask, out _, out _))
                    pendingKind = PendingEntryRules.Classify(entryPrice, stopPrice, bid, ask);
                else
                    pendingAwaitingQuote = true;
            }
            catch (Exception)
            {
                // Retry a not-yet-classified edit only if its symbol is known.
                pendingAwaitingQuote = pendingSymbol != null;
            }
        }

        private void CompletePendingQuote(Symbol s, double bid, double ask)
        {
            if (!pendingAwaitingQuote || !ReferenceEquals(pendingSymbol, s)) return;
            pendingAwaitingQuote = false;
            pendingKind = PendingEntryRules.Classify(entryPrice, stopPrice, bid, ask);
        }

        private bool TryReadTestQuote(Symbol s, out double bid, out double ask, out string issue,
            out bool testClockTolerance, bool diagnostic = false) =>
            ReadTestQuote(s, false, out bid, out ask, out issue, out testClockTolerance, diagnostic);

        private bool TryReadTestMarketPreview(Symbol s, out double bid, out double ask, out string issue,
            out bool testClockTolerance) =>
            ReadTestQuote(s, true, out bid, out ask, out issue, out testClockTolerance);

        // These wrappers are part of the read-only prototype, not an order API.
        private bool ReadTestQuote(Symbol s, bool previewOnly, out double bid, out double ask, out string issue,
            out bool testClockTolerance, bool diagnostic = false)
        {
            ConnectQuotes(s);
            try
            {
                if (quoteFeed != null)
                {
                    if (previewOnly)
                        return quoteFeed.TryReadTestPreview(out bid, out ask, out issue, out testClockTolerance);
                    return quoteFeed.TryReadTest(out bid, out ask, out issue, out testClockTolerance, diagnostic);
                }
            }
            catch (Exception) { /* unavailable quote, not an invalid risk input */ }
            bid = ask = double.NaN;
            issue = "Quote feed unavailable";
            testClockTolerance = false;
            return false;
        }

        private string Preview(out int? quantity, out string ratioText, out string rewardStatus,
            out string marketIssue, out bool? proposedLong, out bool testClockTolerance)
        {
            testClockTolerance = false;
            proposedLong = null;
            quantity = null;
            ratioText = rewardEnabled ? "—" : "Off";
            rewardStatus = "";
            marketIssue = null;
            if (!string.IsNullOrEmpty(inputStatus)) return inputStatus;
            if (riskDialog != null) return "Editing risk";
            if (!double.IsFinite(stopPrice)) return "Click SL to create a line";
            try
            {
                Symbol s = Symbol;
                if (!TryContract(s, out decimal tick, out decimal tickValue, out bool micro))
                    return "Unsupported or unverified symbol";

                decimal entry;
                string direction;
                string quoteIssue = "";
                if (pendingMode)
                {
                    if (!double.IsFinite(entryPrice)) return "Set Pending entry";
                    if (!PendingEntryRules.ValidLines(entryPrice, stopPrice))
                        return "Entry and SL must differ";
                    if (!ReferenceEquals(pendingSymbol, s))
                        return "Symbol changed | Move either line";

                    // Pending uses fixed Entry and SL, not today's Bid or Ask.
                    // Even when the quote is stale or the order was crossed,
                    // a verified numeric estimate remains useful for planning.
                    direction = stopPrice < entryPrice ? "LONG" : "SHORT";
                    entry = (decimal)entryPrice;
                    if (TryReadTestQuote(s, out double bid, out double ask, out string quoteStatus,
                        out testClockTolerance))
                    {
                        CompletePendingQuote(s, bid, ask);
                        string geometryIssue = PendingEntryRules.Validate(pendingKind, entryPrice, stopPrice, bid, ask);
                        quoteIssue = geometryIssue.Length != 0 ? geometryIssue : quoteStatus;
                    }
                    else quoteIssue = quoteStatus;
                }
                else
                {
                    // The latest observed, structurally valid quote pair is
                    // enough for a numeric preview. Its freshness issue is
                    // preserved and blocks Execute except for the explicit
                    // bounded TEST-only clock tolerance. No quote => no estimate.
                    if (!TryReadTestMarketPreview(s, out double bid, out double ask, out string quoteStatus,
                        out testClockTolerance))
                    {
                        marketIssue = quoteStatus;
                        return quoteStatus;
                    }
                    quoteIssue = quoteStatus;
                    if (stopPrice < bid)
                    {
                        direction = "LONG";
                        entry = (decimal)ask;
                    }
                    else if (stopPrice > ask)
                    {
                        direction = "SHORT";
                        entry = (decimal)bid;
                    }
                    else
                    {
                        // Never assert current market geometry from an aged
                        // or timestamp-unverified pair.
                        marketIssue = quoteIssue.Length != 0
                            ? quoteIssue : "SL is inside or at the spread";
                        return marketIssue;
                    }
                }

                proposedLong = direction == "LONG";
                double actualTick = s.GetTickSize((double)entry);
                double actualCost = s.GetTickCost((double)entry);
                if (!double.IsFinite(actualTick) || !double.IsFinite(actualCost) ||
                    Math.Abs(actualTick - (double)tick) > 0.0000001 ||
                    Math.Abs(actualCost - (double)tickValue) > 0.0000001)
                    return "Tick size / value not verified";

                if (!ReadNumber(micro ? TradeifyMicroCommission : TradeifyMiniCommission, out decimal commission) || commission < 0)
                    return "Set round-trip commission";
                if (!ReadNumber(SlippageTicks, out decimal slippage) || slippage < 0)
                    return "Set initial slippage in ticks";

                decimal? target = rewardEnabled && double.IsFinite(rewardPrice) ? (decimal)rewardPrice : null;
                decimal? sizingBudget = riskBudget.HasValue && riskBudget.Value > 0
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
                // Preserve actionable risk/account messages. If only a Market
                // ratio is visible with an unverified source time, mark it too.
                string riskStatus = !riskBudget.HasValue || riskBudget.Value <= 0 ? "Set risk" :
                    !cachedSizeValid ? "Risk inputs invalid" : null;
                if (riskStatus != null)
                {
                    if (!pendingMode && rewardEnabled && cachedRatio.HasValue && rewardStatus.Length == 0)
                    {
                        if (quoteIssue.Length != 0) rewardStatus = "Last quote | Estimate only";
                        else if (testClockTolerance) rewardStatus = "TEST only | Clock skew";
                    }
                    return riskStatus;
                }
                quantity = cachedQty;
                // Always distinguish estimate from order readiness. A quote
                // failure must not look ready just because a size is visible.
                marketIssue = quoteIssue;
                return cachedQty == 0 ? "Below minimum contract risk" : direction + " | Entry estimate";
            }
            catch (Exception)
            {
                quantity = null;
                ratioText = rewardEnabled ? "—" : "Off";
                rewardStatus = "";
                marketIssue = null;
                testClockTolerance = false;
                return "Data unavailable";
            }
        }

        // Logical layout units, scaled together with the text for DPI.
        private int U(int value) => (int)Math.Round(value * layoutScale);

        private Point ClampPanelOffset(Rectangle r, int width, int height, int x, int y)
        {
            int margin = U(6);
            // Keep the entire panel inside the chart with symmetric margins.
            int right = Math.Max(margin, r.Width - margin - width);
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
            {
                // With color-only selection, the fallback must not make
                // active and inactive backgrounds identical. Keep normal
                // palettes unchanged and use the higher-contrast text only
                // when a custom palette cannot support the normal fill.
                bool lightText = Contrast(Color.White, effectivePanelColor) >= Contrast(Color.Black, effectivePanelColor);
                effectiveTextColor = lightText ? Color.White : Color.Black;
                effectiveSelectedColor = Blend(effectivePanelColor, effectiveTextColor, 0.12);
                if (Contrast(effectiveTextColor, effectiveSelectedColor) < 4.5)
                    effectiveSelectedColor = Blend(effectivePanelColor, lightText ? Color.Black : Color.White, 0.12);
            }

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
            internal readonly SolidBrush Background, Text, Selected, DisabledText;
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
                Color muted = Blend(panel, text, 0.65);
                DisabledText = new SolidBrush(Contrast(muted, panel) >= 4.5 ? muted : text);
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
                Background.Dispose(); Text.Dispose(); Selected.Dispose(); DisabledText.Dispose();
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
            int gripWidth = U(42);
            int laneGap = U(4);
            var grip = new Rectangle(chartRect.Right - U(49) - lane * (gripWidth + laneGap),
                py - U(13), gripWidth, U(26));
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
                ConnectQuotes(Symbol);
                IChartWindow window = chart?.MainWindow;
                if (window == null || args.WindowIndex != window.WindowNumber ||
                    window.CoordinatesConverter == null) return;

                Rectangle r = args.Rectangle;
                ClearHitTargets();
                if (r.Width < 430 || r.Height < 290)
                {
                    CancelRiskDialog();
                    return;
                }

                Graphics g = args.Graphics;
                float requestedScale = Math.Clamp(g.DpiX / 96f, 1f, 2f);
                layoutScale = Math.Min(requestedScale, Math.Min(r.Width / 430f, r.Height / (panelCollapsed ? 290f : 312f)));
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

                int w = U(258), h = U(panelCollapsed ? 36 : 296);
                Point pos = ClampPanelOffset(r, w, h,
                    panelPositionSet ? panelOffset.X : r.Width - U(160) - w,
                    panelPositionSet ? panelOffset.Y : U(35));
                int x = r.Left + pos.X, y = r.Top + pos.Y;
                panel = new Rectangle(x, y, w, h);
                collapseButton = new Rectangle(panel.Right - U(31), y + U(5), U(26), U(26));
                int headerLimit = collapseButton.Left;
                int valueX = x + w / 2;
                int valueW = panel.Right - valueX - U(7);
                if (!panelCollapsed)
                {
                    rewardButton = new Rectangle(collapseButton.Left - U(47), y + U(5), U(42), U(26));
                    button = new Rectangle(rewardButton.Left - U(47), y + U(5), U(42), U(26));
                    headerLimit = button.Left;
                    int half = (valueW - U(4)) / 2;
                    marketButton = new Rectangle(valueX, y + U(38), half, U(26));
                    pendingButton = new Rectangle(valueX + half + U(4), y + U(38), valueW - half - U(4), U(26));
                    riskButton = new Rectangle(valueX, y + U(69), valueW, U(28));
                    int actionWidth = w - U(14);
                    executeButton = new Rectangle(x + U(7), y + U(243), actionWidth, U(28));
                }
                panelHeader = new Rectangle(x + U(5), y + U(3), headerLimit - x - U(9), U(30));
                // No stale overlay after the chart is resized, moved or re-laid out.
                if (riskDialog != null &&
                    (editingField != riskButton || !riskDialog.OwnerUnchanged()))
                {
                    CancelRiskDialog();
                    inputStatus = "";
                }

                // Fixed adjacent lanes, right to left: SL, TP, Entry. They stay
                // independently draggable even at equal or nearby prices.
                if (rewardEnabled) rewardHandle = DrawPriceLine(g, r, window, rewardPrice, 1, res.Reward);
                if (pendingMode) entryHandle = DrawPriceLine(g, r, window, entryPrice, 2, res.Entry);
                handle = DrawPriceLine(g, r, window, stopPrice, 0, res.Stop);
                DrawPriceHandle(g, rewardHandle, "TP", res);
                DrawPriceHandle(g, entryHandle, "Entry", res);
                DrawPriceHandle(g, handle, "SL", res);

                g.FillRectangle(background, panel);
                g.DrawRectangle(border, panel.X, panel.Y, panel.Width - 1, panel.Height - 1);
                for (int i = 0; i < 3; i++)
                    g.DrawLine(border, x + U(9), y + U(12 + i * 4), x + U(19), y + U(12 + i * 4));
                DrawCell(g, "MM v0.4.21", font, text,
                    new Rectangle(x + U(24), y + U(3), panelHeader.Right - x - U(24), U(30)), layout.Near);
                g.DrawRectangle(border, collapseButton.X, collapseButton.Y,
                    collapseButton.Width - 1, collapseButton.Height - 1);
                int arrowX = collapseButton.Left + collapseButton.Width / 2;
                int arrowY = collapseButton.Top + collapseButton.Height / 2;
                // Draw the chevron using existing GDI resources, not a font glyph.
                int arrowDy = panelCollapsed ? U(3) : -U(3);
                g.DrawLine(border, arrowX - U(5), arrowY - arrowDy, arrowX, arrowY + arrowDy);
                g.DrawLine(border, arrowX, arrowY + arrowDy, arrowX + U(5), arrowY - arrowDy);
                if (panelCollapsed) return;

                DrawButton(g, button, "SL", font, text, double.IsFinite(stopPrice) ? selected : background, border, layout);
                DrawButton(g, rewardButton, "TP", font, text,
                    rewardEnabled ? selected : background, border, layout);

                // Display-only calculations are unnecessary when the body is hidden.
                var key = (symbol: Symbol, pendingMode, riskBudget, stopPrice,
                    entryPrice, rewardEnabled, rewardPrice, TradeifyMicroCommission, TradeifyMiniCommission, SlippageTicks);
                if (!displayKeySet || !displayKey.Equals(key) ||
                    !ReferenceEquals(displayKey.symbol, key.symbol))
                {
                    quoteDisplay.Reset();
                    displayKey = key;
                    displayKeySet = true;
                }
                string status = Preview(out int? quantity, out string rr, out string rewardStatus,
                    out string marketIssue, out bool? proposedLong, out bool testClockTolerance);
                long now = Environment.TickCount64;
                bool rawEntryReady = quantity.GetValueOrDefault() > 0 && proposedLong.HasValue &&
                    string.IsNullOrEmpty(marketIssue) && string.IsNullOrEmpty(rewardStatus);
                status = quoteDisplay.Update(status, marketIssue, pendingMode, now);
                // Always identify an unchecked Market quote when showing a
                // numeric estimate. Keep that label through the existing
                // status-only recovery hold, not a hold on the actual quantity.
                bool usableEstimate = quantity.HasValue || (rewardEnabled && rr != "—" && rr != "Off");
                if (testClockTolerance && rawEntryReady)
                    status = "TEST only | Clock skew";
                else if (!pendingMode && usableEstimate && marketIssue != null &&
                    (marketIssue.Length != 0 || status == "Market not ready"))
                    status = "Last quote | Estimate only";
                string risk = riskBudget.HasValue
                    ? riskBudget.Value.ToString("0.##", CultureInfo.InvariantCulture) + " $" : "Set USD";
                string stopText = double.IsFinite(stopPrice)
                    ? stopPrice.ToString("0.##", CultureInfo.InvariantCulture) : "—";
                string entryText = !pendingMode ? "Market" : double.IsFinite(entryPrice)
                    ? entryPrice.ToString("0.##", CultureInfo.InvariantCulture) : "—";

                int labelWidth = valueX - x - U(10);
                DrawCell(g, "Order type", font, text, new Rectangle(x + U(7), y + U(38), labelWidth, U(26)), layout.Near);
                DrawButton(g, marketButton, "Market", small, text, pendingMode ? background : selected, border, layout);
                DrawButton(g, pendingButton, "Pending", small, text, pendingMode ? selected : background, border, layout);
                DrawCell(g, "Risk (USD)", font, text, new Rectangle(x + U(7), y + U(69), labelWidth, U(28)), layout.Near);
                DrawButton(g, riskButton, risk, font, text, selected, border, layout);
                // Reuse the existing Entry row to expose the latched order type.
                string entryLabel = pendingMode ? PendingEntryRules.Label(pendingKind) : "Entry";
                DrawValueRow(g, entryLabel, entryText, x, y + U(101), valueX, valueW, res);
                DrawValueRow(g, "Stop Loss", stopText, x, y + U(123), valueX, valueW, res);
                DrawValueRow(g, "Contracts (est.)", quantity?.ToString(CultureInfo.InvariantCulture) ?? "—",
                    x, y + U(145), valueX, valueW, res);
                DrawValueRow(g, "Risk : Reward", rr, x, y + U(167), valueX, valueW, res);
                DrawCell(g, status, small, text, new Rectangle(x + U(7), y + U(189), w - U(14), U(17)), layout.Near);
                DrawCell(g, rewardStatus, small, text, new Rectangle(x + U(7), y + U(206), w - U(14), U(17)), layout.Near);
                string coverageWarning = CoverageWarning(proposedLong, now);
                bool sim = SimulatorEntryTrial.ExactSimulator(ReadOnlyAccount, Symbol);
                string footer = string.IsNullOrEmpty(coverageWarning) ? (sim ? "Simulator only" : "Preview only") : coverageWarning;
                DrawCell(g, footer, small, text,
                    new Rectangle(x + U(7), y + U(223), w - U(14), U(16)), layout.Near);

                UpdateTestButtons(rawEntryReady, proposedLong, quantity.GetValueOrDefault(), now);
                DrawTestButton(g, executeButton, "Execute", testExecuteIssue, res);
                bool simFeedbackMatches = sim && ReferenceEquals(simTrialAccount, ReadOnlyAccount) &&
                    ReferenceEquals(simTrialSymbol, Symbol) && simTrialFeedback.Length != 0;
                string testStatus = testFeedback.Length != 0 ? testFeedback :
                    simFeedbackMatches && simTrialPending ? simTrialFeedback :
                    sim && testExecuteIssue.Length != 0 ? "Blocked: " + testExecuteIssue :
                    simFeedbackMatches ? simTrialFeedback : sim ? "SIM | Market + SL" :
                    ReadOnlyAccount == null ? "Test only | Select account" : "Test only | No orders sent";
                DrawCell(g, testStatus, small, text,
                    new Rectangle(x + U(7), y + U(275), w - U(14), U(16)), layout.Near);
            }
        }

        private static void DrawTestButton(Graphics g, Rectangle bounds, string label,
            string issue, RenderResources res)
        {
            bool enabled = issue.Length == 0;
            DrawButton(g, bounds, label, res.Font, enabled ? res.Text : res.DisabledText,
                enabled ? res.Selected : res.Background, res.Border, res.Layout);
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
