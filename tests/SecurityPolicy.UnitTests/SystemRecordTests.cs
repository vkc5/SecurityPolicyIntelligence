using SecurityPolicy.Domain.Entities;

namespace SecurityPolicy.UnitTests;

public sealed class SystemRecordTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void RejectsMissingName(string? name) =>
        Assert.ThrowsAny<ArgumentException>(() => new SystemRecord(name!));

    [Fact]
    public void RejectsNameLongerThanDatabaseConstraint() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SystemRecord(new string('x', 201)));

    [Fact]
    public void CreatesRecordWithTrimmedNameUniqueIdAndUtcTimestamp()
    {
        DateTimeOffset before = DateTimeOffset.UtcNow;
        var record = new SystemRecord("  Foundation check  ");
        Assert.Equal("Foundation check", record.Name);
        Assert.NotEqual(Guid.Empty, record.Id);
        Assert.NotEqual(record.Id, new SystemRecord("Second").Id);
        Assert.Equal(TimeSpan.Zero, record.CreatedAtUtc.Offset);
        Assert.InRange(record.CreatedAtUtc, before, DateTimeOffset.UtcNow);
    }
}
