using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.UnitTests.Phase3;

/// <summary>
/// Chunk character counts use Unicode code points, matching PostgreSQL's length() in CK_DocumentChunks_Text.
/// Real-world finding: ENISA pseudonymisation reports and NIST IR 8053 contain mathematical italic letters
/// (supplementary plane), which string.Length counts twice, so their chunks were rejected by the database.
/// </summary>
public sealed class ChunkCharacterCountTests
{
    private static DocumentChunk Chunk(string text) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, 0, text, 5, null, [], 1, 1, 0, 0,
        null, null, 0, text.Length, new string('a', 64), "test", DateTimeOffset.UtcNow);

    [Theory]
    [InlineData("Passwords must be at least 12 characters long.", 46)]
    [InlineData("كلمة المرور", 11)]
    [InlineData("The pseudonym is 𝑃 = 𝐻(𝑘, 𝑥).", 29)] // 𝑃 𝐻 𝑘 𝑥: four supplementary-plane letters, one code point each
    [InlineData("Emoji 🔒 lock", 12)]
    public void CharacterCountIsTheNumberOfCodePoints(string text, int expected)
    {
        DocumentChunk chunk = Chunk(text);
        Assert.Equal(expected, chunk.CharacterCount);
        Assert.Equal(text.Length, chunk.EndOffset - chunk.StartOffset); // offsets remain UTF-16 indexes into the text
    }
}
