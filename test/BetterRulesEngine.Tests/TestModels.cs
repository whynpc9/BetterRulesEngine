using System.Text.RegularExpressions;

namespace BetterRulesEngine.Tests;

public enum OrderStatus { Draft = 0, Paid = 2, Closed = 9 }

public class Order
{
    public string Number { get; set; }
    public int Quantity { get; set; }
    public decimal Total { get; set; }
    public decimal? Deposit { get; set; }
    public DateTime? ShippedAt { get; set; }
    public bool OnHold { get; set; }
    public OrderStatus Status { get; set; }
    public List<OrderLine> Lines { get; set; }
    public List<Shipment> Shipments { get; set; }
    public Dictionary<string, string> Attributes { get; set; } = new() { ["k"] = "v" };
    public object Untyped { get; set; } = 5;

    public static Order Sample() => new()
    {
        Number = "N1", Quantity = 40, Total = 1234.5m, Deposit = 200m, ShippedAt = new DateTime(2024, 3, 9, 13, 5, 7),
        Status = OrderStatus.Paid,
        Lines =
        [
            new() { Sku = "A-100", IsGift = true, LineId = "a", Position = 1 },
            new() { Sku = "C-200", LineId = "b", Position = 2 },
            new() { Sku = "D-300", LineId = "c", Position = 3 },
            new() { Sku = null, LineId = "d", Position = 4 },
        ],
        Shipments = [new() { OrderLineId = "b", Sku = "T-1" }, new() { OrderLineId = "c", Sku = " " }],
    };
}

public class OrderLine
{
    public string Sku { get; set; }
    public bool IsGift { get; set; }
    public string LineId { get; set; }
    public int Position { get; set; }
}

public class Shipment
{
    public string OrderLineId { get; set; }
    public string Sku { get; set; }
}

public static class OrderStatusExtensions
{
    public static string ToNumber(this OrderStatus status) => ((int)status).ToString();
}

/// <summary>Helpers of the kind applications register as custom types.</summary>
public static class Helpers
{
    public static string Cut(string s, int start, int length) => s == null ? null : s.Substring(start, Math.Min(length, s.Length - start));
    public static bool ListContains(string list, string value) => list.Split(',').Contains(value, StringComparer.OrdinalIgnoreCase);
    public static T OrDefault<T>(object value, T fallback) => value == null ? fallback : (T)value;
    public static bool ExactlyOne(bool a, bool b) => a ^ b;
    public static bool Fail() => throw new InvalidOperationException("boom");

    public static readonly Type[] Types =
        [typeof(Helpers), typeof(Regex), typeof(RegexOptions), typeof(StringComparer), typeof(OrderStatusExtensions)];
}
