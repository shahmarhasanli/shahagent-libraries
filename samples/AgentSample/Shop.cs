/// <summary>Orders in memory. A real app uses its database.</summary>
internal sealed class Shop
{
    private readonly Lock _lock = new();
    private readonly List<string> _refunds = [];
    private readonly Dictionary<string, Order> _orders = new()
    {
        ["1042"] = new Order("1042", "leyla", 180, "Delivered on 3 March"),
        ["2001"] = new Order("2001", "omar", 95, "On its way"),
    };

    public IReadOnlyList<string> Refunds
    {
        get
        {
            lock (_lock)
            {
                return _refunds.ToList();
            }
        }
    }

    public Order? Find(string? orderId) => _orders.GetValueOrDefault(orderId ?? "");

    public decimal Refunded(string orderId)
    {
        lock (_lock)
        {
            return _orders[orderId].Refunded;
        }
    }

    /// <summary>False when the order would be refunded for more than it cost.</summary>
    public bool TryRefund(string orderId, decimal amount)
    {
        lock (_lock)
        {
            var order = _orders[orderId];
            if (amount <= 0 || order.Refunded + amount > order.Total)
            {
                return false;
            }

            order.Refunded += amount;
            _refunds.Add(FormattableString.Invariant($"order {orderId}: {amount:0.##} EUR"));
            return true;
        }
    }
}

internal sealed class Order(string id, string customer, decimal total, string status)
{
    public string Id { get; } = id;
    public string Customer { get; } = customer;
    public decimal Total { get; } = total;
    public string Status { get; } = status;
    public decimal Refunded { get; set; }
}
