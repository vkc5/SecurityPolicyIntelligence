using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml.Wordprocessing;

namespace SecurityPolicy.Infrastructure.Processing;

/// <summary>
/// Reconstructs the labels Word generates for automatically numbered paragraphs ("1.", "2.1", "a)", "(iv)") from the
/// numbering part, following the document order. Supported formats: decimal (also zero-padded), upper/lower letter
/// and upper/lower roman, multi-level templates ("%1.%2"), legal numbering (isLgl), list continuation across
/// numbering instances that share a definition, and restarts through startOverride. Bullets and unsupported formats
/// produce no label (the paragraph text is kept unchanged).
/// </summary>
internal sealed class WordNumbering
{
    private const int Levels = 9;

    private sealed record LevelDefinition(string Format, string? Text, int Start, bool Legal);

    private sealed record Instance(int AbstractId, IReadOnlyDictionary<int, int> StartOverrides);

    private readonly Dictionary<int, LevelDefinition?[]> abstracts = [];
    private readonly Dictionary<int, Instance> instances = [];
    private readonly Dictionary<string, int[]> counters = new(StringComparer.Ordinal);

    public WordNumbering(Numbering? numbering)
    {
        if (numbering is null)
        {
            return;
        }

        foreach (AbstractNum definition in numbering.Elements<AbstractNum>())
        {
            if (definition.AbstractNumberId?.Value is not int id || abstracts.ContainsKey(id))
            {
                continue;
            }

            var levels = new LevelDefinition?[Levels];
            foreach (Level level in definition.Elements<Level>())
            {
                if (level.LevelIndex?.Value is int index && index is >= 0 and < Levels)
                {
                    levels[index] = new LevelDefinition(
                        level.NumberingFormat?.Val?.InnerText is { Length: > 0 } format ? format : "decimal",
                        level.LevelText?.Val?.Value,
                        level.StartNumberingValue?.Val?.Value ?? 1,
                        level.IsLegalNumberingStyle is not null && level.IsLegalNumberingStyle.Val?.Value != false);
                }
            }

            abstracts[id] = levels;
        }

        foreach (NumberingInstance instance in numbering.Elements<NumberingInstance>())
        {
            if (instance.NumberID?.Value is not int id || instance.AbstractNumId?.Val?.Value is not int abstractId)
            {
                continue;
            }

            var overrides = new Dictionary<int, int>();
            foreach (LevelOverride levelOverride in instance.Elements<LevelOverride>())
            {
                if (levelOverride.LevelIndex?.Value is int index && levelOverride.StartOverrideNumberingValue?.Val?.Value is int start)
                {
                    overrides[index] = start;
                }
            }

            instances[id] = new Instance(abstractId, overrides);
        }
    }

    public bool HasDefinitions => instances.Count > 0;

    public int Labels { get; private set; }

    public bool UnsupportedFormat { get; private set; }

    /// <summary>Advances the counters for one numbered paragraph and returns its label, or null when it has none.</summary>
    public string? Next(int numberingId, int level)
    {
        if (numberingId == 0 || !instances.TryGetValue(numberingId, out Instance? instance) ||
            !abstracts.TryGetValue(instance.AbstractId, out LevelDefinition?[]? levels) || level is < 0 or >= Levels)
        {
            return null;
        }

        // Instances sharing a definition continue one sequence (Word's "continue numbering") unless they restart it.
        string key = instance.StartOverrides.Count > 0
            ? "n" + numberingId.ToString(CultureInfo.InvariantCulture)
            : "a" + instance.AbstractId.ToString(CultureInfo.InvariantCulture);
        if (!counters.TryGetValue(key, out int[]? values))
        {
            counters[key] = values = new int[Levels];
        }

        int Start(int l) => instance.StartOverrides.TryGetValue(l, out int s) ? s : levels[l]?.Start ?? 1;
        values[level] = values[level] == 0 ? Start(level) : values[level] + 1;
        for (int deeper = level + 1; deeper < Levels; deeper++)
        {
            values[deeper] = 0;
        }

        LevelDefinition? definition = levels[level];
        if (definition is null || definition.Text is null || definition.Format is "bullet" or "none")
        {
            return null;
        }

        var label = new StringBuilder();
        string template = definition.Text;
        for (int i = 0; i < template.Length; i++)
        {
            if (template[i] == '%' && i + 1 < template.Length && template[i + 1] is >= '1' and <= '9')
            {
                int referenced = template[i + 1] - '1';
                int value = values[referenced] == 0 ? Start(referenced) : values[referenced];
                string format = definition.Legal && referenced < level ? "decimal" : levels[referenced]?.Format ?? "decimal";
                string? formatted = Format(value, format);
                if (formatted is null)
                {
                    UnsupportedFormat = true;
                    return null;
                }

                label.Append(formatted);
                i++;
            }
            else
            {
                label.Append(template[i]);
            }
        }

        string result = label.ToString().Trim();
        if (result.Length == 0)
        {
            return null;
        }

        Labels++;
        return result;
    }

    private static string? Format(int value, string format) => format switch
    {
        "decimal" => value.ToString(CultureInfo.InvariantCulture),
        "decimalZero" => value.ToString("00", CultureInfo.InvariantCulture),
        "lowerLetter" => Letters(value).ToLowerInvariant(),
        "upperLetter" => Letters(value),
        "lowerRoman" => Roman(value).ToLowerInvariant(),
        "upperRoman" => Roman(value),
        _ => null
    };

    /// <summary>Word letter numbering: A..Z, then AA..ZZ, AAA… (the letter repeats).</summary>
    private static string Letters(int value)
    {
        if (value < 1)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        char letter = (char)('A' + ((value - 1) % 26));
        return new string(letter, ((value - 1) / 26) + 1);
    }

    private static string Roman(int value)
    {
        if (value is < 1 or > 3999)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        (int Value, string Symbol)[] numerals =
            [(1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I")];
        var builder = new StringBuilder();
        foreach (var (number, symbol) in numerals)
        {
            while (value >= number)
            {
                builder.Append(symbol);
                value -= number;
            }
        }

        return builder.ToString();
    }
}
