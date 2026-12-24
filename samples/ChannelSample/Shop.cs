/// <summary>Orders in memory. A real app uses its database.</summary>
internal sealed class Shop
{
    public const string OpeningHours = "We are open Monday to Saturday, 10:00 to 19:00.";

    private readonly Dictionary<string, Order> _orders = new[]
    {
        new Order("1042", Phone: "994000000001", "Delivered on 3 March"),
        new Order("2001", Phone: "994000000002", "On its way"),
    }.ToDictionary(order => order.Id);

    /// <param name="yourPhone">Puts order 1042 on this number, so you can try the sample with your own phone.</param>
    public Shop(string? yourPhone)
    {
        if (yourPhone is not null)
        {
            _orders["1042"] = _orders["1042"] with { Phone = Digits(yourPhone) };
        }
    }

    public Order? Find(string? orderId) => _orders.GetValueOrDefault(orderId ?? "");

    /// <summary>Platforms write the same number in different ways: +994 00..., 99400...</summary>
    public static string Digits(string phone) => string.Concat(phone.Where(char.IsAsciiDigit));
}

internal sealed record Order(string Id, string Phone, string Status);
