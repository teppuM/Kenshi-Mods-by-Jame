using System.Text;

namespace LivingVoices;

/// <summary>
/// Korean particles that change with the word before them. A translated line writes the pair after a name it cannot know (<c>{subject}을(를)</c>,
/// <c>{town}(으)로</c>), and once the name is filled in the pair becomes the one form that fits its last syllable. After a word that is not a Hangul
/// syllable (a name left in Latin letters) the pair stays as written, the way Korean games show it.
/// </summary>
public static class KoreanParticles
{
    /// <summary>Each written pair and its forms after a closed syllable (one with a final consonant) and after an open one.</summary>
    static readonly (string Pair, string Closed, string Open)[] s_pairs =
    [
        ("을(를)", "을", "를"),
        ("(을)를", "을", "를"),
        ("(은)는", "은", "는"),
        ("(이)가", "이", "가"),
        ("(과)와", "과", "와"),
        ("를(을)", "을", "를"),
        ("은(는)", "은", "는"),
        ("는(은)", "은", "는"),
        ("이(가)", "이", "가"),
        ("가(이)", "이", "가"),
        ("과(와)", "과", "와"),
        ("와(과)", "과", "와"),
        ("아(야)", "아", "야"),
        ("(이)나", "이나", "나"),
        ("(이)랑", "이랑", "랑"),
        ("(이)라", "이라", "라"),
        ("(이)야", "이야", "야"),
        ("(이)여", "이여", "여"),
        ("(이)에요", "이에요", "예요"),
        ("(으)로", "으로", "로"),
    ];

    /// <summary>Returns the line with every written pair fitted to the syllable before it.</summary>
    public static string Fit(string line)
    {
        if (line.IndexOf('(') < 0) return line;
        var sb = new StringBuilder(line.Length);
        int pos = 0;
        while (pos < line.Length)
        {
            var match = MatchAt(line, pos);
            if (match is not { } m || pos == 0 || !IsSyllable(sb[^1]))
            {
                sb.Append(line[pos]);
                pos++;
                continue;
            }
            char last = sb[^1];
            sb.Append(Closed(last, m.Pair) ? m.Closed : m.Open);
            pos += m.Pair.Length;
        }
        return sb.ToString();
    }

    static (string Pair, string Closed, string Open)? MatchAt(string line, int pos)
    {
        foreach (var p in s_pairs)
            if (string.CompareOrdinal(line, pos, p.Pair, 0, p.Pair.Length) == 0) return p;
        return null;
    }

    static bool IsSyllable(char ch) => ch is >= '\uAC00' and <= '\uD7A3';

    /// <summary>True when the syllable ends in a consonant. For (으)로 a final ㄹ counts as open ("서울로").</summary>
    static bool Closed(char syllable, string pair)
    {
        int final = (syllable - 0xAC00) % 28;
        if (final == 0) return false;
        return !(pair == "(으)로" && final == 8);
    }
}
