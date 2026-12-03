using System.Text;

namespace Books.Documents;

/// <summary>
/// Inserts soft hyphens (U+00AD) into Russian words using P. Khristov's syllable rules.
/// WebView2 has no Russian hyphenation dictionary, and without hyphens justified text gets wide gaps.
/// </summary>
public static class RussianHyphenator
{
    private const char SoftHyphen = '­';
    private const int MinWordLength = 5;

    // Character classes: V vowel, C consonant, X й/ь/ъ.
    // Each rule: classes before the break | classes after it ('*' = any letter).
    private static readonly (string Left, string Right)[] Rules =
    [
        ("X", "**"),
        ("V", "V*"),
        ("VC", "CV"),
        ("CV", "CV"),
        ("VC", "CCV"),
        ("VCC", "CCV"),
    ];

    public static string Hyphenate(string text)
    {
        StringBuilder? result = null;
        int copied = 0;
        int i = 0;
        while (i < text.Length)
        {
            if (!IsCyrillic(text[i]))
            {
                i++;
                continue;
            }
            int start = i;
            while (i < text.Length && IsCyrillic(text[i]))
                i++;
            if (i - start < MinWordLength)
                continue;

            var word = text.AsSpan(start, i - start);
            Span<bool> breaks = stackalloc bool[word.Length];
            if (!FindBreaks(word, breaks))
                continue;

            result ??= new StringBuilder(text.Length + text.Length / 8);
            result.Append(text, copied, start - copied);
            for (int k = 0; k < word.Length; k++)
            {
                if (breaks[k])
                    result.Append(SoftHyphen);
                result.Append(word[k]);
            }
            copied = i;
        }

        if (result is null)
            return text;
        result.Append(text, copied, text.Length - copied);
        return result.ToString();
    }

    /// <summary>Marks breaks[k] when a hyphen may go before letter k.</summary>
    private static bool FindBreaks(ReadOnlySpan<char> word, Span<bool> breaks)
    {
        Span<char> classes = stackalloc char[word.Length];
        Span<int> vowelsBefore = stackalloc int[word.Length + 1];
        for (int k = 0; k < word.Length; k++)
        {
            classes[k] = Classify(word[k]);
            vowelsBefore[k + 1] = vowelsBefore[k] + (classes[k] == 'V' ? 1 : 0);
        }

        bool any = false;
        // Keep at least two letters on each side of the break.
        for (int k = 2; k <= word.Length - 2; k++)
        {
            if (classes[k] == 'X')
                continue; // never start a line with ь, ъ or й
            if (vowelsBefore[k] == 0 || vowelsBefore[word.Length] - vowelsBefore[k] == 0)
                continue; // each part must be a syllable: "вью-га", not "вь-юга"
            foreach (var (left, right) in Rules)
            {
                if (Matches(classes, k - left.Length, left) && Matches(classes, k, right))
                {
                    breaks[k] = any = true;
                    break;
                }
            }
        }
        return any;
    }

    private static bool Matches(ReadOnlySpan<char> classes, int start, string pattern)
    {
        if (start < 0 || start + pattern.Length > classes.Length)
            return false;
        for (int k = 0; k < pattern.Length; k++)
        {
            if (pattern[k] != '*' && pattern[k] != classes[start + k])
                return false;
        }
        return true;
    }

    private static char Classify(char c) => char.ToLowerInvariant(c) switch
    {
        'а' or 'е' or 'ё' or 'и' or 'о' or 'у' or 'ы' or 'э' or 'ю' or 'я' => 'V',
        'й' or 'ь' or 'ъ' => 'X',
        _ => 'C',
    };

    private static bool IsCyrillic(char c) => c is >= 'А' and <= 'я' or 'ё' or 'Ё';
}
