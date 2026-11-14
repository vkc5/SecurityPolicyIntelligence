namespace SecurityPolicy.Domain.Entities;

/// <summary>Temporary persistence probe; replace with the future business schema.</summary>
public sealed class SystemRecord
{
    private SystemRecord() { }

    public SystemRecord(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Trim().Length > 200)
        {
            throw new ArgumentOutOfRangeException(nameof(name), "Name must be at most 200 characters.");
        }

        Id = Guid.NewGuid();
        Name = name.Trim();
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; private set; }
}
