namespace Ledger;

public record Request(long AmountMinor, string? Currency, string? AccountId)
{
    public Request? Normalize()
    {
        var account = AccountId?.Trim();
        return AmountMinor > 0 && string.Equals(Currency?.Trim(), "USD", StringComparison.OrdinalIgnoreCase)
            && account is { Length: > 5 and <= 80 } && account.StartsWith("demo-", StringComparison.Ordinal)
            ? new Request(AmountMinor, "USD", account) : null;
    }
}

public record Payment(Guid Id, string Key, long AmountMinor, string Currency, string AccountId, string State)
{
    public Request Input => new(AmountMinor, Currency, AccountId);
}

public record OutboxEvent(Guid Id, Guid PaymentId, string Kind, int Version, string Operation,
    Guid CorrelationId, DateTimeOffset CreatedAt, string Payload, DateTimeOffset? SentAt)
{
    public string? TraceParent { get; init; } = System.Diagnostics.Activity.Current?.Id;
}
